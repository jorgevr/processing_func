using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Domain.Services;

public sealed class SchemaTransformer
{
    public IReadOnlyList<CanonicalRecord> Transform(
        IReadOnlyList<RawRecord> records,
        VendorSchemaMapping mapping,
        DateTimeOffset ingestionTime)
    {
        var result = new List<CanonicalRecord>(records.Count);

        foreach (var record in records)
        {
            var canonicalFields = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            string siteId = string.Empty;
            DateTimeOffset? timestamp = null;

            foreach (var colMap in mapping.ColumnMappings)
            {
                if (!record.Fields.TryGetValue(colMap.VendorColumn, out var rawValue))
                    continue;

                // A blank numeric cell is a missing value: no entry, so the Silver writer emits null (R3.4, D7).
                if (IsNumeric(colMap.DataType) && string.IsNullOrWhiteSpace(rawValue))
                    continue;

                object typedValue = ConvertField(rawValue, colMap.DataType, colMap.UnitConversion);
                canonicalFields[colMap.CanonicalField] = typedValue;

                if (colMap.CanonicalField.Equals("timestamp", StringComparison.OrdinalIgnoreCase)
                    && typedValue is DateTimeOffset dto)
                    timestamp = dto;

                if (colMap.CanonicalField.Equals("site_id", StringComparison.OrdinalIgnoreCase))
                    siteId = rawValue;
            }

            if (mapping.PassThroughUnmapped)
            {
                var mappedVendorCols = mapping.ColumnMappings
                    .Select(c => c.VendorColumn)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in record.Fields)
                {
                    if (!mappedVendorCols.Contains(key))
                        canonicalFields[key] = value;
                }
            }

            if (timestamp is null)
                throw new FormatException(
                    $"Row {record.RowIndex} has no value for the mapped 'timestamp' column; the data date cannot be derived.");

            result.Add(new CanonicalRecord(siteId, timestamp.Value, ingestionTime, string.Empty, mapping.SchemaVersion, canonicalFields));
        }

        return result;
    }

    /// <summary>
    /// Blank numeric cells of the <paramref name="accepted"/> rows by canonical field: the cells
    /// <see cref="Transform"/> writes as null (R3.4, research D7). Every mapped numeric column present in
    /// the file is listed, with 0 when it has no blanks; a column absent from the file has no cells to count.
    /// </summary>
    public IReadOnlyDictionary<string, int> CountBlankCells(
        IReadOnlyList<RawRecord> accepted, VendorSchemaMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentNullException.ThrowIfNull(mapping);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in mapping.ColumnMappings.Where(c => IsNumeric(c.DataType)))
        {
            var present = false;
            var blanks = 0;
            foreach (var record in accepted)
            {
                if (!record.Fields.TryGetValue(column.VendorColumn, out var raw))
                    continue;
                present = true;
                if (string.IsNullOrWhiteSpace(raw))
                    blanks++;
            }

            if (present)
                counts[column.CanonicalField] = blanks;
        }

        return counts;
    }

    internal static bool IsNumeric(string dataType) =>
        dataType.ToLowerInvariant() is "decimal" or "double" or "float" or "int" or "integer" or "long";

    private static object ConvertField(string rawValue, string dataType, string? unitConversion)
    {
        object typed = dataType.ToLowerInvariant() switch
        {
            "datetime" => ParseDateTime(rawValue),
            "decimal" or "double" or "float" => decimal.TryParse(rawValue,
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0m,
            "int" or "integer" or "long" => long.TryParse(rawValue, out var l) ? l : 0L,
            "bool" or "boolean" => bool.TryParse(rawValue, out var b) && b,
            _ => rawValue
        };

        if (unitConversion is not null && typed is decimal decVal)
            typed = ApplyUnitConversion(decVal, unitConversion);

        return typed;
    }

    private static DateTimeOffset ParseDateTime(string value)
    {
        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal |
            System.Globalization.DateTimeStyles.AdjustToUniversal, out var dto))
            return dto;
        throw new FormatException($"Timestamp '{value}' is not parseable; rows with such values are rejected before transformation.");
    }

    private static decimal ApplyUnitConversion(decimal value, string conversion) =>
        conversion.ToLowerInvariant() switch
        {
            "kw_to_w" => value * 1000m,
            "mw_to_w" => value * 1_000_000m,
            "kwh_to_wh" => value * 1000m,
            "mwh_to_wh" => value * 1_000_000m,
            _ => value
        };
}
