# ADR-0015: Rejection of Silent Provider Failover

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

In distributed cloud applications and enterprise API gateways, automatic failover is standard practice: if an endpoint times out or returns an error, requests are silently rerouted to an alternative backup provider to maximize uptime.

During Review Round 1 (July 2026), implementing automatic provider failover within Hermaeus (such as falling back from a local `llama.cpp` instance to a remote cloud API when local generation fails) was evaluated against the application's core principles.

## Options Considered (where evidenced)

- **Automatic Provider Failover:** Transparently retry failed generation requests against an alternate configured provider or cloud fallback. Rejected during architectural review as fundamentally incompatible with a local-first privacy application.
- **Fail Loudly with User-Directed Recovery:** Abort the request immediately upon provider failure, emit a clear diagnostic error in the conversation UI, and require the user to explicitly select an alternative model if desired.

## Decision

1. **Reject Automatic Provider Failover:** The application must never automatically or silently redirect prompt requests to an alternate provider or model upon failure.
2. **Fail Loudly on Generation Errors:** When an LLM runtime experiences a crash, context exhaustion, timeout, or network disconnect, report the failure directly to the user with actionable diagnostics.
3. **Explicit User-Directed Switching:** Any change of model or inference provider must remain an intentional, visible action initiated by the user.

## Rationale

- **Data Privacy Protection:** A user selecting a local model expects their prompt, proprietary code, and personal data to remain entirely on their local machine. Silently rerouting a failed local prompt to a remote cloud API (such as OpenAI) constitutes an unacceptable data leak and a breach of user trust.
- **Output Predictability:** Different models possess vastly different reasoning styles, instruction formats, and safety alignments. Transparently substituting one model for another produces inconsistent and confusing results.

## Consequences

- The application will not mask local server crashes or out-of-memory errors; transient failures require user awareness and manual remediation.
- Error handling logic remains straightforward, avoiding complex fallback matrix configuration and retry states.

## Evidence

- **Documented:** Architectural opportunities review explicitly documents the rejection of provider failover ("REJECT... failing over from a local model to a remote API would be a trust violation. Fail loudly, offer a manual switch").

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture), ADR-0007 (Provider Capability Model).
