using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;

namespace Hermaeus.Services.ProcessManagement;

public sealed partial class ServerProcessManager
{
    private static void CanonicalizeCoreExtraArguments(
        ServerConfig cfg,
        GpuPlacementIntent placement,
        List<string> extraArgs)
    {
        for (var index = extraArgs.Count - 1; index >= 0; index--)
        {
            var token = extraArgs[index];
            var equals = token.IndexOf('=');
            var option = equals > 0 ? token[..equals] : token;
            var key = option.ToLowerInvariant() switch
            {
                "-c" or "--ctx-size" or "--context-size" => "context",
                "--n-gpu-layers" or "--gpu-layers" or "-ngl" => "placement",
                "--fit" => "fit",
                "--fit-target" => "fit-target",
                "--fit-ctx" => "fit-minimum-context",
                "--threads" => "threads",
                "--parallel" => "slots",
                "--port" => "port",
                "--host" => "host",
                _ => string.Empty
            };
            if (key.Length == 0)
                continue;

            var expected = key switch
            {
                "context" => cfg.ContextSize.ToString(CultureInfo.InvariantCulture),
                "threads" when cfg.Threads > 0 => cfg.Threads.ToString(CultureInfo.InvariantCulture),
                "slots" => Math.Max(1, cfg.Slots).ToString(CultureInfo.InvariantCulture),
                "port" => cfg.Port.ToString(CultureInfo.InvariantCulture),
                "host" => "127.0.0.1",
                "fit" => placement.Kind == GpuPlacementKind.Auto ? "on" : "off",
                "fit-target" when cfg.RuntimeSupportsFitTarget && cfg.RuntimeFitTargetBytes is > 0 => cfg.RuntimeFitTargetBytes.Value.ToString(CultureInfo.InvariantCulture),
                "fit-minimum-context" when cfg.RuntimeSupportsFitMinimumContext && cfg.RuntimeFitMinimumContext is > 0 => cfg.RuntimeFitMinimumContext.Value.ToString(CultureInfo.InvariantCulture),
                "placement" => PlacementArgumentValue(placement),
                _ => null
            };
            if (expected is null)
                throw new InvalidOperationException($"ExtraArgs cannot override typed launch option '{option}'. Configure the typed field instead.");

            var value = equals > 0 ? token[(equals + 1)..] : index + 1 < extraArgs.Count ? extraArgs[index + 1] : null;
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("-", StringComparison.Ordinal))
                throw new InvalidOperationException($"ExtraArgs option '{option}' requires a value agreeing with the typed launch configuration.");

            var agrees = key == "placement"
                ? PlacementValuesAgree(value, placement)
                : string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
            if (!agrees)
                throw new InvalidOperationException($"ExtraArgs option '{option}' conflicts with the typed launch configuration (expected '{expected}', got '{value}').");

            extraArgs.RemoveAt(index);
            if (equals < 0)
                extraArgs.RemoveAt(index);
        }
    }

    private static string PlacementArgumentValue(GpuPlacementIntent placement) => placement.Kind switch
    {
        GpuPlacementKind.Cpu => "0",
        GpuPlacementKind.Auto => "auto",
        GpuPlacementKind.All => "all",
        GpuPlacementKind.Exact => placement.ExactLayerCount!.Value.ToString(CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException("Unknown GPU placement kind.")
    };

    private static bool PlacementValuesAgree(string value, GpuPlacementIntent placement) =>
        placement.Kind == GpuPlacementKind.All
            ? string.Equals(value, "all", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "999", StringComparison.OrdinalIgnoreCase)
            : string.Equals(value, PlacementArgumentValue(placement), StringComparison.OrdinalIgnoreCase);

    private static void RemoveProjectorArguments(List<string> args)
    {
        for (var i = args.Count - 1; i >= 0; i--)
        {
            var argument = args[i];
            if (argument.StartsWith("--mmproj=", StringComparison.OrdinalIgnoreCase))
            {
                args.RemoveAt(i);
                continue;
            }

            if (!string.Equals(argument, "--mmproj", StringComparison.OrdinalIgnoreCase))
                continue;

            args.RemoveAt(i);
            if (i < args.Count && !args[i].StartsWith("-", StringComparison.Ordinal))
                args.RemoveAt(i);
        }
    }

    private static string EffectiveKvCacheType(ServerConfig cfg) =>
        !string.IsNullOrWhiteSpace(cfg.KvCacheType) && !string.Equals(cfg.KvCacheType, "f16", StringComparison.OrdinalIgnoreCase)
            ? cfg.KvCacheType
            : !string.IsNullOrWhiteSpace(cfg.KvCacheTypeK) && !string.Equals(cfg.KvCacheTypeK, "f16", StringComparison.OrdinalIgnoreCase)
                ? cfg.KvCacheTypeK
                : "f16";

    private static ServerConfig NormalizeConfig(ServerConfig cfg)
    {
        if (cfg.Port < 1 || cfg.Port > 65535)
            throw new ArgumentOutOfRangeException(nameof(cfg.Port), cfg.Port, "Port must be between 1 and 65535");

        // r11 4.5: resolution results are launch-time values, not
        // configuration edits. Mutating the caller's ServerConfig in place
        // (typically the settings object itself) silently rewrote a
        // directory or bare-name configuration to a concrete resolved path
        // in memory, which the next unrelated SaveAsync then persisted.
        // Returning a copy keeps the caller's instance byte-identical.
        return new ServerConfig
        {
            Id             = cfg.Id,
            Name           = cfg.Name,
            ExecutablePath = ResolveExecutable(cfg.ExecutablePath),
            ModelPath      = ResolveModel(cfg.ModelPath),
            Port           = cfg.Port,
            ContextSize    = cfg.ContextSize,
            GpuLayers      = cfg.GpuLayers,
            GpuPlacement   = cfg.GpuPlacement,
            EnableRuntimePropertiesEndpoint = cfg.EnableRuntimePropertiesEndpoint,
            Threads        = cfg.Threads,
            PromptThreads  = cfg.PromptThreads,
            Slots          = cfg.Slots,
            EmbeddingsMode = cfg.EmbeddingsMode,
            AutoStart      = cfg.AutoStart,
            ExtraArgs      = cfg.ExtraArgs,
            AdaptiveEnvelope = cfg.AdaptiveEnvelope?.Clone() ?? new AdaptiveInferenceEnvelope(),
            MmprojPath = cfg.MmprojPath,
            UseProjector = cfg.UseProjector,
            KvCacheType = cfg.KvCacheType,
            KvCacheTypeK = cfg.KvCacheTypeK,
            KvCacheTypeV = cfg.KvCacheTypeV,
            PreserveReasoning = cfg.PreserveReasoning,
            ReasoningPreserveSupported = cfg.ReasoningPreserveSupported,
            FlashAttention = cfg.FlashAttention,
            ContextShift = cfg.ContextShift,
            MemoryLock = cfg.MemoryLock,
            NoMemoryMap = cfg.NoMemoryMap,
            CpuMoeLayers = cfg.CpuMoeLayers,
            NgramSpeculative = cfg.NgramSpeculative,
            Speculative = new SpeculativeDecodingConfig
            {
                Types = cfg.Speculative?.Types.ToList() ?? [],
                DraftModelPath = cfg.Speculative?.DraftModelPath ?? string.Empty,
                DraftGpuLayers = cfg.Speculative?.DraftGpuLayers,
                NMax = cfg.Speculative?.NMax,
                NMin = cfg.Speculative?.NMin,
                PMin = cfg.Speculative?.PMin
            },
            RuntimeHelpProbed = cfg.RuntimeHelpProbed,
            RuntimeSpeculativeTypes = cfg.RuntimeSpeculativeTypes,
            RuntimeSupportsPromptThreads = cfg.RuntimeSupportsPromptThreads,
            RuntimeSupportsLoadMode = cfg.RuntimeSupportsLoadMode,
            RuntimeSupportsCorsOrigins = cfg.RuntimeSupportsCorsOrigins,
            RuntimeSupportsGpuPlacementCpu = cfg.RuntimeSupportsGpuPlacementCpu,
            RuntimeSupportsGpuPlacementAuto = cfg.RuntimeSupportsGpuPlacementAuto,
            RuntimeSupportsGpuPlacementAll = cfg.RuntimeSupportsGpuPlacementAll,
            RuntimeSupportsGpuPlacementExact = cfg.RuntimeSupportsGpuPlacementExact,
            RuntimeSupportsFit = cfg.RuntimeSupportsFit,
            RuntimeSupportsFitTarget = cfg.RuntimeSupportsFitTarget,
            RuntimeSupportsFitMinimumContext = cfg.RuntimeSupportsFitMinimumContext,
            RuntimeFitTargetBytes = cfg.RuntimeFitTargetBytes,
            RuntimeFitMinimumContext = cfg.RuntimeFitMinimumContext
        };
    }

    private static string? ValidateRuntimeOptions(ServerConfig cfg)
    {
        if (!cfg.TryGetGpuPlacement(out var placement, out var placementError))
            return $"GPU placement needs repair before launch: {placementError}";

        var placementSupported = placement!.Kind switch
        {
            GpuPlacementKind.Cpu => cfg.RuntimeSupportsGpuPlacementCpu,
            GpuPlacementKind.Auto => cfg.RuntimeSupportsGpuPlacementAuto && cfg.RuntimeSupportsFit,
            GpuPlacementKind.All => cfg.RuntimeSupportsGpuPlacementAll,
            GpuPlacementKind.Exact => cfg.RuntimeSupportsGpuPlacementExact,
            _ => false
        };
        if (!placementSupported)
            return $"The selected llama-server has no proven capability for GPU placement '{placement.CanonicalValue}'. Select a runtime that advertises the requested placement and fit semantics.";

        if (cfg.PromptThreads > 0 && !cfg.RuntimeSupportsPromptThreads)
            return "This llama-server does not advertise --threads-batch. Remove Prompt processing threads or select a runtime that supports it.";

        var types = cfg.Speculative?.Types
            .Where(type => !string.IsNullOrWhiteSpace(type))
            .Select(type => type.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];
        if (types.Length == 0)
            return null;

        if (!cfg.RuntimeHelpProbed)
            return "Could not read the selected llama-server help, so Hermaeus will not launch speculative decoding without runtime proof.";

        var supported = new HashSet<string>(cfg.RuntimeSpeculativeTypes, StringComparer.OrdinalIgnoreCase);
        var unsupported = types.Where(type => !supported.Contains(type)).ToArray();
        return unsupported.Length == 0
            ? null
            : $"The selected llama-server does not advertise speculative type(s): {string.Join(", ", unsupported)}. Remove them or select a runtime that supports them.";
    }

    private static bool IsAvailable(LlamaRuntimeCapabilityFacts facts, string capabilityId) =>
        facts.LaunchCapabilities is not null
        && facts.LaunchCapabilities.TryGetValue(capabilityId, out var evidence)
        && evidence.State == CapabilityState.Available;

    private static string ResolveExecutable(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new InvalidOperationException("Set the llama-server executable path first.");

        var trimmed = executablePath.Trim();
        var resolution = ExecutableResolver.Resolve(trimmed, "llama-server");
        if (resolution.Success) return resolution.Path!;

        throw resolution.Failure switch
        {
            ExecutableResolutionFailure.Ambiguous => new InvalidOperationException($"More than one llama-server executable was found inside '{trimmed}'. Select the exact file."),
            ExecutableResolutionFailure.NoneInDirectory => new FileNotFoundException($"No llama-server executable was found inside '{trimmed}'."),
            ExecutableResolutionFailure.NotOnPath => new FileNotFoundException($"'{trimmed}' was not found on PATH. Select the full llama-server executable."),
            _ => new FileNotFoundException($"The llama-server executable does not exist: '{trimmed}'.")
        };
    }

    private static string ResolveModel(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            throw new InvalidOperationException("Select a .gguf model file before starting the server.");

        var trimmed = modelPath.Trim();
        if (Directory.Exists(trimmed))
        {
            var models = Directory.EnumerateFiles(trimmed, "*.gguf", SearchOption.AllDirectories)
                .Order(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToArray();

            return models.Length switch
            {
                1 => models[0],
                0 => throw new FileNotFoundException($"No .gguf model files were found inside '{trimmed}'."),
                _ => throw new InvalidOperationException(
                    $"More than one .gguf model was found inside '{trimmed}'. Select the exact model file, for example '{models[0]}'.")
            };
        }

        if (File.Exists(trimmed)) return trimmed;

        throw new FileNotFoundException($"The model file does not exist: '{trimmed}'.");
    }

    private static string GetWorkingDirectory(string executablePath)
    {
        if (Path.IsPathFullyQualified(executablePath) || LooksLikePath(executablePath))
            return Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory;

        return Environment.CurrentDirectory;
    }

    private static bool LooksLikePath(string value) =>
        value.Contains(Path.DirectorySeparatorChar) ||
        value.Contains(Path.AltDirectorySeparatorChar);

    // ── Health poll ───────────────────────────────────────────────────────────

    private static async Task WaitForHealthAsync(
        int port,
        Func<Process?> getProcess,
        CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var url      = $"http://127.0.0.1:{port}/health";
        var deadline = DateTime.UtcNow.AddMinutes(5);

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var process = getProcess();
            if (process is { HasExited: true })
                throw new InvalidOperationException($"llama-server exited before it became ready. Exit code: {process.ExitCode}.");

            // r29 doc 04 4.4: both the probe and the poll interval are raced
            // against process exit. Before this, a server that died on launch
            // was still diagnosed only after the in-flight probe ran out the
            // HttpClient's 2 s timeout (which is what happens when something
            // else holds the port open but never answers) and then the 600 ms
            // interval elapsed on top. The app already had the answer and sat
            // on it, and the user waited seconds to be told the launch failed.
            using var iterationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                var exited  = WhenProcessExitsAsync(process, iterationCts.Token);
                var request = http.GetAsync(url, iterationCts.Token);
                ObserveFault(request);

                if (await Task.WhenAny(request, exited) != request)
                    continue;   // the process is gone; the top of the loop reports it

                try
                {
                    using var r = await request;
                    if (r.IsSuccessStatusCode) return;
                }
                // The HttpClient's own 2 s timeout throws OperationCanceledException too, indistinguishable
                // from a real cancellation by type alone; only a genuinely cancelled ct should escape this
                // retry loop (r9 02-server-lifecycle.md 2.4: an HTTP timeout must not masquerade as a
                // user-initiated cancel and overwrite an already-diagnosed Error state with a silent Stopped).
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { }

                await Task.WhenAny(Task.Delay(600, iterationCts.Token), exited);
            }
            finally
            {
                // Abandons whichever of the probe, the exit watch and the poll
                // delay is still outstanding, so nothing survives the iteration.
                iterationCts.Cancel();
            }
        }
        throw new TimeoutException($"llama-server on port {port} did not respond within 5 minutes");
    }

    private static async Task<string?> ReadPropsAsync(int port, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(750) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(750));
        try
        {
            using var response = await http.GetAsync(
                $"http://127.0.0.1:{port}/props",
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            const int maxBytes = 128 * 1024;
            var buffer = new byte[maxBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token);
                if (read == 0)
                    break;
                total += read;
            }

            return total > maxBytes ? null : Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Completes when the process exits, or never for a null process.</summary>
    private static Task WhenProcessExitsAsync(Process? process, CancellationToken ct)
    {
        var task = process is null
            ? Task.Delay(Timeout.Infinite, ct)
            : process.WaitForExitAsync(ct);
        // Abandoned at the end of every poll iteration; observe the resulting
        // cancellation so it is not an unobserved task exception.
        ObserveFault(task);
        return task;
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void OnProcessExited(object? sender, EventArgs e)
    {
        // r11 4.4: reads via the sender captured at event-raise time, not the
        // _process field, which KillProcess() may be disposing concurrently
        // on another thread (process-crash class); ExitCode access on an
        // already-disposed Process is swallowed rather than left to throw
        // ObjectDisposedException on a threadpool thread.
        if (sender is Process exited && !ReferenceEquals(_process, exited))
            return;

        var code = TryGetExitCode(sender as Process);
        Emit($"[hermaeus] Process exited with code {code}.");
        if (_stopRequested)
        {
            ReleaseResourceAllocation();
            SetStatus(ServerStatus.Stopped);
            return;
        }
        if (Status == ServerStatus.Running)
        {
            ReleaseResourceAllocation();
            SetStatus(GetProcessExitStatus(stopRequested: false, code));
        }
        else if (Status == ServerStatus.Starting)
        {
            // The health-wait loop would eventually notice HasExited on its
            // next poll, but reacting to the exit event directly (r9
            // 02-server-lifecycle.md 2.4) reports the failure immediately
            // instead of leaving Starting stuck for up to one poll interval.
            ErrorMessage = BuildErrorMessage(
                new InvalidOperationException($"llama-server exited before it became ready. Exit code: {code}."));
            ReleaseResourceAllocation();
            SetStatus(ServerStatus.Error);
        }
    }

    private void KillProcess()
    {
        try
        {
            if (_process is { HasExited: false })
                _process.Kill(entireProcessTree: true);
        }
        catch { }
        _process?.Dispose();
        _process = null;
    }

    private void ReleaseResourceAllocation()
    {
        var allocationId = Interlocked.Exchange(ref _resourceAllocationId, null);
        if (allocationId is not null)
            _resourceCoordinator?.ReleaseAllocation(allocationId);
    }

    private static int TryGetExitCode(Process? process)
    {
        if (process is null) return -1;
        try { return process.ExitCode; }
        catch (ObjectDisposedException) { return -1; }
        catch (InvalidOperationException) { return -1; }
    }

    public static ServerStatus GetProcessExitStatus(bool stopRequested, int code) =>
        stopRequested || code == 0 ? ServerStatus.Stopped : ServerStatus.Error;

    public static ServerLaunchFailureKind ClassifyFailure(Exception exception, string? detail = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var text = $"{exception.Message}\n{detail}";
        if (Regex.IsMatch(text,
                @"out\s+of\s+memory|not\s+enough\s+memory|failed\s+to\s+allocate|allocation\s+failed|memory\s+allocation|cuda[^\r\n]*(?:out\s+of\s+memory|allocation)|vulkan[^\r\n]*(?:out\s+of\s+memory|allocation)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return ServerLaunchFailureKind.ResourceExhaustion;

        return exception switch
        {
            FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                => ServerLaunchFailureKind.RuntimeUnavailable,
            ArgumentException or FormatException or InvalidOperationException
                => ServerLaunchFailureKind.Configuration,
            _ => ServerLaunchFailureKind.Unknown
        };
    }

    private void SetLaunchResult(
        ServerLaunchFailureKind failureKind,
        EffectiveLaunchObservation? effective = null)
    {
        LastLaunchResult = new(Status, failureKind, effective, ErrorMessage);
    }

    private void SetStatus(ServerStatus s)
    {
        Status = s;
        StatusChanged?.Invoke(s);
    }

    private void Emit(string line)
    {
        line = _redactor?.Redact(line) ?? line;
        _logRing.Enqueue($"[{DateTime.Now:HH:mm:ss}] {line}");
        while (_logRing.Count > MaxLogLines)
            _logRing.TryDequeue(out _);
        LogLine?.Invoke(line);
    }

    private string BuildErrorMessage(Exception ex)
    {
        var recent = _logRing.TakeLast(4).ToArray();
        if (recent.Length == 0) return ex.Message;

        return $"{ex.Message}\n\nRecent log:\n{string.Join('\n', recent)}";
    }
}
