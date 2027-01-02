# Handoff: spec 004 (application logs export), where it stands

Branch: `004-app-logs-export`. Written 2027-01-02.

## Status

**Code and automated tests: done.** 29 of 33 tasks in `tasks.md` are ticked (T001-T025, T029, T030, T032, T033).

**SC-008 is NOT yet verified against a real backend.** T026, T027, T028 and T031 are open. Do not mark SC-008 as met until
T026 shows it with observed data (`spec.md` SC-001..SC-008, `quickstart.md` section 2).

Gates at the time of this commit: build 0 warnings; unit tests 468 passed; integration tests 62 passed, 3 skipped (the Azurite
ones); `dotnet format DatasetProcessingFunction.slnx --verify-no-changes` clean.

## What changed

- `src/DatasetProcessingFunction/Telemetry/TelemetryRegistration.cs` (new): the OpenTelemetry wiring moved out of `Program.cs`.
  Adds `WithLogging(... AddAzureMonitorLogExporter ...)` next to the trace and metric exporters, all behind the
  `APPLICATIONINSIGHTS_CONNECTION_STRING` non-blank guard. This is the actual fix: logs were never exported before.
- `Telemetry/CorrelationIdSpanProcessor.cs` (new): copies `correlation_id` from the parent span to every child span.
- `Program.cs`: now calls `AddProcessingLogging()` and `AddProcessingTelemetry(...)`.
- Tests: `tests/DatasetProcessingFunction.IntegrationTests/Telemetry/` (`TelemetryTestHost`, `LocalIngestionEndpoint`,
  `LogExportTests`, `SpanCorrelationTests`, `TelemetryGuardTests`), plus `Functions/CorrelationLoggingTests.cs` changes.
  Telemetry test classes share `[Collection("Telemetry")]` and filter spans by trace id (the `ActivitySource` is process-global).
- `AGENTS.md`: one logging/OTel convention line updated. `CLAUDE.md`: two generic lines added by the spec-kit script; tidy if you like.
- No production log text was changed (audit: `research.md` R4.9). No secrets are logged (`research.md` R4.7a).

## What is left, in order

### T026 - real-backend check (needs you)
Procedure: `quickstart.md` section 2. Summary:

1. Put a throwaway Application Insights connection string in `src/DatasetProcessingFunction/local.settings.json`
   (`APPLICATIONINSIGHTS_CONNECTION_STRING`). That file is gitignored. **Never commit it.**
2. Start the emulator stack **from `C:\code\anomalia-platform`** (the root compose file, not this repo's `docker-compose.yml`):
   `docker compose up -d servicebus-emulator azurite storage-init`.
   Lessons from the first attempt:
   - Stop other containers holding ports 10000-10002 or 1433 (for example `dataset-processing-local-azurite-1`).
   - **Close the VS Code Azurite extension** ("Azurite: Close"). It listens on `127.0.0.1:10000`, and `UseDevelopmentStorage=true`
     resolves to 127.0.0.1, so it hides the Docker Azurite from `func start`, `az` and the sender.
   - Check with `az storage container list --connection-string "UseDevelopmentStorage=true" --query "[].name" -o tsv`;
     you should see `bronze silver quarantine schema-registry`. Run `node scripts/seed-azurite.js` from this repo's root if `bronze` is empty.
3. `cd src/DatasetProcessingFunction; func start`.
4. Send messages with the corrected sender in `C:\tmp\t093` (outside the repo; it may be gone, see below):
   `dotnet run -- d` three or more times (new dataset id each run, real processing), then `a` twice (second is the no-op re-run),
   then `b` (row rejects) and a whole-file quarantine case (empty or header-only CSV; the helper has no command for it yet).
   Use `dlq` and `peek` to check the queues. Record `sent_at`, event id, correlation id and traceparent from each printout.
   - `scripts/send-test-message` in this repo is stale (wrong `type`, no `dataschema`); it dead-letters as `UnrecognizedEventType`.
     Fixing it is a separate follow-up (item 2 in `C:\code\wt\spec-003-followups.md`), out of scope here.
   - If `C:\tmp\t093` is gone, recover it from the spec 003 notes in `specs/003-silver-quarantine-quality/verification.md` (Commands and Findings).
5. In Application Insights > Logs run the queries from `contracts/telemetry-attributes.md` for each correlation id and trace id.
   For each run record: row counts, `ingestion_time()` minus `sent_at` (target under 5 minutes), and the number of console lines
   with that correlation id against the `traces` row count. For the quarantine and no-op runs confirm an outcome/reason line
   appears. Keep one raw `customDimensions` JSON from a `traces` row.

### T027 - record the results
Update `specs/003-silver-quarantine-quality/verification.md` (SC-008 rows, Finding 4, open points) with observed results only.
Mark a row **Verified** only if it was observed; otherwise leave it Not verified.

### T028 - correct the key names
Put the actual `customDimensions` key names seen in the backend into `contracts/telemetry-attributes.md` and `research.md` R4.3
(the contract currently guesses `CorrelationId`, `EventId`, `MessageId` and `correlation_id`).

### T031 - cleanup (security)
- Empty `APPLICATIONINSIGHTS_CONNECTION_STRING` in `local.settings.json`.
- Delete the throwaway Application Insights resource group (an earlier connection string was shared in chat).
- Empty the `silver` container once if the layout changed since the last run.

If SC-008 is not met on the real run, open `spec.md` SC-008 as unmet with the observed numbers rather than editing the criterion.

## Things to know

- Out of scope (follow-ups 2-4 in the notes file): update `scripts/send-test-message`, the stale `AGENTS.md` line 5, and the staging-slot deploy failure.
- Four dead-letter log lines (`EnvelopeValidationFailed`, `DeserializationFailed`, `InvalidStoragePath`, `SourceFileNotFound`) name the reason but
  do not say "dead-lettering". Left unchanged per the spec assumption; reword only if you want to.
- The last local `func start` run that you pasted showed host lines only. Application lines and backend results were not yet seen.
