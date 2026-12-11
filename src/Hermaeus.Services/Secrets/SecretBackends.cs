using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Services;

public sealed partial class SecretStore
{
    private interface ISecretBackend
    {
        string Label { get; }
        Task<bool> IsAvailableAsync(CancellationToken ct);
        Task<bool> StoreAsync(string name, string secret, CancellationToken ct);
        Task<string> ResolveAsync(string name, CancellationToken ct);
    }

    private sealed class NullSecretBackend : ISecretBackend
    {
        public static readonly NullSecretBackend Instance = new();
        public string Label => "Unavailable";
        public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(false);
        public Task<bool> StoreAsync(string name, string secret, CancellationToken ct) => Task.FromResult(false);
        public Task<string> ResolveAsync(string name, CancellationToken ct) => Task.FromResult(string.Empty);
    }

    private sealed class LinuxSecretServiceBackend : CommandSecretBackend
    {
        public override string Label => "Linux Secret Service";
        public override async Task<bool> IsAvailableAsync(CancellationToken ct) =>
            (await RunAsync("secret-tool", ["--version"], null, ct)).Started;

        public override async Task<bool> StoreAsync(string name, string secret, CancellationToken ct)
        {
            var result = await RunAsync("secret-tool",
                ["store", "--label", $"Hermaeus {name}", "application", "Hermaeus", "name", name],
                secret,
                ct);
            return result.Success;
        }

        public override async Task<string> ResolveAsync(string name, CancellationToken ct)
        {
            var result = await RunAsync("secret-tool", ["lookup", "application", "Hermaeus", "name", name], null, ct);
            return result.Success ? result.Output.TrimEnd('\r', '\n') : string.Empty;
        }
    }

    /// <summary>
    /// Latent: Hermaeus's shipped scope is Windows and Linux only (AGENTS.md).
    /// Unlike <see cref="LinuxSecretServiceBackend"/>, the macOS <c>security</c>
    /// CLI has no stdin form for <c>add-generic-password -w</c>, so the secret
    /// is necessarily passed as a process argument here and is visible to any
    /// other local process listing arguments (e.g. `ps`) for the call's
    /// duration. If macOS ever becomes a supported target, prefer the
    /// encrypted local-file fallback over this backend, or shell out to a
    /// short-lived helper that reads the secret from stdin instead
    /// (docs/review/01-code-audit.md P3-6).
    /// </summary>
    private sealed class MacOsKeychainBackend : CommandSecretBackend
    {
        public override string Label => "macOS Keychain";
        public override async Task<bool> IsAvailableAsync(CancellationToken ct) =>
            (await RunAsync("security", ["help"], null, ct)).Started;

        public override async Task<bool> StoreAsync(string name, string secret, CancellationToken ct)
        {
            var result = await RunAsync("security",
                ["add-generic-password", "-a", name, "-s", "Hermaeus", "-w", secret, "-U"],
                null,
                ct);
            return result.Success;
        }

        public override async Task<string> ResolveAsync(string name, CancellationToken ct)
        {
            var result = await RunAsync("security", ["find-generic-password", "-a", name, "-s", "Hermaeus", "-w"], null, ct);
            return result.Success ? result.Output.TrimEnd('\r', '\n') : string.Empty;
        }
    }

    internal static Task<CommandResult> RunOsSecretCommandAsync(
        string file, string[] args, string? stdin, CancellationToken ct, TimeSpan? timeoutBudget = null) =>
        CommandSecretBackend.RunAsync(file, args, stdin, ct, timeoutBudget);

    private abstract class CommandSecretBackend : ISecretBackend
    {
        public abstract string Label { get; }
        public abstract Task<bool> IsAvailableAsync(CancellationToken ct);
        public abstract Task<bool> StoreAsync(string name, string secret, CancellationToken ct);
        public abstract Task<string> ResolveAsync(string name, CancellationToken ct);

        internal static async Task<CommandResult> RunAsync(string file, string[] args, string? stdin, CancellationToken ct,
            TimeSpan? timeoutBudget = null)
        {
            if (ct.IsCancellationRequested) return new CommandResult(false, false, string.Empty);
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = file,
                    RedirectStandardInput = stdin is not null,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            foreach (var arg in args)
                process.StartInfo.ArgumentList.Add(arg);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutBudget ?? TimeSpan.FromSeconds(8));
            Task<(string Text, bool Truncated)>? stdout = null;
            Task? stderr = null;
            var started = false;
            try
            {
                if (!process.Start()) return new CommandResult(false, false, string.Empty);
                started = true;
                // Start both drains before writing. A keychain command may
                // fill stderr before it consumes the supplied secret.
                stdout = ReadSecretOutputAsync(process.StandardOutput, timeout);
                stderr = DrainSecretErrorAsync(process.StandardError, timeout);
                if (stdin is not null)
                {
                    await process.StandardInput.WriteAsync(stdin.AsMemory(), timeout.Token);
                    await process.StandardInput.FlushAsync(timeout.Token);
                    process.StandardInput.Close();
                }

                await Task.WhenAll(stdout, stderr);
                await process.WaitForExitAsync(timeout.Token);
                return stdout.Result.Truncated
                    ? new CommandResult(true, false, string.Empty)
                    : new CommandResult(true, process.ExitCode == 0, stdout.Result.Text);
            }
            catch
            {
                if (started)
                    await StopSecretCommandAsync(process, timeout, stdout, stderr);
                return new CommandResult(false, false, string.Empty);
            }
        }

        private static async Task<(string Text, bool Truncated)> ReadSecretOutputAsync(
            StreamReader reader, CancellationTokenSource cancellation)
        {
            const int limit = 64 * 1024;
            var output = new StringBuilder();
            var buffer = new char[4096];
            var truncated = false;
            try
            {
                int count;
                while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation.Token)) > 0)
                {
                    var keep = Math.Min(count, limit - output.Length);
                    output.Append(buffer, 0, keep);
                    truncated |= keep < count;
                }
                return (output.ToString(), truncated);
            }
            catch
            {
                try { cancellation.Cancel(); }
                catch (ObjectDisposedException) { }
                throw;
            }
        }

        private static async Task DrainSecretErrorAsync(StreamReader reader, CancellationTokenSource cancellation)
        {
            var buffer = new char[4096];
            try
            {
                // Error output can contain credentials. Drain it without
                // retaining it or forwarding it to logs or diagnostics.
                while (await reader.ReadAsync(buffer.AsMemory(), cancellation.Token) > 0) { }
            }
            catch
            {
                try { cancellation.Cancel(); }
                catch (ObjectDisposedException) { }
                throw;
            }
        }

        private static async Task StopSecretCommandAsync(
            Process process, CancellationTokenSource readers, Task? stdout, Task? stderr)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
            {
                Console.Error.WriteLine($"Secret command tree termination could not be confirmed ({ex.GetType().Name}).");
            }
            readers.Cancel();
            var joined = Task.WhenAll(new[] { stdout, stderr }.OfType<Task>().Append(process.WaitForExitAsync()));
            try { await joined.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) when (joined.IsCanceled) { }
            catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or DecoderFallbackException
                or InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
            {
                // Only fixed reason/type information is emitted. Never
                // include exception messages, arguments or captured text.
                Console.Error.WriteLine($"Secret command root or output cleanup could not be confirmed ({ex.GetType().Name}).");
                _ = joined.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    internal sealed record CommandResult(bool Started, bool Success, string Output);

    private sealed class WindowsCredentialBackend : ISecretBackend
    {
        private const int CredTypeGeneric = 1;
        private const int CredPersistLocalMachine = 2;
        public string Label => "Windows Credential Manager";
        public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(OperatingSystem.IsWindows());

        public Task<bool> StoreAsync(string name, string secret, CancellationToken ct)
        {
            if (!OperatingSystem.IsWindows()) return Task.FromResult(false);
            var bytes = Encoding.Unicode.GetBytes(secret);
            var credential = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = Target(name),
                CredentialBlobSize = (uint)bytes.Length,
                Persist = CredPersistLocalMachine,
                UserName = Environment.UserName
            };

            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                credential.CredentialBlob = handle.AddrOfPinnedObject();
                return Task.FromResult(CredWrite(ref credential, 0));
            }
            finally
            {
                handle.Free();
            }
        }

        public Task<string> ResolveAsync(string name, CancellationToken ct)
        {
            if (!OperatingSystem.IsWindows()) return Task.FromResult(string.Empty);
            if (!CredRead(Target(name), CredTypeGeneric, 0, out var credentialPtr) || credentialPtr == IntPtr.Zero)
                return Task.FromResult(string.Empty);

            try
            {
                var credential = Marshal.PtrToStructure<Credential>(credentialPtr);
                if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
                    return Task.FromResult(string.Empty);

                var bytes = new byte[credential.CredentialBlobSize];
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
                return Task.FromResult(Encoding.Unicode.GetString(bytes));
            }
            finally
            {
                CredFree(credentialPtr);
            }
        }

        private static string Target(string name) => $"Hermaeus/{name}";

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite(ref Credential userCredential, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredRead(string target, int type, int reservedFlag, out IntPtr credentialPtr);

        [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
        private static extern void CredFree(IntPtr buffer);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Credential
        {
            public uint Flags;
            public uint Type;
            public string TargetName;
            public string? Comment;
            public long LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public string? TargetAlias;
            public string? UserName;
        }
    }
}
