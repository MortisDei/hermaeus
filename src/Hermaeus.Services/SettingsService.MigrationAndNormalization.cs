using System.Security.Cryptography;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Services;

public sealed partial class SettingsService
{
    private static void PruneEmptyDirectories(string root)
    {
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try
            {
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
            catch
            {
            }
        }
    }

    private void NormalizeSettings(AppSettings settings)
    {
        NormalizeManagedServers(settings.ManagedServers, message => NormalizationWarning?.Invoke(message));
        NormalizeTuneProfiles(settings.LlamaTuneProfiles);

        if (settings.Memory.EnabledPerConversation.Count == 0)
            return;

        foreach (var key in settings.Memory.EnabledPerConversation
                     .Where(pair => pair.Value == settings.Memory.Enabled)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            settings.Memory.EnabledPerConversation.Remove(key);
        }

        if (settings.Memory.EnabledPerConversation.Count <= MaxPerConversationMemoryOverrides)
            return;

        var keep = settings.Memory.EnabledPerConversation
            .OrderByDescending(pair => pair.Key, StringComparer.Ordinal)
            .Take(MaxPerConversationMemoryOverrides)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        settings.Memory.EnabledPerConversation = keep;
    }

    private static void NormalizeTuneProfiles(List<LlamaTuneProfile> profiles)
    {
        foreach (var profile in profiles)
        {
            if (profile.GpuPlacement is null)
            {
                if (GpuPlacementIntent.TryFromLegacy(profile.GpuLayers, out var legacy, out _))
                    profile.GpuPlacement = legacy;
                continue;
            }

            if (profile.GpuPlacement.TryValidate(out _)
                && profile.GpuPlacement.LegacyGpuLayers is int legacyLayers)
                profile.GpuLayers = legacyLayers;
        }
    }

    private static bool MigrateLegacyLocalEndpoints(AppSettings settings)
    {
        const string legacyChatBaseUrl = "http://localhost:8080";
        var changed = false;

        if (string.Equals(settings.Llm.LlamaCppBaseUrl?.Trim(), legacyChatBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            settings.Llm.LlamaCppBaseUrl = "http://localhost:39201";
            changed = true;
        }

        var embeddingBaseUrl = settings.Rag.EmbeddingBaseUrl?.Trim();
        if (string.IsNullOrWhiteSpace(embeddingBaseUrl)
            || string.Equals(embeddingBaseUrl, legacyChatBaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            settings.Rag.EmbeddingBaseUrl = "http://localhost:39202";
            changed = true;
        }

        foreach (var server in settings.ManagedServers)
        {
            if (!IsDefaultManagedServerName(server))
                continue;

            if (!server.EmbeddingsMode && server.Port == 8080)
            {
                server.Port = 39201;
                changed = true;
            }

            if (server.EmbeddingsMode && server.Port == 8081)
            {
                server.Port = 39202;
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// Converts a pre-per-app-tokens single shared ApiToken into a "Default"
    /// named token so an existing user's working integrations keep working
    /// after upgrading (docs/review/03-next-level-roadmap.md Phase 2).
    /// </summary>
    private static bool MigrateLegacyLocalApiToken(AppSettings settings)
    {
        if (settings.LocalApi.Tokens.Count > 0 || string.IsNullOrWhiteSpace(settings.LocalApi.ApiToken))
            return false;

        settings.LocalApi.Tokens.Add(new LocalApiTokenEntry { Name = "Default", SecretRef = settings.LocalApi.ApiToken });
        settings.LocalApi.ApiToken = string.Empty;
        return true;
    }

    private static ServerConfig CreateDefaultServer(bool embeddingsMode) => new()
    {
        Name = embeddingsMode ? "Embeddings" : "Chat",
        ExecutablePath = "llama-server",
        Port = embeddingsMode ? 39202 : 39201,
        ContextSize = embeddingsMode ? 2048 : 4096,
        GpuLayers = 0,
        GpuPlacement = GpuPlacementIntent.Cpu(),
        Threads = 4,
        EmbeddingsMode = embeddingsMode,
        AutoStart = false
    };

    private static bool IsDefaultManagedServerName(ServerConfig server)
    {
        var name = server.Name.Trim();
        return server.EmbeddingsMode
            ? name.Equals("Embeddings", StringComparison.OrdinalIgnoreCase)
            : name.Equals("Chat", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// r11 3.1: previously moved only conversations.db*/memories.db*/benchmarks.db*/agent/,
    /// stranding secrets.local.*, traces.db, eval_runs.db, logs/, voice/lexicon.txt,
    /// agent-scenarios/, and eval-runs/ in the old root. Now backed by
    /// DataRootManifest, the same enumerator BackupService uses, so a moved data
    /// root and a backup can never disagree about what the data root contains.
    /// </summary>
    private static IEnumerable<MigrationFile> EnumerateMigrationFiles(string root) =>
        DataRootManifest.EnumerateAll(root).Select(f => new MigrationFile(f.SourcePath, f.RelativePath));

    private static bool IsSecretsFile(string path) =>
        string.Equals(Path.GetFileName(path), "secrets.local.json", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.GetFileName(path), "secrets.local.key", StringComparison.OrdinalIgnoreCase);

    private static void VerifyMigrationFile(string expectedPath, string actualPath)
    {
        var expectedInfo = new FileInfo(expectedPath);
        var actualInfo = new FileInfo(actualPath);
        if (!expectedInfo.Exists || !actualInfo.Exists || expectedInfo.Length != actualInfo.Length)
            throw new IOException($"Data-root migration verification failed for '{actualPath}'.");

        using var expected = File.OpenRead(expectedPath);
        using var actual = File.OpenRead(actualPath);
        var expectedHash = SHA256.HashData(expected);
        var actualHash = SHA256.HashData(actual);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
            throw new IOException($"Data-root migration verification failed for '{actualPath}'.");
    }

    /// <summary>Mirrors SecretStore's own TryRestrictPermissions so a moved secrets file keeps the same owner-only mode it had before the move (r11 3.1 security-review note).</summary>
    private static void TryRestrictSecretsPermissions(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
        }
    }

    private static void ValidateDataRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrWhiteSpace(root))
            throw new IOException("Data root must be an absolute path.");

        var full = Path.GetFullPath(path);
        if (string.Equals(full, root, ModelPathSafety.LocalPathComparison))
            throw new IOException("Hermaeus data root cannot be the filesystem root.");
    }

    /// <summary>
    /// Runs before Desktop resolves any store or service whose constructor
    /// binds to the data root. Live migration cannot safely move SQLite/WAL
    /// and log files held by this process; a confirmed change is therefore
    /// staged in settings and completed only at this bootstrap boundary.
    /// </summary>
    private async Task<bool> ApplyPendingDataRootMigrationAtBootstrapAsync()
    {
        var pending = Settings.DataManagement.PendingDataRootDirectory?.Trim();
        if (string.IsNullOrWhiteSpace(pending))
            return false;

        var previous = Settings.DataManagement.DataRootDirectory;
        DataMigrationPlan? plannedPlan = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(Settings.DataManagement.PendingDataRootMigrationPlan))
            {
                plannedPlan = JsonSerializer.Deserialize<DataMigrationPlan>(
                    Settings.DataManagement.PendingDataRootMigrationPlan, Opts);
            }
        }
        catch (JsonException)
        {
            // The plan is evidence only. A damaged preview must not prevent a
            // safe migration from using the current on-disk inventory.
        }

        try
        {
            var resolvedPending = ResolveDataRoot(new AppSettings
            {
                DataManagement = { DataRootDirectory = pending }
            });
            ValidateDataRoot(resolvedPending);
            await EnsureDataRootWritableAsync(resolvedPending);
            var migration = MigrateDataRoot(previous, pending, plannedPlan);
            migration.Commit();
            Settings.DataManagement.DataRootDirectory = pending;
            Settings.DataManagement.PendingDataRootDirectory = string.Empty;
            Settings.DataManagement.PendingDataRootMigrationPlan = string.Empty;
            Settings.DataManagement.DataRootMigrationReceipt = migration.Result.MigrationEvidence?.ToReceipt(
                migration.Result.CurrentDataRoot ?? pending,
                migration.Result.BackupDirectory)
                ?? $"Data folder changed at startup to {migration.Result.CurrentDataRoot}; no workspace files required moving.";
            return true;
        }
        catch (Exception ex)
        {
            // The migration owns rollback for partial moves. Keep the old root
            // authoritative and retain the queued destination for a safe retry
            // on the next start; never let a failed bootstrap masquerade as a
            // configured/effective root change.
            Settings.DataManagement.PendingDataRootDirectory = pending;
            Settings.DataManagement.DataRootMigrationReceipt =
                $"Migration failed before startup completed: {ex.Message} failures 1 ({ex.Message}); the current data folder remains active.";
            return true;
        }
    }

    private static async Task EnsureDataRootWritableAsync(string path)
    {
        Directory.CreateDirectory(path);
        var probePath = Path.Combine(path, $".hermaeus-write-probe-{Guid.NewGuid():N}.tmp");
        await AtomicFile.WriteAllTextAsync(probePath, "write probe");
        File.Delete(probePath);
    }

    private static async Task WriteTextAtomicAsync(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private static void TryBackupUnreadableSettings(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;

            var backupPath = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Copy(path, backupPath, overwrite: false);
        }
        catch
        {
        }
    }
}
