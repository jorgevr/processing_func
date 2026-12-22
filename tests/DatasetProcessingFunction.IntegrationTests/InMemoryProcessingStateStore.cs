using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.IntegrationTests;

/// <summary>An ETag-honouring in-memory <see cref="IProcessingStateStore"/> for suites that do not test state itself.</summary>
internal sealed class InMemoryProcessingStateStore : IProcessingStateStore
{
    private readonly object _gate = new();
    private readonly HashSet<string> _events = [];
    private readonly Dictionary<string, (SourceState? State, SourceClaim? Claim, long ETag)> _sources = [];
    private long _etags;

    public int MarkerCount
    {
        get { lock (_gate) return _events.Count; }
    }

    public Task<bool> HasProcessedEventAsync(string eventId, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_events.Contains(eventId));
    }

    public Task<SourceSnapshot> GetSourceStateAsync(SourceIdentity source, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult(_sources.TryGetValue(source.SourceObjectId, out var e)
                ? new SourceSnapshot(e.State, e.Claim, e.ETag.ToString())
                : new SourceSnapshot(null, null, null));
    }

    public Task<ClaimResult> TryClaimAsync(
        SourceIdentity source, string eventId, long version, SourceSnapshot current,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            switch (SourceStateRules.EvaluateClaim(current, eventId, version, DateTimeOffset.UtcNow))
            {
                case SourceDisposition.Superseded: return Task.FromResult(new ClaimResult(ClaimStatus.Superseded));
                case SourceDisposition.Busy: return Task.FromResult(new ClaimResult(ClaimStatus.Busy));
            }

            var existing = _sources.TryGetValue(source.SourceObjectId, out var e) ? e.ETag.ToString() : null;
            if (existing != current.ETag)
                return Task.FromResult(new ClaimResult(ClaimStatus.Conflict));

            var etag = ++_etags;
            _sources[source.SourceObjectId] = (current.State, new SourceClaim(eventId, version, DateTimeOffset.UtcNow.AddMinutes(5)), etag);
            return Task.FromResult(new ClaimResult(ClaimStatus.Claimed, etag.ToString(), current.State));
        }
    }

    public Task RecordNoOpAsync(
        string eventId, SourceIdentity source, long version, string outcome, CancellationToken cancellationToken = default)
    {
        lock (_gate) _events.Add(eventId);
        return Task.CompletedTask;
    }

    public Task<bool> RecordSuccessAsync(
        string eventId, SourceIdentity source, SourceState state, string claimETag,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _events.Add(eventId);
            if (!_sources.TryGetValue(source.SourceObjectId, out var e) || e.ETag.ToString() != claimETag)
                return Task.FromResult(false);
            _sources[source.SourceObjectId] = (state, null, ++_etags);
            return Task.FromResult(true);
        }
    }
}
