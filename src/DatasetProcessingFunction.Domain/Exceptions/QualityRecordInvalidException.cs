namespace DatasetProcessingFunction.Domain.Exceptions;

/// <summary>
/// A quality record that fails its schema. Raised in the <c>Prepare</c> step before the run's first
/// write (spec 003 R3.9, research D15): a deterministic defect, dead-lettered at once and never retried.
/// </summary>
public sealed class QualityRecordInvalidException : DeterministicDefectException
{
    public const string ReasonCode = "QualityRecordInvalid";

    public IReadOnlyList<string> Errors { get; }

    public QualityRecordInvalidException(IReadOnlyList<string> errors)
        : base(ReasonCode, $"The quality record does not satisfy quality-record.v1: {string.Join("; ", errors)}")
    {
        Errors = errors;
    }
}
