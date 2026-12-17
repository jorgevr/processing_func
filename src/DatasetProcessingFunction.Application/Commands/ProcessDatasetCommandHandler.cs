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
            Stream csvStream;
            using (var readActivity = DatasetActivitySource.Source.StartActivity("dataset.adls.read"))
            {
                readActivity?.SetTag("dataset_id", request.DatasetId);
                csvStream = await _reader.ReadAsync(request.StoragePath, cancellationToken);
            }

            // 3. Parse CSV
            IReadOnlyList<RawRecord> rawRecords;
            using (var parseActivity = DatasetActivitySource.Source.StartActivity("dataset.csv.parse"))
            {
                parseActivity?.SetTag("dataset_id", request.DatasetId);
                rawRecords = await _csvParser.ParseAsync(csvStream, mapping.Delimiter, cancellationToken).ToListAsync(cancellationToken);
                parseActivity?.SetTag("record_count", rawRecords.Count);
            }
            await csvStream.DisposeAsync();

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
}
