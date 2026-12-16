# Feature Specification: Silver by Data Date, Quarantine, Idempotent Processing and Quality Record

**Feature Branch**: `003-silver-quarantine-quality`  
**Created**: 2026-12-16  
**Status**: Draft  
**Input**: User description: "Layer 2 processing brief `docs/layer2-processing-spec.md` (brief FR-1..14, brief FR-11a, decisions D1-D5) plus the `docs/contract-migration.md` section 'R3 status'. Already done, not re-specified: R3.1, R3.6, R3.7. In scope, in this order: R3.5 (including the silver collision gap), R3.2, R3.3, R3.4, R3.8, R3.9 (including the optional `data.quality_ref`), R3.10, and the quality record brief FR-11/brief FR-11a. Every requirement and task names its R-number. A dataset version whose hash equals an earlier version of the same source key is a no-op. Gap detection (brief FR-15..18) is out of scope (spec 004)."

## Scope and traceability

This spec covers only the R3 rows of `contract-migration.md` that are **not Done**. It reuses the R-numbers
defined there and mints no new task IDs. Every requirement, scenario and (later) task carries an `[R3.x]` tag.

| R-number | Subject | Brief | Section of this spec |
| :--- | :--- | :--- | :--- |
| R3.5 | Silver partitioned by data date, plus the silver collision gap | brief FR-10 | Story 1 |
| R3.2 | Quarantine layer and `reason.json` record | brief FR-8 | Story 2 |
| R3.3 | Failure routing: DLQ for messages, quarantine for data | brief FR-1, brief FR-2, brief FR-4 | Story 3 |
| R3.4 | Row-level quarantine, reconciliation invariant | brief FR-6, brief FR-7, brief FR-8, brief FR-9 | Story 4 |
| R3.8 | Link the incoming trace, per-message correlation in logs | brief NFR-2 | Story 5 |
| R3.9 | Outbound `dataset-validated` CloudEvent, incl. optional `quality_ref` | brief FR-13, brief FR-14 | Story 6 |
| R3.10 | Idempotent consume on CloudEvent `id`, plus hash no-op | brief FR-3, brief NFR-1 | Story 7 |
| Quality record | Quality record, expected frequency | brief FR-11, brief FR-11a, brief FR-12, brief FR-13 | Story 8 |

`contract-migration.md` assigns **no R-number of its own** to the quality record. This spec files it under
**R3.9** (the only R3 task that references it, through `data.quality_ref`) and tags each requirement
`[R3.9 / brief FR-11]` so the link to the brief stays visible. See Assumptions.

**Out of scope**: gap detection and classification (brief FR-15..18, spec 004); R3.1, R3.6, R3.7 (Done); the
naming-residue cleanups recorded against them (`AdlsDatasetReader` rename, the unreachable correlation
fallback under R3.7); ML/AI anomaly detection; imputation; the recovery loop; per-device mapping (ADR 0006,
but nothing here may preclude it); the choice of metadata/control-plane store (brief section 8, decided in `/plan`).

## Clarifications

### Session 2026-12-16

- Q: What happens to `dataset-validated` when a file is quarantined at file level? → A: Publish nothing. Quarantine the file, write the quality record, complete the message. [R3.3, R3.9]
- Q: When a version's hash equals an earlier version's but not the latest one (v1=A, v2=B, v3=A), is it a no-op? → A: No. The no-op comparison is against the latest successful version of the source key only; v3 is processed and replaces v2's output. [R3.10]
- Q: How is the source key defined? → A: Site, category and originating source URL (`data.source_url`), without the version. [R3.5, R3.10]

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Silver lands by data date and no source file overwrites another (Priority: P1) [R3.5]

A data engineer processes PVDAQ files and expects silver to be organised by the date the readings were
taken, not the date processing ran. Today the partition is the processing date and one silver object is kept
per `{dataset_id}/{date}`, so two different source files of the same category processed on the same day
silently replace each other. The audit found this case in real data: site 9068 has `_v1`/`_v2` copies of the
same source files, and date-range chunks of one category share a `dataset_id` by design.

**Why this priority**: it is silent data loss in the trusted layer. Until it is fixed, processing may only
run one file per category. Every later story writes into silver and depends on this layout.

**Independent Test**: process a fixture whose rows span two data dates, then two different source files
for the same dataset and data date, and inspect silver. No other story is needed.

**Acceptance Scenarios**:

1. **Given** a file whose rows span two data dates, **When** it is processed, **Then** silver contains exactly two date partitions matching those dates, and each holds only that date's rows. [R3.5]
2. **Given** that file has been processed, **When** the same source file is processed again, **Then** the partition set and row counts are unchanged and no duplicate rows exist. [R3.5]
3. **Given** two different source files with the same `dataset_id` and a shared data date, **When** both are processed in either order, **Then** both files' rows survive in silver. [R3.5]
4. **Given** two source files already in silver for the same data date, **When** one of them is re-run, **Then** only that file's own output is replaced and the other file's output is untouched. [R3.5]
5. **Given** a source file whose newer version no longer contains a date the earlier version wrote, **When** the newer version is processed, **Then** the partition left over from the earlier version for that source is removed, so silver reflects only the current version of that source. [R3.5]

---

### User Story 2 - Rejected data is kept in quarantine with a full reason record (Priority: P2) [R3.2]

An operator needs rejected data to be retrievable and explainable. Today the `quarantine` setting exists and
the contract is vendored, but nothing writes to it. A rejected file or set of rows must land in `quarantine`
with a machine-readable `reason.json` carrying the reason code, the full source identity and the trace
context, so it can be re-driven later (for example once ADR 0006 mappings exist).

**Why this priority**: Stories 3 and 4 route data into quarantine; without the layer and its record
nothing can be routed.

**Independent Test**: feed a file that cannot be parsed at all and check that exactly one object appears in
`quarantine` with a valid `reason.json`.

**Acceptance Scenarios**:

1. **Given** a file that cannot be parsed at all, **When** it is processed, **Then** exactly one object appears in `quarantine` and its `reason.json` names the reason code. [R3.2]
2. **Given** any quarantine write, **When** `reason.json` is produced, **Then** it validates against the vendored quarantine record contract before it is written; an invalid record is never written. [R3.2]
3. **Given** a `reason.json`, **When** it is read, **Then** it carries the reason code, source identity (vendor, site, device `null`, category, source URI, version), `correlation_id`, `traceparent`, `quarantined_by` and `quarantined_at`; the reason-specific extras (for example detected encoding) sit in the open `detail` object. [R3.2]
4. **Given** a new reason code (for example `UNMAPPED_SCHEMA`), **When** it is introduced, **Then** no message contract changes. [R3.2]
5. **Given** two different quarantined files, or two versions of one source, **When** both are quarantined, **Then** neither overwrites the other's object or `reason.json`. [R3.2]
6. **Given** a fresh local environment, **When** it is seeded, **Then** the `quarantine` container exists. [R3.2]

---

### User Story 3 - Bad messages dead-letter; bad data is quarantined and the message completes (Priority: P3) [R3.3]

An operator reading the queue wants the dead-letter sub-queue to hold only unprocessable **messages**.
Readable-but-invalid **data** must not clog it: it goes to quarantine and the message completes.

**Why this priority**: it changes what operators see and what gets retried; it needs Story 2's writer.

**Independent Test**: send one message with an unparseable envelope and one with readable but invalid data;
check the dead-letter sub-queue and quarantine for each.

**Acceptance Scenarios**:

1. **Given** a message whose data is readable but invalid (empty dataset, unsupported encoding, schema validation failure), **When** it is processed, **Then** the dead-letter sub-queue stays empty, quarantine output exists, a quality record is written, no `dataset-validated` event is published, and the message is completed. [R3.3, R3.9]
2. **Given** a message with an unparseable envelope, an invalid storage path, an unknown schema, a missing source file or an unrecognised `type`, **When** it is processed, **Then** it is dead-lettered with a distinct reason and nothing is written to quarantine. [R3.3]
3. **Given** a genuinely unrecognised exception, **When** it occurs, **Then** the message is neither completed nor quarantined; it is retried by the broker. [R3.3]
4. **Given** a reconciliation mismatch, a `reason.json` that fails its contract, a quality record that fails its schema, or an outbound event that fails its contract, **When** it is detected before the first write, **Then** the message is dead-lettered at once with reason `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid` or `OutboundEventInvalid`, an operator alert is raised, nothing is written to silver, quarantine or quality, and the message is not retried. [R3.3, R3.4, R3.2]
5. **Given** the old PascalCase reason names (`ValidationFailed`, `EmptyDataset`, `UnsupportedEncoding`), **When** data problems are quarantined, **Then** they appear as `SCHEMA_VALIDATION_FAILED`, `EMPTY_DATASET`, `UNSUPPORTED_ENCODING`. [R3.3]

---

### User Story 4 - Invalid rows are quarantined, valid rows reach silver (Priority: P4) [R3.4]

A data engineer wants one bad row to stop costing them the whole file. Valid rows go to silver, invalid rows
go to quarantine with a per-row reason, and the numbers always add up.

**Why this priority**: it is the core data-quality behaviour. Today any invalid row fails the entire file.

**Independent Test**: process fixtures with K=0, 0<K<N and K=N invalid rows out of N and compare counts.

**Acceptance Scenarios**:

1. **Given** N rows of which K are invalid (0<K<N), **When** processed, **Then** silver holds N-K rows, quarantine holds K rows each with a reason code, the message completes, and the identity is asserted, not assumed. [R3.4]
2. **Given** K=0, **When** processed, **Then** nothing is written to quarantine. [R3.4]
3. **Given** K=N, **When** processed, **Then** nothing is written to silver, quarantine holds N rows, and the message completes. [R3.4]
4. **Given** a row-scoped quarantine record, **When** written, **Then** it states how many rows it covers (at least 1), and each row entry may carry its own reason code, which can differ from the record-level one. [R3.4]
5. **Given** duplicate readings for the same device/site, signal and timestamp, **When** values are identical, **Then** the extras are dropped and counted; **When** values conflict, **Then** the rows are quarantined as `DUPLICATE_CONFLICT`. [R3.4]
6. **Given** any processed file, **When** counts are reported, **Then** silver rows + quarantine rows + identical-duplicate rows = source rows, and a violation is detected before any write and dead-lettered as `InvariantViolation`, not logged and ignored and not retried (FR-023). [R3.4]
7. **Given** a file where no row is recoverable, **When** processed, **Then** it is quarantined at file level. File scope is reserved for this case. [R3.4]

---

### User Story 5 - An operator can follow one message end to end (Priority: P5) [R3.8]

An operator investigating a problem wants the processing trace attached to the ingestion trace that produced
the message, and every log line for that message to carry its correlation id.

**Why this priority**: quarantine and outbound records must carry a correct trace context (Stories 2 and 6),
and it is what makes the rest diagnosable.

**Independent Test**: process one message with a known `traceparent` and scrape its logs and outbound event.

**Acceptance Scenarios**:

1. **Given** a message whose `traceparent` is on the broker application properties (or only in the envelope), **When** processing starts, **Then** the processing activity's trace id equals the trace-id of that `traceparent`; the application property wins, the envelope is the fallback. [R3.8]
2. **Given** one message, **When** it is processed, **Then** every log line emitted by the function and by the handler for that message carries that message's `correlation_id`, not a per-call generated one. [R3.8]
3. **Given** one message, **When** it is processed to completion, **Then** the outbound event carries the same `correlation_id` as the inbound message. [R3.8]
4. **Given** quarantine records written while handling the message, **When** inspected, **Then** their `traceparent` belongs to the same trace. [R3.8]

---

### User Story 6 - Downstream gets a valid `dataset-validated` CloudEvent (Priority: P6) [R3.9]

A downstream consumer expects a standards-shaped event naming where silver and the quality record are,
instead of today's flat `dataset.bronze.available` JSON.

**Why this priority**: it is the hand-off to everything after Layer 2 and is published only after Stories 1-5 and 8 have written their outputs.

**Independent Test**: process a valid file and validate the emitted message against the vendored
`dataset-validated.v1` contract.

**Acceptance Scenarios**:

1. **Given** a successful run, **When** the event is emitted, **Then** it validates against the vendored `dataset-validated.v1` contract, carries `specversion`, and is sent with the CloudEvents content type on the `dataset-validated` queue. [R3.9]
2. **Given** the emitted event, **When** inspected, **Then** its type is `solar.pvdaq.dataset.validated.v1`, `silver_path` names the dataset's partition root in blob-endpoint form (not a single file), `schema_version` and `source_vendor` are envelope attributes, and there is no `published_at`. [R3.9]
3. **Given** the quality record has been written, **When** the event is emitted, **Then** `data.quality_ref` holds its absolute blob-endpoint URI. The field is optional in the contract, but this service always sends it. [R3.9 / brief FR-13]
4. **Given** K=N (every row quarantined), **When** processed, **Then** an event with `record_count` 0 is published. [R3.9]
5. **Given** any write (silver, quarantine, quality) has failed, **When** the run ends, **Then** no event is published. [R3.9]
6. **Given** the event, **When** inspected, **Then** `correlation_id` equals the inbound one and `traceparent` is the processing span's. [R3.9]

---

### User Story 7 - Duplicate deliveries and unchanged re-ingestions do no work (Priority: P7) [R3.10]

An operator wants redelivery (for example after a lock-renewal race) and re-ingestion of unchanged bytes to be
harmless: no second write, no second event, and the message still completes.

**Why this priority**: it protects Stories 1, 4 and 6 from double effects. It needs a durable record of
successful runs.

**Independent Test**: deliver the identical event twice, then deliver a new event whose file hash equals an
earlier version's.

**Acceptance Scenarios**:

1. **Given** an event already processed successfully, **When** the identical CloudEvent (same `id`) is delivered again, **Then** the first delivery produced exactly one silver write and one outbound publish, the second produces zero additional writes and zero additional publishes, and the second message is completed (not dead-lettered, not left for redelivery). [R3.10]
2. **Given** a run that failed part-way, **When** the message is redelivered, **Then** it is processed in full; the `id` is recorded only after success, never before. [R3.10]
3. **Given** a dataset version whose `file_hash` equals that of the latest successfully processed version of the same source key, **When** it arrives (with a new CloudEvent `id`), **Then** it is a no-op: no silver, quarantine or quality write, no publish, the message completes, and the skip is logged and counted with a reference to that version. [R3.10]
4. **Given** a version whose hash differs from the latest successful version of the same source key (including a revert to the content of an older version, e.g. v1=A, v2=B, v3=A), **When** it arrives, **Then** it is processed and replaces that source's earlier output (Story 1, scenarios 4-5). [R3.10 / R3.5]
5. **Given** a redelivery after a failure that happened after the outbound publish but before the success record, **When** it is reprocessed, **Then** the re-published event has the same CloudEvent `id`, so a consumer or the broker can recognise it as the same event. [R3.10]
6. **Given** the same `(dataset_id, version)` processed twice, **When** outputs are compared, **Then** silver, quarantine and quality outputs are identical, ignoring only `quarantined_at` in `reason.json` and `processed_at` in the quality record. [R3.10]

---

### User Story 8 - Every processed dataset version has a quality record (Priority: P8) [R3.9 / brief FR-11, brief FR-11a]

An analyst or Layer 3 needs to know how complete and how trustworthy each processed dataset version is,
without re-validating it and without any ML service.

**Why this priority**: it is the last output to be produced and the one `quality_ref` points to. Gaps are added by spec 004 and are not part of it.

**Independent Test**: process fixtures with regular, irregular and sparse series and read the quality record.

**Acceptance Scenarios**:

1. **Given** a processed dataset version, **When** processing ends, **Then** exactly one quality record exists for it with: `dataset_id`, `version`, `correlation_id`, source class, row counts (source / silver / quarantine / duplicates), quarantine counts by reason code, observed time range, and the source-timezone assumption. [R3.9 / brief FR-11]
2. **Given** a series with at least 3 timestamps, **When** no frequency is declared, **Then** the expected frequency is the median interval snapped to the nearest of 1, 5, 10, 15, 30, 60 minutes, with `frequency_source = "inferred"`. [R3.9 / brief FR-11a]
3. **Given** the mapping declares a frequency, **When** it is used, **Then** `frequency_source = "declared"`, and if the inferred step differs, `frequency_mismatch = true`. [R3.9 / brief FR-11a]
4. **Given** a series with fewer than 3 timestamps, **When** assessed, **Then** `frequency_source = "undetermined"`. [R3.9 / brief FR-11a]
5. **Given** each series, **When** assessed, **Then** the record states its completeness ratio, mapping version and the number of blank cells written as null. [R3.9 / brief FR-11]
6. **Given** a re-run of the same dataset version, **When** outputs are compared, **Then** the quality record is replaced, not duplicated, and is identical to the first except for `processed_at`. [R3.9 / brief FR-11, brief FR-12]
7. **Given** two different source files of one dataset, **When** both are processed, **Then** each has its own quality record; neither overwrites the other's. [R3.9 / R3.5]
8. **Given** no ML/AI service is reachable, **When** a dataset is processed, **Then** the quality record is still produced. [R3.9 / brief FR-12]

---

### Edge Cases

- **Empty file / header-only file**: no rows to recover, so file-level quarantine (`EMPTY_DATASET`), a quality record, no outbound event; the message completes. [R3.3, R3.4, R3.9]
- **All rows invalid (K=N)**: nothing in silver, N rows in quarantine, event published with `record_count` 0. [R3.4, R3.9]
- **Unparseable or wrongly encoded file**: file-level quarantine, one object plus `reason.json`, a quality record, no outbound event (decided in Clarifications). [R3.2, R3.3, R3.9]
- **Mixed timezones in one file**: all timestamps are normalised to UTC before the data date is taken; the source-timezone assumption is recorded in the quality record. [R3.5, R3.9 / brief FR-5]
- **Out-of-order timestamps**: rows are placed by data date regardless of order in the file; the output is the same for any row order. [R3.5]
- **Midnight boundary**: a reading at 23:59:59 and one at 00:00:00 UTC land in different partitions. [R3.5]
- **Newer version drops a date**: stale partition of that source is removed (Story 1, scenario 5). [R3.5]
- **Partial failure across several partitions**: a failure after some partitions are written leaves the message uncompleted; the redelivery rewrites to the same partitions with no duplicates. [R3.5, R3.10]
- **Hash equals an older version that is not the latest** (v1 hash A, v2 hash B, v3 hash A): v3 is processed and replaces v2's output (decided in Clarifications), so silver never lags the source. [R3.10]
- **An older version arrives after a newer one succeeded** (redelivery or race): superseded no-op; silver keeps the newer content. [R3.10, R3.5]
- **A `reason.json`, quality record or outbound event that fails its contract, or a reconciliation mismatch**: all are found in the prepare step, before the first write; the message is dead-lettered with `QuarantineRecordInvalid`, `QualityRecordInvalid`, `OutboundEventInvalid` or `InvariantViolation`, alerted, not retried, and no partial output exists. [R3.2, R3.4, R3.3, R3.9]
- **Two versions of one source processed at the same time**: the first to claim the source key proceeds; a lower version is superseded with no output; a higher version is rescheduled as `SourceBusy` (a delayed copy, original completed) until the claim is released or expires, and dead-lettered as `SourceBusyExhausted` if that takes more than the reschedule limit, so only the newer output survives. [R3.10, R3.5]
- **Hash matches a version that never succeeded**: not a no-op; only versions with a recorded success count. [R3.10]
- **Unknown reason code appears**: accepted by shape; no message contract changes. [R3.2]
- **Quarantine record exceeds the row-detail bound**: the per-row list is truncated; the quarantined data object stays authoritative. [R3.2, R3.4]
- **`quality_ref` absent from an older consumer's copy of the contract**: the data object is open, so an event carrying it still validates. [R3.9]
- **Outbound traceparent**: never an all-zero synthesised context; if no valid inbound context exists the envelope has already failed validation (R3.7). [R3.8, R3.9]

## Requirements *(mandatory)*

### Functional Requirements

**Silver by data date and collision fix [R3.5]**

- **FR-001** [R3.5]: The system MUST derive each record's silver partition from the record's own timestamp, normalised to UTC (the data date), never from processing time.
- **FR-002** [R3.5]: A source file spanning N data dates MUST produce exactly N date partitions.
- **FR-003** [R3.5]: Silver output MUST be keyed on source identity as well as dataset and data date, so two different source files with the same `dataset_id` and data date both survive.
- **FR-004** [R3.5]: Re-running a source file MUST replace only that source's own output, deterministically and without appending duplicates, and MUST land in the same partitions with unchanged counts.
- **FR-005** [R3.5]: Processing a newer version of a source MUST remove output left by an earlier version of the same source in partitions the newer version no longer produces.
- **FR-006** [R3.5]: Silver output MUST be identical for any ordering of the input rows.

**Quarantine layer [R3.2]**

- **FR-007** [R3.2]: Rejected data MUST be written to the `quarantine` container together with a `reason.json` sidecar.
- **FR-008** [R3.2]: Every `reason.json` MUST carry reason code, scope, source identity (vendor, site, device `null`, category, source URI, version), `correlation_id`, `traceparent`, `quarantined_by`, `quarantined_at`, and mapping/schema version when resolved.
- **FR-009** [R3.2]: Every `reason.json` MUST be validated against the vendored quarantine record contract before being written; the record MUST be built and validated in the run's prepare step, before the first write, so an invalid record leaves no partial silver or quarantine output. An invalid record is a deterministic defect: the message MUST be dead-lettered immediately with the distinct reason `QuarantineRecordInvalid`, MUST raise an operator alert, and MUST NOT be retried. The same rule applies to the quality record (`QualityRecordInvalid`, FR-039) and the outbound event (`OutboundEventInvalid`, FR-029); the four deterministic reasons are `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid`, `OutboundEventInvalid`.
- **FR-010** [R3.2]: The reason-code vocabulary MUST be open: a code is accepted by shape, and adding one MUST NOT require a message-contract change. Reason-specific context goes in the open `detail` object.
- **FR-011** [R3.2]: Quarantine objects MUST be keyed on source identity and version so one rejection never overwrites another, and re-processing the same version replaces only its own.
- **FR-012** [R3.2]: The local seeding step MUST create the `quarantine` container.

**Failure routing [R3.3]**

- **FR-013** [R3.3]: Unprocessable **messages** (`DeserializationFailed`, `InvalidStoragePath`, `UnknownSchema`, `SourceFileNotFound`, `ServiceBusPublishFailed` for a non-transient broker failure, unrecognised type, envelope validation failure) MUST dead-letter with a distinct reason and MUST NOT write to quarantine.
- **FR-014** [R3.3]: Readable-but-invalid **data** (`EmptyDataset`, `UnsupportedEncoding`, schema validation failure) MUST be quarantined using the reason codes `EMPTY_DATASET`, `UNSUPPORTED_ENCODING`, `SCHEMA_VALIDATION_FAILED`, and the message MUST be completed, leaving the dead-letter sub-queue empty.
- **FR-015** [R3.3]: A genuinely unrecognised exception MUST NOT be completed, dead-lettered by default, or quarantined; it MUST propagate so the broker retries. The deterministic defects `InvariantViolation` (FR-023), `QuarantineRecordInvalid` (FR-009), `QualityRecordInvalid` (FR-039) and `OutboundEventInvalid` (FR-029) are recognised and are not retried. A `SourceBusy` claim conflict (FR-036b) is transient: it is rescheduled, not abandoned and not retried by the broker; only after `SOURCE_BUSY_MAX_RESCHEDULES` does it dead-letter as `SourceBusyExhausted` (with an alert).
- **FR-016** [R3.3]: The service MUST NOT hard-code anything that prevents a missing mapping from becoming a quarantine with `UNMAPPED_SCHEMA` (ADR 0006) later; until then `UnknownSchema` stays a dead-letter reason.
- **FR-017** [R3.3]: A message MUST be completed only after every output its outcome requires is durably written (brief FR-3): silver, quarantine, quality and the outbound event for a dataset with silver; quarantine and quality only for a file-level quarantine. It always ends in an explicit complete or dead-letter.

**Row-level quarantine [R3.4]**

- **FR-018** [R3.4]: The validation step MUST partition rows into accepted and rejected instead of failing the whole file; rejected rows MUST each carry a reason code.
- **FR-019** [R3.4]: File-level quarantine MUST be reserved for files with no recoverable rows.
- **FR-020** [R3.4]: A row-scoped record MUST state the number of rows it covers (at least 1); row entries MAY carry their own reason code.
- **FR-021** [R3.4]: Duplicates on (device/site, signal, timestamp) with identical values MUST be dropped and counted; with conflicting values they MUST be quarantined as `DUPLICATE_CONFLICT`.
- **FR-022** [R3.4]: Rows MUST be validated for required fields, types, physical ranges defined in the mapping, and timestamp sanity: not in the future, and not before the source's known start. "In the future" means later than processing time plus `FUTURE_TIMESTAMP_TOLERANCE_MINUTES` (integer, at least 0, default 0), validated when the host starts; an invalid value fails startup.
- **FR-023** [R3.4]: Silver rows + quarantine rows + identical-duplicate rows MUST equal source rows; the check MUST run in code on every dataset, before the run's first write, and be emitted as a metric. A violation is a deterministic defect: the message MUST be dead-lettered immediately with the distinct reason `InvariantViolation`, MUST raise an operator alert, MUST NOT be retried, and MUST leave no silver or quarantine output.
- **FR-024** [R3.4]: K=0 MUST write nothing to quarantine; K=N MUST write nothing to silver, and the run MUST still complete normally.

**Trace and correlation [R3.8]**

- **FR-025** [R3.8]: The incoming `traceparent` MUST be read from the broker application properties, falling back to the envelope, and used so the processing activity shares its trace id.
- **FR-026** [R3.8]: Every log line produced while handling one message, including those of the function entry point, MUST carry that message's `correlation_id`.
- **FR-027** [R3.8]: The outbound event and any quarantine record MUST carry the inbound `correlation_id` and a trace context from the same trace.
- **FR-028** [R3.8]: Metrics MUST cover rows in/out per destination, quarantine by reason code, processing duration and dead-letter count (brief NFR-2).

**Outbound event [R3.9]**

- **FR-029** [R3.9]: The service MUST publish `solar.pvdaq.dataset.validated.v1` as a CloudEvent on the `dataset-validated` queue, with the CloudEvents content type, validating against the vendored contract and carrying `specversion`, `source`, `id`, `time`, `datacontenttype`, `dataschema`, `source_vendor`, `schema_version`, `correlation_id`, `traceparent`. The event MUST be built and validated in the run's prepare step, before the first write (its `id`, silver path, record count and `quality_ref` are all known by then); an event that fails validation is a deterministic defect: dead-lettered at once as `OutboundEventInvalid`, with an operator alert, never retried and never sent.
- **FR-030** [R3.9]: `data.silver_path` MUST name the dataset's partition root in blob-endpoint form; `data.record_count` MUST be the silver row count and MAY be 0.
- **FR-031** [R3.9]: The flat `bronze_path` and `published_at` fields and the `dataset.bronze.available` name MUST NOT be emitted; the queue setting and outbound names that still say "bronze" MUST be renamed.
- **FR-032** [R3.9]: The service MUST publish only after all writes (silver, quarantine, quality) have succeeded, and MUST NOT publish when a run ends in file-level quarantine.
- **FR-033** [R3.9]: The event's `id` MUST be derived deterministically from the inbound event `id`, so a republish after a partial failure carries the same `id` (also the broker message id).

**Idempotency [R3.10]**

- **FR-034** [R3.10]: The service MUST keep a durable record of successfully processed events keyed on the CloudEvent `id` (not `correlation_id`), written only after a fully successful run.
- **FR-035** [R3.10]: A delivery whose `id` is already recorded MUST produce zero writes and zero publishes and MUST complete the message.
- **FR-036** [R3.10]: The service MUST keep a durable record, per source key, of the latest successfully processed version and its `file_hash`. A version whose hash equals that of the latest successfully processed version of the same source key MUST be a no-op: no silver, quarantine or quality write, no publish, message completed, skip logged and counted with a reference to that version. A hash equal only to an older, superseded version MUST NOT be a no-op.
- **FR-036a** [R3.10 / R3.5]: A version lower than the latest successfully processed version of the same source key MUST be a no-op (superseded): it MUST NOT overwrite the newer version's output; the message completes and the skip is logged and counted. The latest-version pointer MUST be updated with a conditional write (ETag compare-and-swap). If the conditional write fails and a re-read shows the version is now superseded, the handler MUST treat the message as superseded: no output, message completed, skip logged and counted. (Added during `/speckit.plan`, kept by the owner: see research.md D4.)
- **FR-036b** [R3.10 / R3.5]: So that a superseded run really leaves no output, a run MUST take a claim on the source key with a conditional write **before its first write**, and MUST record success in the pointer only after all outputs (the success write is also conditional). A claim is not a success record: the hash no-op, the event marker and FR-037 look only at recorded successes. While another event holds an unexpired claim on the same source key, a higher or equal version MUST NOT write: it ends in `SourceBusy`, which MUST NOT abandon the message (an abandon would use up a delivery attempt). Instead the service MUST schedule a copy of the message for `SOURCE_BUSY_RETRY_DELAY_SECONDS` later (integer at least 1, default 30), carrying a reschedule counter in an application property (`source_busy_reschedules`, incremented on each copy; the body and the other application properties carried over), and then complete the original. After `SOURCE_BUSY_MAX_RESCHEDULES` reschedules (integer at least 1, default 10) the message MUST be dead-lettered with the distinct reason `SourceBusyExhausted` and an operator alert, and MUST NOT be rescheduled again. A lower version is superseded. A claim expires after `SOURCE_CLAIM_LEASE_SECONDS` (default 300) and the same event id may re-take its own claim at once. At startup the service MUST validate that `SOURCE_CLAIM_LEASE_SECONDS` is an integer greater than the `functionTimeout` set in `host.json`, so a run cannot outlive its claim; a `host.json` without `functionTimeout`, or a lease not greater than it, fails startup, and the two `SOURCE_BUSY_*` settings are validated at startup too. Two versions of one source processed concurrently MUST end with only the newer version's output present. (Added after the `/speckit.analyze` review of FR-036a: a pointer written last cannot stop an older run from overwriting newer output first.)
- **FR-037** [R3.10]: A failed run MUST NOT leave an idempotency or hash record, so the message stays eligible for redelivery.
- **FR-038** [R3.10]: Processing the same `(dataset_id, version)` twice MUST produce identical silver, quarantine and quality outputs, ignoring only the `quarantined_at` field of `reason.json` and the `processed_at` field of the quality record.

**Quality record [R3.9 / brief FR-11, brief FR-11a]**

- **FR-039** [R3.9 / brief FR-11]: The record MUST be built and validated against its schema in the run's prepare step, before the first write; an invalid record is a deterministic defect: dead-lettered at once as `QualityRecordInvalid`, with an operator alert, never retried. For each processed dataset version the service MUST write one quality record containing `dataset_id`, `version`, `correlation_id`, source class, row counts (source, silver, quarantine, duplicates), quarantine counts by reason code, observed time range, the processing timestamp (`processed_at`, once per record) and the source-timezone assumption (`assumed_utc`, `explicit_offset`, `mixed`, or `not_applicable` for a file-level quarantine).
- **FR-039a** [R3.9 / brief FR-11]: For a file-level quarantine the record MUST still be written, stating the reason code and whatever counts are determinable (source rows where known, silver 0, quarantine count); observed range and series are omitted.
- **FR-040** [R3.9 / brief FR-11]: The record MUST contain, per series: expected frequency, `frequency_source`, completeness ratio, mapping version, and the number of blank cells written as null for that column. A declared expected frequency is any positive whole number of minutes; only an inferred one is snapped to the standard steps.
- **FR-041** [R3.9 / brief FR-11a]: With no declared frequency, expected frequency MUST be the median interval between consecutive timestamps snapped to the nearest of 1, 5, 10, 15, 30, 60 minutes, recorded as `inferred`; a declared value in the mapping MUST win and be recorded as `declared`, with `frequency_mismatch = true` when the inferred step differs; a series with fewer than 3 timestamps MUST be `undetermined`.
- **FR-042** [R3.9 / brief FR-12]: Quality MUST be deterministic and MUST NOT depend on any ML/AI service.
- **FR-043** [R3.9 / brief FR-11, R3.5]: The quality record MUST be keyed on source identity and version so two source files of one dataset never overwrite each other's record, and MUST be replaced, not appended, on re-run.
- **FR-044** [R3.9 / brief FR-13]: The quality record MUST NOT be embedded in the event; the event MUST reference it through `data.quality_ref`. Physical format and location are decided in `/plan`.
- **FR-045** [R3.9 / brief FR-11]: Quality records MUST NOT contain gap data; gaps are added by spec 004.

### Key Entities

- **Dataset version**: one append-only ingestion of a source file, identified by `(site_id, category, version)` with a content hash and a CloudEvent `id`. [R3.10]
- **Source key**: the identity of a source file independent of its version; two versions of the same file share it, two different files do not. [R3.5, R3.10]
- **Silver partition**: the set of canonical records for one dataset, one data date and one source key. [R3.5]
- **Quarantine record**: rejected rows or a rejected file plus its `reason.json` (reason code, scope, source identity, trace context). [R3.2, R3.4]
- **Quality record**: the per-dataset-version summary of counts, reasons, range and per-series frequency and completeness. [R3.9 / brief FR-11]
- **Processing record**: the durable note that an event `id` and a source-key hash were successfully processed. [R3.10]
- **Dataset-validated event**: the outbound CloudEvent naming the silver partition root, record count and quality record. [R3.9]

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: After processing any set of source files, 100% of rows from different source files with the same dataset and data date are present in silver (zero rows lost to overwrites). [R3.5]
- **SC-002**: Processing the same source file twice leaves silver, quarantine and quality outputs byte-identical, excluding only `quarantined_at` in `reason.json` and `processed_at` in the quality record, with zero duplicate rows. [R3.5, R3.10]
- **SC-003**: For every processed dataset, source rows = silver rows + quarantine rows + identical duplicates; the check is applied to 100% of runs and a mismatch fails the run. [R3.4]
- **SC-004**: A readable-but-invalid dataset leaves the dead-letter sub-queue empty in 100% of test cases, and an unprocessable message writes nothing to quarantine in 100% of test cases. [R3.3]
- **SC-005**: 100% of quarantine records validate against the vendored contract; an invalid record is never persisted. [R3.2]
- **SC-006**: A duplicate delivery of an already-processed event produces 0 additional writes and 0 additional events, and the message completes. A new version with an unchanged hash does the same. [R3.10]
- **SC-007**: 100% of emitted events validate against the vendored `dataset-validated.v1` contract and carry a reference to an existing quality record. [R3.9]
- **SC-008**: Every processed message yields one trace joined to the producer's trace, and every log line for that message carries its correlation id, visible in the monitoring backend within 5 minutes. [R3.8]
- **SC-009**: For each processed dataset version exactly one quality record exists and it is produced with no ML/AI service reachable. [R3.9 / brief FR-12]
- **SC-010**: The full scenario set (spanning two dates, collisions, K=0/K/N, empty and header-only files, mixed timezones, duplicate conflicts, out-of-order rows, duplicate delivery, hash no-op, concurrent versions, the four deterministic defects) passes in the automated unit and integration tests. A manual run on the local emulator stack from a clean start, with one valid file and one file with known invalid rows, proves the wiring: silver, quality record, quarantine bundle, outbound event and an empty dead-letter sub-queue on real storage. [R3.5, R3.2, R3.3, R3.4, R3.10]

## Assumptions

- **Source key** = site, category and the originating source URL (`data.source_url`), excluding version (decided in Clarifications). This is what makes `_v1`/`_v2` copies of one file replace each other while distinct files, including date-range chunks of one category, coexist. How it is encoded into object names is a `/plan` decision. [R3.5, R3.10]
- **Data date** is the UTC calendar date of the normalised timestamp. The site-local night window used by gap detection belongs to spec 004. [R3.5]
- **Quality record has no R-number** in `contract-migration.md`; it is filed under R3.9 via `quality_ref`. The Contract Owner may want to assign one. [R3.9]
- **No event after file-level quarantine** (decided, see Clarifications): K=N (row-level) still publishes with `record_count` 0, as R3.4 requires. [R3.4, R3.9]
- **Hash rule** (decided in Clarifications): a hash equal to the latest successful version of the same source key is a no-op; equality with an older superseded version is not. This narrows the brief's wording "an earlier version". [R3.10]
- **Idempotency storage** is decided in `/plan` per brief section 8 (recommendation: no new infrastructure beyond what ADR 0005 allows); this spec states only that it is durable and written after success. [R3.10]
- **R3.8 and R3.2 / R3.9**: the inbound envelope already carries a valid `traceparent` (enforced by R3.7), so quarantine records and the outbound event can be built from it; R3.8 makes the processing span the correct parent. Planning sequences R3.8 before the R3.9 acceptance run. [R3.2, R3.8, R3.9]
- **Vendored contracts** (`dataset-available.v1`, `dataset-validated.v1` incl. optional `quality_ref`, `quarantine-record.v1`) are shared contracts owned by the Contract Owner and are not changed here (AGENTS.md section 5). [R3.2, R3.9]
- **Silver is rebuilt from bronze**: before the first run with the new silver layout, the `silver` container is emptied once, so no output from the old layout (`{dataset_id}/{processing-date}/data.parquet`) sits beside the new one. Bronze is immutable and complete, so nothing is lost. [R3.5]
- **ADR 0001 amendment is a prerequisite for R3.5**: the silver object name `{dataset_id}/{data_date}/{source_object_id}.parquet` is a layout decision outside this repo; the Contract Owner amends ADR 0001 before US1 starts (hand-off task T085). [R3.5]
- **Task rule**: every task generated from this spec names the R-number(s) it implements; no new R-numbers are minted. [all]
- **Performance** is not specified; it is defined in `/plan` once real file sizes are measured (brief NFR-5).
