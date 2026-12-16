@AGENTS.md

# processing_func Development Guidelines

Auto-generated from all feature plans. Last updated: 2026-03-15

## Active Technologies
- .NET 10 (LTS) Isolated Worker + MediatR 12.x, CsvHelper 33.x, Parquet.Net 4.23.x, Azure.Storage.Blobs 12.x, Azure.Messaging.ServiceBus 7.18.x, OpenTelemetry 1.10.x, Microsoft.Extensions.Resilience (Polly v8) (main)
- Blob API (`BlobServiceClient`) for input reads, Bronze writes and schema registry, on two separate storage accounts — ADR 0005, no `Azure.Storage.Files.DataLake`; Azurite + Microsoft Service Bus Emulator (Docker) for local dev (main)
- Spec 003: no new packages; adds JSON blobs under `silver/_quality/` and `silver/_state/` (Blob API only, ADR 0005); JsonSchema.Net validates every outbound event and `reason.json` against the vendored contracts (003-silver-quarantine-quality)

## Project Structure

```text
src/
tests/
```

## Recent Changes
- 003-silver-quarantine-quality: silver by data date, quarantine layer, row-level rejects, CloudEvent outbound, idempotent consume, quality record (no new dependencies)
- 002-dataset-ingestion-pipeline: Added .NET 10 (LTS) Isolated Worker + MediatR 12.x, CsvHelper 33.x, Parquet.Net 4.23.x, Azure.Storage.Files.DataLake 12.18.x, Azure.Storage.Blobs 12.x, Azure.Messaging.ServiceBus 7.18.x, OpenTelemetry 1.10.x, Microsoft.Extensions.Resilience (Polly v8)
- 001-dataset-ingestion-pipeline: Added .NET 10 (LTS) Isolated Worker + MediatR 12.x, CsvHelper 33.x, Parquet.Net 4.23.x, Azure.Storage.Files.DataLake 12.18.x, Azure.Messaging.ServiceBus 7.18.x, OpenTelemetry 1.10.x

<!-- MANUAL ADDITIONS START -->
<!-- MANUAL ADDITIONS END -->
