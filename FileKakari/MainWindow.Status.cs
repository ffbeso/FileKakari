using System.Windows;
using System.Windows.Controls;

namespace FileKakari;

public partial class MainWindow
{
    private void SyncNormalPaneSelectionFromView()
    {
        if (GetNormalFolderPane() is not { } pane)
        {
            return;
        }

        var selectedPaths = ItemsList.SelectedItems
            .OfType<FileEntry>()
            .Select(entry => entry.FullPath)
            .ToList();
        pane.SelectedPaths = selectedPaths;
        SyncNormalPaneStatusFromView(pane);
        if (pane.ActiveTabState is { } state)
        {
            state.SelectedPaths = selectedPaths;
        }
    }

    private void SyncNormalPaneStatusFromView()
    {
        if (GetNormalFolderPane() is { } pane)
        {
            SyncNormalPaneStatusFromView(pane);
        }
    }

    private void SetNormalStatusText(string text)
    {
        // Drawing compatibility: normal mode still renders through StatusText while
        // FolderPane remains the model-side source for subsequent status reads.
        StatusText.Text = text;
        SyncNormalPaneStatusFromView();
    }

    private void SetNormalStatusText(FolderPane pane, string text)
    {
        StatusText.Text = text;
        SyncNormalPaneStatusFromView(pane);
    }

    private void SyncNormalPaneStatusFromView(FolderPane pane)
    {
        SyncGroupCollapseTabState(ItemsList, pane.ActiveTabState);
        pane.FileList.StatusText = StatusText.Text;
    }

    private void WorkspacePaneFileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListView listView)
        {
            SelectionUpdateBatch.RunOrDefer(listView, () => ProcessWorkspacePaneSelectionChanged(listView));
        }
    }

    private void ProcessWorkspacePaneSelectionChanged(ListView listView)
    {
        if (WorkspaceSplitGrid.Visibility != Visibility.Visible
            || InternalPageHost.Visibility == Visibility.Visible
            || listView.DataContext is not FolderPane pane)
        {
            return;
        }

        if (!IsPaneOwnedByActiveWorkspaceSession(pane))
        {
            PerfLog.WriteVerbose($"workspace-selection-skip reason=inactive-session-pane paneId={pane.Id} activeSessionId={_activeWorkspaceSession?.Id ?? "null"} selectedSessionId={GetSelectedWorkspaceSession()?.Id ?? "null"}");
            return;
        }

        SyncPaneSelectionFromListView(pane, listView);
        if (ReferenceEquals(pane, _activeWorkspaceSession.ActivePaneGroup))
        {
            var selectedEntries = listView.SelectedItems.OfType<FileEntry>().ToList();
            if (TryRecordPreviewExplicitSelectionChanged(pane))
            {
                return;
            }

            if (IsPreviewSuppressedForProgrammaticSelection(out var origin))
            {
                LogPreviewSelectionSuppressed(pane, selectedEntries, "workspace-pane-selection-changed", origin, "programmatic-selection");
                return;
            }

            if (IsPreviewAwaitingExplicitSelection(pane, out var awaitSource))
            {
                LogPreviewSelectionSuppressed(pane, selectedEntries, "workspace-pane-selection-changed", "restore", $"awaiting-explicit-selection:{awaitSource}");
                return;
            }

            RequestPreviewFromUserSelection(pane, selectedEntries, "workspace-pane-selection-changed");
        }
    }

    private void ClearSelectionForPane(FolderPane pane, ListView listView, bool updateStatus = true)
    {
        // Keep blank-click clearing scoped to the pane that received the input.
        listView.SelectedItems.Clear();
        if (updateStatus)
        {
            SyncPaneSelectionFromListView(pane, listView);
        }
    }

    private void SyncPaneSelectionFromListView(FolderPane pane, ListView listView)
    {
        if (!IsWorkspaceDisplayPane(pane))
        {
            SyncNormalPaneSelectionFromView();
            return;
        }

        UpdateWorkspacePaneSelectionFromListView(pane, listView);
    }

    private void UpdateWorkspacePaneSelectionFromListView(FolderPane pane, ListView listView)
    {
        if (pane.FileList.ViewStateSyncSuppression.IsActive)
        {
            return;
        }

        var selectedPaths = listView.SelectedItems
            .OfType<FileEntry>()
            .Select(entry => entry.FullPath)
            .ToList();
        if (TryGetDisplayedWorkspacePaneTab(pane, out var displayedTab))
        {
            if (ReferenceEquals(displayedTab, pane.ActiveTab))
            {
                pane.SelectedPaths = selectedPaths;
            }

            displayedTab.State.SelectedPaths = selectedPaths;
            UpdateWorkspacePaneStatusAsync(pane, listView.SelectedItems.OfType<FileEntry>().ToList());
            return;
        }

        PerfLog.WriteVerbose($"workspace-selection-sync-skip reason=displayed-tab-unresolved paneId={pane.Id} loadedStateId=\"{pane.FileList.LoadedStateId ?? ""}\" activeStateId=\"{pane.ActiveTabState?.Id ?? ""}\"");
    }

    private void UpdateWorkspacePaneStatus(FolderPane pane)
    {
        _folderPaneController.UpdateStatus(pane);
    }

    private void UpdateWorkspacePaneStatusAsync(FolderPane pane, IReadOnlyList<FileEntry> selectedEntries)
    {
        _ = _folderPaneController.UpdateStatusAsync(pane, selectedEntries);
    }

    private bool IsOperationViewCurrent(FileOperationContext context) =>
        ReferenceEquals(context.Pane.ActiveTab, context.Tab)
        && WorkspacePathService.IsSamePath(context.Tab.Navigation.CurrentPath, context.CurrentPath)
        && (context.IsWorkspace ? IsWorkspaceDisplayPane(context.Pane) : ReferenceEquals(context.Pane, GetNormalFolderPane()));

    private void SetFileOperationStatus(FileOperationContext context, string text)
    {
        if (!IsOperationViewCurrent(context)) return;
        if (context.IsWorkspace)
            context.Pane.FileList.StatusText = text;
        else
            SetNormalStatusText(text);
    }

    private void ShowDisconnectedStatus()
    {
        SetNormalStatusText(_text.Get("DriveDisconnectedStatus"));
    }

    private string GetStatusDiagnosticsStatus()
    {
        return _statusSummaryCoordinator.GetDiagnosticsStatus();
    }

    private void ItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectionUpdateBatch.RunOrDefer(ItemsList, ProcessNormalPaneSelectionChanged);
    }

    private void ProcessNormalPaneSelectionChanged()
    {
        _fileListInput.HandleSelectionChanged();
        if (!_listViewRestore.IsRestoring && !_suppressSelectionStatusUpdates)
        {
            SyncNormalPaneSelectionFromView();
        }
        if (WorkspaceSplitGrid.Visibility != Visibility.Visible
            && InternalPageHost.Visibility != Visibility.Visible)
        {
            var pane = GetNormalFolderPane() ?? _primaryPaneGroup;
            var selectedEntries = ItemsList.SelectedItems.OfType<FileEntry>().ToList();
            if (TryRecordPreviewExplicitSelectionChanged(pane))
            {
                return;
            }

            if (IsPreviewSuppressedForProgrammaticSelection(out var origin))
            {
                LogPreviewSelectionSuppressed(pane, selectedEntries, "normal-pane-selection-changed", origin, "programmatic-selection");
                return;
            }

            if (IsPreviewAwaitingExplicitSelection(pane, out var awaitSource))
            {
                LogPreviewSelectionSuppressed(pane, selectedEntries, "normal-pane-selection-changed", "restore", $"awaiting-explicit-selection:{awaitSource}");
                return;
            }

            RequestPreviewFromUserSelection(pane, selectedEntries, "normal-pane-selection-changed");
        }
    }

    private void UpdateSelectedItemStatus()
    {
        var context = GetActiveNavigationContext();
        _statusSummaryCoordinator.UpdateSelectedItemStatus(
            context.Tab,
            _isLoading,
            GetSelectedEntries,
            _devListPerfOptions.StatusAggregationEnabled,
            _diagnosticLoadId,
            RefreshCurrentFolderSummary);
    }

    private void RefreshCurrentFolderSummary()
    {
        var context = GetActiveNavigationContext();
        var isSpecial = context.Tab is not null && SpecialLocationService.IsSpecialUri(context.Tab.Navigation.CurrentPath);
        _statusSummaryCoordinator.RefreshCurrentFolderSummary(
            _items,
            ItemsView,
            FilterBox?.Text,
            _devListPerfOptions.StatusAggregationEnabled,
            isSpecial,
            _diagnosticLoadId,
            _isLoading);
    }
}
