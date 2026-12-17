using System.Diagnostics;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Application.Notifications;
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
    private readonly ISchemaRegistry _registry;
    private readonly IMediator _mediator;
    private readonly CsvParserService _csvParser;
    private readonly SchemaTransformer _transformer;
    private readonly DataQualityValidator _validator;
    private readonly RecordEnricher _enricher;
    private readonly DataDatePartitioner _partitioner = new();
    private readonly IProcessingMetricsEmitter _metricsEmitter;
    private readonly ILogger<ProcessDatasetCommandHandler> _logger;

    public ProcessDatasetCommandHandler(
        IDatasetReader reader,
        ISilverWriter writer,
        IQuarantineWriter quarantineWriter,
        ISchemaRegistry registry,
        IMediator mediator,
        CsvParserService csvParser,
        SchemaTransformer transformer,
        DataQualityValidator validator,
        RecordEnricher enricher,
        IProcessingMetricsEmitter metricsEmitter,
        ILogger<ProcessDatasetCommandHandler> logger)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _quarantineWriter = quarantineWriter ?? throw new ArgumentNullException(nameof(quarantineWriter));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _mediator = mediator ?? throw new ArgumentNullException(nameof(mediator));
        _csvParser = csvParser ?? throw new ArgumentNullException(nameof(csvParser));
        _transformer = transformer ?? throw new ArgumentNullException(nameof(transformer));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _enricher = enricher ?? throw new ArgumentNullException(nameof(enricher));
        _metricsEmitter = metricsEmitter ?? throw new ArgumentNullException(nameof(metricsEmitter));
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

        using var rootActivity = DatasetActivitySource.Source.StartActivity("dataset.process");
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
                    return await QuarantineFileAsync(request, ReasonCodes.EmptyDataset, fileBytes, ex, cancellationToken);
                }
                catch (UnsupportedEncodingException ex)
                {
                    return await QuarantineFileAsync(request, ReasonCodes.UnsupportedEncoding, fileBytes, ex, cancellationToken);
                }
                catch (UnparseableCsvException ex)
                {
                    return await QuarantineFileAsync(request, ReasonCodes.UnparseableCsv, fileBytes, ex, cancellationToken);
                }
                parseActivity?.SetTag("record_count", rawRecords.Count);
            }

            // 4. Validate
            ValidationResult validationResult;
            using (var validateActivity = DatasetActivitySource.Source.StartActivity("dataset.validation.run"))
            {
                validateActivity?.SetTag("dataset_id", request.DatasetId);
                validationResult = _validator.Validate(rawRecords, mapping);
                validateActivity?.SetTag("pass_count", validationResult.PassCount);
                validateActivity?.SetTag("fail_count", validationResult.FailCount);
            }

            if (!validationResult.IsSuccess)
                throw new DatasetValidationException(request.DatasetId, validationResult);

            // 5. Transform + Enrich — ingestion_time is the event's, never the clock (research D6)
            IReadOnlyList<DataDatePartition> partitions;
            var recordCount = 0;
            using (var transformActivity = DatasetActivitySource.Source.StartActivity("dataset.transform"))
            {
                transformActivity?.SetTag("dataset_id", request.DatasetId);
                var transformed = _transformer.Transform(rawRecords, mapping, request.IngestionTimestamp);
                var enriched = transformed
                    .Select((r, i) => (
                        RowIndex: rawRecords[i].RowIndex,
                        Record: _enricher.Enrich(r, request.DatasetId, request.SchemaVersion, request.IngestionTimestamp)))
                    .ToList();
                recordCount = enriched.Count;
                partitions = _partitioner.Partition(enriched);
                transformActivity?.SetTag("record_count", recordCount);
                transformActivity?.SetTag("partition_count", partitions.Count);
            }

            // 6. Write Silver by data date (ADR 0001, R3.5) — mapping passed explicitly so the writer
            // builds the schema dynamically (FR-017b). previousPartitions stays empty until T076.
            Uri silverPath;
            using (var writeActivity = DatasetActivitySource.Source.StartActivity("dataset.silver.write"))
            {
                writeActivity?.SetTag("dataset_id", request.DatasetId);
                var source = new SourceIdentity(request.SiteId, request.Category, request.SourceUrl, request.VendorId);
                var written = await _writer.WriteAsync(source, partitions, [], mapping, cancellationToken);
                silverPath = written.RootUri;
                writeActivity?.SetTag("silver_path", silverPath.ToString());
                writeActivity?.SetTag("partition_count", written.Partitions.Count);
            }

            // 7. Publish downstream notification
            await _mediator.Publish(
                new DatasetBronzeAvailableNotification(
                    request.DatasetId,
                    recordCount,
                    silverPath,
                    request.SchemaVersion,
                    request.CorrelationId,
                    DateTimeOffset.UtcNow),
                cancellationToken);

            sw.Stop();

            // 8. Emit metrics (FR-021) — must be from the handler, not only the function entry point
            _metricsEmitter.Emit(new ProcessingMetrics(
                request.DatasetId,
                RecordsProcessed: recordCount,
                ValidationPassCount: validationResult.PassCount,
                ValidationFailCount: validationResult.FailCount,
                ProcessingDurationMs: sw.ElapsedMilliseconds,
                BronzePath: silverPath));

            return ProcessDatasetResult.Ok(recordCount, silverPath);
        }
        catch (DatasetValidationException)
        {
            throw;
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

        var prepared = _quarantineWriter.Prepare(new QuarantineRequest(
            new SourceIdentity(request.SiteId, request.Category, request.SourceUrl, request.VendorId),
            checked((int)request.Version),
            request.StoragePath.ToString(),
            QuarantineScope.File,
            reasonCode,
            correlationId,
            request.TraceParent,
            DateTimeOffset.UtcNow,
            request.SchemaVersion,
            request.MappingVersion,
            Detail: detail,
            Data: fileBytes));
        await _quarantineWriter.WriteAsync(prepared, cancellationToken);

        return new ProcessDatasetResult.QuarantinedFile(reasonCode);
    }
}
