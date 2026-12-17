namespace DatasetProcessingFunction.Domain.Exceptions;

/// <summary>
/// A <c>reason.json</c> that fails the vendored <c>quarantine-record.v1</c> contract. Raised by the
/// quarantine writer's <c>Prepare</c> before any blob is touched (spec 003 R3.2, research D15).
/// </summary>
public sealed class QuarantineRecordInvalidException : DeterministicDefectException
{
    public const string ReasonCode = "QuarantineRecordInvalid";

    public IReadOnlyList<string> Errors { get; }

    public QuarantineRecordInvalidException(IReadOnlyList<string> errors)
        : base(ReasonCode, $"The quarantine record does not satisfy quarantine-record.v1: {string.Join("; ", errors)}")
    {
        Errors = errors;
    }
}
