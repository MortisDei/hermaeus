# ADR-0041: Solution Identity Migration and Backwards-Compatible Data Root Transition

- **Status**: Accepted
- **Decision Date**: 2026-07-22
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Prior to public release, trademark investigations revealed that the original project name "Aether" carried significant legal risks, with existing software registrations and local-AI projects actively using the moniker. The maintainer chose "Hermaeus" as the official, permanent project identity.

Executing a total project rename in a mature, multi-layered desktop codebase involves far more than text substitution. The identifier appeared across ~490 C# files, every project namespace, assembly names, solution files, Avalonia XAML resource URIs (`avares://Hermaeus.Desktop/...`), OS secret store service keys, and local data root paths. A partial or naive rename risks runtime resource loading failures (such as 404 errors on embedded Avalonia styles) and would strand existing user data roots (`%LOCALAPPDATA%\Aether`), resulting in apparent data loss on upgrade.

## Options Considered

1. *Clean break with zero legacy compatibility*: Rename namespaces and paths without backwards compatibility, requiring users to manually move data folders or start fresh. Rejected because existing dogfooders and early adopters would lose active conversations, memories, and tuned settings.
2. *Aliasing and legacy shim layers*: Retain the old `Aether` namespaces as deprecated type aliases and maintain dual assembly targets. Rejected because long-term namespace shims pollute the architecture and violate dependency cleanliness.
3. *Complete solution rename with automated runtime data root and manifest migration*: Rename all namespaces, assemblies, and resources completely to `Hermaeus`. Implement automated first-run migration that detects existing `Aether` data roots, migrates OS secret store entries, and provides fallback loading for legacy `.aether/workspace.json` workspace manifests.

## Decision

The project executed a comprehensive solution rename to `Hermaeus` with transparent runtime migration:

1. **Solution-Wide Namespace and Assembly Renaming**:
   - Renamed solution file to `Hermaeus.sln` and all seven projects from `Aether.*` to `Hermaeus.*`.
   - Updated all C# file-scoped namespaces, root namespaces, and assembly output names.
   - Migrated all Avalonia XAML resource references to use the new assembly scheme (`avares://Hermaeus.Desktop/...`).
2. **Automated Data Root Migration**:
   - On startup, `SettingsService` and `DataRootLocator` inspect the default application data paths:
     - Windows: `%LOCALAPPDATA%\Hermaeus` (migrating from `%LOCALAPPDATA%\Aether`).
     - Linux: `~/.local/share/Hermaeus` (migrating from `~/.local/share/Aether`).
   - If a legacy directory exists and the new directory does not, Hermaeus transparently moves the entire data tree into place before SQLite stores initialize.
3. **Workspace Configuration Fallback**:
   - Workspaces inspect `.hermaeus/workspace.json` first.
   - If absent, they fall back to reading `.aether/workspace.json`, ensuring that existing project repositories continue functioning without manual edits.
4. **Credential and Secret Store Migration**:
   - Migrated OS credential vault targets (Windows Credential Manager / Linux Secret Service) from `Aether` to `Hermaeus`, ensuring stored API keys survive the transition.

## Rationale

Renaming the solution completely prior to public release establishes a clear, unencumbered brand identity. 

Automating the data root migration and workspace manifest fallback guarantees that early users experience zero downtime or data loss. The application transitions smoothly without leaving orphaned configuration files behind.

## Consequences

### Positive
- Trademark risks are completely resolved ahead of public repository release.
- Existing user databases, conversations, memories, and model weights migrate seamlessly without data loss.
- All resource URIs, namespaces, and assemblies are fully aligned and clean.

### Negative / Trade-offs
- The massive rename touched over 600 files in a single commit, requiring comprehensive regression test verification.
- Codebase must retain legacy manifest fallback logic for `.aether/` folders.

## Evidence

- Implemented and verified in release `v0.25.0-alpha`, executing the full rename across all projects and documentation.
- Integration tests in `WorkspaceManifestLegacyFallbackTests` verified that `.aether/workspace.json` files load correctly when `.hermaeus/` is absent.
- Full regression suite (all unit, harness, and architecture tests) compiled with zero warnings and passed.

## Related ADRs

- ADR-0000: Founding Architecture and System Contracts (initial project boundaries)
- ADR-0003: Secret Storage and Diagnostic Redaction (vault service targets)
- ADR-0005: Atomic State Persistence and Corruption Recovery (data root management)
- ADR-0017: Workspace as Organizing Concept (workspace manifest)
