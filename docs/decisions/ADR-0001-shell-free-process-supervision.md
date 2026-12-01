# ADR-0001: Shell-Free Child Process Execution and Loopback Supervision

- **Status:** Accepted
- **Decision Date:** 2026-05-10
- **Recorded Date:** 2026-11-02 (retrospective)

## Context and Problem

Hermaeus supervises local machine learning model processes, starting with `llama-server`. In the initial implementation, command line arguments were constructed via string interpolation and passed to `ProcessStartInfo.Arguments` as a single string (for example, `-m "{path}" --port {port}`).

String-concatenated command lines present significant operational and security liabilities:
1. File paths containing spaces, double quotes, or shell control characters can be misparsed during command-line splitting, causing process startup failures.
2. Passing arguments as a raw string risks unintended command-line splitting and shell-interpretation behaviors if passed through an intermediary shell interpreter.
3. Managed servers listening on default or wildcard network interfaces (`0.0.0.0`) would expose local inference endpoints to unauthorized callers on the local network.

## Options Considered (where evidenced)

- **Escaped Argument String:** Continue using `ProcessStartInfo.Arguments` with manual quote-escaping logic. Rejected during early initialization refactoring as fragile across different host operating systems.
- **Direct Argument List:** Use .NET's `ProcessStartInfo.ArgumentList` collection with `UseShellExecute = false`, letting the .NET runtime handle platform-specific argument encoding directly at the operating system process creation API (`CreateProcess` on Windows, `execve` on Linux).

## Decision

1. **Shell-Free Process Execution:** Forbid launching processes through shell interpreters (`cmd.exe /c` or `/bin/sh -c`). Construct all process arguments using `ProcessStartInfo.ArgumentList` with `UseShellExecute = false`.
2. **Explicit Argument Splitting:** For user-defined extra arguments, tokenize string input into distinct discrete arguments (`SplitExtraArgs`) before appending each to `ArgumentList`.
3. **Loopback Binding Enforcement:** Hard-code child server endpoints to loopback interfaces only (`--host 127.0.0.1`), ensuring managed runtimes do not accept inbound network traffic from remote hosts.
4. **Supervised Health Verification:** Poll child process endpoints via HTTP (`/health`) with cancellation token support and timeout deadlines, capturing standard output and standard error in a bounded in-memory log buffer.

## Rationale

- Using `ProcessStartInfo.ArgumentList` avoids shell string parsing and command interpreter injection vectors at the process invocation boundary.
- Loopback isolation ensures local model execution remains restricted to the local machine.

## Consequences

- Process invocation code must explicitly manipulate argument collections rather than passing composite strings.
- Using `ArgumentList` prevents shell metacharacter expansion and string-splitting bugs, but does not prevent the target child process from misinterpreting flags or sub-arguments passed to it.
- Processes cannot rely on shell environment expansion, piping, or shell redirection; stream redirection and monitoring must be handled directly in C#.

## Evidence

- **Documented:** Early process management refactoring replaced string `Arguments` with `ProcessStartInfo.ArgumentList` and introduced `SplitExtraArgs` in `ServerProcessManager`.
- **Documented:** Explicit `--host 127.0.0.1` binding flag established in initial server configuration.

## Related ADRs

- **Amends:** ADR-0000 (replaces initial string-concatenated process launch).
