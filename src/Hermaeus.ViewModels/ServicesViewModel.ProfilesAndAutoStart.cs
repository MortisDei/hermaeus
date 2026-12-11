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

public partial class ServicesViewModel
{
    /// <summary>
    /// Stops only managed embedding servers that are actually running. Doctor
    /// uses this around a verified embedding-model migration so the process is
    /// restarted with the new path and cannot continue serving the old vector
    /// dimensions.
    /// </summary>
    public async Task<IReadOnlyList<string>> StopRunningEmbeddingServersForModelChangeAsync()
    {
        var stopped = Servers
            .Where(server => server.EmbeddingsMode && server.IsRunning)
            .Select(server => server.Id)
            .ToList();

        foreach (var id in stopped)
        {
            var server = Servers.FirstOrDefault(candidate => candidate.Id == id);
            if (server is not null)
                await server.StopAndWaitAsync();
        }

        return stopped;
    }

    /// <summary>Restarts exactly the servers named by id (r19 2.2), re-syncing each from its
    /// possibly just-updated <see cref="ServerConfig.ExecutablePath"/> first. Safe to call with
    /// ids for servers that no longer exist or are already running; both are no-ops.</summary>
    public virtual async Task RestartServersAsync(IReadOnlyList<string> serverIds)
    {
        foreach (var id in serverIds)
        {
            var server = Servers.FirstOrDefault(s => s.Id == id);
            if (server is null || !server.IsStopped) continue;
            server.SyncExecutablePathFromConfig();
            server.SyncModelPathFromConfig();
            await server.StartCommand.ExecuteAsync(null);
            server.RefreshStatusFromManager();
        }
    }

    /// <summary>
    /// Re-syncs every server row's displayed <c>ExecutablePath</c> from its
    /// underlying config, without starting or stopping anything. An llama.cpp
    /// update rewrites <c>ExecutablePath</c> on every <see cref="ServerConfig"/>
    /// unconditionally, including ones that were not running (and so are never
    /// named in <see cref="RestartServersAsync"/>'s server-id list); those rows
    /// would otherwise keep showing the pre-update path until the next app
    /// restart rebuilds them from settings.
    /// </summary>
    public void SyncAllExecutablePathsFromConfig()
    {
        foreach (var server in Servers)
            server.SyncExecutablePathFromConfig();
    }

    private static bool LooksLikeLlamaServerExecutable(string executablePath) =>
        !string.IsNullOrWhiteSpace(executablePath)
        && Path.GetFileName(executablePath.Trim()).Contains("llama-server", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private async Task AddRuntimeProfileAsync()
    {
        var profile = new RuntimeProfile
        {
            Name = "New runtime",
            Kind = RuntimeKind.OpenAiCompatible,
            BaseUrl = "http://127.0.0.1:8080",
            Enabled = true
        };
        await _runtimeProfiles.SaveAsync(profile);
        _toasts.Show("Runtime added", "Configure the new runtime profile before using it.", ToastKind.Info);
    }

    [RelayCommand]
    private async Task SaveRuntimeProfileAsync(RuntimeProfileViewModel? item)
    {
        if (item is null) return;
        await _runtimeProfiles.SaveAsync(item.ToProfile());
        if (item.HasUnsafeHost)
            _toasts.Show("Unsafe host warning", "0.0.0.0 exposes this runtime beyond localhost. Use it only when you intend network access.", ToastKind.Warning, 7000);
        else
            _toasts.Show("Runtime saved", $"{item.Name} was updated.", ToastKind.Success);
    }

    [RelayCommand]
    private async Task DeleteRuntimeProfileAsync(RuntimeProfileViewModel? item)
    {
        if (item is null) return;
        await _runtimeProfiles.DeleteAsync(item.Id);
        _toasts.Show("Runtime deleted", $"{item.Name} was removed.", ToastKind.Info);
    }

    [RelayCommand]
    private async Task CheckRuntimeProfileAsync(RuntimeProfileViewModel? item)
    {
        if (item is null) return;
        item.IsChecking = true;
        try
        {
            var health = await _runtimeProfiles.CheckHealthAsync(item.ToProfile());
            item.HealthMessage = health.Message;
            item.IsHealthy = health.IsHealthy;
            _runtimeLogs.Add(new RuntimeLogEntry(
                DateTime.UtcNow,
                health.IsHealthy ? RuntimeLogLevel.Info : RuntimeLogLevel.Warning,
                RuntimeLogCategory.Network,
                $"Runtime {item.Name} health: {health.Message}"));
            _toasts.Show(health.IsHealthy ? "Runtime healthy" : "Runtime unavailable",
                $"{item.Name}: {health.Message}",
                health.IsHealthy ? ToastKind.Success : ToastKind.Warning);
        }
        finally
        {
            item.IsChecking = false;
        }
    }

    /// <summary>
    /// r27 01-startup-that-never-waits.md 1.2: every configured server starts at
    /// once. Sequentially, each one awaited a full model load behind
    /// WaitForHealthAsync's five-minute deadline before the next was even
    /// launched, and two servers on separate ports and separate processes have
    /// no reason to wait for each other.
    /// </summary>
    public Task AutoStartAllAsync(CancellationToken ct = default) =>
        Task.WhenAll(SelectAutoStartTargets(Servers).Select(server => TimedAutoStartAsync(server, ct)));

    private async Task TimedAutoStartAsync(ServerProcessViewModel server, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await server.AutoStartIfConfiguredAsync(ct);
        _startupTiming?.RecordServerStart(new StartupServerStart(server.Name, sw.ElapsedMilliseconds, server.IsRunning));
    }

    /// <summary>
    /// The servers <see cref="AutoStartAllAsync"/> actually launches: at most one
    /// per port. StartAsync's port preflight and StopSamePortPeersBeforeStartAsync
    /// both assume they are looking at settled state, so two concurrent starts on
    /// one port could both pass the preflight. The rest keep today's behaviour of
    /// being stopped or refused. Pure and static so this is testable without a
    /// process.
    /// </summary>
    /// <summary>
    /// r27 01 1.3: the managed non-embedding server Chat is currently waiting on,
    /// or null. Embedding servers are excluded because listing chat models never
    /// depended on one.
    /// </summary>
    public ChatWarmingServer? GetWarmingChatServer()
    {
        var starting = Servers.FirstOrDefault(s => !s.EmbeddingsMode && s.IsStarting);
        if (starting is null)
            return null;

        var since = starting.StartingSinceUtc ?? DateTime.UtcNow;
        return new ChatWarmingServer(starting.Name, DateTime.UtcNow - since);
    }

    public static IReadOnlyList<ServerProcessViewModel> SelectAutoStartTargets(IEnumerable<ServerProcessViewModel> servers) =>
        servers
            .Where(s => s.WillAutoStart)
            .GroupBy(s => s.Port)
            .Select(g => g.First())
            .ToList();

    public async Task<IReadOnlyList<string>> StopRunningNonEmbeddingServersAsync()
    {
        var suspended = Servers
            .Where(s => s.IsRunning && !s.EmbeddingsMode)
            .Select(s => s.Id)
            .ToList();

        foreach (var serverId in suspended)
        {
            var server = Servers.FirstOrDefault(s => s.Id == serverId);
            if (server is not null)
                await server.StopAndWaitAsync();
        }

        return await Task.FromResult(suspended);
    }

    public virtual async Task<IReadOnlyList<string>> SuspendRunningServersAsync(IEnumerable<string> serverIds)
    {
        var requested = serverIds.ToHashSet(StringComparer.Ordinal);
        var suspended = Servers.Where(server => requested.Contains(server.Id) && server.IsRunning)
            .Select(server => server.Id).ToArray();
        try
        {
            foreach (var id in suspended)
                await Servers.First(server => server.Id == id).StopAndWaitAsync();
        }
        catch (Exception stopFailure)
        {
            try
            {
                await RestartServersAsync(suspended);
            }
            catch (Exception restoreFailure)
            {
                throw new AggregateException(
                    "A managed server could not be suspended and the earlier servers could not all be restored.",
                    stopFailure,
                    restoreFailure);
            }

            throw;
        }

        return suspended;
    }

    public async Task<IReadOnlyList<string>> PrepareEmbeddingServerForWorkAsync()
    {
        var suspended = await StopRunningNonEmbeddingServersAsync();
        var embeddingServer = Servers.FirstOrDefault(s => s.EmbeddingsMode);
        if (embeddingServer is not null)
            await embeddingServer.StartIfStoppedAsync();
        return suspended;
    }

    public async Task RestartServersAsync(IEnumerable<string> serverIds)
    {
        foreach (var serverId in serverIds)
        {
            var server = Servers.FirstOrDefault(s => s.Id == serverId);
            if (server is null)
                continue;

            await server.StartIfStoppedAsync();
        }
    }

    public void StopAll()
    {
        foreach (var srv in Servers)
            srv.StopIfRunning();
    }

    public async Task StopAllAsync(CancellationToken ct = default)
    {
        foreach (var srv in Servers)
            await srv.StopAndWaitAsync(ct);
    }

    public async Task SelectChatModelAndRestartAsync(string modelPath, CancellationToken ct = default)
    {
        var server = Servers.FirstOrDefault(s => !s.EmbeddingsMode) ?? Servers.FirstOrDefault();
        if (server is null)
            return;

        // Guard: If the path is invalid, do NOT restart the server.
        // This prevents the "Death Spiral" where a stale path kills a working server.
        if (!File.Exists(modelPath))
        {
            _toasts.Show("Model Load Error", $"The model file does not exist: {Path.GetFileName(modelPath)}", ToastKind.Error);
            return;
        }

        await server.SelectModelAndRestartAsync(modelPath, ct);
    }

    private Task StopSamePortPeersBeforeStartAsync(ServerProcessViewModel starting)
    {
        foreach (var peer in Servers)
        {
            if (ReferenceEquals(peer, starting))
                continue;

            if (peer.Port == starting.Port && peer.IsRunning)
                peer.StopIfRunning();
        }

        return Task.CompletedTask;
    }

    private void OnServerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ServerProcessViewModel.Status))
            OnPropertyChanged(nameof(AnyServerRunning));

        if (e.PropertyName is nameof(ServerProcessViewModel.Status)
            or nameof(ServerProcessViewModel.ModelPath)
            or nameof(ServerProcessViewModel.ExecutablePath)
            or nameof(ServerProcessViewModel.Port))
        {
            ServerAvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
