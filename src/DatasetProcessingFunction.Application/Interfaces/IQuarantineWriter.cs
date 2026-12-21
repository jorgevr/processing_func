using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Application.Interfaces;

/// <summary>Scope of a quarantine record (<c>quarantine-record.v1</c> <c>scope</c>).</summary>
public enum QuarantineScope
{
    /// <summary>Some rows rejected; the valid ones proceed to silver. Data object: <c>rows.csv</c>.</summary>
    Row,

    /// <summary>No recoverable rows. Data object: <c>source.csv</c>.</summary>
    File,
}

/// <summary>One per-row failure listed in <c>reason.json</c> (<paramref name="RowIndex"/> is zero-based).</summary>
public sealed record QuarantineRowFailure(
    int RowIndex, string ReasonCode, string? Field = null, string? Rule = null, string? Detail = null);

/// <summary>Everything <see cref="IQuarantineWriter.Prepare"/> needs to build one <c>reason.json</c>.</summary>
/// <param name="Version">Append-only ingestion version of the source dataset.</param>
/// <param name="SourceUri">URI the rejected data was read from (the bronze blob URI).</param>
/// <param name="Traceparent">Until T053, the envelope <c>traceparent</c> from the command.</param>
/// <param name="RecordCount">Rejected row count; required (≥ 1) for <see cref="QuarantineScope.Row"/>, ignored for file scope.</param>
/// <param name="Data">Bytes of the quarantined object (<c>rows.csv</c> or <c>source.csv</c>); <c>data_path</c> is set when present.</param>
public sealed record QuarantineRequest(
    SourceIdentity Source,
    int Version,
    string SourceUri,
    QuarantineScope Scope,
    string ReasonCode,
    Guid CorrelationId,
    string Traceparent,
    DateTimeOffset QuarantinedAt,
    string? SchemaVersion = null,
    string? MappingVersion = null,
    int? RecordCount = null,
    IReadOnlyList<QuarantineRowFailure>? Rows = null,
    IReadOnlyDictionary<string, object?>? Detail = null,
    ReadOnlyMemory<byte> Data = default);

/// <summary>
/// The rejected rows of one source version, from which <see cref="IQuarantineWriter.PrepareRows"/> builds
/// <c>rows.csv</c> and a row-scope <c>reason.json</c>. At least one row is required.
/// </summary>
public sealed record RowQuarantineRequest(
    SourceIdentity Source,
    int Version,
    string SourceUri,
    IReadOnlyList<RejectedRow> Rejected,
    Guid CorrelationId,
    string Traceparent,
    DateTimeOffset QuarantinedAt,
    string? SchemaVersion = null,
    string? MappingVersion = null);

/// <summary>
/// A <c>reason.json</c> already validated against <c>quarantine-record.v1</c>. Only
/// <see cref="IQuarantineWriter.Prepare"/> creates one, so <see cref="IQuarantineWriter.WriteAsync"/>
/// can never write an unvalidated record.
/// </summary>
public sealed class PreparedQuarantine
{
    public PreparedQuarantine(
        SourceIdentity source, int version, QuarantineScope scope, string reasonJson, ReadOnlyMemory<byte> data)
    {
        Source = source;
        Version = version;
        Scope = scope;
        ReasonJson = reasonJson;
        Data = data;
    }

    public SourceIdentity Source { get; }
    public int Version { get; }
    public QuarantineScope Scope { get; }
    public string ReasonJson { get; }
    public ReadOnlyMemory<byte> Data { get; }
}

/// <summary>Outcome of a quarantine write: the blob URI of the <c>reason.json</c>.</summary>
public sealed record QuarantineWriteResult(Uri ReasonUri);

/// <summary>Writes rejected data and its validated <c>reason.json</c> to the <c>quarantine</c> container.</summary>
public interface IQuarantineWriter
{
    /// <summary>
    /// Builds the <c>reason.json</c> record in memory and validates it against the vendored
    /// <c>quarantine-record.v1</c>. Touches no blob.
    /// </summary>
    /// <exception cref="Domain.Exceptions.QuarantineRecordInvalidException">The record fails the contract (never retried).</exception>
    PreparedQuarantine Prepare(QuarantineRequest request);

    /// <summary>
    /// Row scope: builds <c>rows.csv</c> (the rejected rows verbatim plus <c>_row_index</c> and
    /// <c>_reason_code</c>) and the validated row-scope <c>reason.json</c>, whose code is the one code
    /// every rejected row shares, else <c>SCHEMA_VALIDATION_FAILED</c>. Touches no blob.
    /// </summary>
    /// <exception cref="Domain.Exceptions.QuarantineRecordInvalidException">The record fails the contract (never retried).</exception>
    PreparedQuarantine PrepareRows(RowQuarantineRequest request);

    /// <summary>Writes a record from <see cref="PrepareRows"/> (<c>reason.json</c> and <c>rows.csv</c>).</summary>
    /// <exception cref="ArgumentException">The record is not row scope.</exception>
    Task<QuarantineWriteResult> WriteRowsAsync(PreparedQuarantine prepared, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces this source version's prefix <c>{dataset_id}/{source_object_id}/v{version}/</c> with
    /// <c>reason.json</c> and its data object, leaving every other source and version untouched.
    /// </summary>
    Task<QuarantineWriteResult> WriteAsync(PreparedQuarantine prepared, CancellationToken cancellationToken = default);
}
