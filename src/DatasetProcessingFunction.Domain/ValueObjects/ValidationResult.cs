namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>A source row together with the reason it was rejected.</summary>
public sealed record RejectedRow(RawRecord Row, RowRejection Why);

/// <summary>
/// The whole file is unusable because no row is recoverable (a mapped column is absent from the
/// header). Used only at file scope (research D8).
/// </summary>
public sealed record FileRejection(string ReasonCode, string Detail);

/// <summary>
/// Outcome of validating one source file: a partition of its rows (spec 003 data-model, R3.4).
/// <see cref="SourceRows"/> is what the parser produced; the partition is
/// <see cref="Accepted"/> + <see cref="Rejected"/> + <see cref="IdenticalDuplicates"/>, and that sum
/// must equal <see cref="SourceRows"/> — <see cref="Reconciliation"/> checks it. A
/// <see cref="FileRejection"/> replaces the partition when no row is recoverable.
/// </summary>
public sealed record ValidationResult(
    int SourceRows,
    IReadOnlyList<RawRecord> Accepted,
    IReadOnlyList<RejectedRow> Rejected,
    int IdenticalDuplicates = 0,
    FileRejection? FileRejection = null)
{
    public int PassCount => Accepted.Count;

    public int FailCount => Rejected.Count;

    public static ValidationResult ForFile(int sourceRows, FileRejection rejection) =>
        new(sourceRows, [], [], 0, rejection);
}
