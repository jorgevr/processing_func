namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>Identity and context of one run, as the quality record states it.</summary>
public sealed record QualityRunInfo(
    SourceIdentity Source,
    int Version,
    Guid CorrelationId,
    Guid EventId,
    DateTimeOffset ProcessedAt,
    string MappingVersion);
