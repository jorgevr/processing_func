using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Domain.ValueObjects;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Domain;

public sealed class DataDatePartitionerTests
{
    private static readonly DateTimeOffset Ingested = new(2026, 3, 15, 10, 0, 0, TimeSpan.Zero);

    private static (int RowIndex, CanonicalRecord Record) Row(int index, DateTimeOffset ts) =>
        (index, new CanonicalRecord("s1", ts, Ingested, "d1", "v1", new Dictionary<string, object>()));

    private static DateTimeOffset Utc(int d, int h = 0, int m = 0, int s = 0) =>
        new(2026, 3, d, h, m, s, TimeSpan.Zero);

    [Fact]
    public void Partition_NDistinctDates_GivesNPartitions_OrderedByDate()
    {
        var result = new DataDatePartitioner().Partition(
            [Row(1, Utc(17, 8)), Row(2, Utc(15, 8)), Row(3, Utc(16, 8))]);

        result.Select(p => p.Date).Should().Equal(
            new DateOnly(2026, 3, 15), new DateOnly(2026, 3, 16), new DateOnly(2026, 3, 17));
        result.Should().OnlyContain(p => p.Records.Count == 1);
    }

    [Fact]
    public void Partition_LastSecondAndMidnightUtc_Split()
    {
        var result = new DataDatePartitioner().Partition(
            [Row(1, Utc(15, 23, 59, 59)), Row(2, Utc(16))]);

        result.Should().HaveCount(2);
        result[0].Date.Should().Be(new DateOnly(2026, 3, 15));
        result[1].Date.Should().Be(new DateOnly(2026, 3, 16));
    }

    [Fact]
    public void Partition_MixedOffsets_AreConvertedToUtcBeforeGrouping()
    {
        // 2026-03-15T23:30-02:00 is 2026-03-16T01:30Z; 2026-03-16T01:00+02:00 is 2026-03-15T23:00Z.
        var result = new DataDatePartitioner().Partition(
        [
            Row(1, new DateTimeOffset(2026, 3, 15, 23, 30, 0, TimeSpan.FromHours(-2))),
            Row(2, new DateTimeOffset(2026, 3, 16, 1, 0, 0, TimeSpan.FromHours(2))),
        ]);

        result.Should().HaveCount(2);
        result[0].Date.Should().Be(new DateOnly(2026, 3, 15));
        result[0].Records.Single().Timestamp.Should().Be(Utc(15, 23));
        result[1].Date.Should().Be(new DateOnly(2026, 3, 16));
    }

    [Fact]
    public void Partition_ShuffledInput_GivesIdenticalResult()
    {
        var rows = new List<(int, CanonicalRecord)>
        {
            Row(1, Utc(15, 9)), Row(2, Utc(16, 1)), Row(3, Utc(15, 8)),
            Row(4, Utc(16, 0)), Row(5, Utc(15, 8)), Row(6, Utc(17, 5)),
        };
        var shuffled = rows.OrderByDescending(r => r.Item1 % 3).ThenBy(r => r.Item1).ToList();
        var reversed = Enumerable.Reverse(rows).ToList();

        var partitioner = new DataDatePartitioner();
        var a = partitioner.Partition(rows);
        var b = partitioner.Partition(shuffled);
        var c = partitioner.Partition(reversed);

        Project(b).Should().Equal(Project(a));
        Project(c).Should().Equal(Project(a));
    }

    [Fact]
    public void Partition_RowsAreOrderedByTimestampThenSourceRowIndex()
    {
        var result = new DataDatePartitioner().Partition(
        [
            Row(5, Utc(15, 8)), Row(2, Utc(15, 9)), Row(3, Utc(15, 8)), Row(1, Utc(15, 7)),
        ]);

        var only = result.Should().ContainSingle().Subject;
        only.Records.Select(r => r.Timestamp.Hour).Should().Equal(7, 8, 8, 9);
    }

    [Fact]
    public void Partition_TieOnTimestamp_IsBrokenBySourceRowIndex()
    {
        var first = new CanonicalRecord("first", Utc(15, 8), Ingested, "d1", "v1", new Dictionary<string, object>());
        var second = new CanonicalRecord("second", Utc(15, 8), Ingested, "d1", "v1", new Dictionary<string, object>());

        var result = new DataDatePartitioner().Partition([(9, second), (4, first)]);

        result.Single().Records.Select(r => r.SiteId).Should().Equal("first", "second");
    }

    [Fact]
    public void Partition_NoRows_GivesNoPartitions() =>
        new DataDatePartitioner().Partition([]).Should().BeEmpty();

    private static IEnumerable<string> Project(IReadOnlyList<DataDatePartition> parts) =>
        parts.Select(p => $"{p.Date:yyyy-MM-dd}:" + string.Join(",", p.Records.Select(r => r.Timestamp.ToString("o"))));
}
