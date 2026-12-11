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
    /// <summary>
    /// llama.cpp may leave Flash Attention disabled when auto is selected for a quantized
    /// V cache. Inform-only - never auto-changes either field; the user can launch with
    /// exactly what they chose regardless.
    /// </summary>
    public bool NeedsFlashAttentionForQuantizedV =>
        KvCacheMath.RequiresRuntimeAdvertisement(KvCacheTypeV)
        && !string.Equals(FlashAttention, "on", StringComparison.OrdinalIgnoreCase);

    private static string EffectiveKvCacheType(ServerConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.KvCacheType)
            && !string.Equals(config.KvCacheType, "f16", StringComparison.OrdinalIgnoreCase))
            return config.KvCacheType;
        if (!string.IsNullOrWhiteSpace(config.KvCacheTypeK)
            && !string.Equals(config.KvCacheTypeK, "f16", StringComparison.OrdinalIgnoreCase))
            return config.KvCacheTypeK;
        return "f16";
    }

    private void WarnForExtraArgs()
    {
        var warning = _trust.AnalyzeServerExtraArgs(BuildConfig(), DateTime.UtcNow).FirstOrDefault();
        if (warning is not null)
            _toasts.Show("Network exposure warning", warning.Recommendation, ToastKind.Warning, 7000);
    }

    private RuntimeLogEntry MapLog(string line)
    {
        var lowered = line.ToLowerInvariant();
        var level = RuntimeLogClassifier.ClassifyLevel(line);
        if (level == RuntimeLogLevel.Info &&
            (lowered.Contains("slot", StringComparison.Ordinal) || lowered.Contains("kv cache", StringComparison.Ordinal)))
            level = RuntimeLogLevel.Debug;

        var category = lowered.Contains("starting") || lowered.Contains("launched") || lowered.Contains("ready")
            ? RuntimeLogCategory.Startup
            : lowered.Contains("model") || lowered.Contains("gguf")
                ? RuntimeLogCategory.ModelLoad
                : lowered.Contains("http") || lowered.Contains("port") || lowered.Contains("listen")
                    ? RuntimeLogCategory.Network
                    : lowered.Contains("voice") || lowered.Contains("tts")
                        ? RuntimeLogCategory.Voice
                        : RuntimeLogCategory.Service;

        return new RuntimeLogEntry(DateTime.UtcNow, level, category, line);
    }

    /// <summary>Set by <see cref="Dispose"/>; lets tests confirm a row dropped from settings during <see cref="ServicesViewModel.Rebuild"/> was actually disposed, not just removed from the collection.</summary>
    public bool IsDisposed { get; private set; }

    public void Dispose()
    {
        IsDisposed = true;
        if (_runtimeRegistry is not null)
            _runtimeRegistry.Release(_config.Id, _mgr);
        else
            _mgr.Dispose();
    }
}
