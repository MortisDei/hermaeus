# ADR-0034: Managed Child Process Lifetime Binding via OS Job Objects and Port Preflight

- **Status**: Accepted
- **Decision Date**: 2026-07-15
- **Recorded Date**: 2026-11-02 (retrospective reconstruction)

## Context and Problem

Hermaeus supervises local child server processes, such as `llama-server` and local voice engines, to provide local inference (ADR-0001). Under normal operation, these child processes are terminated gracefully during application shutdown (`Services.StopAll()`).

However, if Hermaeus crashed unexpectedly or was terminated abruptly, child server processes became orphaned. Orphaned processes continued running in the background, retaining GPU layers, holding gigabytes of VRAM, and keeping TCP ports (such as 42069) open. Upon restarting Hermaeus, attempts to launch a fresh model server failed immediately with socket bind errors, leaving the user with an unresponsive Start button and obscure log errors.

## Options Considered

1. *Aggressive PID tracking and startup kill*: Persist child PIDs to disk and forcefully kill matching PIDs on next startup. Rejected because PID reuse by the operating system makes killing historical PIDs dangerous, risking the termination of unrelated user processes.
2. *Port scanning with automatic termination*: Scan the target port on startup and automatically kill whatever process is listening. Rejected because terminating foreign processes listening on configured ports violates safe process supervision principles.
3. *OS Job Object lifetime binding with non-destructive port preflight*: Bind child process lifetimes to the parent application using Windows Job Objects (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`). Implement port preflight checks that inspect socket ownership and report conflicting PIDs to the user without destructive actions.

## Decision

The project implemented child process lifetime binding and port preflight in `Hermaeus.Services`:

1. **Windows Job Object Binding**:
   - On Windows, `ServerProcessManager` initializes an OS Job Object configured with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`.
   - Every supervised inference server, auto-tuning probe, or child voice process is assigned to this Job Object via `AssignProcessToJobObject` immediately upon spawn.
   - When the Hermaeus desktop process terminates for any reason (clean exit, unhandled crash, or Task Manager kill), the operating system unconditionally terminates all child processes assigned to the Job Object.
2. **Loopback Port Preflight Check**:
   - Before launching a managed server, `ServerProcessManager` checks active TCP listeners on loopback (`IPGlobalProperties.GetActiveTcpListeners()`).
   - If the port is already bound, launch is aborted before executing binaries.
   - Uses `GetExtendedTcpTable` to resolve and display the specific conflicting process name and PID (for example, "Port 42069 is already in use by llama-server (PID 12852)").
   - Never auto-kills foreign processes; requires user action to change port or stop the conflicting application.

## Rationale

Binding child processes to an OS Job Object guarantees that orphaned inference runtimes cannot survive an application crash. The cleanup is enforced by the operating system kernel, making it 100% resilient to unexpected desktop terminations without requiring fragile cleanup hooks.

Port preflight checks with clear process attribution eliminate confusing failure loops, explaining exactly why a port is blocked before process spawn is attempted.

## Consequences

### Positive
- Orphaned server processes and GPU VRAM leaks on abnormal application exit are completely eliminated on Windows.
- Port conflicts are diagnosed before launch with actionable error messages naming the conflicting PID and process.
- No dangerous auto-kill heuristics that could terminate unrelated system processes.

### Negative / Trade-offs
- Windows Job Objects require platform-specific P/Invoke interop. Non-Windows environments require separate process group mechanisms (e.g. `PR_SET_PDEATHSIG` on Linux).
- Port preflight adds a negligible network socket query before process start.

## Evidence

- Implemented and verified in release `v0.14.0-alpha`, establishing Job Object binding in `ServerProcessManager`.
- Manual verification confirmed that killing the desktop process in Task Manager immediately terminates child `llama-server` instances within one second.
- Unit tests verified port conflict detection and error message formatting.

## Related ADRs

- ADR-0001: Shell-Free Process Supervision and Loopback Binding (founding process architecture)
- ADR-0023: Native Runtime Lifecycle Journaling (crash detection)
- ADR-0033: UI Thread Safety and Collection Marshaling Architecture (crash prevention)
