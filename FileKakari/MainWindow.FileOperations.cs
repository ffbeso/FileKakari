using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace FileKakari;

public partial class MainWindow
{
    private async void BeginRenameSelected(FolderPane? targetPane = null)
    {
        await BeginRenameSelectedAsync(targetPane);
    }

    private async Task BeginRenameSelectedAsync(FolderPane? targetPane = null)
    {
        var context = GetActiveFileOperationContext(targetPane);
        if (context is null)
        {
            return;
        }

        if (!await EnsureFileOperationPathReadyAsync(context, "rename"))
        {
            return;
        }

        if (SpecialLocationService.IsSpecialUri(context.CurrentPath))
        {
            SetFileOperationStatus(context, _text.Get("OperationUnavailableInSpecialLocation"));
            return;
        }

        var selectedEntries = context.SelectedEntries;
        if (selectedEntries.Count == 0)
        {
            return;
        }

        if (selectedEntries.Count != 1)
        {
            SetFileOperationStatus(context, _text.Get("RenameSingleSelectionOnly"));
            return;
        }

        var entry = selectedEntries[0];
        if (!IsRenameable(entry))
        {
            SetFileOperationStatus(context, _text.Get("OperationUnavailableInSpecialLocation"));
            return;
        }

        await BeginRenameEntryAsync(entry, context.Pane);
    }

    private async Task BeginRenameEntryAsync(FileEntry entry, FolderPane? targetPane = null)
    {
        var pane = targetPane ?? FindPaneContainingEntry(entry) ?? GetActiveFolderPane();
        if (pane is null || pane.ActiveTab is null)
        {
            return;
        }

        var tab = pane.ActiveTab;
        var currentPath = tab.Navigation.CurrentPath;

        if (tab.IsDisconnected)
        {
            ShowDisconnectedStatus();
            if (IsWorkspaceDisplayPane(pane))
            {
                pane.FileList.StatusText = StatusText.Text;
            }
            return;
        }

        var isWorkspace = IsWorkspaceDisplayPane(pane);
        var operationName = isWorkspace ? "workspace-rename" : "rename";

        if (!await EnsurePathReadyForOperationAsync(currentPath, operationName))
        {
            if (isWorkspace)
            {
                pane.FileList.StatusText = StatusText.Text;
            }
            return;
        }

        if (SpecialLocationService.IsSpecialUri(currentPath) || !IsRenameable(entry))
        {
            var msg = _text.Get("OperationUnavailableInSpecialLocation");
            SetNormalStatusText(msg);
            if (isWorkspace)
            {
                pane.FileList.StatusText = msg;
            }
            return;
        }

        var paneItems = GetPaneItems(pane);
        foreach (var item in paneItems)
        {
            if (!ReferenceEquals(item, entry) && item.IsRenaming)
            {
                CancelRename(item, showStatus: false);
            }
        }

        entry.BeginRename();
        _activeRenameEntry = entry;
        _activeRenamePane = pane;

        var listView = GetFolderPaneListView(pane);
        if (listView is not null)
        {
            using (SuppressPreviewForProgrammaticSelection("programmatic"))
            {
                listView.SelectedItem = entry;
                listView.ScrollIntoView(entry);
            }
            await _renameFocus.FocusRenameTextBoxAsync(listView, entry);
        }
    }

    private async Task BeginRenameAfterClickDelayAsync(FileEntry entry, int generation, FolderPane? targetPane = null)
    {
        await _renameInteraction.WaitForClickDelayAsync();

        var pane = targetPane ?? FindPaneContainingEntry(entry) ?? GetActiveFolderPane();
        if (pane is null)
        {
            return;
        }

        var listView = GetFolderPaneListView(pane);
        if (listView is null)
        {
            return;
        }

        if (!_renameInteraction.IsCurrentGeneration(generation)
            || _selectionInteraction.IsSelecting
            || _isFileDragInProgress
            || entry.IsRenaming
            || listView.SelectedItems.Count != 1
            || !listView.SelectedItems.Contains(entry))
        {
            return;
        }

        await BeginRenameEntryAsync(entry, pane);
    }

    private async Task<bool> CommitRenameAsync(FileEntry entry)
    {
        if (!_renameInteraction.TryBeginCommit(entry))
        {
            return true;
        }

        var renamed = false;
        try
        {
            var newName = entry.RenameText.Trim();
            var pane = _activeRenamePane ?? FindPaneContainingEntry(entry) ?? GetActiveFolderPane();
            var initialTab = pane?.ActiveTab;
            var initialFolder = initialTab?.Navigation.CurrentPath;
            bool StillEditing() => !_isClosingForSave && entry.IsRenaming && entry.RenameText.Trim() == newName
                && ReferenceEquals(entry, _activeRenameEntry) && ReferenceEquals(pane?.ActiveTab, initialTab)
                && string.Equals(initialTab?.Navigation.CurrentPath, initialFolder, StringComparison.OrdinalIgnoreCase);
            var validationError = await ValidateRenameAsync(entry, newName);
            if (!StillEditing()) return false;
            if (validationError is not null)
            {
                if (validationError.Length == 0)
                {
                    CancelRename(entry, showStatus: false);
                    if (_activeRenamePane is { } p && GetFolderPaneListView(p) is { } lv)
                    {
                        lv.Focus();
                    }
                    else
                    {
                        ItemsList.Focus();
                    }
                    SetNormalStatusText(_text.Get("RenameCanceled"));
                    return true;
                }

                ReportRenameFailure(pane, validationError);
                return false;
            }

            if (pane is null || pane.ActiveTab is null)
            {
                ReportRenameFailure(null, _text.Format("RenameFailedPrefix", _text.Get("OperationUnavailableInSpecialLocation")));
                return false;
            }

            var tab = pane.ActiveTab;
            var isWorkspace = IsWorkspaceDisplayPane(pane);
            var operationName = isWorkspace ? "workspace-rename-commit" : "rename-commit";

            if (tab.IsDisconnected)
            {
                ShowDisconnectedStatus();
                if (isWorkspace)
                {
                    pane.FileList.StatusText = StatusText.Text;
                }
                PlayRenameFailureSound();
                return false;
            }

            if (!await EnsurePathReadyForOperationAsync(tab.Navigation.CurrentPath, operationName))
            {
                if (isWorkspace)
                {
                    pane.FileList.StatusText = StatusText.Text;
                }
                PlayRenameFailureSound();
                return false;
            }

            if (!StillEditing()) return false;
            var targetPath = Path.Combine(tab.Navigation.CurrentPath, newName);
            var originalPath = entry.FullPath;
            try
            {
                await _fileOperationService.RenameAsync(entry.FullPath, targetPath, entry.IsDirectory);
                renamed = true;

                _undoService.RecordRename(originalPath, targetPath, entry.IsDirectory);
                entry.IsRenaming = false;
                ClearActiveRenameEntry(entry);
                await entry.UpdateAfterRenameAsync(targetPath);
                if (_isClosingForSave || !ReferenceEquals(pane.ActiveTab, tab)
                    || !string.Equals(tab.Navigation.CurrentPath, initialFolder, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (isWorkspace)
                {
                    await ReloadFolderPanesShowingPathAsync(tab.Navigation.CurrentPath, pane);
                    SelectItemInPaneByPath(pane, targetPath);
                }
                else
                {
                    RefreshItemsView("rename-commit");
                    var listView = GetFolderPaneListView(pane);
                    if (listView is not null)
                    {
                        using (SuppressPreviewForProgrammaticSelection("programmatic"))
                        {
                            listView.SelectedItem = entry;
                            listView.ScrollIntoView(entry);
                        }
                    }
                }

                var msg = _text.Format("RenamedTo", entry.Name);
                SetNormalStatusText(msg);
                if (isWorkspace)
                {
                    pane.FileList.StatusText = msg;
                }

                UpdateSelectedItemStatus();
                return true;
            }
            catch (Exception ex)
            {
                var failedMsg = _text.Format("RenameFailedPrefix", ex.Message);
                ReportRenameFailure(pane, failedMsg);
                MessageBox.Show(this, ex.Message, _text.Get("RenameFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }
        finally
        {
            if (renamed)
            {
                SuppressFolderWatchRefreshForSelfOperation("rename");
            }

            _renameInteraction.EndCommit();
            await ProcessPendingFolderWatchRefreshAsync();
            await ProcessPendingDriveListRefreshAsync();
        }
    }

    private async Task<string?> ValidateRenameAsync(FileEntry entry, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            return _text.Get("RenameFailedEmpty");
        }

        if (string.Equals(entry.Name, newName, StringComparison.Ordinal))
        {
            return "";
        }

        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !string.Equals(Path.GetFileName(newName), newName, StringComparison.Ordinal))
        {
            return _text.Get("RenameFailedInvalid");
        }

        var targetPath = Path.Combine(Path.GetDirectoryName(entry.FullPath) ?? "", newName);
        var fullSourcePath = Path.GetFullPath(entry.FullPath);
        var fullTargetPath = Path.GetFullPath(targetPath);
        if (!string.Equals(fullSourcePath, fullTargetPath, StringComparison.OrdinalIgnoreCase)
            && await Task.Run(() => Path.Exists(fullTargetPath)))
        {
            return _text.Get("RenameFailedExists");
        }

        return null;
    }

    private void ReportRenameFailure(FolderPane? pane, string message)
    {
        PlayRenameFailureSound();
        SetNormalStatusText(message);
        if (pane is not null && IsWorkspaceDisplayPane(pane))
        {
            pane.FileList.StatusText = message;
        }
    }

    private static void PlayRenameFailureSound()
    {
        try
        {
            SystemSounds.Exclamation.Play();
        }
        catch
        {
            // Audio feedback is best-effort; status text is the primary feedback.
        }
    }

    private async Task DeleteSelectedAsync(FolderPane? targetPane = null)
    {
        if (GetActiveFileOperationContext(targetPane) is not { } context)
        {
            return;
        }

        if (!await EnsureFileOperationPathReadyAsync(context, "delete"))
        {
            return;
        }

        if (SpecialLocationService.IsSpecialUri(context.CurrentPath))
        {
            SetFileOperationStatus(context, _text.Get("OperationUnavailableInSpecialLocation"));
            return;
        }

        var selectedEntries = context.SelectedEntries;
        if (selectedEntries.Count == 0)
        {
            return;
        }

        if (_isFileOperationInProgress) return;
        var confirmMessage = selectedEntries.Count == 1
            ? _text.Format("DeleteConfirmMessage", selectedEntries[0].Name)
            : _text.Format("DeleteConfirmMultipleMessage", selectedEntries.Count);
        var result = MessageBox.Show(
            this,
            confirmMessage,
            _text.Get("DeleteConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.None,
            MessageBoxResult.No);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        var deleteTargetPaths = selectedEntries.Select(entry => entry.FullPath).ToList();
        var deleteFlowId = BeginDeleteFlowDiagnostics(context.Pane, deleteTargetPaths);
        var deletionSucceeded = false;
        _isFileOperationInProgress = true;
        try
        {
            var deletedCount = selectedEntries.Count;
            var paneItems = GetPaneItems(context.Pane);
            await ReleasePreviewForDeleteTargetsAsync(deleteTargetPaths);
            _undoService.Clear();
            if (selectedEntries.Count > 1)
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                var (errorCode, userAborted) = await _fileOperationService.DeleteMultipleAsync(hwnd, deleteTargetPaths);
                if (userAborted)
                {
                    return;
                }

                if (errorCode != 0)
                {
                    throw new IOException($"Shell delete failed. Error code: {errorCode}");
                }

                foreach (var entry in selectedEntries)
                {
                    if (context.IsWorkspace)
                    {
                        context.Pane.FileList.RemoveItem(entry);
                    }
                    else
                    {
                        paneItems.Remove(entry);
                    }
                }
            }
            else
            {
                var entry = selectedEntries[0];
                await _fileOperationService.DeleteAsync(entry.FullPath, entry.IsDirectory);
                if (context.IsWorkspace)
                {
                    context.Pane.FileList.RemoveItem(entry);
                }
                else
                {
                    paneItems.Remove(entry);
                }
            }

            WriteDeleteFlowSnapshot(deleteFlowId, "file-operation-complete-local-remove-complete", context.Pane);
            deletionSucceeded = true;

            if (context.IsWorkspace)
            {
                context.Pane.SelectedPaths = [];
                if (context.Pane.ActiveTabState is { } state)
                {
                    state.SelectedPaths = [];
                }

                GetFolderPaneListView(context.Pane)?.SelectedItems.Clear();
                context.Pane.FileList.StatusMessagePrefix = _text.Format("DeletedMultiple", deletedCount);
                await SynchronizeDeletedItemsToPeerWorkspacePanesAsync(
                    context.Pane,
                    context.CurrentPath,
                    deleteTargetPaths,
                    deleteFlowId);
                await RestoreWorkspacePaneScrollOffsetAsync(
                    context.Pane,
                    context.Pane.ActiveTabState?.VerticalOffset ?? 0);
                WriteDeleteFlowSnapshot(deleteFlowId, "local-delete-update-complete", context.Pane);
                CompleteDeleteScrollRestoreState(context.Pane, deleteFlowId);
            }
            else
            {
                RefreshItemsView("undo-clear");
                WriteDeleteFlowSnapshot(deleteFlowId, "explicit-collection-view-refresh-complete", context.Pane);
                _statusSummaryCoordinator.StatusMessagePrefix = _text.Format("DeletedMultiple", deletedCount);
                RefreshCurrentFolderSummary();
                UpdateSelectedItemStatus();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, _text.Get("DeleteFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (!deletionSucceeded)
            {
                CompleteDeleteScrollRestoreState(context.Pane, deleteFlowId);
            }
            WriteDeleteFlowSnapshot(deleteFlowId, "self-operation-finalize-start", context.Pane);
            await FinalizeSelfFileOperationAsync("delete");
            WriteDeleteFlowSnapshot(deleteFlowId, "self-operation-finalize-complete", context.Pane);
        }
    }

    private async Task SynchronizeDeletedItemsToPeerWorkspacePanesAsync(
        FolderPane sourcePane,
        string folderPath,
        IReadOnlyList<string> deletedPaths,
        long deleteFlowId)
    {
        var deletedPathSet = deletedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var peerStates = GetDisplayedWorkspacePanes()
            .Where(pane => !ReferenceEquals(pane, sourcePane)
                && string.Equals(pane.CurrentPath, folderPath, StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .Select(pane =>
            {
                var removedItems = pane.FileList.Items
                    .Where(item => deletedPathSet.Contains(item.FullPath))
                    .ToList();
                if (removedItems.Count == 0)
                {
                    return null;
                }

                var listView = GetFolderPaneListView(pane);
                var scrollViewer = listView is null ? null : FindVisualChild<ScrollViewer>(listView);
                var verticalOffset = scrollViewer?.VerticalOffset
                    ?? pane.ActiveTabState?.VerticalOffset
                    ?? pane.FileList.ScrollOffset;
                var groupMode = pane.ActiveTabState?.GroupMode ?? GroupMode.None;
                var anchorState = groupMode == GroupMode.None
                    ? null
                    : AnchorScrollService.CaptureAnchorState(listView, groupMode, verticalOffset);
                return new PeerPaneDeleteRestoreState(
                    pane,
                    listView,
                    scrollViewer,
                    removedItems,
                    groupMode,
                    anchorState,
                    verticalOffset);
            })
            .Where(state => state is not null)
            .Cast<PeerPaneDeleteRestoreState>()
            .ToList();

        foreach (var peerState in peerStates)
        {
            foreach (var item in peerState.RemovedItems)
            {
                peerState.ListView?.SelectedItems.Remove(item);
                peerState.Pane.FileList.RemoveItem(item);
            }

            peerState.Pane.SelectedPaths = peerState.Pane.SelectedPaths
                .Where(path => !deletedPathSet.Contains(path))
                .ToList();
            if (peerState.Pane.ActiveTabState is { } activeState)
            {
                activeState.SelectedPaths = activeState.SelectedPaths
                    .Where(path => !deletedPathSet.Contains(path))
                    .ToList();
            }
        }

        foreach (var peerState in peerStates)
        {
            var restoredByAnchor = peerState.AnchorState is not null
                && await AnchorScrollService.RestoreAnchorScrollAsync(
                    peerState.ListView,
                    peerState.AnchorState,
                    peerState.GroupMode,
                    Dispatcher,
                    deleteFlowId);
            if (!restoredByAnchor && peerState.ScrollViewer is not null)
            {
                await Dispatcher.InvokeAsync(
                    () => peerState.ScrollViewer.ScrollToVerticalOffset(
                        Math.Clamp(peerState.VerticalOffset, 0, peerState.ScrollViewer.ScrollableHeight)),
                    DispatcherPriority.ContextIdle);
            }

            _performanceLogger.Write(
                $"delete-peer-pane-sync flowId={deleteFlowId} sourcePaneId={sourcePane.Id} targetPaneId={peerState.Pane.Id} " +
                $"path=\"{folderPath}\" removed={peerState.RemovedItems.Count} groupMode={peerState.GroupMode} " +
                $"anchorCaptured={peerState.AnchorState is not null} anchorRestored={restoredByAnchor} " +
                $"offsetBefore={peerState.VerticalOffset:F1} offsetAfter={peerState.ScrollViewer?.VerticalOffset ?? -1:F1}");
        }
    }

    private sealed record PeerPaneDeleteRestoreState(
        FolderPane Pane,
        ListView? ListView,
        ScrollViewer? ScrollViewer,
        IReadOnlyList<FileEntry> RemovedItems,
        GroupMode GroupMode,
        AnchorScrollState? AnchorState,
        double VerticalOffset);

    private FileOperationContext? GetActiveFileOperationContext(FolderPane? targetPane = null)
    {
        var context = GetActiveNavigationContext(targetPane);
        if (context.Pane is not { } pane || context.Tab is not { } tab)
        {
            return null;
        }

        return new FileOperationContext(
            context.IsWorkspace,
            pane,
            tab,
            tab.Navigation.CurrentPath,
            GetSelectedEntries(pane));
    }

    private async Task ReleasePreviewForDeleteTargetsAsync(IReadOnlyList<string> deleteTargetPaths)
    {
        var previewPath = _currentPreviewPath;
        if (string.IsNullOrEmpty(previewPath))
        {
            return;
        }

        var matchedPath = deleteTargetPaths.FirstOrDefault(
            path => string.Equals(path, previewPath, StringComparison.OrdinalIgnoreCase));
        if (matchedPath is null)
        {
            return;
        }

        var requestId = _activePreviewRequestId;
        var generation = _previewGeneration;
        PreviewDiagnostics.Info(
            "Preview",
            $"DeletePreviewRelease start requestId=\"{requestId}\" generation={generation} previewPath=\"{previewPath}\" targetPath=\"{matchedPath}\" targetCount={deleteTargetPaths.Count}");

        try
        {
            await CancelAndClearPreviewAsync("delete-target", failOnShellHostDisposeFailure: true);
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error(
                "Preview",
                $"DeletePreviewRelease failed requestId=\"{requestId}\" generation={generation} previewPath=\"{previewPath}\" targetPath=\"{matchedPath}\" reason=\"{ex.Message}\"");
            throw new IOException("Failed to release the active preview before deleting the selected file.", ex);
        }

        PreviewDiagnostics.Info(
            "Preview",
            $"DeletePreviewRelease end requestId=\"{requestId}\" generation={generation} currentGeneration={_previewGeneration} previewPath=\"{previewPath}\" targetPath=\"{matchedPath}\"");
    }

    private async Task<bool> EnsureFileOperationPathReadyAsync(FileOperationContext context, string operationName)
    {
        if (!SpecialLocationService.IsSpecialUri(context.CurrentPath) && context.Tab.IsDisconnected)
        {
            ShowDisconnectedStatus();
            if (context.IsWorkspace)
            {
                context.Pane.FileList.StatusText = StatusText.Text;
            }

            _performanceLogger.Write($"operation-blocked-disconnected operation={operationName} path=\"{context.CurrentPath}\" reason=tab-state");
            return false;
        }

        if (context.IsWorkspace)
        {
            var ready = await EnsurePathReadyForOperationAsync(context.CurrentPath, $"workspace-{operationName}");
            if (!ready)
            {
                context.Pane.FileList.StatusText = StatusText.Text;
            }

            return ready;
        }

        return await EnsurePathReadyForOperationAsync(context.CurrentPath, operationName);
    }

    private Task _clipboardPreparation = Task.CompletedTask;
    private long _clipboardRequest;

    private Task SetPendingFileOperationAsync(PendingFileOperationKind operationKind, FolderPane? targetPane = null) =>
        _clipboardPreparation = PrepareClipboardAsync(operationKind, targetPane);

    private async Task PrepareClipboardAsync(PendingFileOperationKind operationKind, FolderPane? targetPane)
    {
        var request = ++_clipboardRequest;
        var clipboardSequence = GetClipboardSequenceNumber();
        var operationName = operationKind == PendingFileOperationKind.Copy ? "copy" : "move";
        if (GetActiveFileOperationContext(targetPane) is not { } context)
        {
            return;
        }

        if (!await EnsureFileOperationPathReadyAsync(context, operationName))
        {
            return;
        }

        if (SpecialLocationService.IsSpecialUri(context.CurrentPath))
        {
            SetFileOperationStatus(context, _text.Get("OperationUnavailableInSpecialLocation"));
            return;
        }

        var selectedEntries = context.SelectedEntries;
        if (selectedEntries.Count == 0)
        {
            SetFileOperationStatus(context, operationKind == PendingFileOperationKind.Copy
                ? _text.Get("CopyFailedNoSelection")
                : _text.Get("CutFailedNoSelection"));
            return;
        }

        if (request != _clipboardRequest) return;
        _pendingFileOperation = null;
        var operationItems = selectedEntries
            .Select(entry => new FileTransferItem(entry.FullPath, entry.Name, entry.IsDirectory))
            .ToList();
        var valid = await Task.Run(() => operationItems.All(item =>
            item.IsDirectory ? Directory.Exists(item.SourcePath) : File.Exists(item.SourcePath)));
        if (request != _clipboardRequest || clipboardSequence != GetClipboardSequenceNumber()) return;
        if (!valid)
        {
            SetFileOperationStatus(context, _text.Format("OperationFailedSourceMissing", GetOperationName(operationKind)));
            return;
        }
        _pendingFileOperation = new PendingFileOperation(operationItems, operationKind);
        _internalClipboardSequence = GetClipboardSequenceNumber();
        SetFileOperationStatus(context, operationKind == PendingFileOperationKind.Copy
            ? _text.Format("CopyReady", FormatOperationTargetSummary(operationItems))
            : _text.Format("MoveReady", FormatOperationTargetSummary(operationItems)));
    }

    private async Task PastePendingFileOperationAsync(FolderPane? targetPane = null)
    {
        if (_isFileOperationInProgress)
        {
            return;
        }

        if (GetActiveFileOperationContext(targetPane) is not { } context)
        {
            return;
        }

        var preparation = _clipboardPreparation;
        var sequence = GetClipboardSequenceNumber();
        bool CanPaste() => !_isClosingForSave && !_isFileOperationInProgress
            && ReferenceEquals(preparation, _clipboardPreparation) && sequence == GetClipboardSequenceNumber()
            && ReferenceEquals(context.Pane.ActiveTab, context.Tab)
            && string.Equals(context.Tab.Navigation.CurrentPath, context.CurrentPath, StringComparison.OrdinalIgnoreCase);
        if (!await EnsureFileOperationPathReadyAsync(context, "paste"))
        {
            return;
        }

        if (SpecialLocationService.IsSpecialUri(context.CurrentPath))
        {
            SetFileOperationStatus(context, _text.Get("OperationUnavailableInSpecialLocation"));
            return;
        }

        IReadOnlyList<FileTransferItem> operationItems;
        PendingFileOperationKind operationKind;
        ShellVirtualClipboardExtraction? virtualExtraction = null;

        // A fast Ctrl+V must never paste an older selection while Ctrl+C is checking a slow share.
        await preparation;
        if (!CanPaste()) return;
        var pending = IsInternalClipboardValid() ? _pendingFileOperation : null;
        if (pending is not null)
        {
            operationItems = pending.Items;
            operationKind = pending.Kind;
        }
        else
        {
            // Read the clipboard on its STA. Only plain paths go to the worker.
            var paths = TryGetExternalClipboardPaths();
            if (paths is not null)
            {
                operationKind = GetExternalPreferredDropEffect();
                var externalItems = await Task.Run(() => FileOperationService.ReadTransferItems(paths));
                if (!CanPaste()) return;
                if (externalItems is null)
                {
                    SetFileOperationStatus(context, _text.Get("PasteFailedSourceMissing"));
                    return;
                }
                PerfLog.WriteVerbose($"clipboard-paste sourceType=file-drop itemCount={externalItems.Count}");
                operationItems = externalItems;
            }
            else if (ShellVirtualFileClipboard.ContainsVirtualFiles())
            {
                if (!ShellVirtualFileClipboard.TryExtract(out virtualExtraction, out var error) || virtualExtraction is null)
                {
                    var message = _text.Format("PasteFailedPrefix", error);
                    SetFileOperationStatus(context, message);
                    MessageBox.Show(this, error, _text.Get("PasteFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                _performanceLogger.Write($"clipboard-paste sourceType=shell-virtual clipboardFormats=\"{ShellVirtualFileClipboard.GetAvailableFormatsForLog()}\" descriptorCount={virtualExtraction.DescriptorCount} extractedCount={virtualExtraction.ExtractedCount} tempRoot=\"{Path.GetFileName(virtualExtraction.TempRoot)}\" pasteTarget=\"{Path.GetFileName(context.CurrentPath)}\"");
                operationItems = virtualExtraction.Items;
                operationKind = PendingFileOperationKind.Copy;
            }
            else
            {
                SetFileOperationStatus(context, _text.Get("PasteFailedNoPending"));
                return;
            }
        }

        try
        {
            var completedPaths = await ExecuteFileTransferAsync(
                operationItems,
                context.CurrentPath,
                operationKind,
                refreshActiveFolder: true,
                refreshTab: context.Tab,
                statusContext: context,
                refreshPane: context.Pane);

            var completed = completedPaths.Count > 0;
            if (completed && operationKind == PendingFileOperationKind.Move && ReferenceEquals(_pendingFileOperation, pending))
            {
                _pendingFileOperation = null;
            }
        }
        finally
        {
            virtualExtraction?.Dispose();
        }
    }

    private async Task CreateNewItemAsync(NewItemKind kind, FolderPane? targetPane = null)
    {
        if (GetActiveFileOperationContext(targetPane) is not { } context)
        {
            return;
        }

        var operationName = kind == NewItemKind.Folder ? "create-folder" : "create-file";
        if (!await EnsureFileOperationPathReadyAsync(context, operationName))
        {
            return;
        }

        if (SpecialLocationService.IsSpecialUri(context.CurrentPath))
        {
            SetFileOperationStatus(context, _text.Get("OperationUnavailableInSpecialLocation"));
            return;
        }

        if (_isFileOperationInProgress) return;
        _isFileOperationInProgress = true;
        try
        {
            var isDirectory = kind == NewItemKind.Folder;
            var baseName = isDirectory
                ? _text.Get("NewFolderName")
                : _text.Get("NewTextDocumentName");
            var extension = isDirectory ? "" : ".txt";
            var targetPath = await Task.Run(() =>
                _fileOperationService.GetAvailableNewItemPath(context.CurrentPath, baseName, extension, isDirectory));

            if (isDirectory)
            {
                await _fileOperationService.CreateDirectoryAsync(targetPath);
            }
            else
            {
                await _fileOperationService.CreateTextFileAsync(targetPath);
            }

            _undoService.Clear();
            var created = await Task.Run(() =>
                new UndoFileOperationItem("", targetPath, isDirectory).CaptureForDeletion());
            _undoService.RecordFileOperation(UndoOperationKind.Create, [created]);

            if (context.IsWorkspace)
            {
                context.Pane.FileList.StatusMessagePrefix = _text.Format("CreatedItem", Path.GetFileName(targetPath));
                await ReloadFolderPanesShowingPathAsync(context.CurrentPath, context.Pane);
                SetNormalStatusText(_text.Format("CreatedItem", Path.GetFileName(targetPath)));
                SelectItemInPaneByPath(context.Pane, targetPath);
                BeginRenameSelected(context.Pane);
                _performanceLogger.Write($"folder-pane-create paneId={context.Pane.Id} path=\"{targetPath}\" directory={isDirectory}");
            }
            else
            {
                await LoadFolderAsync(context.CurrentPath, targetTab: context.Tab);
                SelectItemByPath(targetPath);
                BeginRenameSelected();
                SetNormalStatusText(_text.Format("CreatedItem", Path.GetFileName(targetPath)));
            }
        }
        catch (Exception ex)
        {
            var failedMsg = _text.Format("CreateFailedPrefix", ex.Message);
            SetFileOperationStatus(context, failedMsg);
            var title = kind == NewItemKind.Folder
                ? _text.Get("CreateFolderFailedTitle")
                : _text.Get("CreateFileFailedTitle");
            MessageBox.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            await FinalizeSelfFileOperationAsync("create");
        }
    }

    private async Task UndoLastActionAsync(FolderPane? targetPane = null)
    {
        if (GetActiveFileOperationContext(targetPane) is not { } context)
        {
            return;
        }

        if (!await EnsureFileOperationPathReadyAsync(context, "undo"))
        {
            return;
        }

        if (_isFileOperationInProgress) return;
        var lastAction = _undoService.LastAction;
        if (lastAction is null)
        {
            SetFileOperationStatus(context, _text.Get("UndoNothing"));
            return;
        }

        var affectedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (lastAction is RenameUndoAction rename)
            {
                var dir1 = Path.GetDirectoryName(rename.OriginalPath);
                if (!string.IsNullOrEmpty(dir1)) affectedDirs.Add(dir1);
                var dir2 = Path.GetDirectoryName(rename.CurrentPath);
                if (!string.IsNullOrEmpty(dir2)) affectedDirs.Add(dir2);
            }
            else if (lastAction is FileOperationUndoAction fileOp)
            {
                foreach (var item in fileOp.Items)
                {
                    var dir1 = Path.GetDirectoryName(item.OriginalPath);
                    if (!string.IsNullOrEmpty(dir1)) affectedDirs.Add(dir1);
                    var dir2 = Path.GetDirectoryName(item.CurrentPath);
                    if (!string.IsNullOrEmpty(dir2)) affectedDirs.Add(dir2);
                    if (!string.IsNullOrEmpty(item.ReplacedPath))
                    {
                        var dir3 = Path.GetDirectoryName(item.ReplacedPath);
                        if (!string.IsNullOrEmpty(dir3)) affectedDirs.Add(dir3);
                    }
                }
            }
        }
        catch
        {
            // fallback in case of path parsing error
        }

        _isFileOperationInProgress = true;
        try
        {
            IReadOnlyCollection<string> pathsToSelect;
            var canceled = false;
            try
            {
                pathsToSelect = await _undoService.UndoLastAsync(path =>
                    MessageBox.Show(this, _text.Format("UndoConfirmDeletion", path), _text.Get("DeleteConfirmTitle"),
                        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
                    new WindowInteropHelper(this).Handle);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
                pathsToSelect = [];
            }
            finally
            {
                // On failure or cancellation an earlier part of the batch may already be complete.
                foreach (var dir in affectedDirs)
                    await ReloadFolderPanesShowingPathAsync(dir, context.Pane);
            }
            if (canceled)
            {
                SetFileOperationStatus(context, _text.Get("UndoCanceled"));
                return;
            }

            // Restore selection for the affected paths in all matching visible panes
            var uniquePanes = GetDisplayedWorkspacePanes().Concat([_primaryPaneGroup]).Distinct().ToList();
            foreach (var pane in uniquePanes)
            {
                if (pane.ActiveTab is { } tab)
                {
                    var paneDir = tab.Navigation.CurrentPath;
                    var pathsForPane = pathsToSelect.Where(p => IsPathInDirectory(p, paneDir)).ToList();
                    if (pathsForPane.Count > 0)
                    {
                        var isTargetPane = ReferenceEquals(pane, context.Pane);
                        var selectedEntries = SelectItemsInPaneByPaths(pane, pathsForPane, focus: isTargetPane);
                        if (IsWorkspaceDisplayPane(pane))
                        {
                            UpdateWorkspacePaneStatusAsync(pane, selectedEntries);
                        }
                    }
                }
            }

            if (context.IsWorkspace)
            {
                context.Pane.FileList.StatusMessagePrefix = _text.Get("UndoComplete");
                _performanceLogger.Write($"folder-pane-undo paneId={context.Pane.Id} path=\"{context.CurrentPath}\" selected={pathsToSelect.Count}");
            }
            else
            {
                _statusSummaryCoordinator.StatusMessagePrefix = _text.Get("UndoComplete");
                RefreshCurrentFolderSummary();
                UpdateSelectedItemStatus();
            }
        }
        catch (Exception ex)
        {
            var failedMsg = _text.Format("UndoFailedPrefix", ex.Message);
            SetFileOperationStatus(context, failedMsg);
            MessageBox.Show(this, ex.Message, _text.Get("UndoFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            await FinalizeSelfFileOperationAsync("undo");
        }
    }

    private async void NewFolderButton_Click(object sender, RoutedEventArgs e)
    {
        await CreateNewItemAsync(NewItemKind.Folder);
    }

    private async void NewFileButton_Click(object sender, RoutedEventArgs e)
    {
        await CreateNewItemAsync(NewItemKind.TextFile);
    }



    private void RenameTextBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.DataContext is not FileEntry entry || !entry.IsRenaming)
        {
            return;
        }

        _activeRenameTextBox = textBox;
        _renameFocus.FocusAndSelectRenameText(textBox, entry);
    }

    private void RenameTextBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.DataContext is not FileEntry entry || !entry.IsRenaming)
        {
            return;
        }

        PrepareRenameTextBoxMouseInput(textBox);
        if (!textBox.IsKeyboardFocusWithin)
        {
            textBox.Focus();
            Keyboard.Focus(textBox);
            e.Handled = true;
        }
    }

    private void RenameTextBox_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBox textBox && textBox.DataContext is FileEntry { IsRenaming: true })
        {
            PrepareRenameTextBoxMouseInput(textBox);
        }
    }

    private void RenameTextBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBox textBox && textBox.DataContext is FileEntry { IsRenaming: true })
        {
            PrepareRenameTextBoxMouseInput(textBox);
            e.Handled = true;
        }
    }

    private void RenameTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox textBox && textBox.DataContext is FileEntry { IsRenaming: true })
        {
            _activeRenameTextBox = textBox;
        }
    }

    private async void RenameTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.DataContext is not FileEntry entry)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _activeRenameTextBoxMouseDown = false;
            entry.RenameText = textBox.Text;
            var committed = await CommitRenameAsync(entry);
            if (!committed)
            {
                textBox.Focus();
                Keyboard.Focus(textBox);
            }
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _activeRenameTextBoxMouseDown = false;
            CancelRename(entry);
            if (FindPaneContainingEntry(entry) is { } pane && GetFolderPaneListView(pane) is { } listView)
            {
                listView.Focus();
            }
            else
            {
                ItemsList.Focus();
            }
        }
    }

    private async void RenameTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.DataContext is not FileEntry entry || !entry.IsRenaming)
        {
            return;
        }

        if (_activeRenameTextBoxMouseDown && ReferenceEquals(textBox, _activeRenameTextBox))
        {
            _activeRenameTextBoxMouseDown = false;
            await Dispatcher.InvokeAsync(() =>
            {
                if (entry.IsRenaming)
                {
                    textBox.Focus();
                    Keyboard.Focus(textBox);
                }
            }, DispatcherPriority.ContextIdle);
            return;
        }

        entry.RenameText = textBox.Text;
        var committed = await CommitRenameAsync(entry);
        if (!committed && entry.IsRenaming)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                textBox.Focus();
                Keyboard.Focus(textBox);
            }, DispatcherPriority.ContextIdle);
        }
    }

    private void CancelRename(FileEntry entry, bool showStatus = true)
    {
        if (!entry.IsRenaming)
        {
            return;
        }

        _renameInteraction.BeginCancel();
        try
        {
            entry.CancelRename();
            ClearActiveRenameEntry(entry);
        }
        finally
        {
            _renameInteraction.EndCancel();
        }

        if (showStatus)
        {
            SetNormalStatusText(_text.Get("RenameCanceled"));
        }
    }

    private string FormatOperationTargetSummary(IReadOnlyCollection<FileTransferItem> items)
    {
        return items.Count == 1
            ? items.First().Name
            : _text.Format("MultipleItems", items.Count);
    }

    private enum NewItemKind
    {
        Folder,
        TextFile
    }

    private sealed record FileOperationContext(
        bool IsWorkspace,
        FolderPane Pane,
        FolderTab Tab,
        string CurrentPath,
        IReadOnlyList<FileEntry> SelectedEntries);

    private sealed record PendingFileOperation(IReadOnlyList<FileTransferItem> Items, PendingFileOperationKind Kind);

    private enum PendingFileOperationKind
    {
        Copy,
        Move
    }

    private string GetOperationName(PendingFileOperationKind operationKind)
    {
        return operationKind == PendingFileOperationKind.Copy
            ? _text.Get("OperationCopy")
            : _text.Get("OperationMove");
    }

    private static string[]? TryGetExternalClipboardPaths()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList())
            {
                return null;
            }

            var paths = Clipboard.GetFileDropList();
            if (paths == null || paths.Count == 0)
            {
                return null;
            }

            return paths.Cast<string>().ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static PendingFileOperationKind GetExternalPreferredDropEffect()
    {
        try
        {
            var dataObject = Clipboard.GetDataObject();
            if (dataObject != null && dataObject.GetDataPresent("Preferred DropEffect"))
            {
                var effectData = dataObject.GetData("Preferred DropEffect");
                int effectValue = 0;
                if (effectData is MemoryStream ms)
                {
                    try
                    {
                        ms.Position = 0;
                    }
                    catch
                    {
                    }
                    byte[] bytes = new byte[4];
                    if (ms.Read(bytes, 0, 4) == 4)
                    {
                        effectValue = BitConverter.ToInt32(bytes, 0);
                    }
                }
                else if (effectData is byte[] bytes)
                {
                    if (bytes.Length >= 4)
                    {
                        effectValue = BitConverter.ToInt32(bytes, 0);
                    }
                }
                else if (effectData is int intVal)
                {
                    effectValue = intVal;
                }

                // DragDropEffects.Move = 2
                if ((effectValue & 2) != 0)
                {
                    return PendingFileOperationKind.Move;
                }
            }
        }
        catch
        {
        }
        return PendingFileOperationKind.Copy;
    }

    private async Task FinalizeSelfFileOperationAsync(string operationName)
    {
        SuppressFolderWatchRefreshForSelfOperation(operationName);
        _isFileOperationInProgress = false;
        await ProcessPendingFolderWatchRefreshAsync();
        await ProcessPendingDriveListRefreshAsync();
    }
}
