# Phase 0 Research: Silver by Data Date, Quarantine, Idempotent Processing and Quality Record

**Spec**: [spec.md](spec.md) | **Date**: 2026-12-16

Every decision names the R-number(s) it serves. No `NEEDS CLARIFICATION` remains: the three open
points from `/speckit.specify` were closed in `/speckit.clarify`; the rest were resolved below from the
code audit (read-only), the ADRs and the vendored contracts.

## Findings from the code audit that shape the design

These are facts in the current code, not assumptions. Each one changes a design decision.

| # | Finding | Where | Consequence |
| :--- | :--- | :--- | :--- |
| A1 | `ingestion_time` is stamped with `DateTimeOffset.UtcNow` at processing time | `ProcessDatasetCommandHandler.cs:107`, `SchemaTransformer.cs:17` | Silver bytes differ on every run, so the "byte-identical on re-run" acceptance (brief criterion 5, SC-002) cannot hold. See D6. |
| A2 | An empty numeric cell fails validation as `NumericParse`, and where validation is bypassed the transformer coerces an unparseable value to `0` | `DataQualityValidator.cs:89-96`, `SchemaTransformer.cs:67-69` | With row-level quarantine, any blank sensor cell would quarantine its whole row (K tends to N on real PVDAQ data), and a coercion to 0 would be silent data corruption. See D7. |
| A3 | `SchemaTransformer` falls back to `UtcNow` when a timestamp does not parse | `SchemaTransformer.cs:71-77` | The data date would silently become processing date. Must fail fast instead. See D5. |
| A4 | `CsvParserService` row index is 1-based (`rowIndex++` before yield) | `CsvParserService.cs:42-46` | `quarantine-record.v1` wants zero-based. Convert at the quarantine boundary. See D8. |
| A5 | The inbound partial model reads 4 envelope fields and 3 data fields | `ProcessDatasetFunction.cs:243-256` | Needs `id`, `traceparent`, `ingestion_timestamp`, `mapping_version`, and `data.version`, `data.file_hash`, `data.source_url`. See D11. |
| A6 | `Program.cs` does not call `builder.Logging.AddOpenTelemetry(... IncludeScopes = true)` | `Program.cs` (absent) | Constitution IX requires scopes enabled; without it the correlation scope may not reach exported logs. R3.8's log assertion must verify this, not assume it. |
| A7 | Mapping model has no declared frequency, no earliest-timestamp bound, no source class | `VendorSchemaMapping.cs` | Optional properties are added to the model only; changing the registry JSON is Contract Owner work. See D9, D10. |
| A8 | Service Bus `maxConcurrentCalls` is 16 | `host.json` | Two versions of one source can be processed concurrently. See D4. |
| A9 | `ServiceBusEventPublisher` sets a fresh `Guid` `MessageId` per publish and `application/json` | `ServiceBusEventPublisher.cs:33-39` | Replaced wholesale for R3.9; deterministic id is required by R3.10. |

## Decisions

### D1. Source object identity and silver layout [R3.5]

- **Decision**: `source_object_id` = first 16 lowercase hex characters of SHA-256 over the UTF-8 bytes of
  `data.source_url`, exactly as received. Silver object: `{dataset_id}/{yyyy-MM-dd}/{source_object_id}.parquet`
  in the `silver` container. The event's `silver_path` is the blob URI of the dataset prefix
  `{dataset_id}/`, which is the partition root named by the contract.
- **Rationale**: the clarified source key is site + category + `source_url` without version. `dataset_id` already
  encodes site + category, so the hash of the URL completes it. A hash is filename-safe whatever characters the URL
  holds, is stable across versions of one file (so `_v1`/`_v2` replace each other), and differs between distinct
  files and date-range chunks. It matches the shape the migration doc itself suggested
  (`{dataset_id}/{data_date}/{source_object_id}.parquet`).
- **Alternatives**: the bronze object path (rejected: the ADR 0001 amendment that would make bronze names stable is
  only proposed, and `ingestion_date` is in the path, so a re-ingestion changes it); readable URL basename (rejected:
  not guaranteed unique, may contain unsafe characters); full 64-hex hash (rejected: unreadably long, 64 bits is ample
  for the number of source files per dataset).

### D2. Quality record location and format [R3.9 / brief FR-11, brief FR-13]

- **Decision**: one JSON document per dataset version at
  `silver/_quality/{dataset_id}/{source_object_id}/v{version}.json`. `data.quality_ref` is its blob URI.
- **Rationale**: it is a single nested record (counts, reason map, per-series list), which JSON expresses directly and
  keeps human-readable; the brief's Parquet default is a proposal ("decided in `/plan`"). The `_quality` prefix starts
  with an underscore, which Parquet/Hive-style readers skip by convention, so Layer 3 reading `{dataset_id}/*/*.parquet`
  never trips over it. Keying on source object and version means two source files never collide (spec FR-043) and each
  version keeps its own history, as "exactly one record per dataset version" requires.
- **Alternatives**: Parquet in a quality prefix (rejected for now: nested structure flattens poorly and the per-series
  rows are small; revisit when Layer 3 needs to scan quality across datasets); a separate `quality` container (rejected:
  ADR 0001 fixes three containers and a fourth needs IaC from the root repo).

### D3. Idempotency and processing state store [R3.10; brief section 8]

- **Decision**: small JSON blobs in the data account, under `silver/_state/`:
  - `events/{event_id}.json`: proof that this CloudEvent `id` completed successfully (FR-034, FR-035).
  - `sources/{dataset_id}/{source_object_id}.json`: the latest successful version for the source key:
    `version`, `file_hash`, `mapping_version`, `schema_version`, `outcome` (`silver` | `quarantined_file`),
    `event_id`, `partitions` (data dates written), `processed_at` (FR-036; and the list of partitions that FR-005 needs
    to delete).
  Both are written **last**, after publish, and only on success (FR-037). The pointer is replaced with an ETag
  condition.
- **Rationale**: this is the brief's recommended option 1 (no new infrastructure, state derived from outputs, ADR 0005
  Blob API only), and the platform constitution lists the control plane as undecided, so no heavier store is justified
  yet. A pointer per source key also answers the stale-partition question without listing the container. The migration
  doc's example (Table Storage mirroring `ingestion-func`) is offered as "e.g."; Table Storage would add a package and
  a second storage API to a service whose ADR says Blob everywhere, and I could not confirm Table support on a
  hierarchical-namespace account, which is what ADR 0005 provisions in the cloud.
- **Alternatives**: Table Storage (above); PostgreSQL (rejected: new infrastructure, brief says do not block brief FR-1..14 on
  it); deriving everything by listing `silver` (rejected: continuity lookups scan storage).
- **Follow-up**: record this as a new ADR (brief section 8 asks for one). Draft in Appendix A for the Contract Owner;
  the ADR lives in the workspace root, outside this repo.

### D4. Concurrency and ordering of versions [R3.10, R3.5]

- **Decision**: the source pointer is the arbiter, updated only with conditional writes (`If-Match` on the ETag read).
  1. Read the pointer. If the recorded success version is **greater** than the incoming one, or another event holds an
     unexpired claim with a greater version: superseded, no-op, message completed, logged and counted.
  2. If another event holds an unexpired claim with a lower or equal version: throw `SourceBusy`. The function does not abandon
     (that would consume a delivery attempt; `raw-energy-events` has `MaxDeliveryCount` 10): it schedules a copy of the message
     `SOURCE_BUSY_RETRY_DELAY_SECONDS` (default 30) later on the same queue with `source_busy_reschedules` incremented, then
     completes the original (schedule first, so a crash between the two yields a duplicate that the event marker and claim
     make harmless, never a lost message). After `SOURCE_BUSY_MAX_RESCHEDULES` (default 10, about 5 minutes) the message is
     dead-lettered as `SourceBusyExhausted` and alerted. A claim by the same event id, or an expired claim, may be re-taken.
  3. **Claim** the key with a conditional write (`claim = {event_id, version, expires_at}`) **before the first write**. A
     lost race re-reads and re-evaluates from step 1; if it is now superseded the run ends there with no output.
  4. After every output and the publish, write the event marker and then replace the pointer with the success record
     (`If-Match` on the claim's ETag) and clear the claim. A failure here re-reads: if a higher version has since taken the
     key, the run is logged as superseded and completes (its outputs were written under its own claim, and the higher
     version, which could not claim until this claim ended, rewrites them).
  Silver blobs are written by source object, so two runs of the same version write identical bytes to the same paths.
- **Rationale**: with 16 concurrent handlers, an older version delivered late must not overwrite a newer one's output.
  A pointer written only at the end cannot guarantee that: the older run would already have overwritten silver before its
  conditional write failed. The claim before the first write is what makes "superseded means no output" true. The owner kept
  FR-036a and asked for the conditional write (ETag); the claim and the `SourceBusy` retry (FR-036b) are the smallest addition
  that makes the requested concurrent test pass deterministically. A claim is not a success record, so FR-037 and the hash
  rule are unchanged.
- **Alternatives**: a blob lease for the whole run (rejected: ties a platform lease to a minutes-long run and its renewal;
  the claim here is an expiring record, default `SOURCE_CLAIM_LEASE_SECONDS` 300, validated at startup to exceed `host.json` `functionTimeout` so a live run cannot outlive its claim, and a crashed run is retaken after it expires); the conditional write at the end only (rejected: loses the race after overwriting); ignoring it (rejected: silent
  regression of silver to older content).

### D5. Data date and timestamp normalisation [R3.5 / brief FR-5]

- **Decision**: timestamps are normalised to UTC; the data date is the UTC calendar date. A timestamp with an explicit
  offset is converted; one without is assumed UTC (as the validator already does with `AssumeUniversal`). The transformer
  stops falling back to `UtcNow` and instead throws if handed an unparseable value (the validator has already rejected
  those rows). The quality record states the basis in `source_timezone_assumption`: `assumed_utc`, `explicit_offset` or
  `mixed`.
- **Rationale**: finding A3; and the platform's site-local night window belongs to spec 004, not to partitioning.
- **Alternatives**: site-local date (rejected: needs site timezone configuration that does not exist, and spec 004 owns it).

### D6. Deterministic silver bytes [R3.5, R3.10 / brief NFR-1]

- **Decision**: `ingestion_time` in silver is taken from the inbound event's `ingestion_timestamp`, not from the clock.
  Rows within a partition are ordered by (timestamp, source row index). Parquet is written with a fixed row-group
  layout (one row group per partition), no per-run metadata.
- **Rationale**: finding A1. Identical inputs must give identical files; otherwise the idempotency guarantee can only be
  checked at row level, not byte level. The processing timestamp is deliberately kept only in the quality record, where
  spec SC-002 already allows it to differ.
- **Check needed in implementation**: confirm Parquet.Net output is byte-stable across runs for equal input (it embeds no
  timestamp in file metadata as far as the docs show; a test asserts it rather than assuming).

### D7. Row validation outcome and missing numeric cells [R3.4]

- **Decision**: `DataQualityValidator` returns a partition: accepted rows and rejected rows with a per-row reason. A
  **missing optional numeric cell** (empty or whitespace, field not in `RequiredFields`) is a null value, not a rejection;
  it is written as null in silver and counts as "not present" for completeness. A value that is present but not numeric is
  `TYPE_MISMATCH`; outside the mapped range is `VALUE_OUT_OF_RANGE`; a missing required field is `MISSING_REQUIRED_FIELD`;
  an unparseable timestamp is `TIMESTAMP_UNPARSEABLE`; a timestamp later than processing time plus
  `FUTURE_TIMESTAMP_TOLERANCE_MINUTES` (default 0, integer at least 0, validated on host start with the options pattern, so a
  bad value fails startup) or before the optional mapped earliest timestamp is `TIMESTAMP_OUT_OF_RANGE`. The transformer yields null, never
  0, for a missing cell.
- **Rationale**: findings A2 and A7; otherwise real PVDAQ files with sparse sensors would quarantine most rows and the
  silver layer would be nearly empty. This is a behaviour change from today and must be called out in the PR.
- **Alternatives**: keep blank = invalid (rejected: finding A2); coerce to 0 (rejected: silently wrong, and would fake
  completeness).
- **Blank cells are counted**: the validator reports, per mapped column, how many blank optional cells of accepted rows were
  written as null; the quality record carries it as `blank_cells_as_null` per series, so the behaviour change in this decision
  is visible in the data and not only in the PR.
- **Future tolerance** is the setting `FUTURE_TIMESTAMP_TOLERANCE_MINUTES`, default 0 (owner decision).

### D8. Reason-code vocabulary and row indices [R3.2, R3.3, R3.4]

- **Decision**: map existing rule names to the open vocabulary:
  `RequiredField` → `MISSING_REQUIRED_FIELD`; `NumericParse` → `TYPE_MISMATCH`; `NumericRange` → `VALUE_OUT_OF_RANGE`;
  unparseable timestamp → `TIMESTAMP_UNPARSEABLE`; new `TIMESTAMP_OUT_OF_RANGE`, `DUPLICATE_CONFLICT`. File-level:
  `EmptyDataset` → `EMPTY_DATASET`, `UnsupportedEncoding` → `UNSUPPORTED_ENCODING`, structural CSV failure →
  `UNPARSEABLE_CSV`, a mapped column missing from the header (non-pass-through mapping) → `SCHEMA_VALIDATION_FAILED`
  with scope `file`. Record-level code for row scope: the common code if all rejected rows share one, else
  `SCHEMA_VALIDATION_FAILED`. `row_index` = parser index − 1 (finding A4). `rows[]` is capped at 100 entries; the
  quarantined data object is authoritative.
- **Rationale**: matches `quarantine-record.v1` (pattern, not enum) and its examples; the cap is the "truncated by the
  writer" the contract asks for.

### D9. Duplicates [R3.4 / brief FR-7]

- **Decision**: duplicates are rows sharing (site, timestamp); device is `null` until ADR 0006, so the key is already
  forward-compatible. Within a key: all rows identical in every mapped value → keep the first, count the rest as identical
  duplicates; any difference → **all** rows of the key are quarantined as `DUPLICATE_CONFLICT`.
- **Rationale**: choosing a winner among conflicting readings would be arbitrary and order-dependent; quarantining the
  whole group keeps the output independent of row order (spec FR-006) and keeps the invariant exact.
- **Alternatives**: keep first, quarantine the rest (rejected: order-dependent).

### D10. Source class and declared frequency [R3.9 / brief FR-11, brief FR-11a]

- **Decision**: source class comes from an options-bound map in the service (`PVDAQ` → `historical-static`), defaulted in
  code. `VendorSchemaMapping` gains two optional members, `ExpectedFrequencyMinutes` and `EarliestTimestamp`, both null in
  today's `PVDAQ-v1.json`. Series = each mapped numeric column in silver; frequency inferred per series as the median
  interval between consecutive distinct timestamps, snapped to the nearest of 1, 5, 10, 15, 30, 60 minutes (ties go to the
  smaller step); a declared frequency is any positive whole number of minutes and is not snapped; fewer than 3 timestamps → `undetermined`. Completeness ratio = timestamps present ÷ timestamps expected
  across the series' own first-to-last range at the expected frequency.
- **Rationale**: brief section 8 says do not block on the control-plane decision; code defaults plus optional mapping
  members need no registry change. Adding the members to the registry JSON is a Contract Owner follow-up.
- **Caveat recorded**: snapping to 60 minutes means a daily series would be recorded as hourly; the brief's rule is applied
  literally and the quality record keeps the median interval so the value is not lost.

### D11. Inbound model, trace and correlation [R3.8]

- **Decision**: widen the inbound record to the fields in finding A5. Read `traceparent` from
  `ApplicationProperties`, falling back to the envelope; parse with `ActivityContext.TryParse` and start `dataset.process`
  as a child of it (`ActivityKind.Consumer`). Open a logging scope with `CorrelationId`, `EventId` and `MessageId` in the
  function as soon as the envelope validates, so function and handler lines both carry it. Lines logged before validation
  carry `MessageId` and the broker `CorrelationId` property only, because no validated `correlation_id` exists yet.
- **Rationale**: ADR 0003 step 4; the migration accept test (trace id equality, one correlation id across all lines and the
  outbound event).
- **Verify (finding A6)**: the log-scope test must also prove scopes survive the exporter pipeline configuration, not just
  an in-memory logger.

### D12. Outbound event [R3.9]

- **Decision**: `IEventPublisher` is replaced by a publisher that takes a typed `DatasetValidatedEvent` and sends it as
  `application/cloudevents+json`, `MessageId` = event `id`, `CorrelationId` = `correlation_id`, application property
  `traceparent`. Event `id` is a name-based UUID (version 5 layout, lowercase) over the inbound event `id` plus a fixed
  purpose string, so a redelivery re-emits the same id. `traceparent` is the current activity's, falling back to the inbound
  one if no activity is sampled. The built JSON is validated against the vendored `dataset-validated.v1` schema before it
  is sent; an invalid event is a defect that fails the run rather than being published. The setting
  `SERVICEBUS_BRONZE_QUEUE_NAME` becomes `SERVICEBUS_VALIDATED_QUEUE_NAME`, value `dataset-validated`.
- **Rationale**: FR-029..FR-033; the vendored contract is `additionalProperties: false` on the envelope, so only a
  self-check catches a drift between code and contract before a consumer does.
- **Dependency outside this repo**: the queue `dataset-validated` must exist in the shared emulator config and in IaC
  (`docker-compose.yml` is a shared contract owned by the Contract Owner; IaC is R4). Flagged, not changed here.

### D13. Quarantine layout and contents [R3.2, R3.4]

- **Decision**: `quarantine/{dataset_id}/{source_object_id}/v{version}/` holds `reason.json` plus either `rows.csv`
  (row scope: the original rejected rows verbatim with `_row_index` and `_reason_code` columns appended) or `source.csv`
  (file scope: the source bytes as read). `data_path` in the record points at that object. Re-running the same version
  deletes then rewrites its own prefix; other sources and versions are untouched. Every `reason.json` is validated against
  the vendored `quarantine-record.v1` before it is written.
- **Rationale**: preserving the raw strings keeps quarantine re-drivable (ADR 0001/0006) and independent of any mapping;
  one prefix per source and version satisfies FR-011.
- **Alternatives**: Parquet rejected rows (rejected: would need a schema for data that failed schema validation).

### D14. Run order and completion [R3.3, R3.9, R3.10 / brief FR-3]

Fixed order inside the handler: (1) event-id marker, source pointer check (D4 steps 1 and 2); (2) resolve mapping; (3) read
bytes once and keep them; (4) parse (file-level failures branch here); (5) validate, dedupe, check the spec FR-023
invariant; (6) transform accepted rows and group by data date; (7) **`Prepare`: build and validate, in memory, the
`reason.json` record, the quality record and the outbound event** (their ids, paths, `record_count` and `quality_ref` are all
computable here); (8) claim the source key (D4 step 3); (9) write silver partitions then delete stale ones; (10) write
quarantine; (11) write quality; (12) publish the pre-validated event (skipped for file-level quarantine); (13) write event
marker, then the source pointer (D4 step 4); (14) return an outcome; the function completes the message.

- **No partial output from a deterministic defect.** Steps 5 and 7 contain every check that can fail deterministically (the
  invariant and the three contracts) and both run before step 9, the first write; the claim at step 8 is not output. If
  either fails, nothing has been written.
- **Transient failures after step 8** leave no marker and propagate, so the broker redelivers and every write is a
  deterministic overwrite.
- This follows constitution VIII ("deterministic failures are never retried"): a defect found at step 5 or 7 is dead-lettered
  at once, a transient storage or broker fault is retried.

### D15. Failure routing in the function [R3.3]

- **Decision**: the handler turns data problems into outcomes (`QuarantinedFile`, `Published`, `NoOp`) and never throws
  them. The function keeps catching only message-level problems (`UnknownSchemaException`, 404 `RequestFailedException`,
  `InvalidStoragePath`, `DeserializationFailed`, envelope/type) and dead-letters those; everything else is rethrown. The three
  data catch blocks (`EmptyDataset`, `UnsupportedEncoding`, `ValidationFailed`) are removed. Non-transient Service Bus
  failures keep their dead-letter reason `ServiceBusPublishFailed` (listed as message-level in spec FR-013).
- **Deterministic defects**: four exceptions share one base, `DeterministicDefectException` (carries the reason string):
  `InvariantViolationException` (reconciliation mismatch), `QuarantineRecordInvalidException` (a `reason.json` that fails
  `quarantine-record.v1`), `QualityRecordInvalidException` (a quality record that fails its schema) and
  `OutboundEventInvalidException` (an event that fails `dataset-validated.v1`). The function catches the base and
  dead-letters immediately with the matching reason (`InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid`,
  `OutboundEventInvalid`), a JSON detail naming the dataset, event id and failing rule or errors, and a counter increment on
  `dead_letters_by_reason` that the operator alert keys on. They are never retried. The publisher's own self-validation stays
  as a last guard and throws the same exception. The alert rule itself is infrastructure (R4, root repo) and goes in the
  hand-off note (accepted by the owner as a counter plus a hand-off).
- **`SourceBusy`** (claim held by another event, D4) is transient and is not a defect: the function reschedules a copy and completes the original; only `SourceBusyExhausted` (reschedule limit reached) is dead-lettered, with the alert counter. The delay of the copy stays well inside the queue TTL (`PT1H` in the emulator config).
- **Only genuinely unknown exceptions are rethrown** for broker retry.
- **Rationale**: the existing rule "never swallow an unrecognised exception" is kept; the migration accept test (empty
  dead-letter queue for data problems, dead-letter for message problems) is asserted in the integration suite.

### D16. Metrics [R3.4, R3.8 / brief NFR-2]

Extend the existing meter with: rows in, rows out by destination (`silver`, `quarantine`, `duplicate`), quarantine rows by
reason code, invariant violations, no-op skips by cause (`duplicate_event`, `unchanged_hash`, `superseded`), dead-letters by
reason, and processing duration. The invariant metric is emitted on every run, pass or fail.

## Open items for other owners (not blockers for tasks)

| Item | Owner | Why it matters |
| :--- | :--- | :--- |
| Register `silver/_quality/` and `silver/_state/` layouts and the quality record shape in `docs/contracts.md`; adopt `contracts/quality-record.v1.schema.json` as a vendored contract if Layer 3 will read it | Contract Owner | New at-rest shapes with consumers beyond this service |
| ADR for the control-plane decision (Appendix A) | Contract Owner | Brief section 8 asks for one |
| `dataset-validated` queue in emulator config and IaC; `SERVICEBUS_VALIDATED_QUEUE_NAME` in the settings registry | Contract Owner, R4 | Outbound queue does not exist yet |
| Optional `expected_frequency_minutes` / `earliest_timestamp` in the schema registry JSON | Contract Owner | Code accepts them; registry does not carry them yet |
| Lifecycle rule for `_state/events/` | R4 (IaC) | Markers accumulate; harmless but unbounded |
| ADR 0006 re-drive: a re-drive with unchanged bytes is a hash no-op under the clarified rule | Contract Owner | A mapping change would need a re-drive that bypasses the hash rule; the state pointer already records `mapping_version` so the rule can be widened without migration |
| Empty the `silver` container once before the first run with the new layout (old layout `{dataset_id}/{processing-date}/data.parquet`) | Operator | Silver is rebuilt from bronze; nothing from the old layout may sit beside the new one |
| Amend ADR 0001 for the silver object name `{dataset_id}/{data_date}/{source_object_id}.parquet` | Contract Owner | Prerequisite for R3.5; hand-off task T085 |
| Alert rule on the `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid` and `OutboundEventInvalid` dead-letter reasons | R4 (IaC) | Spec FR-009, FR-023, FR-029 and FR-039 require an operator alert; this service only emits the counter (accepted) |

## Appendix A. Draft ADR text for the Contract Owner (not committed to the workspace)

**ADR 0007 (proposed): Layer 2 processing state lives in blob objects under `silver/_state/`.**
Context: Layer 2 needs idempotency state keyed on the CloudEvent id and the latest processed version per source key
(brief section 8, items 2 and 3). Decision: store both as small JSON blobs on the data account, written after success,
pointer replaced with an ETag condition; no new infrastructure. Consequences: no relational queries; revisit when Layer 5
or the specification catalog needs them (PostgreSQL). Cleanup of event markers is a lifecycle rule.
