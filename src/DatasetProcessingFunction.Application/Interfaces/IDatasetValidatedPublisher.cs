using DatasetProcessingFunction.Application.Events;

namespace DatasetProcessingFunction.Application.Interfaces;

/// <summary>
/// An event already validated against <c>dataset-validated.v1</c>. Only
/// <see cref="IDatasetValidatedPublisher.Prepare"/> creates one in normal flow; the publisher still
/// re-validates <see cref="Json"/> as a last guard before sending.
/// </summary>
public sealed record PreparedDatasetValidatedEvent(DatasetValidatedEvent Event, string Json);

/// <summary>Publishes the <c>dataset-validated</c> CloudEvent downstream (spec 003 R3.9).</summary>
public interface IDatasetValidatedPublisher
{
    /// <summary>Serialises the event and validates it against the contract. Sends nothing.</summary>
    /// <exception cref="Domain.Exceptions.OutboundEventInvalidException">The event fails the contract (never retried).</exception>
    PreparedDatasetValidatedEvent Prepare(DatasetValidatedEvent evt);

    /// <summary>Sends the prepared event as one Service Bus message.</summary>
    /// <exception cref="Domain.Exceptions.OutboundEventInvalidException">The body fails the contract on re-validation.</exception>
    Task PublishAsync(PreparedDatasetValidatedEvent prepared, CancellationToken cancellationToken = default);
}
