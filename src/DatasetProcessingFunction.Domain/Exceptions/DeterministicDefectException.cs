namespace DatasetProcessingFunction.Domain.Exceptions;

/// <summary>
/// Base of the defects that retrying can never fix (spec 003 research D15): the function dead-letters
/// any subclass at once with <see cref="Reason"/> as the dead-letter reason, and never redelivers.
/// </summary>
public abstract class DeterministicDefectException : Exception
{
    protected DeterministicDefectException(string reason, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        Reason = reason;
    }

    /// <summary>Dead-letter reason code.</summary>
    public string Reason { get; }
}
