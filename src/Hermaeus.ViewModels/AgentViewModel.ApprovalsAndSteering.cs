using System.Text.Json;
using Hermaeus.Agent.Models;
using Hermaeus.Agent.Services;
using Hermaeus.Core.Models;
using Hermaeus.Core.Services;
using Hermaeus.Rag;
using Hermaeus.Rag.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Hermaeus.ViewModels;

public partial class AgentViewModel
{
    /// <summary>
    /// A blocked run_command whose family the agent CAN run but this workspace
    /// has not declared. Anything else returns empty: a command outside the
    /// fixed families has nothing the user could usefully allow, and pretending
    /// otherwise would offer a button that cannot help.
    /// </summary>
    private string ResolveUndeclaredFamily(AgentReviewQueueItem item)
    {
        if (item.PendingToolAction is not { } pending
            || !string.Equals(pending.ToolName, "run_command", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        var requested = pending.Arguments.TryGetValue("command", out var value) ? value?.ToString() ?? string.Empty : string.Empty;
        var family = WorkspaceCommandRecipes.ExtractFamily(requested);
        if (family is null)
            return string.Empty;

        var declared = CommandRecipes.Any(r =>
            string.Equals(WorkspaceCommandRecipes.ExtractFamily(r.Command) ?? r.Command.Trim(), family, StringComparison.OrdinalIgnoreCase));
        return declared ? string.Empty : family;
    }

    /// <summary>
    /// Declares the family the blocked row named, from the row itself. This
    /// grants nothing beyond what the Command Recipes editor already grants:
    /// the family was always one the gate accepts, the workspace just had not
    /// said yes to it, and the action still needs its own approval afterwards.
    /// </summary>
    [RelayCommand]
    private async Task DeclareCommandFamilyAsync(AgentReviewQueueItemViewModel? item)
    {
        if (item is null || !item.CanDeclareCommandFamily) return;

        var family = item.UndeclaredCommandFamily;
        CommandRecipes.Add(new WorkspaceCommandRecipeViewModel(
            new WorkspaceCommandRecipe(family, WorkspaceCommandRecipes.DescribeFamily(family), AgentRiskLevel.Medium)));
        await SaveWorkspaceManifestAsync();
        await RefreshReviewQueueAsync();
        StatusMessage = $"'{family}' is now allowed in this workspace. The agent still needs your approval to run it.";
    }

    [RelayCommand]
    private async Task ApproveReviewAsync(AgentReviewQueueItemViewModel? item)
    {
        if (item is null) return;
        var expectedFingerprint = await PersistSubTaskModelChoicesAsync(item) ?? item.PendingFingerprint;
        var result = await _agent.AppendApprovalAsync(item.TaskId, "review_queue", approved: true, expectedFingerprint, BuildOptions());
        await RefreshReviewQueueAsync();
        await LoadTaskIfOpenAsync(item.TaskId);
        if (result.Outcome is AgentMutationOutcome.Applied or AgentMutationOutcome.AlreadySatisfied)
            await RefreshWorkspaceFilesAsync();

        if (!result.Applied)
        {
            // The pending action changed since this row was rendered (r23
            // 4.1); the refresh above already shows the current one. Nothing
            // executed, so there is nothing to resume.
            StatusMessage = result.Message;
            return;
        }

        // Approve-and-continue: a single approval both unblocks the gated
        // action and resumes the autonomous loop, instead of leaving the
        // user to click Run Step repeatedly. The approval itself already
        // happened above; this only continues a task that approval just
        // returned to Running, it never bypasses a gate on its own.
        //
        // A child's approval must resume the PARENT's task id, not the
        // child's - orchestration only advances through AgentService.RunAsync
        // called with the parent id (r15 01-subtask-orchestration.md 1.4
        // step 4; 02-orchestration-ui.md 2.3). Read directly off the queue
        // item's own ParentTaskId rather than inferring parenthood from
        // whatever task happens to be open in the workbench - that
        // inference silently failed whenever the child itself was the open
        // task (r16 01-orchestration-hardening.md 1.1).
        await ResumeAgentLoopIfRunnableAsync(item.ParentTaskId ?? item.TaskId);
    }

    private async Task<string?> PersistSubTaskModelChoicesAsync(AgentReviewQueueItemViewModel item)
    {
        if (!item.HasSubTaskModelChoices) return null;
        var modelIds = item.SubTaskModelChoices.ToDictionary(
            choice => choice.Index,
            choice => choice.SelectedOption?.ModelId ?? string.Empty);
        return await _agent.UpdatePendingPlanModelsAsync(item.TaskId, item.PendingFingerprint, modelIds);
    }

    /// <summary>
    /// r29 doc 03 3.5: the same box does two things and says which. While the
    /// task is running it steers the run; while the task is paused on a
    /// question it answers that question. Presenting one control that silently
    /// meant two things would be worse than either.
    /// </summary>
    public bool IsSteering => IsRunning && CurrentTask is not null;

    public string ReplyBoxTitle => IsSteering
        ? "Send an instruction to the running task"
        : "The agent is waiting for your reply";

    public string ReplyWatermark => IsSteering
        ? "Tell the agent what to do differently..."
        : "Answer the agent's question...";

    public string ReplyButtonLabel => IsSteering ? "Steer" : "Send";

    /// <summary>The reply row is visible while a question is open OR while a run
    /// is in flight, which is the whole point of steering.</summary>
    public bool ShowReplyBox => IsWaitingForReply || IsSteering;

    [RelayCommand(CanExecute = nameof(CanSendReply))]
    private async Task SendReplyAsync()
    {
        if (CurrentTask is null || string.IsNullOrWhiteSpace(ReplyText)) return;
        var taskId = CurrentTask.TaskId;
        var resumeTaskId = CurrentTask.ParentTaskId ?? taskId;

        // Routing, not a second control: a running task gets a steering
        // instruction, a paused one gets an answer to its question.
        if (IsSteering)
        {
            await SteerRunningTaskAsync(taskId);
            return;
        }

        try
        {
            await _agent.AppendUserReplyAsync(taskId, ReplyText);
            ReplyText = string.Empty;
            await LoadTaskIfOpenAsync(taskId);
            // The task has left the queue as of this moment, so the strip has
            // to say so now. Refreshing only after the resumed run finished
            // left "1 waiting on you" on screen, with the answered question
            // still under it, for the whole length of the run.
            await RefreshReviewQueueAsync();
            // Same approve-and-continue shape as ApproveReviewAsync: a
            // reply that unblocked the task should resume the loop instead
            // of requiring a separate manual step.
            await ResumeAgentLoopIfRunnableAsync(resumeTaskId);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    /// <summary>
    /// r29 doc 03 3.5: an accepted instruction has to appear in the transcript
    /// immediately, before the model has responded to it. A steer that produces
    /// no visible acknowledgement gets sent twice.
    /// </summary>
    private async Task SteerRunningTaskAsync(string taskId)
    {
        var instruction = ReplyText;
        try
        {
            var result = await _agent.SteerTaskAsync(taskId, instruction);
            if (!result.Accepted)
            {
                _toasts?.Show("Instruction not sent", result.Message, ToastKind.Warning, 6000);
                SetError(result.Message);
                return;
            }

            ReplyText = string.Empty;
            _toasts?.Show("Instruction sent", "The agent will pick it up at its next step.", ToastKind.Success);
            // Reload so the transcript shows the instruction now, before the
            // model has responded to it.
            await LoadTaskIfOpenAsync(taskId);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    // r29 doc 03 3.5: !IsRunning became a ROUTING condition in SendReplyAsync
    // rather than a block. The box is enabled while the task runs (to steer)
    // and while it waits on a question (to answer), and nothing else.
    private bool CanSendReply() => (IsSteering || IsWaitingForReply) && !string.IsNullOrWhiteSpace(ReplyText);

    /// <summary>Bound to the typed "Continue with instruction" path (r19 3.1); empty text is refused.</summary>
    [ObservableProperty] private string _continueInstructionText = string.Empty;

    [RelayCommand(CanExecute = nameof(CanContinueTask))]
    private async Task ContinueTaskAsync()
    {
        if (CurrentTask is null) return;
        var taskId = CurrentTask.TaskId;
        try
        {
            var options = CurrentTask.WorkspaceRoot is { Length: > 0 } root ? BuildOptions() with { WorkspaceRoot = root } : BuildOptions();
            await _agent.ContinueTaskAsync(taskId, ContinueInstructionText, options);
            ContinueInstructionText = string.Empty;
            await LoadTaskIfOpenAsync(taskId);
            await RefreshReviewQueueAsync();
            // Same approve-and-continue shape as ApproveReviewAsync/SendReplyAsync:
            // a reopened task that AgentService just returned to Running should
            // resume the loop instead of requiring a separate manual step.
            await ResumeAgentLoopIfRunnableAsync(taskId);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    private bool CanContinueTask() => !IsRunning
        && !string.IsNullOrWhiteSpace(ContinueInstructionText)
        && (IsTaskTerminal || IsWaitingForPlanApproval);

    [RelayCommand(CanExecute = nameof(CanContinuePlannedTask))]
    private async Task ContinuePlannedTaskAsync()
    {
        if (CurrentTask is null) return;
        var taskId = CurrentTask.TaskId;
        try
        {
            var options = CurrentTask.WorkspaceRoot is { Length: > 0 } root ? BuildOptions() with { WorkspaceRoot = root } : BuildOptions();
            await _agent.ContinuePlannedTaskAsync(taskId, options);
            await LoadTaskIfOpenAsync(taskId);
            await RefreshReviewQueueAsync();
            await ResumeAgentLoopIfRunnableAsync(taskId);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    private bool CanContinuePlannedTask() => !IsRunning && HasPendingPlan
        && (IsTaskTerminal || IsWaitingForPlanApproval);

    [RelayCommand(CanExecute = nameof(CanFinishTask))]
    private async Task FinishTaskAsync()
    {
        if (CurrentTask is null) return;
        var taskId = CurrentTask.TaskId;
        try
        {
            CurrentTask = await _agent.FinishTaskAsync(taskId);
            RefreshTaskPreview();
            await RefreshRecentAsync();
            await RefreshReviewQueueAsync();
            StatusMessage = "Run finished. Its history and evidence remain available.";
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    private bool CanFinishTask() => ShowFinishRun;

    /// <summary>
    /// Shared by <see cref="ApproveReviewAsync"/> and <see cref="SendReplyAsync"/>:
    /// resumes the autonomous loop for a task that some other action (an
    /// approval, a reply) already returned to <see cref="AgentTaskStatus.Running"/>.
    /// A no-op if the loop is already running or there is nothing left for it
    /// to do. Unlike before r16, <paramref name="taskId"/> need not be the
    /// currently open task: approving a CHILD's pending action while the
    /// child itself is open must still resume the PARENT's orchestration
    /// loop (r16 01-orchestration-hardening.md 1.1), so this loads the
    /// target task's own state when it differs from <see cref="CurrentTask"/>.
    /// An orchestration parent can be resumable while its OWN status reads
    /// WaitingForUser/Blocked (it now truthfully mirrors its paused child's
    /// status - 1.6), so a parent with any unfinished sub-task spec is
    /// treated as runnable too; the orchestration loop itself decides
    /// whether the next spec is actually ready to advance.
    /// </summary>
    private async Task ResumeAgentLoopIfRunnableAsync(string taskId)
    {
        if (IsRunning) return;

        var target = CurrentTask?.TaskId == taskId ? CurrentTask : await _store.LoadAsync(taskId);
        var hasUnfinishedSubTasks = target?.SubTaskPlan.Any(s => s.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running) ?? false;
        if (target is null || (target.Status != AgentTaskStatus.Running && !hasUnfinishedSubTasks))
            return;

        IsRunning = true;
        var runCompletion = BeginRun();
        _stopRequested = false;
        _activeRunTaskId = taskId;
        IsError = false;
        _cts = new CancellationTokenSource();
        try
        {
            var options = target.WorkspaceRoot is { Length: > 0 } root ? BuildOptions() with { WorkspaceRoot = root } : BuildOptions();
            await RunAgentLoopAsync(taskId, options);
            await RefreshRecentAsync();
            await RefreshReviewQueueAsync();
        }
        catch (OperationCanceledException)
        {
            await FinalizeRequestedStopAsync();
            StatusMessage = _stopRequested ? "Agent stopped. Completed work remains available." : "Agent stopped.";
        }
        catch (Exception ex) { SetError(ex.Message); }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
            StartCommand.NotifyCanExecuteChanged();
            RunStepCommand.NotifyCanExecuteChanged();
            SendReplyCommand.NotifyCanExecuteChanged();
            ContinuePlannedTaskCommand.NotifyCanExecuteChanged();
            FinishTaskCommand.NotifyCanExecuteChanged();
            _activeRunTaskId = null;
            _stopRequested = false;
            CompleteRun(runCompletion);
        }
    }

    /// <summary>
    /// Abandons a queued task the user is done with: the pending action is
    /// discarded without executing, the task becomes terminal, and the row
    /// leaves the queue for good. Distinct from Reject, which decides the
    /// action but leaves the task waiting; a rejected task with nothing else
    /// to say had no way out of the queue before this.
    /// </summary>
    [RelayCommand]
    private async Task DismissReviewAsync(AgentReviewQueueItemViewModel? item)
    {
        if (item is null) return;
        var result = await _agent.DismissTaskAsync(item.TaskId);
        await RefreshReviewQueueAsync();
        await RefreshRecentAsync();
        await LoadTaskIfOpenAsync(item.TaskId);
        StatusMessage = result.Applied ? "Task dismissed." : result.Message;
    }

    [RelayCommand]
    private async Task RejectReviewAsync(AgentReviewQueueItemViewModel? item)
    {
        if (item is null) return;
        var result = await _agent.AppendApprovalAsync(item.TaskId, "review_queue", approved: false, item.PendingFingerprint, BuildOptions());
        await RefreshReviewQueueAsync();
        await LoadTaskIfOpenAsync(item.TaskId);
        // Same contract ApproveReviewAsync uses (r23 4.1, r26 01 1.2): a
        // rejection that applied to nothing says why instead of looking done.
        if (!result.Applied)
            StatusMessage = result.Message;
    }

    [RelayCommand]
    private async Task RefreshWorkspaceMemoryAsync()
    {
        WorkspaceMemory.Clear();
        if (string.IsNullOrWhiteSpace(WorkspaceRoot))
            return;

        foreach (var item in await _workspaceMemory.ListAsync(WorkspaceRoot))
            WorkspaceMemory.Add(new AgentWorkspaceMemoryEntryViewModel(item));
    }

    [RelayCommand]
    private async Task RefreshLessonsAsync()
    {
        Lessons.Clear();
        if (_lessons is null) return;

        var scopeId = string.IsNullOrWhiteSpace(WorkspaceRoot) ? null : WorkspaceRoot;
        foreach (var lesson in await _lessons.ListRelevantAsync(scopeId, includeRetired: true, limit: 200))
            Lessons.Add(new AgentLessonViewModel(lesson));
    }

    [RelayCommand]
    private async Task PinLessonAsync(AgentLessonViewModel? item)
    {
        if (item is null || _lessons is null) return;
        await _lessons.SetPinnedAsync(item.Id, !item.IsPinned);
        await RefreshLessonsAsync();
    }

    /// <summary>
    /// Looks up the full lesson for each id in <see cref="AgentTaskState.NewLessonIds"/>
    /// on the open task, so a lesson captured this task is seen once before
    /// it can influence future prompts (r6 03-platform-cleanup.md 3.3).
    /// Independent of <see cref="Lessons"/>'s workspace-scoped list: a
    /// direct id lookup, not a scope filter.
    /// </summary>
    private async Task RefreshNewLessonsAsync(int? viewGeneration = null, string? taskId = null)
    {
        var generation = viewGeneration ?? _taskViewGeneration;
        var expectedTaskId = taskId ?? CurrentTask?.TaskId;
        if (!IsTaskViewCurrent(generation, expectedTaskId))
            return;

        NewLessons.Clear();
        var task = CurrentTask;
        if (_lessons is null || task is null) return;

        foreach (var id in task.NewLessonIds)
        {
            var lesson = await _lessons.GetByIdAsync(id);
            if (!IsTaskViewCurrent(generation, expectedTaskId))
                return;
            if (lesson is not null && lesson.Status != AgentLessonStatus.Retired)
                NewLessons.Add(new AgentLessonViewModel(lesson));
        }
    }

    /// <summary>Acknowledges a newly captured lesson without changing it - the default action, kept active (r6 3.3).</summary>
    [RelayCommand]
    private void DismissNewLesson(AgentLessonViewModel? item)
    {
        if (item is not null)
            NewLessons.Remove(item);
    }

    [RelayCommand]
    private async Task RetireLessonAsync(AgentLessonViewModel? item)
    {
        if (item is null || _lessons is null) return;
        await _lessons.SetStatusAsync(item.Id, AgentLessonStatus.Retired);
        await RefreshLessonsAsync();
        await RefreshNewLessonsAsync();
    }

    [RelayCommand]
    private async Task ReactivateLessonAsync(AgentLessonViewModel? item)
    {
        if (item is null || _lessons is null) return;
        await _lessons.SetStatusAsync(item.Id, AgentLessonStatus.Active);
        await RefreshLessonsAsync();
    }

    [RelayCommand]
    private async Task DeleteLessonAsync(AgentLessonViewModel? item)
    {
        if (item is null || _lessons is null) return;
        await _lessons.DeleteAsync(item.Id);
        Lessons.Remove(item);
    }

    [RelayCommand]
    private async Task UpdateLessonAsync(AgentLessonViewModel? item)
    {
        if (item is null || _lessons is null) return;
        await _lessons.UpdateAsync(item.Id, item.Claim, item.Guidance);
        await RefreshLessonsAsync();
    }

    [RelayCommand]
    private Task RefreshQueuedPatchesAsync() => RefreshQueuedPatchesCoreAsync();

    private Task RefreshQueuedPatchesCoreAsync(int? viewGeneration = null, string? taskId = null)
    {
        var generation = viewGeneration ?? _taskViewGeneration;
        var expectedTaskId = taskId ?? CurrentTask?.TaskId;
        if (!IsTaskViewCurrent(generation, expectedTaskId))
            return Task.CompletedTask;

        QueuedPatches.Clear();
        if (CurrentTask is null)
            return Task.CompletedTask;

        foreach (var patch in CurrentTask.DraftPatches
                     .OrderBy(patch => patch.Status == AgentDraftPatchStatus.Pending ? 0 : 1)
                     .ThenByDescending(patch => patch.CreatedAt))
            QueuedPatches.Add(new AgentDraftPatchViewModel(patch));

        return Task.CompletedTask;
    }

    /// <summary>
    /// Rebuilds the Changes (Run Ledger) view from the open task, folding in
    /// any orchestration children's own entries (r23 1.1/1.2). Conflict
    /// detection - a live file no longer matching what the run last wrote -
    /// happens here, not in AgentRunLedgerBuilder, because only this layer
    /// has workspace access.
    /// </summary>
    [RelayCommand]
    private Task RefreshRunLedgerAsync() => RefreshRunLedgerCoreAsync();
}
