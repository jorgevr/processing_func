using MediatR;

namespace DatasetProcessingFunction.Application.Commands;

/// <summary>
/// One validated <c>dataset.available</c> event, as the handler needs it (spec 003 data-model).
/// <paramref name="TraceParent"/> is the envelope's W3C <c>traceparent</c> until trace propagation
/// (US5) prefers the Service Bus application property.
/// </summary>
public sealed record ProcessDatasetCommand(
    string DatasetId,
    Uri StoragePath,
    string VendorId,
    string SchemaVersion,
    string CorrelationId,
    string EventId,
    string TraceParent,
    DateTimeOffset IngestionTimestamp,
    string MappingVersion,
    string SourceUrl,
    long Version,
    string FileHash,
    long SiteId,
    string Category) : IRequest<ProcessDatasetResult>;
