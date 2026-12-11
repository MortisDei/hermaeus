using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;

namespace Hermaeus.Services.ProcessManagement;

/// <summary>
/// Manages a single llama-server (or compatible) child process.
/// Launches with configured args, health-polls /health until ready,
/// pipes stdout+stderr to a capped ring buffer, and kills cleanly on Stop/Dispose.
/// </summary>
public sealed partial class ServerProcessManager : IDisposable
{
    private Process? _process;
    private CancellationTokenSource? _monitorCts;
    private readonly ConcurrentQueue<string> _logRing = new();
    private readonly RedactionService? _redactor;
    private readonly IProcessJobObject _jobObject;
    private readonly IPortOwnerLookup _portOwnerLookup;
    private readonly Func<string, CancellationToken, Task<LlamaRuntimeCapabilityFacts>> _runtimeProbe;
    private readonly IResourceCoordinator? _resourceCoordinator;
    private string? _resourceAllocationId;
    private volatile bool _stopRequested;
    private const int MaxLogLines = 300;

    public ServerStatus Status { get; private set; } = ServerStatus.Stopped;
    public string       ErrorMessage { get; private set; } = string.Empty;
    public ServerLaunchResult LastLaunchResult { get; private set; } =
        new(ServerStatus.Stopped, ServerLaunchFailureKind.None, null, string.Empty);
    public EffectiveLaunchObservation? LastEffectiveLaunch => LastLaunchResult.EffectiveLaunch;

    public event Action<ServerStatus>? StatusChanged;
    public event Action<string>?       LogLine;

    public ManagedRuntimeProcessIdentity? CurrentProcessIdentity
    {
        get
        {
            var process = _process;
            try
            {
                return process is { HasExited: false }
                    ? new ManagedRuntimeProcessIdentity(process.Id, process.StartTime.ToUniversalTime())
                    : null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }
    }

    private static readonly Regex OffloadedLayersRegex =
        new(@"offloaded\s+(?<used>\d+)\s*/\s*(?<total>\d+)\s+layers", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex FitLayersRegex =
        new(@"Vulkan\d+.*:\s+(?<used>\d+)\s+layers", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public ServerProcessManager(
        RedactionService? redactor = null,
        IProcessJobObject? jobObject = null,
        IPortOwnerLookup? portOwnerLookup = null,
        Func<string, CancellationToken, Task<LlamaRuntimeCapabilityFacts>>? runtimeProbe = null,
        IResourceCoordinator? resourceCoordinator = null)
    {
        _redactor = redactor;
        _jobObject = jobObject ?? ProcessJobObject.Default;
        _portOwnerLookup = portOwnerLookup ?? PortOwnerLookup.Default;
        _runtimeProbe = runtimeProbe ?? LocalModelCapabilityService.ProbeRuntimeAsync;
        _resourceCoordinator = resourceCoordinator;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    public Task StartAsync(ServerConfig cfg, IResourceAdmissionLease lease, CancellationToken ct = default) =>
        StartCoreAsync(cfg, lease, ct);

    /// <summary>
    /// Explicit test/bootstrap boundary for legacy lifecycle tests. Production
    /// composition calls the lease-bearing overload above; this overload is
    /// internal so a production caller cannot allocate a process without
    /// admission.
    /// </summary>
    internal Task StartAsync(ServerConfig cfg, CancellationToken ct = default) =>
        StartCoreAsync(cfg, null, ct);

    private async Task StartCoreAsync(ServerConfig cfg, IResourceAdmissionLease? lease, CancellationToken ct)
    {
        if (lease is not null && lease.IsReleased)
            throw new InvalidOperationException("The resource admission lease has already been released.");

        try
        {
            await StartCoreBodyAsync(cfg, ct);
            if (lease is not null && Status == ServerStatus.Running)
            {
                var process = CurrentProcessIdentity
                    ?? throw new InvalidOperationException("The managed process identity was unavailable after health became ready.");
                var proposal = lease.Plan.ProposedAllocations.FirstOrDefault()
                    ?? throw new InvalidOperationException("The admission plan did not contain a proposed allocation.");
                var active = ResourceAllocationFactory.ActiveFromProcess(proposal, process);
                await lease.CompleteAsync(active);
                _resourceAllocationId = active.AllocationId;
            }
        }
        finally
        {
            if (lease is not null && !lease.IsCompleted && !lease.IsReleased)
                await lease.ReleaseAsync("managed start did not complete");
        }
    }

    private async Task StartCoreBodyAsync(ServerConfig cfg, CancellationToken ct)
    {
        if (Status is ServerStatus.Running or ServerStatus.Starting) return;

        LastLaunchResult = new(ServerStatus.Starting, ServerLaunchFailureKind.None, null, string.Empty);

        if (!cfg.TryGetGpuPlacement(out _, out var placementError))
        {
            ErrorMessage = $"GPU placement needs repair before launch: {placementError}";
            ClearLog();
            SetStatus(ServerStatus.Error);
            Emit($"[hermaeus] ERROR: {ErrorMessage}");
            SetLaunchResult(ServerLaunchFailureKind.Configuration);
            return;
        }

        // Port preflight (r9 02-server-lifecycle.md 2.2): a conflicting port
        // fails instantly with the port and (best-effort) its owner named,
        // instead of launching a doomed process that exits the moment it
        // tries to bind, leaving the real cause buried in the log ring.
        if (_portOwnerLookup.IsPortListening(cfg.Port))
        {
            var owner = _portOwnerLookup.FindOwner(cfg.Port);
            ErrorMessage = owner is null
                ? $"Port {cfg.Port} is already in use. Stop that process or change this server's port."
                : $"Port {cfg.Port} is already in use by {owner.ProcessName} (PID {owner.Pid}). Stop that process or change this server's port.";
            ClearLog();
            SetStatus(ServerStatus.Error);
            Emit($"[hermaeus] ERROR: {ErrorMessage}");
            SetLaunchResult(ServerLaunchFailureKind.PortConflict);
            return;
        }

        // Runtime help is the source of truth for speculative decoding and
        // prompt-processing threads. A saved config may outlive an executable
        // update, so do not let an old UI assumption silently become an ignored
        // flag on a new server.
        var runtime = await _runtimeProbe(cfg.ExecutablePath, ct);
        cfg.RuntimeHelpProbed = runtime.HelpProbeSucceeded;
        cfg.RuntimeSpeculativeTypes = runtime.SpeculativeTypes;
        cfg.RuntimeSupportsPromptThreads = runtime.SupportsPromptThreads;
        cfg.RuntimeSupportsLoadMode = runtime.SupportsLoadMode;
        cfg.RuntimeSupportsCorsOrigins = runtime.SupportsCorsOrigins;
        cfg.RuntimeSupportsGpuPlacementCpu = IsAvailable(runtime, "runtime.gpu-placement.cpu");
        cfg.RuntimeSupportsGpuPlacementAuto = IsAvailable(runtime, "runtime.gpu-placement.auto");
        cfg.RuntimeSupportsGpuPlacementAll = IsAvailable(runtime, "runtime.gpu-placement.all");
        cfg.RuntimeSupportsGpuPlacementExact = IsAvailable(runtime, "runtime.gpu-placement.exact");
        cfg.RuntimeSupportsFit = IsAvailable(runtime, "runtime.fit");
        cfg.RuntimeSupportsFitTarget = IsAvailable(runtime, "runtime.fit.target");
        cfg.RuntimeSupportsFitMinimumContext = IsAvailable(runtime, "runtime.fit.minimum-context");
        var runtimeValidation = ValidateRuntimeOptions(cfg);
        if (runtimeValidation is not null)
        {
            ErrorMessage = runtimeValidation;
            ClearLog();
            SetStatus(ServerStatus.Error);
            Emit($"[hermaeus] ERROR: {ErrorMessage}");
            SetLaunchResult(ServerLaunchFailureKind.Configuration);
            return;
        }

        // r27 03-drafting-and-proof.md 3.3: a draft model that cannot verify
        // against this target is refused here, with the cause named, rather than
        // launching a doomed process. Same precedent as the port refusal above.
        var speculative = SpeculativeDecodingValidator.Validate(cfg);
        if (speculative.IsRefusal)
        {
            ErrorMessage = speculative.Message;
            ClearLog();
            SetStatus(ServerStatus.Error);
            Emit($"[hermaeus] ERROR: {ErrorMessage}");
            SetLaunchResult(ServerLaunchFailureKind.Configuration);
            return;
        }

        ErrorMessage = string.Empty;
        ClearLog();
        _stopRequested = false;
        SetStatus(ServerStatus.Starting);
        if (speculative.HasMessage)
            Emit($"[hermaeus] Warning: {speculative.Message}");

        try
        {
            cfg = NormalizeConfig(cfg);
            _process = BuildProcess(cfg);
            _process.OutputDataReceived += (_, e) => { if (e.Data != null) Emit(e.Data); };
            _process.ErrorDataReceived  += (_, e) => { if (e.Data != null) Emit(e.Data); };
            _process.Exited += OnProcessExited;

            if (!_process.Start())
                throw new InvalidOperationException($"Failed to start '{cfg.ExecutablePath}'");

            var evidenceRedactor = _redactor ?? new RedactionService();
            var processEvidence = new RuntimeLaunchProcessEvidence(
                _process.Id,
                _process.StartTime.ToUniversalTime(),
                cfg.ExecutablePath,
                _process.StartInfo.ArgumentList
                    .Select(evidenceRedactor.Redact)
                    .ToArray());

            if (OperatingSystem.IsWindows() && !_jobObject.TryAssign(_process))
                Emit("[hermaeus] Warning: could not attach process to the app's job object; it may survive an abnormal app exit.");

            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            Emit($"[hermaeus] Launched PID {_process.Id} - waiting for /health on port {cfg.Port}...");
            Emit($"[hermaeus] Model: {cfg.ModelPath}");

            // r11 4.4: restart previously replaced _monitorCts without disposing
            // the one from the prior start.
            _monitorCts?.Dispose();
            _monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await WaitForHealthAsync(cfg.Port, () => _process, _monitorCts.Token);

            var runtimeIdentity = await RuntimeIdentityFactory.CreateRuntimeIdentityAsync(cfg.ExecutablePath, runtime.VersionOrHelpText, ct);
            var props = await ReadPropsAsync(cfg.Port, ct);
            var evidence = processEvidence with
            {
                ExecutableSha256 = runtimeIdentity.ExecutableSha256,
                StartupEvidence = CaptureEffectiveRuntimeEvidence()
            };
            var effective = EffectiveLaunchObservationParser.Parse(cfg, runtimeIdentity, props, evidence,
                string.Join('\n', _logRing));
            SetStatus(ServerStatus.Running);
            Emit($"[hermaeus] Server ready on port {cfg.Port}.");
            SetLaunchResult(ServerLaunchFailureKind.None, effective);
        }
        catch (OperationCanceledException)
        {
            _stopRequested = true;
            KillProcess();
            Emit("[hermaeus] Start cancelled.");
            SetStatus(ServerStatus.Stopped);
            SetLaunchResult(ServerLaunchFailureKind.Cancelled);
        }
        catch (Exception ex)
        {
            KillProcess();
            ErrorMessage = BuildErrorMessage(ex);
            SetStatus(ServerStatus.Error);
            Emit($"[hermaeus] ERROR: {ex.Message}");
            SetLaunchResult(ClassifyFailure(ex, ErrorMessage));
        }
    }

    public void Stop()
    {
        // r14 4.4: multiple shutdown paths (window close, tray exit, dispose)
        // all call Stop; an already-stopped server logs nothing and fires no
        // status change, so the runtime log shows one Stopping/Stopped pair per
        // actual shutdown instead of three.
        if (Status == ServerStatus.Stopped && _process is null)
            return;

        _stopRequested = true;
        Emit("[hermaeus] Stopping...");
        KillProcess();
        ReleaseResourceAllocation();
        SetStatus(ServerStatus.Stopped);
    }

    /// <summary>
    /// Stops the managed process and waits for the operating system to reap it.
    /// Lab configuration changes use this boundary before starting another
    /// model so the previous process cannot still hold model memory while the
    /// next context is being created.
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (Status == ServerStatus.Stopped && _process is null)
            return;

        _stopRequested = true;
        Emit("[hermaeus] Stopping...");
        _monitorCts?.Cancel();
        var process = _process;
        try
        {
            if (process is { HasExited: false })
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                await process.WaitForExitAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The lifecycle coordinator owns the deadline. The kill was sent
            // before waiting, so make a second best-effort kill and surface
            // cancellation instead of leaving the bounded shutdown waiting on
            // an uncooperative child.
            KillProcess();
            throw;
        }
        finally
        {
            if (ReferenceEquals(_process, process))
                _process = null;
            process?.Dispose();
            ReleaseResourceAllocation();
            SetStatus(ServerStatus.Stopped);
        }
    }

    public string GetLog() => string.Join('\n', _logRing);

    public void ClearLog()
    {
        while (_logRing.TryDequeue(out _)) { }
    }

    public void RefreshStatus()
    {
        if (Status == ServerStatus.Error)
        {
            // Check if process is actually alive
            if (_process is not null && !_process.HasExited)
            {
                // Process is running despite error state, update status
                ErrorMessage = string.Empty;
                SetStatus(ServerStatus.Running);
            }
            else if (Status == ServerStatus.Error)
            {
                // Process is not running, move to stopped state
                SetStatus(ServerStatus.Stopped);
            }
        }
    }

    public void Dispose()
    {
        _stopRequested = true;
        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        KillProcess();
        ReleaseResourceAllocation();
    }

    public static Task<ServerTuneResult> AutoTuneAsync(
        ServerConfig cfg,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        IPortOwnerLookup? portOwnerLookup = null,
        GgufModelInfo? ggufInfo = null,
        HardwareProfile? hardware = null)
        => AutoTuneCoreAsync(
            cfg,
            progress,
            ct,
            portOwnerLookup,
            ggufInfo,
            hardware,
            static (probe, requestedLayers, report, token) =>
                TryProbeAsync(probe, requestedLayers, report, token));

    /// <summary>
    /// Runs the bounded tuner with a caller-owned probe operation. The desktop
    /// Services operation supplies the admission-backed probe; the static
    /// overload remains for pure compatibility tests and legacy callers that
    /// explicitly opt into direct process probing.
    /// </summary>
    internal static Task<ServerTuneResult> AutoTuneWithProbeAsync(
        ServerConfig cfg,
        IProgress<string>? progress,
        CancellationToken ct,
        IPortOwnerLookup? portOwnerLookup,
        GgufModelInfo? ggufInfo,
        HardwareProfile? hardware,
        Func<ServerConfig, int, IProgress<string>?, CancellationToken, Task<ProbeResult>> probeCandidate)
        => AutoTuneCoreAsync(cfg, progress, ct, portOwnerLookup, ggufInfo, hardware, probeCandidate);

    private static async Task<ServerTuneResult> AutoTuneCoreAsync(
        ServerConfig cfg,
        IProgress<string>? progress,
        CancellationToken ct,
        IPortOwnerLookup? portOwnerLookup,
        GgufModelInfo? ggufInfo,
        HardwareProfile? hardware,
        Func<ServerConfig, int, IProgress<string>?, CancellationToken, Task<ProbeResult>> probeCandidate)
    {
        ArgumentNullException.ThrowIfNull(probeCandidate);
        // NormalizeConfig already returns an isolated, fully populated copy.
        // Rebuilding a reduced config here silently dropped prompt threads,
        // KV precision, projector, adaptive bounds, speculative companions,
        // and runtime capability facts from every probe.
        var baseConfig = NormalizeConfig(cfg);

        // r11 1.5: probes started processes and waited for /health on
        // cfg.Port without the port preflight StartAsync performs. If
        // anything was already listening there (the orphan scenario r9 was
        // built around, or an unrelated service), every candidate "reached
        // /health" instantly against the wrong process, and auto-tune
        // reported the first candidate (999 layers) as working against a
        // foreign server's log.
        var lookup = portOwnerLookup ?? PortOwnerLookup.Default;
        if (lookup.IsPortListening(baseConfig.Port))
        {
            var owner = lookup.FindOwner(baseConfig.Port);
            var detail = owner is null
                ? $"Port {baseConfig.Port} is already in use."
                : $"Port {baseConfig.Port} is already in use by {owner.ProcessName} (PID {owner.Pid}).";
            throw new InvalidOperationException($"Cannot auto-tune: {detail} Stop that process or change this server's port first.");
        }

        var threads = ChooseThreadCount(baseConfig.Threads);

        // r17 01-gguf-context-and-tuning.md 1.5: when the configured context cannot fit,
        // tune it down to something that does instead of only shedding layers. At most one
        // extra probe (all layers, the suggested context) runs before the existing layer
        // descent; if it fails for any reason, fall through unchanged.
        var suggestedContext = ggufInfo is not null && hardware is { MaxGpuVramBytes: > 0 } && File.Exists(baseConfig.ModelPath)
            ? SuggestContextSize(
                ggufInfo,
                new FileInfo(baseConfig.ModelPath).Length,
                hardware.MaxGpuVramBytes,
                baseConfig.ContextSize,
                KvCacheMath.ResolveBytesPerElement(baseConfig.KvCacheTypeK, baseConfig.ExtraArgs, isKeyCache: true),
                KvCacheMath.ResolveBytesPerElement(baseConfig.KvCacheTypeV, baseConfig.ExtraArgs, isKeyCache: false),
                KvCacheMath.HasSwaFull(baseConfig.ExtraArgs))
            : null;

        if (suggestedContext is int tunedContext)
        {
            progress?.Report($"[hermaeus] Auto-tune: configured context {baseConfig.ContextSize:N0} does not fit this GPU with this model; probing {tunedContext:N0} context with all layers first.");
            var contextProbe = BuildAutoTuneProbe(baseConfig, tunedContext, threads, GpuPlacementIntent.All());

            var contextResult = await probeCandidate(contextProbe, 999, progress, ct);
            if (contextResult.Success)
                return contextResult.TuneResult! with { TunedContextSize = tunedContext };

            progress?.Report($"[hermaeus] Auto-tune: {tunedContext:N0} context probe failed; falling back to layer descent at {baseConfig.ContextSize:N0} context.");
        }

        var candidates = BuildGpuLayerCandidates(baseConfig.GpuLayers);
        var failures = new List<string>();

        progress?.Report($"[hermaeus] Auto-tune: testing GPU layer candidates {string.Join(", ", candidates)} with {threads} thread(s).");

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var placement = GpuPlacementIntent.TryFromLegacy(candidate, out var candidatePlacement, out _)
                ? candidatePlacement
                : GpuPlacementIntent.Cpu();
            var probe = BuildAutoTuneProbe(baseConfig, baseConfig.ContextSize, threads, placement!);

            var result = await probeCandidate(probe, candidate, progress, ct);
            if (result.Success)
                return result.TuneResult!;

            failures.Add(result.Error);
        }

        throw new InvalidOperationException($"No llama.cpp auto-tune candidate started successfully.\n\n{string.Join("\n\n", failures)}");
    }

    private static ServerConfig BuildAutoTuneProbe(
        ServerConfig baseConfig,
        int contextSize,
        int threads,
        GpuPlacementIntent placement)
    {
        var probe = NormalizeConfig(baseConfig);
        probe.ContextSize = contextSize;
        probe.Threads = threads;
        probe.GpuPlacement = placement;
        probe.GpuLayers = placement.LegacyGpuLayers ?? baseConfig.GpuLayers;
        probe.AutoStart = false;
        return probe;
    }

    /// <summary>
    /// Reconstructs the exact launch shape that a managed auto-tune result will
    /// persist. A successful probe may have requested "all" or an optimistic
    /// layer count while the runtime reported a smaller effective count. The
    /// confirmation must probe that reported count explicitly so the saved
    /// profile is tied to a launchable configuration, including context and
    /// all unrelated normalized options.
    /// </summary>
    internal static ServerConfig BuildAutoTuneConfirmationProbe(
        ServerConfig successfulProbe,
        ServerTuneResult result)
    {
        ArgumentNullException.ThrowIfNull(successfulProbe);
        ArgumentNullException.ThrowIfNull(result);
        if (!GpuPlacementIntent.TryFromLegacy(result.GpuLayers, out var placement, out var error)
            || placement is null)
            throw new InvalidOperationException($"Auto-tune final validation could not represent the observed GPU placement: {error}");

        var confirmation = NormalizeConfig(successfulProbe);
        confirmation.Id = $"{successfulProbe.Id}-confirmation";
        confirmation.Name = $"{successfulProbe.Name} (auto-tune confirmation)";
        confirmation.ContextSize = result.ProbeContextSize ?? successfulProbe.ContextSize;
        confirmation.Threads = result.Threads;
        confirmation.GpuPlacement = placement;
        confirmation.GpuLayers = placement.LegacyGpuLayers ?? result.GpuLayers;
        confirmation.AutoStart = false;
        return confirmation;
    }
}
