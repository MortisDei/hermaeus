# ADR-0057: Authenticated Fallback Secret Vault and Atomic Migration

- Status: Accepted (Implementation complete; production activation gated)
- Decision Date: 2026-10-16
- Recorded Date: 2026-11-02

## Context and Problem Statement

Hermaeus stores user credentials (API keys and tokens) using configured operating system credential backends (Windows Credential Manager, Linux Secret Service) when available, falling back to a local encrypted file (`secrets.local.json`) under the Data Root when OS credential services are unconfigured or unavailable.

The legacy local fallback format (v2) encrypted secret values with AES-CBC, a random 16-byte salt, a 16-byte initialization vector, and key derivation via PBKDF2-SHA256 (100,000 iterations). While AES-CBC provided confidentiality, it lacked cryptographic authentication tags. If ciphertext was tampered with or corrupted, strict UTF-8 decoding caught accidental garbage but could not mathematically prove message integrity. Furthermore, error handling in legacy fallback readers permissively attempted fallback to older formats upon decryption failure, opening potential downgrade vulnerabilities. Additionally, concurrent writes across processes or rapid tasks lacked filesystem-level mutual exclusion, creating potential race conditions during key generation and vault updates. Finally, file-backed fallback secrets required strict separation from portable, restorable Data Root backups to prevent accidental credential leakage.

Hermaeus required an upgraded fallback secret vault codec and transactional migration protocol that enforces cryptographic integrity, explicit additional data binding, fail-closed decoding, atomic multi-stage migration, and strict physical directory isolation from portable application data.

## Options Considered

- Retain AES-CBC (v2 format) with HMAC-SHA256 Encrypt-then-MAC: Retains the existing CBC cipher while appending a separate HMAC tag. Rejected because combining independent symmetric primitives introduces unnecessary complexity and state management when modern authenticated encryption is natively available.
- Adopt AES-GCM via built-in .NET Cryptography primitives (v3 format): Uses standard Authenticated Encryption with Associated Data (AEAD) with built-in `AesGcm` (16-byte salt, 12-byte nonce, 16-byte authentication tag), binding the normalized dictionary key name in Additional Authenticated Data (AAD) to prevent ciphertext transplanting between entries. Selected.
- Introduce external cryptographic libraries (e.g., libsodium or BouncyCastle): Rejected to avoid adding third-party native dependencies for capabilities fully supported by .NET 10 standard libraries.
- In-place single-file upgrade without recovery snapshot: Modifies the existing vault directly. Rejected because any crash, power loss, or key read race during migration could leave credentials permanently unrecoverable.

## Decision

Hermaeus adopted an isolated, authenticated fallback secret vault codec (v3 envelope) and an atomic whole-vault migration protocol, governed by the following architectural specifications:

1. **Envelope and Cryptographic Primitives:**
   - Fallback values use the ASCII prefix `v3:` followed by standard Base64-encoded binary payload containing:
     - Bytes 0-15: Cryptographically random 16-byte salt.
     - Bytes 16-27: Cryptographically random 12-byte GCM nonce.
     - Bytes 28-43: Cryptographically verified 16-byte authentication tag.
     - Bytes 44+: Ciphertext of strict UTF-8 secret bytes.
   - Derives a 32-byte AES key via PBKDF2-SHA256 (100,000 iterations) using the existing 32-byte master key material combined with domain-separated salt: `ASCII("Hermaeus.SecretStore.v3\0") || salt[16]`.
   - Fresh random salts and nonces are generated for every write operation.
2. **Additional Authenticated Data (AAD) Binding:**
   - Values are authenticated against an exact binary AAD structure:
     `ASCII("Hermaeus.SecretStore\0v3\0value\0") || UInt32LittleEndian(nameUtf8.Length) || nameUtf8`
   - Binds ciphertext directly to its normalized dictionary key name, mathematically preventing an adversary or corrupt storage from transplanting authentic ciphertexts across different secret names.
3. **Fail-Closed Reader Posture:**
   - Any authentication tag failure, invalid AAD, malformed length, or tampered payload fails closed immediately by throwing a cryptographic exception. The reader never silently falls back to legacy decoding upon encountering a failed `v3:` payload.
4. **Physical Directory Isolation:**
   - The fallback master key (`secrets.local.key`) and pre-v3 recovery snapshots must reside in a dedicated, protected user-specific directory physically separated from and outside the Data Root. Configured overlaps between the protected directory and Data Root are explicitly refused at initialization.
5. **Transactional Migration and Concurrent Locking:**
   - Migration executes whole-vault atomic upgrade under an exclusive file lock (`secrets.local.lock`).
   - Prior to rewriting the vault, a timestamped encrypted pre-v3 snapshot and locator pair are written to the protected directory.
   - Updates are staged in temporary files (`.vault-<guid>.tmp`) and atomically moved to replace the destination vault.
6. **Production Activation Gating:**
   - The v3 codec and migration mechanics are isolated behind explicit configuration and test harnesses. Production activation remains gated until formal validation of downgrade and recovery procedures is completed.

## Rationale

- Cryptographic Integrity: AEAD eliminates padding oracle attacks and bit-flipping vulnerabilities inherent in unauthenticated CBC modes.
- Key Name Binding: AAD binding ensures that even if an attacker possesses valid ciphertext from one entry (e.g., an unprivileged webhook token), they cannot substitute it into a privileged credential slot (e.g., a primary LLM API key).
- Defense in Depth: Physical isolation of key material and recovery snapshots ensures that standard Data Root backup archives, file synchronizers, or diagnostic exports never inadvertently collect master secret keys or plaintext credentials.
- Zero Dependencies: Utilizes built-in .NET 10 `AesGcm`, `Rfc2898DeriveBytes`, and `RandomNumberGenerator` primitives, avoiding third-party package overhead and native binary distribution risks.

## Consequences

- Authenticated tamper resistance: Tampered or truncated fallback ciphertexts are reliably detected and refused.
- Strict isolation: Backup procedures and archive exporters can safely bundle Data Root files without risking credential leakage, provided the protected directory boundary is enforced.
- Reversibility: The presence of pre-v3 snapshots ensures that recovery or manual downgrade remains technically feasible if an unrecoverable migration failure occurs.
- Temporary duality: The codebase must maintain legacy reader paths alongside the v3 codec until migration is universally completed and legacy formats are formally deprecated.
- Activation gate: Fallback writes remain on v2 in production builds until the owner formally accepts end-to-end recovery receipts.

## Evidence

- Documented in the Round 34 technology decisions register (T31) and vault format decision specification.
- Implemented in `Hermaeus.Services` via `FallbackVaultCodec`, `SecretStore`, and related migration transactions.
- Validated through test suites covering AEAD round-trips, AAD mismatch rejection, corrupt tag refusal, concurrent lock contention, missing key handling, protected directory boundary validation, and pre-v3 snapshot preservation.

## Related ADRs

- ADR-0004: Local-First Secret Management Architecture
- ADR-0027: Deterministic Backup and Restore Pipeline
- ADR-0050: Atomic Staged Backup Engine and Symlink Verification
- ADR-0056: Staged Data Root Relocation and Recovery
