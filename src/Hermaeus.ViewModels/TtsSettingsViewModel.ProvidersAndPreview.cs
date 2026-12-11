using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using Hermaeus.Services.ProcessManagement;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class TtsSettingsViewModel
{
    private static void CancelVoiceRefresh(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
            return;

        cancellation.Cancel();
    }

    [RelayCommand]
    private async Task PreviewTtsVoiceAsync()
    {
        if (string.IsNullOrWhiteSpace(TtsPreviewText))
        {
            _toasts.Show("Nothing to preview", "Enter some text before playing the voice preview.", ToastKind.Info, 5000);
            return;
        }

        try
        {
            await _tts.PreviewVoiceAsync(TtsSpeaker, TtsPreviewText);
            _toasts.Show("Voice preview played", string.IsNullOrWhiteSpace(TtsSpeaker) ? "default" : TtsSpeaker, ToastKind.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show("Voice preview failed", ex.Message, ToastKind.Error, 7000);
        }
    }

    [RelayCommand]
    private async Task ImportTtsVoiceSampleAsync()
    {
        if (RequestTtsVoiceSamplePicker is null)
        {
            _toasts.Show("Voice import unavailable", "Voice sample picker is not available in this view.", ToastKind.Warning, 5000);
            return;
        }

        await RequestTtsVoiceSamplePicker();
    }

    public async Task ProbeActiveProviderHealthAsync(CancellationToken ct = default)
    {
        VoiceProvider active;
        try
        {
            active = _voiceProviderRegistry.GetActiveProvider();
            _lastHealthProvider = active;
            var provider = _voiceProviderRegistry.GetVoiceProvider(active);
            var health = await provider.HealthCheckAsync(ct);
            _lastHealthStatus = health.Status;
            _externalServiceRunning = health.Status == VoiceHealthStatus.Healthy;
            TtsStatus = health.Summary;
        }
        catch (Exception ex)
        {
            active = _voiceProviderRegistry.GetActiveProvider();
            _lastHealthProvider = active;
            _lastHealthStatus = VoiceHealthStatus.Unhealthy;
            _externalServiceRunning = false;
            TtsStatus = ex.Message;
        }
        ApplyXttsStatus();
    }

    public async Task ImportTtsVoiceSampleAsync(string sourcePath)
    {
        try
        {
            var imported = await _tts.ImportVoiceSampleAsync(sourcePath, TtsCloneDisplayName);
            TtsSpeaker = imported;
            await RefreshTtsVoicesAsync();
            _toasts.Show("Voice imported", Path.GetFileName(imported), ToastKind.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show("Voice import failed", ex.Message, ToastKind.Error, 7000);
        }
    }

    private bool CanStartTts() => IsServerManagedProvider && !IsTtsRunning;
    private bool CanStopTts() => IsServerManagedProvider && IsTtsRunning;

    partial void OnSelectedVoiceProviderChanged(string value)
    {
        SupersedeVoiceRefresh();
        _lastHealthProvider = null;
        _lastHealthStatus = null;
        OnPropertyChanged(nameof(ChannelVoiceDiscoveryStatus));
        NotifyProviderDependentProperties();
        ApplyXttsStatus();
        if (_isReloading)
            return;

        _ = ActivateSelectedProviderAsync(value);
    }

    private async Task ActivateSelectedProviderAsync(string providerName)
    {
        var provider = VoiceProviders.FirstOrDefault(p => p.Name.Equals(providerName, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
            return;

        try
        {
            await _voiceProviderRegistry.SetActiveProviderAsync(provider.Id);
            if ((provider.Id == VoiceProvider.Kokoro || provider.Id == VoiceProvider.KokoroNative) && string.IsNullOrWhiteSpace(TtsSpeaker))
                TtsSpeaker = "af_heart";
            await RefreshTtsVoicesAsync();
            NotifyProviderDependentProperties();
            ApplyXttsStatus();
        }
        catch (Exception ex)
        {
            _toasts.Show("Provider change failed", ex.Message, ToastKind.Error, 6000);
        }
    }

    private void NotifyProviderDependentProperties()
    {
        OnPropertyChanged(nameof(IsXttsV2Provider));
        OnPropertyChanged(nameof(IsKokoroProvider));
        OnPropertyChanged(nameof(IsKokoroNativeProvider));
        OnPropertyChanged(nameof(IsF5TtsProvider));
        OnPropertyChanged(nameof(IsOpenAiProvider));
        OnPropertyChanged(nameof(IsServerManagedProvider));
        OnPropertyChanged(nameof(ShowsXttsFields));
        OnPropertyChanged(nameof(ShowsVoiceSampleFields));
        OnPropertyChanged(nameof(ShowsPythonFields));
        OnPropertyChanged(nameof(IsSelectedProviderRemote));

        var remote = IsSelectedProviderRemote;
        foreach (var channel in VoiceChannels)
            channel.RemoteProviderActive = remote;
    }

    private string NormalizeProviderName(string providerName)
    {
        var match = VoiceProviders.FirstOrDefault(p =>
            p.Name.Equals(providerName, StringComparison.OrdinalIgnoreCase)
            || p.Id.ToString().Equals(providerName, StringComparison.OrdinalIgnoreCase));
        return match?.Name ?? "Kokoro (native)";
    }
}
