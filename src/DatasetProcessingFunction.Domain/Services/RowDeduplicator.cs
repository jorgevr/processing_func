using System.Globalization;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Domain.Services;

/// <summary>Outcome of <see cref="RowDeduplicator.Deduplicate"/>: kept rows, conflicting rows and the identical-duplicate count.</summary>
public sealed record DeduplicationResult(
    IReadOnlyList<RawRecord> Kept,
    IReadOnlyList<RejectedRow> Conflicts,
    int IdenticalDuplicates);

/// <summary>
/// Rows sharing (site, timestamp) are duplicates (spec 003 research D9). Within a key, rows identical in
/// every value keep the first and count the rest; any difference quarantines <b>every</b> row of the key
/// as <c>DUPLICATE_CONFLICT</c>. Choosing a winner among conflicting readings would be arbitrary, so the
/// result never depends on row order.
/// </summary>
public sealed class RowDeduplicator
{
    public DeduplicationResult Deduplicate(IReadOnlyList<RawRecord> accepted, VendorSchemaMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentNullException.ThrowIfNull(mapping);

        var timestampColumn = ColumnFor(mapping, "timestamp");
        if (timestampColumn is null)
            return new DeduplicationResult(accepted, [], 0);

        var siteColumn = ColumnFor(mapping, "site_id");
        var valueColumns = mapping.ColumnMappings.Select(c => c.VendorColumn).ToList();

        var kept = new List<RawRecord>();
        var conflicts = new List<RejectedRow>();
        var identical = 0;

        var groups = accepted
            .OrderBy(r => r.RowIndex)
            .GroupBy(r => (Site: siteColumn is null ? string.Empty : Value(r, siteColumn).Trim(),
                           At: Instant(Value(r, timestampColumn))));

        foreach (var group in groups)
        {
            var rows = group.ToList();
            var signatures = rows.Select(r => Signature(r, valueColumns, timestampColumn, mapping.PassThroughUnmapped)).Distinct().Count();

            if (signatures == 1)
            {
                kept.Add(rows[0]);
                identical += rows.Count - 1;
                continue;
            }

            foreach (var row in rows)
            {
                conflicts.Add(new RejectedRow(row, new RowRejection(
                    row.RowIndex - 1, ReasonCodes.DuplicateConflict, timestampColumn, "DuplicateConflict",
                    $"{rows.Count} rows share site '{group.Key.Site}' and timestamp {group.Key.At:O} with differing values.")));
            }
        }

        return new DeduplicationResult(
            kept.OrderBy(r => r.RowIndex).ToList(),
            conflicts.OrderBy(c => c.Row.RowIndex).ToList(),
            identical);
    }

    private static string? ColumnFor(VendorSchemaMapping mapping, string canonicalField) =>
        mapping.ColumnMappings
            .FirstOrDefault(c => c.CanonicalField.Equals(canonicalField, StringComparison.OrdinalIgnoreCase))
            ?.VendorColumn;

    private static string Value(RawRecord record, string column) =>
        record.Fields.TryGetValue(column, out var value) ? value : string.Empty;

    // Rows reaching here passed validation, so the timestamp parses; the fallback keeps the key total.
    private static DateTimeOffset Instant(string raw) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;

    // The timestamp is compared as an instant, so the same moment in two notations is the same value.
    private static string Signature(
        RawRecord record, IReadOnlyList<string> valueColumns, string timestampColumn, bool passThrough)
    {
        IEnumerable<KeyValuePair<string, string>> fields = passThrough
            ? record.Fields
            : valueColumns.Select(c => new KeyValuePair<string, string>(c, Value(record, c)));

        return string.Join('', fields
            .OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .Select(f => $"{f.Key.ToLowerInvariant()}" +
                (f.Key.Equals(timestampColumn, StringComparison.OrdinalIgnoreCase)
                    ? Instant(f.Value).ToString("O", CultureInfo.InvariantCulture)
                    : f.Value.Trim())));
    }
}
