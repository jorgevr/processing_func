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
/// Writes rejected data and its <c>reason.json</c> under
/// <c>quarantine/{dataset_id}/{source_object_id}/v{version}/</c> (spec 003 R3.2, research D13).
/// </summary>
/// <remarks>
/// Two steps. <see cref="Prepare"/> builds the record in memory and validates it against the vendored
/// <c>quarantine-record.v1</c> before any blob is touched; <see cref="WriteAsync"/> accepts only a
/// <see cref="PreparedQuarantine"/>, so an unvalidated record cannot be written. The reason-code
/// vocabulary is open: a code is checked by shape (the contract's pattern), never by an enumeration.
/// </remarks>
public sealed class QuarantineWriter : IQuarantineWriter
{
    internal const string EmbeddedResourceName =
        "DatasetProcessingFunction.Infrastructure.Contracts.quarantine-record.v1.json";

    internal const string ExpectedSchemaId =
        "https://github.com/jorgevr/anomalIA-app/contracts/quarantine-record.v1.json";

    internal const string QuarantinedBy = "processing-func";
    internal const int MaxRows = 100;

    private const string ReasonName = "reason.json";
    private const string RowsName = "rows.csv";
    private const string SourceName = "source.csv";

    private readonly BlobServiceClient _serviceClient;
    private readonly string _containerName;
    private readonly IContractValidator _validator;
    private readonly ResiliencePipeline _pipeline;
    private readonly ILogger<QuarantineWriter> _logger;

    public QuarantineWriter(
        BlobServiceClient serviceClient,
        string containerName,
        IContractValidator validator,
        ResiliencePipelineProvider<string> pipelineProvider,
        ILogger<QuarantineWriter> logger)
    {
        _serviceClient = serviceClient ?? throw new ArgumentNullException(nameof(serviceClient));
        _containerName = containerName ?? throw new ArgumentNullException(nameof(containerName));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        ArgumentNullException.ThrowIfNull(pipelineProvider);
        _pipeline = pipelineProvider.GetPipeline(ServiceCollectionExtensions.QuarantineWritePipeline);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PreparedQuarantine Prepare(QuarantineRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var prefix = Prefix(request.Source.DatasetId, request.Source.SourceObjectId, request.Version);
        var dataName = request.Scope == QuarantineScope.Row ? RowsName : SourceName;

        var record = new JsonObject
        {
            ["reason_code"] = request.ReasonCode,
            ["scope"] = request.Scope == QuarantineScope.Row ? "row" : "file",
            ["quarantined_at"] = request.QuarantinedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            ["quarantined_by"] = QuarantinedBy,
            ["correlation_id"] = request.CorrelationId.ToString("D"),
            ["traceparent"] = request.Traceparent,
            ["source"] = new JsonObject
            {
                ["source_vendor"] = request.Source.SourceVendor,
                ["site_id"] = request.Source.SiteId,
                ["device_id"] = null,
                ["category"] = request.Source.Category,
                ["source_uri"] = request.SourceUri,
                ["version"] = request.Version,
            },
        };

        if (request.SchemaVersion is not null) record["schema_version"] = request.SchemaVersion;
        if (request.MappingVersion is not null) record["mapping_version"] = request.MappingVersion;

        if (request.Scope == QuarantineScope.Row)
        {
            if (request.RecordCount is { } count) record["record_count"] = count;

            if (request.Rows is { Count: > 0 } rows)
            {
                var array = new JsonArray();
                foreach (var row in rows.Take(MaxRows))
                {
                    var item = new JsonObject { ["row_index"] = row.RowIndex, ["reason_code"] = row.ReasonCode };
                    if (row.Field is not null) item["field"] = row.Field;
                    if (row.Rule is not null) item["rule"] = row.Rule;
                    if (row.Detail is not null) item["detail"] = row.Detail;
                    array.Add(item);
                }

                record["rows"] = array;
            }
        }

        if (!request.Data.IsEmpty)
            record["data_path"] = BlobUri(prefix + dataName).AbsoluteUri;

        if (request.Detail is { Count: > 0 } detail)
            record["detail"] = JsonSerializer.SerializeToNode(detail);

        var json = record.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

        var result = _validator.Validate(json);
        if (!result.IsValid)
            throw new QuarantineRecordInvalidException(result.Errors);

        return new PreparedQuarantine(request.Source, request.Version, request.Scope, json, request.Data);
    }

    public PreparedQuarantine PrepareRows(RowQuarantineRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Rejected.Count == 0)
            throw new ArgumentException("At least one rejected row is required for a row-scope record.", nameof(request));

        var rejected = request.Rejected.OrderBy(r => r.Row.RowIndex).ToList();
        var codes = rejected.Select(r => r.Why.ReasonCode).Distinct().ToList();

        return Prepare(new QuarantineRequest(
            request.Source,
            request.Version,
            request.SourceUri,
            QuarantineScope.Row,
            codes.Count == 1 ? codes[0] : ReasonCodes.SchemaValidationFailed,
            request.CorrelationId,
            request.Traceparent,
            request.QuarantinedAt,
            request.SchemaVersion,
            request.MappingVersion,
            RecordCount: rejected.Count,
            Rows: rejected
                .Select(r => new QuarantineRowFailure(
                    r.Why.RowIndex, r.Why.ReasonCode, r.Why.Field, r.Why.Rule, r.Why.Detail))
                .ToList(),
            Data: BuildRowsCsv(rejected)));
    }

    public Task<QuarantineWriteResult> WriteRowsAsync(
        PreparedQuarantine prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (prepared.Scope != QuarantineScope.Row)
            throw new ArgumentException("WriteRowsAsync takes a row-scope record.", nameof(prepared));

        return WriteAsync(prepared, cancellationToken);
    }

    // rows.csv: the original cells verbatim, in header order, then _row_index (zero-based) and _reason_code.
    private static byte[] BuildRowsCsv(IReadOnlyList<RejectedRow> rejected)
    {
        var columns = rejected[0].Row.Fields.Keys.ToList();
        foreach (var extra in rejected.SelectMany(r => r.Row.Fields.Keys).Except(columns))
            columns.Add(extra);

        var csv = new StringBuilder();
        csv.Append(string.Join(',', columns.Select(CsvCell))).Append(",_row_index,_reason_code\n");
        foreach (var row in rejected)
        {
            foreach (var column in columns)
                csv.Append(CsvCell(row.Row.Fields.TryGetValue(column, out var value) ? value : string.Empty)).Append(',');
            csv.Append(row.Why.RowIndex.ToString(System.Globalization.CultureInfo.InvariantCulture))
               .Append(',').Append(CsvCell(row.Why.ReasonCode)).Append('\n');
        }

        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(csv.ToString());
    }

    private static string CsvCell(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) < 0 ? value : $"\"{value.Replace("\"", "\"\"")}\"";

    public async Task<QuarantineWriteResult> WriteAsync(
        PreparedQuarantine prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        var prefix = Prefix(prepared.Source.DatasetId, prepared.Source.SourceObjectId, prepared.Version);
        var container = _serviceClient.GetBlobContainerClient(_containerName);
        var dataName = prepared.Scope == QuarantineScope.Row ? RowsName : SourceName;

        await _pipeline.ExecuteAsync(async ct =>
        {
            // Delete-then-rewrite the version's own prefix as a unit (storage-layout rule 4); the
            // reason record goes last so it never describes data that is not yet in place.
            foreach (var name in new[] { ReasonName, RowsName, SourceName })
                await container.GetBlobClient(prefix + name)
                    .DeleteIfExistsAsync(Azure.Storage.Blobs.Models.DeleteSnapshotsOption.IncludeSnapshots, null, ct);

            if (!prepared.Data.IsEmpty)
            {
                using var data = new MemoryStream(prepared.Data.ToArray());
                await container.GetBlobClient(prefix + dataName).UploadAsync(data, overwrite: true, ct);
            }

            using var reason = new MemoryStream(Encoding.UTF8.GetBytes(prepared.ReasonJson));
            await container.GetBlobClient(prefix + ReasonName).UploadAsync(reason, overwrite: true, ct);
        }, cancellationToken);

        var uri = container.GetBlobClient(prefix + ReasonName).Uri;
        _logger.LogInformation("Quarantine write complete: {Uri} (scope {Scope})", uri, prepared.Scope);
        return new QuarantineWriteResult(uri);
    }

    private Uri BlobUri(string name) =>
        _serviceClient.GetBlobContainerClient(_containerName).GetBlobClient(name).Uri;

    private static string Prefix(string datasetId, string sourceObjectId, int version) =>
        $"{datasetId}/{sourceObjectId}/v{version}/";
}
