using Xunit;

namespace Hermaeus.Tests;

/// <summary>
/// R34 architectural guardrail: keep production C# files cohesive and bounded
/// at 555 lines +/- 10% (610-line hard ceiling). Any exception must be registered
/// here with a concrete, reviewed rationale.
/// </summary>
public sealed class FileSizeGuardTests
{
    public const int TargetMaxLines = 555;
    public const int HardCeilingLines = 610;

    private static readonly Dictionary<string, (int MaxLines, string Rationale)> DocumentedExemptions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["src/Hermaeus.Agent/Services/AgentService.StepExecution.cs"] = (
                760,
                "Contains RunStepCoreAsync, a single cohesive agent-step state machine with linear step/budget/tool-loop invariants."
            ),
        };

    [Fact]
    public void Production_cs_files_stay_within_555_line_limit_plus_10_percent()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var srcDir = Path.Combine(root, "src");
        var violations = new List<string>();

        foreach (var path in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith("src/Hermaeus.Tests/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var lineCount = File.ReadAllLines(path).Length;
            var limit = DocumentedExemptions.TryGetValue(rel, out var ex)
                ? ex.MaxLines
                : HardCeilingLines;

            if (lineCount > limit)
                violations.Add($"{rel} ({lineCount} lines > {limit})");
        }

        Assert.True(violations.Count == 0,
            $"Production files exceed the R34 {TargetMaxLines} +/- 10% ({HardCeilingLines}-line) ceiling: "
            + string.Join(", ", violations));
    }
}
