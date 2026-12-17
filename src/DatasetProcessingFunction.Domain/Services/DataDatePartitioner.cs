using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Domain.Services;

/// <summary>
/// Groups canonical records by the UTC calendar date of their timestamp (R3.5). The result does not
/// depend on input order: partitions are ordered by date and rows by (timestamp, source row index).
/// </summary>
public sealed class DataDatePartitioner
{
    public IReadOnlyList<DataDatePartition> Partition(
        IEnumerable<(int RowIndex, CanonicalRecord Record)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        return rows
            .GroupBy(r => DateOnly.FromDateTime(r.Record.Timestamp.UtcDateTime))
            .OrderBy(g => g.Key)
            .Select(g => new DataDatePartition(
                g.Key,
                g.OrderBy(r => r.Record.Timestamp.UtcDateTime)
                 .ThenBy(r => r.RowIndex)
                 .Select(r => r.Record)
                 .ToList()))
            .ToList();
    }
}
