using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Controls;
using System.Windows.Data;

namespace FileKakari;

public sealed class FileListState : INotifyPropertyChanged
{
    private bool _isLoading;
    private string _currentPath = "";
    private double _scrollOffset;
    private IReadOnlyList<string> _selectedPaths = [];
    private DateTimeOffset? _lastLoadedAt;
    private DateTimeOffset? _lastExternalChangeAt;
    private string? _loadedPath;
    private string? _loadedStateId;
    private string _statusText = "";
    private string? _statusMessagePrefix;
    private string _displaySortColumn = "";
    private bool _displaySortAscending;
    private bool _displaySortFoldersFirst;
    private string _displayFilterText = "";
    private long _loadGeneration;
    private long _failedLoadGeneration;
    private string? _loadStateId;
    private string? _loadPath;

    private FileListGroupCache _groupCache = new();
    // At most one inactive tab, capped by item count; no retained WPF views.
    private (string StateId, string Path, FileListGroupCache Cache)? _previousGroupCache;

    public SimilarNameGroupIndex? SimilarNameIndex => _groupCache.SimilarNameIndex;
    public AnchorScrollState? PendingAnchorScrollState { get; set; }
    public bool IsPublishingItems { get; set; }
    public long LoadGeneration => _loadGeneration;
    internal System.Diagnostics.Stopwatch? SubTabTimer { get; set; }
    public OperationSuppression ViewStateSyncSuppression { get; } = new();
    public bool HasPublicationInteraction { get; internal set; }

    public bool CanCaptureViewState(string stateId, string path) =>
        (!ViewStateSyncSuppression.IsActive && IsLoadedFor(stateId, path))
        || (IsPublishingItems && HasPublicationInteraction
            && string.Equals(LoadedStateId, stateId, StringComparison.Ordinal)
            && string.Equals(LoadedPath, path, StringComparison.OrdinalIgnoreCase));
    public DeleteScrollRestoreState? PendingDeleteScrollRestoreState { get; private set; }

    public void BeginDeleteScrollRestore(DeleteScrollRestoreState restoreState)
    {
        PendingDeleteScrollRestoreState = restoreState;
    }

    public void CompleteDeleteScrollRestore(long flowId)
    {
        if (PendingDeleteScrollRestoreState?.FlowId == flowId)
        {
            PendingDeleteScrollRestoreState = null;
        }
    }

    public FileListState()
    {
        Items.CollectionChanged += (_, _) => InvalidateSimilarNameIndex();
        ItemsView = CollectionViewSource.GetDefaultView(Items);
    }

    public void InvalidateSimilarNameIndex()
    {
        _groupCache.Clear();
    }

    public SimilarNameGroupIndex EnsureSimilarNameIndex()
    {
        return _groupCache.EnsureSimilarNames(Items);
    }

    public void RebuildSimilarNameIndex()
    {
        InvalidateSimilarNameIndex();
        EnsureSimilarNameIndex();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string DisplaySortColumn => _displaySortColumn;
    public bool DisplaySortAscending => _displaySortAscending;
    public bool DisplaySortFoldersFirst => _displaySortFoldersFirst;
    public string DisplayFilterText => _displayFilterText;

    public BulkObservableCollection<FileEntry> Items { get; } = [];

    public ICollectionView ItemsView { get; }

    public IReadOnlyList<string> SelectedPaths
    {
        get => _selectedPaths;
        set
        {
            _selectedPaths = value;
            OnPropertyChanged(nameof(SelectedPaths));
        }
    }

    public double ScrollOffset
    {
        get => _scrollOffset;
        set
        {
            if (Math.Abs(_scrollOffset - value) < 0.1)
            {
                return;
            }

            _scrollOffset = value;
            OnPropertyChanged(nameof(ScrollOffset));
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (_isLoading == value)
            {
                return;
            }

            _isLoading = value;
            OnPropertyChanged(nameof(IsLoading));
        }
    }

    public string CurrentPath
    {
        get => _currentPath;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "" : value;
            if (string.Equals(_currentPath, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _currentPath = normalized;
            OnPropertyChanged(nameof(CurrentPath));
        }
    }

    public DateTimeOffset? LastLoadedAt
    {
        get => _lastLoadedAt;
        set
        {
            if (_lastLoadedAt == value)
            {
                return;
            }

            _lastLoadedAt = value;
            OnPropertyChanged(nameof(LastLoadedAt));
        }
    }

    public string? LoadedPath
    {
        get => _loadedPath;
        private set
        {
            if (string.Equals(_loadedPath, value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _loadedPath = value;
            OnPropertyChanged(nameof(LoadedPath));
        }
    }

    public string? LoadedStateId
    {
        get => _loadedStateId;
        private set
        {
            if (string.Equals(_loadedStateId, value, StringComparison.Ordinal))
            {
                return;
            }

            _loadedStateId = value;
            OnPropertyChanged(nameof(LoadedStateId));
        }
    }

    public DateTimeOffset? LastExternalChangeAt
    {
        get => _lastExternalChangeAt;
        set
        {
            if (_lastExternalChangeAt == value)
            {
                return;
            }

            _lastExternalChangeAt = value;
            OnPropertyChanged(nameof(LastExternalChangeAt));
        }
    }

    internal long StatusVersion { get; private set; }

    public string StatusText
    {
        get => _statusText;
        set => SetStatus(text: value);
    }

    internal long SetStatus(string text)
    {
        // Equal placeholders ("...") can represent different pending selections.
        var version = ++StatusVersion;
        var normalized = text ?? "";
        if (!string.Equals(_statusText, normalized, StringComparison.Ordinal))
        {
            _statusText = normalized;
            OnPropertyChanged(nameof(StatusText));
        }
        return version;
    }

    public FileEntry? SelectionAnchorEntry { get; set; }

    public string? StatusMessagePrefix
    {
        get => _statusMessagePrefix;
        set
        {
            if (string.Equals(_statusMessagePrefix, value, StringComparison.Ordinal))
            {
                return;
            }

            _statusMessagePrefix = value;
            OnPropertyChanged(nameof(StatusMessagePrefix));
        }
    }

    public bool IsLoadedFor(string stateId, string path)
    {
        return LastLoadedAt is not null
            && string.Equals(LoadedStateId, stateId, StringComparison.Ordinal)
            && string.Equals(LoadedPath, path, StringComparison.OrdinalIgnoreCase);
    }

    public long BeginLoad(string stateId, string path)
    {
        IsPublishingItems = false;
        HasPublicationInteraction = false;
        PendingAnchorScrollState = null;
        SelectionAnchorEntry = null;
        SubTabTimer = null;
        StatusVersion++;
        if (!string.Equals(LoadedStateId, stateId, StringComparison.Ordinal)
            || !string.Equals(LoadedPath, path, StringComparison.OrdinalIgnoreCase))
            StatusMessagePrefix = null;
        _loadGeneration++;
        _loadStateId = stateId;
        _loadPath = path;
        return _loadGeneration;
    }

    public bool IsLoadCurrent(long generation, string stateId, string path)
    {
        return generation == _loadGeneration
            && string.Equals(_loadStateId, stateId, StringComparison.Ordinal)
            && string.Equals(_loadPath, path, StringComparison.OrdinalIgnoreCase);
    }

    public bool HasCurrentLoadFailure(string stateId, string path) =>
        _failedLoadGeneration == _loadGeneration && IsLoadCurrent(_loadGeneration, stateId, path);

    private bool _isPathMissing;

    public bool IsPathMissing
    {
        get => _isPathMissing;
        set
        {
            if (_isPathMissing == value)
            {
                return;
            }

            _isPathMissing = value;
            OnPropertyChanged(nameof(IsPathMissing));
        }
    }

    public void ClearItemsAfterLoadFailure(string path, bool isPathMissing = true)
    {
        Items.Clear();
        ItemsView.Refresh();
        CurrentPath = path;
        IsPathMissing = isPathMissing;
        LastLoadedAt = null;
        LoadedPath = null;
        LoadedStateId = null;
        LastExternalChangeAt = null;
        SelectedPaths = [];
        SelectionAnchorEntry = null;
        ScrollOffset = 0;
        _failedLoadGeneration = _loadGeneration;
    }

    public void ReplaceItems(string path, IReadOnlyList<FileEntry> items, DateTimeOffset? loadedAt = null, string? loadedStateId = null,
        bool reuseGroupCache = false, FileListGroupCache? preparedGroups = null)
    {
        var previous = _previousGroupCache;
        var switchingTab = !string.IsNullOrEmpty(loadedStateId)
            && !string.IsNullOrEmpty(LoadedStateId)
            && !string.Equals(loadedStateId, LoadedStateId, StringComparison.Ordinal);
        if (switchingTab)
        {
            _previousGroupCache = Items.Count <= 20_000
                ? (LoadedStateId!, LoadedPath ?? CurrentPath, _groupCache) : null;
        }
        SelectionAnchorEntry = null;
        // ReplaceAll invalidates the active cache through CollectionChanged.
        // Detach it first so the inactive tab's preparation remains reusable.
        _groupCache = new FileListGroupCache();
        Items.ReplaceAll(items);
        if (preparedGroups is not null)
        {
            // EnsureSimilarNames/EnsureRepresentatives validate the entries and
            // current sort settings before using this worker-produced cache.
            _groupCache = preparedGroups;
        }
        else if (switchingTab && reuseGroupCache && previous is { } saved
            && string.Equals(saved.StateId, loadedStateId, StringComparison.Ordinal)
            && string.Equals(saved.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            _groupCache = saved.Cache;
            _groupCache.ValidateForReuse(Items);
        }
        CurrentPath = path;
        IsPathMissing = false;
        LastLoadedAt = loadedAt ?? DateTimeOffset.UtcNow;
        LoadedPath = path;
        LoadedStateId = loadedStateId;
    }

    public void BeginStagedItems(string path, string stateId)
    {
        SelectionAnchorEntry = null;
        InvalidateSimilarNameIndex();
        LastLoadedAt = null;
        CurrentPath = path;
        IsPathMissing = false;
        LoadedPath = path;
        LoadedStateId = stateId;
        Items.Clear();
    }

    public void AppendStagedItem(FileEntry item)
    {
        InvalidateSimilarNameIndex();
        Items.Add(item);
    }

    public bool RemoveItem(FileEntry item)
    {
        if (!Items.Remove(item))
        {
            return false;
        }

        InvalidateSimilarNameIndex();
        return true;
    }

    public void MarkExternalChange(DateTimeOffset? changedAt = null)
    {
        LastExternalChangeAt = changedAt ?? DateTimeOffset.UtcNow;
    }

    public void ApplySort(WorkspaceTabState state, bool sortFoldersFirst, Dictionary<string, int>? currentOrder = null)
    {
        ApplySort(state.SortColumn, state.SortAscending, sortFoldersFirst, currentOrder, state.GroupMode);
    }

    public void RecordMaterializedSort(string column, bool ascending, bool foldersFirst)
    {
        _displaySortColumn = column;
        _displaySortAscending = ascending;
        _displaySortFoldersFirst = foldersFirst;
        InvalidateSimilarNameIndex();
    }

    public void ApplySort(string sortColumn, bool sortAscending, bool sortFoldersFirst, Dictionary<string, int>? currentOrder = null, GroupMode groupMode = GroupMode.None)
    {
        _displaySortColumn = sortColumn;
        _displaySortAscending = sortAscending;
        _displaySortFoldersFirst = sortFoldersFirst;
        if (ItemsView is ListCollectionView listView)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            GroupRepresentativeIndex? repIndex = groupMode != GroupMode.None ? _groupCache.EnsureRepresentatives(Items, groupMode, sortColumn, sortAscending, sortFoldersFirst) : null;
            SimilarNameGroupIndex? groupIndex = groupMode == GroupMode.SimilarName ? SimilarNameIndex : null;
            if (groupMode == GroupMode.None) _groupCache.Clear();
            PerfLog.WriteTiming($"pane-sort-stage stage=group-preparation mode={groupMode} count={Items.Count} cacheHit={_groupCache.LastRepresentativeCacheHit} elapsedMs={timer.Elapsed.TotalMilliseconds:F2}");
            timer.Restart();
            // With a representative per group, equal titles are contiguous. Let WPF
            // continue at the current group instead of searching from the first one.
            listView.IsDataInGroupOrder = repIndex is not null
                && listView.GroupDescriptions.Count == 1
                && listView.GroupDescriptions[0] is FileEntryGroupDescription group
                && group.Mode == groupMode && ReferenceEquals(group.GroupIndex, groupIndex);
            listView.CustomSort = new FileEntryComparer(sortColumn, sortAscending, sortFoldersFirst, currentOrder, groupMode, groupIndex, repIndex);
            PerfLog.WriteTiming($"pane-sort-stage stage=view-sort-assignment mode={groupMode} count={Items.Count} elapsedMs={timer.Elapsed.TotalMilliseconds:F2} refreshMayBeDeferred=true");
        }
        else
        {
            ItemsView.SortDescriptions.Clear();
            ItemsView.SortDescriptions.Add(new SortDescription(
                FileListSortHelper.GetSortPropertyName(sortColumn),
                sortAscending ? ListSortDirection.Ascending : ListSortDirection.Descending));
        }
    }

    public void ClearSort()
    {
        _groupCache.Clear();
        _displaySortColumn = "";
        _displaySortAscending = true;
        if (ItemsView is ListCollectionView listView)
        {
            listView.IsDataInGroupOrder = false;
            listView.CustomSort = null;
        }
        else
        {
            ItemsView.SortDescriptions.Clear();
        }
    }

    public void SetDisplayFilterText(string filterText)
    {
        _displayFilterText = filterText ?? "";
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed record PathBreadcrumbSegment(string Text, string TargetPath, bool IsCurrent);

public class FolderPane : INotifyPropertyChanged
{
    private bool _isActive;
    private int _activeTabIndex;

    private SubTabPlacement _subTabPlacement = SubTabPlacement.Top;
    public SubTabPlacement SubTabPlacement
    {
        get => _subTabPlacement;
        set
        {
            var normalized = AppSettings.NormalizeSubTabPlacement(value);
            if (_subTabPlacement == normalized) return;
            _subTabPlacement = normalized;
            OnPropertyChanged(nameof(SubTabPlacement));
            OnPropertyChanged(nameof(SubTabWpfOrientation));
            OnPropertyChanged(nameof(SubTabDragOrientation));
            OnPropertyChanged(nameof(SubTabIsVertical));
            OnPropertyChanged(nameof(SubTabHorizontalScrollBarVisibility));
            OnPropertyChanged(nameof(SubTabVerticalScrollBarVisibility));
            UpdateSubTabOverflowState(false, false);
        }
    }

    public Orientation SubTabWpfOrientation => AppSettings.IsVerticalSubTabPlacement(SubTabPlacement) ? Orientation.Vertical : Orientation.Horizontal;
    public MainWindow.TabStripOrientation SubTabDragOrientation => AppSettings.IsVerticalSubTabPlacement(SubTabPlacement) ? MainWindow.TabStripOrientation.Vertical : MainWindow.TabStripOrientation.Horizontal;
    public bool SubTabIsVertical => AppSettings.IsVerticalSubTabPlacement(SubTabPlacement);
    public ScrollBarVisibility SubTabHorizontalScrollBarVisibility => SubTabIsVertical ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden;
    public ScrollBarVisibility SubTabVerticalScrollBarVisibility => SubTabIsVertical ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled;

    private bool _canScrollSubTabsBackward;
    public bool CanScrollSubTabsBackward
    {
        get => _canScrollSubTabsBackward;
        private set
        {
            if (_canScrollSubTabsBackward == value) return;
            _canScrollSubTabsBackward = value;
            OnPropertyChanged(nameof(CanScrollSubTabsBackward));
        }
    }

    private bool _canScrollSubTabsForward;
    public bool CanScrollSubTabsForward
    {
        get => _canScrollSubTabsForward;
        private set
        {
            if (_canScrollSubTabsForward == value) return;
            _canScrollSubTabsForward = value;
            OnPropertyChanged(nameof(CanScrollSubTabsForward));
        }
    }

    private double? _subTabBarWidth;
    public double? SubTabBarWidth
    {
        get => _subTabBarWidth;
        set
        {
            var normalized = value.HasValue ? AppSettings.NormalizeSubTabBarWidth(value.Value) : (double?)null;
            if (Nullable.Equals(_subTabBarWidth, normalized)) return;
            _subTabBarWidth = normalized;
            OnPropertyChanged(nameof(SubTabBarWidth));
            OnPropertyChanged(nameof(EffectiveSubTabBarWidth));
        }
    }

    public double EffectiveSubTabBarWidth => AppSettings.NormalizeSubTabBarWidth(_subTabBarWidth ?? AppSettings.BuiltInDefaultSubTabBarWidth);

    public void UpdateSubTabOverflowState(bool canScrollBackward, bool canScrollForward)
    {
        CanScrollSubTabsBackward = canScrollBackward;
        CanScrollSubTabsForward = canScrollForward;
    }

    public FolderPane(string paneId, ObservableCollection<FolderTab> tabs, string? rootPath = null, SubTabPlacement placement = SubTabPlacement.Top, double? subTabBarWidth = null)
    {
        PaneId = string.IsNullOrWhiteSpace(paneId) ? "primary" : paneId;
        DisplayName = PaneId;
        RootPath = string.IsNullOrWhiteSpace(rootPath) ? "" : rootPath;
        Tabs = tabs;
        SubTabPlacement = placement;
        SubTabBarWidth = subTabBarWidth;
        SyncFileListPath();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string PaneId { get; }

    public string Id => PaneId;

    public string DisplayName { get; }

    public string RootPath { get; private set; }

    public ObservableCollection<FolderTab> Tabs { get; }

    public FileListState FileList { get; } = new();
    internal PaneFilterDelay FilterDelay { get; } = new();

    public ObservableCollection<PathBreadcrumbSegment> BreadcrumbSegments { get; } = [];

    public BulkObservableCollection<FileEntry> Items => FileList.Items;

    public ICollectionView ItemsView => FileList.ItemsView;

    public FileEntry? SelectionAnchorEntry
    {
        get => FileList.SelectionAnchorEntry;
        set => FileList.SelectionAnchorEntry = value;
    }

    public IReadOnlyList<string> SelectedPaths
    {
        get => FileList.SelectedPaths;
        set => FileList.SelectedPaths = value;
    }

    public double ScrollOffset
    {
        get => FileList.ScrollOffset;
        set => FileList.ScrollOffset = value;
    }

    private string? _selectedTabId;
    public string? SelectedTabId
    {
        get => _selectedTabId ?? ActiveTab?.Id;
        set
        {
            if (string.Equals(_selectedTabId, value, StringComparison.Ordinal))
            {
                return;
            }

            _selectedTabId = value;
            if (value is not null)
            {
                var targetIndex = -1;
                for (int i = 0; i < Tabs.Count; i++)
                {
                    if (Tabs[i].Id == value)
                    {
                        targetIndex = i;
                        break;
                    }
                }
                if (targetIndex >= 0)
                {
                    ActiveTabIndex = targetIndex;
                }
            }
            OnPropertyChanged(nameof(SelectedTabId));
            OnPropertyChanged(nameof(ActiveTab));
            OnPropertyChanged(nameof(ActiveTabState));
        }
    }

    public int ActiveTabIndex
    {
        get => _activeTabIndex;
        set
        {
            var normalized = Math.Max(0, value);
            if (_activeTabIndex == normalized)
            {
                return;
            }

            _activeTabIndex = normalized;
            _selectedTabId = ActiveTab?.Id;
            SyncFileListPath();
            OnPropertyChanged(nameof(ActiveTabIndex));
            OnPropertyChanged(nameof(SelectedTabIndex));
            OnPropertyChanged(nameof(SelectedTabId));
            OnPropertyChanged(nameof(ActiveTab));
            OnPropertyChanged(nameof(ActiveTabState));
            OnPropertyChanged(nameof(CurrentPath));
            OnPropertyChanged(nameof(CanGoBack));
            OnPropertyChanged(nameof(CanGoForward));
            OnPropertyChanged(nameof(CanGoUp));
            OnPropertyChanged(nameof(CurrentPathSummary));
        }
    }

    public int SelectedTabIndex
    {
        get => ActiveTabIndex;
        set => ActiveTabIndex = value;
    }

    public string Appearance { get; set; } = "";

    public bool IsMinimal { get; set; }

    public bool IsFixed { get; set; }

    public WorkspaceTabState? ActiveTabState =>
        Tabs.Count == 0
            ? null
            : Tabs[Math.Clamp(ActiveTabIndex, 0, Tabs.Count - 1)].State;

    public FolderTab? ActiveTab =>
        Tabs.Count == 0
            ? null
            : Tabs[Math.Clamp(ActiveTabIndex, 0, Tabs.Count - 1)];

    public string CurrentPath => ActiveTabState?.CurrentPath ?? FileList.CurrentPath;

    public bool CanGoBack => ActiveTab?.Navigation.CanGoBack ?? false;

    public bool CanGoForward => ActiveTab?.Navigation.CanGoForward ?? false;

    public bool CanGoUp => ActiveTab?.Navigation.CanGoUp ?? false;

    public DateTimeOffset? LastLoadedAt => FileList.LastLoadedAt;

    public DateTimeOffset? LastExternalChangeAt => FileList.LastExternalChangeAt;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
            {
                return;
            }

            _isActive = value;
            OnPropertyChanged(nameof(IsActive));
        }
    }

    public bool IsLoading
    {
        get => FileList.IsLoading;
        set => FileList.IsLoading = value;
    }

    public bool IsActiveStateLoaded =>
        ActiveTabState is { } state
        && !state.HasPendingExternalChange
        && FileList.IsLoadedFor(state.Id, state.CurrentPath);

    public string CurrentPathSummary
    {
        get
        {
            if (Tabs.Count == 0)
            {
                return "";
            }

            var index = Math.Clamp(SelectedTabIndex, 0, Tabs.Count - 1);
            var path = Tabs[index].Navigation.CurrentPath;
            if (SpecialLocationService.IsSpecialUri(path))
            {
                return AppStrings.Get("LocationThisPc");
            }

            var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrWhiteSpace(name) ? path : name;
        }
    }

    public WorkspaceDefinition? Workspace { get; private set; }

    public void SetWorkspace(WorkspaceDefinition? workspace)
    {
        Workspace = workspace;
        if (workspace?.RootPath is { Length: > 0 } rootPath)
        {
            RootPath = rootPath;
        }
    }

    private static string GetBaseHeader(FolderTab tab)
    {
        if (SpecialLocationService.IsSpecialUri(tab.Navigation.CurrentPath))
        {
            return AppStrings.Get("LocationThisPc");
        }

        var path = tab.Navigation.CurrentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? tab.Navigation.CurrentPath : name;
    }

    private static System.Collections.Generic.List<string> GetParentSegments(string path)
    {
        var segments = new System.Collections.Generic.List<string>();
        var current = path;
        while (!string.IsNullOrEmpty(current))
        {
            var name = Path.GetFileName(current);
            if (string.IsNullOrEmpty(name))
            {
                name = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.IsNullOrEmpty(name))
                {
                    break;
                }
                segments.Add(name);
                break;
            }
            segments.Add(name);
            current = Path.GetDirectoryName(current);
        }
        return segments;
    }

    public void ResolveTabHeaders()
    {
        if (Tabs.Count == 0) return;

        var baseToTabs = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<FolderTab>>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var tab in Tabs)
        {
            tab.SetHeaderOverride(null);
            var baseName = GetBaseHeader(tab);
            if (!baseToTabs.TryGetValue(baseName, out var list))
            {
                list = new System.Collections.Generic.List<FolderTab>();
                baseToTabs[baseName] = list;
            }
            list.Add(tab);
        }

        foreach (var kvp in baseToTabs)
        {
            var baseName = kvp.Key;
            var tabList = kvp.Value;

            if (tabList.Count > 1)
            {
                var tabSegments = new System.Collections.Generic.Dictionary<FolderTab, System.Collections.Generic.List<string>>();
                var segmentCounts = new System.Collections.Generic.Dictionary<FolderTab, int>();

                foreach (var tab in tabList)
                {
                    var path = tab.Navigation.CurrentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var parentPath = Path.GetDirectoryName(path);
                    tabSegments[tab] = GetParentSegments(parentPath ?? "");
                    segmentCounts[tab] = 1;
                }

                bool hasDuplicates = true;
                int maxIterations = 20;
                int iteration = 0;

                while (hasDuplicates && iteration < maxIterations)
                {
                    iteration++;
                    hasDuplicates = false;

                    var displayNames = new System.Collections.Generic.Dictionary<FolderTab, string>();
                    var nameToTabs = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<FolderTab>>(System.StringComparer.OrdinalIgnoreCase);

                    foreach (var tab in tabList)
                    {
                        var segs = tabSegments[tab];
                        var count = segmentCounts[tab];
                        var taken = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Take(segs, System.Math.Min(count, segs.Count)));
                        taken.Reverse();
                        var suffix = string.Join("\\", taken);

                        string displayName = string.IsNullOrEmpty(suffix) ? baseName : $"{baseName} ({suffix})";
                        displayNames[tab] = displayName;

                        if (!nameToTabs.TryGetValue(displayName, out var list))
                        {
                            list = new System.Collections.Generic.List<FolderTab>();
                            nameToTabs[displayName] = list;
                        }
                        list.Add(tab);
                    }

                    foreach (var nameKvp in nameToTabs)
                    {
                        var list = nameKvp.Value;
                        if (list.Count > 1)
                        {
                            bool canIncreaseAny = false;
                            foreach (var tab in list)
                            {
                                var segs = tabSegments[tab];
                                if (segmentCounts[tab] < segs.Count)
                                {
                                    segmentCounts[tab]++;
                                    canIncreaseAny = true;
                                }
                            }
                            if (canIncreaseAny)
                            {
                                hasDuplicates = true;
                            }
                        }
                    }
                }

                // ドライブ名のみの優先短縮ルール判定
                bool canUseDriveOnly = true;
                System.Collections.Generic.List<string>? commonRest = null;

                foreach (var tab in tabList)
                {
                    var segs = tabSegments[tab];
                    var count = segmentCounts[tab];
                    var taken = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Take(segs, System.Math.Min(count, segs.Count)));
                    taken.Reverse();

                    if (taken.Count >= 2 && taken[0].EndsWith(':'))
                    {
                        var rest = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Skip(taken, 1));
                        if (commonRest == null)
                        {
                            commonRest = rest;
                        }
                        else
                        {
                            if (commonRest.Count != rest.Count || !System.Linq.Enumerable.SequenceEqual(commonRest, rest, System.StringComparer.OrdinalIgnoreCase))
                            {
                                canUseDriveOnly = false;
                                break;
                            }
                        }
                    }
                    else
                    {
                        canUseDriveOnly = false;
                        break;
                    }
                }

                if (canUseDriveOnly)
                {
                    foreach (var tab in tabList)
                    {
                        var segs = tabSegments[tab];
                        var count = segmentCounts[tab];
                        var taken = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Take(segs, System.Math.Min(count, segs.Count)));
                        taken.Reverse();
                        var driveOnly = taken[0];
                        tab.SetHeaderOverride($"{baseName} ({driveOnly})");
                    }
                }
                else
                {
                    foreach (var tab in tabList)
                    {
                        var segs = tabSegments[tab];
                        var count = segmentCounts[tab];
                        var taken = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Take(segs, System.Math.Min(count, segs.Count)));
                        taken.Reverse();
                        var suffix = string.Join("\\", taken);

                        if (string.IsNullOrEmpty(suffix))
                        {
                            tab.SetHeaderOverride(null);
                        }
                        else
                        {
                            tab.SetHeaderOverride($"{baseName} ({suffix})");
                        }
                    }
                }
            }
            else
            {
                tabList[0].SetHeaderOverride(null);
            }
        }
    }

    public void AddTab(FolderTab tab)
    {
        Tabs.Add(tab);
        SelectedTabId = tab.Id;
        ResolveTabHeaders();
    }

    public void RemoveTab(FolderTab tab, string fallbackPath)
    {
        var removedIndex = Tabs.IndexOf(tab);
        var selectedTabId = SelectedTabId;
        var wasSelected = string.Equals(selectedTabId, tab.Id, StringComparison.Ordinal);

        Tabs.Remove(tab);
        if (Tabs.Count == 0)
        {
            var fallbackTab = new FolderTab(fallbackPath);
            Tabs.Add(fallbackTab);
            SelectedTabId = fallbackTab.Id;
            ResolveTabHeaders();
            return;
        }

        if (wasSelected)
        {
            var fallbackIndex = Math.Clamp(removedIndex, 0, Tabs.Count - 1);
            _selectedTabId = null;
            SelectedTabId = Tabs[fallbackIndex].Id;
        }
        else if (!string.IsNullOrWhiteSpace(selectedTabId)
            && Tabs.Any(t => string.Equals(t.Id, selectedTabId, StringComparison.Ordinal)))
        {
            _selectedTabId = null;
            SelectedTabId = selectedTabId;
        }
        ResolveTabHeaders();
        RefreshDisplay();
    }

    public bool MoveTab(FolderTab tab, int targetIndex)
    {
        var oldIndex = Tabs.IndexOf(tab);
        if (oldIndex < 0 || Tabs.Count <= 1)
        {
            return false;
        }

        var newIndex = Math.Clamp(targetIndex, 0, Tabs.Count - 1);
        if (oldIndex == newIndex)
        {
            return false;
        }

        var selectedTabId = SelectedTabId;
        Tabs.Move(oldIndex, newIndex);
        if (!string.IsNullOrWhiteSpace(selectedTabId))
        {
            _selectedTabId = null;
            SelectedTabId = selectedTabId;
        }
        else
        {
            ActiveTabIndex = Math.Clamp(ActiveTabIndex, 0, Tabs.Count - 1);
        }

        ResolveTabHeaders();
        RefreshDisplay();
        return true;
    }

    public void ReplaceTabsFrom(IEnumerable<FolderTab> tabs)
    {
        Tabs.Clear();
        foreach (var tab in tabs)
        {
            Tabs.Add(tab);
        }
        ResolveTabHeaders();

        SyncFileListPath();
        OnPropertyChanged(nameof(CurrentPathSummary));
        OnPropertyChanged(nameof(ActiveTab));
        OnPropertyChanged(nameof(ActiveTabState));
        OnPropertyChanged(nameof(CurrentPath));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(CanGoUp));
    }

    public void RefreshDisplay()
    {
        SyncFileListPath();
        OnPropertyChanged(nameof(CurrentPathSummary));
        OnPropertyChanged(nameof(ActiveTab));
        OnPropertyChanged(nameof(ActiveTabState));
        OnPropertyChanged(nameof(CurrentPath));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(CanGoUp));
        OnPropertyChanged(nameof(LastLoadedAt));
        OnPropertyChanged(nameof(LastExternalChangeAt));
        OnPropertyChanged(nameof(FileList));
        OnPropertyChanged(nameof(Items));
    }

    private void SyncFileListPath()
    {
        FileList.CurrentPath = ActiveTabState?.CurrentPath ?? RootPath;
        FileList.IsPathMissing = ActiveTabState?.IsPathMissing ?? false;
        ReplaceBreadcrumbSegments(BreadcrumbSegments, FileList.CurrentPath);
    }

    public static void ReplaceBreadcrumbSegments(ObservableCollection<PathBreadcrumbSegment> target, string path)
    {
        target.Clear();
        foreach (var segment in CreateBreadcrumbSegments(path))
        {
            target.Add(segment);
        }
    }

    public static IReadOnlyList<PathBreadcrumbSegment> CreateBreadcrumbSegments(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        if (SpecialLocationService.IsSpecialUri(path))
        {
            return [new PathBreadcrumbSegment(AppStrings.Get("LocationThisPc"), SpecialLocationService.ThisPcUri, true)];
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root))
            {
                return [new PathBreadcrumbSegment(fullPath, fullPath, true)];
            }

            var normalizedRoot = EnsureDirectorySeparator(root);
            var result = new List<PathBreadcrumbSegment>
            {
                new(AppStrings.Get("LocationThisPc"), SpecialLocationService.ThisPcUri, false),
                new(FormatRoot(root), normalizedRoot, string.Equals(EnsureDirectorySeparator(fullPath), normalizedRoot, StringComparison.OrdinalIgnoreCase))
            };
            var relative = Path.GetRelativePath(normalizedRoot, fullPath);
            if (!string.IsNullOrWhiteSpace(relative) && relative != ".")
            {
                var current = normalizedRoot;
                foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, segment);
                    result.Add(new PathBreadcrumbSegment(
                        segment,
                        current,
                        string.Equals(Path.GetFullPath(current), fullPath, StringComparison.OrdinalIgnoreCase)));
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [new PathBreadcrumbSegment(path, path, true)];
        }
    }

    private static string FormatRoot(string root)
    {
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.IsNullOrWhiteSpace(trimmed) ? root : trimmed;
    }

    private static string EnsureDirectorySeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class WorkspacePaneGroup : FolderPane
{
    public WorkspacePaneGroup(string id, ObservableCollection<FolderTab> tabs, string? rootPath = null, SubTabPlacement placement = SubTabPlacement.Top, double? subTabBarWidth = null)
        : base(id, tabs, rootPath, placement, subTabBarWidth)
    {
    }
}
