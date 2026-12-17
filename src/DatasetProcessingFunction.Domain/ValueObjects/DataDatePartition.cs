namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>
/// The accepted rows of one UTC calendar day (the data date), ordered by (timestamp, source row
/// index) so equal input always gives equal output (spec 003 data-model, research D5/D6).
/// </summary>
public sealed record DataDatePartition(DateOnly Date, IReadOnlyList<CanonicalRecord> Records);
