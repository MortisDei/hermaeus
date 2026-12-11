using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermaeus.Agent.Models;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Microsoft.Data.Sqlite;

namespace Hermaeus.Agent.Services;

public sealed partial class FileAgentTaskStateStore
{
    private static async Task<bool> AddModelIdentityColumnsAsync(SqliteConnection c, CancellationToken ct)
    {
        var changed = false;
        foreach (var (name, definition) in new[]
        {
            ("model_id", "TEXT NOT NULL DEFAULT ''"),
            ("model_display_name", "TEXT NOT NULL DEFAULT ''")
        })
        {
            await using var check = c.CreateCommand();
            check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('agent_task_index') WHERE name = '{name}'";
            if (Convert.ToInt64(await check.ExecuteScalarAsync(ct)) > 0) continue;
            await using var alter = c.CreateCommand();
            alter.CommandText = $"ALTER TABLE agent_task_index ADD COLUMN {name} {definition}";
            await alter.ExecuteNonQueryAsync(ct);
            changed = true;
        }
        return changed;
    }

    private async Task ReconcileIndexAsync(SqliteConnection c, CancellationToken ct)
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(AgentRoot, "tasks"), "task_state.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var json = await File.ReadAllTextAsync(file, ct);
                var state = JsonSerializer.Deserialize<AgentTaskState>(json, AgentJson.Options);
                if (state is not null)
                    await UpsertIndexAsync(c, state, ct);
            }
            catch
            {
                // Ignore corrupt task state entries so one bad task cannot hide the rest.
            }
        }
    }

    private async Task UpsertIndexAsync(AgentTaskState state, CancellationToken ct)
    {
        await using var c = new SqliteConnection(IndexConnectionString);
        await c.OpenAsync(ct);
        await UpsertIndexAsync(c, state, ct);
    }

    private static async Task UpsertIndexAsync(SqliteConnection c, AgentTaskState state, CancellationToken ct)
    {
        var approvals = state.ApprovalHistory.OrderByDescending(a => a.Timestamp).ToList();
        var last = approvals.FirstOrDefault();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO agent_task_index (
                task_id, goal, status, updated_at, active_step, summary,
                approval_count, last_approval_action, last_approval_approved, last_approval_at, parent_task_id, pending_step_count, has_reservations, project_id, model_id, model_display_name)
            VALUES (
                $task_id, $goal, $status, $updated_at, $active_step, $summary,
                $approval_count, $last_action, $last_approved, $last_at, $parent_task_id, $pending_step_count, $has_reservations, $project_id, $model_id, $model_display_name)
            ON CONFLICT(task_id) DO UPDATE SET
                goal = excluded.goal,
                status = excluded.status,
                updated_at = excluded.updated_at,
                active_step = excluded.active_step,
                summary = excluded.summary,
                approval_count = excluded.approval_count,
                last_approval_action = excluded.last_approval_action,
                last_approval_approved = excluded.last_approval_approved,
                last_approval_at = excluded.last_approval_at,
                parent_task_id = excluded.parent_task_id,
                pending_step_count = excluded.pending_step_count,
                has_reservations = excluded.has_reservations,
                project_id = excluded.project_id,
                model_id = excluded.model_id,
                model_display_name = excluded.model_display_name";
        cmd.Parameters.AddWithValue("$task_id", state.TaskId);
        cmd.Parameters.AddWithValue("$goal", state.Goal);
        cmd.Parameters.AddWithValue("$status", state.Status.ToString());
        cmd.Parameters.AddWithValue("$updated_at", state.UpdatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$active_step", state.ActiveStep);
        cmd.Parameters.AddWithValue("$summary", state.Summary);
        cmd.Parameters.AddWithValue("$approval_count", approvals.Count);
        cmd.Parameters.AddWithValue("$last_action", (object?)last?.Action ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$last_approved", last is null ? DBNull.Value : last.Approved ? 1 : 0);
        cmd.Parameters.AddWithValue("$last_at", last is null ? DBNull.Value : last.Timestamp.ToString("O"));
        cmd.Parameters.AddWithValue("$parent_task_id", (object?)state.ParentTaskId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pending_step_count", state.PendingSteps.Count);
        cmd.Parameters.AddWithValue("$has_reservations", state.Reservations.Count > 0 ? 1 : 0);
        cmd.Parameters.AddWithValue("$project_id", state.ProjectId);
        cmd.Parameters.AddWithValue("$model_id", state.ModelId);
        cmd.Parameters.AddWithValue("$model_display_name", state.ModelDisplayName);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static AgentTaskStatus ParseStatus(string value) =>
        Enum.TryParse<AgentTaskStatus>(value, ignoreCase: true, out var status) ? status : AgentTaskStatus.New;

    private static DateTime ParseDate(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
            ? date
            : DateTime.MinValue;
}
