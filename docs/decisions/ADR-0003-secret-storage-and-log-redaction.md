# ADR-0003: Secret Storage Architecture and Log Redaction

- **Status:** Accepted
- **Decision Date:** 2026-05-12
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

While Hermaeus is a local-first workspace, users may configure external API keys for remote OpenAI-compatible endpoints or voice providers. In the initial prototype, API keys were stored as plain strings in `AppSettings` and serialized directly to `%LOCALAPPDATA%\Aether\settings.json` (or `~/.local/share/Aether/settings.json`).

Persisting plaintext secrets creates significant privacy and security liabilities:
1. Backups, diagnostic archives, or data-root migrations would package active API keys in plain text.
2. In-memory logs and crash dumps could leak authentication tokens.
3. Plaintext files in the user profile are vulnerable to unauthorized reads by other local processes.

## Options Considered (where evidenced)

- **Plaintext in Settings:** The initial prototype stored keys directly in JSON. Abandoned due to high exposure risk.
- **Obfuscated Local File:** Early storage hardening separated secrets into a standalone `secrets.local.json` file with restrictive Unix file permissions (`UserRead | UserWrite`). However, this provided weak protection on Windows and lacked user-session-backed encryption.
- **Native OS Credential Stores with Local Fallback:** Adopt platform-native credential management APIs (Windows Credential Manager and Linux Secret Service / Keyring), falling back to a restricted local file only when platform credential services are unavailable.

## Decision

1. **Indirect Secret References:** Settings files (`settings.json`) must never store raw credentials. Configuration fields contain only indirect references formatted as `secret:<name>`.
2. **OS-Backed Credential Store:** Implement `ISecretStore` using platform-specific security subsystems:
   - On Windows: Windows Credential Manager via native API calls (`CredWriteW`, `CredReadW`, `CredDeleteW`).
   - On Linux: Secret Service API over D-Bus (`org.freedesktop.secrets`).
3. **Local File Fallback:** When OS credential services are unreachable (for example, headless environments or minimal Linux setups), fall back to an isolated local file (`secrets.local.json`) with user-only file mode permissions.
4. **Pre-Persistence Redaction:** All runtime logs, child process outputs, and diagnostic traces must pass through `IRedactionService` prior to being written to disk or rendered in UI controls, scrubbing detected API tokens and secret patterns matching known formats.

## Rationale

- Delegating secret protection to the operating system ensures credential encryption is managed by the OS user login session.
- Storing only references in settings ensures exported settings, configuration backups, and repository synchronizations do not contain raw credentials.
- Redaction before persistence reduces the risk of known secret patterns being written to diagnostic logs.

## Consequences

- Introducing platform credential APIs requires maintaining platform-specific P/Invoke bindings (Windows) and D-Bus protocol communication (Linux).
- The local file fallback relies solely on filesystem permissions without OS encryption, making it accessible to any process running under the same user account.
- Regular expression redaction is a best-effort pattern-matching filter; it mitigates accidental token leakage for recognized credential formats, but cannot guarantee that arbitrary or unrecognized sensitive strings will not appear in logs.
- If a secret is deleted or the OS credential store is cleared, the reference in settings becomes invalid and requires the user to re-enter their key.

## Evidence

- **Documented:** Early storage and security hardening commits introduced `ISecretStore`, `IRedactionService`, and the `secret:<name>` reference model.
- **Documented:** OS-backed credential store integration added Windows Credential Manager and Linux Secret Service implementations.
- **Documented:** Security review documentation defines credential reference separation and log redaction as reviewed security controls.

## Related ADRs

- **Amends:** ADR-0000 (replaces plaintext settings storage).
- **Related to:** ADR-0005 (Atomic persistence for fallback vault files).
