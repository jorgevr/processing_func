# Quickstart: Verify Application Logs Reach the Monitoring Backend

## 1. Automated checks (no Azure, no Docker)

```powershell
dotnet restore DatasetProcessingFunction.slnx
dotnet build DatasetProcessingFunction.slnx
dotnet test tests/DatasetProcessingFunction.UnitTests/
dotnet test tests/DatasetProcessingFunction.IntegrationTests/
dotnet format DatasetProcessingFunction.slnx --verify-no-changes
```

The new tests live in `tests/DatasetProcessingFunction.IntegrationTests/Telemetry/`. They must fail before `AddProcessingTelemetry` registers the
log pipeline and pass after:

- a log call inside a message scope is exported once, carrying `CorrelationId`, `EventId`, `MessageId`;
- two messages in sequence and in parallel never share identifiers;
- every child span carries `correlation_id`;
- empty connection string: no Azure exporter, no error; unreachable endpoint: no throw, no hang.

## 2. Real backend check (throwaway Application Insights resource)

1. Create a throwaway Application Insights resource. Put its connection string only in the gitignored `local.settings.json`
   (`APPLICATIONINSIGHTS_CONNECTION_STRING`). Never commit it.
2. Start the emulator stack (root `docker-compose.yml`: Azurite + Service Bus emulator) and run `func start` from
   `src/DatasetProcessingFunction`, as in the T093 record.
3. Send a valid, non-no-op message with the T093 sender (new dataset id, fresh event id, correlation id and traceparent each run). Note the
   wall-clock `sent_at`.
4. In Application Insights Logs run the queries in [contracts/telemetry-attributes.md](contracts/telemetry-attributes.md). Expect: `traces` rows with
   the correlation id, plus the request and the nine dependency rows, all under the sender's trace id.
5. Repeat for a quarantined file and a no-op re-run; expect an outcome/reason log line each.
6. Repeat step 3 to 4 at least three times; record `ingestion_time()` minus `sent_at` per run (target under 5 minutes).
7. Record results in `specs/003-silver-quarantine-quality/verification.md` (SC-008 table) and mark SC-008 verified or still open.
8. Cleanup: empty the connection string in `local.settings.json`; delete the throwaway resource group; empty the `silver` container once if the
   layout changed since the last run.

## 3. Rollback

Remove the log registration from `AddProcessingTelemetry`; behaviour returns to today's (logs not exported). No data or infrastructure to undo.
