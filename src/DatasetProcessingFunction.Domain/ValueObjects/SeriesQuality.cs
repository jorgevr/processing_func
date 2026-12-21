namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>How the expected frequency of a series was established (<c>frequency_source</c>).</summary>
public enum FrequencySource
{
    Declared,
    Inferred,
    Undetermined,
}

/// <summary>
/// Quality of one mapped numeric column in silver (spec 003 R3.9, brief FR-11/FR-11a). A declared
/// frequency is any positive whole number of minutes; only the inferred one is snapped to a standard step.
/// </summary>
/// <param name="Name">Canonical field name.</param>
/// <param name="TimestampsPresent">Distinct accepted timestamps with a value in this column; blank cells do not count.</param>
/// <param name="BlankCellsAsNull">Blank cells of accepted rows written as null in this column (research D7).</param>
public sealed record SeriesQuality(
    string Name,
    FrequencySource FrequencySource,
    int? ExpectedFrequencyMinutes,
    int? InferredFrequencyMinutes,
    int? DeclaredFrequencyMinutes,
    double? MedianIntervalMinutes,
    bool FrequencyMismatch,
    int TimestampsPresent,
    int BlankCellsAsNull,
    int? TimestampsExpected,
    double? CompletenessRatio,
    string MappingVersion);
