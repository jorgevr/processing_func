using System.Reflection;
using System.Text.Json;
using DatasetProcessingFunction.Application.Interfaces;

namespace DatasetProcessingFunction.Infrastructure.Contracts;

/// <summary>
/// Validates an inbound <c>solar.pvdaq.dataset.available.v1</c> CloudEvent envelope against the
/// vendored <c>contracts/dataset-available.v1.json</c> (R3.7, ADR 0002, ADR 0004 rule 3).
/// </summary>
/// <remarks>
/// R3.7b: the vendored schema is loaded, parsed and sanity-checked (readable, valid JSON Schema,
/// <c>$id</c> matches what this validator expects) eagerly, in the constructor — see
/// <see cref="DatasetAvailableEventValidator()"/>. Program.cs constructs this instance directly
/// (<c>new DatasetAvailableEventValidator()</c>) before registering it, so a missing, unreadable,
/// malformed or mismatched vendored copy fails host start with a clear message naming the schema
/// and the cause, instead of surfacing opaquely on the first inbound message.
/// </remarks>
public sealed class DatasetAvailableEventValidator : IDatasetEventValidator
{
    internal const string EmbeddedResourceName =
        "DatasetProcessingFunction.Infrastructure.Contracts.dataset-available.v1.json";

    /// <summary>
    /// The vendored schema's own declared <c>$id</c> — also the exact value the contract's
    /// <c>dataschema</c> field asserts via <c>const</c> (contracts/dataset-available.v1.json).
    /// Checked at load time so a vendored copy that is valid JSON Schema but is the wrong
    /// version, stale, or simply the wrong file is caught at startup, not accepted silently.
    /// </summary>
    internal const string ExpectedSchemaId =
        "https://github.com/jorgevr/anomalIA-app/contracts/dataset-available.v1.json";

    private readonly VendoredContractValidator _contract;

    /// <summary>
    /// Eager (R3.7b): the vendored schema is loaded, parsed and <c>$id</c>-checked here, in the
    /// constructor, by the shared <see cref="VendoredContractValidator"/> loader — not whenever
    /// <see cref="Validate"/> first runs. A missing, unreadable, malformed or mismatched copy throws
    /// <see cref="InvalidOperationException"/> naming the schema and the cause.
    /// </summary>
    public DatasetAvailableEventValidator()
    {
        _contract = LoadFromEmbeddedResource(typeof(DatasetAvailableEventValidator).Assembly, EmbeddedResourceName);
    }

    /// <summary>
    /// Exposed internally so tests can exercise the missing/unreadable/invalid-schema failure paths
    /// directly, with an intentionally wrong resource name or a throwing stream.
    /// </summary>
    internal static VendoredContractValidator LoadFromEmbeddedResource(Assembly assembly, string resourceName) =>
        VendoredContractValidator.FromEmbeddedResource(assembly, resourceName, ExpectedSchemaId);

    /// <summary>Reads <paramref name="stream"/> fully and builds the validator, for the same reason as above.</summary>
    internal static VendoredContractValidator LoadFromStream(Stream stream, string schemaSourceName) =>
        VendoredContractValidator.FromStream(stream, schemaSourceName, ExpectedSchemaId);

    /// <summary>Parses raw schema text and checks its <c>$id</c>, for the same reason as above.</summary>
    internal static VendoredContractValidator ParseAndValidate(string rawSchemaText, string schemaSourceName) =>
        new(schemaSourceName, rawSchemaText, ExpectedSchemaId);

    public DatasetEventValidationResult Validate(string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson); // throws JsonException on malformed JSON

        var actualType = document.RootElement.TryGetProperty("type", out var typeElement)
            && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;

        if (!string.Equals(actualType, IDatasetEventValidator.ExpectedType, StringComparison.Ordinal))
            return DatasetEventValidationResult.UnrecognizedType(actualType);

        var result = _contract.Validate(rawJson);
        return result.IsValid
            ? DatasetEventValidationResult.Valid()
            : DatasetEventValidationResult.Invalid(result.Errors);
    }
}
