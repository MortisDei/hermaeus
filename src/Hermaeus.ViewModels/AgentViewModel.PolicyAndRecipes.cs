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
    [RelayCommand]
    private async Task BlockPatchAsync(AgentDraftPatchViewModel? patch)
    {
        if (CurrentTask is null || patch is null) return;
        try
        {
            var found = CurrentTask.DraftPatches.FirstOrDefault(p => p.Id == patch.Id);
            if (found is not null)
            {
                if (found.IsPrepared)
                {
                    if (!TryGetAuthoritativePendingPatch(CurrentTask, found, out var pending))
                    {
                        StatusMessage = "The prepared patch changed before blocking. Refresh Changes and review the current proposal.";
                        await LoadTaskIfOpenAsync(CurrentTask.TaskId);
                        return;
                    }

                    var result = await _agent.BlockPendingActionAsync(
                        CurrentTask.TaskId,
                        "changes",
                        AgentApprovalFingerprint.Resolve(pending),
                        BuildOptions());
                    await RefreshReviewQueueAsync();
                    await LoadTaskIfOpenAsync(CurrentTask.TaskId);
                    StatusMessage = result.Applied ? $"Patch for {patch.RelativePath} blocked." : result.Message;
                    return;
                }

                await _patchReview.BlockAsync(CurrentTask, found);
                StatusMessage = $"Patch for {patch.RelativePath} blocked.";
                await LoadTaskIfOpenAsync(CurrentTask.TaskId);
            }
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task RevertPatchAsync(AgentDraftPatchViewModel? patch)
    {
        if (CurrentTask is null || patch is null) return;
        try
        {
            var found = CurrentTask.DraftPatches.FirstOrDefault(p => p.Id == patch.Id);
            if (found is not null)
            {
                var error = await _patchReview.RevertAsync(CurrentTask, found, BuildOptions());
                StatusMessage = string.IsNullOrEmpty(error)
                    ? $"Patch for {patch.RelativePath} reverted."
                    : error;
                await RefreshWorkspaceFilesAsync();
                await LoadTaskIfOpenAsync(CurrentTask.TaskId);
            }
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task SaveWorkspaceMemoryAsync()
    {
        if (string.IsNullOrWhiteSpace(WorkspaceRoot) || string.IsNullOrWhiteSpace(GoalText))
            return;

        var entry = new AgentWorkspaceMemoryEntry
        {
            WorkspaceRoot = WorkspaceRoot,
            Title = GoalText.Trim(),
            Body = CurrentTask?.Summary ?? GoalText.Trim(),
            Tags = ["agent", "workspace"]
        };

        await _workspaceMemory.UpsertAsync(entry);
        await RefreshWorkspaceMemoryAsync();
    }

    [RelayCommand]
    private async Task DeleteWorkspaceMemoryAsync(AgentWorkspaceMemoryEntryViewModel? entry)
    {
        if (entry is null) return;
        await _workspaceMemory.DeleteAsync(WorkspaceRoot, entry.Id);
        await RefreshWorkspaceMemoryAsync();
    }

    [RelayCommand]
    private void BrowseWorkspaceRoot() => RequestWorkspaceRootPicker?.Invoke();

    [RelayCommand]
    private async Task ExplainWorkspaceAsync()
    {
        if (string.IsNullOrWhiteSpace(WorkspaceRoot) || !Directory.Exists(WorkspaceRoot))
            return;

        IsAnalyzingWorkspace = true;
        IsError = false;
        try
        {
            var report = await _workspaceAnalysis.AnalyzeAsync(BuildOptions());
            WorkspaceProfileSummary = report.Summary;
            WorkspaceRepoType = report.RepoType;
            WorkspaceLanguages = string.Join(", ", report.Languages);
            WorkspaceFrameworks = string.Join(", ", report.Frameworks);
            WorkspaceImportantFiles = string.Join(", ", report.ImportantFiles);
            WorkspaceRagIngestPlan = report.RagIngestPlan;
            SuggestedAgentsMd = report.SuggestedAgentsMd;

            ProjectInstructions.Clear();
            foreach (var instruction in report.Instructions)
                ProjectInstructions.Add(new ProjectInstructionFileViewModel(instruction));

            InstructionWarnings.Clear();
            foreach (var warning in report.InstructionWarnings)
                InstructionWarnings.Add(warning);

            WorkspaceRisks.Clear();
            foreach (var risk in report.Risks)
                WorkspaceRisks.Add(risk);

            CommandRecipes.Clear();
            foreach (var recipe in report.CommandRecipes)
                CommandRecipes.Add(new WorkspaceCommandRecipeViewModel(recipe));

            await _workspaceMemory.UpsertAsync(new AgentWorkspaceMemoryEntry
            {
                WorkspaceRoot = WorkspaceRoot,
                Title = "Workspace profile",
                Body = report.Summary,
                Tags = ["workspace", "profile", "auto"]
            });
            await RefreshWorkspaceMemoryAsync();
            await ActivateWorkspaceAsync();
            StatusMessage = "Workspace profile updated.";
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
        finally
        {
            IsAnalyzingWorkspace = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanReviewSuggestedAgents))]
    private async Task ReviewSuggestedAgentsAsync()
    {
        if (!CanReviewSuggestedAgents)
            return;

        try
        {
            var taskLabel = CurrentTask?.TaskId ?? "workspace";
            var approved = await RequestDraftPatchPreview!(new DraftPatchPreviewRequest(
                $"suggested-agents-{taskLabel}", "AGENTS.md", string.Empty, SuggestedAgentsMd));
            if (!approved)
                return;

            // A workspace analysis can be useful before an Agent run exists.
            // Create an explicit task only after the user approves the preview,
            // then send the write through the same prepared patch and approval
            // path as every other workspace mutation. This makes the action
            // visible and reviewable without ever writing AGENTS.md directly.
            if (!CanReviewSuggestedAgents)
            {
                StatusMessage = "AGENTS.md was created or the workspace changed while it was under review.";
                return;
            }

            if (CurrentTask is null)
            {
                CurrentTask = await _agent.CreateTaskAsync(
                    "Create workspace AGENTS.md",
                    BuildOptions(),
                    projectId: ActiveProjectId);
                _openedTaskId = CurrentTask.TaskId;
                _currentTaskParentGoal = string.Empty;
            }

            var taskId = CurrentTask.TaskId;
            await _patchReview.QueueAsync(
                taskId,
                "AGENTS.md",
                "Create the workspace instruction file suggested by the workspace analysis.",
                SuggestedAgentsMd,
                BuildOptions());
            StatusMessage = "Suggested AGENTS.md queued for review. The file is not written until you approve the queued patch.";
            SelectedTabIndex = ChangesTabIndex;
            await LoadTaskIfOpenAsync(taskId);
        }
        catch (Exception ex)
        {
            SetError($"Could not queue suggested AGENTS.md: {ex.Message}");
        }
    }

    private async Task ActivateWorkspaceAsync()
    {
        var activation = await _workspaceActivation.ActivateAsync(WorkspaceRoot);
        var model = activation.ResolvePreferredModel(AvailableModels, m => m.Id);
        if (model is not null) SelectedModel = model;

        var dataset = activation.ResolveLinkedDataset(Datasets, d => d.Id);
        if (dataset is not null) SelectedDataset = dataset;

        _activeWorkspaceVoiceProfile = activation.VoiceProfileName ?? string.Empty;
        WorkspaceVoiceProfileName = _activeWorkspaceVoiceProfile;

        await RefreshWorkspacePolicyDisclosureAsync();
    }

    /// <summary>
    /// Populates the capability disclosure's "Workspace policy" line and
    /// expandable raw-glob detail (r23 3.3), and surfaces a malformed-policy
    /// rejection as a workspace risk. The manifest is hand-edited, like
    /// AllowedCommands already is; there is no policy editor here.
    /// </summary>
    private async Task RefreshWorkspacePolicyDisclosureAsync()
    {
        WorkspacePolicyRules.Clear();
        if (string.IsNullOrWhiteSpace(WorkspaceRoot) || !Directory.Exists(WorkspaceRoot))
        {
            WorkspacePolicySummary = string.Empty;
            return;
        }

        var manifest = await _workspaceManifests.LoadAsync(WorkspaceRoot);
        if (manifest?.PolicyRejectionWarning is { Length: > 0 } warning)
            WorkspaceRisks.Add(warning);

        if (manifest?.Policy is not { } policy)
        {
            WorkspacePolicySummary = string.Empty;
            return;
        }

        WorkspacePolicySummary =
            $"Workspace policy: reads {DescribePolicyAllowCount(policy.ReadAllow.Count)}, "
            + $"writes {DescribePolicyAllowCount(policy.WriteAllow.Count)}, "
            + $"{policy.Never.Count} path{(policy.Never.Count == 1 ? string.Empty : "s")} off limits.";
        foreach (var rule in policy.ReadAllow) WorkspacePolicyRules.Add($"read allow: {rule}");
        foreach (var rule in policy.WriteAllow) WorkspacePolicyRules.Add($"write allow: {rule}");
        foreach (var rule in policy.Never) WorkspacePolicyRules.Add($"never: {rule}");
        if (policy.MaxFileReadsPerTask > 0)
            WorkspacePolicyRules.Add($"max file reads per task: {policy.MaxFileReadsPerTask}");
    }

    private static string DescribePolicyAllowCount(int count) =>
        count == 0 ? "unrestricted" : $"limited to {count} rule{(count == 1 ? string.Empty : "s")}";

    // ── Command recipes the user can actually manage ──
    //
    // A workspace with no declared recipes cannot run anything, and until now
    // the only way to declare one was to hand-edit .hermaeus/workspace.json,
    // which assumes the user knows both that the file exists and which command
    // families the safety gate will accept. Both are now on screen: pick a
    // family, optionally narrow it with an argument, add it. Nothing here
    // widens what the gate allows; it only lets the user say which of the
    // fixed, already-safe families this workspace is permitted to use.

    /// <summary>The complete set of families the gate can ever allow, as pickable rows.</summary>
    public IReadOnlyList<CommandFamilyOptionViewModel> AvailableCommandFamilies { get; } =
        [.. WorkspaceCommandRecipes.KnownFamilies.Select(f => new CommandFamilyOptionViewModel(f))];

    [ObservableProperty] private CommandFamilyOptionViewModel? _selectedCommandFamily;
    /// <summary>Optional argument narrowing the recipe, e.g. the project path on "dotnet test".</summary>
    [ObservableProperty] private string _newRecipeArgument = string.Empty;

    public bool CanAddCommandRecipe => SelectedCommandFamily is not null && HasWorkspace;
    partial void OnSelectedCommandFamilyChanged(CommandFamilyOptionViewModel? value)
    {
        OnPropertyChanged(nameof(CanAddCommandRecipe));
        AddCommandRecipeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanAddCommandRecipe))]
    private async Task AddCommandRecipeAsync()
    {
        if (SelectedCommandFamily is null) return;

        var argument = NewRecipeArgument.Trim();
        var command = argument.Length == 0
            ? SelectedCommandFamily.Family
            : $"{SelectedCommandFamily.Family} {argument}";

        // The gate is the authority on what counts as a recipe, so ask it
        // rather than trusting the composed string.
        if (WorkspaceCommandRecipes.ExtractFamily(command) is null)
        {
            SetError($"'{command}' is not one of the command families the agent can run.");
            return;
        }

        if (CommandRecipes.Any(r => string.Equals(r.Command, command, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = "That recipe is already declared for this workspace.";
            return;
        }

        CommandRecipes.Add(new WorkspaceCommandRecipeViewModel(
            new WorkspaceCommandRecipe(command, SelectedCommandFamily.Description, AgentRiskLevel.Medium)));
        NewRecipeArgument = string.Empty;

        await SaveWorkspaceManifestAsync();
        StatusMessage = $"Added '{command}'. The agent can now request it, and it still needs your approval each time.";
    }

    [RelayCommand]
    private async Task RemoveCommandRecipeAsync(WorkspaceCommandRecipeViewModel? recipe)
    {
        if (recipe is null) return;
        CommandRecipes.Remove(recipe);
        await SaveWorkspaceManifestAsync();
        StatusMessage = $"Removed '{recipe.Command}'. The agent can no longer run it here.";
    }

    [RelayCommand]
    private async Task SaveWorkspaceManifestAsync()
    {
        if (string.IsNullOrWhiteSpace(WorkspaceRoot) || !Directory.Exists(WorkspaceRoot))
            return;

        var manifest = await _workspaceManifests.LoadAsync(WorkspaceRoot) ?? new WorkspaceManifest();
        manifest.PreferredModelId = SelectedModel?.Id ?? string.Empty;
        manifest.LinkedRagDatasetId = SelectedDataset?.Id;
        manifest.InstructionPaths = ProjectInstructions.Select(i => i.RelativePath).ToList();
        manifest.AllowedCommands = CommandRecipes
            .Select(r => new WorkspaceCommandRecipe(r.Command, r.Why, r.RiskLevel))
            .ToList();
        manifest.VoiceProfileName = WorkspaceVoiceProfileName.Trim();
        await _workspaceManifests.SaveAsync(WorkspaceRoot, manifest);
        _activeWorkspaceVoiceProfile = manifest.VoiceProfileName;
        StatusMessage = "Saved workspace defaults to .hermaeus/workspace.json.";
    }

    private async Task LoadTaskIfOpenAsync(string taskId)
    {
        if (CurrentTask?.TaskId != taskId)
            return;

        var generation = _taskViewGeneration;
        var loaded = await _store.LoadAsync(taskId);
        if (!IsTaskViewCurrent(generation, taskId))
            return;
        CurrentTask = loaded;
        if (!IsTaskViewCurrent(generation, taskId))
            return;
        RefreshTaskPreview();
        await RefreshRecentAsync();
        await RefreshNewLessonsAsync(generation, taskId);
    }

    private async Task RunCurrentStepAsync()
    {
        if (CurrentTask is null) return;
        var generation = _taskViewGeneration;
        var taskId = CurrentTask.TaskId;

        // A parent with unfinished sub-tasks can never take a bare parent
        // model step - AgentService.RunStepAsync throws for it (r16
        // 01-orchestration-hardening.md 1.2). The Run Step button advances
        // orchestration instead: one child pause boundary at a time, via
        // the same loop Start uses.
        if (CurrentTask.SubTaskPlan.Any(s => s.Status is AgentSubTaskStatus.Pending or AgentSubTaskStatus.Running))
        {
            await RunAgentLoopAsync();
            return;
        }

        StatusMessage = "Building context and asking the agent...";
        var result = await _agent.RunStepAsync(taskId, BuildOptions(), _cts?.Token ?? CancellationToken.None);
        if (!IsTaskViewCurrent(generation, taskId))
            return;
        ApplyStepResult(result);
        await RefreshLogAsync(generation, taskId);
        await RefreshLessonsAsync();
        await RefreshNewLessonsAsync(generation, taskId);
        _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Agent,
            $"Agent step complete: {result.State.ActiveStep}"));
    }

    /// <summary>
    /// Runs the currently-open task's autonomous loop (Start, or resuming
    /// after an approval on the open task itself).
    /// </summary>
    private async Task RunAgentLoopAsync()
    {
        if (CurrentTask is null) return;
        await RunAgentLoopAsync(CurrentTask.TaskId, BuildOptions());
    }

    /// <summary>
    /// Core of the autonomous loop, parameterized by task id (r16
    /// 01-orchestration-hardening.md 1.1) so <see cref="ResumeAgentLoopIfRunnableAsync"/>
    /// can resume a task other than the one currently open - approving a
    /// CHILD's pending action while the child itself is open must resume
    /// the PARENT's orchestration, not silently switch the workbench away
    /// from the child the user is looking at. Each intermediate step still
    /// updates the visible task/context state via <see cref="ApplyStepResult"/>
    /// (which already no-ops for a child step while a different task is
    /// open, via its own isChildStep check); <see cref="CurrentTask"/> is
    /// only reassigned at the end if it still points at the resumed task.
    /// </summary>
    private async Task RunAgentLoopAsync(string taskId, AgentWorkspaceOptions options)
    {
        var generation = _taskViewGeneration;
        var openedTaskId = _openedTaskId = taskId;
        var viewedTaskId = CurrentTask?.TaskId;
        _stepsThisRun = 0;
        StatusMessage = "Running agent...";
        var result = await _agent.RunAsync(
            openedTaskId,
            options,
            onStep: step =>
            {
                if (generation == _taskViewGeneration)
                    ApplyStepResult(step);
            },
            ct: _cts?.Token ?? CancellationToken.None);

        if (generation != _taskViewGeneration)
            return;

        // The returned result can describe a paused CHILD task rather than
        // the parent that was resumed, and even the parent's own final
        // synthesis step never flows through ApplyStepResult's onStep
        // (RunSynthesisAsync calls RunStepAsync directly - r15
        // 01-subtask-orchestration.md 1.6). Re-fetch the resumed task itself
        // so CurrentTask (and its SubTaskPlan) always reflect the latest
        // persisted state after the run settles - but only when the
        // workbench was already showing that task (or nothing) before this
        // call; otherwise the view stays on whatever the user had open.
        if (viewedTaskId == openedTaskId || viewedTaskId is null)
        {
            var refreshed = await _store.LoadAsync(openedTaskId) ?? result.State;
            if (!IsTaskViewCurrent(generation, openedTaskId))
                return;
            CurrentTask = refreshed;
            RefreshTaskPreview();
        }

        await RefreshLogAsync(generation, openedTaskId);
        await RefreshLessonsAsync();
        await RefreshNewLessonsAsync(generation, openedTaskId);
        _logs.Add(new RuntimeLogEntry(DateTime.UtcNow, RuntimeLogLevel.Info, RuntimeLogCategory.Agent,
            $"Agent run paused: {result.State.ActiveStep} (status {result.State.Status})"));
    }

    /// <summary>
    /// The per-step UI update shared by a single manual step and every step
    /// of an autonomous run, called synchronously on the UI thread (async
    /// continuations here resume on the same context that awaited the
    /// agent call, as with the rest of this ViewModel). During an
    /// orchestrated run, a step can belong to a running CHILD task rather
    /// than the parent the user opened; CurrentTask stays pointed at the
    /// opened task and the step's text is labeled with the child's position
    /// instead (r15 02-orchestration-ui.md 2.2).
    /// </summary>
    private void ApplyStepResult(AgentStepResult result)
    {
        var isChildStep = _openedTaskId is not null && result.State.TaskId != _openedTaskId;
        var label = isChildStep ? BuildSubTaskLabel(result.State.TaskId) : string.Empty;

        var previousStatus = CurrentTask?.Status;
        if (!isChildStep)
            CurrentTask = result.State;
        NarrateStatusTransition(previousStatus, result.State);
        // A step just landed, so the next wait is a new one: restart the clock
        // and the word rotation rather than letting the line report the age of
        // the whole run.
        if (IsRunning)
        {
            _stepsThisRun++;
            RestartActivityClock();
        }
        OnPropertyChanged(nameof(CurrentStepCountLabel));
        CurrentStep = label + result.State.ActiveStep;
        StatusMessage = label + result.LogEntry;
        NextActionPreview = JsonSerializer.Serialize(result.PlannerResponse.NextAction, new JsonSerializerOptions { WriteIndented = true });
        RetrievedContext.Clear();
        foreach (var item in result.ContextPack.RetrievedMemory.Concat(result.ContextPack.RetrievedFiles).Concat(result.ContextPack.ProjectInstructions).Concat(result.ContextPack.Lessons))
        {
            RetrievedContext.Add(new AgentContextItemViewModel
            {
                Source = item.Source,
                Title = item.Title,
                Content = item.Content,
                ScoreDisplay = item.Score > 0 ? item.Score.ToString("F3") : string.Empty,
                Locator = item.Locator ?? string.Empty
            });
        }

        ContextReceipt.Clear();
        foreach (var section in AgentContextReceiptBuilder.Build(result.ContextPack))
            ContextReceipt.Add(new AgentContextReceiptSectionViewModel(section));

        if (!isChildStep)
            RefreshTaskPreview();
    }

    /// <summary>
    /// "[sub-task 2/4: security] " style prefix identifying which child a
    /// step belongs to, looked up from the opened parent's SubTaskPlan
    /// (r15 02-orchestration-ui.md 2.2). Empty if the child id is not (yet)
    /// found in CurrentTask's plan, e.g. a stale CurrentTask snapshot.
    /// </summary>
    private string BuildSubTaskLabel(string childTaskId)
    {
        var specs = CurrentTask?.SubTaskPlan;
        if (specs is null) return string.Empty;
        var index = specs.FindIndex(s => s.TaskId == childTaskId);
        return index < 0 ? string.Empty : $"[sub-task {index + 1}/{specs.Count}: {specs[index].ProfileName}] ";
    }
}
