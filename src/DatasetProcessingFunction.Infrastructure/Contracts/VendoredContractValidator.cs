using System.Reflection;
using System.Text.Json;
using DatasetProcessingFunction.Application.Interfaces;
using Json.Schema;

namespace DatasetProcessingFunction.Infrastructure.Contracts;

/// <summary>
/// Generic <see cref="IContractValidator"/> over one vendored JSON Schema. Generalises the loading
/// and evaluation of <see cref="DatasetAvailableEventValidator"/> (which is unchanged) so the same
/// rules apply to every contract this service emits.
/// </summary>
/// <remarks>
/// The schema is read, parsed and checked in the constructor: an unreadable, malformed or
/// <c>$id</c>-less schema, or one whose <c>$id</c> is not the expected one, throws
/// <see cref="InvalidOperationException"/> naming the schema and the cause. Each instance parses into
/// its own <c>SchemaRegistry</c>, so several instances (and the inbound validator) can share an
/// <c>$id</c> without colliding in JsonSchema.Net's process-wide registry. <c>format</c> is treated as
/// an annotation, so no format-assertion package is involved.
/// </remarks>
public sealed class VendoredContractValidator : IContractValidator
{
    private readonly JsonSchema _schema;

    public string SchemaId { get; }

    /// <param name="schemaName">Name used in error messages (for example the file name).</param>
    /// <param name="schemaJson">The schema text.</param>
    /// <param name="expectedSchemaId">When set, the schema's <c>$id</c> must equal it.</param>
    public VendoredContractValidator(string schemaName, string schemaJson, string? expectedSchemaId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaName);

        if (string.IsNullOrWhiteSpace(schemaJson))
            throw new InvalidOperationException($"Vendored contract schema '{schemaName}' is empty.");

        try
        {
            _schema = JsonSchema.FromText(schemaJson, new BuildOptions { SchemaRegistry = new Json.Schema.SchemaRegistry() });
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Vendored contract schema '{schemaName}' is not a valid JSON Schema: {ex.Message}", ex);
        }

        // BaseUri is synthesised when $id is absent, so read the declared $id from the text itself.
        var actualId = DeclaredId(schemaJson);
        if (string.IsNullOrEmpty(actualId))
            throw new InvalidOperationException(
                $"Vendored contract schema '{schemaName}' declares no $id, so it cannot be identified.");

        if (expectedSchemaId is not null && !string.Equals(actualId, expectedSchemaId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Vendored contract schema '{schemaName}' has $id '{actualId}', but '{expectedSchemaId}' " +
                "was expected. The vendored copy may be stale, corrupted, or swapped for the wrong contract.");

        SchemaId = actualId;
    }

    private static string? DeclaredId(string schemaJson)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        return doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("$id", out var id)
            && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;
    }

    /// <summary>Loads the schema from an embedded resource of <paramref name="assembly"/>.</summary>
    public static VendoredContractValidator FromEmbeddedResource(
        Assembly assembly, string resourceName, string? expectedSchemaId = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"Vendored contract schema '{resourceName}' is missing: no embedded resource with " +
                $"that name exists in assembly '{assembly.GetName().Name}'.");

        return FromStream(stream, resourceName, expectedSchemaId);
    }

    /// <summary>Reads <paramref name="stream"/> fully and builds the validator from its text.</summary>
    public static VendoredContractValidator FromStream(
        Stream stream, string schemaName, string? expectedSchemaId = null)
    {
        string text;
        try
        {
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Vendored contract schema '{schemaName}' could not be read: {ex.Message}", ex);
        }

        return new VendoredContractValidator(schemaName, text, expectedSchemaId);
    }

    public ContractValidationResult Validate(string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson); // JsonException on malformed JSON

        var results = _schema.Evaluate(document.RootElement, new EvaluationOptions
        {
            OutputFormat = OutputFormat.List,
        });

        if (results.IsValid)
            return ContractValidationResult.Valid();

        var errors = Collect(results);
        return ContractValidationResult.Invalid(errors.Count > 0 ? errors : ["The document does not satisfy the schema."]);
    }

    // Root-level (InstanceLocation == "") details first: JsonSchema.Net's List output also reports
    // leaf failures inside a correctly-failing `not` branch, which are evaluation noise; every
    // genuine failure is already named at the root. Falls back to all details if none is at the root.
    private static List<string> Collect(EvaluationResults results)
    {
        var withErrors = (results.Details ?? []).Where(d => d.Errors is { Count: > 0 }).ToList();
        var root = withErrors.Where(d => d.InstanceLocation.ToString().Length == 0).ToList();

        return (root.Count > 0 ? root : withErrors)
            .SelectMany(d => d.Errors!.Select(e =>
            {
                var at = d.InstanceLocation.ToString();
                return at.Length == 0 ? $"{e.Key}: {e.Value}" : $"{at}: {e.Key}: {e.Value}";
            }))
            .ToList();
    }
}
