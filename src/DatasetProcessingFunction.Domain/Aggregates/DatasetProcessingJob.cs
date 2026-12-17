using DatasetProcessingFunction.Domain.Enums;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Domain.Aggregates;

/// <summary>
/// One processing run. Owns the row-count invariant (FR-023): <see cref="RecordReconciled"/> is the
/// only way past validation, so no output is recorded for a run whose counts do not add up.
/// </summary>
public sealed class DatasetProcessingJob
{
    public DatasetId Id { get; }
    public string VendorId { get; }
    public string SchemaVersion { get; }
    public Uri StoragePath { get; }
    public ProcessingStatus Status { get; private set; }
    public IReadOnlyList<RawRecord> RawRecords { get; private set; } = Array.Empty<RawRecord>();
    public IReadOnlyList<CanonicalRecord> CanonicalRecords { get; private set; } = Array.Empty<CanonicalRecord>();
    public ValidationResult? ValidationResult { get; private set; }
    public Reconciliation? Reconciliation { get; private set; }
    public Uri? SilverPath { get; private set; }

    public DatasetProcessingJob(DatasetId id, string vendorId, string schemaVersion, Uri storagePath)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        VendorId = string.IsNullOrWhiteSpace(vendorId) ? throw new ArgumentException("VendorId required.", nameof(vendorId)) : vendorId;
        SchemaVersion = string.IsNullOrWhiteSpace(schemaVersion) ? throw new ArgumentException("SchemaVersion required.", nameof(schemaVersion)) : schemaVersion;
        StoragePath = storagePath ?? throw new ArgumentNullException(nameof(storagePath));
        Status = ProcessingStatus.Received;
    }

    public void BeginParsing() => Transition(ProcessingStatus.Parsing);

    public void RecordParsed(IReadOnlyList<RawRecord> records)
    {
        RawRecords = records ?? throw new ArgumentNullException(nameof(records));
        Transition(ProcessingStatus.Validating);
    }

    /// <summary>
    /// Takes the partitioned result. A file-level rejection ends the run as
    /// <see cref="ProcessingStatus.FileQuarantined"/>; otherwise the run awaits reconciliation.
    /// </summary>
    public void RecordValidated(ValidationResult result)
    {
        ValidationResult = result ?? throw new ArgumentNullException(nameof(result));
        Transition(result.FileRejection is not null ? ProcessingStatus.FileQuarantined : ProcessingStatus.Reconciling);
    }

    /// <exception cref="InvariantViolationException">
    /// The counts do not add up; the job is left <see cref="ProcessingStatus.Failed"/> with no output recorded.
    /// </exception>
    public void RecordReconciled(Reconciliation reconciliation)
    {
        ArgumentNullException.ThrowIfNull(reconciliation);
        if (!reconciliation.Holds)
        {
            Status = ProcessingStatus.Failed;
            reconciliation.EnsureHolds();
        }

        Reconciliation = reconciliation;
        Transition(ProcessingStatus.Transforming);
    }

    public void RecordTransformed(IReadOnlyList<CanonicalRecord> records)
    {
        CanonicalRecords = records ?? throw new ArgumentNullException(nameof(records));
        Transition(ProcessingStatus.Writing);
    }

    public void RecordWritten(Uri silverPath)
    {
        SilverPath = silverPath ?? throw new ArgumentNullException(nameof(silverPath));
        Transition(ProcessingStatus.Completed);
    }

    public void Fail() => Status = ProcessingStatus.Failed;

    private void Transition(ProcessingStatus next) => Status = next;
}
