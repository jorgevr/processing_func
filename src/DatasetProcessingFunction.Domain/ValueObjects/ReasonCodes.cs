using System.Text.RegularExpressions;

namespace DatasetProcessingFunction.Domain.ValueObjects;

/// <summary>
/// Quarantine reason codes (spec 003 R3.2). The vocabulary is OPEN: <c>quarantine-record.v1</c>
/// constrains a code by shape (<see cref="Pattern"/>), not by an enumeration, so a new code such as
/// <c>UNMAPPED_SCHEMA</c> flows through unchanged. The constants below are the codes defined today.
/// </summary>
public static partial class ReasonCodes
{
    /// <summary>The contract's shape for a reason code.</summary>
    public const string Pattern = "^[A-Z][A-Z0-9_]{2,63}$";

    public const string UnparseableCsv = "UNPARSEABLE_CSV";
    public const string UnsupportedEncoding = "UNSUPPORTED_ENCODING";
    public const string EmptyDataset = "EMPTY_DATASET";
    public const string SchemaValidationFailed = "SCHEMA_VALIDATION_FAILED";
    public const string MissingRequiredField = "MISSING_REQUIRED_FIELD";
    public const string TypeMismatch = "TYPE_MISMATCH";
    public const string ValueOutOfRange = "VALUE_OUT_OF_RANGE";
    public const string TimestampUnparseable = "TIMESTAMP_UNPARSEABLE";
    public const string TimestampOutOfRange = "TIMESTAMP_OUT_OF_RANGE";
    public const string DuplicateConflict = "DUPLICATE_CONFLICT";
    public const string UnmappedSchema = "UNMAPPED_SCHEMA";

    /// <summary>Rule name used for a timestamp that cannot be parsed.</summary>
    public const string TimestampParseRule = "TimestampParse";

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex ShapeRegex();

    /// <summary>Whether <paramref name="code"/> has the shape the contract accepts.</summary>
    public static bool IsWellFormed(string? code) => code is not null && ShapeRegex().IsMatch(code);

    /// <summary>
    /// Maps a validator rule name to its reason code. A rule with no specific code maps to
    /// <see cref="SchemaValidationFailed"/>.
    /// </summary>
    public static string FromRule(string rule) => rule switch
    {
        "RequiredField" => MissingRequiredField,
        "NumericParse" => TypeMismatch,
        "NumericRange" => ValueOutOfRange,
        TimestampParseRule => TimestampUnparseable,
        _ => SchemaValidationFailed,
    };
}
