using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Application.Interfaces;

/// <summary>
/// Outcome of a silver write: the blob URI of the <c>{dataset_id}/</c> prefix (the contract's
/// partition root, always ending in <c>/</c> so relative blob paths resolve beneath it), the data
/// dates written, and the total rows written.
/// </summary>
public sealed record SilverWriteResult(Uri RootUri, IReadOnlyList<DateOnly> Partitions, int RecordCount);

/// <summary>Writes canonical records to the <c>silver</c> storage layer as Parquet (ADR 0001).</summary>
public interface ISilverWriter
{
    /// <summary>
    /// Writes one Parquet object per data-date partition, named
    /// <c>{dataset_id}/{yyyy-MM-dd}/{source_object_id}.parquet</c>, replacing only this source's
    /// own object for each date. Objects for dates in <paramref name="previousPartitions"/> that
    /// are not in <paramref name="partitions"/> are deleted after the new ones are written. Zero
    /// partitions write nothing but still delete the stale objects. The Parquet schema is built
    /// dynamically from <paramref name="mapping"/> (FR-017b).
    /// </summary>
    Task<SilverWriteResult> WriteAsync(
        SourceIdentity source,
        IReadOnlyList<DataDatePartition> partitions,
        IReadOnlyList<DateOnly> previousPartitions,
        VendorSchemaMapping mapping,
        CancellationToken cancellationToken = default);
}
