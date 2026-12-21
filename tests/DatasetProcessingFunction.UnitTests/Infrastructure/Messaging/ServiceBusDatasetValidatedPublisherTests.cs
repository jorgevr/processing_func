using System.Text.Json;
using Azure.Messaging.ServiceBus;
using DatasetProcessingFunction.Application.Events;
using DatasetProcessingFunction.Application.Interfaces;
using DatasetProcessingFunction.Domain.Exceptions;
using DatasetProcessingFunction.Infrastructure.Contracts;
using DatasetProcessingFunction.Infrastructure.Messaging;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DatasetProcessingFunction.UnitTests.Infrastructure.Messaging;

/// <summary>T063 (R3.9): the outbound message is a contract-valid CloudEvent, and an invalid one is never sent.</summary>
public sealed class ServiceBusDatasetValidatedPublisherTests
{
    private const string SchemaRelativePath = "schemas/contracts/dataset-validated.v1.json";

    private readonly Mock<ServiceBusSender> _sender = new();
    private readonly List<ServiceBusMessage> _sent = [];

    public ServiceBusDatasetValidatedPublisherTests()
    {
        _sender.Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback((ServiceBusMessage m, CancellationToken _) => _sent.Add(m))
            .Returns(Task.CompletedTask);
    }

    private static VendoredContractValidator VendoredSchema()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, SchemaRelativePath)))
            dir = dir.Parent;
        if (dir is null) throw new FileNotFoundException(SchemaRelativePath);
        return new VendoredContractValidator(SchemaRelativePath, File.ReadAllText(Path.Combine(dir.FullName, SchemaRelativePath)));
    }

    private ServiceBusDatasetValidatedPublisher Build(IContractValidator? validator = null) =>
        new(_sender.Object, validator ?? VendoredSchema(), NullLogger<ServiceBusDatasetValidatedPublisher>.Instance);

    private static DatasetValidatedEvent Event(string? traceParent = null, int recordCount = 5) => new(
        Id: "0b6e1f0e-2a53-5b6c-8f3d-6a1d2f9c7e10",
        Time: new DateTimeOffset(2026, 9, 24, 6, 13, 2, TimeSpan.Zero),
        SourceVendor: "PVDAQ",
        SchemaVersion: "v1",
        CorrelationId: "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
        TraceParent: traceParent ?? "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
        DatasetId: "9068_ac_power",
        RecordCount: recordCount,
        SilverPath: new Uri("http://127.0.0.1:10000/devstoreaccount1/silver/9068_ac_power/"),
        QualityRef: new Uri("http://127.0.0.1:10000/devstoreaccount1/silver/_quality/9068_ac_power/abc/v1.json"));

    [Fact]
    public async Task Publish_SendsOneMessage_ThatValidatesAgainstTheVendoredContract()
    {
        var sut = Build();

        await sut.PublishAsync(sut.Prepare(Event()), CancellationToken.None);

        var message = _sent.Should().ContainSingle().Subject;
        VendoredSchema().Validate(message.Body.ToString()).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Publish_SetsEnvelopeProperties()
    {
        var sut = Build();
        var evt = Event();

        await sut.PublishAsync(sut.Prepare(evt), CancellationToken.None);

        var message = _sent.Single();
        message.ContentType.Should().Be("application/cloudevents+json");
        message.MessageId.Should().Be(evt.Id);
        message.CorrelationId.Should().Be(evt.CorrelationId);
        message.ApplicationProperties["traceparent"].Should().Be(evt.TraceParent);
    }

    [Fact]
    public async Task Publish_BodyCarriesTheEventData_AndNoLegacyFields()
    {
        var sut = Build();
        await sut.PublishAsync(sut.Prepare(Event()), CancellationToken.None);

        using var doc = JsonDocument.Parse(_sent.Single().Body.ToString());
        var root = doc.RootElement;
        root.GetProperty("type").GetString().Should().Be("solar.pvdaq.dataset.validated.v1");
        root.GetProperty("correlation_id").GetString().Should().Be("b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99");
        var data = root.GetProperty("data");
        data.GetProperty("dataset_id").GetString().Should().Be("9068_ac_power");
        data.GetProperty("record_count").GetInt32().Should().Be(5);
        data.GetProperty("silver_path").GetString().Should().EndWith("/silver/9068_ac_power/");
        data.GetProperty("quality_ref").GetString().Should().EndWith("/v1.json");
        data.TryGetProperty("bronze_path", out _).Should().BeFalse();
        root.TryGetProperty("published_at", out _).Should().BeFalse();
        data.TryGetProperty("published_at", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Publish_ZeroRecords_IsContractValid()
    {
        var sut = Build();

        await sut.PublishAsync(sut.Prepare(Event(recordCount: 0)), CancellationToken.None);

        _sent.Should().ContainSingle();
    }

    [Fact]
    public void Prepare_ContractInvalidEvent_Throws_OutboundEventInvalid_AndSendsNothing()
    {
        var sut = Build();

        var act = () => sut.Prepare(Event(traceParent: "00-00000000000000000000000000000000-00f067aa0ba902b7-01"));

        act.Should().Throw<OutboundEventInvalidException>()
            .Which.Reason.Should().Be("OutboundEventInvalid");
        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Publish_LastGuard_RevalidatesAndNeverSendsAnInvalidBody()
    {
        var sut = Build();
        var tampered = new PreparedDatasetValidatedEvent(Event(), """{"specversion":"1.0"}""");

        var act = () => sut.PublishAsync(tampered, CancellationToken.None);

        await act.Should().ThrowAsync<OutboundEventInvalidException>();
        _sent.Should().BeEmpty();
    }
}
