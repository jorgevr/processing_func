using Azure.Messaging.ServiceBus;
using DatasetProcessingFunction.Application.Interfaces;

namespace DatasetProcessingFunction.Infrastructure.Messaging;

/// <summary>
/// Schedules a copy of a <c>SourceBusy</c> message on the trigger queue (R3.10). The copy gets a fresh
/// <c>MessageId</c> so queue duplicate detection cannot drop it; the event id in the body keeps consume idempotent.
/// </summary>
public sealed class ServiceBusSourceBusyRescheduler : ISourceBusyRescheduler
{
    private readonly ServiceBusSender _sender;

    public ServiceBusSourceBusyRescheduler(ServiceBusSender sender) =>
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));

    public async Task ScheduleCopyAsync(SourceBusyCopy copy, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(copy);

        var message = new ServiceBusMessage(copy.Body)
        {
            MessageId = Guid.NewGuid().ToString(),
            ContentType = copy.ContentType,
            Subject = copy.Subject,
            CorrelationId = copy.CorrelationId,
        };
        foreach (var (key, value) in copy.ApplicationProperties)
            message.ApplicationProperties[key] = value;

        await _sender.ScheduleMessageAsync(message, DateTimeOffset.UtcNow + delay, cancellationToken);
    }
}
