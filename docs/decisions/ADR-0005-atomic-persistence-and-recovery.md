# ADR-0005: Atomic File Persistence and Corrupt-State Recovery

- **Status:** Accepted
- **Decision Date:** 2026-05-18
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Hermaeus stores primary state and configuration files on the local filesystem as JSON documents, including:
- Application configuration: `%LOCALAPPDATA%\Aether\settings.json`
- Agent task states: `tasks/<taskId>/task_state.json`
- Credential fallback file: `secrets.local.json`
- Exported conversations and benchmark reports

In the initial implementation, these files were written directly using `File.WriteAllTextAsync` or direct stream writes. Direct in-place writes are vulnerable to process interruptions:
1. If the process crashes, is killed, or is terminated while writing, the destination file is frequently truncated to zero bytes or left in a partial, malformed JSON state.
2. On subsequent application startup, JSON deserialization fails. In the earliest code, this resulted in silently resetting all settings to defaults, wiping user configurations and secret references.

## Options Considered (where evidenced)

- **Direct In-Place Write with Fallback to Defaults:** The initial behavior. Abandoned because sudden process termination caused catastrophic configuration loss and reset user settings.
- **Atomic Temporary-File Replacement (`AtomicFileWriter`):** Write updated payloads to a unique temporary file alongside the target, flush writes, and replace the destination file atomically using filesystem rename/move operations (`File.Move` with overwrite).

## Decision

1. **Atomic State Writes:** Standardize non-database disk persistence on atomic replacement. Introduce `AtomicFileWriter` and apply the pattern to `SettingsService`, `FileAgentTaskStateStore`, `SecretStore`, `ConversationExportService`, and `BenchmarkService`:
   - Serialize and write full content to `<targetPath>.<guid>.tmp`.
   - Replace the target file via `File.Move(temp, targetPath, overwrite: true)`.
   - Clean up temporary files on exception.
2. **Corrupt Configuration Preservation:** When `SettingsService` encounters an unparseable `settings.json` on startup:
   - Do not overwrite the file with default settings.
   - Move the damaged file to `settings.corrupt-<timestamp>.json` so user configurations can be recovered manually.
   - Initialize a clean in-memory default configuration for the current session.

## Rationale

- Atomic filesystem replacement ensures the destination path always points to either the complete previous version or the complete new version, preventing partial or zero-byte truncated files if the application process is terminated.
- Renaming corrupt files instead of clobbering them preserves recoverable user data.

## Consequences

- Persisting state files requires temporary disk allocations and an additional directory operation.
- Temporary files must reside on the same filesystem volume as the target file to ensure atomic replacement semantics.
- While atomic rename protects against application-level crashes and process termination, full physical durability against abrupt system power failure remains dependent on operating system page cache and underlying filesystem flushing policies.

## Evidence

- **Documented:** Storage hardening implementation introduced `AtomicFileWriter.cs` and refactored `SettingsService.cs`, `SecretStore.cs`, and `FileAgentTaskStateStore.cs` to use atomic replacement.
- **Documented:** Service regression tests verify atomic write behavior and verify that corrupt configuration files are moved to recovery paths rather than overwritten.

## Related ADRs

- **Amends:** ADR-0000 (replaces direct in-place file writes).
- **Related to:** ADR-0003 (Secret Storage), ADR-0004 (Agent Safety Architecture).
