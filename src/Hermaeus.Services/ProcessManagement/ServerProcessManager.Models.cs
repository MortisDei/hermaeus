using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Services;

namespace Hermaeus.Services.ProcessManagement;

public sealed record ManagedRuntimeProcessIdentity(int ProcessId, DateTime StartedAtUtc);

public enum ServerLaunchFailureKind
{
    None,
    ResourceExhaustion,
    Configuration,
    PortConflict,
    RuntimeUnavailable,
    Cancelled,
    Unknown
}

public sealed record ServerLaunchResult(
    ServerStatus Status,
    ServerLaunchFailureKind FailureKind,
    EffectiveLaunchObservation? EffectiveLaunch,
    string ErrorMessage);

public sealed record ServerTuneResult(
    int GpuLayers,
    int? TotalLayers,
    int Threads,
    string LlamaServerVersion,
    string RecentLog,
    int? TunedContextSize = null,
    string ProbeConfigurationStableId = "",
    int? ProbeContextSize = null);

internal sealed record ProbeResult(bool Success, ServerTuneResult? TuneResult, string Error)
{
    public static ProbeResult Ok(ServerTuneResult result) => new(true, result, string.Empty);
    public static ProbeResult Failed(string error) => new(false, null, error);
}
