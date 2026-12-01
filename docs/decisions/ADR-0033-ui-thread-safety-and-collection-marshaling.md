# ADR-0033: UI Thread Safety and Collection Marshaling Architecture

- **Status**: Accepted
- **Decision Date**: 2026-07-15
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Field use on desktop platforms surfaced crashes caused by off-thread mutations of `ObservableCollection<T>` instances bound to Avalonia UI controls (`PanelContainerGenerator.OnItemsChanged` throwing `"Collection was modified"`). View models received background service events, progress callbacks, and log streaming updates on worker threads, mutating bound collections directly without marshaling to the UI thread.

Relying on developers to remember manual dispatcher or synchronization context calls on every collection mutation is notoriously fragile. Furthermore, headless unit tests run without an Avalonia dispatcher, so tying view models to Avalonia UI dispatchers directly would violate architectural layering rules (ADR-0000, ADR-0012) forbidding `Avalonia.*` references in `Hermaeus.ViewModels`.

## Options Considered

1. *Direct Avalonia Dispatcher invocation in ViewModels*: Reference `Avalonia.Threading.Dispatcher.UIThread` directly in view models. Strictly rejected because `Hermaeus.ViewModels` must never reference Avalonia UI packages.
2. *Implicit SynchronizationContext sniffing*: Automatically throw if mutations occur without `SynchronizationContext.Current`. Rejected because test runners (such as xUnit) install custom synchronization contexts whose continuations hop threads legitimately in headless environments.
3. *Explicitly armed UI thread guards with custom collection wrapper*: Introduce `UiThreadGuard` and `UiBoundCollection<T>` in `Hermaeus.ViewModels`, armed explicitly by the desktop entry point during framework initialization. Provide a centralized `RunOnUi` helper that marshals via `SynchronizationContext` when present and invokes inline when null.

## Decision

The project established a UI thread safety and collection marshaling contract:

1. **`UiBoundCollection<T>` Wrapper**:
   - Replaced raw `ObservableCollection<T>` properties across all view models with `UiBoundCollection<T>`.
   - Any mutation (Add, Remove, Clear, indexing) checks `UiThreadGuard.AssertUiThread()`. If an off-thread mutation occurs while armed, it fails fast with an immediate, traceable exception identifying the exact call site.
2. **Explicit Desktop Arming (`UiThreadGuard.Arm()`)**:
   - `UiThreadGuard` remains passive by default, allowing headless tests to execute across thread pool threads without interference.
   - The desktop application explicitly arms the guard in `App.axaml.cs` during `OnFrameworkInitializationCompleted`, capturing the primary UI thread ID.
3. **Centralized UI Marshaling (`RunOnUi`)**:
   - Consolidated duplicate dispatch helpers into a single canonical `RunOnUi` implementation in `Hermaeus.ViewModels`.
   - Uses captured `SynchronizationContext.Post` when a context exists, and executes synchronously inline when null (preserving headless test behavior).
4. **Architectural Guard Enforcement**: Added reflection guard tests ensuring that no public `ObservableCollection<T>` properties are exposed by view models, enforcing `UiBoundCollection<T>` usage across the codebase.

## Rationale

Failing fast at the exact point of an unauthorized background collection mutation turns random, latent UI container corruption crashes into deterministic, instantly diagnosable bugs.

Using `SynchronizationContext` rather than Avalonia's dispatcher keeps `Hermaeus.ViewModels` pure and testable across headless runners without violating the strict dependency boundary between ViewModels and Desktop.

## Consequences

### Positive
- Off-thread collection mutation crashes in Avalonia are completely eliminated.
- View models remain 100% free of Avalonia references and fully testable headlessly.
- Violations fail immediately at the mutating call site rather than inside Avalonia layout render passes.

### Negative / Trade-offs
- View model event handlers must marshal mutations via `RunOnUi`.
- Forgetting to marshal raises runtime exceptions when the guard is armed in development and production.

## Evidence

- Implemented and verified across releases `v0.13.1-alpha` and `v0.14.0-alpha`, delivering `UiThreadGuard` and sweeping all view models.
- Reflection tests in `UiSafetyTests` assert that view models expose only `UiBoundCollection<T>` and verify guard enforcement.

## Related ADRs

- ADR-0000: Founding Architecture and System Contracts (layering rules)
- ADR-0012: Architectural Layering and Interface Consolidation (dependency boundaries)
