using System.IO;
using System.Windows;

namespace FileKakari;

public partial class MainWindow
{
    // A drop has already been accepted by WPF. Keep its paths and destination
    // while the preceding drop finishes refreshing its source and target panes.
    private readonly SemaphoreSlim _fileDropGate = new(1, 1);

    private async Task DropFileItemsAsync(
        IReadOnlyList<FileDragItem> dragItems,
        string targetDirectory,
        PendingFileOperationKind operationKind,
        bool confirmNonSelfCopy = false,
        FolderPane? refreshPane = null,
        FolderTab? refreshTab = null)
    {
        refreshPane ??= GetNormalFolderPane();
        await _fileDropGate.WaitAsync();
        try
        {
            if (_isClosingForSave) return;
            await ProcessFileDropAsync(dragItems, targetDirectory, operationKind,
                confirmNonSelfCopy, refreshPane, refreshTab);
        }
        finally
        {
            _fileDropGate.Release();
        }
    }

    private async Task ProcessFileDropAsync(
        IReadOnlyList<FileDragItem> dragItems,
        string targetDirectory,
        PendingFileOperationKind operationKind,
        bool confirmNonSelfCopy,
        FolderPane? refreshPane,
        FolderTab? refreshTab)
    {
        IReadOnlyList<FileTransferItem>? operationItems;
        if (dragItems[0].IsExternal)
        {
            var paths = dragItems.Select(item => item.SourcePath).ToArray();
            operationItems = await Task.Run(() => FileOperationService.ReadTransferItems(paths));
            if (operationItems is null)
            {
                MessageBox.Show(this, _text.Get("PasteFailedSourceMissing"), _text.Get("PasteFailedTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        else
        {
            operationItems = dragItems.Select(item => new FileTransferItem(item.SourcePath, item.Name, item.IsDirectory)).ToArray();
        }
        await ExecuteFileTransferAsync(operationItems, targetDirectory, operationKind,
            confirmNonSelfCopy: confirmNonSelfCopy, refreshPane: refreshPane, refreshTab: refreshTab);
    }

    private async Task<List<string>> ExecuteFileTransferAsync(
        IReadOnlyList<FileTransferItem> items,
        string targetDirectory,
        PendingFileOperationKind operationKind,
        bool refreshActiveFolder = true,
        FolderTab? refreshTab = null,
        FileOperationContext? statusContext = null,
        bool confirmNonSelfCopy = false,
        FolderPane? refreshPane = null)
    {
        if (SpecialLocationService.IsSpecialUri(targetDirectory))
        {
            var errorMsg = "Copy/Move to special URI is not supported.";
            if (statusContext is not null)
            {
                SetFileOperationStatus(statusContext, _text.Format("PasteFailedPrefix", errorMsg));
            }
            else
            {
                SetNormalStatusText(_text.Format("PasteFailedPrefix", errorMsg));
            }
            MessageBox.Show(this, errorMsg, _text.Get("PasteFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return new List<string>();
        }

        if (!await EnsurePathReadyForOperationAsync(targetDirectory, "transfer-target"))
        {
            return new List<string>();
        }

        if (_isClosingForSave || _isFileOperationInProgress) return [];
        _isFileOperationInProgress = true;

        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var result = await _fileOperations.TransferAsync(hwnd, items, targetDirectory, operationKind,
                confirmNonSelfCopy ? ConfirmDragCopy : null);
            if (result is null) return [];
            var (sourcePaths, executedTargets, canUndo, errorCode, userAborted, selfError) = result;
            if (selfError is not null || (operationKind == PendingFileOperationKind.Copy && errorCode != 0))
            {
                var message = selfError?.Message ?? $"Shell operation failed (Error: {errorCode})";
                var failedMessage = _text.Format("PasteFailedPrefix", message);
                if (statusContext is not null)
                    SetFileOperationStatus(statusContext, failedMessage);
                else
                    SetNormalStatusText(failedMessage);
                if (selfError is null) return [];
                MessageBox.Show(this, message, _text.Get("PasteFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                if (executedTargets.Count == 0) return [];
            }

            var incompleteMove = operationKind == PendingFileOperationKind.Move
                && (errorCode != 0 || executedTargets.Count != items.Count);
            var completed = !userAborted && !incompleteMove;
            var operationStatus = operationKind == PendingFileOperationKind.Copy
                ? _text.Format("CopiedMultiple", executedTargets.Count)
                : _text.Format("MovedMultiple", executedTargets.Count);

            if (!canUndo) operationStatus += " " + _text.Get("UndoUnsupported");

            if (refreshActiveFolder)
            {
                var preferredPane = refreshPane ?? (refreshTab is not null ? FindPaneForTab(refreshTab) : (ActiveTab is not null ? FindPaneForTab(ActiveTab) : null));
                var reloadPlan = FileTransferResultService.CreateReloadPlan(
                    targetDirectory,
                    executedTargets,
                    sourcePaths,
                    includeSourceDirectories: operationKind == PendingFileOperationKind.Move);
                var revealTargets = reloadPlan.RevealTargetPaths;

                if (operationKind == PendingFileOperationKind.Move && completed)
                {
                    SynchronizeMovedSourcePaneItems(sourcePaths, reloadPlan.TargetDirectory);
                }

                _performanceLogger.Write(
                    $"file-transfer-refresh-plan operationKind={operationKind} sourceRefreshRequested={operationKind == PendingFileOperationKind.Move} " +
                    $"targetRefreshRequested=true reloadPathCount={reloadPlan.ReloadPaths.Count}");

                bool revealAndSelectExecuted = false;
                foreach (var path in reloadPlan.ReloadPaths)
                {
                    _folderWatchTabTracker.MarkTabsPendingExternalChange(path);
                    if (string.Equals(NormalizePathForComparison(path), NormalizePathForComparison(reloadPlan.TargetDirectory), StringComparison.OrdinalIgnoreCase)
                        && preferredPane is not null
                        && revealTargets.Count > 0
                        && completed)
                    {
                        var didReveal = await ReloadFolderPanesShowingPathAsync(path, preferredPane, FileListRestorePolicy.RevealAndSelectPaths, revealTargets);
                        if (didReveal)
                        {
                            revealAndSelectExecuted = true;
                        }
                    }
                    else
                    {
                        await ReloadFolderPanesShowingPathAsync(path, preferredPane);
                    }
                }

                // Restore/focus selection only if the operation completed fully without user abort.
                if (completed && preferredPane?.ActiveTab is { } displayedTab
                    && (refreshTab is null || ReferenceEquals(refreshTab, displayedTab))
                    && WorkspacePathService.IsSamePath(displayedTab.Navigation.CurrentPath, targetDirectory))
                {
                    var workspacePane = IsWorkspaceDisplayPane(preferredPane);
                    if (workspacePane)
                        preferredPane.FileList.StatusMessagePrefix = operationStatus;
                    else if (ReferenceEquals(preferredPane, GetNormalFolderPane()))
                        _statusSummaryCoordinator.StatusMessagePrefix = operationStatus;
                    if (!revealAndSelectExecuted)
                    {
                        SelectItemsInPaneByPaths(preferredPane, revealTargets);
                    }

                    if (ReferenceEquals(preferredPane, GetNormalFolderPane()))
                    {
                        SyncNormalPaneDisplayStateFromView(preferredPane);
                    }

                    _performanceLogger.Write($"file-transfer-reveal target=\"{reloadPlan.TargetDirectory}\" requested={executedTargets.Count} distinct={revealTargets.Count} paneId=\"{preferredPane.Id}\" policyApplied={revealAndSelectExecuted}");

                    if (workspacePane)
                        UpdateWorkspacePaneStatusAsync(preferredPane, GetSelectedWorkspacePaneEntries(preferredPane));
                    else if (ReferenceEquals(preferredPane, GetNormalFolderPane()))
                    {
                        RefreshCurrentFolderSummary();
                        UpdateNavigationButtons();
                    }
                }
            }
            else
            {
                if (completed)
                {
                    if (statusContext is not null)
                    {
                        SetFileOperationStatus(statusContext, operationStatus);
                    }
                    else
                    {
                        StatusText.Text = operationStatus;
                    }
                }
            }

            if (incompleteMove && (!userAborted || executedTargets.Count > 0))
            {
                var message = _text.Format("MoveIncomplete", executedTargets.Count, items.Count);
                if (errorCode != 0) message += $" (0x{errorCode:X})";
                MessageBox.Show(this, message, _text.Get("MoveIncompleteTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return completed ? executedTargets : [];
        }
        catch (Exception ex)
        {
            if (statusContext is not null)
            {
                SetFileOperationStatus(statusContext, _text.Format("PasteFailedPrefix", ex.Message));
            }
            else
            {
                SetNormalStatusText(_text.Format("PasteFailedPrefix", ex.Message));
            }
            MessageBox.Show(this, ex.Message, _text.Get("PasteFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return new List<string>();
        }
        finally
        {
            SuppressFolderWatchRefreshForSelfOperation("file-transfer");
            _isFileOperationInProgress = false;
            await ProcessPendingFolderWatchRefreshAsync();
            await ProcessPendingDriveListRefreshAsync();
        }
    }

    private void SynchronizeMovedSourcePaneItems(IReadOnlyList<string> sourcePaths, string targetDirectory)
    {
        var sourcePathSet = sourcePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sourcePathSet.Count == 0)
        {
            return;
        }

        var targetPath = NormalizePathForComparison(targetDirectory);
        var panes = GetDisplayedWorkspacePanes()
            .Append(_primaryPaneGroup)
            .Distinct()
            .ToList();

        foreach (var pane in panes)
        {
            if (pane.ActiveTabState is not { } state
                || string.Equals(NormalizePathForComparison(state.CurrentPath), targetPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var paneItems = GetPaneItems(pane);
            var itemsToRemove = paneItems
                .Where(entry => sourcePathSet.Contains(entry.FullPath)
                    && string.Equals(
                        NormalizePathForComparison(Path.GetDirectoryName(entry.FullPath)),
                        NormalizePathForComparison(state.CurrentPath),
                        StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (itemsToRemove.Count == 0)
            {
                continue;
            }

            var itemCountBefore = paneItems.Count;
            var visibleCountBefore = IsWorkspaceDisplayPane(pane)
                ? CountVisibleItems(pane.FileList.ItemsView)
                : CountVisibleItems(ItemsView);
            foreach (var entry in itemsToRemove)
            {
                paneItems.Remove(entry);
            }

            var remainingPaths = paneItems.Select(entry => entry.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var remainingSelectedPaths = state.SelectedPaths
                .Where(remainingPaths.Contains)
                .ToList();
            state.SelectedPaths = remainingSelectedPaths;
            if (IsWorkspaceDisplayPane(pane))
            {
                pane.SelectedPaths = remainingSelectedPaths;
            }

            state.StoreItems(state.CurrentPath, paneItems.ToList());
            RefreshPaneItemsPreservingFilter(pane, "file-transfer-source-move");
            RestorePaneSelectionWithoutFocus(pane, remainingSelectedPaths);

            var session = FindSessionContainingPane(pane);
            var visibleCountAfter = IsWorkspaceDisplayPane(pane)
                ? CountVisibleItems(pane.FileList.ItemsView)
                : CountVisibleItems(ItemsView);
            _performanceLogger.Write(
                $"file-transfer-source-synchronized sessionId={session?.Id ?? "unknown"} paneId={pane.Id} " +
                $"path=\"{Path.GetFileName(state.CurrentPath)}\" filterTextLength={(state.FilterText ?? string.Empty).Length} filterPreserved=true " +
                $"itemCountBefore={itemCountBefore} itemCountAfter={paneItems.Count} " +
                $"visibleCountBefore={visibleCountBefore} visibleCountAfter={visibleCountAfter} " +
                $"collectionViewRefreshed=true sourceRefreshRequested=true targetRefreshRequested=true removedCount={itemsToRemove.Count}");
        }
    }

    private bool ConfirmDragCopy(int itemCount, string targetDirectory)
    {
        var result = MessageBox.Show(
            this,
            _text.Format("DragCopyConfirmMessage", itemCount, targetDirectory),
            _text.Get("DragCopyConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }
}
