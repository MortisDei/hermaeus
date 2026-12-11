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
    private async Task RefreshRunLedgerCoreAsync(int? viewGeneration = null, string? taskId = null)
    {
        var generation = viewGeneration ?? _taskViewGeneration;
        var expectedTaskId = taskId ?? CurrentTask?.TaskId;
        if (!IsTaskViewCurrent(generation, expectedTaskId))
            return;

        LedgerFiles.Clear();
        LedgerCommands.Clear();
        LedgerApprovals.Clear();
        SelectedLedgerFile = null;

        if (CurrentTask is null)
        {
            RunOutcome = AgentRunOutcomeSummary.None;
            OnPropertyChanged(nameof(HasLedgerEntries));
            RewindTaskCommand.NotifyCanExecuteChanged();
            return;
        }

        var children = new List<AgentTaskState>();
        foreach (var spec in CurrentTask.SubTaskPlan)
        {
            if (string.IsNullOrEmpty(spec.TaskId))
                continue;
            var child = await _store.LoadAsync(spec.TaskId);
            if (!IsTaskViewCurrent(generation, expectedTaskId))
                return;
            if (child is not null)
                children.Add(child);
        }

        var options = BuildOptions();
        var workspaceRootsByTaskId = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CurrentTask.TaskId] = CurrentTask.WorkspaceRoot is { Length: > 0 } root ? root : options.WorkspaceRoot
        };
        foreach (var child in children)
            workspaceRootsByTaskId[child.TaskId] = child.WorkspaceRoot is { Length: > 0 } childRoot ? childRoot : options.WorkspaceRoot;

        var ledger = AgentRunLedgerBuilder.Build(CurrentTask, children);
        foreach (var file in ledger.Files)
        {
            if (!IsTaskViewCurrent(generation, expectedTaskId))
                return;
            var conflicted = false;
            if (file.Status == AgentLedgerFileStatus.Applied)
            {
                var fileRoot = workspaceRootsByTaskId.GetValueOrDefault(file.TaskId, options.WorkspaceRoot);
                try
                {
                    var live = await _workspaceTools.ReadFileForRevertAsync(options with { WorkspaceRoot = fileRoot }, file.RelativePath);
                    conflicted = live != file.LatestAppliedContent;
                }
                catch { /* best effort; a failed live read leaves the file shown as Applied, not falsely Conflicted */ }
            }
            LedgerFiles.Add(new AgentLedgerFileEntryViewModel(file, conflicted));
        }
        foreach (var command in ledger.Commands)
            LedgerCommands.Add(new AgentLedgerCommandEntryViewModel(command));
        foreach (var approval in ledger.Approvals)
            LedgerApprovals.Add(new AgentLedgerApprovalEntryViewModel(approval));

        // r26 03 3.2: what the finished run actually did, above the fold on the
        // Run tab, composed from the ledger just built and the task's own state.
        RunOutcome = AgentRunOutcome.Describe(ledger, CurrentTask);

        OnPropertyChanged(nameof(HasLedgerEntries));
        RewindTaskCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Reverts the whole open run (r23 1.3/1.4): every file it touched,
    /// restored or deleted per AgentPatchReviewService.RevertTaskAsync's
    /// truthful partial-success report. The confirmation dialog is mandatory;
    /// declining it leaves every file untouched.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRewindTask))]
    private async Task RewindTaskAsync()
    {
        if (CurrentTask is null) return;

        var applied = LedgerFiles.Where(f => f.Status == AgentLedgerFileStatus.Applied).ToList();
        var filesToRestore = applied.Where(f => f.Kind == AgentLedgerFileKind.Edited).Select(f => f.RelativePath).ToList();
        var filesToDelete = applied.Where(f => f.Kind == AgentLedgerFileKind.Created).Select(f => f.RelativePath).ToList();
        var confirmation = new AgentTaskRewindConfirmation(filesToRestore, filesToDelete);
        if (RequestRewindConfirmation is null || !await RequestRewindConfirmation(confirmation))
            return;

        try
        {
            var result = await _patchReview.RevertTaskAsync(CurrentTask, BuildOptions());
            StatusMessage = result.Summary;
            await RefreshWorkspaceFilesAsync();
            await LoadTaskIfOpenAsync(CurrentTask.TaskId);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    private bool CanRewindTask() =>
        CurrentTask is not null
        && RewindEligibleStatuses.Contains(CurrentTask.Status)
        && LedgerFiles.Any(f => f.Status == AgentLedgerFileStatus.Applied);

    /// <summary>Shows a ledger file's before/after content, reusing the existing patch preview presentation rather than a new diff control (r23 1.2).</summary>
    [RelayCommand]
    private void SelectLedgerFile(AgentLedgerFileEntryViewModel? file) =>
        SelectedLedgerFile = SelectedLedgerFile == file ? null : file;

    /// <summary>Bound directly to a refresh button (AgentView.axaml) as well as called
    /// from several other commands here, so it must never let an exception escape - a
    /// workspace root renamed or deleted out from under the app must surface as a status
    /// message, not an unobserved AsyncRelayCommand fault that crashes the whole app
    /// (that exact crash was reported against a workspace folder renamed after selection).</summary>
    [RelayCommand]
    private async Task RefreshWorkspaceFilesAsync()
    {
        var generation = ++_workspaceFilesGeneration;
        var selectedPath = SelectedWorkspaceFile?.RelativePath;
        var preserveDirtyEditor = WorkspaceEditorDirty && !string.IsNullOrWhiteSpace(selectedPath);
        var query = WorkspaceFileQuery;
        var options = BuildOptions();
        WorkspaceFiles.Clear();
        if (!preserveDirtyEditor)
        {
            WorkspaceFilePreview = string.Empty;
            WorkspaceFileSummary = string.Empty;
            SelectedWorkspaceFile = null;
        }

        if (string.IsNullOrWhiteSpace(options.WorkspaceRoot))
        {
            ClearWorkspaceError(ref _workspaceFilesErrorMessage);
            return;
        }

        try
        {
            var files = await Task.Run(() =>
            {
                return string.IsNullOrWhiteSpace(query)
                    ? _workspaceTools.ListFileEntries(options)
                        .Where(entry => !entry.IsTruncationNotice)
                        .Select(entry => new AgentWorkspaceFileViewModel(
                            entry.RelativePath,
                            string.Empty,
                            entry.ModifiedUtc,
                            entry.IsDirectory))
                        .ToList()
                    : _workspaceTools.SearchFiles(options, query)
                        .Where(result => !result.IsTruncationNotice)
                        .Select(result => new AgentWorkspaceFileViewModel(result.RelativePath, result.Snippet, result.ModifiedUtc))
                        .ToList();
            });

            if (generation != _workspaceFilesGeneration
                || !string.Equals(BuildOptions().WorkspaceRoot, options.WorkspaceRoot, StringComparison.OrdinalIgnoreCase))
                return;

            foreach (var file in files)
                WorkspaceFiles.Add(file);

            ClearWorkspaceError(ref _workspaceFilesErrorMessage);

            if (!string.IsNullOrWhiteSpace(selectedPath))
            {
                var refreshedSelection = WorkspaceFiles.FirstOrDefault(file =>
                    string.Equals(file.RelativePath, selectedPath, StringComparison.Ordinal));
                if (preserveDirtyEditor)
                {
                    if (refreshedSelection is not null)
                    {
                        _preserveWorkspaceEditorOnRefresh = true;
                        SelectedWorkspaceFile = refreshedSelection;
                        _preserveWorkspaceEditorOnRefresh = false;
                    }
                    WorkspaceEditorStatus = "Workspace refreshed. Unsaved owner changes are retained; save will recheck the loaded revision.";
                }
                else
                {
                    SelectedWorkspaceFile = refreshedSelection;
                }
            }

            OnPropertyChanged(nameof(WorkspaceFileCount));
            OnPropertyChanged(nameof(HasWorkspaceFiles));
        }
        catch (Exception ex)
        {
            if (generation == _workspaceFilesGeneration)
            {
                _workspaceFilesErrorMessage = $"Could not list workspace files: {ex.Message}";
                SetError(_workspaceFilesErrorMessage);
            }
        }
    }

    /// <summary>
    /// r12 02-async-and-threading.md 2.3: <paramref name="generation"/> is a
    /// snapshot of <see cref="_workspaceFileSelectionGeneration"/> taken when
    /// this selection was made; a slower older read/summarize completing
    /// after a newer selection was made must not overwrite that newer
    /// selection's preview.
    /// </summary>
    private async Task LoadSelectedWorkspaceFileAsync(AgentWorkspaceFileViewModel? file, int generation)
    {
        if (file is null || string.IsNullOrWhiteSpace(WorkspaceRoot))
        {
            if (generation != _workspaceFileSelectionGeneration) return;
            ClearWorkspaceError(ref _workspaceFileLoadErrorMessage);
            WorkspaceFilePreview = string.Empty;
            WorkspaceFileSummary = string.Empty;
            _workspaceFileRevisionHash = string.Empty;
            _workspaceFileRevisionExisted = false;
            DraftProposedContent = string.Empty;
            WorkspaceEditorDirty = false;
            WorkspaceEditorStatus = string.Empty;
            return;
        }

        try
        {
            var options = BuildOptions();
            var preview = await Task.Run(() => _workspaceTools.ReadFile(options, file.RelativePath));
            var summary = await Task.Run(() => _workspaceTools.SummarizeFile(options, file.RelativePath));
            if (generation != _workspaceFileSelectionGeneration)
                return;

            ClearWorkspaceError(ref _workspaceFileLoadErrorMessage);
            WorkspaceFilePreview = preview.Content;
            WorkspaceFileSummary = summary.Summary;
            _workspaceFileRevisionHash = AgentMutationPreparation.ComputeContentSha256(preview.Content);
            _workspaceFileRevisionExisted = true;
            WorkspaceEditorDirty = false;
            WorkspaceEditorStatus = "Loaded. Owner Save writes directly; Agent patches remain reviewable.";
            // Populate the editor with the exact revision that was read.
            DraftProposedContent = WorkspaceFilePreview;
        }
        catch (Exception ex)
        {
            if (generation == _workspaceFileSelectionGeneration)
            {
                WorkspaceEditorStatus = "Load failed.";
                _workspaceFileLoadErrorMessage = $"Could not load {file.RelativePath}: {ex.Message}";
                SetError(_workspaceFileLoadErrorMessage);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanSaveWorkspaceFile))]
    private async Task SaveWorkspaceFileAsync()
    {
        if (SelectedWorkspaceFile is null || !WorkspaceEditorDirty)
            return;

        var generation = _workspaceFileSelectionGeneration;
        var relativePath = SelectedWorkspaceFile.RelativePath;
        var options = BuildOptions();
        var content = DraftProposedContent ?? string.Empty;
        var expectedHash = _workspaceFileRevisionHash;
        var expectedExisted = _workspaceFileRevisionExisted;
        try
        {
            var result = await _commandOwner.ExecuteTargetAsync(options.WorkspaceRoot, relativePath,
                token => _workspaceTools.SaveOwnerFileAsync(options, relativePath, content,
                    expectedHash, expectedExisted, token));
            if (generation != _workspaceFileSelectionGeneration) return;
            if (result.Conflict)
            {
                WorkspaceEditorStatus = "Conflict. Reload before saving.";
                SetError(result.Message);
                return;
            }

            WorkspaceFilePreview = result.Content;
            _workspaceFileRevisionHash = result.ContentSha256;
            _workspaceFileRevisionExisted = true;
            WorkspaceEditorDirty = !string.Equals(DraftProposedContent, result.Content, StringComparison.Ordinal);
            WorkspaceEditorStatus = WorkspaceEditorDirty ? "Saved; newer editor changes remain unsaved."
                : result.Changed ? "Saved directly by the owner." : "No changes to save.";
            StatusMessage = result.Message;
            IsError = false;
            await RefreshWorkspaceFilesAsync();
        }
        catch (Exception ex)
        {
            if (generation != _workspaceFileSelectionGeneration) return;
            WorkspaceEditorStatus = "Save failed.";
            SetError($"Could not save the workspace file: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task GenerateDraftPatchAsync()
    {
        if (SelectedWorkspaceFile is null) return;
        try
        {
            var relative = SelectedWorkspaceFile.RelativePath;
            if (string.IsNullOrWhiteSpace(DraftProposedContent))
                DraftProposedContent = WorkspaceFilePreview;

            var result = await Task.Run(() => _workspaceTools.DraftPatch(relative, DraftRationale ?? string.Empty, DraftProposedContent ?? string.Empty));
            DraftPreview = result ?? string.Empty;
            var approved = RequestDraftPatchPreview is not null
                && await RequestDraftPatchPreview(new DraftPatchPreviewRequest(
                    Guid.NewGuid().ToString(),
                    relative,
                    WorkspaceFilePreview ?? string.Empty,
                    DraftProposedContent ?? string.Empty));
            if (approved)
                await QueueDraftPatchAsync();
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task QueueDraftPatchAsync()
    {
        if (CurrentTask is null || SelectedWorkspaceFile is null) return;
        try
        {
            var taskId = CurrentTask.TaskId;
            await _patchReview.QueueAsync(
                taskId,
                SelectedWorkspaceFile.RelativePath,
                DraftRationale ?? string.Empty,
                DraftProposedContent ?? WorkspaceFilePreview,
                BuildOptions());
            DraftRationale = string.Empty;
            DraftProposedContent = string.Empty;
            DraftPreview = string.Empty;
            StatusMessage = $"Patch for {SelectedWorkspaceFile.RelativePath} queued for review.";
            await LoadTaskIfOpenAsync(taskId);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ApprovePatchAsync(AgentDraftPatchViewModel? patch)
    {
        if (CurrentTask is null || patch is null) return;
        try
        {
            var found = CurrentTask.DraftPatches.FirstOrDefault(p => p.Id == patch.Id);
            if (found is not null)
            {
                var filePreview = _workspaceTools.ReadFile(BuildOptions(), found.RelativePath)?.Content ?? string.Empty;
                if (RequestDraftPatchPreview is null)
                {
                    StatusMessage = "Patch preview is unavailable in this session. No file was changed.";
                    return;
                }

                var approved = await RequestDraftPatchPreview(new DraftPatchPreviewRequest(
                    found.Id,
                    found.RelativePath,
                    filePreview,
                    found.ProposedContent));
                if (approved)
                    await HandlePreviewDecisionAsync(found.Id, apply: true);
            }
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    private async Task HandlePreviewDecisionAsync(string patchId, bool apply)
    {
        if (!apply || CurrentTask is null) return;
        var found = CurrentTask.DraftPatches.FirstOrDefault(p => p.Id == patchId);
        if (found is null) return;
        try
        {
            var selectedPath = SelectedWorkspaceFile?.RelativePath;
            if (found.IsPrepared)
            {
                if (!TryGetAuthoritativePendingPatch(CurrentTask, found, out var pending))
                {
                    StatusMessage = "The prepared patch changed before approval. Refresh Changes and review the current proposal.";
                    await LoadTaskIfOpenAsync(CurrentTask.TaskId);
                    return;
                }

                var result = await _agent.AppendApprovalAsync(
                    CurrentTask.TaskId,
                    "changes",
                    approved: true,
                    AgentApprovalFingerprint.Resolve(pending),
                    BuildOptions());
                await RefreshReviewQueueAsync();
                await LoadTaskIfOpenAsync(CurrentTask.TaskId);
                if (result.Outcome is AgentMutationOutcome.Applied or AgentMutationOutcome.AlreadySatisfied)
                {
                    StatusMessage = result.Outcome == AgentMutationOutcome.Applied
                        ? $"Patch for {found.RelativePath} applied and verified."
                        : $"Patch for {found.RelativePath} was already satisfied and verified.";
                    await RefreshWorkspaceFilesAsync();
                    if (!string.IsNullOrWhiteSpace(selectedPath))
                        SelectedWorkspaceFile = WorkspaceFiles.FirstOrDefault(file => file.RelativePath == selectedPath);
                    await ResumeAgentLoopIfRunnableAsync(CurrentTask?.ParentTaskId ?? CurrentTask?.TaskId ?? string.Empty);
                }
                else
                {
                    StatusMessage = string.IsNullOrWhiteSpace(result.Message)
                        ? "The prepared patch was not applied. Review the current task state."
                        : result.Message;
                }
                return;
            }

            var outcome = await _patchReview.ApplyAsync(CurrentTask, found, BuildOptions());
            StatusMessage = outcome switch
            {
                AgentMutationOutcome.Applied => $"Patch for {found.RelativePath} applied and verified.",
                AgentMutationOutcome.AlreadySatisfied => $"Patch for {found.RelativePath} was already satisfied and verified.",
                _ => $"Patch for {found.RelativePath} was not applied: {found.BlockReason}"
            };
            await RefreshWorkspaceFilesAsync();
            if (!string.IsNullOrWhiteSpace(selectedPath))
                SelectedWorkspaceFile = WorkspaceFiles.FirstOrDefault(file => file.RelativePath == selectedPath);
            await LoadTaskIfOpenAsync(CurrentTask.TaskId);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }

    private static bool TryGetAuthoritativePendingPatch(
        AgentTaskState task,
        AgentDraftPatch patch,
        out AgentPendingToolAction pending)
    {
        pending = task.PendingToolAction!;
        return pending is { IsPrepared: true }
            && patch.IsPrepared
            && string.Equals(patch.ProposalId, pending.ProposalId, StringComparison.Ordinal)
            && patch.ProposalRevision == pending.ProposalRevision
            && string.Equals(patch.WorkspaceRoot, pending.WorkspaceRoot, StringComparison.OrdinalIgnoreCase)
            && string.Equals(patch.RelativePath, pending.RelativePath, StringComparison.Ordinal)
            && string.Equals(patch.ExpectedPreImageSha256, pending.ExpectedPreImageSha256, StringComparison.Ordinal)
            && patch.ExpectedPreImageExisted == pending.ExpectedPreImageExisted
            && string.Equals(patch.ProposedContent, pending.ProposedContent, StringComparison.Ordinal)
            && string.Equals(patch.ProposedContentSha256, pending.ProposedContentSha256, StringComparison.Ordinal)
            && string.Equals(patch.PolicyFingerprint, pending.PolicyFingerprint, StringComparison.Ordinal)
            && patch.PreparedAt == pending.PreparedAt
            && string.Equals(patch.ApprovalFingerprint, AgentApprovalFingerprint.Resolve(pending), StringComparison.Ordinal);
    }

    [RelayCommand]
    private async Task RejectPatchAsync(AgentDraftPatchViewModel? patch)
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
                        StatusMessage = "The prepared patch changed before rejection. Refresh Changes and review the current proposal.";
                        await LoadTaskIfOpenAsync(CurrentTask.TaskId);
                        return;
                    }

                    var result = await _agent.AppendApprovalAsync(
                        CurrentTask.TaskId,
                        "changes",
                        approved: false,
                        AgentApprovalFingerprint.Resolve(pending),
                        BuildOptions());
                    await RefreshReviewQueueAsync();
                    await LoadTaskIfOpenAsync(CurrentTask.TaskId);
                    StatusMessage = result.Applied ? $"Patch for {patch.RelativePath} rejected." : result.Message;
                    return;
                }

                await _patchReview.RejectAsync(CurrentTask, found);
                StatusMessage = $"Patch for {patch.RelativePath} rejected.";
                await LoadTaskIfOpenAsync(CurrentTask.TaskId);
            }
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
        }
    }
}
