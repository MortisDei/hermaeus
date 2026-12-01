# ADR-0012: Architectural Layering Enforcement and Interface Ceremony Reduction

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

At Review Round 1 (July 2026), an audit of the ~26,000 lines of C# and AXAML identified that while the high-level dependency layering was sound in concept, practical enforcement was missing and architectural ceremony had accumulated:
1. `Aether.Core` maintained an unnecessary package reference to `CommunityToolkit.Mvvm 8.3.2`, allowing observable UI properties to leak into domain models.
2. `Aether.ViewModels` had no mechanical guard preventing developers from referencing `Avalonia.*` types, threatening the rule that view models must remain decoupled from presentation toolkits.
3. `Aether.Agent` maintained a direct project dependency on `Aether.Rag`, tightly coupling the agent workbench to the specific RAG pipeline implementation.
4. Over 25 `I*` interfaces existed in `Core` that had exactly one implementation and no test doubles or alternative implementations, introducing maintenance ceremony without architectural benefit.
5. `ChatViewModel`, `AgentViewModel`, and `RagViewModel` had absorbed multi-service orchestration responsibilities (such as context packing, file reading, and trace emission), making that logic untestable in isolation and inaccessible to non-UI callers.

## Options Considered (where evidenced)

- **Manual Code Review Discipline:** Rely on maintainers to catch layering leaks during code reviews. Rejected in architecture review: architectural boundaries without automated verification inevitably erode under deadline pressure.
- **Automated Architecture Guard Tests and Targeted Refactoring:** Introduce reflection-based architecture tests in the test suite that fail the build if layering boundaries are violated; collapse single-implementation interfaces while preserving real abstraction seams; remove third-party dependencies from Core; and extract orchestration into plain services.

## Decision

1. **Automated Layering Enforcement:** Add `ArchitectureTests.cs` to the test suite to mechanically enforce the following invariants:
   - `Aether.ViewModels` must never reference `Avalonia` or `Avalonia.*` namespaces.
   - `Aether.Core` must remain pure BCL (Standard Class Library), with zero references to UI libraries or external non-Microsoft dependencies.
   - `Microsoft.ML.OnnxRuntime` must never be referenced outside of `Aether.Rag`.
   - `Aether.Agent` must never reference `Aether.Rag` directly (retrieval must pass through a high-level Core contract).
2. **Make Core BCL-Only:** Remove `CommunityToolkit.Mvvm` from `Aether.Core`, ensuring domain models and value objects are plain C# records and classes.
3. **Targeted Interface Ceremony Reduction:** Collapse 13 single-implementation interfaces across Core to concrete classes where polymorphic substitution, testing doubles, or subsystem boundaries do not exist. Deliberately preserve interfaces where genuine architectural seams exist (`ILlmService`, `IVoiceProvider`, `ISecretStore`, `IInspectionCheckProvider`).
4. **ViewModel Orchestration Extraction:** Extract multi-service workflows and context calculations from ViewModels into dedicated application services (`ChatContextUsageCalculator`, `ChatSessionService`).

## Rationale

- Automated tests prevent architectural decay far more reliably than written process guidelines.
- Removing empty interface ceremony halves the number of files touched during routine feature development without flattening useful architectural seams.
- Keeping ViewModels thin and Avalonia-free guarantees fast, reliable headless testing in CI.

## Consequences

- Introducing any disallowed package reference immediately breaks the build via `dotnet test`.
- Orchestration services can now be driven by future headless, local API, or CLI interfaces without instantiating UI components.

## Evidence

- **Documented:** Architecture review records document the interface ceremony in Core and the need to extract ViewModel orchestration into services.
- **Documented:** Dependency review records document the containment strategy for Avalonia and ONNX Runtime.
- **Documented:** The test suite introduced `ArchitectureTests.cs` enforcing namespace and dependency boundaries, and Core references were pruned to BCL types.

## Related ADRs

- **Amends:** ADR-0000 (tightens founding layering rules and makes Core BCL-only).
- **Related to:** ADR-0002 (ONNX containment), ADR-0010 (ContextPackBuilder extraction).
