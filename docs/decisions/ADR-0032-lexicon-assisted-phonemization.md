# ADR-0032: Lexicon-Assisted Hybrid Phonemization for In-Process Speech

- **Status**: Accepted
- **Decision Date**: 2026-07-15
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

The in-process Kokoro-ONNX voice synthesis subsystem (ADR-0018) initially relied on a rudimentary letter-to-sound rule engine (`KokoroPhonemizer`) with a tiny 250-word lookup table. Because English orthography is deeply irregular, hand-crafted phonetic rules could not achieve acceptable pronunciation quality. Common English words were frequently mispronounced, and non-alphabetic tokens (such as numbers, currency symbols, percentages, and acronyms) were either stripped entirely or rendered as silence (for example, "$5" was silent, and "3 errors" was spoken as "errors").

Local TTS engines often resolve this by invoking external tools such as `espeak-ng` or spawning Python subprocesses. However, Hermaeus strictly requires self-contained, in-process runtime execution without external process dependencies or shell wrappers.

## Options Considered

1. *External G2P tool integration (e.g. espeak-ng)*: Shell out to a local `espeak` binary for phonemization. Rejected because it breaks cross-platform desktop portability, introduces an external native dependency, and violates process supervision policies.
2. *Continued rule-based heuristic tuning*: Add more regex and digraph rules to the existing phonemizer. Rejected because letter-to-sound rules in English have insurmountable edge cases and fail on homographs, irregular vowels, and loanwords.
3. *Hybrid embedded lexicon with deterministic normalization and rule fallback*: Introduce an explicit text pre-normalization stage (`KokoroTextNormalizer`) to expand numbers, currency, and symbols into spoken words, followed by an embedded dictionary lookup (CMUdict-derived lexicon) that resolves known words to IPA phonemes, falling back to heuristic letter rules only for out-of-vocabulary words.

## Decision

The project implemented a hybrid, dependency-free phonemization pipeline in `Hermaeus.Voice`:

1. **Text Normalization Pre-Pass (`KokoroTextNormalizer`)**:
   - Converts non-alphabetic formatting into spoken English before phonemization:
     - Integers, decimals, ordinals, and percentages.
     - Currency values (e.g. `$5.20` to "five dollars twenty cents").
     - Clock times (e.g. `3:30` to "three thirty").
     - Standalone mathematical and typographic symbols (`+`, `&`, `/`, `@`, `=`).
     - Acronyms and abbreviations (spelled letter-by-letter unless present in the lexicon).
2. **Embedded Dictionary Lookup (`KokoroLexicon`)**:
   - Bundles a compact, embedded pronouncing dictionary mapping common English words directly to International Phonetic Alphabet (IPA) phoneme representations.
   - Lookups are case-insensitive and operate in memory with zero external I/O.
3. **Rule-Based Fallback for Out-of-Vocabulary Tokens**:
   - Words not present in the lexicon fall back to the existing rule-based letter-to-phoneme engine.
4. **Zero External Dependencies**: The entire normalization and dictionary lookup runs as pure, managed C# code with zero native binary wrappers or external process dependencies.

## Rationale

Embedding a high-quality pronouncing dictionary resolves pronunciation errors for the vast majority of spoken words instantly and deterministically. 

Performing text normalization ahead of phonemization ensures that numeric and financial data are verbalized naturally rather than dropped as silent characters. Retaining rule-based heuristics solely for out-of-vocabulary tokens provides a robust safety net without sacrificing core pronunciation accuracy.

## Consequences

### Positive
- Spoken audio quality improved dramatically across ordinary English text, numbers, and technical abbreviations.
- Operates entirely in-process with zero external native dependencies, maintaining portability across Windows and Linux.
- Text normalization runs deterministically with sub-millisecond overhead.

### Negative / Trade-offs
- The embedded dictionary adds a small memory footprint to the voice subsystem.
- Heteronyms (words spelled identically but pronounced differently depending on context, such as "read" or "lead") require grammatical part-of-speech disambiguation which simple dictionary lookup cannot fully solve.

## Evidence

- Implemented and verified in release `v0.13.0-alpha` (`KokoroTextNormalizer` and `KokoroLexicon`).
- Unit tests in `KokoroTextNormalizerTests` verified expansion of numbers, dates, currency, and symbols.
- Phoneme regression tests confirmed that dictionary entries take precedence over heuristic letter mapping.

## Related ADRs

- ADR-0018: Native In-Process Voice Synthesis via Kokoro-ONNX (founding voice engine)
- ADR-0029: Asynchronous Voice Orchestration and Prioritized Playback Queue (voice orchestration)
