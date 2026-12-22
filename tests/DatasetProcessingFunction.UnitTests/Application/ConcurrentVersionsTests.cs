using System.Text.Json;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Events;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.UnitTests.Fakes;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Application;

/// <summary>
/// T096 (R3.10, R3.5): two versions of one source key handled at the same time, against the real state
/// store over a blob fake that honours ETags. Both interleavings are exercised: v2 claims first, and v1
/// claims first.
/// </summary>
public sealed class ConcurrentVersionsTests
{
    private readonly ProcessingRig _rig = new();

    private (ProcessDatasetCommand V1, ProcessDatasetCommand V2) Versions() => (
        _rig.Add(1, "aaa", ("2026-03-15", "1.0"), ("2026-03-15", "abc")),
        _rig.Add(2, "bbb", ("2026-03-16", "2.0"), ("2026-03-16", "3.0")));

    private static async Task<(TaskCompletionSource Reached, TaskCompletionSource Release)> Gate() =>
        await Task.FromResult((
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));

    private JsonElement Pointer()
    {
        var name = _rig.Blobs.Store.List("_state/sources/").Single();
        return JsonDocument.Parse(_rig.Blobs.Store.GetText(name)!).RootElement.Clone();
    }

    private void OnlyV2Survives()
    {
        ProcessingRig.SilverPartitions(_rig.Blobs.Store).Select(n => n.Split('/')[1])
            .Should().Equal("2026-03-16");
        var pointer = Pointer();
        pointer.GetProperty("version").GetInt64().Should().Be(2);
        pointer.GetProperty("file_hash").GetString().Should().Be("bbb");
        pointer.TryGetProperty("claim", out _).Should().BeFalse("the success write clears the claim");
    }

    [Fact]
    public async Task V2ClaimsFirst_V1IsSuperseded_WithNoOutput_AndItsMessageCompletes()
    {
        var (v1, v2) = Versions();
        var (reached, release) = await Gate();
        _rig.OnRead = async uri =>
        {
            if (uri.AbsoluteUri.Contains("_v1_", StringComparison.Ordinal))
            {
                reached.SetResult();
                await release.Task; // v1 has read the (empty) source state and waits before claiming
            }
        };

        var v1Task = Task.Run(() => _rig.Handler.Handle(v1, CancellationToken.None));
        await reached.Task;
        var v2Result = await _rig.Handler.Handle(v2, CancellationToken.None);
        release.SetResult();
        var v1Result = await v1Task;

        v2Result.Should().BeOfType<ProcessDatasetResult.Published>();
        v1Result.Should().Be(new ProcessDatasetResult.NoOp(NoOpCause.SupersededVersion));
        OnlyV2Survives();
        _rig.Published.Should().ContainSingle();
        _rig.Blobs.Quarantine.List().Should().BeEmpty("v1 was superseded before its first write");
        _rig.Blobs.Store.List("_quality/").Should().ContainSingle().Which.Should().EndWith("/v2.json");
        _rig.Blobs.Store.Exists($"_state/events/{v1.EventId}.json").Should().BeTrue();
    }

    [Fact]
    public async Task V1ClaimsFirst_V2GetsSourceBusy_AndSucceedsOnRedelivery()
    {
        var (v1, v2) = Versions();
        var (v1Publishing, releaseV1) = await Gate();
        var (v2Reading, releaseV2) = await Gate();
        _rig.OnRead = async uri =>
        {
            if (uri.AbsoluteUri.Contains("_v2_", StringComparison.Ordinal))
            {
                v2Reading.SetResult();
                await releaseV2.Task; // v2 has read the empty source state; v1 claims meanwhile
            }
        };
        _rig.OnPublish = async _ =>
        {
            if (!v1Publishing.Task.IsCompleted)
            {
                v1Publishing.SetResult();
                await releaseV1.Task; // v1 holds its claim, with its output written, until released
            }
        };

        var v2Task = Task.Run(() => _rig.Handler.Handle(v2, CancellationToken.None));
        await v2Reading.Task;
        var v1Task = Task.Run(() => _rig.Handler.Handle(v1, CancellationToken.None));
        await v1Publishing.Task;
        releaseV2.SetResult();

        var busy = async () => await v2Task;
        await busy.Should().ThrowAsync<SourceBusyException>("v1 holds an unexpired claim with a lower version");
        _rig.Published.Should().BeEmpty();
        Pointer().GetProperty("claim").GetProperty("event_id").GetString().Should().Be(v1.EventId);

        releaseV1.SetResult();
        (await v1Task).Should().BeOfType<ProcessDatasetResult.Published>();
        Pointer().GetProperty("version").GetInt64().Should().Be(1);

        _rig.OnPublish = null;
        _rig.OnRead = null;
        var redelivered = await _rig.Handler.Handle(v2, CancellationToken.None);

        redelivered.Should().BeOfType<ProcessDatasetResult.Published>();
        OnlyV2Survives();
    }

    [Fact]
    public async Task ClaimLostBetweenReadAndWrite_ReReadsAndReEvaluates_AndStillProceedsWhenNotSuperseded()
    {
        // v2 reads an empty key; a v1 run claims it, completes and succeeds before v2 writes its claim.
        var (v1, v2) = Versions();
        var (v2Reading, releaseV2) = await Gate();
        _rig.OnRead = async uri =>
        {
            if (uri.AbsoluteUri.Contains("_v2_", StringComparison.Ordinal))
            {
                v2Reading.SetResult();
                await releaseV2.Task;
            }
        };

        var v2Task = Task.Run(() => _rig.Handler.Handle(v2, CancellationToken.None));
        await v2Reading.Task;
        (await _rig.Handler.Handle(v1, CancellationToken.None)).Should().BeOfType<ProcessDatasetResult.Published>();
        releaseV2.SetResult();

        // v2's claim attempt used a stale (absent) ETag: it loses, re-reads v1's success and proceeds.
        (await v2Task).Should().BeOfType<ProcessDatasetResult.Published>();
        OnlyV2Survives();
    }
}
