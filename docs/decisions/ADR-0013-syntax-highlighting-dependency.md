# ADR-0013: Syntax Highlighting Dependency Retention

- **Status:** Accepted
- **Decision Date:** 2026-07-06
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Under Hermaeus's dependency discipline principles, every external package reference is scrutinized to ensure it justifies its maintenance liability. During Review Round 1 (July 2026), `AvaloniaEdit` was audited to determine whether it could be removed in favor of an internal implementation.

The package is a port of AvalonEdit for Avalonia, providing a full-featured text editor component. If the application only required passive syntax coloring in chat markdown blocks, carrying a complete interactive editor component represented potential package baggage.

## Options Considered (where evidenced)

- **Replace with In-House Read-Only Tokenizer:** Build a custom read-only highlighted text renderer directly over Markdig code fences. Auditing revealed that this would require implementing and maintaining per-language tokenizers for approximately 15 supported languages (C#, Python, JavaScript, Bash, SQL, XML, etc.). This was deemed a disproportionate feature reimplementation rather than a simple refactor.
- **Retain AvaloniaEdit for Read-Only Fenced Code Display:** Keep the dependency, verify that its usage is strictly read-only, remove any unused helper methods, and confirm that it remains completely absent from `Aether.ViewModels`.

## Decision

1. **Retain Package for Read-Only Display:** Retain `AvaloniaEdit` in `Aether.Desktop`, strictly confined to read-only fenced code rendering in `MarkdownViewer` (`IsReadOnly = true`).
2. **Prohibit Interactive Editor Creep:** Avoid expanding `AvaloniaEdit` into an interactive editor surface; file previewing and editing across the app continue using native controls or plain text blocks.
3. **Prune Dead Highlighting Paths:** Remove unused duplicate resolution code in `MarkdownViewer` and continue rendering diffs in `DiffView.axaml` using lightweight `TextBlock` elements with line-level coloring rather than `AvaloniaEdit`.

## Rationale

- Maintaining custom per-language tokenizers for a dozen languages is a substantial ongoing liability that outweighs the cost of keeping a single, well-maintained satellite package.
- The dependency is completely contained inside `Aether.Desktop` with zero leakage into ViewModels or Core.

## Consequences

- `Aether.Desktop` retains a package reference to `AvaloniaEdit`.
- Version updates for `AvaloniaEdit` must be tested during planned Avalonia upgrade cycles.

## Evidence

- **Documented:** Contemporary dependency review records detail the usage audit of `AvaloniaEdit`, noting exactly one read-only call site in `MarkdownViewer.cs` and the decision to keep the package.
- **Documented:** Dead resolution helper code was removed in subsequent cleanup while retaining the package in desktop project references.

## Related ADRs

- **Preceded by:** ADR-0000 (Founding Architecture and Dependency Restraint).
- **Related to:** ADR-0012 (Architectural Layering Enforcement).
