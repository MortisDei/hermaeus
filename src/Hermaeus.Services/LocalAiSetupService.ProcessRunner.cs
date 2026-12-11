using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;

namespace Hermaeus.Services;

public sealed partial class LocalAiSetupService
{
    internal static async Task<LocalAiSetupResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var log = new StringBuilder();
        log.AppendLine($"Command: {fileName} {string.Join(" ", args.Select(QuoteIfNeeded))}");
        var truncatedHeader = log.Length > 128 * 1024;
        if (truncatedHeader) log.Remove(0, log.Length - 128 * 1024);
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };

        if (!process.Start())
            return new LocalAiSetupResult(false, $"Failed to start {fileName}.");

        using var readers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progressGate = new object();
        var progressRemaining = 128 * 1024;
        var progressTruncated = false;
        void ReportProgress(string fragment)
        {
            if (progress is null) return;
            lock (progressGate)
            {
                var count = Math.Min(fragment.Length, progressRemaining);
                if (count > 0) progress.Report(fragment[..count]);
                progressRemaining -= count;
                if (count < fragment.Length && !progressTruncated)
                {
                    progressTruncated = true;
                    progress.Report("[progress output truncated; final diagnostics will be retained]");
                }
            }
        }
        var stdout = ReadSetupOutputAsync(process.StandardOutput, readers, ReportProgress);
        var stderr = ReadSetupOutputAsync(process.StandardError, readers, ReportProgress);
        try
        {
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(readers.Token));
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            var cleanup = await StopSetupProcessAsync(process, readers, stdout, stderr);
            if (cleanup.Length > 0)
                throw new OperationCanceledException(cleanup, ex, ct);
            throw;
        }
        catch (Exception ex)
        {
            var cleanup = await StopSetupProcessAsync(process, readers, stdout, stderr);
            log.AppendLine($"Output capture failed ({ex.GetType().Name}). {cleanup}");
            return new LocalAiSetupResult(false, CompleteSetupLog(log, string.Empty, string.Empty, true).Text);
        }

        var completed = CompleteSetupLog(log, stdout.Result.Text, stderr.Result.Text,
            truncatedHeader || stdout.Result.Truncated || stderr.Result.Truncated);
        return new LocalAiSetupResult(process.ExitCode == 0 && !completed.Truncated, completed.Text);
    }

    private static async Task<(string Text, bool Truncated)> ReadSetupOutputAsync(
        StreamReader reader, CancellationTokenSource cancellation, Action<string> progress)
    {
        const int limit = 64 * 1024;
        var text = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation.Token)) > 0)
            {
                text.Append(buffer, 0, count);
                if (text.Length > limit)
                {
                    text.Remove(0, text.Length - limit);
                    truncated = true;
                }
                progress(new string(buffer, 0, count));
            }
            return (text.ToString(), truncated);
        }
        catch
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            throw;
        }
    }

    private static (string Text, bool Truncated) CompleteSetupLog(StringBuilder log, string stdout, string stderr, bool truncated)
    {
        const int limit = 128 * 1024;
        const string notice = "[output truncated; final diagnostics retained; protocol incomplete]\n";
        log.Append(stdout).AppendLine().Append(stderr);
        truncated |= log.Length > limit;
        var keep = truncated ? limit - notice.Length : limit;
        if (log.Length > keep) log.Remove(0, log.Length - keep);
        if (truncated) log.Insert(0, notice);
        return (log.ToString(), truncated);
    }

    private static async Task<string> StopSetupProcessAsync(Process process, CancellationTokenSource readers, Task stdout, Task stderr)
    {
        var errors = new List<string>();
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            errors.Add($"Setup process tree termination could not be confirmed ({ex.GetType().Name}).");
        }
        readers.Cancel();
        var joined = Task.WhenAll(stdout, stderr, process.WaitForExitAsync());
        try { await joined.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) when (joined.IsCanceled) { }
        catch (Exception ex)
        {
            errors.Add($"Setup process root or output cleanup could not be confirmed ({ex.GetType().Name}).");
            _ = joined.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return string.Join(" ", errors);
    }

    private static void TryDeleteFile(string path)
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

    private static string PythonPathForVenv(string venv) =>
        Path.Combine(venv, OperatingSystem.IsWindows() ? "Scripts" : "bin", OperatingSystem.IsWindows() ? "python.exe" : "python");

    private sealed record PythonCommand(string FileName, IReadOnlyList<string> PrefixArgs, string DisplayName);

    private static string QuoteIfNeeded(string value) =>
        value.Contains(" ", StringComparison.Ordinal) || value.Contains('"', StringComparison.Ordinal)
            ? $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
            : value;
}
