namespace DatasetProcessingFunction.Application.Events;

/// <summary>
/// The facts of one <c>solar.pvdaq.dataset.validated.v1</c> CloudEvent (spec 003 R3.9). The publisher owns the
/// envelope constants (<c>specversion</c>, <c>type</c>, <c>source</c>, <c>dataschema</c>); the handler owns these values,
/// all known in the <c>Prepare</c> step before the run's first write.
/// </summary>
/// <param name="Id">Lowercase canonical UUID, see <see cref="EventIdFactory"/>. Also the Service Bus <c>MessageId</c>.</param>
/// <param name="Time">Emission timestamp.</param>
/// <param name="SourceVendor">Vendor of the triggering event.</param>
/// <param name="SchemaVersion">Record-schema version of the triggering event.</param>
/// <param name="CorrelationId">The inbound <c>correlation_id</c>, unchanged (ADR 0003).</param>
/// <param name="TraceParent">W3C trace context of the processing span.</param>
/// <param name="DatasetId">Logical dataset id <c>{site_id}_{category}</c>.</param>
/// <param name="RecordCount">Rows written to silver; zero is legal.</param>
/// <param name="SilverPath">Blob URI of the <c>{dataset_id}/</c> partition root.</param>
/// <param name="QualityRef">Blob URI of the quality record of this run.</param>
public sealed record DatasetValidatedEvent(
    string Id,
    DateTimeOffset Time,
    string SourceVendor,
    string SchemaVersion,
    string CorrelationId,
    string TraceParent,
    string DatasetId,
    int RecordCount,
    Uri SilverPath,
    Uri? QualityRef);
