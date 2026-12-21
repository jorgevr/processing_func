using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.UnitTests.Fakes;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Application;

/// <summary>
/// T072 (R3.10, R3.5): markers are written last, a failed run leaves none, a newer version removes the
/// partitions the earlier one wrote, and a re-run of the same version reproduces its outputs.
/// </summary>
public sealed class IdempotencyOrderingTests
{
    private readonly ProcessingRig _rig = new();

    private static readonly (string, string)[] Day15 = [("2026-03-15", "10.0"), ("2026-03-15", "11.0")];

    private IReadOnlyList<string> Markers => _rig.Blobs.Store.List("_state/events/");

    private string? Pointer(ProcessDatasetCommand c) =>
        _rig.Blobs.Store.List("_state/sources/").SingleOrDefault() is { } name ? _rig.Blobs.Store.GetText(name) : null;

    [Fact]
    public async Task HappyPath_WritesTheMarkerAndPointer_AfterThePublish()
    {
        var cmd = _rig.Add(1, "aaa", Day15);
        _rig.OnPublish = _ =>
        {
            Markers.Should().BeEmpty("the marker is written after the outbound event");
            Pointer(cmd)!.Should().Contain("claim", "only the claim exists until success");
            return Task.CompletedTask;
        };

        var result = await _rig.Handler.Handle(cmd, CancellationToken.None);

        result.Should().BeOfType<ProcessDatasetResult.Published>();
        Markers.Should().ContainSingle();
        Pointer(cmd)!.Should().NotContain("claim").And.Contain("\"file_hash\": \"aaa\"");
    }

    [Fact]
    public async Task SourceReadFailure_LeavesNoMarker_AndNoPointer()
    {
        var cmd = _rig.Add(1, "aaa", Day15);
        _rig.OnRead = _ => throw new IOException("source read failed");

        var act = async () => await _rig.Handler.Handle(cmd, CancellationToken.None);

        await act.Should().ThrowAsync<IOException>();
        Markers.Should().BeEmpty();
        _rig.Blobs.Store.List("_state/sources/").Should().BeEmpty();
    }

    [Theory]
    [InlineData(".parquet")]      // silver
    [InlineData("rows.csv")]      // quarantine
    [InlineData("_quality/")]     // quality
    [InlineData("publish")]       // publish
    public async Task FailureAtAnyWrite_LeavesNoMarker_AndNoSuccessPointer_ThenRedeliveryCompletes(string failAt)
    {
        var cmd = _rig.Add(1, "aaa", ("2026-03-15", "10.0"), ("2026-03-15", "abc"));
        if (failAt == "publish") _rig.FailPublish = true;
        else
            _rig.Blobs.BeforeUpload = name =>
            {
                if (name.Contains(failAt, StringComparison.Ordinal)) throw new IOException($"{failAt} failed");
            };

        var act = async () => await _rig.Handler.Handle(cmd, CancellationToken.None);
        await act.Should().ThrowAsync<IOException>();

        Markers.Should().BeEmpty();
        Pointer(cmd)!.Should().Contain("claim").And.NotContain("\"file_hash\"");
        _rig.Published.Should().BeEmpty();

        _rig.FailPublish = false;
        _rig.Blobs.BeforeUpload = null;
        var redelivered = await _rig.Handler.Handle(cmd, CancellationToken.None);

        redelivered.Should().BeOfType<ProcessDatasetResult.Published>();
        Markers.Should().ContainSingle();
        _rig.Published.Should().ContainSingle();
    }

    [Fact]
    public async Task FailureAfterPublish_AndBeforeMarkers_RepublishesTheSameEventId_OnRedelivery()
    {
        var cmd = _rig.Add(1, "aaa", Day15);
        // the publish succeeds, then the marker write fails
        _rig.Blobs.BeforeUpload = name =>
        {
            if (name.StartsWith("_state/events/", StringComparison.Ordinal))
                throw new IOException("marker write failed");
        };

        var act = async () => await _rig.Handler.Handle(cmd, CancellationToken.None);
        await act.Should().ThrowAsync<IOException>();
        _rig.Published.Should().ContainSingle();
        Markers.Should().BeEmpty();

        _rig.Blobs.BeforeUpload = null;
        await _rig.Handler.Handle(cmd, CancellationToken.None);

        _rig.Published.Should().HaveCount(2);
        _rig.Published[1].Id.Should().Be(_rig.Published[0].Id);
        Markers.Should().ContainSingle();
    }

    [Fact]
    public async Task NewerVersion_RemovesThePartitionsTheEarlierOneWrote_AndKeepsTheOnesItRewrites()
    {
        var v1 = _rig.Add(1, "aaa", ("2026-03-15", "1.0"), ("2026-03-16", "2.0"));
        var v2 = _rig.Add(2, "bbb", ("2026-03-16", "3.0"), ("2026-03-17", "4.0"));

        await _rig.Handler.Handle(v1, CancellationToken.None);
        ProcessingRig.SilverPartitions(_rig.Blobs.Store).Should().HaveCount(2);
        await _rig.Handler.Handle(v2, CancellationToken.None);

        ProcessingRig.SilverPartitions(_rig.Blobs.Store).Select(n => n.Split('/')[1])
            .Should().BeEquivalentTo("2026-03-16", "2026-03-17");
    }

    [Fact]
    public async Task SameVersionTwice_GivesIdenticalOutputs_IgnoringOnlyTheTwoTimestamps()
    {
        // The first run writes everything and fails at the publish; the broker redelivers the same event.
        var cmd = _rig.Add(1, "aaa", ("2026-03-15", "1.0"), ("2026-03-15", "abc"), ("2026-03-16", "2.0"));
        _rig.FailPublish = true;
        var failing = async () => await _rig.Handler.Handle(cmd, CancellationToken.None);
        await failing.Should().ThrowAsync<IOException>();
        var before = Snapshot();

        _rig.FailPublish = false;
        _rig.Clock.Advance(TimeSpan.FromHours(1));
        await _rig.Handler.Handle(cmd, CancellationToken.None);
        var after = Snapshot();

        before.Keys.Where(k => !k.StartsWith("_state/", StringComparison.Ordinal))
            .Should().BeEquivalentTo(after.Keys.Where(k => !k.StartsWith("_state/", StringComparison.Ordinal)));
        foreach (var (name, bytes) in before)
        {
            if (name.StartsWith("_state/", StringComparison.Ordinal)) continue;
            Normalise(name, after[name]).Should().Equal(Normalise(name, bytes), $"{name} must be reproducible");
        }

        before.Keys.Should().Contain(k => k.EndsWith(".parquet")).And.Contain(k => k.Contains("/_quality/") || k.StartsWith("_quality/"))
            .And.Contain(k => k.StartsWith("quarantine:") && k.EndsWith("reason.json"));
    }

    private Dictionary<string, byte[]> Snapshot()
    {
        var all = new Dictionary<string, byte[]>();
        foreach (var n in _rig.Blobs.Store.List()) all[n] = _rig.Blobs.Store.Get(n)!.Content;
        foreach (var n in _rig.Blobs.Quarantine.List()) all["quarantine:" + n] = _rig.Blobs.Quarantine.Get(n)!.Content;
        return all;
    }

    // Only quarantined_at (reason.json) and processed_at (quality record) may differ between two runs.
    private static byte[] Normalise(string name, byte[] bytes)
    {
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        if (name.EndsWith("reason.json", StringComparison.Ordinal))
            text = System.Text.RegularExpressions.Regex.Replace(text, "\"quarantined_at\":\\s*\"[^\"]*\"", "\"quarantined_at\": \"-\"");
        else if (name.Contains("_quality/", StringComparison.Ordinal))
            text = System.Text.RegularExpressions.Regex.Replace(text, "\"processed_at\":\\s*\"[^\"]*\"", "\"processed_at\": \"-\"");
        else
            return bytes;
        return System.Text.Encoding.UTF8.GetBytes(text);
    }
}
