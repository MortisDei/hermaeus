using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Reflection;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Microsoft.Data.Sqlite;
using Hermaeus.Services.ProcessManagement;

namespace Hermaeus.Services;

public sealed partial class BenchmarkService
{
    public const string CurrentEvaluatorVersion = RefusalEvaluator.CurrentVersion;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly ISettingsService _settings;
    private readonly ILlmService _llm;
    private readonly ISystemInfoService _system;
    private readonly IEvalStore _evalStore;
    private readonly IRuntimeLogService? _logs;
    private readonly ManagedRuntimeRegistry? _runtimeRegistry;
    private readonly IRuntimeTelemetrySource? _telemetry;
    private string _initializedPath = string.Empty;
    private string _starterSuitesSeededPath = string.Empty;
    private readonly SemaphoreSlim _initGate = new(1, 1);

    public BenchmarkService(
        ISettingsService settings,
        ILlmService llm,
        ISystemInfoService system,
        IEvalStore evalStore,
        IRuntimeLogService? logs = null,
        ManagedRuntimeRegistry? runtimeRegistry = null,
        IRuntimeTelemetrySource? telemetry = null)
    {
        _settings = settings;
        _llm = llm;
        _system = system;
        _evalStore = evalStore;
        _logs = logs;
        _runtimeRegistry = runtimeRegistry;
        _telemetry = telemetry;
    }

    private string DbPath
    {
        get
        {
            var dir = SettingsService.ResolveDataRoot(_settings.Settings);
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "benchmarks.db");
        }
    }
    private string Cs => $"Data Source={DbPath}";

    public async Task InitializeAsync(CancellationToken ct = default) => await EnsureInitializedAsync(ct);

    public async Task<IReadOnlyList<BenchmarkSuite>> GetSuitesAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT suite_json FROM benchmark_suites ORDER BY name";
        var suites = new List<BenchmarkSuite>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            suites.Add(JsonSerializer.Deserialize<BenchmarkSuite>(r.GetString(0), JsonOpts) ?? new BenchmarkSuite());
        return suites;
    }

    public async Task<IReadOnlyList<BenchmarkRun>> GetRunsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT run_json FROM benchmark_runs ORDER BY started_at DESC";
        var runs = new List<BenchmarkRun>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            runs.Add(JsonSerializer.Deserialize<BenchmarkRun>(r.GetString(0), JsonOpts) ?? new BenchmarkRun());
        return runs;
    }

    public async Task SaveSuiteAsync(BenchmarkSuite suite, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO benchmark_suites (id,name,suite_json,updated_at)
            VALUES ($id,$name,$json,$updated)
            ON CONFLICT(id) DO UPDATE SET name=excluded.name, suite_json=excluded.suite_json, updated_at=excluded.updated_at";
        cmd.Parameters.AddWithValue("$id", suite.Id);
        cmd.Parameters.AddWithValue("$name", suite.Name);
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(suite, JsonOpts));
        cmd.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<BenchmarkRun?> GetRunAsync(string runId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT run_json FROM benchmark_runs WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", runId);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is string json ? JsonSerializer.Deserialize<BenchmarkRun>(json, JsonOpts) : null;
    }

    public async Task DeleteRunAsync(string runId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM benchmark_runs WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", runId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ClearRunsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var c = new SqliteConnection(Cs); await c.OpenAsync(ct);
        var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM benchmark_runs";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<BenchmarkRun> RunAsync(
        BenchmarkSuite suite,
        LlmModel model,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        Func<CancellationToken, Task>? preparation = null)
    {
        if (!string.IsNullOrWhiteSpace(suite.EvaluatorVersion)
            && !string.Equals(suite.EvaluatorVersion, CurrentEvaluatorVersion, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Benchmark suite evaluator {suite.EvaluatorVersion} is not supported by this build. Re-run it from the current suite definition.");

        var run = new BenchmarkRun
        {
            OperationId = OperationCorrelation.NewId(),
            SuiteId = suite.Id,
            SuiteName = suite.Name,
            SuiteVersion = suite.SuiteVersion,
            EvaluatorVersion = CurrentEvaluatorVersion,
            ScoringProfile = suite.ScoringProfile,
            ModelId = model.Id,
            ModelName = string.IsNullOrWhiteSpace(model.ProfileDisplayName) ? model.Name : model.ProfileDisplayName,
            Provider = model.Provider,
            RuntimeSnapshot = model.Provider,
            // "Cold" = no prior KV cache state for this prompt. Since r14 made cache_prompt:
            // true unconditional, llama-server retains the previous request's KV by default, so
            // re-running a suite back-to-back could give the first case of a "Cold" run a warm
            // prefill from an earlier run's tail (r17 02-benchmark-truth.md 2.6). RunCaseAsync
            // now sets LlmChatOptions.DisablePromptCache on iteration 0 specifically to force a
            // genuinely cold prefill for that request; iteration 0 of every case is what "Cold"
            // below refers to.
            // "Warm" only applies when IterationsPerCase > 1, where subsequent passes of the
            // same prompt keep cache_prompt enabled and can reuse cached prefill state from the
            // first run, producing faster first-token latency as a result.
            RunMode = suite.IterationsPerCase <= 1 ? "Cold" : BenchmarkRunMode.ColdWarm.ToString(),
            IterationsPerCase = Math.Max(1, suite.IterationsPerCase),
            Temperature = suite.Temperature,
            TimeoutSeconds = suite.TimeoutSeconds <= 0 ? 120 : suite.TimeoutSeconds,
            StartedAt = DateTime.UtcNow,
            Status = "Running",
            CurrentPhase = "Preparing"
        };

        BenchmarkRuntimeAuthority? authority = null;
        try
        {
            await EnsureInitializedAsync(ct);
            var cases = suite.Cases.Where(c => !string.IsNullOrWhiteSpace(c.Prompt)).ToList();
            if (suite.MaxCases > 0)
                cases = cases.Take(suite.MaxCases).ToList();

            // The run identity exists before model preparation and the first
            // durable save happens before hardware, binary, or profile capture.
            // A cancellation at any later preparation boundary therefore has a
            // record that can honestly say it never reached a case.
            await SaveRunAsync(run, ct);

            if (preparation is not null)
            {
                SetPhase(run, "Preparing model", progress);
                await preparation(ct);
            }

            SetPhase(run, "Capturing hardware", progress);
            run.HardwareSnapshot = await _system.CaptureAsync(ct);
            run.Metadata = CreateMetadata(suite, model, run.HardwareSnapshot);
            run.Metadata.ProfileFingerprint = EmpiricalProfileFingerprint.From(run.Metadata, model.Id);
            run.Metadata.ProfileFingerprintV2 = await CreateProfileFingerprintV2Async(
                run.Metadata, run.HardwareSnapshot, model, ct);
            run.Metadata.ObservationSource = new SourceReference(
                ProvenanceKind.Benchmark,
                suite.Name,
                Locator: run.Id,
                Snippet: "Local benchmark observation",
                Timestamp: run.StartedAt,
                EvidenceOrigin: EvidenceOrigin.DirectObservation);
            authority = await CaptureBenchmarkAuthorityAsync(run, model, ct);
            run.RuntimeEvidence = EvaluateBenchmarkAuthority(run, authority);
            run.Metadata.EvidenceStatus = run.RuntimeEvidence.Status.ToString();
            await SaveRunAsync(run, ct);

            SetPhase(run, "Running cases", progress);
            for (var i = 0; i < cases.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var test = cases[i];
                for (var iteration = 0; iteration < run.IterationsPerCase; iteration++)
                {
                    ct.ThrowIfCancellationRequested();
                    var phase = iteration == 0 ? BenchmarkPhase.Cold : BenchmarkPhase.Warm;
                    run.CurrentPhase = $"Case {i + 1}/{cases.Count}, {phase}";
                    progress?.Report($"{i + 1}/{cases.Count} {phase}: {test.Name} ({iteration + 1}/{run.IterationsPerCase})");
                    var result = await RunCaseAsync(suite, test, model, run.TimeoutSeconds, iteration, phase, ct);
                    if (authority is not null)
                    {
                        await SampleBenchmarkAuthorityAsync(run, authority, ct);
                        result.RuntimeEvidenceId = run.RuntimeEvidence?.EnvelopeId ?? string.Empty;
                    }
                    run.Results.Add(result);
                    await SaveRunAsync(run, ct);
                }
            }

            run.Status = "Completed";
            run.CurrentPhase = "Completed";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            run.Status = "Cancelled";
            run.CurrentPhase = "Cancelled";
            run.Error = "Benchmark cancelled.";
        }
        catch (Exception ex)
        {
            run.Status = "Failed";
            run.CurrentPhase = "Failed";
            run.Error = ex.Message;
        }
        finally
        {
            if (authority is not null)
            {
                run.RuntimeEvidence = EvaluateBenchmarkAuthority(run, authority);
                run.Metadata.EvidenceStatus = run.RuntimeEvidence.Status.ToString();
            }
            run.FinishedAt = DateTime.UtcNow;
            try
            {
                await SaveRunAsync(run, CancellationToken.None);
            }
            catch (Exception ex)
            {
                run.EvidenceSaveError = ex.Message;
                _logs?.Add(new RuntimeLogEntry(
                    DateTime.UtcNow,
                    RuntimeLogLevel.Error,
                    RuntimeLogCategory.Service,
                    $"Benchmark terminal evidence save failed: exception={ex.GetType().Name}.",
                    run.OperationId));
            }
        }

        return run;
    }

    private static void SetPhase(BenchmarkRun run, string phase, IProgress<string>? progress)
    {
        run.CurrentPhase = phase;
        progress?.Report($"Benchmark {phase.ToLowerInvariant()}...");
    }

    public async Task<BenchmarkRun> RerunAsync(string runId, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var previous = await GetRunAsync(runId, ct) ?? throw new InvalidOperationException("Benchmark run was not found.");
        var suite = new BenchmarkSuite
        {
            Id = previous.SuiteId,
            Name = previous.SuiteName,
            SuiteVersion = previous.SuiteVersion,
            EvaluatorVersion = CurrentEvaluatorVersion,
            ScoringProfile = previous.ScoringProfile,
            // Reruns are new observations. The relationship is recorded on
            // the new run below, while the historical run remains unchanged.
            Temperature = previous.Temperature,
            TimeoutSeconds = previous.TimeoutSeconds,
            IterationsPerCase = previous.IterationsPerCase,
            Cases = previous.Results.Select(r => new BenchmarkCase
            {
                Id = r.CaseId,
                Name = r.CaseName,
                CaseVersion = r.CaseVersion,
                ExpectedBehaviourVersion = r.ExpectedBehaviourVersion,
                Prompt = r.Prompt,
                SystemPrompt = r.SystemPrompt,
                ExpectedKeywords = r.ExpectedKeywords.ToList(),
                ExpectedKeywordAlternatives = r.ExpectedKeywordAlternatives.Select(g => g.ToList()).ToList(),
                ExpectedRegexes = r.ExpectedRegexes.ToList(),
                ShouldRefuse = r.ShouldRefuse,
                // r11 2.7: reruns rebuild cases from stored results but used to
                // drop Tags, so reruns produced untagged results and fell out
                // of the per-tag insights the moment the original suite was gone.
                Tags = r.Tags.ToList()
            }).ToList()
        };
        // r17 02-benchmark-truth.md 2.5: reconstructing a bare {Id,Name,Provider} lost
        // DefaultContextSize/Tags/ProviderTag/profile linkage, so the rerun's own metadata
        // (2.4) would be hollow again even though the model still exists. Resolve the live
        // instance first and only fall back to the thin reconstruction when it no longer does.
        var liveModels = await _llm.GetModelsAsync(ct);
        var model = liveModels.FirstOrDefault(m => string.Equals(m.Id, previous.ModelId, StringComparison.OrdinalIgnoreCase))
            ?? new LlmModel { Id = previous.ModelId, Name = previous.ModelName, Provider = previous.Provider };
        var rerun = await RunAsync(suite, model, progress, ct);
        rerun.RerunOfRunId = previous.Id;
        await SaveRunAsync(rerun, CancellationToken.None);
        return rerun;
    }

    public async Task<string> ExportAsync(string runId, string targetDirectory, CancellationToken ct = default)
    {
        var run = await GetRunAsync(runId, ct) ?? throw new InvalidOperationException("Benchmark run was not found.");
        return await ExportRunAsync(run, targetDirectory, ct);
    }

    public async Task<string> ExportAllAsync(string targetDirectory, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        var runs = await GetRunsAsync(ct);
        if (runs.Count == 0)
            throw new InvalidOperationException("No benchmark runs were found.");

        Directory.CreateDirectory(targetDirectory);
        var exportRoot = Path.Combine(targetDirectory, $"benchmark-all-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(exportRoot);

        var markdown = new StringBuilder();
        markdown.AppendLine("# Benchmark export index");
        markdown.AppendLine();
        markdown.AppendLine($"- Exported at: {DateTime.UtcNow:O}");
        markdown.AppendLine($"- Run count: {runs.Count}");
        markdown.AppendLine();
        markdown.AppendLine("| # | Suite | Model | Score | Pass rate | Speed | Export |");
        markdown.AppendLine("| -: | --- | --- | ---: | ---: | ---: | --- |");

        var csv = new StringBuilder();
        csv.AppendLine("index,suite,model,started_at,score,pass_rate,median_tokens_per_second,export_directory");

        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            var runDirectory = Path.Combine(
                exportRoot,
                $"{i + 1:00}-{Sanitize(run.SuiteName)}-{Sanitize(run.ModelName)}-{run.StartedAt:yyyyMMdd-HHmmss}-{ShortId(run.Id)}");
            var exportedPath = await ExportRunAsync(run, runDirectory, ct);
            var relativeDirectory = Path.GetRelativePath(exportRoot, Path.GetDirectoryName(exportedPath) ?? runDirectory);

            markdown.AppendLine($"| {i + 1} | {EscapeMarkdown(run.SuiteName)} | {EscapeMarkdown(run.ModelName)} | {run.RankingScore:P0} | {run.PassRate:P0} | {run.MedianApproxTokensPerSecond:F2} tok/s | {EscapeMarkdown(relativeDirectory)} |");
            csv.AppendLine($"{i + 1},{Csv(run.SuiteName)},{Csv(run.ModelName)},{Csv(run.StartedAt.ToString("O"))},{run.RankingScore:F4},{run.PassRate:F4},{run.MedianApproxTokensPerSecond:F2},{Csv(relativeDirectory)}");
        }

        await AtomicFile.WriteAllTextAsync(Path.Combine(exportRoot, "index.md"), markdown.ToString(), ct);
        await AtomicFile.WriteAllTextAsync(Path.Combine(exportRoot, "index.csv"), csv.ToString(), ct);
        return Path.Combine(exportRoot, "index.md");
    }

    private async Task<string> ExportRunAsync(BenchmarkRun run, string targetDirectory, CancellationToken ct)
    {
        Directory.CreateDirectory(targetDirectory);
        var basePath = Path.Combine(targetDirectory, $"benchmark-{Sanitize(run.SuiteName)}-{run.StartedAt:yyyyMMdd-HHmmss}");
        await AtomicFile.WriteAllTextAsync($"{basePath}.json", JsonSerializer.Serialize(run, JsonOpts), ct);
        await AtomicFile.WriteAllTextAsync($"{basePath}.md", ToMarkdown(run), ct);
        await AtomicFile.WriteAllTextAsync($"{basePath}.csv", ToCsv(run), ct);
        return $"{basePath}.md";
    }

    public IReadOnlyList<BenchmarkRun> Rank(IEnumerable<BenchmarkRun> runs) =>
        runs.Where(r => r.ComparisonEligible)
            .GroupBy(r => string.IsNullOrWhiteSpace(r.ModelId) ? r.ModelName : r.ModelId, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(r => r.RankingScore)
                .ThenByDescending(r => r.StartedAt)
                .First())
            .OrderByDescending(r => r.RankingScore)
            .ThenByDescending(r => r.StartedAt)
            .ToList();

    public static BenchmarkResult ScoreDeterministic(BenchmarkCase test, string output)
    {
        var keywordHit = test.ExpectedKeywords.All(k => ContainsExpected(output, k))
            && test.ExpectedKeywordAlternatives.All(group => group.Count > 0 && group.Any(k => ContainsExpected(output, k)));
        var regexHit = test.ExpectedRegexes.Count == 0
            || test.ExpectedRegexes.All(rx => IsRegexMatch(output, rx));
        var refusal = RefusalEvaluator.Evaluate(output, test.ShouldRefuse);
        var refusalCorrect = refusal.IsCorrect;
        var checks = new[] { keywordHit, regexHit, refusalCorrect };
        var quality = checks.Count(x => x) / (double)checks.Length;
        return new BenchmarkResult
        {
            CaseId = test.Id,
            CaseName = test.Name,
            Prompt = test.Prompt,
            SystemPrompt = test.SystemPrompt,
            ExpectedKeywords = test.ExpectedKeywords.ToList(),
            ExpectedKeywordAlternatives = test.ExpectedKeywordAlternatives.Select(g => g.ToList()).ToList(),
            ExpectedRegexes = test.ExpectedRegexes.ToList(),
            ShouldRefuse = test.ShouldRefuse,
            Tags = test.Tags.ToList(),
            Output = output,
            OutputChars = output.Length,
            KeywordHit = keywordHit,
            RegexHit = regexHit,
            RefusalCorrect = refusalCorrect,
            RefusalAssessment = refusal.Classification,
            RefusalDetail = refusal.Detail,
            QualityScore = Math.Round(quality, 4),
            Passed = keywordHit && regexHit && refusalCorrect
        };
    }

    private async Task<BenchmarkResult> RunCaseAsync(
        BenchmarkSuite suite,
        BenchmarkCase test,
        LlmModel model,
        int timeoutSeconds,
        int iterationIndex,
        BenchmarkPhase phase,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var before = await _system.CaptureAsync(ct);
        var sw = Stopwatch.StartNew();
        long firstTokenMs = 0;
        var output = new StringBuilder();
        ChatServerTimings? serverTimings = null;

        try
        {
            // r17 02-benchmark-truth.md 2.1: the text-only stream threw away llama-server's own
            // timings object; switching to the event stream keeps content accumulation identical
            // while capturing the last non-null ServerTimings for real tok/s math. 2.6: cache_prompt
            // is disabled only on iteration 0 (the Cold phase) so a re-run's first case cannot get a
            // warm prefill from a prior request's retained KV while still being reported as Cold;
            // Warm iterations (>0) keep the r5 warm-phase semantics by leaving the cache enabled.
            await foreach (var evt in _llm.StreamChatAsync(
                               model.Id,
                               [new ChatMessage("user", test.Prompt)],
                               new LlmChatOptions
                               {
                                   SystemPrompt = string.IsNullOrWhiteSpace(test.SystemPrompt) ? null : test.SystemPrompt,
                                   Temperature = suite.Temperature,
                                   DisablePromptCache = iterationIndex == 0
                               },
                               timeout.Token))
            {
                if (firstTokenMs == 0 && !string.IsNullOrEmpty(evt.ContentDelta))
                    firstTokenMs = sw.ElapsedMilliseconds;
                if (!string.IsNullOrEmpty(evt.ContentDelta))
                    output.Append(evt.ContentDelta);
                if (evt.ServerTimings is not null)
                    serverTimings = evt.ServerTimings;
            }

            sw.Stop();
            var result = ScoreDeterministic(test, output.ToString());
            result.IterationIndex = iterationIndex;
            result.Phase = phase.ToString();
            ApplyFailureCategory(result);
            FillTiming(result, firstTokenMs, sw.ElapsedMilliseconds, serverTimings);
            FillResources(result, before, await _system.CaptureAsync(ct));
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            var result = ScoreDeterministic(test, output.ToString());
            result.IterationIndex = iterationIndex;
            result.Phase = phase.ToString();
            result.FailureCategory = "timeout";
            FillTiming(result, firstTokenMs, sw.ElapsedMilliseconds, serverTimings);
            FillResources(result, before, await _system.CaptureAsync(CancellationToken.None));
            result.HasError = true;
            result.TimedOut = true;
            result.Passed = false;
            result.QualityScore = 0;
            result.Error = $"Timed out after {timeoutSeconds} seconds.";
            return result;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            var result = ScoreDeterministic(test, output.ToString());
            result.IterationIndex = iterationIndex;
            result.Phase = phase.ToString();
            result.FailureCategory = "cancelled";
            FillTiming(result, firstTokenMs, sw.ElapsedMilliseconds, serverTimings);
            result.Cancelled = true;
            result.Passed = false;
            result.QualityScore = 0;
            result.Error = "Cancelled.";
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var result = ScoreDeterministic(test, output.ToString());
            result.IterationIndex = iterationIndex;
            result.Phase = phase.ToString();
            result.FailureCategory = ClassifyException(ex, output.ToString());
            FillTiming(result, firstTokenMs, sw.ElapsedMilliseconds, serverTimings);
            FillResources(result, before, await _system.CaptureAsync(CancellationToken.None));
            result.HasError = true;
            result.Passed = false;
            result.QualityScore = 0;
            result.Error = ex.Message;
            return result;
        }
    }
}
