using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace FileKakari;

public partial class MainWindow
{
    private long _deleteFlowGeneration;
    private long _lastDeleteFlowId;
    private DateTimeOffset _lastDeleteFlowStartedAt;
    private string _lastDeletePaneId = "";
    private IReadOnlyList<string> _lastDeleteTargetPaths = [];

    private long BeginDeleteFlowDiagnostics(FolderPane pane, IReadOnlyList<string> targetPaths)
    {
        var flowId = Interlocked.Increment(ref _deleteFlowGeneration);
        _lastDeleteFlowId = flowId;
        _lastDeleteFlowStartedAt = DateTimeOffset.UtcNow;
        _lastDeletePaneId = pane.Id;
        _lastDeleteTargetPaths = targetPaths.ToList();
        FreezeDeleteScrollRestoreState(flowId, pane);
        WriteDeleteFlowSnapshot(flowId, "delete-start", pane);
        return flowId;
    }

    private void FreezeDeleteScrollRestoreState(long flowId, FolderPane pane)
    {
        var targetState = pane.ActiveTabState;
        var listView = GetFolderPaneListView(pane);
        if (targetState is not { GroupMode: not GroupMode.None }
            || listView is null)
        {
            return;
        }

        var scrollViewer = FindVisualChild<ScrollViewer>(listView);
        var verticalOffset = scrollViewer?.VerticalOffset ?? targetState.VerticalOffset;
        var anchorState = AnchorScrollService.CaptureAnchorState(listView, targetState.GroupMode, verticalOffset);
        if (anchorState is null)
        {
            return;
        }

        pane.FileList.BeginDeleteScrollRestore(new DeleteScrollRestoreState(
            flowId,
            pane.Id,
            targetState.Id,
            targetState.CurrentPath,
            anchorState,
            DateTimeOffset.UtcNow));
    }

    private DeleteScrollRestoreState? GetDeleteScrollRestoreStateForPane(FolderPane pane)
    {
        var restoreState = pane.FileList.PendingDeleteScrollRestoreState;
        var activeState = pane.ActiveTabState;
        if (restoreState is null || activeState is null)
        {
            return null;
        }

        var isCurrent = DateTimeOffset.UtcNow - restoreState.CapturedAt < TimeSpan.FromSeconds(30)
            && string.Equals(restoreState.PaneId, pane.Id, StringComparison.Ordinal)
            && string.Equals(restoreState.StateId, activeState.Id, StringComparison.Ordinal)
            && string.Equals(restoreState.Path, activeState.CurrentPath, StringComparison.OrdinalIgnoreCase);
        if (isCurrent)
        {
            return restoreState;
        }

        pane.FileList.CompleteDeleteScrollRestore(restoreState.FlowId);
        return null;
    }

    private void CompleteDeleteScrollRestoreState(FolderPane pane, long flowId)
    {
        pane.FileList.CompleteDeleteScrollRestore(flowId);
    }

    private long GetDeleteFlowIdForChangedPath(string changedPath)
    {
        return DateTimeOffset.UtcNow - _lastDeleteFlowStartedAt < TimeSpan.FromSeconds(10)
            && _lastDeleteTargetPaths.Any(path =>
                string.Equals(path, changedPath, StringComparison.OrdinalIgnoreCase))
            ? _lastDeleteFlowId
            : 0;
    }

    private long GetDeleteFlowIdForPane(FolderPane pane)
    {
        return string.Equals(_lastDeletePaneId, pane.Id, StringComparison.OrdinalIgnoreCase)
            && DateTimeOffset.UtcNow - _lastDeleteFlowStartedAt < TimeSpan.FromSeconds(10)
            ? _lastDeleteFlowId
            : 0;
    }

    private void WriteDeleteFlowSnapshot(long flowId, string stage, FolderPane pane, string? changedPath = null)
    {
        if (!_performanceLogger.IsEnabled)
        {
            return;
        }

        var isWorkspacePane = IsWorkspaceDisplayPane(pane);
        var view = isWorkspacePane ? pane.FileList.ItemsView : ItemsView;
        var sourceCount = isWorkspacePane ? pane.FileList.Items.Count : _items.Count;
        var listView = GetFolderPaneListView(pane);
        var scrollViewer = listView is null ? null : FindVisualChild<ScrollViewer>(listView);
        var currentPath = (view.CurrentItem as FileEntry)?.FullPath ?? "";
        var selectedPaths = listView?.SelectedItems.OfType<FileEntry>().Select(item => item.FullPath).ToList() ?? [];
        var realizedContainers = listView is null ? 0 : FileListRangeSelectionHelper.EnumerateRealizedRows(listView)
            .Count(row => row.Content is FileEntry && ItemsControl.ItemsControlFromItemContainer(row) == listView);
        var collectionView = view as ListCollectionView;
        var deleteRestoreState = pane.FileList.PendingDeleteScrollRestoreState;
        var anchorState = deleteRestoreState?.AnchorState
            ?? pane.FileList.PendingAnchorScrollState
            ?? pane.ActiveTabState?.AnchorState;

        _performanceLogger.Write(
            $"delete-flow flowId={flowId} stage={stage} paneId={pane.Id} stateId={pane.ActiveTabState?.Id ?? ""} " +
            $"path=\"{EscapeDeleteDiagnosticValue(pane.CurrentPath)}\" changedPath=\"{EscapeDeleteDiagnosticValue(changedPath ?? "")}\" " +
            $"groupMode={pane.ActiveTabState?.GroupMode.ToString() ?? "none"} sourceCount={sourceCount} viewCount={CollectionViewUpdate.Count(view)} " +
            $"groupDescriptions={collectionView?.GroupDescriptions.Count ?? -1} groups={collectionView?.Groups?.Count ?? 0} " +
            $"sortDescriptions={view.SortDescriptions.Count} hasCustomSort={collectionView?.CustomSort is not null} " +
            $"currentPosition={view.CurrentPosition} currentPath=\"{EscapeDeleteDiagnosticValue(currentPath)}\" " +
            $"selected={selectedPaths.Count} selectedFirst=\"{EscapeDeleteDiagnosticValue(selectedPaths.FirstOrDefault() ?? "")}\" " +
            $"savedSelected={pane.ActiveTabState?.SelectedPaths.Count ?? 0} savedOffset={pane.ActiveTabState?.VerticalOffset ?? -1:N1} " +
            $"anchor=\"{EscapeDeleteDiagnosticValue(anchorState?.AnchorPath ?? "")}\" anchorRelativeY={anchorState?.RelativeOffset ?? double.NaN:N1} " +
            $"anchorPrevious=\"{EscapeDeleteDiagnosticValue(anchorState?.PreviousPath ?? "")}\" anchorNext=\"{EscapeDeleteDiagnosticValue(anchorState?.NextPath ?? "")}\" " +
            $"pendingAnchor={pane.FileList.PendingAnchorScrollState is not null} deleteRestoreLocked={deleteRestoreState is not null} " +
            $"offset={scrollViewer?.VerticalOffset ?? -1:N1} scrollableHeight={scrollViewer?.ScrollableHeight ?? -1:N1} viewportHeight={scrollViewer?.ViewportHeight ?? -1:N1} " +
            $"generatorStatus={listView?.ItemContainerGenerator.Status.ToString() ?? "none"} realized={realizedContainers} " +
            $"virtualization={GetDeleteDiagnosticVirtualizationMode(listView)} virtualizingWhenGrouping={GetDeleteDiagnosticVirtualizingWhenGrouping(listView)}");
    }

    private static string GetDeleteDiagnosticVirtualizationMode(ListView? listView) =>
        listView is null ? "none" : VirtualizingPanel.GetVirtualizationMode(listView).ToString();

    private static bool GetDeleteDiagnosticVirtualizingWhenGrouping(ListView? listView) =>
        listView is not null && VirtualizingPanel.GetIsVirtualizingWhenGrouping(listView);

    private static string EscapeDeleteDiagnosticValue(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
}
