using System.Linq;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class DoctorViewModel
{
    [RelayCommand]
    private async Task RunFix(DoctorCheck? check)
    {
        // Older callers and tests can still construct a non-ready DoctorCheck
        // with the legacy CanFix-only shape. The rendered UI uses HasAction,
        // while this narrow compatibility path keeps direct command callers
        // working until they refresh their report.
        var hasLegacyAction = check is not null
            && check.ActionKind == DoctorActionKind.None
            && check.CanFix
            && check.Status != DoctorCheckStatus.Ready;
        if (check is null || (!check.HasAction && !hasLegacyAction))
        {
            _toasts.Show("No action available", "This check is informational or has no action available in its current state.", ToastKind.Info, 4000);
            return;
        }

        // Special-case reranker installation: perform install action via doctor service
        if (check.Key == "reranker")
        {
            await RunInstallAsync(
                () => IsInstallingReranker,
                v => IsInstallingReranker = v,
                s => RerankerProgress = s,
                (p, ct) => _doctor.InstallRerankerAssetsAsync(p, ct),
                "Reranker installed", "Reranker assets installed.",
                "Reranker install failed", "Reranker install cancelled");
            return;
        }

        if (check.Key == "kokoro-native")
        {
            var retry = check.FixLabel.StartsWith("Retry", StringComparison.OrdinalIgnoreCase);
            await RunInstallAsync(
                () => IsInstallingNativeKokoro,
                v => IsInstallingNativeKokoro = v,
                s => NativeKokoroProgress = s,
                (p, ct) => _doctor.InstallNativeKokoroAssetsAsync(p, ct),
                retry ? "Kokoro (native) health restored" : "Kokoro (native) installed",
                retry ? "Kokoro native assets were present and the ONNX session was retried." : "Kokoro native ONNX model and voices installed.",
                retry ? "Kokoro (native) retry failed" : "Kokoro (native) install failed",
                retry ? "Kokoro (native) health retry cancelled" : "Kokoro (native) install cancelled");
            return;
        }

        if (check.Key == "speech-recognition")
        {
            await RunInstallAsync(
                () => IsInstallingSpeechRecognition,
                v => IsInstallingSpeechRecognition = v,
                s => SpeechRecognitionProgress = s,
                (p, ct) => _doctor.InstallSpeechRecognitionAssetsAsync(p, ct),
                "Speech recognition installed", "Speech recognition ONNX model installed.",
                "Speech recognition install failed", "Speech recognition install cancelled");
            return;
        }

        if (check.Key is "embedding-model" or "embedding-model-update")
        {
            await RunInstallAsync(
                () => IsInstallingEmbeddingModel,
                v => IsInstallingEmbeddingModel = v,
                HandleEmbeddingProgress,
                (p, ct) => _doctor.InstallEmbeddingModelAsync(p, ct),
                "Embedding model installed", "Embedding model downloaded and configured.",
                "Embedding model install failed", "Embedding install cancelled",
                RequestStopRunningEmbeddingServersForModelChange,
                RequestRestartServers);
            return;
        }

        var wantsLlamaDownload = check.Key == "llama-server" && check.FixLabel.StartsWith("Download", StringComparison.OrdinalIgnoreCase);
        if ((check.Key == "llama-server-update"
                && check.FixLabel.StartsWith("Update", StringComparison.OrdinalIgnoreCase))
            || wantsLlamaDownload)
        {
            await RunLlamaUpdateAsync();
            return;
        }

        if ((check.ActionKind == DoctorActionKind.OpenExternal || hasLegacyAction) && check.Key == "app-update")
        {
            if (RequestOpenUrl is null)
            {
                _toasts.Show("Cannot open browser", "Opening a URL is not configured.", ToastKind.Warning, 4000);
                return;
            }

            RequestOpenUrl(HermaeusReleasesPageUrl);
            return;
        }

        if (RequestNavigate is null)
        {
            _toasts.Show("Navigation unavailable", "Doctor navigation is not configured.", ToastKind.Warning, 4000);
            return;
        }

        var target = check.Category switch
        {
            "Runtime" => "services",
            "RAG" => "rag",
            "System" => "system",
            "Voice" => "settings",
            "Security" => "settings",
            "Storage" => "settings",
            _ => "settings"
        };

        if (check.Target is { } typedTarget && RequestNavigateToTarget is not null)
            RequestNavigateToTarget(typedTarget);
        else
            RequestNavigate?.Invoke(target);
    }

    [RelayCommand]
    private void RunSecondaryAction(DoctorCheck? check)
    {
        if (check is null || !check.HasSecondaryAction)
            return;

        if (RequestNavigateToTarget is not null)
        {
            RequestNavigateToTarget(check.Target ?? new DoctorActionTarget("services"));
            return;
        }

        if (RequestNavigate is not null)
        {
            RequestNavigate("services");
            return;
        }

        _toasts.Show("Navigation unavailable", "Doctor navigation is not configured.", ToastKind.Warning, 4000);
    }
}
