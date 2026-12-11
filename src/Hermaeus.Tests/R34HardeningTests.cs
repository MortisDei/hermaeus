using System.Reflection;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.LocalApi;
using Hermaeus.Services;
using Xunit;

namespace Hermaeus.Tests;

public sealed class R34HardeningTests
{
    private sealed class SlowSnapshotSource(TaskCompletionSource gate) : IResourceSnapshotSource
    {
        public async Task<ResourceSnapshot> CaptureAsync(CancellationToken ct = default)
        {
            await gate.Task.WaitAsync(ct);
            return new ResourceSnapshot(
                "snap-1",
                new HardwareIdentityV2("test-os", "x64", "test-backend", "test-gpu", 1_000, 1_000, "driver", "one-device", IdentityCompleteness.Complete),
                DateTime.UtcNow,
                [],
                [],
                [],
                [],
                []);
        }
    }

    private sealed class EmptyRegistry : IResourceConsumerRegistry
    {
        public IReadOnlyList<ResourceConsumerDescriptor> Consumers => [];
        public void RegisterConsumer(ResourceConsumerDescriptor descriptor) { }
        public void RegisterAllocation(ResourceAllocation allocation) { }
        public void UpdateAllocation(ResourceAllocation allocation) { }
        public bool RemoveAllocation(string allocationId) => false;
        public bool TryReleaseAllocation(string allocationId) => false;
        public Task<ResourceSnapshot> CaptureSnapshotAsync(ResourceSnapshotCapture capture, CancellationToken ct = default) =>
            throw new NotImplementedException();
    }

    [Fact]
    public async Task ResourceCoordinator_history_properties_do_not_block_while_PlanAsync_captures_snapshot()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = new ResourceCoordinator(new SlowSnapshotSource(gate), new EmptyRegistry());

        var planTask = coordinator.PlanAsync(new ResourceAdmissionRequest(
            "consumer-1",
            new ResourceAllocation(
                "alloc-1",
                "consumer-1",
                null,
                ResourceLifecycleState.Starting,
                null,
                [],
                null,
                null,
                [],
                DateTime.UtcNow,
                []),
            new ResourceHeadroomPolicy(0, 0, 0, 0, 0, 0, TimeSpan.FromMinutes(1))));

        // Reading RecentPlans / RecentReleaseReceipts must return immediately without waiting on _decisionGate.
        var readTask = Task.Run(() => (coordinator.RecentPlans.Count, coordinator.RecentReleaseReceipts.Count));
        var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(readTask, completed);

        gate.SetResult();
        await planTask;
        Assert.Single(coordinator.RecentPlans);
    }

    [Fact]
    public void LocalApiEndpoints_BuildChatOptions_respects_profile_and_settings_temperature_precedence()
    {
        var method = typeof(LocalApiEndpoints).GetMethod(
            "BuildChatOptions",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var defaults = new LlmSettings { Temperature = 0.25 };
        var profile = new ModelProfile { DefaultTemperature = 0.55 };

        var reqExplicit = new ChatCompletionRequest(
            "m1",
            [new ChatMessageDto("user", "hi")],
            Temperature: 0.9,
            MaxTokens: null);
        var optExplicit = (LlmChatOptions)method!.Invoke(null, [reqExplicit, defaults, profile])!;
        Assert.Equal(0.9, optExplicit.Temperature);

        var reqProfile = new ChatCompletionRequest(
            "m1",
            [new ChatMessageDto("user", "hi")],
            Temperature: null,
            MaxTokens: null);
        var optProfile = (LlmChatOptions)method.Invoke(null, [reqProfile, defaults, profile])!;
        Assert.Equal(0.55, optProfile.Temperature);

        var optDefaults = (LlmChatOptions)method.Invoke(null, [reqProfile, defaults, null])!;
        Assert.Equal(0.25, optDefaults.Temperature);
    }
}
