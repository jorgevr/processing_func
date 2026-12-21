using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.ValueObjects;
using FluentAssertions;

namespace DatasetProcessingFunction.UnitTests.Domain;

/// <summary>T035: accepted + rejected + identical duplicates = source rows (FR-023, R3.4).</summary>
public sealed class ReconciliationTests
{
    [Theory]
    [InlineData(10, 10, 0, 0)]
    [InlineData(10, 6, 3, 1)]
    [InlineData(10, 0, 10, 0)]
    [InlineData(0, 0, 0, 0)]
    public void EnsureHolds_WhenTheCountsAddUp_Passes(int source, int accepted, int rejected, int duplicates)
    {
        var reconciliation = new Reconciliation(source, accepted, rejected, duplicates);

        reconciliation.Holds.Should().BeTrue();
        reconciliation.Invoking(r => r.EnsureHolds()).Should().NotThrow();
    }

    [Theory]
    [InlineData(10, 9, 0, 0)]
    [InlineData(10, 6, 3, 2)]
    [InlineData(10, 10, 1, 0)]
    public void EnsureHolds_OnAnyMismatch_ThrowsCarryingTheFourCounts(int source, int accepted, int rejected, int duplicates)
    {
        var reconciliation = new Reconciliation(source, accepted, rejected, duplicates);

        reconciliation.Holds.Should().BeFalse();
        var thrown = reconciliation.Invoking(r => r.EnsureHolds()).Should().Throw<InvariantViolationException>().Which;
        thrown.SourceRows.Should().Be(source);
        thrown.Accepted.Should().Be(accepted);
        thrown.Rejected.Should().Be(rejected);
        thrown.IdenticalDuplicates.Should().Be(duplicates);
        thrown.Reason.Should().Be("InvariantViolation");
        thrown.Should().BeAssignableTo<DeterministicDefectException>();
    }
}
