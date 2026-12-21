namespace DatasetProcessingFunction.Domain.Exceptions;

/// <summary>
/// The source key is claimed by another event with a lower or equal version and the claim has not
/// expired (spec 003 FR-036b, R3.10). Transient: it is not a <see cref="DeterministicDefectException"/>.
/// The message is retried later; rescheduling (T104) lands separately, until then the broker redelivers it.
/// </summary>
public sealed class SourceBusyException : Exception
{
    public SourceBusyException(string datasetId, string sourceObjectId, string claimedByEventId, long claimedVersion)
        : base($"Source {sourceObjectId} of dataset {datasetId} is claimed by event {claimedByEventId} (version {claimedVersion}).")
    {
        DatasetId = datasetId;
        SourceObjectId = sourceObjectId;
        ClaimedByEventId = claimedByEventId;
        ClaimedVersion = claimedVersion;
    }

    public SourceBusyException(string message) : base(message)
    {
        DatasetId = SourceObjectId = ClaimedByEventId = string.Empty;
    }

    public string DatasetId { get; }
    public string SourceObjectId { get; }
    public string ClaimedByEventId { get; }
    public long ClaimedVersion { get; }
}
