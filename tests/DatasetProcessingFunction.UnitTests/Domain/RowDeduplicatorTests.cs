using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.ValueObjects;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Domain;

/// <summary>T034: duplicates share (site, timestamp); identical ones collapse, conflicting ones all quarantine (research D9).</summary>
public sealed class RowDeduplicatorTests
{
    private static VendorSchemaMapping Mapping() => new()
    {
        VendorId = "vendor-abc",
        SchemaVersion = "v2",
        ColumnMappings =
        [
            new ColumnMapping("ts", "timestamp", "datetime", null),
            new ColumnMapping("sid", "site_id", "string", null),
            new ColumnMapping("pwr_kw", "power_w", "decimal", "kw_to_w"),
        ],
        RequiredFields = ["ts", "sid"],
    };

    private static RawRecord Row(int index, string ts, string sid, string pwr) =>
        new(index, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ts"] = ts,
            ["sid"] = sid,
            ["pwr_kw"] = pwr,
        });

    [Fact]
    public void Deduplicate_NoDuplicates_ReturnsEverythingUntouched()
    {
        var rows = new[] { Row(1, "2026-03-15T10:00:00Z", "s", "1"), Row(2, "2026-03-15T10:01:00Z", "s", "2") };

        var result = new RowDeduplicator().Deduplicate(rows, Mapping());

        result.Kept.Select(r => r.RowIndex).Should().Equal(1, 2);
        result.Conflicts.Should().BeEmpty();
        result.IdenticalDuplicates.Should().Be(0);
    }

    [Fact]
    public void Deduplicate_IdenticalDuplicates_KeepFirstAndCountTheRest()
    {
        var rows = new[]
        {
            Row(1, "2026-03-15T10:00:00Z", "s", "1"),
            Row(2, "2026-03-15T10:00:00Z", "s", "1"),
            Row(3, "2026-03-15T10:00:00Z", "s", "1"),
            Row(4, "2026-03-15T10:01:00Z", "s", "2"),
        };

        var result = new RowDeduplicator().Deduplicate(rows, Mapping());

        result.Kept.Select(r => r.RowIndex).Should().Equal(1, 4);
        result.IdenticalDuplicates.Should().Be(2);
        result.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Deduplicate_AnyValueDifference_QuarantinesEveryRowOfTheKeyAsDuplicateConflict()
    {
        var rows = new[]
        {
            Row(1, "2026-03-15T10:00:00Z", "s", "1"),
            Row(2, "2026-03-15T10:00:00Z", "s", "2"),
            Row(3, "2026-03-15T10:01:00Z", "s", "3"),
        };

        var result = new RowDeduplicator().Deduplicate(rows, Mapping());

        result.Kept.Select(r => r.RowIndex).Should().Equal(3);
        result.IdenticalDuplicates.Should().Be(0);
        result.Conflicts.Select(c => c.Row.RowIndex).Should().Equal(1, 2);
        result.Conflicts.Should().OnlyContain(c => c.Why.ReasonCode == ReasonCodes.DuplicateConflict);
        result.Conflicts.Select(c => c.Why.RowIndex).Should().Equal(0, 1);
    }

    [Fact]
    public void Deduplicate_TwoEqualPlusOneDifferent_IsWhollyConflicting()
    {
        var rows = new[]
        {
            Row(1, "2026-03-15T10:00:00Z", "s", "1"),
            Row(2, "2026-03-15T10:00:00Z", "s", "1"),
            Row(3, "2026-03-15T10:00:00Z", "s", "9"),
        };

        var result = new RowDeduplicator().Deduplicate(rows, Mapping());

        result.Kept.Should().BeEmpty();
        result.IdenticalDuplicates.Should().Be(0);
        result.Conflicts.Should().HaveCount(3);
    }

    [Fact]
    public void Deduplicate_SameTimestampDifferentSite_IsNotADuplicate()
    {
        var rows = new[] { Row(1, "2026-03-15T10:00:00Z", "a", "1"), Row(2, "2026-03-15T10:00:00Z", "b", "2") };

        var result = new RowDeduplicator().Deduplicate(rows, Mapping());

        result.Kept.Should().HaveCount(2);
        result.Conflicts.Should().BeEmpty();
    }

    [Fact]
    public void Deduplicate_SameInstantInDifferentNotation_IsTheSameKey()
    {
        var rows = new[] { Row(1, "2026-03-15T10:00:00Z", "s", "1"), Row(2, "2026-03-15T12:00:00+02:00", "s", "1") };

        var result = new RowDeduplicator().Deduplicate(rows, Mapping());

        result.Kept.Select(r => r.RowIndex).Should().Equal(1);
        result.IdenticalDuplicates.Should().Be(1);
    }

    [Fact]
    public void Deduplicate_IsIndependentOfRowOrder()
    {
        var rows = new[]
        {
            Row(1, "2026-03-15T10:00:00Z", "s", "1"),
            Row(2, "2026-03-15T10:00:00Z", "s", "1"),
            Row(3, "2026-03-15T10:01:00Z", "s", "1"),
            Row(4, "2026-03-15T10:01:00Z", "s", "2"),
            Row(5, "2026-03-15T10:02:00Z", "s", "5"),
        };
        var dedup = new RowDeduplicator();

        var forward = dedup.Deduplicate(rows, Mapping());
        var reversed = dedup.Deduplicate(rows.Reverse().ToList(), Mapping());

        reversed.Kept.Select(r => r.RowIndex).Should().Equal(forward.Kept.Select(r => r.RowIndex));
        reversed.Conflicts.Select(c => c.Row.RowIndex).Should().Equal(forward.Conflicts.Select(c => c.Row.RowIndex));
        reversed.IdenticalDuplicates.Should().Be(forward.IdenticalDuplicates);
        forward.Kept.Select(r => r.RowIndex).Should().Equal(1, 5);
        forward.Conflicts.Select(c => c.Row.RowIndex).Should().Equal(3, 4);
        forward.IdenticalDuplicates.Should().Be(1);
    }

    [Fact]
    public void Deduplicate_AccountsForEveryInputRow()
    {
        var rows = new[]
        {
            Row(1, "2026-03-15T10:00:00Z", "s", "1"),
            Row(2, "2026-03-15T10:00:00Z", "s", "1"),
            Row(3, "2026-03-15T10:01:00Z", "s", "1"),
            Row(4, "2026-03-15T10:01:00Z", "s", "2"),
        };

        var result = new RowDeduplicator().Deduplicate(rows, Mapping());

        (result.Kept.Count + result.Conflicts.Count + result.IdenticalDuplicates).Should().Be(rows.Length);
    }
}
