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
    private static async Task<ProbeResult> TryProbeAsync(
        ServerConfig probe,
        int requestedLayers,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        using var process = BuildProcess(probe);
        var lines = new ConcurrentQueue<string>();
        int? observedLayers = null;
        int? totalLayers = null;

        void HandleLine(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;

            var line = raw.Trim();
            lines.Enqueue(line);
            while (lines.Count > 80)
                lines.TryDequeue(out _);

            progress?.Report(line);
            var parsed = ParseGpuLayerLog(line);
            if (parsed.Used is int used)
                observedLayers = used;
            if (parsed.Total is int total)
                totalLayers = total;
        }

        process.OutputDataReceived += (_, e) => HandleLine(e.Data);
        process.ErrorDataReceived += (_, e) => HandleLine(e.Data);

        progress?.Report($"[hermaeus] Auto-tune: probing --n-gpu-layers {requestedLayers}...");

        try
        {
            if (!process.Start())
                return ProbeResult.Failed($"Failed to start '{probe.ExecutablePath}'.");

            if (OperatingSystem.IsWindows() && !ProcessJobObject.Default.TryAssign(process))
                progress?.Report("[hermaeus] Warning: could not attach auto-tune probe to the app's job object.");

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(requestedLayers == 0 ? 45 : 90));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            await WaitForHealthAsync(probe.Port, () => process, linked.Token);

            var layers = observedLayers ?? requestedLayers;
            var log = string.Join('\n', lines);
            progress?.Report($"[hermaeus] Auto-tune: candidate {requestedLayers} reached /health.");
            return ProbeResult.Ok(new ServerTuneResult(
                layers,
                totalLayers,
                probe.Threads,
                ParseLlamaBuildLabel(log),
                log,
                ProbeConfigurationStableId: ConfigurationIdentityFactory.Create(probe).StableId,
                ProbeContextSize: probe.ContextSize));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return ProbeResult.Failed($"Candidate {requestedLayers} failed: {ex.Message}\nRecent log:\n{string.Join('\n', lines)}");
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    private static readonly int[] ContextSizeLadder =
        [2048, 4096, 8192, 12288, 16384, 24576, 32768, 49152, 65536, 98304, 131072];

    /// <summary>
    /// Pure helper (r17 01-gguf-context-and-tuning.md 1.5, revised r18
    /// 01-finish-the-open-work.md 1.3): the largest value from a fixed context ladder that is
    /// &lt;= min(131072, <paramref name="info"/>'s training context) and whose full-offload
    /// weights+KV projection fits <paramref name="vramBytes"/>. Unlike the r17 version, this is
    /// not bounded above by <paramref name="configuredContext"/>, so the result can suggest
    /// raising context when there is VRAM headroom, not only downshifting it - the caller must
    /// compare the result against <paramref name="configuredContext"/> to know which direction
    /// it is. Returns null when the configured context already fits and no larger ladder value
    /// also fits (nothing to suggest), when the KV shape facts or VRAM are unavailable, or when
    /// nothing on the ladder fits. <paramref name="fileSizeBytes"/> is required for the weights
    /// term of the projection even though it is not itself part of the GGUF header.
    /// <paramref name="bytesPerElementK"/>/<paramref name="bytesPerElementV"/> default to f16
    /// (byte-identical to pre-r18 behavior) - pass resolved values from
    /// <see cref="KvCacheMath.ResolveBytesPerElement(string,string?,bool)"/> so the ladder
    /// search reflects a configured KV cache type (r18 04-llama-server-engine-options.md 4.2).
    /// </summary>
    public static int? SuggestContextSize(
        GgufModelInfo info,
        long fileSizeBytes,
        long vramBytes,
        int configuredContext,
        double? bytesPerElementK = null,
        double? bytesPerElementV = null,
        bool swaFull = false)
    {
        if (vramBytes <= 0 || fileSizeBytes <= 0 || configuredContext <= 0)
            return null;

        var bpeK = bytesPerElementK ?? KvCacheMath.DefaultBytesPerElement;
        var bpeV = bytesPerElementV ?? KvCacheMath.DefaultBytesPerElement;

        bool Fits(int ctx)
        {
            var projection = KvCacheMath.Project(fileSizeBytes, info, ctx, gpuLayers: -1, bpeK, bpeV, swaFull);
            return projection is not null && projection.TotalBytes + KvCacheMath.GpuHeadroomBytes <= vramBytes;
        }

        var cap = info.TrainingContextLength is > 0
            ? Math.Min(131072, info.TrainingContextLength.Value)
            : 131072;

        int? best = null;
        foreach (var candidate in ContextSizeLadder)
        {
            if (candidate > cap) continue;
            if (Fits(candidate) && (best is null || candidate > best))
                best = candidate;
        }

        // If the configured context already fits, only suggest a change if we found a larger
        // candidate on the ladder that also fits.
        if (Fits(configuredContext) && (best is null || best <= configuredContext))
            return null;

        return best;
    }

    public static IReadOnlyList<int> BuildGpuLayerCandidates(int configuredGpuLayers)
    {
        var candidates = new List<int>();
        if (configuredGpuLayers > 0)
            candidates.Add(configuredGpuLayers);

        candidates.AddRange([999, 128, 96, 64, 48, 32, 24, 16, 8, 4, 0]);
        return candidates
            .Where(x => x >= 0)
            .Distinct()
            .OrderByDescending(x => x)
            .ToList();
    }

    public static int ChooseThreadCount(int configuredThreads)
    {
        if (configuredThreads > 0)
            return configuredThreads;

        return Math.Clamp(Environment.ProcessorCount - 1, 1, 16);
    }

    public static (int? Used, int? Total) ParseGpuLayerLog(string line)
    {
        var offloaded = OffloadedLayersRegex.Match(line);
        if (offloaded.Success)
            return (int.Parse(offloaded.Groups["used"].Value), int.Parse(offloaded.Groups["total"].Value));

        var fitted = FitLayersRegex.Match(line);
        if (fitted.Success)
            return (int.Parse(fitted.Groups["used"].Value), null);

        return (null, null);
    }

    private IReadOnlyList<string> CaptureEffectiveRuntimeEvidence() =>
        _logRing
            .Where(line => line.Contains("offloaded ", StringComparison.OrdinalIgnoreCase)
                || line.Contains("load_tensors:", StringComparison.OrdinalIgnoreCase)
                || line.Contains("system_info:", StringComparison.OrdinalIgnoreCase)
                || line.Contains("n_threads =", StringComparison.OrdinalIgnoreCase)
                || line.Contains("llama_context:", StringComparison.OrdinalIgnoreCase)
                || line.Contains("llama_kv_cache:", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Flash Attention", StringComparison.OrdinalIgnoreCase)
                || line.Contains("load_model: initializing", StringComparison.OrdinalIgnoreCase)
                || line.Contains("model loaded", StringComparison.OrdinalIgnoreCase))
            .TakeLast(24)
            .ToArray();

    public static string ParseLlamaBuildLabel(string text)
    {
        var match = Regex.Match(text ?? string.Empty, @"(?:^|[^a-zA-Z0-9])b(?<build>\d{3,6})(?:[^a-zA-Z0-9]|$)", RegexOptions.IgnoreCase);
        return match.Success ? $"b{match.Groups["build"].Value}" : string.Empty;
    }

    // ── Process build ─────────────────────────────────────────────────────────

    private static Process BuildProcess(ServerConfig cfg)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName               = cfg.ExecutablePath,
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true,
            WorkingDirectory       = GetWorkingDirectory(cfg.ExecutablePath)
        };

        foreach (var arg in BuildLaunchArguments(cfg, cfg.ReasoningPreserveSupported, cfg.RuntimeSupportsLoadMode, cfg.RuntimeSupportsCorsOrigins))
            startInfo.ArgumentList.Add(arg);

        return new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
    }

    public static IReadOnlyList<string> BuildLaunchArguments(ServerConfig cfg, bool reasoningPreserveSupported = false,
        bool supportsLoadMode = false, bool supportsCorsOrigins = false)
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(cfg.ModelPath))
        {
            parts.Add("-m");
            parts.Add(cfg.ModelPath);
        }

        parts.Add("--port");
        parts.Add(cfg.Port.ToString());
        parts.Add("--host");
        parts.Add("127.0.0.1");
        parts.Add("--ctx-size");
        parts.Add(cfg.ContextSize.ToString());

        if (cfg.Threads > 0)
        {
            parts.Add("--threads");
            parts.Add(cfg.Threads.ToString());
        }

        var extraArgs = string.IsNullOrWhiteSpace(cfg.ExtraArgs)
            ? []
            : ExtraArgsParser.Split(cfg.ExtraArgs).ToList();

        if (!cfg.TryGetGpuPlacement(out var placement, out var placementError))
            throw new InvalidOperationException($"GPU placement needs repair before launch: {placementError}");

        CanonicalizeCoreExtraArguments(cfg, placement!, extraArgs);

        // R32 02-adaptive-local-inference.md 2.3: placement is explicit and
        // fit ownership is never inferred from an omitted legacy integer.
        // Auto delegates placement to the runtime fit mechanism; every other
        // intent pins placement and turns fit off.
        if (placement!.Kind == GpuPlacementKind.Auto)
        {
            parts.Add("--fit");
            parts.Add("on");
            if (cfg.RuntimeSupportsFitTarget && cfg.RuntimeFitTargetBytes is > 0)
            {
                parts.Add("--fit-target");
                parts.Add(cfg.RuntimeFitTargetBytes.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (cfg.RuntimeSupportsFitMinimumContext && cfg.RuntimeFitMinimumContext is > 0)
            {
                parts.Add("--fit-ctx");
                parts.Add(cfg.RuntimeFitMinimumContext.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

        else
        {
            parts.Add("--fit");
            parts.Add("off");
            parts.Add("--n-gpu-layers");
            parts.Add(placement.Kind switch
            {
                GpuPlacementKind.Cpu => "0",
                GpuPlacementKind.All => "all",
                GpuPlacementKind.Exact => placement.ExactLayerCount!.Value.ToString(CultureInfo.InvariantCulture),
                _ => throw new InvalidOperationException("Unknown GPU placement kind.")
            });
        }

        if (cfg.EnableRuntimePropertiesEndpoint
            && !extraArgs.Any(argument => string.Equals(argument, "--props", StringComparison.OrdinalIgnoreCase)))
            parts.Add("--props");

        // UseProjector is the authoritative launch gate for the configured
        // projector. ExtraArgs is an escape hatch for other runtime flags, but
        // it must not bypass an explicit projector-off choice with a second
        // --mmproj value.
        if (!cfg.UseProjector)
            RemoveProjectorArguments(extraArgs);

        bool HasArg(string flag) => extraArgs.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

        if (cfg.PromptThreads > 0 && cfg.RuntimeSupportsPromptThreads && !HasArg("--threads-batch"))
        {
            parts.Add("--threads-batch");
            parts.Add(cfg.PromptThreads.ToString(CultureInfo.InvariantCulture));
        }

        // r14 2.1: single slot by default so the whole context belongs to one
        // conversation and every send reuses the same KV cache.
        if (!HasArg("--parallel"))
        {
            parts.Add("--parallel");
            parts.Add(Math.Max(1, cfg.Slots).ToString());
        }

        // r14 2.2: let edited/re-rolled prompts reuse KV chunks past the first
        // divergence instead of only the longest exact prefix.
        if (!HasArg("--cache-reuse"))
        {
            parts.Add("--cache-reuse");
            parts.Add("256");
        }

        if (cfg.EmbeddingsMode)
        {
            parts.Add("--embeddings");

            if (!HasArg("--pooling"))
            {
                parts.Add("--pooling");
                parts.Add("mean");
            }

            // r14 2.4 set this pair to a hardcoded 512 so llama-server would
            // stop logging a clamp warning at every start. That silenced the
            // warning and introduced a much worse defect, found in a real
            // runtime log: the physical batch is the largest input the server
            // will embed AT ALL, and anything bigger is refused outright with
            //   "input (N tokens) is too large to process.
            //    increase the physical batch size (current batch size: 512)"
            //
            // RAG chunks default to 1600 characters plus 320 of overlap, which
            // is 500 to 650 real tokens for prose and denser again for code, so
            // a large share of every ingest was being rejected. One owner log
            // carried 846 of those errors. Nothing surfaced it: ingestion
            // reported success for the chunks that fit and the rest went to the
            // runtime log, so the feature looked like it worked.
            //
            // The batch now follows the context size, which is the real ceiling
            // on a single embedding input anyway: if it fits the context, the
            // server can embed it. The pair stays equal so the clamp warning
            // r14 was chasing still never appears.
            var embeddingBatch = Math.Max(512, cfg.ContextSize).ToString(CultureInfo.InvariantCulture);
            if (!HasArg("-b") && !HasArg("--batch-size"))
            {
                parts.Add("-b");
                parts.Add(embeddingBatch);
            }
            if (!HasArg("-ub") && !HasArg("--ubatch-size"))
            {
                parts.Add("-ub");
                parts.Add(embeddingBatch);
            }
        }

        // r18 04-llama-server-engine-options.md 4.1: first-class engine options. Defaults match
        // today's exact command line (f16 KV cache, auto flash attention, context shift/mlock/
        // no-mmap all off) so an older saved config launches byte-identically; ExtraArgs always
        // wins over any of these, exactly like --parallel and --cache-reuse above.
        var kvCacheType = EffectiveKvCacheType(cfg);
        if (!string.Equals(kvCacheType, "f16", StringComparison.OrdinalIgnoreCase) && !HasArg("--cache-type-k"))
        {
            parts.Add("--cache-type-k");
            parts.Add(kvCacheType);
        }

        if (!string.Equals(kvCacheType, "f16", StringComparison.OrdinalIgnoreCase) && !HasArg("--cache-type-v"))
        {
            parts.Add("--cache-type-v");
            parts.Add(kvCacheType);
        }

        if (reasoningPreserveSupported
            && !HasArg("--reasoning-preserve")
            && !HasArg("--no-reasoning-preserve"))
        {
            parts.Add(cfg.PreserveReasoning ? "--reasoning-preserve" : "--no-reasoning-preserve");
        }

        // "auto" is the server's own default and emits nothing.
        if (!string.Equals(cfg.FlashAttention, "auto", StringComparison.OrdinalIgnoreCase) && !HasArg("--flash-attn") && !HasArg("-fa"))
        {
            parts.Add("--flash-attn");
            parts.Add(cfg.FlashAttention.ToLowerInvariant());
        }

        if (cfg.ContextShift && !HasArg("--context-shift") && !HasArg("--no-context-shift"))
            parts.Add("--context-shift");

        if (supportsLoadMode && !HasArg("--load-mode") && !HasArg("--mlock") && !HasArg("--mmap") && !HasArg("--no-mmap"))
        {
            if (cfg.MemoryLock)
            {
                parts.Add("--load-mode");
                parts.Add("mlock");
            }
            else if (cfg.NoMemoryMap)
            {
                parts.Add("--load-mode");
                parts.Add("none");
            }
        }
        else
        {
            if (cfg.MemoryLock && !HasArg("--mlock"))
                parts.Add("--mlock");

            if (cfg.NoMemoryMap && !HasArg("--no-mmap") && !HasArg("--mmap"))
                parts.Add("--no-mmap");
        }

        // Managed llama-server is loopback-bound, but its default wildcard CORS
        // policy still permits arbitrary web origins to read that local HTTP
        // service. Add the narrower policy only after the selected executable
        // advertises the option. External/custom servers remain untouched.
        if (supportsCorsOrigins && !HasArg("--cors-origins"))
        {
            parts.Add("--cors-origins");
            parts.Add("http://localhost,http://127.0.0.1");
        }

        // Mixture-of-Experts CPU offload. Flag names read from llama-server
        // b10215's own --help, per the r27 rule that only flags the installed
        // binary actually lists appear here:
        //   -cmoe,  --cpu-moe       keep all MoE weights in the CPU
        //   -ncmoe, --n-cpu-moe N   keep the MoE weights of the first N layers in the CPU
        // 0 emits nothing, which is the pre-0.36 command line exactly.
        if (cfg.CpuMoeLayers != 0
            && !HasArg("--cpu-moe") && !HasArg("-cmoe")
            && !HasArg("--n-cpu-moe") && !HasArg("-ncmoe"))
        {
            if (cfg.CpuMoeLayers < 0)
            {
                parts.Add("--cpu-moe");
            }
            else
            {
                parts.Add("--n-cpu-moe");
                parts.Add(cfg.CpuMoeLayers.ToString(CultureInfo.InvariantCulture));
            }
        }

        // r27 03-drafting-and-proof.md 3.2: speculative decoding, with the flag
        // names the installed binary (b10195) actually lists. --draft-max,
        // --draft-min, --draft-n, --spec-ngram-size-n and friends have been
        // REMOVED upstream: they now print "the argument has been removed" and
        // do nothing, so emitting one would look like it worked and change
        // nothing measurable. Only flags read from --help appear here.
        // r18 4.4's NgramSpeculative bool is upgraded into Speculative.Types by
        // SettingsService.NormalizeManagedServers before this ever runs.
        var speculative = cfg.Speculative;
        if (speculative is { Types.Count: > 0 } && !HasArg("--spec-type"))
        {
            var types = speculative.Types
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (types.Count > 0)
            {
                // --spec-type takes a comma-separated list, which is why this is
                // one section rather than a bool per technique.
                parts.Add("--spec-type");
                parts.Add(string.Join(",", types));

                if (speculative.RequiresDraftModel && !string.IsNullOrWhiteSpace(speculative.DraftModelPath) && !HasArg("--spec-draft-model") && !HasArg("-md") && !HasArg("--model-draft"))
                {
                    parts.Add("--spec-draft-model");
                    parts.Add(speculative.DraftModelPath);
                }

                if (speculative.RequiresDraftModel && speculative.DraftGpuLayers is { } draftLayers && draftLayers >= 0 && !HasArg("-ngld") && !HasArg("--gpu-layers-draft") && !HasArg("--spec-draft-ngl"))
                {
                    parts.Add("-ngld");
                    parts.Add(draftLayers == 0 ? "0" : draftLayers.ToString(CultureInfo.InvariantCulture));
                }

                if (speculative.NMax is { } nMax && nMax >= 0 && !HasArg("--spec-draft-n-max"))
                {
                    parts.Add("--spec-draft-n-max");
                    parts.Add(nMax.ToString(CultureInfo.InvariantCulture));
                }

                if (speculative.NMin is { } nMin && nMin >= 0 && !HasArg("--spec-draft-n-min"))
                {
                    parts.Add("--spec-draft-n-min");
                    parts.Add(nMin.ToString(CultureInfo.InvariantCulture));
                }

                if (speculative.PMin is { } pMin && pMin >= 0 && !HasArg("--spec-draft-p-min") && !HasArg("--draft-p-min"))
                {
                    parts.Add("--spec-draft-p-min");
                    parts.Add(pMin.ToString("0.###", CultureInfo.InvariantCulture));
                }
            }
        }

        // r19 5.3: enables llama-server's multimodal chat mode (image content parts).
        if (cfg.UseProjector && !string.IsNullOrWhiteSpace(cfg.MmprojPath) && !HasArg("--mmproj"))
        {
            parts.Add("--mmproj");
            parts.Add(cfg.MmprojPath);
        }

        if (extraArgs.Count > 0)
            parts.AddRange(extraArgs);

        return parts;
    }
}
