using System.Collections.ObjectModel;
using System.IO;

namespace FileKakari;

internal sealed class TabOperationsService
{
    private const int ClosedTabCachedItemsLimit = 3000;

    private readonly Func<IEnumerable<FolderTab>> _allTabsProvider;
    private readonly Func<FileDisplayMode> _getDefaultViewMode;
    private readonly Func<string?, string> _normalizeSortColumn;

    public TabOperationsService(
        Func<IEnumerable<FolderTab>> allTabsProvider,
        Func<FileDisplayMode> getDefaultViewMode,
        Func<string?, string> normalizeSortColumn)
    {
        _allTabsProvider = allTabsProvider;
        _getDefaultViewMode = getDefaultViewMode;
        _normalizeSortColumn = normalizeSortColumn;
    }

    // Only explicit folder opens use this. Navigation, locked tabs and intentional
    // duplicates must not change the selected tab behind the user's back.
    internal static bool TrySelectExistingFolderTab(FolderPane pane, string? requestedPath)
    {
        var target = FolderKey(requestedPath);
        if (target is null) return false;

        bool Matches(FolderTab tab) =>
            string.Equals(target, FolderKey(tab.Navigation.CurrentPath), StringComparison.OrdinalIgnoreCase);

        // An intentional duplicate may already be active. Leave its view untouched.
        if (pane.ActiveTab is { } active && Matches(active)) return true;
        foreach (var tab in pane.Tabs)
        {
            if (ReferenceEquals(tab, pane.ActiveTab) || !Matches(tab)) continue;
            // The subtab bar binds to SelectedTabId and restores the existing view.
            pane.SelectedTabId = tab.Id;
            return true;
        }
        return false;
    }

    private static string? FolderKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (SpecialLocationService.IsSpecialUri(path)) return path;
        if (!Path.IsPathFullyQualified(path)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    internal static void ApplyDeletionToTabCaches(
        IEnumerable<FolderPane> panes, IReadOnlySet<FolderPane> displayedPanes,
        string folderPath, IReadOnlySet<string> deletedPaths)
    {
        var folder = FolderKey(folderPath);
        if (folder is null) return;
        bool Matches(string? path) => string.Equals(folder, FolderKey(path), StringComparison.OrdinalIgnoreCase);

        // Duplicated tabs can share a snapshot. Filter it once without changing its load time.
        var replacements = new Dictionary<IReadOnlyList<FileEntry>, IReadOnlyList<FileEntry>>(ReferenceEqualityComparer.Instance);
        foreach (var pane in panes)
        {
            foreach (var tab in pane.Tabs)
            {
                var state = tab.State;
                if (state.CachedItems is { } items && Matches(state.CachedPath))
                {
                    if (!replacements.TryGetValue(items, out var remaining))
                    {
                        remaining = items.Where(item => !deletedPaths.Contains(item.FullPath)).ToArray();
                        replacements.Add(items, remaining);
                    }
                    state.CachedItems = remaining;
                }

                if (state.SelectedPaths.Count > 0 && Matches(state.CurrentPath))
                    state.SelectedPaths = state.SelectedPaths.Where(path => !deletedPaths.Contains(path)).ToArray();
            }

            // A hidden workspace can otherwise reuse its old live list and skip cache restoration.
            if (!displayedPanes.Contains(pane) && Matches(pane.FileList.LoadedPath))
                pane.FileList.LastLoadedAt = null;
            if (pane.SelectionAnchorEntry is { } anchor && deletedPaths.Contains(anchor.FullPath))
                pane.SelectionAnchorEntry = null;
        }
    }

    public string ResolveNewTabPath(string? requestedPath, string activePath)
    {
        if (SpecialLocationService.IsSpecialUri(requestedPath ?? ""))
        {
            return requestedPath!;
        }

        if (Directory.Exists(requestedPath))
        {
            return requestedPath!;
        }

        if (!SpecialLocationService.IsSpecialUri(activePath) && Directory.Exists(activePath))
        {
            return activePath;
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    public FolderTab CreateNewTab(string path, FolderTab? sourceTab)
    {
        var tab = new FolderTab(path)
        {
            ViewMode = AppSettings.NormalizeDisplayMode(sourceTab?.State.ViewMode ?? _getDefaultViewMode())
        };
        CopyTabViewStateForDuplicate(tab, sourceTab);
        return tab;
    }

    public void CopyTabViewStateForDuplicate(FolderTab tab, FolderTab? sourceTab)
    {
        if (sourceTab is null
            || !string.Equals(sourceTab.Navigation.CurrentPath, tab.Navigation.CurrentPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        tab.State.FilterText = sourceTab.State.FilterText;
        tab.State.SortColumn = _normalizeSortColumn(sourceTab.State.SortColumn);
        tab.State.SortAscending = sourceTab.State.SortAscending;
        tab.State.ViewMode = AppSettings.NormalizeDisplayMode(sourceTab.State.ViewMode);
        tab.State.VerticalOffset = sourceTab.State.VerticalOffset;
        tab.State.SelectedPaths = sourceTab.State.SelectedPaths.ToList();
    }

    public TabCacheSeedResult SeedNewTabCache(
        FolderTab tab,
        FolderTab? preferredSource,
        FolderTab? activeTab,
        string? itemsOwnerStateId,
        IReadOnlyList<FileEntry> activeItems)
    {
        var path = tab.Navigation.CurrentPath;
        var source = preferredSource is not null
            && !ReferenceEquals(preferredSource, tab)
            && preferredSource.HasCachedItemsForCurrentPath
            && string.Equals(preferredSource.CachedPath, path, StringComparison.OrdinalIgnoreCase)
            ? preferredSource
            : _allTabsProvider().FirstOrDefault(candidate =>
                !ReferenceEquals(candidate, tab)
                && candidate.HasCachedItemsForCurrentPath
                && string.Equals(candidate.CachedPath, path, StringComparison.OrdinalIgnoreCase));

        if (source?.CachedItems is not null)
        {
            tab.StoreItems(path, source.CachedItems);
            return new TabCacheSeedResult(TabCacheSeedKind.Shared, source, source.CachedItems.Count);
        }

        if (activeTab is not null
            && string.Equals(path, activeTab.Navigation.CurrentPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(itemsOwnerStateId, activeTab.State.Id, StringComparison.Ordinal)
            && activeItems.Count > 0)
        {
            var items = activeItems.ToList();
            tab.StoreItems(path, items);
            return new TabCacheSeedResult(TabCacheSeedKind.Cloned, activeTab, items.Count);
        }

        return TabCacheSeedResult.None;
    }

    public ClosedTabState CaptureClosedTabState(FolderTab tab, int index, int maxCount)
    {
        IReadOnlyList<FileEntry>? cachedItems = tab.CachedItems;
        if (cachedItems is not null && cachedItems.Count > ClosedTabCachedItemsLimit)
        {
            cachedItems = null;
        }

        return new ClosedTabState(
            tab.State.Id,
            tab.Navigation.Clone(),
            tab.State.FilterText,
            _normalizeSortColumn(tab.State.SortColumn),
            tab.State.SortAscending,
            tab.State.GroupMode,
            AppSettings.NormalizeDisplayMode(tab.State.ViewMode),
            tab.State.VerticalOffset,
            tab.State.SelectedPaths.ToList(),
            tab.IsFolderLocked,
            tab.CachedPath,
            cachedItems,
            Math.Clamp(index, 0, maxCount));
    }

    public FolderTab RestoreClosedTabState(ClosedTabState state)
    {
        var tabState = new WorkspaceTabState(state.Navigation.CurrentPath, state.StateId, state.ViewMode)
        {
            FilterText = state.FilterText,
            SortColumn = _normalizeSortColumn(state.SortColumn),
            SortAscending = state.SortAscending,
            GroupMode = state.GroupMode,
            VerticalOffset = state.VerticalOffset,
            SelectedPaths = state.SelectedPaths.ToList()
        };
        var tab = new FolderTab(state.Navigation.CurrentPath, state: tabState);
        tab.Navigation.CopyFrom(state.Navigation);
        tab.SetFolderLocked(state.IsFolderLocked);

        if (state.CachedPath is not null
            && state.CachedItems is not null
            && (SpecialLocationService.IsSpecialUri(state.CachedPath) || Directory.Exists(state.CachedPath)))
        {
            tab.StoreItems(state.CachedPath, state.CachedItems);
        }

        return tab;
    }

    public int CalculateLockedGroupTargetIndex(IReadOnlyList<FolderTab> tabs, FolderTab tab)
    {
        return tabs.Count(candidate => !ReferenceEquals(candidate, tab) && candidate.IsFolderLocked);
    }

    public int CalculateReorderTargetIndex(IReadOnlyList<FolderTab> tabs, FolderTab draggedTab, FolderTab targetTab, bool insertAfterTarget)
    {
        var sourceIndex = -1;
        var targetIndex = -1;
        for (int i = 0; i < tabs.Count; i++)
        {
            if (ReferenceEquals(tabs[i], draggedTab)) sourceIndex = i;
            if (ReferenceEquals(tabs[i], targetTab)) targetIndex = i;
        }

        if (sourceIndex < 0 || targetIndex < 0 || ReferenceEquals(draggedTab, targetTab))
        {
            return -1;
        }

        if (insertAfterTarget)
        {
            targetIndex++;
        }

        if (sourceIndex < targetIndex)
        {
            targetIndex--;
        }

        targetIndex = Math.Clamp(targetIndex, 0, tabs.Count - 1);
        return sourceIndex == targetIndex ? -1 : targetIndex;
    }
}

internal sealed record ClosedTabState(
    string StateId,
    NavigationState Navigation,
    string FilterText,
    string SortColumn,
    bool SortAscending,
    GroupMode GroupMode,
    FileDisplayMode ViewMode,
    double VerticalOffset,
    IReadOnlyList<string> SelectedPaths,
    bool IsFolderLocked,
    string? CachedPath,
    IReadOnlyList<FileEntry>? CachedItems,
    int Index);

internal sealed record TabCacheSeedResult(TabCacheSeedKind Kind, FolderTab? SourceTab, int ItemCount)
{
    public static TabCacheSeedResult None { get; } = new(TabCacheSeedKind.None, null, 0);
}

internal enum TabCacheSeedKind
{
    None,
    Shared,
    Cloned
}
