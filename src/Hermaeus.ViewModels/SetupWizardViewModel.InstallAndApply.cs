using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class SetupWizardViewModel
{
    [RelayCommand]
    private async Task InstallVoiceAsync()
    {
        if (IsInstallingVoice || !CanInstallSelectedVoiceProvider) return;

        IsInstallingVoice = true;
        VoiceInstallCompleted = false;
        VoiceInstallError = string.Empty;
        try
        {
            var progress = new Progress<string>(s => VoiceInstallProgress = s);
            var ok = await _doctor.InstallNativeKokoroAssetsAsync(progress, CancellationToken.None);
            if (ok)
            {
                VoiceInstallCompleted = true;
                RefreshVoiceInstallationState();
                VoiceInstallProgress = "Kokoro (native) voice installed.";
            }
            else
            {
                VoiceInstallError = "Voice install failed. See diagnostics for details.";
            }
        }
        catch (Exception ex)
        {
            VoiceInstallError = ex.Message;
        }
        finally
        {
            IsInstallingVoice = false;
        }
    }

    partial void OnSelectedRuntimeChanged(RuntimeProfileViewModel? value)
    {
        if (_syncingRuntimeSelection)
            return;

        try
        {
            _syncingRuntimeSelection = true;
            if (value is not null && SelectedRuntimeId != value.Id)
                SelectedRuntimeId = value.Id;
        }
        finally
        {
            _syncingRuntimeSelection = false;
        }
        RefreshManagedLlamaState();
        OnPropertyChanged(nameof(SelectedRuntimeUsesManagedLlama));
        OnPropertyChanged(nameof(CanInstallManagedLlama));
        OnPropertyChanged(nameof(ManagedLlamaReadinessSummary));
    }

    partial void OnSelectedRuntimeIdChanged(string value)
    {
        if (_syncingRuntimeSelection)
            return;

        try
        {
            _syncingRuntimeSelection = true;
            if (!string.IsNullOrEmpty(value) && SelectedRuntime?.Id != value)
                SelectedRuntime = RuntimeOptions.FirstOrDefault(p => p.Id == value);
        }
        finally
        {
            _syncingRuntimeSelection = false;
        }
    }

    partial void OnSelectedVoiceProviderChanged(VoiceProviderInfo? value)
    {
        UpdateVoiceOnboarding(value);
        VoiceInstallCompleted = false;
        RefreshVoiceInstallationState();
        OnPropertyChanged(nameof(CanInstallSelectedVoiceProvider));
        OnPropertyChanged(nameof(VoiceReadinessSummary));
        VoiceInstallError = string.Empty;
    }

    partial void OnVoiceInstallCompletedChanged(bool value)
    {
        OnPropertyChanged(nameof(VoiceReadinessSummary));
        OnPropertyChanged(nameof(CanInstallSelectedVoiceProvider));
    }

    partial void OnManagedLlamaReadyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInstallManagedLlama));
        OnPropertyChanged(nameof(ManagedLlamaReadinessSummary));
    }

    partial void OnStepIndexChanged(int value)
    {
        OnPropertyChanged(nameof(CurrentStepTitle));
        OnPropertyChanged(nameof(GuidanceText));
        OnPropertyChanged(nameof(IsLastStep));
        OnPropertyChanged(nameof(IsNotLastStep));
        OnPropertyChanged(nameof(IsStep0));
        OnPropertyChanged(nameof(IsStep1));
        OnPropertyChanged(nameof(IsStep2));
        OnPropertyChanged(nameof(IsStep3));
        OnPropertyChanged(nameof(IsStep4));
        OnPropertyChanged(nameof(IsStep5));
        if (value == 3)
            RefreshVoiceInstallationState();
        if (value is 1 or 4)
            RefreshManagedLlamaState();
    }

    [RelayCommand]
    private async Task InstallManagedLlamaAsync()
    {
        if (IsInstallingManagedLlama || !CanInstallManagedLlama)
            return;

        IsInstallingManagedLlama = true;
        ManagedLlamaInstallError = string.Empty;
        try
        {
            var progress = new Progress<string>(message => ManagedLlamaInstallProgress = message);
            if (!await _doctor.InstallLlamaServerUpdateAsync(progress, CancellationToken.None))
            {
                ManagedLlamaInstallError = "llama.cpp installation failed. See Doctor diagnostics for details.";
                return;
            }

            RefreshManagedLlamaState();
            ManagedLlamaInstallProgress = "Managed llama.cpp is ready.";
        }
        catch (Exception ex)
        {
            ManagedLlamaInstallError = ex.Message;
        }
        finally
        {
            IsInstallingManagedLlama = false;
        }
    }

    private void RefreshVoiceInstallationState()
    {
        if (SelectedVoiceProvider is null)
            return;

        var available = _voiceProviders.GetAvailableProviders()
            .FirstOrDefault(provider => provider.Id == SelectedVoiceProvider.Id);
        var installed = available?.IsInstalled == true;
        try
        {
            var provider = _voiceProviders.GetVoiceProvider(SelectedVoiceProvider.Id);
            if (provider.Id == SelectedVoiceProvider.Id)
                installed |= provider.IsInstalled;
        }
        catch
        {
        }

        if (available is not null || installed)
            VoiceInstallCompleted = installed;
    }

    private void RefreshManagedLlamaState()
    {
        var server = _settings.Settings.ManagedServers.FirstOrDefault(s => !s.EmbeddingsMode)
            ?? _settings.Settings.ManagedServers.FirstOrDefault();
        var configured = server?.ExecutablePath?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(configured) && _llamaSetup.IsInstalled(configured))
        {
            ManagedLlamaReady = true;
            return;
        }

        var root = LocalAiAssetsRoot.Trim();
        if (string.IsNullOrWhiteSpace(root))
            root = SettingsService.ResolveDataRoot(_settings.Settings);
        var installRoot = _llamaSetup.GetDefaultInstallPath(root);
        ManagedLlamaReady = LlamaServerSetupService.ResolveInstalledExecutable(installRoot) is not null;
    }

    private void UpdateVoiceOnboarding(VoiceProviderInfo? provider)
    {
        VoiceOnboardingSteps.Clear();

        if (provider is null)
        {
            VoiceOnboardingSummary = string.Empty;
            VoiceOnboardingRiskNotes = string.Empty;
            OnPropertyChanged(nameof(HasVoiceOnboardingSummary));
            return;
        }

        var plan = _voiceProviders.GetVoiceProvider(provider.Id).InstallPlan();
        VoiceOnboardingSummary = plan.Summary;
        VoiceOnboardingRiskNotes = plan.RiskNotes;
        OnPropertyChanged(nameof(HasVoiceOnboardingSummary));
        foreach (var step in plan.Steps)
            VoiceOnboardingSteps.Add($"{step.Title}: {step.Detail}");
    }

    /// <summary>Returns false to refuse advancing the step (r12 01-settings-lifecycle.md 1.1).</summary>
    private async Task<bool> ApplyStepAsync(int step)
    {
        switch (step)
        {
            case 0:
                return await ApplyDataRootStepAsync();
            case 1:
                // Guard against no runtime options being present
                if (RuntimeOptions.Count == 0) return true;
                foreach (var profile in RuntimeOptions)
                    profile.Enabled = profile.Id == SelectedRuntimeId;
                foreach (var profile in RuntimeOptions)
                    await _runtimeProfiles.SaveAsync(profile.ToProfile());
                return true;
            case 2:
                if (UseStarterModelDownload && (!StarterModelDownloadCompleted || string.IsNullOrWhiteSpace(ModelFolder) || !File.Exists(ModelFolder)))
                {
                    StarterModelDownloadError = $"Download a starter model before continuing. Expected file: {ModelFolder}";
                    _toasts.Show("Model is not ready", StarterModelDownloadError, ToastKind.Error, 7000);
                    return false;
                }
                var server = _settings.Settings.ManagedServers.FirstOrDefault();
                if (server is null)
                {
                    _toasts.Show("No managed server configured", "Add a managed server in Services before setting a model folder.", ToastKind.Warning, 6000);
                    return true;
                }
                server.ModelPath = ModelFolder.Trim();
                if (!File.Exists(server.ModelPath))
                {
                    StarterModelDownloadError = $"The selected model is missing at {server.ModelPath}. Retry the download or choose another model.";
                    return false;
                }
                await _settings.SaveAsync();
                return true;
            case 3:
                if (SelectedVoiceProvider is not null)
                    await _voiceProviders.SetActiveProviderAsync(SelectedVoiceProvider.Id);
                return true;
            default:
                return true;
        }
    }

    /// <summary>
    /// r12 01-settings-lifecycle.md 1.1: re-running the wizard (Settings'
    /// "re-run setup" link) and changing the data root used to call a plain
    /// <c>SaveAsync()</c>, which never migrates - conversations, memories,
    /// RAG, and traces stayed behind in the old root and silently
    /// "disappeared". This mirrors <see cref="SettingsViewModel.SaveAsync"/>:
    /// preview conflicts with the same message the Settings page shows,
    /// build a candidate copy so a failed save cannot leave a half-applied
    /// edit in the live settings, and surface the same migrated-files toast.
    /// </summary>
    private async Task<bool> ApplyDataRootStepAsync()
    {
        var previousDataRoot = _settings.Settings.DataManagement.DataRootDirectory;
        var nextDataRoot = DataRootDirectory.Trim();

        var plan = _settings.PreviewDataRootMigration(previousDataRoot, nextDataRoot);
        if (plan.Conflicts.Count > 0)
        {
            _toasts.Show("Data root not changed",
                $"Move blocked: {plan.Conflicts.Count} existing database file(s) in target.",
                ToastKind.Error, 7000);
            return false;
        }

        var candidate = _settings.Settings.Clone();
        candidate.DataManagement.DataRootDirectory = nextDataRoot;
        candidate.DataManagement.LocalAiAssetsRoot = LocalAiAssetsRoot.Trim();

        try
        {
            var result = await _settings.SaveAsync(candidate, previousDataRoot);
            if (result.DataMigrated)
            {
                var message = $"Moved {result.FilesMoved} database file(s) to {result.CurrentDataRoot}. Backup: {result.BackupDirectory}";
                _toasts.Show("Hermaeus data moved", message, ToastKind.Success, 7000);
            }
        }
        catch (Exception ex)
        {
            _toasts.Show("Data root not changed", ex.Message, ToastKind.Error, 7000);
            return false;
        }

        return true;
    }
}
