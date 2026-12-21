using System.Globalization;
using DatasetProcessingFunction.Domain.Models;
using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Domain.Services;

/// <summary>
/// Builds the quality record of one dataset version (spec 003 R3.9, brief FR-11/FR-11a). Pure and
/// deterministic: no I/O, no clock, no network and no AI/ML dependency (FR-042); gaps are out of scope (FR-045).
/// </summary>
public sealed class QualityAssessor
{
    public const string HistoricalStatic = "historical-static";
    public const string LiveRecoverable = "live-recoverable";

    /// <summary>The standard steps an inferred frequency is snapped to.</summary>
    private static readonly int[] StandardSteps = [1, 5, 10, 15, 30, 60];

    private const int MinimumTimestamps = 3;

    private readonly Func<string, string> _sourceClassFor;

    /// <param name="sourceClassFor">Source class by vendor id; every vendor is <c>historical-static</c> when omitted.</param>
    public QualityAssessor(Func<string, string>? sourceClassFor = null)
    {
        _sourceClassFor = sourceClassFor ?? (_ => HistoricalStatic);
    }

    /// <summary>Assesses a run that reached silver (possibly with zero accepted rows).</summary>
    /// <param name="blankCells">Blank cells of accepted rows by canonical field (<see cref="SchemaTransformer.CountBlankCells"/>).</param>
    public QualityAssessment Assess(
        QualityRunInfo run,
        VendorSchemaMapping mapping,
        ValidationResult validation,
        IReadOnlyList<DataDatePartition> partitions,
        IReadOnlyDictionary<string, int> blankCells)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(validation);
        ArgumentNullException.ThrowIfNull(partitions);
        ArgumentNullException.ThrowIfNull(blankCells);

        var records = partitions.SelectMany(p => p.Records).ToList();

        var byReason = validation.Rejected
            .GroupBy(r => r.Why.ReasonCode, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        ObservedRange? range = records.Count == 0
            ? null
            : new ObservedRange(
                new DateTimeOffset(records.Min(r => r.Timestamp.UtcDateTime), TimeSpan.Zero),
                new DateTimeOffset(records.Max(r => r.Timestamp.UtcDateTime), TimeSpan.Zero));

        return new QualityAssessment(
            run.Source,
            run.Version,
            run.CorrelationId,
            run.EventId,
            _sourceClassFor(run.Source.SourceVendor),
            QualityOutcome.Silver,
            FileReasonCode: null,
            run.ProcessedAt,
            TimezoneOf(validation.Accepted, mapping),
            new QualityCounts(
                validation.SourceRows, validation.Accepted.Count, validation.Rejected.Count, validation.IdenticalDuplicates),
            byReason,
            range,
            partitions.Select(p => p.Date).ToList(),
            records.Count == 0 ? [] : SeriesOf(records, mapping, blankCells, run.MappingVersion));
    }

    /// <summary>
    /// Assesses a file-level quarantine (FR-039a): silver 0, no series, no range. <paramref name="sourceRows"/>
    /// is the source row count where it is known (the whole file is then the quarantine count), else null.
    /// </summary>
    public QualityAssessment AssessFile(QualityRunInfo run, string reasonCode, int? sourceRows)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);

        var rows = sourceRows ?? 0;
        return new QualityAssessment(
            run.Source,
            run.Version,
            run.CorrelationId,
            run.EventId,
            _sourceClassFor(run.Source.SourceVendor),
            QualityOutcome.QuarantinedFile,
            reasonCode,
            run.ProcessedAt,
            TimezoneBasis.NotApplicable,
            new QualityCounts(rows, 0, rows, 0),
            rows > 0 ? new Dictionary<string, int>(StringComparer.Ordinal) { [reasonCode] = rows } : new Dictionary<string, int>(),
            ObservedRange: null,
            Partitions: [],
            Series: []);
    }

    private static List<SeriesQuality> SeriesOf(
        List<CanonicalRecord> records,
        VendorSchemaMapping mapping,
        IReadOnlyDictionary<string, int> blankCells,
        string mappingVersion)
    {
        var series = new List<SeriesQuality>();
        foreach (var column in mapping.ColumnMappings.Where(c => SchemaTransformer.IsNumeric(c.DataType)))
        {
            var present = records
                .Where(r => r.Fields.ContainsKey(column.CanonicalField))
                .Select(r => r.Timestamp.UtcDateTime)
                .Distinct()
                .Order()
                .ToList();

            blankCells.TryGetValue(column.CanonicalField, out var blanks);
            series.Add(Assess(column.CanonicalField, present, mapping.ExpectedFrequencyMinutes, blanks, mappingVersion));
        }

        return series;
    }

    private static SeriesQuality Assess(
        string name, List<DateTime> timestamps, int? declared, int blanks, string mappingVersion)
    {
        if (timestamps.Count < MinimumTimestamps)
        {
            return new SeriesQuality(name, FrequencySource.Undetermined, null, null, declared, null,
                false, timestamps.Count, blanks, null, null, mappingVersion);
        }

        var intervals = timestamps.Zip(timestamps.Skip(1), (a, b) => (b - a).TotalMinutes).Order().ToList();
        var middle = intervals.Count / 2;
        var median = intervals.Count % 2 == 1 ? intervals[middle] : (intervals[middle - 1] + intervals[middle]) / 2d;
        var inferred = Snap(median);

        var source = declared is not null ? FrequencySource.Declared : FrequencySource.Inferred;
        var expectedStep = declared ?? inferred;
        var span = (timestamps[^1] - timestamps[0]).TotalMinutes;

        // A non-positive declared value is a mapping defect: report it as declared and let the record's
        // schema reject it, rather than dividing by zero here.
        int? expectedCount = expectedStep >= 1 ? (int)Math.Floor(span / expectedStep) + 1 : null;
        double? completeness = expectedCount is { } e ? Math.Min(1d, (double)timestamps.Count / e) : null;

        return new SeriesQuality(name, source, expectedStep, inferred, declared, median,
            declared is not null && inferred != declared, timestamps.Count, blanks, expectedCount, completeness, mappingVersion);
    }

    // Nearest standard step; a tie goes to the smaller one.
    private static int Snap(double medianMinutes) =>
        StandardSteps
            .OrderBy(step => Math.Abs(step - medianMinutes))
            .ThenBy(step => step)
            .First();

    // Basis read from the raw timestamp text: an offset or Z is explicit, none is read as UTC.
    private static TimezoneBasis TimezoneOf(IReadOnlyList<RawRecord> accepted, VendorSchemaMapping mapping)
    {
        var column = mapping.ColumnMappings
            .FirstOrDefault(c => c.CanonicalField.Equals("timestamp", StringComparison.OrdinalIgnoreCase))
            ?.VendorColumn;
        if (column is null)
            return TimezoneBasis.NotApplicable;

        var explicitCount = 0;
        var assumedCount = 0;
        foreach (var record in accepted)
        {
            if (!record.Fields.TryGetValue(column, out var raw)
                || !DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                continue;

            if (parsed.Kind == DateTimeKind.Unspecified) assumedCount++;
            else explicitCount++;
        }

        return (explicitCount, assumedCount) switch
        {
            (0, 0) => TimezoneBasis.NotApplicable,
            (_, 0) => TimezoneBasis.ExplicitOffset,
            (0, _) => TimezoneBasis.AssumedUtc,
            _ => TimezoneBasis.Mixed,
        };
    }
}
