namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>Whether the run produced silver or the whole file was quarantined (<c>outcome</c>).</summary>
public enum QualityOutcome
{
    Silver,
    QuarantinedFile,
}

/// <summary>Source-timezone basis of the accepted timestamps (<c>source_timezone_assumption</c>).</summary>
public enum TimezoneBasis
{
    /// <summary>No timestamp carried an offset: read as UTC.</summary>
    AssumedUtc,

    /// <summary>Every timestamp carried an explicit offset or <c>Z</c>.</summary>
    ExplicitOffset,

    /// <summary>Some did, some did not.</summary>
    Mixed,

    /// <summary>No accepted timestamps to judge, as for a file-level quarantine.</summary>
    NotApplicable,
}

/// <summary>Row counts of one run: <c>source = silver + quarantine + identicalDuplicates</c> when the source count is known.</summary>
public sealed record QualityCounts(int Source, int Silver, int Quarantine, int IdenticalDuplicates);

/// <summary>First and last accepted timestamp (UTC).</summary>
public sealed record ObservedRange(DateTimeOffset Start, DateTimeOffset End);

/// <summary>
/// The quality record of one dataset version (spec 003 data-model, R3.9, brief FR-11/FR-11a). Computed
/// by <c>QualityAssessor</c>: pure and deterministic, with no gap data (FR-045).
/// </summary>
public sealed record QualityAssessment(
    SourceIdentity Source,
    int Version,
    Guid CorrelationId,
    Guid EventId,
    string SourceClass,
    QualityOutcome Outcome,
    string? FileReasonCode,
    DateTimeOffset ProcessedAt,
    TimezoneBasis SourceTimezoneAssumption,
    QualityCounts Counts,
    IReadOnlyDictionary<string, int> QuarantineByReason,
    ObservedRange? ObservedRange,
    IReadOnlyList<DateOnly> Partitions,
    IReadOnlyList<SeriesQuality> Series);
