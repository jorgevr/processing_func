using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Application.Interfaces;

/// <summary>Latest successful version of one source key (<c>_state/sources/...</c>), spec 003 data-model.</summary>
public sealed record SourceState(
    long Version,
    string FileHash,
    string MappingVersion,
    string SchemaVersion,
    string Outcome,
    string EventId,
    IReadOnlyList<DateOnly> Partitions,
    DateTimeOffset ProcessedAt);

/// <summary>An in-flight claim on a source key, taken before the first write (FR-036b). Not a success record.</summary>
public sealed record SourceClaim(string EventId, long Version, DateTimeOffset ExpiresAt);

/// <summary>What a read of a source key found; <see cref="ETag"/> is <c>null</c> when the key has no blob yet.</summary>
public sealed record SourceSnapshot(SourceState? State, SourceClaim? Claim, string? ETag);

public enum ClaimStatus
{
    /// <summary>The claim was written; <see cref="ClaimResult.ETag"/> is the claim's ETag.</summary>
    Claimed,

    /// <summary>A later version holds or has completed the key.</summary>
    Superseded,

    /// <summary>An unexpired claim by another event with a lower or equal version is held.</summary>
    Busy,

    /// <summary>The conditional write lost a race: re-read and re-evaluate.</summary>
    Conflict,
}

public sealed record ClaimResult(ClaimStatus Status, string? ETag = null, SourceState? Previous = null);

/// <summary>What to do with a delivery given the state of its source key.</summary>
public enum SourceDisposition
{
    Proceed,
    Superseded,
    Busy,
    Unchanged,
}

/// <summary>The state transitions of spec 003 data-model "State transitions", as pure functions.</summary>
public static class SourceStateRules
{
    /// <summary>
    /// Superseded: a later version succeeded, or another event holds an unexpired claim with a greater
    /// version. Busy: another event holds an unexpired claim with a lower or equal version.
    /// </summary>
    public static SourceDisposition EvaluateClaim(
        SourceSnapshot snapshot, string eventId, long version, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.State is { } state && state.Version > version)
            return SourceDisposition.Superseded;

        if (snapshot.Claim is { } claim
            && !string.Equals(claim.EventId, eventId, StringComparison.Ordinal)
            && claim.ExpiresAt > now)
        {
            return claim.Version > version ? SourceDisposition.Superseded : SourceDisposition.Busy;
        }

        return SourceDisposition.Proceed;
    }

    /// <summary>
    /// <see cref="EvaluateClaim"/>, then the hash check against the <b>latest</b> successful version only:
    /// an equal hash to an older, superseded version falls through to <see cref="SourceDisposition.Proceed"/>.
    /// </summary>
    public static SourceDisposition Evaluate(
        SourceSnapshot snapshot, string eventId, long version, string fileHash, DateTimeOffset now)
    {
        var claimed = EvaluateClaim(snapshot, eventId, version, now);
        if (claimed != SourceDisposition.Proceed)
            return claimed;

        return snapshot.State is { } state && string.Equals(state.FileHash, fileHash, StringComparison.Ordinal)
            ? SourceDisposition.Unchanged
            : SourceDisposition.Proceed;
    }
}

/// <summary>
/// Idempotency state under <c>silver/_state/</c> (spec 003 R3.10): event markers, the per-source latest
/// success, and the claim that serialises concurrent versions. Every write that decides a race is
/// conditional on an ETag.
/// </summary>
public interface IProcessingStateStore
{
    /// <summary>Whether a marker exists for the inbound event id. Never writes.</summary>
    Task<bool> HasProcessedEventAsync(string eventId, CancellationToken cancellationToken = default);

    /// <summary>Reads the source key's state, claim and ETag. Never writes.</summary>
    Task<SourceSnapshot> GetSourceStateAsync(SourceIdentity source, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the claim with a conditional write against <paramref name="current"/>'s ETag. Reports
    /// <see cref="ClaimStatus.Superseded"/> or <see cref="ClaimStatus.Busy"/> without writing, and
    /// <see cref="ClaimStatus.Conflict"/> when the write lost a race.
    /// </summary>
    Task<ClaimResult> TryClaimAsync(
        SourceIdentity source, string eventId, long version, SourceSnapshot current,
        CancellationToken cancellationToken = default);

    /// <summary>Writes only the event marker, for a no-op delivery. Safe to repeat.</summary>
    Task RecordNoOpAsync(
        string eventId, SourceIdentity source, long version, string outcome,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the event marker, then replaces the source pointer with <paramref name="state"/> and no claim,
    /// <c>If-Match</c> <paramref name="claimETag"/>. Returns <c>false</c> when the pointer write lost the race.
    /// </summary>
    Task<bool> RecordSuccessAsync(
        string eventId, SourceIdentity source, SourceState state, string claimETag,
        CancellationToken cancellationToken = default);
}
