using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Messaging.ServiceBus;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Interfaces;
using TraceContext = DatasetProcessingFunction.Application.Tracing.TraceContext;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Domain.Services;
using DatasetProcessingFunction.Infrastructure.Configuration;
using DatasetProcessingFunction.Infrastructure.Messaging;
using MediatR;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DatasetProcessingFunction.Functions;

public sealed class ProcessDatasetFunction
{
    private readonly IMediator _mediator;
    private readonly IDatasetEventValidator _eventValidator;
    private readonly ISourceBusyRescheduler _rescheduler;
    private readonly ProcessingStateSettings _settings;
    private readonly ILogger<ProcessDatasetFunction> _logger;

    public ProcessDatasetFunction(
        IMediator mediator,
        IDatasetEventValidator eventValidator,
        ISourceBusyRescheduler rescheduler,
        IOptions<ProcessingStateSettings> settings,
        ILogger<ProcessDatasetFunction> logger)
    {
        _mediator = mediator ?? throw new ArgumentNullException(nameof(mediator));
        _eventValidator = eventValidator ?? throw new ArgumentNullException(nameof(eventValidator));
        _rescheduler = rescheduler ?? throw new ArgumentNullException(nameof(rescheduler));
        _settings = settings?.Value ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private static Dictionary<string, object?> DefectDetail(
        DeterministicDefectException defect, string datasetId, string eventId)
    {
        var detail = new Dictionary<string, object?>
        {
            ["error_type"] = defect.Reason,
            ["dataset_id"] = datasetId,
            ["event_id"] = eventId,
            ["cause"] = defect.Message,
        };

        switch (defect)
        {
            case InvariantViolationException invariant:
                detail["counts"] = new Dictionary<string, int>
                {
                    ["source_rows"] = invariant.SourceRows,
                    ["accepted"] = invariant.Accepted,
                    ["rejected"] = invariant.Rejected,
                    ["identical_duplicates"] = invariant.IdenticalDuplicates,
                };
                break;
            case QuarantineRecordInvalidException invalid:
                detail["errors"] = invalid.Errors;
                break;
        }

        return detail;
    }

    [Function(nameof(ProcessDatasetFunction))]
    public async Task RunAsync(
        [ServiceBusTrigger("%SERVICEBUS_QUEUE_NAME%",
            Connection = "ServiceBusConnection")] ServiceBusReceivedMessage message,
        ServiceBusMessageActions messageActions,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Processing message {MessageId}", message.MessageId);

        var rawJson = message.Body.ToString();
        DatasetAvailableEvent? evt;
        try
        {
            // R3.7 (ADR 0002, 0004 rule 3): validate the whole envelope against the vendored
            // contract before deserialising into the partial model — the hand-rolled null checks
            // this replaces covered only 3 of the contract's 15 required fields.
            var validation = _eventValidator.Validate(rawJson);

            if (validation.IsUnrecognizedType)
            {
                _logger.LogWarning(
                    "Unrecognized event type {ActualType} in message {MessageId} — dead-lettering",
                    validation.ActualType ?? "(missing)", message.MessageId);
                await messageActions.DeadLetterMessageAsync(
                    message, null, "UnrecognizedEventType",
                    JsonSerializer.Serialize(new
                    {
                        error_type = "UnrecognizedEventType",
                        expected_type = IDatasetEventValidator.ExpectedType,
                        actual_type = validation.ActualType
                    }),
                    cancellationToken);
                return;
            }

            if (!validation.IsValid)
            {
                _logger.LogWarning(
                    "Envelope validation failed for message {MessageId}: {Errors}",
                    message.MessageId, string.Join("; ", validation.Errors));
                await messageActions.DeadLetterMessageAsync(
                    message, null, "EnvelopeValidationFailed",
                    JsonSerializer.Serialize(new
                    {
                        error_type = "EnvelopeValidationFailed",
                        errors = validation.Errors
                    }),
                    cancellationToken);
                return;
            }

            evt = JsonSerializer.Deserialize<DatasetAvailableEvent>(
                rawJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (evt?.Data is null)
                throw new InvalidOperationException("Validated envelope deserialized to a null event or data member.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deserialize message {MessageId}", message.MessageId);
            await messageActions.DeadLetterMessageAsync(
                message, null, "DeserializationFailed", ex.Message, cancellationToken);
            return;
        }

        // FR-003: CorrelationId is optional — generate Guid fallback if absent
        var correlationId = evt.CorrelationId;
        var correlationGenerated = string.IsNullOrWhiteSpace(correlationId);
        if (correlationGenerated)
            correlationId = Guid.NewGuid().ToString();

        // R3.8: from here on every line for this message carries its correlation id (the handler opens its own
        // scope with the same value). Lines logged before validation carry only the MessageId (research D11).
        using var logScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = correlationId!,
            ["EventId"] = evt.Id,
            ["MessageId"] = message.MessageId,
        });

        if (correlationGenerated)
            _logger.LogWarning(
                "CorrelationId absent from event; generated fallback {CorrelationId}", correlationId);

        var datasetId = $"{evt.Data.SiteId}_{evt.Data.Category}";

        // R3.7: the contract's storage_path pattern (^https?://[^ ]+$) already rejects a literal
        // space as an EnvelopeValidationFailed dead-letter above, so encoding one here would mask
        // a violation the contract now catches rather than repair a legitimate shape (R3.6 note).
        if (!Uri.TryCreate(evt.Data.StoragePath, UriKind.Absolute, out var storagePath))
        {
            _logger.LogError("Invalid storage_path URI in message {MessageId}: {Path}",
                message.MessageId, evt.Data.StoragePath);
            await messageActions.DeadLetterMessageAsync(
                message, null, "InvalidStoragePath",
                $"storage_path is not a valid absolute URI: {evt.Data.StoragePath}",
                cancellationToken);
            return;
        }

        // R3.8: the broker application property wins; the envelope is the fallback.
        message.ApplicationProperties.TryGetValue("traceparent", out var propertyTraceParent);
        var traceParent = TraceContext.Select(propertyTraceParent as string, evt.TraceParent) ?? evt.TraceParent;

        var command = new ProcessDatasetCommand(
            datasetId,
            storagePath,
            evt.SourceVendor,
            evt.SchemaVersion,
            correlationId!,
            evt.Id,
            traceParent,
            evt.IngestionTimestamp,
            evt.MappingVersion,
            evt.Data.SourceUrl,
            evt.Data.Version,
            evt.Data.FileHash,
            evt.Data.SiteId,
            evt.Data.Category);

        try
        {
            var result = await _mediator.Send(command, cancellationToken);

            switch (result)
            {
                case ProcessDatasetResult.Published published:
                    _logger.LogInformation("Dataset {DatasetId} processed. {Count} records → {Path}",
                        datasetId, published.RecordCount, published.SilverRoot);
                    break;
                case ProcessDatasetResult.QuarantinedFile quarantined:
                    _logger.LogWarning("Dataset {DatasetId} quarantined as {ReasonCode}",
                        datasetId, quarantined.ReasonCode);
                    break;
                case ProcessDatasetResult.NoOp noOp:
                    _logger.LogInformation("Dataset {DatasetId} was a no-op: {Cause}", datasetId, noOp.Cause);
                    break;
            }

            // Every outcome completes the message; failures surface as exceptions (R3.3).
            await messageActions.CompleteMessageAsync(message, cancellationToken);
        }
        catch (DeterministicDefectException defect)
        {
            // R3.4, R3.2 (research D15): a defect retrying can never fix — dead-letter at once with its own
            // reason and a detail naming dataset, event and cause, count it for the operator alert, never retry.
            _logger.LogError(defect,
                "Deterministic defect {Reason} processing dataset {DatasetId} (event {EventId}) — dead-lettering",
                defect.Reason, datasetId, evt.Id);
            DeadLetterMetrics.Record(defect.Reason);
            await messageActions.DeadLetterMessageAsync(
                message, null, defect.Reason,
                JsonSerializer.Serialize(DefectDetail(defect, datasetId, evt.Id)),
                cancellationToken);
        }
        catch (UnknownSchemaException uex)
        {
            _logger.LogWarning(
                "Unknown schema for vendor {VendorId} version {SchemaVersion} — dead-lettering",
                uex.VendorId, uex.SchemaVersion);
            await messageActions.DeadLetterMessageAsync(
                message, null, "UnknownSchema",
                JsonSerializer.Serialize(new
                {
                    error_type = "UnknownSchema",
                    dataset_id = datasetId,
                    vendor_id = uex.VendorId,
                    schema_version = uex.SchemaVersion
                }),
                cancellationToken);
        }
        catch (Azure.RequestFailedException rfe) when (rfe.Status == 404)
        {
            _logger.LogWarning("Source file not found for dataset {DatasetId}: {StoragePath}",
                datasetId, evt.Data.StoragePath);
            await messageActions.DeadLetterMessageAsync(
                message, null, "SourceFileNotFound",
                JsonSerializer.Serialize(new
                {
                    error_type = "SourceFileNotFound",
                    dataset_id = datasetId,
                    storage_path = evt.Data.StoragePath
                }),
                cancellationToken);
        }
        catch (ServiceBusException sbex) when (!ServiceBusExceptionClassifier.IsTransient(sbex))
        {
            _logger.LogWarning(sbex,
                "Non-transient Service Bus failure ({Reason}) processing dataset {DatasetId} — dead-lettering",
                sbex.Reason, datasetId);
            await messageActions.DeadLetterMessageAsync(
                message, null, "ServiceBusPublishFailed",
                JsonSerializer.Serialize(new
                {
                    error_type = "ServiceBusPublishFailed",
                    dataset_id = datasetId,
                    reason = sbex.Reason.ToString()
                }),
                cancellationToken);
        }
        catch (SourceBusyException busy)
        {
            // R3.10: another event holds the source key. Transient, so never abandoned (that would spend a delivery
            // attempt): schedule a copy first, then complete the original. A scheduling failure propagates and
            // leaves the original uncompleted, so it is retried.
            var decision = SourceBusyCounter.Evaluate(message.ApplicationProperties, _settings.BusyMaxReschedules);

            if (decision.Exhausted)
            {
                _logger.LogError(busy,
                    "Source of dataset {DatasetId} still busy after {Count} reschedules — dead-lettering",
                    datasetId, decision.Count);
                DeadLetterMetrics.Record("SourceBusyExhausted");
                await messageActions.DeadLetterMessageAsync(
                    message, null, "SourceBusyExhausted",
                    JsonSerializer.Serialize(new
                    {
                        error_type = "SourceBusyExhausted",
                        dataset_id = datasetId,
                        event_id = evt.Id,
                        reschedules = decision.Count,
                    }),
                    cancellationToken);
                return;
            }

            _logger.LogWarning(busy,
                "Source of dataset {DatasetId} is busy — rescheduling in {DelaySeconds} s (reschedule {Count})",
                datasetId, _settings.BusyRetryDelaySeconds, decision.Count + 1);
            await _rescheduler.ScheduleCopyAsync(
                new SourceBusyCopy(
                    message.Body.ToString(), message.ContentType, message.Subject, message.CorrelationId,
                    decision.CopyProperties),
                TimeSpan.FromSeconds(_settings.BusyRetryDelaySeconds),
                cancellationToken);
            DeadLetterMetrics.RecordSourceBusyReschedule();
            await messageActions.CompleteMessageAsync(message, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception processing dataset {DatasetId}", datasetId);
            throw; // Re-throw to trigger Service Bus retry
        }
    }
}

/// <summary>
/// <c>dead_letters_by_reason</c>: one increment per message dead-lettered for a deterministic defect, tagged
/// <c>reason</c>. The operator alert keys on it (R3.4). Shares the service's meter name, so the exporter
/// registered in Program.cs picks it up.
/// </summary>
internal static class DeadLetterMetrics
{
    private static readonly Meter Meter = new("DatasetProcessingFunction", "1.0.0");

    private static readonly Counter<long> DeadLettersByReason = Meter.CreateCounter<long>(
        "dead_letters_by_reason", "messages", "Messages dead-lettered, by reason.");

    private static readonly Counter<long> SourceBusyReschedules = Meter.CreateCounter<long>(
        "source_busy_reschedules", "messages", "Copies scheduled because another event held the source key (R3.10).");

    /// <summary>One increment per copy scheduled; not counted when scheduling fails.</summary>
    public static void RecordSourceBusyReschedule() => SourceBusyReschedules.Add(1);

    public static void Record(string reason) =>
        DeadLettersByReason.Add(1, new KeyValuePair<string, object?>("reason", reason));
}

// CloudEvents envelope — top-level fields use snake_case as published by the ingestion boundary
public sealed record DatasetAvailableEvent
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("traceparent")] public string TraceParent { get; init; } = "";
    [JsonPropertyName("ingestion_timestamp")] public DateTimeOffset IngestionTimestamp { get; init; }
    [JsonPropertyName("mapping_version")] public string MappingVersion { get; init; } = "";
    [JsonPropertyName("source_vendor")] public string SourceVendor { get; init; } = "";
    [JsonPropertyName("schema_version")] public string SchemaVersion { get; init; } = "";
    [JsonPropertyName("correlation_id")] public string? CorrelationId { get; init; }
    [JsonPropertyName("data")] public DatasetAvailableEventData? Data { get; init; }
}

public sealed record DatasetAvailableEventData
{
    [JsonPropertyName("site_id")] public long SiteId { get; init; }
    [JsonPropertyName("category")] public string Category { get; init; } = "";
    [JsonPropertyName("storage_path")] public string StoragePath { get; init; } = "";
    [JsonPropertyName("version")] public long Version { get; init; }
    [JsonPropertyName("file_hash")] public string FileHash { get; init; } = "";
    [JsonPropertyName("source_url")] public string SourceUrl { get; init; } = "";
}
