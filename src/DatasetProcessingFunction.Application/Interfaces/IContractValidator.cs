namespace DatasetProcessingFunction.Application.Interfaces;

/// <summary>
/// Validates a JSON document against one vendored contract schema (ADR 0002, ADR 0004 rule 3).
/// One instance per schema: the schema is loaded eagerly when the validator is built, so a missing
/// or invalid vendored copy fails host start, not the first message. Used for outbound events,
/// <c>reason.json</c> and the quality record (spec 003); the inbound envelope keeps
/// <see cref="IDatasetEventValidator"/>, which adds the <c>type</c> check.
/// </summary>
public interface IContractValidator
{
    /// <summary>The <c>$id</c> of the schema this instance validates against.</summary>
    string SchemaId { get; }

    /// <summary>
    /// Validates <paramref name="rawJson"/>. Contract violations are returned, not thrown.
    /// </summary>
    /// <exception cref="System.Text.Json.JsonException"><paramref name="rawJson"/> is not well-formed JSON.</exception>
    ContractValidationResult Validate(string rawJson);
}

/// <summary>Outcome of <see cref="IContractValidator.Validate"/>.</summary>
public sealed record ContractValidationResult
{
    public bool IsValid { get; private init; }
    public IReadOnlyList<string> Errors { get; private init; } = [];

    public static ContractValidationResult Valid() => new() { IsValid = true };

    public static ContractValidationResult Invalid(IReadOnlyList<string> errors) =>
        new() { IsValid = false, Errors = errors };
}
