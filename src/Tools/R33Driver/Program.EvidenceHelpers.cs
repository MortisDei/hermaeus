using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Agent.Services;
using Hermaeus.Composition;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag;
using Hermaeus.Rag.Embeddings;
using Hermaeus.Rag.Models;
using Hermaeus.Rag.Pipeline;
using Hermaeus.Rag.Retrieval;
using Hermaeus.Rag.Storage;
using Hermaeus.Services;
using Microsoft.Extensions.DependencyInjection;

internal static partial class R33Driver
{
    private static bool IsWithin(string parent, string child)
    {
        var normalizedParent = Path.GetFullPath(parent)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var normalizedChild = Path.GetFullPath(child)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return normalizedChild.StartsWith(
            normalizedParent,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private sealed record RagDriverEvidence(
        string generation_id,
        int generation_count,
        string selected_chunk,
        string planner_notes,
        string context);

    private sealed class DriverEmbeddingService : IEmbeddingService
    {
        public int Dimensions => 1;

        public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new[] { 1f });
        }

        public Task<List<float[]>> EmbedBatchAsync(
            IReadOnlyList<string> texts,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(texts.Select(_ => new[] { 1f }).ToList());
        }
    }

    private sealed class DriverLabRuntimeHost : ILabRuntimeHost
    {
        public DriverLabRuntimeSession Session { get; private set; } = new();

        public Task<ILabRuntimeSession> StartAsync(
            string runId,
            ServerConfig source,
            LabConfiguration configuration,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Session = new DriverLabRuntimeSession();
            Session.EffectiveLaunch = R33Driver.EffectiveLaunch(configuration);
            return Task.FromResult<ILabRuntimeSession>(Session);
        }

        public Task<IReadOnlyList<string>> RecoverOwnedProcessesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class DriverLabRuntimeSession : ILabRuntimeSession
    {
        private int _stopCount;

        public string OwnershipId { get; } = $"r33-driver-{Guid.NewGuid():N}";
        public int Port => 49_152;
        public bool IsRunning => Volatile.Read(ref _stopCount) == 0;
        public ManagedProcessReference Process => new(Environment.ProcessId, DateTime.UtcNow);
        public EffectiveLaunchObservation? EffectiveLaunch { get; set; }
        public int StopCount => Volatile.Read(ref _stopCount);

        public Task StopAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _stopCount);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DriverVoiceProviderRegistry : IVoiceProviderRegistry
    {
        public DriverVoiceProvider Provider { get; } = new();
        private VoiceProvider _active = VoiceProvider.KokoroNative;

        public IReadOnlyList<VoiceProviderInfo> GetAvailableProviders() =>
        [
            new VoiceProviderInfo(
                VoiceProvider.KokoroNative,
                "R33 driver voice",
                "Deterministic driver provider.",
                VoiceProviderCategory.Recommended,
                true,
                VoiceCapability.TextToSpeech | VoiceCapability.Local)
        ];

        public VoiceProvider GetActiveProvider() => _active;

        public IVoiceProvider GetActiveVoiceProvider() => Provider;

        public IVoiceProvider GetVoiceProvider(VoiceProvider provider) => provider == Provider.Id
            ? Provider
            : throw new ArgumentException($"Unknown driver voice provider: {provider}");

        public Task SetActiveProviderAsync(VoiceProvider provider)
        {
            if (provider != Provider.Id)
                throw new ArgumentException($"Unknown driver voice provider: {provider}");
            _active = provider;
            return Task.CompletedTask;
        }

        public VoiceProviderConfig GetProviderConfig(VoiceProvider provider) =>
            new(provider.ToString());

        public Task SetProviderConfigAsync(VoiceProvider provider, VoiceProviderConfig config) =>
            Task.CompletedTask;

        public ITtsService GetActiveTtsService() =>
            throw new NotSupportedException("The R33 driver exercises IVoiceOrchestrator, not the legacy TTS facade.");
    }

    private sealed class DriverVoiceProvider : IVoiceProvider
    {
        public VoiceProvider Id => VoiceProvider.KokoroNative;
        public string DisplayName => "R33 driver voice";
        public VoiceCapability Capabilities => VoiceCapability.TextToSpeech | VoiceCapability.Local;
        public (int Major, int Minor)? RequiredPythonVersion => null;
        public bool IsInstalled => true;
        public int SynthesisCount { get; private set; }

        public VoiceProviderDetection Detect() =>
            new(true, "Deterministic driver voice is available.", "No external voice process is used.");

        public VoiceInstallPlan InstallPlan() =>
            new("No installation is required.", [], "Driver-only provider.");

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<VoiceHealth> HealthCheckAsync(CancellationToken ct = default) =>
            Task.FromResult(new VoiceHealth(VoiceHealthStatus.Healthy, "Ready", "Driver provider."));

        public Task<IReadOnlyList<VoiceDefinition>> ListVoicesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<VoiceDefinition>>([new("driver", "Driver voice")]);

        public Task<VoiceSynthesisResult> GenerateSpeechAsync(
            VoiceSynthesisRequest request,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            SynthesisCount++;
            return Task.FromResult(new VoiceSynthesisResult(true, "Driver voice captured."));
        }
    }

    private sealed class ScriptedLlm : ILlmService
    {
        private int _calls;
        private int _sawRetrievalContext;

        public string ProviderName => "R33 driver";
        public bool IsConfigured => true;
        public bool SawRetrievalContext => Volatile.Read(ref _sawRetrievalContext) != 0;

        public Task<List<LlmModel>> GetModelsAsync(CancellationToken ct = default) =>
            Task.FromResult(new List<LlmModel>
            {
                new()
                {
                    Id = "r33-driver-model",
                    Name = "R33 driver model",
                    Provider = "R33 driver",
                    ProviderTag = "driver",
                    IsVisible = true,
                    SupportsOutputConstraints = false
                }
            });

        public async IAsyncEnumerable<LlmStreamEvent> StreamChatAsync(
            string modelId,
            IReadOnlyList<ChatMessage> messages,
            LlmChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (messages.Any(message => message.Content.Contains(
                    "shared lifecycle context",
                    StringComparison.Ordinal)))
                Interlocked.Exchange(ref _sawRetrievalContext, 1);

            var response = Interlocked.Increment(ref _calls) == 1
                ? """
                  {
                    "thought_summary": "Prepare the requested marker edit.",
                    "current_step": "Awaiting approval for the marker edit.",
                    "next_action": {
                      "type": "tool",
                      "tool_name": "edit_file",
                      "arguments": {
                        "relative_path": "r33-driver.md",
                        "old_string": "before",
                        "new_string": "after"
                      },
                      "requires_approval": true,
                      "risk_level": "high"
                    },
                    "state_update": {
                      "completed": [],
                      "pending": ["Approve the marker edit."],
                      "new_facts": [],
                      "blockers": []
                    },
                    "user_message": "Review the prepared marker edit.",
                    "reservations": []
                  }
                  """
                : """
                  {
                    "thought_summary": "The approved marker edit is complete.",
                    "current_step": "Finished the driver check.",
                    "next_action": {
                      "type": "final",
                      "tool_name": null,
                      "arguments": {},
                      "requires_approval": false,
                      "risk_level": "none"
                    },
                    "state_update": {
                      "completed": ["Change the marker."],
                      "pending": [],
                      "new_facts": ["The marker now reads after."],
                      "blockers": []
                    },
                    "user_message": "The prepared marker edit was applied and verified.",
                    "reservations": []
                  }
                  """;

            yield return new LlmStreamEvent(response);
            await Task.CompletedTask;
        }
    }
}
