using DatasetProcessingFunction.Application.Events;
using DatasetProcessingFunction.Application.Interfaces;

namespace DatasetProcessingFunction.IntegrationTests;

/// <summary>A publisher that accepts every event and remembers what was published, for suites that assert on it.</summary>
internal sealed class CapturingValidatedPublisher : IDatasetValidatedPublisher
{
    public List<DatasetValidatedEvent> Published { get; } = [];

    public PreparedDatasetValidatedEvent Prepare(DatasetValidatedEvent evt) => new(evt, "{}");

    public Task PublishAsync(PreparedDatasetValidatedEvent prepared, CancellationToken cancellationToken = default)
    {
        Published.Add(prepared.Event);
        return Task.CompletedTask;
    }
}
