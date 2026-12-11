using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using Hermaeus.Services.ProcessManagement;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class ServerProcessViewModel
{
    private string ComputeGpuFitBreakdown()
    {
        if (string.Equals(GpuPlacementSelection, "Auto", StringComparison.Ordinal))
            return "GPU fit: Unknown until the selected runtime reports effective placement.";

        if (_hardwareProfile is null || _ggufInfo is null || TryGetModelFileSizeBytes() is not long modelBytes)
            return string.Empty;

        var companions = new List<FitCompanionInput>();
        if (UseProjector)
            AddCompanion("Vision projector", MmprojPath, FitPlacement.Unknown);
        if (UseDraftModelDecoding)
            AddCompanion("Speculative draft model", DraftModelPath, FitPlacement.Unknown);

        var prediction = ModelFitPredictor.Predict(new ModelFitPredictionRequest(
            null,
            modelBytes,
            ContextSize,
            GpuLayers,
            Slots,
            KvCacheTypeK,
            KvCacheTypeV,
            CapabilityStateForKv(KvCacheTypeK),
            CapabilityStateForKv(KvCacheTypeV),
            KvCacheMath.HasSwaFull(ExtraArgs),
            ParseCpuMoeLayers(CpuMoeLayersText),
            _hardwareProfile,
            companions), _ggufInfo);
        return ModelFitPredictor.FormatBreakdown(prediction);

        void AddCompanion(string name, string path, FitPlacement placement)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var file = new FileInfo(path);
                if (file.Exists && file.Length > 0)
                {
                    companions.Add(new FitCompanionInput(
                        name, file.Length, placement,
                        EvidenceOrigin.DeterministicCalculation,
                        "Separate companion file allocation using its observed file size."));
                    return;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            companions.Add(new FitCompanionInput(
                name, 0, FitPlacement.Unknown,
                EvidenceOrigin.DeterministicCalculation,
                "The configured companion file size is unavailable."));
        }
    }

    private CapabilityState CapabilityStateForKv(string type) =>
        _localCapabilities?.Observations?.FirstOrDefault(observation =>
            string.Equals(observation.CapabilityId, $"runtime.kv.type.{type.ToLowerInvariant()}", StringComparison.Ordinal))?.State
        ?? CapabilityState.Unknown;

    /// <summary>
    /// Hardware-aware context-fit assessment (r17 01-gguf-context-and-tuning.md 1.4), replacing
    /// the old flat <see cref="LargeContextSizeThreshold"/> rule with KV-cache-aware VRAM/RAM
    /// math whenever a GGUF header and hardware profile are both available. When either is
    /// unavailable this falls back to the old flat rule and wording so the warning never
    /// silently disappears on machines this can't do better for. Independent of that verdict,
    /// a training-context advisory (1.6) is appended whenever the configured context exceeds
    /// what the model was trained at - advisory only, never blocks Start, never edits the value.
    /// </summary>
    private string ComputeContextFitNote()
    {
        var hw = _hardwareProfile;
        var info = _ggufInfo;
        var flatNote = ContextSize > LargeContextSizeThreshold
            ? $"Large context ({ContextSize:N0} tokens) can spill out of VRAM, slowing prompt processing and increasing memory use."
            : string.Empty;

        if (hw is null || info is null)
            return flatNote;

        if (string.Equals(GpuPlacementSelection, "Auto", StringComparison.Ordinal))
            return "GPU fit is Unknown until the selected runtime reports effective placement.";

        var fileSizeBytes = TryGetModelFileSizeBytes();
        var bpeK = KvCacheMath.ResolveBytesPerElement(KvCacheType, ExtraArgs, isKeyCache: true);
        var bpeV = KvCacheMath.ResolveBytesPerElement(KvCacheType, ExtraArgs, isKeyCache: false);
        var swaFull = KvCacheMath.HasSwaFull(ExtraArgs);
        var primary = string.Empty;

        if (fileSizeBytes is long size)
        {
            if (hw.MaxGpuVramBytes > 0 && GpuLayers != 0)
            {
                var projection = KvCacheMath.Project(size, info, ContextSize, GpuLayers, bpeK, bpeV, swaFull);
                if (projection is not null)
                {
                    var needed = projection.TotalBytes + KvCacheMath.GpuHeadroomBytes;
                    if (needed > hw.MaxGpuVramBytes)
                        primary = $"At {ContextSize:N0} context this model needs ~{FormatGb(needed)} (weights ~{FormatGb(projection.WeightsBytes)} + KV cache ~{FormatGb(projection.KvBytes)}); this GPU has {FormatGb(hw.MaxGpuVramBytes)}. Prompt processing will spill to system RAM.";
                }
                else
                {
                    primary = flatNote;
                }
            }
            else if (GpuLayers == 0)
            {
                var projection = KvCacheMath.Project(size, info, ContextSize, gpuLayers: -1, bpeK, bpeV, swaFull);
                if (projection is not null && hw.TotalRamBytes > 0)
                {
                    var needed = projection.TotalBytes + RamHeadroomBytes;
                    if (needed > hw.TotalRamBytes)
                        primary = $"At {ContextSize:N0} context this model needs ~{FormatGb(needed)} of RAM (weights ~{FormatGb(projection.WeightsBytes)} + KV cache ~{FormatGb(projection.KvBytes)}); this machine has {FormatGb(hw.TotalRamBytes)}.";
                }
                else
                {
                    primary = flatNote;
                }
            }
            else
            {
                primary = flatNote;
            }
        }
        else
        {
            primary = flatNote;
        }

        if (info.TrainingContextLength is int trainingCtx && trainingCtx > 0 && ContextSize > trainingCtx)
        {
            var advisory = $"This model was trained at {trainingCtx:N0} context; running beyond that can degrade quality.";
            primary = string.IsNullOrEmpty(primary) ? advisory : $"{primary} {advisory}";
        }

        return primary;
    }

    private long? TryGetModelFileSizeBytes()
    {
        try
        {
            var file = new FileInfo(ModelPath);
            return file.Exists && file.Length > 0 ? file.Length : null;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatGb(long bytes) => $"{bytes / 1024d / 1024 / 1024:0.0} GB";

    /// <summary>
    /// Checks whether this server's configured port is held by a leftover
    /// process from a previous session (r9 02-server-lifecycle.md 2.3).
    /// Called at startup and on Services view refresh; a no-op while this
    /// server is Running (nothing "leftover" about the process we manage).
    /// </summary>
    public async Task RefreshOrphanStatusAsync()
    {
        if (Status == ServerStatus.Running)
        {
            ClearOrphanBanner();
            return;
        }

        // r12 01-settings-lifecycle.md 1.4: port/process scanning is
        // synchronous OS work; running it off the UI thread keeps a
        // Services-panel refresh (or the settings-save-triggered rebuild
        // storm this round also fixes) from blocking the UI while it scans.
        var config = BuildConfig();
        var info = await Task.Run(() => _orphanDetector.Detect(config));
        await RunOnUiAsync(() =>
        {
            ApplyOrphanDetectionResult(info);
            return Task.CompletedTask;
        });
    }

    private void ApplyOrphanDetectionResult(OrphanServerInfo? info)
    {
        if (info is null)
        {
            ClearOrphanBanner();
            return;
        }

        _orphanInfo = info;
        HasOrphan = true;
        CanStopOrphan = info.IsOwnBinary;
        OrphanBannerText = info.IsOwnBinary
            ? $"A {Name} process from a previous session is still running on port {info.Port} (PID {info.Pid})."
            : $"Port {info.Port} is already in use by {info.ProcessName} (PID {info.Pid}).";
    }

    private void ClearOrphanBanner()
    {
        _orphanInfo = null;
        HasOrphan = false;
        CanStopOrphan = false;
        OrphanBannerText = string.Empty;
    }

    [RelayCommand]
    private void StopOrphan()
    {
        var info = _orphanInfo;
        if (info is null || !info.IsOwnBinary) return;

        var result = _orphanDetector.TryStop(BuildConfig(), info.Pid);
        if (result.Success)
        {
            _runtimeLogs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Service,
                $"Stopped orphaned {Name} process from a previous session (PID {info.Pid})."));
            ClearOrphanBanner();
        }
        else
        {
            _toasts.Show("Could not stop process", result.Message, ToastKind.Warning, 7000);
        }
    }

    [RelayCommand]
    private async Task StartAsync()
        => await StartCoreAsync(CancellationToken.None);

    private async Task StartCoreAsync(CancellationToken ct)
    {
        SyncToConfig();
        await SaveConfigAsync();
        if (_resourceCoordinator is null)
        {
            ErrorMessage = "Resource admission is unavailable; the managed server was not started.";
            Status = ServerStatus.Error;
            NotifyStatusProps();
            return;
        }

        var config = BuildConfig();
        _resourceCoordinator.RegisterConsumer(ResourceAllocationFactory.ManagedServerConsumer(config));

        var envelope = config.AdaptiveEnvelope ?? new AdaptiveInferenceEnvelope();
        try
        {
            if (envelope.Mode == AdaptiveInferenceMode.Fixed)
            {
                await StartCandidateAsync(config, AdaptiveInferencePlanner.HeadroomPolicy(config), ct);
                return;
            }

            var runtime = await LocalModelCapabilityService.ProbeRuntimeAsync(config.ExecutablePath, ct);
            var model = File.Exists(config.ModelPath)
                ? await Task.Run(() => GgufMetadataReader.TryRead(config.ModelPath), ct)
                : null;
            var planningRequest = CreateAdmissionRequest(config, AdaptiveInferencePlanner.HeadroomPolicy(config));
            var planningSnapshot = await _resourceCoordinator.PlanAsync(planningRequest, ct);
            var adaptive = AdaptiveInferencePlanner.Build(config, planningSnapshot, runtime, model);
            var runtimeIdentity = await RuntimeIdentityFactory.CreateRuntimeIdentityAsync(
                config.ExecutablePath, runtime.VersionOrHelpText, ct);
            var modelIdentity = RuntimeIdentityFactory.CreateModelIdentity(config.ModelPath, model);
            var configurationIdentity = ConfigurationIdentityFactory.Create(config).StableId;
            var preference = _adaptiveExperience is null
                ? null
                : await _adaptiveExperience.FindPreferredCandidateAsync(
                    planningSnapshot,
                    runtimeIdentity,
                    modelIdentity,
                    configurationIdentity,
                    envelope,
                    ct: ct);
            adaptive = AdaptiveInferencePlanner.PreferCandidate(adaptive, preference?.CandidateId);
            AdmissionReceipt = FormatAdaptivePlan(adaptive, planningSnapshot);
            if (preference is not null)
                AdmissionReceipt += $" Preferred recent compatible success: {preference.CandidateId}.";

            if (envelope.Mode == AdaptiveInferenceMode.Advise)
                return;

            var failures = new List<string>();
            foreach (var candidate in adaptive.Candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var candidateConfig = candidate.Configuration;
                    var policy = AdaptiveInferencePlanner.HeadroomPolicy(candidateConfig);
                    var request = CreateAdmissionRequest(candidateConfig, policy, allowUnknown: false);
                    await using var lease = await _resourceCoordinator.AcquireAsync(request, ct);
                    AdmissionReceipt = $"Adaptive candidate {candidate.Ordinal + 1}: {candidate.Reason} {FormatAdmissionReceipt(lease.Plan)}";
                    if (BeforeStartAsync is not null)
                        await BeforeStartAsync(this);
                    await _mgr.StartAsync(candidateConfig, lease, ct);
                    var launch = _mgr.LastLaunchResult;
                    await TryRecordAdaptiveOutcomeAsync(
                        config,
                        lease.Plan,
                        runtimeIdentity,
                        modelIdentity,
                        configurationIdentity,
                        candidate,
                        launch,
                        ct);

                    if (_mgr.Status == ServerStatus.Running)
                    {
                        if (candidate.RequiresEffectiveObservation && _mgr.LastEffectiveLaunch?.IsAuditable != true)
                        {
                            failures.Add($"{candidate.CandidateId}: effective placement/context remained Unknown after health.");
                            await _mgr.StopAsync();
                            ErrorMessage = "Adaptive launch stopped because the selected runtime did not expose an auditable effective placement and context. No fallback was attempted.";
                            Status = ServerStatus.Error;
                            NotifyStatusProps();
                            return;
                        }
                        return;
                    }

                    failures.Add($"{candidate.CandidateId}: {launch.FailureKind}. {launch.ErrorMessage}");
                    if (launch.FailureKind != ServerLaunchFailureKind.ResourceExhaustion)
                        break;
                    await _mgr.StopAsync();
                }
                catch (ResourceAdmissionException ex)
                {
                    AdmissionReceipt = $"Adaptive candidate {candidate.Ordinal + 1}: {candidate.Reason} {FormatAdmissionReceipt(ex.Plan)}";
                    failures.Add($"{candidate.CandidateId}: admission refused because {ex.Plan.Feasibility}.");
                    if (ex.Plan.Feasibility != ResourcePlanFeasibility.DoesNotFit)
                        break;
                }
            }

            ErrorMessage = failures.Count == 0
                ? "No bounded adaptive launch candidate was available."
                : $"No bounded adaptive launch candidate started successfully.\n\n{string.Join("\n", failures)}";
            Status = ServerStatus.Error;
            NotifyStatusProps();
        }
        catch (ResourceAdmissionException ex)
        {
            AdmissionReceipt = FormatAdmissionReceipt(ex.Plan);
            ErrorMessage = ex.Message;
            Status = ServerStatus.Error;
            NotifyStatusProps();
        }
    }

    private ResourceAdmissionRequest CreateAdmissionRequest(
        ServerConfig config,
        ResourceHeadroomPolicy policy,
        bool allowUnknown = true) =>
        new(
            config.Id,
            ResourceAllocationFactory.ManagedServerProposal(config),
            policy,
            callerId: $"services.server.{config.Id}",
            allowUnknown: allowUnknown);

    private async Task StartCandidateAsync(ServerConfig config, ResourceHeadroomPolicy policy, CancellationToken ct)
    {
        var request = CreateAdmissionRequest(config, policy);
        await using var lease = await _resourceCoordinator!.AcquireAsync(request, ct);
        AdmissionReceipt = FormatAdmissionReceipt(lease.Plan);
        if (BeforeStartAsync is not null)
            await BeforeStartAsync(this);
        await _mgr.StartAsync(config, lease, ct);
    }

    private async Task TryRecordAdaptiveOutcomeAsync(
        ServerConfig configured,
        ResourceWorkloadPlan workload,
        RuntimeIdentityV2 runtime,
        ModelIdentityV2 model,
        string configurationIdentity,
        AdaptiveInferenceCandidate candidate,
        ServerLaunchResult result,
        CancellationToken ct)
    {
        if (_adaptiveExperience is null)
            return;

        try
        {
            await _adaptiveExperience.RecordAsync(
                workload,
                runtime,
                model,
                configurationIdentity,
                candidate.CandidateId,
                candidate.ChangedFields,
                result,
                ct);

            if (_recommendationDerivation is not null
                && candidate.ChangesConfiguration
                && result.FailureKind == ServerLaunchFailureKind.None
                && result.EffectiveLaunch?.IsAuditable == true)
            {
                var currentIdentity = ConfigurationIdentityFactory.Create(configured);
                var patch = ManagedServerRecommendationPatch.Create(configured.Id, configured, candidate.Configuration);
                var now = DateTime.UtcNow;
                var recommendation = await _recommendationDerivation.DeriveAsync(new RecommendationProposal(
                    RecommendationKind.RuntimeConfiguration,
                    configured.Id,
                    currentIdentity.StableId,
                    patch,
                    [new RecommendationEvidenceReference(
                        $"adaptive-effective-{candidate.CandidateId}",
                        "adaptive-effective-launch",
                        Required: true,
                        CapabilityState.Available,
                        now,
                        configured.AdaptiveEnvelope?.PreferredEvidenceAge)],
                    [new RecommendationCondition("candidate", candidate.CandidateId)],
                    [new RecommendationTradeoff("restart", "requires-explicit-restart")],
                    "compatible-proven-launch",
                    1,
                    "adaptive-effective-values",
                    now,
                    currentIdentity.Completeness == IdentityCompleteness.Complete,
                    TargetExists: true,
                    RequiredEvidenceRevoked: false,
                    Contradicted: false,
                    RequiredEvidenceExpired: false,
                    MinimumFactsComplete: currentIdentity.Completeness == IdentityCompleteness.Complete
                        && runtime.Completeness == IdentityCompleteness.Complete
                        && model.Completeness == IdentityCompleteness.Complete
                        && workload.HardwareIdentityComplete,
                    Actionable: true,
                    ExpiresAtUtc: now + (configured.AdaptiveEnvelope?.PreferredEvidenceAge ?? TimeSpan.FromDays(7))));
                AdmissionReceipt += $" Reviewable configuration recommendation: {recommendation.Id}.";
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AdmissionReceipt += " Adaptive outcome persistence timed out.";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            AdmissionReceipt += " Adaptive outcome persistence was unavailable.";
        }
    }

    private static string FormatAdaptivePlan(AdaptiveInferencePlan plan, ResourceWorkloadPlan workload)
    {
        var candidates = plan.Candidates.Count == 0
            ? "none"
            : string.Join("; ", plan.Candidates.Select(candidate =>
                $"{candidate.Ordinal + 1}. {candidate.CandidateId} ({string.Join(", ", candidate.ChangedFields.DefaultIfEmpty("unchanged"))})"));
        var unavailable = plan.UnavailableReasons.Count == 0
            ? string.Empty
            : $" Unavailable/Unknown: {string.Join(" ", plan.UnavailableReasons)}";
        return $"Adaptive {plan.Mode} plan from {workload.Feasibility}: {candidates}.{unavailable}";
    }

    private static string FormatAdmissionReceipt(ResourceWorkloadPlan plan)
    {
        var unknown = plan.UnknownComponents.Count == 0 ? "none" : $"{plan.UnknownComponents.Count} Unknown";
        var system = plan.SystemRemainingBytes.HasValue
            ? SystemOverviewViewModel.FormatBytes(plan.SystemRemainingBytes.Value)
            : "Unknown";
        var devices = plan.DeviceHeadroom.Count == 0
            ? "no device total"
            : string.Join(", ", plan.DeviceHeadroom.Select(device =>
                $"{device.DeviceId}: {(device.RemainingBytes.HasValue ? SystemOverviewViewModel.FormatBytes(device.RemainingBytes.Value) : "Unknown")} remaining"));
        return $"Workload fit: {plan.Feasibility}; system headroom {system}; {devices}; {unknown} component(s). Snapshot {plan.SnapshotId}.";
    }

    [RelayCommand]
    private void Stop()
    {
        _mgr.Stop();
    }

    [RelayCommand]
    private void ClearError()
    {
        if (Status == ServerStatus.Error)
        {
            ErrorMessage = string.Empty;
            // Try to detect actual status by attempting minimal communication
            // If process is actually running, the next status update will fix it
            _mgr.RefreshStatus();
        }
    }

    [RelayCommand]
    private async Task SaveConfigAsync()
    {
        SyncToConfig();
        await PersistTuneProfileAsync();
        _saveInProgress = true;
        try
        {
            await _settings.SaveAsync();
        }
        finally
        {
            _saveInProgress = false;
        }

        _baseConfigurationValues = ConfigurationValues(_config);
        _dirtyConfigurationFields.Clear();
        BaseConfigurationRevision = ComputeConfigurationRevision(_baseConfigurationValues);
        OnPropertyChanged(nameof(DirtyConfigurationFields));
        OnPropertyChanged(nameof(BaseConfigurationRevision));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        WarnForExtraArgs();
    }

    [RelayCommand]
    private void ClearLog()
    {
        _mgr.ClearLog();
        LogOutput = string.Empty;
    }

    [RelayCommand]
    private void BrowseExecutable()
    {
        RequestFilePicker?.Invoke(nameof(ExecutablePath));
    }
}
