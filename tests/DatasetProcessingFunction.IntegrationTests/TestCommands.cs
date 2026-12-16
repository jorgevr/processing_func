using DatasetProcessingFunction.Application.Commands;

namespace DatasetProcessingFunction.IntegrationTests;

/// <summary>Builds a <see cref="ProcessDatasetCommand"/> with the spec 003 event fields defaulted.</summary>
internal static class TestCommands
{
    public static ProcessDatasetCommand Create(
        string datasetId, Uri storagePath, string vendorId, string schemaVersion, string correlationId) =>
        new(datasetId, storagePath, vendorId, schemaVersion, correlationId,
            EventId: "3f2a7c58-9b1e-4d0a-8f6c-2e5b1a7d9c04",
            TraceParent: "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
            IngestionTimestamp: new DateTimeOffset(2026, 3, 15, 10, 0, 0, TimeSpan.Zero),
            MappingVersion: "unknown",
            SourceUrl: "https://oedi-data-lake.s3.amazonaws.com/pvdaq/9068_OEDI/data/9068_ac_power_data.csv",
            Version: 1,
            FileHash: "1d4b479980b6a38bd006688e33f804f3f7bcb48ad273a3a4e99e1703e50cbb87",
            SiteId: 9068,
            Category: "ac_power");
}
