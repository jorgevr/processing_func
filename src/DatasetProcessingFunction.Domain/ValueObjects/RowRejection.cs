namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>
/// Why one source row was rejected (spec 003 data-model, R3.4). <paramref name="RowIndex"/> is
/// zero-based (research D8: the parser's one-based index minus one); <paramref name="ReasonCode"/>
/// is an open code matching <see cref="ReasonCodes.Pattern"/>.
/// </summary>
public sealed record RowRejection(
    int RowIndex,
    string ReasonCode,
    string? Field = null,
    string? Rule = null,
    string? Detail = null);
