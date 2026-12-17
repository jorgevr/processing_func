using System.Globalization;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Domain.Services;

/// <summary>
/// Partitions the rows of a file into accepted and rejected ones (spec 003 R3.4, research D7/D8).
/// A row carries at most one rejection: the first failing rule, checked in a fixed order (required
/// fields, then timestamp, then numeric columns), so the outcome never depends on anything but the row.
/// A blank optional numeric cell is accepted as null, never rejected and never coerced to 0.
/// </summary>
public class DataQualityValidator
{
    private readonly TimeProvider _timeProvider;

    /// <param name="futureToleranceMinutes">
    /// A timestamp later than processing time plus this many minutes is <c>TIMESTAMP_OUT_OF_RANGE</c>
    /// (<c>FUTURE_TIMESTAMP_TOLERANCE_MINUTES</c>, default 0).
    /// </param>
    /// <param name="timeProvider">Clock for "processing time"; the system clock when omitted.</param>
    public DataQualityValidator(int futureToleranceMinutes = 0, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(futureToleranceMinutes);
        FutureToleranceMinutes = futureToleranceMinutes;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int FutureToleranceMinutes { get; }

    public virtual ValidationResult Validate(IReadOnlyList<RawRecord> records, VendorSchemaMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(mapping);

        if (records.Count == 0)
            return new ValidationResult(0, [], []);

        // Schema consistency — skipped in pass-through mode, where the dataset may have different
        // measurement columns than the mapping (e.g. PVDAQ combiner vs AC power). A column the
        // mapping needs but the header lacks leaves no recoverable row: a file-level rejection.
        if (!mapping.PassThroughUnmapped)
        {
            var header = records[0].Fields.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = mapping.ColumnMappings
                .Select(c => c.VendorColumn)
                .Where(c => !header.Contains(c))
                .ToList();
            if (missing.Count > 0)
            {
                return ValidationResult.ForFile(records.Count, new FileRejection(
                    ReasonCodes.SchemaValidationFailed,
                    $"Expected column(s) not found in dataset headers: {string.Join(", ", missing.Select(m => $"'{m}'"))}."));
            }
        }

        var timestampColumn = mapping.ColumnMappings
            .FirstOrDefault(c => c.CanonicalField.Equals("timestamp", StringComparison.OrdinalIgnoreCase))
            ?.VendorColumn;
        var numericColumns = mapping.ColumnMappings.Where(c => IsNumeric(c.DataType)).ToList();
        var latestAllowed = _timeProvider.GetUtcNow().AddMinutes(FutureToleranceMinutes);

        var accepted = new List<RawRecord>(records.Count);
        var rejected = new List<RejectedRow>();

        foreach (var record in records)
        {
            var why = Check(record, mapping, timestampColumn, numericColumns, latestAllowed);
            if (why is null)
                accepted.Add(record);
            else
                rejected.Add(new RejectedRow(record, why));
        }

        return new ValidationResult(records.Count, accepted, rejected);
    }

    private RowRejection? Check(
        RawRecord record,
        VendorSchemaMapping mapping,
        string? timestampColumn,
        List<ColumnMapping> numericColumns,
        DateTimeOffset latestAllowed)
    {
        var index = record.RowIndex - 1;

        foreach (var required in mapping.RequiredFields)
        {
            if (!record.Fields.TryGetValue(required, out var value) || string.IsNullOrWhiteSpace(value))
            {
                return new RowRejection(index, ReasonCodes.MissingRequiredField, required, "RequiredField",
                    $"Required field '{required}' is null or empty at row {record.RowIndex}.");
            }
        }

        if (timestampColumn is not null)
        {
            if (!record.Fields.TryGetValue(timestampColumn, out var raw) || string.IsNullOrWhiteSpace(raw))
            {
                return new RowRejection(index, ReasonCodes.MissingRequiredField, timestampColumn, "RequiredField",
                    $"Timestamp field '{timestampColumn}' is null or empty at row {record.RowIndex}.");
            }

            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp))
            {
                return new RowRejection(index, ReasonCodes.TimestampUnparseable, timestampColumn,
                    ReasonCodes.TimestampParseRule,
                    $"Timestamp field '{timestampColumn}' value '{raw}' is not a valid datetime at row {record.RowIndex}.");
            }

            if (timestamp > latestAllowed)
            {
                return new RowRejection(index, ReasonCodes.TimestampOutOfRange, timestampColumn, "TimestampRange",
                    $"Timestamp {timestamp:O} is later than the latest allowed {latestAllowed:O} at row {record.RowIndex}.");
            }

            if (mapping.EarliestTimestamp is { } earliest && timestamp < earliest)
            {
                return new RowRejection(index, ReasonCodes.TimestampOutOfRange, timestampColumn, "TimestampRange",
                    $"Timestamp {timestamp:O} is earlier than the earliest allowed {earliest:O} at row {record.RowIndex}.");
            }
        }

        foreach (var column in numericColumns)
        {
            // Absent column (pass-through) or blank cell: a missing optional value, accepted as null.
            if (!record.Fields.TryGetValue(column.VendorColumn, out var raw) || string.IsNullOrWhiteSpace(raw))
                continue;

            if (!decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var number))
            {
                return new RowRejection(index, ReasonCodes.TypeMismatch, column.VendorColumn, "NumericParse",
                    $"Field '{column.VendorColumn}' value '{raw}' is not a valid number at row {record.RowIndex}.");
            }

            if (column.MinValue.HasValue && number < column.MinValue.Value)
            {
                return new RowRejection(index, ReasonCodes.ValueOutOfRange, column.VendorColumn, "NumericRange",
                    $"Field '{column.VendorColumn}' value {number} is below minimum {column.MinValue.Value} at row {record.RowIndex}.");
            }

            if (column.MaxValue.HasValue && number > column.MaxValue.Value)
            {
                return new RowRejection(index, ReasonCodes.ValueOutOfRange, column.VendorColumn, "NumericRange",
                    $"Field '{column.VendorColumn}' value {number} exceeds maximum {column.MaxValue.Value} at row {record.RowIndex}.");
            }
        }

        return null;
    }

    private static bool IsNumeric(string dataType) =>
        dataType.Equals("decimal", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("double", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("float", StringComparison.OrdinalIgnoreCase);
}
