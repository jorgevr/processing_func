namespace DatasetProcessingFunction.Application.Commands;

/// <summary>Why a message ended without doing any work (spec 003 data-model).</summary>
public enum NoOpCause
{
    DuplicateEvent,
    UnchangedContent,
    SupersededVersion,
}

/// <summary>
/// Outcome of <see cref="ProcessDatasetCommand"/>: <see cref="Published"/>,
/// <see cref="QuarantinedFile"/> or <see cref="NoOp"/>. The function completes the message for
/// every outcome; failures are exceptions, not results (R3.3).
/// </summary>
public abstract record ProcessDatasetResult
{
    private ProcessDatasetResult()
    {
    }

    /// <summary>Silver written (possibly zero rows) and the downstream event published.</summary>
    public sealed record Published(int RecordCount, Uri SilverRoot, Uri? QualityUri = null) : ProcessDatasetResult;

    /// <summary>The whole file was unusable and went to quarantine; no downstream event.</summary>
    public sealed record QuarantinedFile(string ReasonCode, Uri? QualityUri = null) : ProcessDatasetResult;

    /// <summary>Nothing was written, for the stated <paramref name="Cause"/>.</summary>
    public sealed record NoOp(NoOpCause Cause) : ProcessDatasetResult;

    /// <summary>Transitional factory for a successful run; the handler adopts the full shape in later tasks.</summary>
    public static ProcessDatasetResult Ok(int recordsProcessed, Uri silverRoot) =>
        new Published(recordsProcessed, silverRoot);
}
