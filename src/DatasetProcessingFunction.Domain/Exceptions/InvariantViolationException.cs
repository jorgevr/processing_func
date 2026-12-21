using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Domain.Exceptions;

/// <summary>
/// <c>accepted + rejected + identical duplicates ≠ source rows</c> (FR-023). A deterministic defect:
/// raised before any write and dead-lettered at once, never retried (spec 003 research D15).
/// </summary>
public sealed class InvariantViolationException : DeterministicDefectException
{
    public const string ReasonCode = "InvariantViolation";

    public int SourceRows { get; }
    public int Accepted { get; }
    public int Rejected { get; }
    public int IdenticalDuplicates { get; }

    public InvariantViolationException(Reconciliation counts)
        : base(ReasonCode,
            $"Row counts do not reconcile: accepted {counts.Accepted} + rejected {counts.Rejected} " +
            $"+ identical duplicates {counts.IdenticalDuplicates} != source rows {counts.SourceRows}.")
    {
        SourceRows = counts.SourceRows;
        Accepted = counts.Accepted;
        Rejected = counts.Rejected;
        IdenticalDuplicates = counts.IdenticalDuplicates;
    }
}
