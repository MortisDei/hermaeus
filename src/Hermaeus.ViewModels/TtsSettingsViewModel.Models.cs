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

/// <summary>One row of the per-channel voice settings editor (Settings > Voice).</summary>
public partial class VoiceChannelSettingViewModel : ObservableObject
{
    /// <summary>r24: display sentinel for "use the global voice" in the channel voice picker;
    /// never itself stored - <see cref="VoiceDisplay"/> maps it to/from an empty <see cref="VoiceId"/>.</summary>
    public const string DefaultVoiceLabel = "(Default voice)";

    public VoiceChannel Channel { get; }
    public string DisplayName { get; }
    /// <summary>
    /// Per-row catalogue owned by this channel. Each editable ComboBox gets its
    /// own collection instance so a provider refresh cannot share stale items
    /// or selection state between rows.
    /// </summary>
    public UiBoundCollection<string> VoiceOptions { get; }

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _voiceId = string.Empty;

    /// <summary>Set by the owning <see cref="TtsSettingsViewModel"/> whenever the active
    /// voice provider changes; drives <see cref="ShowsRemoteNotice"/> (r6 03-platform-cleanup.md 3.4).</summary>
    [ObservableProperty] private bool _remoteProviderActive;

    /// <summary>True when this channel is enabled and the active provider sends spoken text off-machine.</summary>
    public bool ShowsRemoteNotice => Enabled && RemoteProviderActive;

    /// <summary>r24: the channel voice picker's bound text - a provider voice id, or
    /// <see cref="DefaultVoiceLabel"/> for "use the global voice".</summary>
    public string VoiceDisplay
    {
        get => string.IsNullOrEmpty(VoiceId) ? DefaultVoiceLabel : VoiceId;
        set
        {
            if (string.Equals(value, DefaultVoiceLabel, StringComparison.Ordinal))
            {
                VoiceId = string.Empty;
                return;
            }

            // An empty edit is not a deliberate channel reset. The explicit
            // default sentinel remains the way to select the global voice,
            // while transient empty edits preserve the last real choice.
            if (string.IsNullOrWhiteSpace(value))
                return;

            VoiceId = value.Trim();
        }
    }

    public VoiceChannelSettingViewModel(
        VoiceChannel channel,
        string displayName,
        UiBoundCollection<string>? voiceOptions = null)
    {
        Channel = channel;
        DisplayName = displayName;
        VoiceOptions = voiceOptions ?? [];
    }

    partial void OnEnabledChanged(bool value) => OnPropertyChanged(nameof(ShowsRemoteNotice));
    partial void OnRemoteProviderActiveChanged(bool value) => OnPropertyChanged(nameof(ShowsRemoteNotice));
    partial void OnVoiceIdChanged(string value) => OnPropertyChanged(nameof(VoiceDisplay));
}

public partial class AudioFeedbackToggleViewModel : ObservableObject
{
    public AudioFeedbackEventKind Kind { get; }
    public string DisplayName { get; }
    [ObservableProperty] private bool _enabled;

    public AudioFeedbackToggleViewModel(AudioFeedbackEventKind kind)
    {
        Kind = kind;
        DisplayName = kind.ToString();
    }
}
