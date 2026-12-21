using System.Text.Json;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.ValueObjects;
using DatasetProcessingFunction.Infrastructure.Storage;
using DatasetProcessingFunction.UnitTests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DatasetProcessingFunction.UnitTests.Infrastructure;

/// <summary>T070 (R3.10): event markers, per-source state with ETag, and the claim, over a fake that honours ETags.</summary>
public sealed class BlobProcessingStateStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 15, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(300);
    private const string EventA = "3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04";
    private const string EventB = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";

    private static SourceIdentity Source() => new(9068, "ac_power", "https://oedi.example/9068/ac_power.csv", "PVDAQ");

    private readonly StateBlobFake _blobs = new();
    private readonly MutableTimeProvider _clock = new(T0);

    private BlobProcessingStateStore NewStore() =>
        new(_blobs.Service, StateBlobFake.ContainerName, Lease, _clock, StateBlobFake.Pipelines(),
            NullLogger<BlobProcessingStateStore>.Instance);

    private string SourceBlob => $"_state/sources/9068_ac_power/{Source().SourceObjectId}.json";

    private static SourceState State(long version, string hash = "h1", string eventId = EventA) =>
        new(version, hash, "unknown", "v1", "silver", eventId, [new DateOnly(2026, 3, 15)], T0);

    // ---- event marker ----

    [Fact]
    public async Task EventMarker_IsAbsentUntilWritten_ThenFound()
    {
        var store = NewStore();

        (await store.HasProcessedEventAsync(EventA)).Should().BeFalse();
        await store.RecordNoOpAsync(EventA, Source(), 1, "unchanged_content");

        (await store.HasProcessedEventAsync(EventA)).Should().BeTrue();
        (await store.HasProcessedEventAsync(EventB)).Should().BeFalse();
    }

    [Fact]
    public async Task EventMarker_HasTheDocumentedShape_AndIsWrittenTwiceWithoutError()
    {
        var store = NewStore();

        await store.RecordNoOpAsync(EventA, Source(), 4, "superseded_version");
        await store.RecordNoOpAsync(EventA, Source(), 4, "superseded_version");

        using var doc = JsonDocument.Parse(_blobs.Store.GetText($"_state/events/{EventA}.json")!);
        var r = doc.RootElement;
        r.GetProperty("event_id").GetString().Should().Be(EventA);
        r.GetProperty("source_object_id").GetString().Should().Be(Source().SourceObjectId);
        r.GetProperty("version").GetInt64().Should().Be(4);
        r.GetProperty("outcome").GetString().Should().Be("superseded_version");
        r.GetProperty("recorded_at").GetString().Should().StartWith("2026-03-15T10:00:00");
    }

    // ---- source state ----

    [Fact]
    public async Task Read_OfAnUnknownSource_IsEmpty_AndWritesNothing()
    {
        var snapshot = await NewStore().GetSourceStateAsync(Source());

        snapshot.State.Should().BeNull();
        snapshot.Claim.Should().BeNull();
        snapshot.ETag.Should().BeNull();
        _blobs.Writes.Should().Be(0);
        _blobs.Store.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task Success_ReplacesThePointer_WithIfMatch_AndClearsTheClaim()
    {
        var store = NewStore();
        var empty = await store.GetSourceStateAsync(Source());
        var claim = await store.TryClaimAsync(Source(), EventA, 1, empty);

        claim.Status.Should().Be(ClaimStatus.Claimed);
        var recorded = await store.RecordSuccessAsync(EventA, Source(), State(1), claim.ETag!);

        recorded.Should().BeTrue();
        var snapshot = await store.GetSourceStateAsync(Source());
        snapshot.Claim.Should().BeNull();
        snapshot.State.Should().BeEquivalentTo(State(1));
        snapshot.ETag.Should().NotBe(claim.ETag);
        (await store.HasProcessedEventAsync(EventA)).Should().BeTrue();
        using var doc = JsonDocument.Parse(_blobs.Store.GetText(SourceBlob)!);
        doc.RootElement.TryGetProperty("claim", out _).Should().BeFalse();
        doc.RootElement.GetProperty("partitions")[0].GetString().Should().Be("2026-03-15");
    }

    [Fact]
    public async Task Success_WithAStaleETag_ReportsAConflict_AndLeavesThePointerAlone()
    {
        var store = NewStore();
        var claim = await store.TryClaimAsync(Source(), EventA, 1, await store.GetSourceStateAsync(Source()));
        // another writer replaces the blob between the claim and the success write
        _blobs.Store.Put(SourceBlob, _blobs.Store.GetText(SourceBlob)!);

        var recorded = await store.RecordSuccessAsync(EventA, Source(), State(1), claim.ETag!);

        recorded.Should().BeFalse();
        (await store.GetSourceStateAsync(Source())).State.Should().BeNull();
    }

    // ---- claim ----

    [Fact]
    public async Task Claim_OnAFreshKey_IsTaken_WithAnExpiryOfNowPlusTheLease()
    {
        var store = NewStore();

        var result = await store.TryClaimAsync(Source(), EventA, 2, await store.GetSourceStateAsync(Source()));

        result.Status.Should().Be(ClaimStatus.Claimed);
        var snapshot = await store.GetSourceStateAsync(Source());
        snapshot.Claim.Should().Be(new SourceClaim(EventA, 2, T0 + Lease));
        snapshot.ETag.Should().Be(result.ETag);
    }

    [Fact]
    public async Task Claim_KeepsTheLatestSuccessRecord_AndReturnsItAsPrevious()
    {
        var store = NewStore();
        var first = await store.TryClaimAsync(Source(), EventA, 1, await store.GetSourceStateAsync(Source()));
        await store.RecordSuccessAsync(EventA, Source(), State(1), first.ETag!);

        var second = await store.TryClaimAsync(Source(), EventB, 2, await store.GetSourceStateAsync(Source()));

        second.Status.Should().Be(ClaimStatus.Claimed);
        second.Previous.Should().BeEquivalentTo(State(1));
        (await store.GetSourceStateAsync(Source())).State.Should().BeEquivalentTo(State(1));
    }

    [Fact]
    public async Task Claim_ByTheSameEventAgain_IsRetaken()
    {
        var store = NewStore();
        await store.TryClaimAsync(Source(), EventA, 1, await store.GetSourceStateAsync(Source()));

        var again = await store.TryClaimAsync(Source(), EventA, 1, await store.GetSourceStateAsync(Source()));

        again.Status.Should().Be(ClaimStatus.Claimed);
    }

    [Fact]
    public async Task Claim_ThatExpired_IsTakenOver()
    {
        var store = NewStore();
        await store.TryClaimAsync(Source(), EventA, 1, await store.GetSourceStateAsync(Source()));
        _clock.Advance(Lease + TimeSpan.FromSeconds(1));

        var result = await store.TryClaimAsync(Source(), EventB, 2, await store.GetSourceStateAsync(Source()));

        result.Status.Should().Be(ClaimStatus.Claimed);
        (await store.GetSourceStateAsync(Source())).Claim!.EventId.Should().Be(EventB);
    }

    [Fact]
    public async Task Claim_UnexpiredByAnotherEvent_WithALowerOrEqualVersion_IsBusy_AndNothingIsWritten()
    {
        var store = NewStore();
        await store.TryClaimAsync(Source(), EventA, 1, await store.GetSourceStateAsync(Source()));
        var writes = _blobs.Writes;

        var result = await store.TryClaimAsync(Source(), EventB, 2, await store.GetSourceStateAsync(Source()));

        result.Status.Should().Be(ClaimStatus.Busy);
        _blobs.Writes.Should().Be(writes);
    }

    [Fact]
    public async Task Claim_UnexpiredByAnotherEvent_WithAGreaterVersion_IsSuperseded()
    {
        var store = NewStore();
        await store.TryClaimAsync(Source(), EventA, 3, await store.GetSourceStateAsync(Source()));

        var result = await store.TryClaimAsync(Source(), EventB, 2, await store.GetSourceStateAsync(Source()));

        result.Status.Should().Be(ClaimStatus.Superseded);
    }

    [Fact]
    public async Task Claim_WhenALaterVersionAlreadySucceeded_IsSuperseded()
    {
        var store = NewStore();
        var c = await store.TryClaimAsync(Source(), EventA, 3, await store.GetSourceStateAsync(Source()));
        await store.RecordSuccessAsync(EventA, Source(), State(3), c.ETag!);

        var result = await store.TryClaimAsync(Source(), EventB, 2, await store.GetSourceStateAsync(Source()));

        result.Status.Should().Be(ClaimStatus.Superseded);
    }

    [Fact]
    public async Task Claim_LostRace_SurfacesAConflict_TheCallerCanReRead()
    {
        var store = NewStore();
        var stale = await store.GetSourceStateAsync(Source());
        // someone else claims the key after our read and before our write
        var other = NewStore();
        await other.TryClaimAsync(Source(), EventB, 2, await other.GetSourceStateAsync(Source()));

        var result = await store.TryClaimAsync(Source(), EventA, 1, stale);

        result.Status.Should().Be(ClaimStatus.Conflict);
        var reread = await store.GetSourceStateAsync(Source());
        reread.Claim!.EventId.Should().Be(EventB);
    }

    [Fact]
    public async Task Claim_LostRace_OnAnExistingPointer_SurfacesAConflict()
    {
        var store = NewStore();
        var c = await store.TryClaimAsync(Source(), EventA, 1, await store.GetSourceStateAsync(Source()));
        await store.RecordSuccessAsync(EventA, Source(), State(1), c.ETag!);
        var stale = await store.GetSourceStateAsync(Source());
        _blobs.Store.Put(SourceBlob, _blobs.Store.GetText(SourceBlob)!); // ETag moves

        var result = await store.TryClaimAsync(Source(), EventB, 2, stale);

        result.Status.Should().Be(ClaimStatus.Conflict);
    }
}
