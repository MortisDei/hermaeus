# ADR-0035: Buffered Settings Lifecycle and Atomic Configuration Swapping

- **Status**: Accepted
- **Decision Date**: 2026-07-18
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

`ISettingsService.Settings` was initially exposed as a shared mutable global object. View models bound UI inputs directly to properties on this instance or mutated domain sections outside the save flow. For example, selecting a model in Chat adjusted global parameters, and scanning for local runtimes in Setup mutated settings before the user clicked Save.

Furthermore, `SettingsViewModel.SaveAsync` applied UI edits directly to the live `Settings` object before validating or writing to disk. If disk persistence or data-root migration failed, only `DataRootDirectory` was reverted; all other edits (LLM sampling, TTS voices, UI toggles) remained mutated in memory. Any subsequent save from another part of the app (such as adding an API token or updating a server configuration) silently persisted the unvalidated, failed edits to disk. In addition, changing the data root in the setup wizard bypassed the migration and conflict preview runner, causing existing user databases to appear lost.

## Options Considered

1. *Direct mutation with full object clones on every keystroke*: Clone the entire settings hierarchy on every UI edit. Rejected because deep cloning on every character stroke introduces unnecessary allocations and does not solve cross-tab save race conditions.
2. *Read-only settings with explicit persistence DTOs*: Make `AppSettings` completely immutable (`init`-only records). While ideal in theory, full immutability would break JSON deserializer idioms and existing binding patterns across twenty view models.
3. *Buffered ViewModel state with atomic transaction commit and rollback*: Maintain editable buffer properties in view models. Apply edits into a cloned snapshot only during Save; validate and persist atomically via `AtomicFileWriter`; update the active `ISettingsService.Settings` instance only upon successful disk commit; and reload view models from disk on any failure. Ensure setup wizard routes through the same migration pipeline.

## Decision

The project established a strict buffered settings lifecycle across `Hermaeus.ViewModels` and `Hermaeus.Services`:

1. **Buffered UI State**: View models bind UI inputs to local ViewModel properties. The live `ISettingsService.Settings` object is never mutated directly by UI interactions or input text-box changes.
2. **Transactional Apply and Swap**:
   - `SettingsViewModel.SaveAsync` clones the active configuration and applies buffered edits to the clone.
   - Validation and data root conflict previews execute against the clone before writing to disk.
   - The clone is written to disk via atomic replacement (`AtomicFileWriter`).
   - Only after successful disk persistence is the live `ISettingsService.Settings` reference updated.
3. **Deterministic Rollback on Failure**:
   - If validation fails, or if data root migration encounters conflicts, the live `Settings` instance remains completely untouched.
   - View model buffers are reloaded from disk state (`Reload()`), guaranteeing that in-memory state always matches durable disk reality.
4. **Unified Data Root Migration Pipeline**:
   - Changing the data root in the setup wizard invokes `SaveAsync(previousDataRoot)`, routing through the identical conflict-detection and `DataRootManifest` migration pipeline used by the main Settings page.

## Rationale

Treating settings configuration as an atomic transaction prevents UI drift from corrupting persisted configuration. If a user enters invalid numbers or attempts to migrate into a locked directory, canceling or failing the operation leaves the application in a known, valid state.

Separating UI editing buffers from live application settings prevents background services (such as active LLM inference or background voice synthesis) from reading half-edited or unvalidated parameters while the user is typing.

## Consequences

### Positive
- Failed settings saves leave application state and disk files completely synchronized.
- In-progress edits in one settings tab cannot be accidentally persisted by saves triggered in other views.
- Data root migrations behave identically whether initiated from the setup wizard or settings page.

### Negative / Trade-offs
- View models must maintain local buffer properties and explicit load/apply mapping methods.
- Testing requires verifying both successful commit swapping and rollback-on-failure paths.

## Evidence

- Implemented and verified in release `v0.17.0-alpha`, delivering the transactional settings lifecycle.
- Unit tests in `SettingsViewModelSaveLifecycleTests` and `SetupWizardMigrationTests` verified that failed saves preserve live state and that wizard migrations move all managed databases.

## Related ADRs

- ADR-0000: Founding Architecture and System Contracts (SettingsService centralization)
- ADR-0005: Atomic State Persistence and Corruption Recovery (atomic file writing)
- ADR-0006: SQLite Database Migration Strategy (data root migration runner)
