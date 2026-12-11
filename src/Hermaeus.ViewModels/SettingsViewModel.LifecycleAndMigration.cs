using System.ComponentModel;
using System.Collections.Specialized;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using Hermaeus.Services.ProcessManagement;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class SettingsViewModel
{
    [RelayCommand]
    private void Reset() => Reload();

    public void Shutdown() => _ = ShutdownAsync();

    public Task ShutdownAsync()
    {
        lock (_shutdownGate)
            return _shutdownTask ??= ShutdownCoreAsync();
    }

    private async Task ShutdownCoreAsync()
    {
        CancellationTokenSource? current;
        Task? pending;
        lock (_autoSaveGate)
        {
            _isShuttingDown = true;
            current = _autoSaveCts;
            pending = _autoSaveTask;
            _autoSaveCts = null;
            _autoSaveTask = null;
        }

        var hadPendingAutoSave = current is not null;
        if (current is not null)
            current.Cancel();

        if (pending is not null)
        {
            try { await pending; }
            catch (OperationCanceledException) { }
        }

        current?.Dispose();
        if (hadPendingAutoSave)
        {
            // The debounce delay is no longer relevant once shutdown has
            // started. Persist the current editor values immediately, while
            // retaining the configured data root and runtime settings exactly
            // as the ordinary autosave path does.
            await SaveCoreAsync(showToast: false, CancellationToken.None,
                allowDataRootMigration: false, applyRuntimeState: false);
        }

        Tts.Dispose();
        _xttsProcess.Stop();
        _kokoroProcess.Stop();
        _localApiProcess.Stop();
    }

    private void CancelAutoSave()
    {
        CancellationTokenSource? current;
        lock (_autoSaveGate)
        {
            current = _autoSaveCts;
            _autoSaveCts = null;
            _autoSaveTask = null;
        }

        CancelAndDispose(current);
    }

    private void CompleteAutoSave(CancellationTokenSource completed)
    {
        var ownsSource = false;
        lock (_autoSaveGate)
        {
            if (ReferenceEquals(_autoSaveCts, completed))
            {
                _autoSaveCts = null;
                _autoSaveTask = null;
                ownsSource = true;
            }
        }

        if (ownsSource)
            completed.Dispose();
    }

    private bool IsCurrentAutoSave(CancellationTokenSource candidate)
    {
        lock (_autoSaveGate)
            return ReferenceEquals(_autoSaveCts, candidate);
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;

        cts.Cancel();
        cts.Dispose();
    }

    /// <summary>
    /// Starts or stops the Hermaeus.LocalApi child process to match
    /// <c>LocalApi.Enabled</c>. Called after every settings save (so toggling
    /// the checkbox takes effect immediately) and once at app startup.
    /// </summary>
    public async Task EnsureLocalApiRunningStateAsync()
    {
        try
        {
            await _localApiProcess.EnsureRunningStateAsync(_svc.Settings);
        }
        catch (Exception ex)
        {
            _toasts.Show("Local API settings did not apply", ex.Message, ToastKind.Warning);
        }
    }

    private void ApplyTtsTo(AppSettings settings)
    {
        settings.Tts.Enabled = Tts.TtsEnabled;
        settings.Tts.ServiceUrl = Tts.TtsServiceUrl;
        settings.Tts.Speaker = Tts.TtsSpeaker;
        settings.Tts.PythonPath = Tts.TtsPythonPath.Trim();
        settings.Tts.ScriptPath = Tts.TtsScriptPath.Trim();
        settings.Tts.ModelDirectory = Tts.TtsModelDirectory.Trim();
        settings.Tts.OutputDirectory = Tts.TtsOutputDirectory.Trim();
        settings.Tts.VoiceDirectory = Tts.TtsVoiceDirectory.Trim();
        settings.Tts.Device = Tts.TtsDevice;
        settings.Tts.ModelVersion = Tts.TtsModelVersion.Trim();
        settings.Tts.Speed = Tts.TtsSpeed;
        settings.Tts.Preload = Tts.TtsPreload;
        settings.Tts.VoiceProvider = VoiceProviderIdentity.CanonicalId(Tts.SelectedVoiceProviderId);
        Tts.ApplyVoiceOrchestrationTo(settings.Tts);
    }

    private Task CommitDataRootMigrationAsync(DataMigrationPlan plan) =>
        SaveCoreAsync(showToast: true, CancellationToken.None, allowDataRootMigration: true, migrationPlan: plan);

    private DataMigrationPlan BuildDataRootMigrationPlan(string previousDataRoot, string nextDataRoot) =>
        _svc.PreviewDataRootMigration(previousDataRoot, nextDataRoot);

    private string ResolveDataRoot()
    {
        var configured = _svc.Settings.DataManagement.DataRootDirectory?.Trim();
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hermaeus")
            : Path.GetFullPath(configured);
    }
}
