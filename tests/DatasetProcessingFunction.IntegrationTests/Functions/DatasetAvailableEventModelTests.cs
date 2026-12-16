using System.Text.Json;
using DatasetProcessingFunction.Functions;
using FluentAssertions;

namespace DatasetProcessingFunction.IntegrationTests.Functions;

/// <summary>
/// T005: the inbound model carries every envelope and <c>data</c> field spec 003 consumes
/// (R3.8 trace/correlation, R3.10 idempotency). Inline literals, same shape as the vendored
/// <c>dataset-available.v1.json</c> examples.
/// </summary>
public sealed class DatasetAvailableEventModelTests
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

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
          "mapping_version": "v2",
          "correlation_id": "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
          "ingestion_timestamp": "2026-09-24T06:12:41.884213+00:00",
          "traceparent": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
          "data": {
            "site_id": 9068,
            "category": "ac_power",
            "file_format": "csv",
            "storage_path": "http://127.0.0.1:10000/devstoreaccount1/bronze/9068_ac_power_v3.csv",
            "version": 3,
            "ingestion_id": "b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99",
            "source_url": "https://oedi-data-lake.s3.amazonaws.com/pvdaq/9068_OEDI/data/9068_ac_power_data.csv",
            "file_size": 1048576,
            "file_hash": "1d4b479980b6a38bd006688e33f804f3f7bcb48ad273a3a4e99e1703e50cbb87",
            "device_id": "an-additive-field-this-consumer-does-not-know"
          }
        }
        """;

    [Fact]
    public void Deserialises_EnvelopeFields()
    {
        var evt = JsonSerializer.Deserialize<DatasetAvailableEvent>(Envelope, Options)!;

        evt.Id.Should().Be("3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04");
        evt.TraceParent.Should().Be("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        evt.IngestionTimestamp.Should().Be(DateTimeOffset.Parse("2026-09-24T06:12:41.884213+00:00"));
        evt.MappingVersion.Should().Be("v2");
        evt.SourceVendor.Should().Be("PVDAQ");
        evt.SchemaVersion.Should().Be("v1");
        evt.CorrelationId.Should().Be("b1d4e8f0-6a22-4c17-9e83-5d0c7f31ab99");
    }

    [Fact]
    public void Deserialises_DataFields_AndIgnoresUnknownOnes()
    {
        var data = JsonSerializer.Deserialize<DatasetAvailableEvent>(Envelope, Options)!.Data!;

        data.Version.Should().Be(3);
        data.FileHash.Should().Be("1d4b479980b6a38bd006688e33f804f3f7bcb48ad273a3a4e99e1703e50cbb87");
        data.SourceUrl.Should().Be(
            "https://oedi-data-lake.s3.amazonaws.com/pvdaq/9068_OEDI/data/9068_ac_power_data.csv");
        data.SiteId.Should().Be(9068);
        data.Category.Should().Be("ac_power");
        data.StoragePath.Should().EndWith("9068_ac_power_v3.csv");
    }
}
