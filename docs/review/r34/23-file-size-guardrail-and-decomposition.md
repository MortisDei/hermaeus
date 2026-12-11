# R34 File-Size Guardrail, Concurrency & LocalApi Hardening

Date: 2026-12-01. Branch: `r34/round`.

## Summary of Changes

1. **555-Line +/- 10% Guardrail (`FileSizeGuardTests.cs`)**:
   - Enforces a 555-line target and 610-line hard ceiling across all production `.cs` files under `src/` (excluding `src/Hermaeus.Tests/`).
   - Registers `src/Hermaeus.Agent/Services/AgentService.StepExecution.cs` (741 lines) as the sole explicitly documented exemption, housing `RunStepCoreAsync` as a single cohesive state machine.
   - Decomposed all 40 production files exceeding 610 lines into cohesive model/helper files and `partial` class files, while preserving `SecretStore.cs`'s S3 vault encryption and migration logic untouched (extracting `Secrets/SecretBackends.cs`).

2. **`ResourceCoordinator` History Lock (`ResourceCoordinator.cs`)**:
   - Replaced `_decisionGate.Wait()` in `RecentPlans` and `RecentReleaseReceipts` with a dedicated `Lock _historyLock` guarding both reads and mutations (`RememberPlan`, `RememberRelease`), preventing synchronous thread blocking while `PlanAsync` or `AcquireAsync` awaits snapshot capture.

3. **`LocalApiEndpoints` Hardening (`LocalApiEndpoints.cs`)**:
   - Restored `Temperature` precedence (`req.Temperature ?? profile?.DefaultTemperature ?? defaults.Temperature`) to match `ChatViewModel` and the other sampling parameters.
   - Wrapped `/v1/chat/completions` streaming and non-streaming execution in `try/catch/finally` so cancelled or faulted requests still record trace telemetry via `CancellationToken.None` with a 5-second bounded write timeout.

4. **Test & Scan Alignment**:
   - Updated `NamingConsistencyTests.cs` to allowlist `BenchmarkService.PersistenceAndSuites.cs` (`aether-workflows`) and exclude `docs/decisions/` (historical ADR/r20 records).
   - Updated `LabEvidenceLayoutTests.cs` and `NavigationHighlightTests.cs` to scan partial file globs (`LabViewModel*.cs`, `MainWindowViewModel*.cs`).
   - Added `R34HardeningTests.cs` covering non-blocking `ResourceCoordinator` history reads and `LocalApiEndpoints.BuildChatOptions` temperature precedence.
