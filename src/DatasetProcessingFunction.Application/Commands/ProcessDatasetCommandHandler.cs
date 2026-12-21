using System.Diagnostics;
using DatasetProcessingFunction.Application.Events;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Application.Tracing;
using DatasetProcessingFunction.Domain.Aggregates;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.Telemetry;
using DatasetProcessingFunction.Domain.ValueObjects;
using MediatR;
using Microsoft.Extensions.Logging;

namespace DatasetProcessingFunction.Application.Commands;

public sealed class ProcessDatasetCommandHandler : IRequestHandler<ProcessDatasetCommand, ProcessDatasetResult>
{
    private readonly IDatasetReader _reader;
    private readonly ISilverWriter _writer;
    private readonly IQuarantineWriter _quarantineWriter;
    private readonly IQualityRecordWriter _qualityWriter;
    private readonly QualityAssessor _qualityAssessor;
    private readonly ISchemaRegistry _registry;
    private readonly IDatasetValidatedPublisher _publisher;
    private readonly CsvParserService _csvParser;
    private readonly SchemaTransformer _transformer;
    private readonly DataQualityValidator _validator;
    private readonly RecordEnricher _enricher;
    private readonly DataDatePartitioner _partitioner = new();
    private readonly RowDeduplicator _deduplicator = new();
    private readonly IProcessingMetricsEmitter _metricsEmitter;
    private readonly ILogger<ProcessDatasetCommandHandler> _logger;

    public ProcessDatasetCommandHandler(
        IDatasetReader reader,
        ISilverWriter writer,
        IQuarantineWriter quarantineWriter,
        ISchemaRegistry registry,
        IDatasetValidatedPublisher publisher,
        CsvParserService csvParser,
        SchemaTransformer transformer,
        DataQualityValidator validator,
        RecordEnricher enricher,
        IProcessingMetricsEmitter metricsEmitter,
        IQualityRecordWriter qualityWriter,
        QualityAssessor qualityAssessor,
        ILogger<ProcessDatasetCommandHandler> logger)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _quarantineWriter = quarantineWriter ?? throw new ArgumentNullException(nameof(quarantineWriter));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
        _csvParser = csvParser ?? throw new ArgumentNullException(nameof(csvParser));
        _transformer = transformer ?? throw new ArgumentNullException(nameof(transformer));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _enricher = enricher ?? throw new ArgumentNullException(nameof(enricher));
        _metricsEmitter = metricsEmitter ?? throw new ArgumentNullException(nameof(metricsEmitter));
        _qualityWriter = qualityWriter ?? throw new ArgumentNullException(nameof(qualityWriter));
        _qualityAssessor = qualityAssessor ?? throw new ArgumentNullException(nameof(qualityAssessor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ProcessDatasetResult> Handle(
        ProcessDatasetCommand request,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        // FR-020: push CorrelationId into logger scope so all child log entries carry it
        using var logScope = _logger.BeginScope(
            new Dictionary<string, object> { ["CorrelationId"] = request.CorrelationId });

        // R3.8: continue the inbound trace; with no valid traceparent the activity starts a new root.
        using var rootActivity = TraceContext.TryParse(request.TraceParent, out var parentContext)
            ? DatasetActivitySource.Source.StartActivity("dataset.process", ActivityKind.Consumer, parentContext)
            : DatasetActivitySource.Source.StartActivity("dataset.process", ActivityKind.Consumer);
        rootActivity?.SetTag("dataset_id", request.DatasetId);
        rootActivity?.SetTag("vendor_id", request.VendorId);
        rootActivity?.SetTag("correlation_id", request.CorrelationId);  // FR-020 / FR-023

        // 1. Resolve schema mapping — throws UnknownSchemaException if not found or invalid (FR-016, FR-016a)
        var mapping = await _registry.GetAsync(request.VendorId, request.SchemaVersion, cancellationToken)
            ?? throw new UnknownSchemaException(request.VendorId, request.SchemaVersion);

        try
        {
            // 2. Read CSV from ADLS (Polly retry lives inside AdlsDatasetReader)
            // The source is read once into memory (R3.3): the same bytes feed the parser and, when the
            // whole file is unusable, the quarantined source.csv.
            byte[] fileBytes;
            using (var readActivity = DatasetActivitySource.Source.StartActivity("dataset.adls.read"))
            {
                readActivity?.SetTag("dataset_id", request.DatasetId);
                await using var csvStream = await _reader.ReadAsync(request.StoragePath, cancellationToken);
                using var buffer = new MemoryStream();
                await csvStream.CopyToAsync(buffer, cancellationToken);
                fileBytes = buffer.ToArray();
            }

            // 3. Parse CSV — a file-level defect quarantines the whole file (R3.3)
            IReadOnlyList<RawRecord> rawRecords;
            using (var parseActivity = DatasetActivitySource.Source.StartActivity("dataset.csv.parse"))
            {
                parseActivity?.SetTag("dataset_id", request.DatasetId);
                try
                {
                    await using var parseStream = new MemoryStream(fileBytes, writable: false);
                    rawRecords = await _csvParser.ParseAsync(parseStream, mapping.Delimiter, cancellationToken).ToListAsync(cancellationToken);
                }
                catch (EmptyDatasetException ex)
                {
                    return await QuarantineFileAsync(request, ReasonCodes.EmptyDataset, fileBytes, ex, sourceRows: 0, cancellationToken);
                }
                catch (UnsupportedEncodingException ex)
                {
                    return await QuarantineFileAsync(request, ReasonCodes.UnsupportedEncoding, fileBytes, ex, sourceRows: null, cancellationToken);
                }
                catch (UnparseableCsvException ex)
                {
                    return await QuarantineFileAsync(request, ReasonCodes.UnparseableCsv, fileBytes, ex, sourceRows: null, cancellationToken);
                }
                parseActivity?.SetTag("record_count", rawRecords.Count);
            }

            // 4. Validate → dedupe: a partition of the rows, never a throw for bad data (R3.4)
            var job = new DatasetProcessingJob(
                new DatasetId(request.DatasetId), request.VendorId, request.SchemaVersion, request.StoragePath);
            job.BeginParsing();
            job.RecordParsed(rawRecords);

            ValidationResult validationResult;
            using (var validateActivity = DatasetActivitySource.Source.StartActivity("dataset.validation.run"))
            {
                validateActivity?.SetTag("dataset_id", request.DatasetId);
                validationResult = _validator.Validate(rawRecords, mapping);

                if (validationResult.FileRejection is null)
                {
                    var deduplicated = _deduplicator.Deduplicate(validationResult.Accepted, mapping);
                    validationResult = validationResult with
                    {
                        Accepted = deduplicated.Kept,
                        Rejected = validationResult.Rejected
                            .Concat(deduplicated.Conflicts)
                            .OrderBy(r => r.Row.RowIndex)
                            .ToList(),
                        IdenticalDuplicates = validationResult.IdenticalDuplicates + deduplicated.IdenticalDuplicates,
                    };
                }

                validateActivity?.SetTag("pass_count", validationResult.PassCount);
                validateActivity?.SetTag("fail_count", validationResult.FailCount);
            }

            job.RecordValidated(validationResult);

            // No row is recoverable: the whole file is quarantined (T030 path)
            if (validationResult.FileRejection is { } fileRejection)
            {
                return await QuarantineFileAsync(
                    request, fileRejection.ReasonCode, fileBytes,
                    new InvalidOperationException(fileRejection.Detail), validationResult.SourceRows, cancellationToken);
            }

            // 5. Reconcile through the aggregate: accepted + rejected + identical duplicates = source rows
            // (FR-023). A mismatch throws InvariantViolationException before anything is written; the
            // function dead-letters it (T095).
            job.RecordReconciled(Reconciliation.From(validationResult));

            // 6. Transform + Enrich — ingestion_time is the event's, never the clock (research D6)
            IReadOnlyList<DataDatePartition> partitions;
            IReadOnlyDictionary<string, int> blankCells;
            var recordCount = 0;
            using (var transformActivity = DatasetActivitySource.Source.StartActivity("dataset.transform"))
            {
                transformActivity?.SetTag("dataset_id", request.DatasetId);
                var accepted = validationResult.Accepted;
                var transformed = _transformer.Transform(accepted, mapping, request.IngestionTimestamp);
                var enriched = transformed
                    .Select((r, i) => (
                        RowIndex: accepted[i].RowIndex,
                        Record: _enricher.Enrich(r, request.DatasetId, request.SchemaVersion, request.IngestionTimestamp)))
                    .ToList();
                recordCount = enriched.Count;
                blankCells = _transformer.CountBlankCells(accepted, mapping);
                partitions = _partitioner.Partition(enriched);
                job.RecordTransformed(enriched.Select(e => e.Record).ToList());
                transformActivity?.SetTag("record_count", recordCount);
                transformActivity?.SetTag("partition_count", partitions.Count);
            }

            var source = new SourceIdentity(request.SiteId, request.Category, request.SourceUrl, request.VendorId);

            // 7. Prepare: build and validate the row-scope reason.json before the first write, so a
            // contract-invalid record (QuarantineRecordInvalidException) leaves nothing behind (D14).
            PreparedQuarantine? preparedRows = null;
            if (validationResult.Rejected.Count > 0)
            {
                preparedRows = _quarantineWriter.PrepareRows(new RowQuarantineRequest(
                    source,
                    checked((int)request.Version),
                    request.StoragePath.ToString(),
                    validationResult.Rejected,
                    Guid.TryParse(request.CorrelationId, out var correlationId) ? correlationId : Guid.NewGuid(),
                    TraceContext.FormatCurrent(request.TraceParent),
                    DateTimeOffset.UtcNow,
                    request.SchemaVersion,
                    request.MappingVersion));
            }

            // Prepare, continued: assess the quality record and validate it against its schema. A
            // QualityRecordInvalidException leaves nothing behind (R3.9, D14, FR-039).
            var preparedQuality = _qualityWriter.Prepare(_qualityAssessor.Assess(
                QualityRunFor(request, source),
                mapping,
                validationResult,
                partitions,
                blankCells));

            // Prepare, continued: build and validate the outbound event. Its id, silver path, record_count and
            // quality_ref are all known now; an OutboundEventInvalidException leaves nothing behind (R3.9, D14).
            // The same prepared event is what gets published, last, after every write.
            var preparedEvent = _publisher.Prepare(new DatasetValidatedEvent(
                EventIdFactory.ForDatasetValidated(request.EventId),
                DateTimeOffset.UtcNow,
                request.VendorId,
                request.SchemaVersion,
                request.CorrelationId,
                TraceContext.FormatCurrent(request.TraceParent),
                source.DatasetId,
                recordCount,
                SilverRootFor(preparedQuality.Uri, source.DatasetId),
                preparedQuality.Uri));

            // 8. Write Silver by data date (ADR 0001, R3.5) — mapping passed explicitly so the writer
            // builds the schema dynamically (FR-017b). previousPartitions stays empty until T076.
            // Zero partitions (every row rejected) write nothing.
            Uri silverPath;
            using (var writeActivity = DatasetActivitySource.Source.StartActivity("dataset.silver.write"))
            {
                writeActivity?.SetTag("dataset_id", request.DatasetId);
                var written = await _writer.WriteAsync(source, partitions, [], mapping, cancellationToken);
                silverPath = written.RootUri;
                job.RecordWritten(silverPath);
                writeActivity?.SetTag("silver_path", silverPath.ToString());
                writeActivity?.SetTag("partition_count", written.Partitions.Count);
            }

            // 9. Quarantine the rejected rows
            if (preparedRows is not null)
            {
                using var quarantineActivity = DatasetActivitySource.Source.StartActivity("dataset.quarantine.write");
                quarantineActivity?.SetTag("dataset_id", request.DatasetId);
                quarantineActivity?.SetTag("rejected_count", validationResult.Rejected.Count);
                await _quarantineWriter.WriteRowsAsync(preparedRows, cancellationToken);
            }

            // Quality record, after silver and quarantine (R3.9)
            Uri qualityUri;
            using (var qualityActivity = DatasetActivitySource.Source.StartActivity("dataset.quality.write"))
            {
                qualityActivity?.SetTag("dataset_id", request.DatasetId);
                qualityUri = await _qualityWriter.WriteAsync(preparedQuality, cancellationToken);
                qualityActivity?.SetTag("quality_uri", qualityUri.ToString());
            }

            // 10. Publish the dataset-validated event: last among the writes, only for Published outcomes (R3.9)
            using (var publishActivity = DatasetActivitySource.Source.StartActivity("dataset.validated.publish"))
            {
                publishActivity?.SetTag("dataset_id", request.DatasetId);
                publishActivity?.SetTag("event_id", preparedEvent.Event.Id);
                await _publisher.PublishAsync(preparedEvent, cancellationToken);
            }

            sw.Stop();

            // 11. Emit metrics (FR-021) — must be from the handler, not only the function entry point
            _metricsEmitter.Emit(new ProcessingMetrics(
                request.DatasetId,
                RecordsProcessed: recordCount,
                ValidationPassCount: validationResult.PassCount,
                ValidationFailCount: validationResult.FailCount,
                ProcessingDurationMs: sw.ElapsedMilliseconds,
                BronzePath: silverPath));

            return new ProcessDatasetResult.Published(recordCount, silverPath, qualityUri);
        }
        catch (Exception ex)
        {
            rootActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    // R3.3, R3.2: the whole file is unusable — quarantine it as source.csv with a validated reason.json.
    // Prepare runs before any blob is touched; a record that fails the contract throws and is never written.
    private async Task<ProcessDatasetResult> QuarantineFileAsync(
        ProcessDatasetCommand request,
        string reasonCode,
        byte[] fileBytes,
        Exception cause,
        int? sourceRows,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning(cause,
            "Dataset {DatasetId} is unusable as a whole — quarantining as {ReasonCode}",
            request.DatasetId, reasonCode);

        var detail = new Dictionary<string, object?> { ["error"] = cause.Message };
        if (cause is UnsupportedEncodingException encoding)
            detail["detected_encoding"] = encoding.DetectedEncoding;

        if (!Guid.TryParse(request.CorrelationId, out var correlationId))
            correlationId = Guid.NewGuid();

        var source = new SourceIdentity(request.SiteId, request.Category, request.SourceUrl, request.VendorId);
        var prepared = _quarantineWriter.Prepare(new QuarantineRequest(
            source,
            checked((int)request.Version),
            request.StoragePath.ToString(),
            QuarantineScope.File,
            reasonCode,
            correlationId,
            TraceContext.FormatCurrent(request.TraceParent),
            DateTimeOffset.UtcNow,
            request.SchemaVersion,
            request.MappingVersion,
            Detail: detail,
            Data: fileBytes));

        // The quality record is also written for a file-level quarantine (FR-039a); it is validated
        // here, before the first write, like the quarantine record above.
        var preparedQuality = _qualityWriter.Prepare(
            _qualityAssessor.AssessFile(QualityRunFor(request, source), reasonCode, sourceRows));

        await _quarantineWriter.WriteAsync(prepared, cancellationToken);

        Uri qualityUri;
        using (var qualityActivity = DatasetActivitySource.Source.StartActivity("dataset.quality.write"))
        {
            qualityActivity?.SetTag("dataset_id", request.DatasetId);
            qualityUri = await _qualityWriter.WriteAsync(preparedQuality, cancellationToken);
            qualityActivity?.SetTag("quality_uri", qualityUri.ToString());
        }

        return new ProcessDatasetResult.QuarantinedFile(reasonCode, qualityUri);
    }

    // The silver root is `{container}/{dataset_id}/` and the quality record is `{container}/_quality/...`, so the
    // root is known before anything is written. SilverWriter reports the same URI after its write.
    private static Uri SilverRootFor(Uri qualityUri, string datasetId)
    {
        var absolute = qualityUri.AbsoluteUri;
        var marker = absolute.IndexOf("/_quality/", StringComparison.Ordinal);
        if (marker < 0)
            throw new InvalidOperationException($"Quality record URI '{absolute}' is not under a '_quality/' prefix.");
        return new Uri($"{absolute[..marker]}/{Uri.EscapeDataString(datasetId)}/");
    }

    private static QualityRunInfo QualityRunFor(ProcessDatasetCommand request, SourceIdentity source)
    {
        if (!Guid.TryParse(request.EventId, out var eventId))
            throw new QualityRecordInvalidException([$"event_id: '{request.EventId}' is not a UUID"]);

        return new QualityRunInfo(
            source,
            checked((int)request.Version),
            Guid.TryParse(request.CorrelationId, out var correlationId) ? correlationId : Guid.NewGuid(),
            eventId,
            DateTimeOffset.UtcNow,
            request.MappingVersion);
    }
}
