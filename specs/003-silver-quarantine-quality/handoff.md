# Hand-off: spec 003 items for other owners (T080)

This service cannot do these itself: they live in the workspace root, in IaC or in the schema registry. Nothing here edits a file outside `services/processing-func`. References: `research.md` (D4, the follow-up table, Appendix A), `contracts/storage-layout.md`, tasks T085 and T103/T104.

## Contract Owner

| Item | Detail |
| :--- | :--- |
| `dataset-validated` queue | Add it to the emulator config (`servicebus-emulator/config.json`) and the IaC. The service publishes to the queue named by `SERVICEBUS_VALIDATED_QUEUE_NAME`. |
| Settings registry entries | `SERVICEBUS_VALIDATED_QUEUE_NAME`; `FUTURE_TIMESTAMP_TOLERANCE_MINUTES` (non-negative integer, default 0); `SOURCE_CLAIM_LEASE_SECONDS` (default 300, must exceed `host.json` `functionTimeout`); `SOURCE_BUSY_RETRY_DELAY_SECONDS` (default 30); `SOURCE_BUSY_MAX_RESCHEDULES` (default 10). All are validated at host start; a bad value fails the start, not the first message. |
| Schema registry fields | Optional `expected_frequency_minutes` and `earliest_timestamp` per vendor schema. The code accepts them; the registry does not carry them yet. |
| `_quality` / `_state` layouts and the quality schema | Register the `silver/_quality/` and `silver/_state/` layouts (`contracts/storage-layout.md`) and `quality-record.v1` (`contracts/quality-record.v1.schema.json`, embedded in the service and checked byte for byte by a parity test). |
| ADR for the control-plane decision | Draft text is `research.md` Appendix A ("ADR 0007 (proposed)": processing state in blobs under `silver/_state/`). |
| ADR 0006, re-drive vs hash no-op | A re-drive with unchanged bytes is a hash no-op under the clarified rule. A mapping change needs a re-drive that bypasses the hash rule; the state pointer already records `mapping_version`, so the rule can be widened without migration. |
| ADR 0001 amendment | Silver object name `{dataset_id}/{data_date}/{source_object_id}.parquet`. Requested by T085 (its own hand-off file, `handoff-adr-0001-silver-naming.md`); US1 depends on it. |
| `maxDeliveryCount` note | `raw-energy-events` declares `maxDeliveryCount` in the workspace root `servicebus-emulator/config.json` (10 today); the root `scripts/verify-queue-topology.py` asserts it (ceiling 10). Rescheduling a `SourceBusy` message (T104) completes the original and schedules a copy, so contention does not consume delivery attempts. If the ceiling changes, the verify script and this note change together. |

## IaC / operations (R4)

| Item | Detail |
| :--- | :--- |
| **Alert rule on dead-letters** | Alert when the counter `dead_letters_by_reason` (tag `reason`) increments for `InvariantViolation`, `QuarantineRecordInvalid`, `QualityRecordInvalid`, `OutboundEventInvalid` or `SourceBusyExhausted` (spec FR-009, FR-023, FR-029, FR-039, FR-036b). This service only emits the counter; it does not own the rule. None of these is retried: each is dead-lettered on the first delivery. |
| Lifecycle rule for `_state/events/` | Event markers accumulate; harmless but unbounded. Expire them after a period longer than the broker's redelivery window. |
| `functionTimeout` | `host.json` sets `functionTimeout` (T103) to 00:04:00. `SOURCE_CLAIM_LEASE_SECONDS` must stay greater than it, or the host refuses to start. Raise both together. |
| Empty `silver` once | Before the first run with the new layout, empty the `silver` container (old layout `{dataset_id}/{processing-date}/data.parquet`). Silver is rebuilt from bronze; old objects must not sit beside the new ones. A clean emulator start (`docker compose down -v`) does the same locally. |

## New metrics (T078), for dashboards

Meter `DatasetProcessingFunction`: `rows_in`, `rows_out` (tag `destination`: `silver` or `quarantine`), `quarantine_rows_by_reason` (tag `reason`), `invariant_results` (tag `result`), `no_op_by_cause` (tag `cause`), `source_claim_conflicts`, `source_busy_reschedules`, `dead_letters_by_reason`, plus the earlier `records_processed`, `validation_pass_count`, `validation_fail_count` and `processing_duration_ms`. `invariant_results` only ever shows `reconciled`: a violation throws before anything is written and surfaces as `dead_letters_by_reason{reason="InvariantViolation"}`.

## Quickstart scenario coverage (T083)

Each row of the `quickstart.md` table, against the automated test that proves it (matched by test name, not re-run row by row; the full suite passes).

| Scenario | Test(s) |
| :--- | :--- |
| 2 UTC dates, then re-run | `ProcessDatasetCommandHandlerTests.Handle_TwoDateFixture_YieldsExactlyTwoPartitions_AndRerunChangesNothing` |
| Two source files, same dataset and date | `SilverWriterTests.WriteAsync_TwoSourcesSameDatasetAndDate_BothSurvive`, `QuarantineWriterTests.TwoSourcesAndTwoVersions_DoNotOverwriteEachOther` |
| v2 no longer has a date v1 wrote | `IdempotencyOrderingTests.NewerVersion_RemovesThePartitionsTheEarlierOneWrote_AndKeepsTheOnesItRewrites`, `SilverWriterTests.WriteAsync_StalePreviousPartitions_AreDeleted_NewOnesKept` |
| Midnight split, UTC normalisation, order independence | `DataDatePartitionerTests` (`Partition_LastSecondAndMidnightUtc_Split`, `Partition_MixedOffsets_AreConvertedToUtcBeforeGrouping`, `Partition_ShuffledInput_GivesIdenticalResult`) |
| Unparseable file | `FailureRoutingTests.UnparseableCsv_QuarantinesAndCompletes`, `CsvParserServiceTests` |
| `reason.json` that would violate the contract | `ProcessDatasetCommandHandlerTests.Handle_InvalidReasonJson_ThrowsQuarantineRecordInvalid_AndLeavesNoOutput`, `DeterministicDefectRoutingTests.ContractInvalidReasonJson_IsDeadLetteredAtOnce_…` |
| Unknown / malformed reason code | `QuarantineWriterTests.UnknownReasonCode_FlowsThroughUnchanged`, `ReasonCodesTests` |
| Envelope bad / unknown type / bad path / unknown schema / 404 | `FailureRoutingTests.InvalidEnvelope_…`, `UnknownSchema_…`, `ProcessDatasetFunctionTests.RunAsync_EnvelopeShapeViolation_…`, `InvalidStoragePath_DeadLettersWithOffendingPathInDetail`, `DatasetAvailableEventValidatorTests`. The 404 case is `FailureRoutingTests.SourceFile404_DeadLettersWithStoragePathInDetail`. |
| Empty / header-only / UTF-16 | `FailureRoutingTests.EmptyFile_…`, `HeaderOnlyFile_…`, `Utf16File_…`, `ProcessDatasetEndToEndTests.EmptyDataset_IsQuarantinedAsFile_NoSilverWrite` |
| N rows, K invalid for K=0, 0<K<N, K=N | `Handle_K0_…`, `Handle_PartialRejection_…`, `Handle_AllRowsRejected_…` |
| Reconciliation mismatch | `Handle_ReconciliationMismatch_ThrowsInvariantViolation_AndLeavesNoOutput`, `DeterministicDefectRoutingTests.ReconciliationMismatch_…` |
| Future timestamp, tolerance 0 and 5; bad setting | `DataQualityValidatorTests` (tolerance cases), `ValidationSettingsTests` (incl. `StartAsync_BadValue_FailsHostStart_…`) |
| Blank optional numeric cell | `Validate_BlankOptionalNumericCell_IsAcceptedAsNull`, `Transform_BlankNumericCell_YieldsNull_NeverZero`, `SilverWriterTests.BuildColumnArray_BlankNumericCell_…` |
| Blank cells per column, accepted rows only | `Handle_BlankCellCounts_CoverAcceptedRowsOnly`, `QualityAssessorTests.BlankCounts_FromTheTransformer_CountAcceptedRowsOnly_PerColumn` |
| Identical vs conflicting duplicates | `RowDeduplicatorTests`, `Handle_ConflictingDuplicates_…` |
| Known `traceparent` joins the trace; correlation id on every log line | `Handle_StartsProcessActivityInInboundTrace`, `CorrelationLoggingTests.EveryLine_…` |
| Property vs envelope `traceparent` | `TraceContextTests.Select_*` |
| Emitted JSON validates against `dataset-validated.v1`; `quality_ref` resolves | `ServiceBusDatasetValidatedPublisherTests.Publish_SendsOneMessage_ThatValidatesAgainstTheVendoredContract`, `Handle_ValidDataset_EventCarriesPartitionRoot_RecordCount_QualityRef_…` |
| Invalid quality record / invalid outbound event | `Handle_QualityRecordInvalid_…`, `Handle_OutboundEventInvalid_…`, `DeterministicDefectRoutingTests` |
| K=N: event with `record_count` 0 | `Handle_AllRowsRejected_…`, `Publish_ZeroRecords_IsContractValid` |
| Any write fails: no event | `Handle_SilverWriteFails_PublishesNothing`, `Handle_QualityWriteFails_PublishesNothing`, `IdempotencyOrderingTests.FailureAtAnyWrite_…` |
| Same event twice | `IdempotentConsumeTests.DuplicateDelivery_…`, `Handle_SameEventIdAgain_…` |
| Hash no-op / older-version hash / lower after higher | `Handle_NewEventId_WithTheHashOfTheLatestSuccessfulVersion_…`, `Handle_HashEqualOnlyToAnOlderSupersededVersion_IsReprocessed`, `Handle_LowerVersionThanTheLatest_IsASupersededNoOp` |
| Failure after publish, before markers | `IdempotencyOrderingTests.FailureAfterPublish_AndBeforeMarkers_RepublishesTheSameEventId_OnRedelivery` |
| Two handlers, v1 and v2, both interleavings | `ConcurrentVersionsTests` (`V2ClaimsFirst_…`, `V1ClaimsFirst_…`, `ClaimLostBetweenReadAndWrite_…`) |
| Lease / `SOURCE_BUSY_*` settings invalid | `ProcessingStateSettingsTests` |
| Higher version meets a live claim: copy scheduled with count | `SourceBusyReschedulingTests.SourceBusy_SchedulesACopyThirtySecondsLater_…`, `SourceBusyCounterTests` |
| `source_busy_reschedules` at the limit | `SourceBusyReschedulingTests.ACountAtTheLimit_IsDeadLetteredSourceBusyExhausted_…` |
| Regular, irregular, sparse, declared vs inferred frequency | `QualityAssessorTests` (`RegularSeries_…`, `FewerThanThreeTimestamps_…`, `DeclaredFrequency_…`, `InferredFrequency_UsesTheMedian_…`) |

Rows with a gap: none found by name. The checks that need the real emulators (wiring, SC-008, SC-010) are T093, done by hand by the owner after merge.

## Not part of this hand-off

T093 (manual verification on the emulator stack, recorded in `verification.md`) is run by the owner by hand after this PR is merged.
