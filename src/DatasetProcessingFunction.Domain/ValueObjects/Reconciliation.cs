using DatasetProcessingFunction.Domain.Exceptions;

namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>
/// The four counts of one run. The invariant of FR-023 is
/// <c>accepted + rejected + identical duplicates = source rows</c>; a mismatch is a defect in the
/// service, never in the data, so <see cref="EnsureHolds"/> throws <see cref="InvariantViolationException"/>.
/// </summary>
public sealed record Reconciliation(int SourceRows, int Accepted, int Rejected, int IdenticalDuplicates)
{
    public bool Holds => Accepted + Rejected + IdenticalDuplicates == SourceRows;

    public static Reconciliation From(ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new Reconciliation(
            result.SourceRows, result.Accepted.Count, result.Rejected.Count, result.IdenticalDuplicates);
    }

    /// <exception cref="InvariantViolationException">The counts do not add up.</exception>
    public void EnsureHolds()
    {
        if (!Holds)
            throw new InvariantViolationException(this);
    }
}
