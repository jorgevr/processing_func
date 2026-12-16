# Phase 1 Data Model

**Spec**: [spec.md](spec.md) | **Research**: [research.md](research.md)

Entities are listed with the R-number that introduces or changes them. Layers follow the existing
solution: Domain has no Azure dependency, Application holds ports, Infrastructure implements them.

## Identities

| Name | Definition | Used by |
| :--- | :--- | :--- |
| `dataset_id` | `{site_id}_{category}` (unchanged) | silver, quarantine, quality, state paths [R3.5] |
| `source_key` | (`site_id`, `category`, `source_url`) without version (clarified) | idempotency, replacement [R3.5, R3.10] |
| `source_object_id` | first 16 hex chars of SHA-256 of `source_url` (research D1) | all object names [R3.5] |
| `event_id` | inbound CloudEvent `id` | idempotency marker [R3.10] |
| `version` | `data.version`, append-only per ingestion | quality, quarantine, state [R3.10] |
| `data_date` | UTC calendar date of a record's normalised timestamp | silver partition [R3.5] |

## Domain (no Azure types)

### `SourceIdentity` value object [R3.5, R3.2]
`SiteId`, `Category`, `SourceUrl`, `SourceVendor`, derived `DatasetId`, `SourceObjectId`. Immutable; `SourceObjectId` is
computed once from `SourceUrl`.

### `RowOutcome` and `RowRejection` value objects [R3.4]
- `RowRejection`: `RowIndex` (zero-based, research D8), `ReasonCode` (open string matching `^[A-Z][A-Z0-9_]{2,63}$`),
  `Field?`, `Rule?`, `Detail?`.
- `ValidationResult` changes from success/fail to a partition: `Accepted: IReadOnlyList<RawRecord>`,
  `Rejected: IReadOnlyList<(RawRecord Row, RowRejection Why)>`, `IdenticalDuplicates: int`, and a file-level flag
  `FileRejection?` (`ReasonCode`, `Detail`) used only when no row is recoverable. Invariant:
  `Accepted + Rejected + IdenticalDuplicates = source rows`, enforced by a `Reconciliation` value object that throws
  `InvariantViolationException` on mismatch (FR-023). The `DatasetProcessingJob` aggregate owns this rule (`RecordReconciled`), takes the partitioned `ValidationResult`, gains a `FileQuarantined` status and records a `SilverPath` (renamed from `BronzePath`); it is adapted, not retired (T086, T087).

### `DataDatePartition` [R3.5]
`Date` (DateOnly), `Records: IReadOnlyList<CanonicalRecord>` ordered by (timestamp, source row index). Built by a
`DataDatePartitioner` domain service from accepted canonical records; grouping is order-independent.

### `CanonicalRecord` [R3.5, R3.4]
Unchanged shape. `IngestionTime` now carries the inbound `ingestion_timestamp` (research D6). Numeric fields are nullable
(`null` = missing cell, research D7), never coerced to 0.

### `SeriesQuality` and `QualityAssessment` [R3.9 / FR-11, FR-11a]
- `SeriesQuality`: `Name`, `TimestampsPresent`, `TimestampsExpected?`, `CompletenessRatio?`,
  `ExpectedFrequencyMinutes?` (a declared value is any positive integer; only the inferred one is snapped), `FrequencySource` (`declared` | `inferred` | `undetermined`), `InferredFrequencyMinutes?`,
  `DeclaredFrequencyMinutes?`, `FrequencyMismatch` (only meaningful when declared), `MedianIntervalMinutes?`,
  `MappingVersion`, `BlankCellsAsNull` (blank cells of accepted rows written as null in this column; research D7).
- `QualityAssessment`: dataset and source identity, `Version`, `CorrelationId`, `EventId`, `SourceVendor`, `SourceClass`,
  `Outcome` (`silver` | `quarantined_file`), `ProcessedAt`, `SourceTimezoneAssumption`
  (`assumed_utc` | `explicit_offset` | `mixed` | `not_applicable` for a file-level quarantine), `Counts` (source, silver, quarantine, identicalDuplicates),
  `QuarantineByReason: IReadOnlyDictionary<string,int>`, `ObservedRange?`, `Partitions: IReadOnlyList<DateOnly>`,
  `Series: IReadOnlyList<SeriesQuality>`. Computed by `QualityAssessor` (pure, deterministic, no I/O; FR-042). No gap fields
  (FR-045).

### `VendorSchemaMapping` additions [R3.9, R3.4]
Optional `ExpectedFrequencyMinutes` (int?), `EarliestTimestamp` (DateTimeOffset?). Absent in today's registry JSON. The future-timestamp tolerance is not in the mapping: it is the host setting `FUTURE_TIMESTAMP_TOLERANCE_MINUTES` (default 0, validated at start; FR-022).

### Exceptions
Four deterministic-defect exceptions share the abstract base `DeterministicDefectException` (carries a `Reason`): `InvariantViolationException` (`InvariantViolation`), `QuarantineRecordInvalidException` (`QuarantineRecordInvalid`), `QualityRecordInvalidException` (`QualityRecordInvalid`), `OutboundEventInvalidException` (`OutboundEventInvalid`). The function catches the base and dead-letters at once with the alert counter; they are never retried (FR-009, FR-023, FR-029, FR-039). `SourceBusyException` (claim held, FR-036b) is transient: the function schedules a copy of the message (`source_busy_reschedules` + 1, after `SOURCE_BUSY_RETRY_DELAY_SECONDS`) and completes the original, so no delivery attempt is used; after `SOURCE_BUSY_MAX_RESCHEDULES` it dead-letters as `SourceBusyExhausted` with the alert counter. Existing `EmptyDatasetException`,
`UnsupportedEncodingException` stay in Domain; the handler now catches them and converts them to a file-level outcome
instead of the function [R3.3].

## Application

### Ports [all new or changed]

| Port | Change | R |
| :--- | :--- | :--- |
| `ISilverWriter` | `WriteAsync(SourceIdentity, IReadOnlyList<DataDatePartition>, previousPartitions, mapping)` returns `SilverWriteResult(RootUri, Partitions, RecordCount)`; deletes stale partitions | R3.5 |
| `IQuarantineWriter` | `Prepare(...)` builds and validates `reason.json` (throws `QuarantineRecordInvalidException`); `WriteRowsAsync(prepared)`, `WriteFileAsync(prepared)` return `QuarantineWriteResult(Uri)` | R3.2, R3.4 |
| `IQualityRecordWriter` | `Prepare(QualityAssessment)` validates the record (throws `QualityRecordInvalidException`); `WriteAsync(prepared)` returns the record `Uri` | R3.9 |
| `IProcessingStateStore` | `HasProcessedEventAsync(eventId)`, `GetSourceStateAsync(sourceKey)` returns state + ETag, `TryClaimAsync(sourceKey, eventId, version, etag)` (conditional; may report `Superseded` or `Busy`), `RecordSuccessAsync(eventId, SourceState, etag)` (conditional on the claim's ETag) | R3.10 |
| `IDatasetValidatedPublisher` | `PublishAsync(DatasetValidatedEvent)` (the handler built and validated the event in `Prepare`; the publisher re-validates as a last guard and throws `OutboundEventInvalidException`); replaces `IEventPublisher` and `DatasetBronzeAvailablePublisher` | R3.9 |
| `IProcessingMetricsEmitter` | adds rows-by-destination, quarantine-by-reason, invariant, no-op, DLQ counters | R3.4, R3.8 |

### `ProcessDatasetCommand` [R3.8, R3.9, R3.10]
Gains `EventId`, `TraceParent`, `TraceState?`, `IngestionTimestamp`, `MappingVersion`, `SourceUrl`, `Version`, `FileHash`,
`SiteId`, `Category`. Removes nothing the function already sets.

### `ProcessDatasetResult` [R3.3, R3.9, R3.10]
Replaces the Success/Fail pair with an outcome:

| Outcome | Meaning | Function action |
| :--- | :--- | :--- |
| `Published(recordCount, silverRoot, qualityUri)` | silver written (possibly 0 rows), quality written, event published | complete |
| `QuarantinedFile(reasonCode)` | file-level quarantine, quality written, no event | complete |
| `NoOp(cause)` where cause is `DuplicateEvent`, `UnchangedContent`, `SupersededVersion` | nothing written | complete |

### `DatasetValidatedEvent` [R3.9]
CloudEvents envelope exactly as `dataset-validated.v1` (specversion, type, source, id, time, datacontenttype, dataschema,
source_vendor, schema_version, correlation_id, traceparent, data{dataset_id, record_count, silver_path, quality_ref}).

## Infrastructure at-rest records

### Silver partition object [R3.5]
`silver/{dataset_id}/{yyyy-MM-dd}/{source_object_id}.parquet`. Columns unchanged from today's writer. One row group.

### Quarantine bundle [R3.2, R3.4]
`quarantine/{dataset_id}/{source_object_id}/v{version}/` with `reason.json` (shape: vendored `quarantine-record.v1`) and
`rows.csv` or `source.csv`. See [contracts/storage-layout.md](contracts/storage-layout.md).

### Quality record [R3.9]
`silver/_quality/{dataset_id}/{source_object_id}/v{version}.json`, shape in
[contracts/quality-record.v1.schema.json](contracts/quality-record.v1.schema.json).

### Processing state [R3.10]
- `silver/_state/events/{event_id}.json`: `{ event_id, source_object_id, version, outcome, recorded_at }`.
- `silver/_state/sources/{dataset_id}/{source_object_id}.json`:
  `{ version, file_hash, mapping_version, schema_version, outcome, event_id, partitions[], processed_at }`.
  Plus an optional `claim`: `{ event_id, version, expires_at }`, taken with a conditional write before the first write and cleared by the success write (research D4, FR-036b). A claim is not a success record.
  `SOURCE_CLAIM_LEASE_SECONDS` (default 300, minimum 30, validated at start) sets `expires_at`. It must be greater than `host.json` `functionTimeout`, checked at start.

## State transitions (per delivery) [R3.10]

```text
delivered
  ├─ event marker exists ───────────────────────────► NoOp(DuplicateEvent)      → complete
  ├─ pointer.version > incoming.version, or an unexpired claim with a greater version
  │                                                 ──► NoOp(SupersededVersion)   → complete (+ event marker)
  ├─ unexpired claim by another event, version <= incoming ► SourceBusy        → schedule a copy (delay, counter+1), complete the original;
                                                      after the reschedule limit: dead-letter SourceBusyExhausted + alert
  ├─ pointer.file_hash == incoming.file_hash ───────► NoOp(UnchangedContent)    → complete (+ event marker)
  └─ otherwise: build and validate records and event (Prepare), then claim (conditional write);
     a lost claim re-reads and re-evaluates; the first write comes after the claim
        ├─ file unrecoverable ─► quarantine file, quality ─► success pointer (conditional) ─► QuarantinedFile → complete
        └─ rows ─► silver, quarantine rows, quality, publish ─► success pointer (conditional) ─► Published    → complete
  deterministic defect found in Prepare (InvariantViolation, QuarantineRecordInvalid, QualityRecordInvalid, OutboundEventInvalid)
                                                  → dead-letter at once, nothing written, not retried
  any other failure before the success pointer: nothing recorded → exception → broker redelivers
```

The hash comparison is against the **latest** successful version only (clarified); an equal hash to an older, superseded
version falls through to "process".

## Validation rules carried from the spec

| Rule | Source |
| :--- | :--- |
| `silver + quarantine rows + identical duplicates = source rows`, checked before any write | FR-023 [R3.4] |
| `reason_code` matches `^[A-Z][A-Z0-9_]{2,63}$`; row-scope record states `record_count` ≥ 1 | FR-008, FR-010, FR-020 [R3.2, R3.4] |
| `traceparent` in every record is non-zero and well-formed | FR-027 [R3.8] |
| Event validates against vendored `dataset-validated.v1` in `Prepare`, before the first write and before send | FR-029 [R3.9] |
| Quality record validates against its schema in `Prepare`, before the first write | FR-039 [R3.9] |
| A claim is taken before the first write; a lower version is superseded, a higher one retries as `SourceBusy` | FR-036a, FR-036b [R3.10] |
| Event and record ids are lowercase canonical UUIDs | contracts [R3.9] |
| Frequency source is one of `declared`, `inferred`, `undetermined`; `undetermined` when fewer than 3 distinct timestamps | FR-041 [R3.9 / FR-11a] |
