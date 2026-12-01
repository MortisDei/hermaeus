# ADR-0029: Asynchronous Voice Orchestration and Prioritized Playback Queue

- **Status**: Accepted
- **Decision Date**: 2026-07-12
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Text-to-speech (TTS) in Hermaeus was initially designed as a single-caller convenience for chat message playback (`ITtsService.SpeakAsync`). Each caller invoked synthesis and playback directly. While synthesis was protected by a provider concurrency gate, audio playback was uncoordinated. Multiple callers could trigger speech simultaneously, producing overlapping and unintelligible audio output.

Furthermore, speech had no concept of origin, urgency, or persona. Chat answers, agent milestone updates, Doctor diagnostics, and system notifications required distinct voices, varying priorities, and preemption rules (such as a critical diagnostic warning interrupting routine background narration).

## Options Considered

1. *Caller-managed locking*: Require each view model or service to coordinate audio playback through mutual exclusion locks. Rejected because decentralised locking is fragile, prone to deadlocks, and unable to manage priority queues or utterance preemption.
2. *Asynchronous priority-queued voice orchestrator (`IVoiceOrchestrator`)*: Introduce a centralized voice orchestrator in `Hermaeus.Core` that owns audio playback sequencing, priority scheduling, channel profiles, deduplication, and preemption.

## Decision

The project introduced a centralized voice orchestration subsystem:

1. **Voice Orchestrator (`IVoiceOrchestrator`)**:
   - Added `IVoiceOrchestrator` to `Hermaeus.Core` and implemented `VoiceOrchestrator` in `Hermaeus.Services`.
   - All speech requests submit structured `VoiceUtterance` records defining `Text`, `VoiceChannel`, `VoicePriority` (Low, Normal, Critical), optional `VoiceOverride`, and optional `DedupeKey`.
2. **Channel Model and Profiles**:
   - Established distinct channels: `Chat`, `Agent`, `Doctor`, `Benchmark`, `Notification`, and `System`.
   - Settings configure per-channel voice profiles (speaker, rate, pitch, and enable/disable toggles).
3. **Priority, Preemption, and Deduplication**:
   - Exactly one background worker processes the playback queue, ensuring utterances never play concurrently.
   - `Critical` utterances immediately cancel current playback, purge pending `Low` priority items, and play immediately.
   - `Low` priority items are bounded and dropped when queue depth exceeds safety limits.
   - Utterances carrying a matching `DedupeKey` are discarded if an identical message is already queued, preventing double-announcements from overlapping triggers.
4. **Non-Intrusive Defaults**:
   - Audible output remains strictly opt-in; when disabled, muted, or toggled off per channel, enqueue operations complete gracefully without throwing exceptions or blocking callers.

## Rationale

Centralizing speech behind a priority queue resolves playback contention by construction. Decoupling utterance generation from playback execution allows background tasks (such as agent steps or benchmark runs) to post milestone announcements without blocking execution threads.

Per-channel profiles allow distinct personas across the application (such as distinguishing agent actions from chat responses), while priority preemption guarantees that critical safety or diagnostic alerts are heard immediately.

## Consequences

### Positive
- Overlapping audio playback is completely eliminated.
- Critical system alerts can cleanly preempt background narration.
- Voice channels and speaker profiles are independently configurable and can be toggled without breaking calling services.

### Negative / Trade-offs
- Low-priority voice announcements may be dropped during high-load periods or queue backlogs.
- Text-to-speech synthesis runs asynchronously, requiring careful lifecycle cancellation when windows close or tasks abort.

## Evidence

- Unit tests verified queue ordering, preemption of Normal/Low items by Critical utterances, deduplication key filtering, and silent no-op handling when channels are disabled or muted.
- Manual verification confirmed distinct channel voices operating smoothly across Chat, Agent, and Doctor notifications.

## Related ADRs

- ADR-0018: Native In-Process Voice Synthesis via Kokoro-ONNX (underlying voice engine)
- ADR-0032: Lexicon-Assisted Hybrid Phonemization (pronunciation accuracy)
