namespace DatasetProcessingFunction.Domain.Exceptions;

/// <summary>
/// An outbound <c>dataset-validated</c> event that fails its contract. Raised in the <c>Prepare</c> step before
/// the run's first write (spec 003 R3.9, research D15): a deterministic defect, dead-lettered at once, never retried.
/// </summary>
public sealed class OutboundEventInvalidException : DeterministicDefectException
{
    public const string ReasonCode = "OutboundEventInvalid";

    public IReadOnlyList<string> Errors { get; }

    public OutboundEventInvalidException(IReadOnlyList<string> errors)
        : base(ReasonCode, $"The outbound event does not satisfy dataset-validated.v1: {string.Join("; ", errors)}")
    {
        Errors = errors;
    }
}
