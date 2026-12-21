using System.Text.Json;
using Azure.Messaging.ServiceBus;
using DatasetProcessingFunction.Application.Events;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Exceptions;
using Microsoft.Extensions.Logging;

namespace DatasetProcessingFunction.Infrastructure.Messaging;

/// <summary>
/// Publishes <c>solar.pvdaq.dataset.validated.v1</c> as a CloudEvents structured-mode message (ADR 0002): body is
/// the envelope, <c>ContentType</c> is <c>application/cloudevents+json</c>, <c>MessageId</c> the event id,
/// <c>CorrelationId</c> the business key and <c>traceparent</c> an application property (ADR 0003).
/// The event is validated in <see cref="Prepare"/> and again, as a last guard, before it is sent.
/// </summary>
public sealed class ServiceBusDatasetValidatedPublisher : IDatasetValidatedPublisher
{
    public const string EmbeddedResourceName =
        "DatasetProcessingFunction.Infrastructure.Contracts.dataset-validated.v1.json";

    public const string ExpectedSchemaId =
        "https://github.com/jorgevr/anomalIA-app/contracts/dataset-validated.v1.json";

    private const string EventType = "solar.pvdaq.dataset.validated.v1";
    private const string EventSource = "/dataset-processing/pvdaq";
    private const string CloudEventsContentType = "application/cloudevents+json";

    private readonly ServiceBusSender _sender;
    private readonly IContractValidator _validator;
    private readonly ILogger<ServiceBusDatasetValidatedPublisher> _logger;

    public ServiceBusDatasetValidatedPublisher(
        ServiceBusSender sender,
        IContractValidator validator,
        ILogger<ServiceBusDatasetValidatedPublisher> logger)
    {
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public PreparedDatasetValidatedEvent Prepare(DatasetValidatedEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        var json = Serialize(evt);
        Validate(json);
        return new PreparedDatasetValidatedEvent(evt, json);
    }

    public async Task PublishAsync(PreparedDatasetValidatedEvent prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        Validate(prepared.Json); // last guard: an invalid body is never sent

        var evt = prepared.Event;
        _logger.LogInformation("Publishing {EventType} {EventId} for {DatasetId}", EventType, evt.Id, evt.DatasetId);

        var message = new ServiceBusMessage(prepared.Json)
        {
            ContentType = CloudEventsContentType,
            MessageId = evt.Id,
            CorrelationId = evt.CorrelationId,
        };
        message.ApplicationProperties["traceparent"] = evt.TraceParent;

        await _sender.SendMessageAsync(message, cancellationToken);
    }

    private void Validate(string json)
    {
        ContractValidationResult result;
        try
        {
            result = _validator.Validate(json);
        }
        catch (JsonException ex)
        {
            throw new OutboundEventInvalidException([$"the event is not well-formed JSON: {ex.Message}"]);
        }

        if (!result.IsValid)
            throw new OutboundEventInvalidException(result.Errors);
    }

    private static string Serialize(DatasetValidatedEvent evt)
    {
        var data = new Dictionary<string, object?>
        {
            ["dataset_id"] = evt.DatasetId,
            ["record_count"] = evt.RecordCount,
            ["silver_path"] = evt.SilverPath.AbsoluteUri,
        };
        if (evt.QualityRef is not null)
            data["quality_ref"] = evt.QualityRef.AbsoluteUri;

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["specversion"] = "1.0",
            ["type"] = EventType,
            ["source"] = EventSource,
            ["id"] = evt.Id,
            ["time"] = evt.Time.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"),
            ["datacontenttype"] = "application/json",
            ["dataschema"] = ExpectedSchemaId,
            ["source_vendor"] = evt.SourceVendor,
            ["schema_version"] = evt.SchemaVersion,
            ["correlation_id"] = evt.CorrelationId,
            ["traceparent"] = evt.TraceParent,
            ["data"] = data,
        });
    }
}
