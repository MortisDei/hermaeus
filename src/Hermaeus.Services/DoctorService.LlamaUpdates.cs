using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Rag.Storage;
using Hermaeus.Rag.Retrieval;
using Hermaeus.Voice;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Hermaeus.Services;

public sealed partial class DoctorService
{
    /// <summary>
    /// r28 doc 02 2.5: speculative decoding is on and the most recent Speed
    /// Check for the default model recorded zero drafted tokens, which means
    /// the last comparison was between two identical configurations.
    ///
    /// Deterministic: it compares a setting against a recorded number. It runs
    /// nothing, does not diagnose why, and proposes no fix. "Never measured"
    /// is reported as its own state and never as "measured and found dead".
    /// </summary>
    private async Task<DoctorCheck?> CheckDraftEngagementAdvisoryAsync(CancellationToken ct)
    {
        if (_benchmarkInsights is null)
            return null;

        var modelId = _settings.Settings.Llm.DefaultModel;
        var server = _settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode && s.Speculative is { Types.Count: > 0 });
        if (server is null || string.IsNullOrWhiteSpace(modelId))
            return null;

        BenchmarkRun? latest;
        try
        {
            latest = await _benchmarkInsights.GetLatestSpeedCheckRunAsync(modelId, ct);
        }
        catch
        {
            // Benchmark storage being unreadable is not this check's business
            // to report; the storage checks already cover that.
            return null;
        }

        var finding = DraftEngagementAdvisory.Evaluate(server.Speculative, latest);
        var types = string.Join(", ", server.Speculative!.Types);

        return finding.State switch
        {
            DraftEngagementState.ConfiguredButNeverEngaged => BuildCheck(
                $"draft-engagement-{server.Id}",
                $"{server.Name} drafting engagement",
                DoctorCheckStatus.Warning,
                "Drafting is configured but did not engage on the last measured run",
                $"{server.Name} is set to {types}, and the most recent Speed Check for {modelId} recorded 0 drafted tokens. "
                    + "That run compared the setting against itself.",
                "Open Services",
                true,
                $"Speculative types: {types}; last Speed Check drafted tokens: 0",
                "Runtime"),

            DraftEngagementState.ConfiguredButNotReported => BuildCheck(
                $"draft-engagement-{server.Id}",
                $"{server.Name} drafting engagement",
                DoctorCheckStatus.Warning,
                "The last Speed Check ran against a server that was not drafting",
                $"{server.Name} is set to {types}, and the most recent Speed Check for {modelId} came back with no draft counters at all. "
                    + "llama-server reports them whenever speculative decoding is active, so the server that answered was started without it. "
                    + "Changing this setting does not restart a running server; restart it from Services and run the check again.",
                "Open Services",
                true,
                $"Speculative types: {types}; last Speed Check draft counters: (none reported)",
                "Runtime"),

            DraftEngagementState.NeverMeasured => BuildCheck(
                $"draft-engagement-{server.Id}",
                $"{server.Name} drafting engagement",
                DoctorCheckStatus.Info,
                "Drafting has not been measured on this model",
                $"{server.Name} is set to {types}, and {modelId} has no Speed Check run that reported draft counters. "
                    + "Whether drafting engages here is unmeasured rather than known.",
                "Open Benchmarks",
                false,
                $"Speculative types: {types}; last Speed Check drafted tokens: (none recorded)",
                "Runtime"),

            _ => null
        };
    }

    private async Task<DoctorCheck> CheckOllamaAsync(CancellationToken ct)
    {
        var profiles = _runtimes.Profiles.Where(p => p.Enabled && p.Kind == RuntimeKind.Ollama).ToList();
        if (profiles.Count == 0)
        {
            return BuildCheck(
                "ollama",
                "Ollama reachable",
                DoctorCheckStatus.Info,
                "Ollama not enabled",
                "Enable an Ollama runtime profile to check connectivity.",
                "Open Services",
                true,
                "No enabled Ollama profiles.",
                "Runtime");
        }

        foreach (var profile in profiles)
        {
            var health = await _runtimes.CheckHealthAsync(profile, ct);
            if (health.IsHealthy)
            {
                return BuildCheck(
                    "ollama",
                    "Ollama reachable",
                    DoctorCheckStatus.Ready,
                    "Ollama is reachable",
                    health.Message,
                    "Open Services",
                    true,
                    health.Message,
                    "Runtime");
            }
        }

        var first = profiles[0];
        return BuildCheck(
            "ollama",
            "Ollama reachable",
            DoctorCheckStatus.Warning,
            "Ollama is not reachable",
            $"Last check failed for {first.Name}.",
            "Open Services",
            true,
            first.BaseUrl,
            "Runtime");
    }

    public Task<bool> InstallLlamaServerUpdateAsync(CancellationToken ct = default)
        => InstallLlamaServerUpdateAsync(null, ct);

    public async Task<bool> InstallLlamaServerUpdateAsync(IProgress<string>? progress, CancellationToken ct = default)
        => (await InstallLlamaServerUpdateDetailedAsync(progress, ct)).Success;

    /// <summary>
    /// Installs the latest llama.cpp build, honouring the configured runtime
    /// variant and recording the selected backend separately, verifying the new binary
    /// actually launches without silently changing backend. Returns the
    /// details the update flow needs to offer a prune of superseded versions
    /// (r14 3.2) and a restart-to-apply (r14 3.3).
    /// </summary>
    public async Task<LlamaUpdateOutcome> InstallLlamaServerUpdateDetailedAsync(IProgress<string>? progress, CancellationToken ct = default)
    {
        var installPath = ResolveLlamaServerInstallDirectory();
        var previousPath = ResolveExecutable(
            (_settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode)
                ?? _settings.Settings.ManagedServers.FirstOrDefault())?.ExecutablePath ?? string.Empty);

        var profile = await _systemInfo.GetHardwareProfileAsync(ct);
        var configuredVariant = _settings.Settings.DataManagement.LlamaRuntimeVariant;
        var resolvedVariant = LlamaServerSetupService.ResolveUpdateVariant(
            configuredVariant,
            _settings.Settings.DataManagement.InstalledLlamaRuntimeVariant,
            profile);

        var result = await _llamaSetup.InstallLatestAsync(
            installPath,
            resolvedVariant,
            progress,
            ct,
            allowAutoAcceleratedFallback: configuredVariant == LlamaRuntimeVariant.Auto);
        var installedVariant = result.SelectedVariant ?? resolvedVariant;
        if (result.Success && !string.IsNullOrWhiteSpace(result.UpdatedPath) && installedVariant != LlamaRuntimeVariant.Cpu)
        {
            // A GPU build that cannot execute (missing driver/DLL) is not safe
            // to replace with CPU: that would report success while materially
            // changing the selected backend. Leave the new path unconfigured
            // and require an explicit backend choice instead.
            var probe = await ReadLlamaServerVersionAsync(result.UpdatedPath, ct);
            var expectedBuild = TryParseLlamaBuild(result.VerifiedReleaseTag);
            var identityVerified = IsLlamaUpdateIdentityVerified(
                probe.BuildNumber,
                expectedBuild,
                IsVerifiedLlamaArtifact(result, expectedBuild));
            if (ShouldRejectGpuRuntime(installedVariant, probe.Started, probe.ExitCode, identityVerified))
            {
                var probeEvidence = FormatProbeEvidence(result.UpdatedPath, "--version", probe);
                result = result with
                {
                    Success = false,
                    Log = $"llama.cpp {LlamaServerSetupService.VariantLabel(installedVariant)} build was downloaded, but {DescribeLlamaProbeFailure(probe)}. "
                    + "The update was refused so a working GPU backend cannot be silently replaced with CPU. "
                    + "Check the backend's driver/runtime requirements or explicitly choose CPU."
                    + Environment.NewLine + "Probe diagnostics:" + Environment.NewLine + probeEvidence
                };
            }
        }

        if (!result.Success || string.IsNullOrWhiteSpace(result.UpdatedPath))
        {
            progress?.Report(SummarizeProgress(result.Log));
            _runtimeLogs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Error,
                RuntimeLogCategory.Service,
                $"llama.cpp update failed: {result.Log}"));
            return LlamaUpdateOutcome.Failed(result.Log);
        }

        foreach (var server in _settings.Settings.ManagedServers)
            server.ExecutablePath = result.UpdatedPath;
        _settings.Settings.DataManagement.InstalledLlamaRuntimeVariant = installedVariant;

        await _settings.SaveAsync();
        progress?.Report(result.Log);
        _runtimeLogs?.Add(new RuntimeLogEntry(
            DateTime.UtcNow,
            RuntimeLogLevel.Info,
            RuntimeLogCategory.Service,
            $"llama.cpp updated successfully: {result.UpdatedPath} (running servers keep the old build until restarted)."));

        var prunable = LlamaServerSetupService.SelectPrunableVersionDirectories(installPath, result.UpdatedPath, previousPath);
        return LlamaUpdateOutcome.Ok(result.UpdatedPath, installPath, prunable);
    }

    /// <summary>
    /// A non-CPU variant is refused unless its executable starts and exits
    /// zero, then identity is established either by recognizable version text
    /// or by the separately verified release-tag and SHA256 artifact evidence.
    /// A successful process launch with neither evidence remains unsafe to
    /// install over a working GPU backend.
    /// </summary>
    public static bool ShouldRejectGpuRuntime(LlamaRuntimeVariant installedVariant, bool versionProbeSucceeded)
        => ShouldRejectGpuRuntime(installedVariant, probeStarted: true, exitCode: 0, versionProbeSucceeded);

    public static bool ShouldRejectGpuRuntime(
        LlamaRuntimeVariant installedVariant,
        bool probeStarted,
        int? exitCode,
        bool versionProbeSucceeded)
        => installedVariant != LlamaRuntimeVariant.Cpu
            && ClassifyLlamaProbe(probeStarted, exitCode, versionProbeSucceeded) != LlamaProbeFailureKind.None;

    internal static bool IsLlamaUpdateIdentityVerified(
        int? reportedBuild,
        int? expectedBuild,
        bool verifiedArtifact)
    {
        if (expectedBuild is not null && reportedBuild is not null && reportedBuild != expectedBuild)
            return false;

        return reportedBuild is not null || verifiedArtifact;
    }

    private static bool IsVerifiedLlamaArtifact(LocalAiSetupResult result, int? expectedBuild)
    {
        var sha256 = result.VerifiedArtifactSha256;
        return expectedBuild is not null
            && sha256 is { Length: 64 }
            && sha256.All(Uri.IsHexDigit);
    }

    public long PruneLlamaServerVersions(IReadOnlyList<string> versionDirectories)
    {
        var installRoot = ResolveLlamaServerInstallDirectory();
        var protectedExecutables = _settings.Settings.ManagedServers
            .Select(server => ResolveExecutable(server.ExecutablePath))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        var reclaimed = LlamaServerSetupService.PruneVersionDirectories(
            installRoot, versionDirectories, protectedExecutables);
        if (reclaimed > 0)
            _runtimeLogs?.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                RuntimeLogLevel.Info,
                RuntimeLogCategory.Service,
                $"Pruned superseded llama.cpp version directories, reclaimed {SystemInfoService.FormatBytes(reclaimed)}."));
        return reclaimed;
    }

    private string ResolveLlamaServerInstallDirectory()
    {
        var server = _settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode)
            ?? _settings.Settings.ManagedServers.FirstOrDefault();
        var executable = ResolveExecutable(server?.ExecutablePath ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(executable) && Path.IsPathFullyQualified(executable))
        {
            // r14 3.1: resolve the install root, not the current binary's own
            // (already versioned) directory, so updates never nest one tag deeper.
            var dir = Path.GetDirectoryName(executable);
            return string.IsNullOrEmpty(dir) ? executable : LlamaServerSetupService.ResolveInstallRoot(dir);
        }

        var root = _settings.Settings.DataManagement.LocalAiAssetsRoot.Trim();
        if (string.IsNullOrWhiteSpace(root))
            root = SettingsService.ResolveDataRoot(_settings.Settings);
        return _llamaSetup.GetDefaultInstallPath(root);
    }

    private string ResolveManagedLlamaExecutable(string configuredPath)
    {
        var configured = ResolveExecutable(configuredPath);
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        return LlamaServerSetupService.ResolveInstalledExecutable(ResolveLlamaServerInstallDirectory())
            ?? string.Empty;
    }

    private static string ResolveExecutable(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return string.Empty;

        // Same resolver ServerProcessManager uses to launch (r11 1.3): a
        // directory, bare-name, or PATH answer here must agree with whether
        // the server can actually start.
        var resolution = ProcessManagement.ExecutableResolver.Resolve(executablePath.Trim(), "llama-server");
        return resolution.Success ? resolution.Path! : string.Empty;
    }

    private static async Task<LlamaVersionInfo> ReadLlamaServerVersionAsync(string executablePath, CancellationToken ct)
    {
        var result = await RunVersionCommandAsync(executablePath, ["--version"], LlamaProbeTimeout, ct);

        var build = TryParseLlamaBuild(result.Output);
        var label = build is int value ? $"b{value}" : "unknown build";
        return new LlamaVersionInfo(
            label,
            build,
            result.Output.Trim(),
            result.Started,
            result.ExitCode,
            result.Stdout,
            result.Stderr,
            result.Error,
            ClassifyLlamaProbe(result.Started, result.ExitCode, build is not null),
            result.ElapsedMilliseconds);
    }

    internal static async Task<LlamaCommandResult> RunVersionCommandAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeoutBudget,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;
        var started = false;
        try
        {
            if (!process.Start())
                return new LlamaCommandResult(false, null, string.Empty, string.Empty, "The operating system refused to start the executable.", elapsed.ElapsedMilliseconds);
            started = true;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutBudget);
            stdoutTask = ReadBoundedAsync(process.StandardOutput, timeout.Token);
            stderrTask = ReadBoundedAsync(process.StandardError, timeout.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
            await process.WaitForExitAsync(timeout.Token);
            return new LlamaCommandResult(true, process.ExitCode, stdoutTask.Result, stderrTask.Result, string.Empty, elapsed.ElapsedMilliseconds);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            var cleanupError = await StopVersionProbeAsync(process, stdoutTask, stderrTask);
            if (cleanupError.Length > 0)
                throw new OperationCanceledException($"The executable probe was cancelled. {cleanupError}", ex, ct);
            throw;
        }
        catch (OperationCanceledException)
        {
            var cleanupError = await StopVersionProbeAsync(process, stdoutTask, stderrTask);
            return new LlamaCommandResult(true, null, string.Empty, string.Empty,
                $"The executable probe timed out after {elapsed.ElapsedMilliseconds} ms (budget {timeoutBudget.TotalSeconds:0.###} seconds). {cleanupError}".TrimEnd(),
                elapsed.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            var cleanupError = started ? await StopVersionProbeAsync(process, stdoutTask, stderrTask) : string.Empty;
            return new LlamaCommandResult(false, null, string.Empty, string.Empty,
                $"{ex.Message} {cleanupError}".TrimEnd(), elapsed.ElapsedMilliseconds);
        }
    }

    private static async Task<string> StopVersionProbeAsync(Process process, Task? stdout, Task? stderr)
    {
        var errors = new List<string>();
        try
        {
            // Tree termination is best effort. Root exit does not establish
            // that escaped or inaccessible descendants have been stopped.
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            errors.Add($"Probe termination failed: {ex.Message}");
        }

        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await process.WaitForExitAsync(cleanup.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            errors.Add($"Probe root exit could not be confirmed: {ex.Message}");
        }

        var readers = new[] { stdout, stderr }.OfType<Task>().ToArray();
        var joined = Task.WhenAll(readers);
        try { await joined.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) when (joined.IsCanceled) { }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            errors.Add($"Probe output cleanup could not be confirmed: {ex.Message}");
            // Observe a later read failure if an OS pipe does not settle in
            // the cleanup budget. Process disposal closes our pipe handles.
            _ = joined.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return string.Join(" ", errors);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var buffer = new char[2048];
        var output = new System.Text.StringBuilder();
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            var remaining = MaxProbeOutputCharacters - output.Length;
            if (remaining > 0)
                output.Append(buffer, 0, Math.Min(read, remaining));
            if (!truncated && read > remaining)
            {
                truncated = true;
                output.Append(" [truncated]");
            }
        }

        return output.ToString();
    }

    internal static LlamaProbeFailureKind ClassifyLlamaProbe(
        bool probeStarted,
        int? exitCode,
        bool buildIdentityVerified)
    {
        if (!probeStarted)
            return LlamaProbeFailureKind.CouldNotStart;
        if (exitCode is null)
            return LlamaProbeFailureKind.TimedOut;
        if (exitCode != 0)
            return LlamaProbeFailureKind.NonZeroExit;
        return buildIdentityVerified ? LlamaProbeFailureKind.None : LlamaProbeFailureKind.IdentityUnverified;
    }

    private static string DescribeLlamaProbeFailure(LlamaVersionInfo probe) => probe.FailureKind switch
    {
        LlamaProbeFailureKind.CouldNotStart => "the executable could not be started",
        LlamaProbeFailureKind.TimedOut => $"the executable started but the probe timed out after {probe.ElapsedMilliseconds} ms",
        LlamaProbeFailureKind.NonZeroExit => $"the executable started but exited with code {probe.ExitCode}",
        LlamaProbeFailureKind.IdentityUnverified => "the executable started and returned exit code 0, but no recognizable llama.cpp build identifier was found",
        _ => "the executable probe completed successfully"
    };

    private static string FormatProbeEvidence(string executable, string arguments, LlamaVersionInfo probe) => string.Join(
        Environment.NewLine,
        $"Executable: {executable}",
        $"Arguments: {arguments}",
        $"Started: {probe.Started}",
        $"Exit code: {probe.ExitCode?.ToString() ?? "unknown"}",
        $"Validation: {probe.FailureKind}",
        $"Elapsed: {probe.ElapsedMilliseconds} ms",
        $"Stdout: {(string.IsNullOrWhiteSpace(probe.Stdout) ? "<empty>" : probe.Stdout)}",
        $"Stderr: {(string.IsNullOrWhiteSpace(probe.Stderr) ? "<empty>" : probe.Stderr)}",
        $"Error: {(string.IsNullOrWhiteSpace(probe.Error) ? "<none>" : probe.Error)}");

    private static string SummarizeProgress(string log)
    {
        const string marker = "Probe diagnostics:";
        var markerIndex = log.IndexOf(marker, StringComparison.Ordinal);
        return markerIndex >= 0 ? log[..markerIndex].Trim() : log;
    }

    internal static LlamaVersionComparison CompareLlamaBuilds(int installedBuild, int? latestBuild) =>
        latestBuild is null
            ? LlamaVersionComparison.Incomparable
            : installedBuild < latestBuild.Value
                ? LlamaVersionComparison.Outdated
                : LlamaVersionComparison.Current;

    private Task<LlamaReleaseLookup> TryGetLatestLlamaReleaseAsync(CancellationToken ct)
    {
        var shared = LlamaServerSetupService.LastSuccessfulRelease;
        if (shared is { } cached)
        {
            return Task.FromResult(new LlamaReleaseLookup(new(
                cached.Download.TagName,
                TryParseLlamaBuild(cached.Download.TagName),
                cached.Download.PublishedAt ?? cached.CachedAt,
                cached.CachedAt,
                true), string.Empty));
        }

        return GetCachedGitHubReleaseAsync("llama.cpp-latest-compatible-release", token => FetchLatestLlamaReleaseAsync(_llamaSetup, token), ct);
    }
}
