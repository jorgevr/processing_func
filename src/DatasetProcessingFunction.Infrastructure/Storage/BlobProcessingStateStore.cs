using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.ValueObjects;
using DatasetProcessingFunction.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Registry;

namespace DatasetProcessingFunction.Infrastructure.Storage;

/// <summary>
/// Idempotency state under <c>silver/_state/</c> (spec 003 R3.10, ADR 0005: Blob API only). Event markers are
/// create-if-absent; the per-source pointer is only ever replaced with an <c>If-Match</c> ETag, for the claim
/// and for the success record alike, so two versions of one source can never both believe they hold it.
/// </summary>
/// <remarks>
/// A lost race surfaces as <see cref="ClaimStatus.Conflict"/> (claim) or <c>false</c> (success) for the caller
/// to re-read; the <c>state-write</c> pipeline never retries 412 or 409. Reads never write.
/// </remarks>
public sealed class BlobProcessingStateStore : IProcessingStateStore
{
    private readonly BlobServiceClient _serviceClient;
    private readonly string _containerName;
    private readonly TimeSpan _claimLease;
    private readonly TimeProvider _time;
    private readonly ResiliencePipeline _pipeline;
    private readonly ILogger<BlobProcessingStateStore> _logger;

    public BlobProcessingStateStore(
        BlobServiceClient serviceClient,
        string containerName,
        TimeSpan claimLease,
        TimeProvider timeProvider,
        ResiliencePipelineProvider<string> pipelineProvider,
        ILogger<BlobProcessingStateStore> logger)
    {
        _serviceClient = serviceClient ?? throw new ArgumentNullException(nameof(serviceClient));
        _containerName = containerName ?? throw new ArgumentNullException(nameof(containerName));
        _claimLease = claimLease > TimeSpan.Zero
            ? claimLease
            : throw new ArgumentOutOfRangeException(nameof(claimLease), "The claim lease must be positive.");
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        ArgumentNullException.ThrowIfNull(pipelineProvider);
        _pipeline = pipelineProvider.GetPipeline(ServiceCollectionExtensions.StateWritePipeline);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<bool> HasProcessedEventAsync(string eventId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);

        var exists = await _pipeline.ExecuteAsync(
            async ct => (await BlobFor(EventBlobName(eventId)).ExistsAsync(ct)).Value, cancellationToken);
        return exists;
    }

    public async Task<SourceSnapshot> GetSourceStateAsync(
        SourceIdentity source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        try
        {
            var download = await _pipeline.ExecuteAsync(
                async ct => (await BlobFor(SourceBlobName(source)).DownloadContentAsync(ct)).Value, cancellationToken);
            return Parse(download.Content.ToString(), download.Details.ETag.ToString());
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return new SourceSnapshot(null, null, null);
        }
    }

    public async Task<ClaimResult> TryClaimAsync(
        SourceIdentity source, string eventId, long version, SourceSnapshot current,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        ArgumentNullException.ThrowIfNull(current);

        var now = _time.GetUtcNow();
        switch (SourceStateRules.EvaluateClaim(current, eventId, version, now))
        {
            case SourceDisposition.Superseded:
                return new ClaimResult(ClaimStatus.Superseded);
            case SourceDisposition.Busy:
                return new ClaimResult(ClaimStatus.Busy);
        }

        var claim = new SourceClaim(eventId, version, now + _claimLease);
        try
        {
            var etag = await WriteConditionalAsync(
                SourceBlobName(source), Serialise(current.State, claim), current.ETag, cancellationToken);
            return new ClaimResult(ClaimStatus.Claimed, etag, current.State);
        }
        catch (RequestFailedException ex) when (IsLostRace(ex))
        {
            _logger.LogInformation(
                "Claim of {DatasetId}/{SourceObjectId} by event {EventId} lost a race; the caller re-reads",
                source.DatasetId, source.SourceObjectId, eventId);
            return new ClaimResult(ClaimStatus.Conflict);
        }
    }

    public async Task RecordNoOpAsync(
        string eventId, SourceIdentity source, long version, string outcome,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await WriteMarkerAsync(eventId, source, version, outcome, cancellationToken);
    }

    public async Task<bool> RecordSuccessAsync(
        string eventId, SourceIdentity source, SourceState state, string claimETag,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimETag);

        // The marker first, the pointer last (storage-layout rule 5): a crash between them redelivers into
        // a duplicate no-op, never into a pointer without its event having been published.
        await WriteMarkerAsync(eventId, source, state.Version, state.Outcome, cancellationToken);

        try
        {
            await WriteConditionalAsync(SourceBlobName(source), Serialise(state, claim: null), claimETag, cancellationToken);
            return true;
        }
        catch (RequestFailedException ex) when (IsLostRace(ex))
        {
            _logger.LogWarning(
                "Success pointer of {DatasetId}/{SourceObjectId} for event {EventId} lost a race",
                source.DatasetId, source.SourceObjectId, eventId);
            return false;
        }
    }

    private async Task WriteMarkerAsync(
        string eventId, SourceIdentity source, long version, string outcome, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);

        var marker = new JsonObject
        {
            ["event_id"] = eventId,
            ["source_object_id"] = source.SourceObjectId,
            ["version"] = version,
            ["outcome"] = outcome,
            ["recorded_at"] = Timestamp(_time.GetUtcNow()),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

        try
        {
            // If-None-Match: * — a marker already there (a repeat of the same event) is exactly what we want.
            await WriteConditionalAsync(EventBlobName(eventId), marker, etag: null, cancellationToken);
        }
        catch (RequestFailedException ex) when (IsLostRace(ex))
        {
            _logger.LogDebug("Event marker {EventId} already exists", eventId);
        }
    }

    private async Task<string> WriteConditionalAsync(
        string blobName, string json, string? etag, CancellationToken cancellationToken)
    {
        var conditions = etag is null
            ? new BlobRequestConditions { IfNoneMatch = ETag.All }
            : new BlobRequestConditions { IfMatch = new ETag(etag) };

        var info = await _pipeline.ExecuteAsync(async ct =>
        {
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var response = await BlobFor(blobName).UploadAsync(
                content, new BlobUploadOptions { Conditions = conditions }, ct);
            return response.Value;
        }, cancellationToken);
        return info.ETag.ToString();
    }

    private static bool IsLostRace(RequestFailedException ex) => ex.Status is 412 or 409;

    private BlobClient BlobFor(string name) =>
        _serviceClient.GetBlobContainerClient(_containerName).GetBlobClient(name);

    private static string EventBlobName(string eventId) => $"_state/events/{eventId}.json";

    private static string SourceBlobName(SourceIdentity source) =>
        $"_state/sources/{source.DatasetId}/{source.SourceObjectId}.json";

    private static string Timestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string Serialise(SourceState? state, SourceClaim? claim)
    {
        var json = new JsonObject();
        if (state is not null)
        {
            var partitions = new JsonArray();
            foreach (var date in state.Partitions)
                partitions.Add(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

            json["version"] = state.Version;
            json["file_hash"] = state.FileHash;
            json["mapping_version"] = state.MappingVersion;
            json["schema_version"] = state.SchemaVersion;
            json["outcome"] = state.Outcome;
            json["event_id"] = state.EventId;
            json["partitions"] = partitions;
            json["processed_at"] = Timestamp(state.ProcessedAt);
        }

        if (claim is not null)
        {
            json["claim"] = new JsonObject
            {
                ["event_id"] = claim.EventId,
                ["version"] = claim.Version,
                ["expires_at"] = Timestamp(claim.ExpiresAt),
            };
        }

        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static SourceSnapshot Parse(string json, string etag)
    {
        var root = JsonNode.Parse(json)!.AsObject();

        SourceState? state = null;
        if (root["version"] is { } version)
        {
            state = new SourceState(
                version.GetValue<long>(),
                root["file_hash"]!.GetValue<string>(),
                root["mapping_version"]!.GetValue<string>(),
                root["schema_version"]!.GetValue<string>(),
                root["outcome"]!.GetValue<string>(),
                root["event_id"]!.GetValue<string>(),
                root["partitions"]!.AsArray()
                    .Select(p => DateOnly.ParseExact(p!.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture))
                    .ToList(),
                ParseTimestamp(root["processed_at"]!.GetValue<string>()));
        }

        SourceClaim? claim = null;
        if (root["claim"] is JsonObject c)
        {
            claim = new SourceClaim(
                c["event_id"]!.GetValue<string>(),
                c["version"]!.GetValue<long>(),
                ParseTimestamp(c["expires_at"]!.GetValue<string>()));
        }

        return new SourceSnapshot(state, claim, etag);
    }

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
