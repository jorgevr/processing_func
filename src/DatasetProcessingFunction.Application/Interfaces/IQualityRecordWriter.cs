using DatasetProcessingFunction.Domain.ValueObjects;

namespace DatasetProcessingFunction.Application.Interfaces;

/// <summary>
/// A quality record already validated against <c>quality-record.v1</c>. Only
/// <see cref="IQualityRecordWriter.Prepare"/> creates one, so <see cref="IQualityRecordWriter.WriteAsync"/>
/// can never write an unvalidated record. <see cref="Uri"/> is known at prepare time, so the outbound
/// event can point at it (<c>data.quality_ref</c>) before anything is written.
/// </summary>
public sealed record PreparedQualityRecord(SourceIdentity Source, int Version, string Json, Uri Uri);

/// <summary>
/// Writes the quality record of one dataset version to
/// <c>silver/_quality/{dataset_id}/{source_object_id}/v{version}.json</c> (spec 003 R3.9).
/// </summary>
public interface IQualityRecordWriter
{
    /// <summary>Serialises the assessment and validates it against the schema. Touches no blob.</summary>
    /// <exception cref="Domain.Exceptions.QualityRecordInvalidException">The record fails the schema (never retried).</exception>
    PreparedQualityRecord Prepare(QualityAssessment assessment);

    /// <summary>Writes (replaces) the record and returns its blob URI.</summary>
    Task<Uri> WriteAsync(PreparedQualityRecord prepared, CancellationToken cancellationToken = default);
}
