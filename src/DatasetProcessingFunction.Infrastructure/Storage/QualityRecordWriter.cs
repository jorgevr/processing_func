using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Storage.Blobs;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.ValueObjects;
using DatasetProcessingFunction.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Registry;

namespace DatasetProcessingFunction.Infrastructure.Storage;

/// <summary>
/// Writes the quality record under <c>silver/_quality/{dataset_id}/{source_object_id}/v{version}.json</c>
/// (spec 003 R3.9, research D2). One object per source and version, replaced on a re-run.
/// </summary>
/// <remarks>
/// Two steps, like the quarantine writer: <see cref="Prepare"/> builds the JSON and validates it against
/// the embedded <c>quality-record.v1</c> before any blob is touched; <see cref="WriteAsync"/> accepts only a
/// <see cref="PreparedQualityRecord"/>. The JSON is deterministic apart from <c>processed_at</c>.
/// </remarks>
public sealed class QualityRecordWriter : IQualityRecordWriter
{
    internal const string EmbeddedResourceName =
        "DatasetProcessingFunction.Infrastructure.Contracts.quality-record.v1.json";

    internal const string ExpectedSchemaId =
        "https://github.com/jorgevr/anomalIA-app/contracts/quality-record.v1.json";

    private readonly BlobServiceClient _serviceClient;
    private readonly string _containerName;
    private readonly IContractValidator _validator;
    private readonly ResiliencePipeline _pipeline;
    private readonly ILogger<QualityRecordWriter> _logger;

    public QualityRecordWriter(
        BlobServiceClient serviceClient,
        string containerName,
        IContractValidator validator,
        ResiliencePipelineProvider<string> pipelineProvider,
        ILogger<QualityRecordWriter> logger)
    {
        _serviceClient = serviceClient ?? throw new ArgumentNullException(nameof(serviceClient));
        _containerName = containerName ?? throw new ArgumentNullException(nameof(containerName));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        ArgumentNullException.ThrowIfNull(pipelineProvider);
        _pipeline = pipelineProvider.GetPipeline(ServiceCollectionExtensions.QualityWritePipeline);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PreparedQualityRecord Prepare(QualityAssessment assessment)
    {
        ArgumentNullException.ThrowIfNull(assessment);

        var json = Serialise(assessment).ToJsonString(new JsonSerializerOptions { WriteIndented = true });

        var result = _validator.Validate(json);
        if (!result.IsValid)
            throw new QualityRecordInvalidException(result.Errors);

        return new PreparedQualityRecord(
            assessment.Source, assessment.Version, json,
            BlobClientFor(assessment.Source, assessment.Version).Uri);
    }

    public async Task<Uri> WriteAsync(PreparedQualityRecord prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        var blob = BlobClientFor(prepared.Source, prepared.Version);
        await _pipeline.ExecuteAsync(async ct =>
        {
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(prepared.Json));
            await blob.UploadAsync(content, overwrite: true, ct);
        }, cancellationToken);

        _logger.LogInformation("Quality record write complete: {Uri}", blob.Uri);
        return blob.Uri;
    }

    private static string BlobName(SourceIdentity source, int version) =>
        $"_quality/{source.DatasetId}/{source.SourceObjectId}/v{version}.json";

    private BlobClient BlobClientFor(SourceIdentity source, int version) =>
        _serviceClient.GetBlobContainerClient(_containerName).GetBlobClient(BlobName(source, version));

    private static JsonObject Serialise(QualityAssessment a)
    {
        var record = new JsonObject
        {
            ["dataset_id"] = a.Source.DatasetId,
            ["source_object_id"] = a.Source.SourceObjectId,
            ["version"] = a.Version,
            ["correlation_id"] = a.CorrelationId.ToString("D"),
            ["event_id"] = a.EventId.ToString("D"),
            ["source_vendor"] = a.Source.SourceVendor,
            ["source_class"] = a.SourceClass,
            ["outcome"] = a.Outcome == QualityOutcome.Silver ? "silver" : "quarantined_file",
        };

        if (a.FileReasonCode is not null)
            record["file_reason_code"] = a.FileReasonCode;

        record["processed_at"] = Timestamp(a.ProcessedAt, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        record["source_timezone_assumption"] = a.SourceTimezoneAssumption switch
        {
            TimezoneBasis.AssumedUtc => "assumed_utc",
            TimezoneBasis.ExplicitOffset => "explicit_offset",
            TimezoneBasis.Mixed => "mixed",
            _ => "not_applicable",
        };
        record["counts"] = new JsonObject
        {
            ["source"] = a.Counts.Source,
            ["silver"] = a.Counts.Silver,
            ["quarantine"] = a.Counts.Quarantine,
            ["identical_duplicates"] = a.Counts.IdenticalDuplicates,
        };

        var byReason = new JsonObject();
        foreach (var (reason, count) in a.QuarantineByReason.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            byReason[reason] = count;
        record["quarantine_by_reason"] = byReason;

        if (a.ObservedRange is { } range)
        {
            record["observed_range"] = new JsonObject
            {
                ["start"] = Timestamp(range.Start, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"),
                ["end"] = Timestamp(range.End, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"),
            };
        }

        var partitions = new JsonArray();
        foreach (var date in a.Partitions)
            partitions.Add(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        record["partitions"] = partitions;

        var series = new JsonArray();
        foreach (var s in a.Series)
        {
            series.Add(new JsonObject
            {
                ["name"] = s.Name,
                ["frequency_source"] = s.FrequencySource switch
                {
                    FrequencySource.Declared => "declared",
                    FrequencySource.Inferred => "inferred",
                    _ => "undetermined",
                },
                ["expected_frequency_minutes"] = s.ExpectedFrequencyMinutes,
                ["inferred_frequency_minutes"] = s.InferredFrequencyMinutes,
                ["declared_frequency_minutes"] = s.DeclaredFrequencyMinutes,
                ["median_interval_minutes"] = s.MedianIntervalMinutes,
                ["frequency_mismatch"] = s.FrequencyMismatch,
                ["timestamps_present"] = s.TimestampsPresent,
                ["blank_cells_as_null"] = s.BlankCellsAsNull,
                ["timestamps_expected"] = s.TimestampsExpected,
                ["completeness_ratio"] = s.CompletenessRatio,
                ["mapping_version"] = s.MappingVersion,
            });
        }

        record["series"] = series;
        return record;
    }

    private static string Timestamp(DateTimeOffset value, string format) =>
        value.UtcDateTime.ToString(format, CultureInfo.InvariantCulture);
}
