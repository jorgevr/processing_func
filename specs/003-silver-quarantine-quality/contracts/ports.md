# Internal port contracts

This service exposes no HTTP API. Its external interfaces are the vendored message contracts and the storage layout
(see [storage-layout.md](storage-layout.md)). The ports below are the seams between Application and Infrastructure that
the tests fake; signatures are indicative, final names are settled in `tasks.md`.

| Port (Application) | Responsibility | Adapter (Infrastructure) | R |
| :--- | :--- | :--- | :--- |
| `ISilverWriter` | write the data-date partitions of one source, delete partitions the previous version of that source wrote and this one does not | `SilverWriter` (changed) | R3.5 |
| `IQuarantineWriter` | `Prepare` builds and validates `reason.json` against `quarantine-record.v1` (throws `QuarantineRecordInvalidException`); `WriteAsync` writes a prepared record plus rows or source file | `QuarantineWriter` (new) | R3.2, R3.4 |
| `IQualityRecordWriter` | `Prepare` validates the record against the quality schema (throws `QualityRecordInvalidException`); `WriteAsync` writes it and returns its blob URI | `QualityRecordWriter` (new) | R3.9 |
| `IProcessingStateStore` | event marker lookup, per-source latest state with ETag, `TryClaimAsync` before the first write (conditional; superseded or busy), record success last (conditional on the claim ETag) | `BlobProcessingStateStore` (new) | R3.10 |
| `IDatasetValidatedPublisher` | send the CloudEvent the handler built and validated in `Prepare`; re-validate as a last guard (throws `OutboundEventInvalidException`) | `ServiceBusDatasetValidatedPublisher` (replaces `ServiceBusEventPublisher`) | R3.9 |
| `IContractValidator` | validate JSON against a vendored schema loaded eagerly at host start | `VendoredContractValidator` (generalises `DatasetAvailableEventValidator`) | R3.2, R3.9 |
| `IProcessingMetricsEmitter` | counters and histogram | `ProcessingMetricsEmitter` (extended) | R3.4, R3.8 |

## Behavioural contract of the handler (what the integration suite asserts; the four defect rows are all decided in `Prepare`, before any write)

| Input | Silver | Quarantine | Quality | Event | Message | R |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| valid file, N rows | N rows in date partitions | none | yes | 1 | complete | R3.5, R3.9 |
| N rows, K invalid (0<K<N) | N-K | K rows + reason.json | yes | 1 | complete | R3.4 |
| all rows invalid (K=N) | none | N rows | yes | 1 (`record_count` 0) | complete | R3.4, R3.9 |
| empty / header-only / unparseable / unsupported encoding | none | source.csv + reason.json (file) | yes | none | complete | R3.2, R3.3 |
| bad envelope / unknown type / bad path / unknown schema / source 404 | none | none | none | none | dead-letter | R3.3 |
| same event `id` again | none | none | none | none | complete | R3.10 |
| new `id`, hash equals latest successful version of source key | none | none | none | none | complete | R3.10 |
| lower version than latest successful | none | none | none | none | complete | R3.10 |
| reconciliation mismatch | none | none | none | none | dead-letter `InvariantViolation`, alert, no retry | R3.4 |
| `reason.json` fails `quarantine-record.v1` | none | none | none | none | dead-letter `QuarantineRecordInvalid`, alert, no retry | R3.2 |
| quality record fails its schema | none | none | none | none | dead-letter `QualityRecordInvalid`, alert, no retry | R3.9 |
| outbound event fails `dataset-validated.v1` | none | none | none | none | dead-letter `OutboundEventInvalid`, alert, no retry | R3.9 |
| two versions of one source at once | newer version only | newer version only | newer version only | newer version only | older: complete (superseded); newer: rescheduled while the claim is held, then complete | R3.10, R3.5 |
| source key claimed by another event, version equal or higher | none | none | none | none | complete the original and schedule a copy (`SourceBusy`; delay 30 s, counter in `source_busy_reschedules`) | R3.10 |
| `SourceBusy` after `SOURCE_BUSY_MAX_RESCHEDULES` (10) reschedules | none | none | none | none | dead-letter `SourceBusyExhausted`, alert, no further copy | R3.10 |
| unrecognised exception | none | none | none | none | not completed (retry) | R3.3 |
