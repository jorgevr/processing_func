using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using DatasetProcessingFunction.Application.Commands;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Functions;
using DatasetProcessingFunction.Infrastructure.Configuration;
using DatasetProcessingFunction.Infrastructure.Contracts;
using FluentAssertions;
using MediatR;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace DatasetProcessingFunction.IntegrationTests.Functions;

/// <summary>Both classes touch the process-wide <c>dead_letters_by_reason</c> meter and listen to it; running them one at a time keeps each listener's snapshot its own.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessWideMetricsCollection
{
    public const string Name = "Process-wide metrics";
}

/// <summary>
/// T099, T100 (R3.10): a <c>SourceBusy</c> outcome is rescheduled, never abandoned. The copy is scheduled before the
/// original is completed; after <c>SOURCE_BUSY_MAX_RESCHEDULES</c> the message is dead-lettered
/// <c>SourceBusyExhausted</c> and no further copy is scheduled.
/// </summary>
[Collection(ProcessWideMetricsCollection.Name)]
public sealed class SourceBusyReschedulingTests
{
    private const string EventId = "3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04";

    private const string Envelope = """
        {
          "specversion": "1.0",
          "type": "solar.pvdaq.dataset.available.v1",
          "source": "/energy-ingestion-boundary/pvdaq",
          "id": "3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04",
          "time": "2026-09-24T06:12:41.884213+00:00",
          "datacontenttype": "application/json",
          "dataschema": "https://github.com/jorgevr/anomalIA-app/contracts/dataset-available.v1.json",
          "tenant_id": "anomalia-dev",
          "source_vendor": "PVDAQ",
          "schema_version": "v1",
          "mapping_version": "unknown",
          "correlation_id": "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
          "ingestion_timestamp": "2026-09-24T06:12:41.884213+00:00",
          "traceparent": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
          "data": {
            "site_id": 9068,
            "category": "ac_power",
            "file_format": "csv",
            "storage_path": "http://127.0.0.1:10000/devstoreaccount1/bronze/9068_ac_power_v1.csv",
            "version": 1,
            "ingestion_id": "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
            "source_url": "https://oedi-data-lake.s3.amazonaws.com/pvdaq/9068_OEDI/data/9068_ac_power_data.csv",
            "file_size": 1048576,
            "file_hash": "1d4b479980b6a38bd006688e33f804f3f7bcb48ad273a3a4e99e1703e50cbb87"
          }
        }
        """;

    private readonly List<string> _calls = [];
    private readonly List<(SourceBusyCopy Copy, TimeSpan Delay)> _copies = [];
    private readonly List<(string Reason, string Detail)> _deadLetters = [];
    private readonly Mock<ServiceBusMessageActions> _actions = new();
    private readonly Mock<ISourceBusyRescheduler> _rescheduler = new();

    public SourceBusyReschedulingTests()
    {
        _rescheduler.Setup(r => r.ScheduleCopyAsync(
                It.IsAny<SourceBusyCopy>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((SourceBusyCopy c, TimeSpan d, CancellationToken _) =>
            {
                _calls.Add("schedule");
                _copies.Add((c, d));
                return Task.CompletedTask;
            });
        _actions.Setup(a => a.CompleteMessageAsync(It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                _calls.Add("complete");
                return Task.CompletedTask;
            });
        _actions.Setup(a => a.DeadLetterMessageAsync(
                It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<Dictionary<string, object>>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((ServiceBusReceivedMessage _, Dictionary<string, object>? _, string reason, string detail, CancellationToken _) =>
            {
                _calls.Add("deadletter");
                _deadLetters.Add((reason, detail));
            })
            .Returns(Task.CompletedTask);
    }

    private ProcessDatasetFunction BuildFunction()
    {
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<ProcessDatasetCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SourceBusyException("9068_ac_power", "src", "other-event", 1));
        return new ProcessDatasetFunction(
            mediator.Object, new DatasetAvailableEventValidator(), _rescheduler.Object,
            Options.Create(new ProcessingStateSettings()), NullLogger<ProcessDatasetFunction>.Instance);
    }

    private static ServiceBusReceivedMessage Message(object? counter = null)
    {
        var props = new Dictionary<string, object>
        {
            ["traceparent"] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            ["correlation_id"] = "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
        };
        if (counter is not null) props["source_busy_reschedules"] = counter;
        return ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: new BinaryData(Encoding.UTF8.GetBytes(Envelope)),
            messageId: Guid.NewGuid().ToString(),
            contentType: "application/cloudevents+json",
            correlationId: "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
            properties: props,
            deliveryCount: 4);
    }

    private static (Func<long> Total, IDisposable Listener) CountReschedules()
    {
        long total = 0;
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "source_busy_reschedules") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref total, value));
        listener.Start();
        return (() => Interlocked.Read(ref total), listener);
    }

    private static (Func<IReadOnlyDictionary<string, long>> Snapshot, IDisposable Listener) CountDeadLetters()
    {
        var counts = new Dictionary<string, long>();
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "dead_letters_by_reason") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "reason")
                {
                    var reason = tag.Value?.ToString() ?? "";
                    lock (counts) counts[reason] = counts.GetValueOrDefault(reason) + value;
                }
        });
        listener.Start();
        return (() => { lock (counts) return new Dictionary<string, long>(counts); }, listener);
    }

    [Fact]
    public async Task SourceBusy_SchedulesACopyThirtySecondsLater_ThenCompletesTheOriginal_NeverAbandons()
    {
        var message = Message();
        var (reschedules, listener) = CountReschedules();
        using var _ = listener;

        await BuildFunction().RunAsync(message, _actions.Object, CancellationToken.None);

        reschedules().Should().Be(1, "one increment per rescheduled copy");
        _calls.Should().Equal("schedule", "complete");
        var (copy, delay) = _copies.Should().ContainSingle().Subject;
        delay.Should().Be(TimeSpan.FromSeconds(30));
        copy.Body.Should().Be(message.Body.ToString());
        copy.ContentType.Should().Be("application/cloudevents+json");
        copy.CorrelationId.Should().Be("b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99");
        copy.ApplicationProperties["source_busy_reschedules"].Should().Be(1);
        copy.ApplicationProperties["traceparent"].Should().Be(message.ApplicationProperties["traceparent"]);
        copy.ApplicationProperties["correlation_id"].Should().Be(message.ApplicationProperties["correlation_id"]);
        _deadLetters.Should().BeEmpty();
        _actions.Verify(a => a.AbandonMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ASchedulingFailure_LeavesTheOriginalUncompleted_SoItIsRetried()
    {
        _rescheduler.Setup(r => r.ScheduleCopyAsync(
                It.IsAny<SourceBusyCopy>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ServiceBusException("busy", ServiceBusFailureReason.ServiceBusy));

        var act = () => BuildFunction().RunAsync(Message(), _actions.Object, CancellationToken.None);

        var (reschedules, listener) = CountReschedules();
        using var _ = listener;
        await act.Should().ThrowAsync<ServiceBusException>();
        reschedules().Should().Be(0, "a failed scheduling is not a rescheduled copy");
        _calls.Should().BeEmpty("the original is neither completed nor dead-lettered");
        _actions.Verify(a => a.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACountOfNine_StillReschedules_WithTen()
    {
        await BuildFunction().RunAsync(Message(9), _actions.Object, CancellationToken.None);

        _calls.Should().Equal("schedule", "complete");
        _copies.Single().Copy.ApplicationProperties["source_busy_reschedules"].Should().Be(10);
    }

    [Fact]
    public async Task ACountAtTheLimit_IsDeadLetteredSourceBusyExhausted_WithDetail_Counted_AndNoCopyIsScheduled()
    {
        var (snapshot, listener) = CountDeadLetters();
        using var _ = listener;
        var (reschedules, rescheduleListener) = CountReschedules();
        using var __ = rescheduleListener;

        await BuildFunction().RunAsync(Message(10), _actions.Object, CancellationToken.None);

        reschedules().Should().Be(0);
        _calls.Should().Equal("deadletter");
        _copies.Should().BeEmpty();
        var (reason, detail) = _deadLetters.Should().ContainSingle().Subject;
        reason.Should().Be("SourceBusyExhausted");
        using var doc = JsonDocument.Parse(detail);
        var root = doc.RootElement;
        root.GetProperty("error_type").GetString().Should().Be("SourceBusyExhausted");
        root.GetProperty("dataset_id").GetString().Should().Be("9068_ac_power");
        root.GetProperty("event_id").GetString().Should().Be(EventId);
        root.GetProperty("reschedules").GetInt32().Should().Be(10);
        snapshot().Should().ContainKey("SourceBusyExhausted").WhoseValue.Should().Be(1);
        _actions.Verify(a => a.CompleteMessageAsync(
            It.IsAny<ServiceBusReceivedMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
