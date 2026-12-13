using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Collections.Specialized;
using System.Windows.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;

namespace FileKakari;

public partial class MainWindow : Window
{
    private static readonly object CrashContextGate = new();
    private static string _crashContextSnapshot = "reason=not-initialized stateId= activeStateId= loadingStateId= selectedIndex=-1 tabCount=0";
    private const string TabDragFormat = "FileKakari.WorkspaceSession";
    private const string SubTabDragFormat = "FileKakari.FolderPaneSubTab";
    private const string FileDragFormat = "FileKakari.FileEntries";
    private const string BreadcrumbFolderDragFormat = "FileKakari.BreadcrumbFolder";
    private const string FileDropTargetTag = "FileDropTarget";
    private const double SubTabAutoScrollEdgeSize = 30;
    private const double SubTabAutoScrollStep = 12;
    private const double FileListDragAutoScrollEdgeSize = 30;
    private const double FileListDragAutoScrollStep = 12;
    private static readonly TimeSpan FileTabHoverDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan SubTabAutoScrollInterval = TimeSpan.FromMilliseconds(45);
    private static readonly TimeSpan FileListDragAutoScrollInterval = TimeSpan.FromMilliseconds(45);
    private static readonly TimeSpan WorkspaceLocalStateSaveDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WorkspaceRenameClickDelay = TimeSpan.FromMilliseconds(350);
    private readonly BulkObservableCollection<FileEntry> _items = [];
    private readonly LocalizationService _text = new();
    private readonly PerformanceLogger _performanceLogger = new();
    private int _workspaceRestoreGeneration;
    private int _workspaceSwitchRestoreDepth;
    private readonly HashSet<string> _activeWorkspaceRestoreKeys = new(StringComparer.Ordinal);
    private readonly DevListPerfOptions _devListPerfOptions = DevListPerfOptions.FromEnvironment();
    private readonly FileOperationService _fileOperationService = new();
    private readonly SettingsService _settingsService;
    private readonly SessionStateService _sessionStateService;
    private readonly UserCommandService _userCommandService;
    private readonly UserCommandExecutionService _userCommandExecutionService = new();
    private readonly Dictionary<string, FolderColumnWidthsState> _sessionFolderColumnWidths;
    private readonly Dictionary<string, double> _sessionColumnWidths;
    private readonly SpecialLocationService _specialLocationService = new();
    private readonly DriveAvailabilityService _driveAvailabilityService = new();
    private readonly FolderWatchService _folderWatchService = new();
    private readonly DeviceChangeService _deviceChangeService;
    private readonly RenameInteractionService _renameInteraction = new();
    private WorkspaceSession? _fileDragSourceSession;
    private RenameFocusService _renameFocus = null!;
    private readonly IShellContextMenuService _shellContextMenuService = new ShellContextMenuService();
    private readonly ListViewRestoreService _listViewRestore = new();
    private readonly StatusSummaryService _statusSummary;
    private StatusSummaryCoordinator _statusSummaryCoordinator = null!;
    private ViewModeApplier _viewModeApplier = null!;
    private BreadcrumbPathBarController _breadcrumbPathBar = null!;
    private ViewModeController _viewModeController = null!;
    private NavigationController _navigationController = null!;
    private TabOperationsService _tabOperations = null!;
    private TabContextMenuController _tabContextMenus = null!;
    private FolderWatchTabTracker _folderWatchTabTracker = null!;
    private FileListHitTestService _fileListHitTest = null!;
    private FileListInputController _fileListInput = null!;
    private ColumnLayoutService _columnLayout = null!;
    private SelectionInteractionController _selectionInteraction = null!;
    private ScrollBehaviorService _scrollBehavior = null!;
    private readonly FileService _fileService;
    private readonly UndoService _undoService;
    private readonly WorkspaceSessionFactory _workspaceSessionFactory;
    private FolderPaneController _folderPaneController = null!;
    private WorkspacePaneUiController _workspacePaneUiController = null!;
    private readonly WorkspaceController _workspaceController;
    private readonly ObservableCollection<WorkspaceSession> _workspaceSessions = [];
    private readonly ObservableCollection<MainTabItem> _mainTabs = [];
    // _primaryPaneTabs is the backing tabs collection for the compatibility _primaryPaneGroup (single pane mode).
    // In single pane mode, _workspaceTabSync populates it with the active tab of the current session.
    private readonly ObservableCollection<FolderTab> _primaryPaneTabs = [];
    private readonly ObservableCollection<FolderPane> _workspaceDisplayPanes = [];
    private readonly ObservableCollection<PathBreadcrumbSegment> _normalPaneBreadcrumbSegments = [];
    private readonly WorkspaceSessionFolderTabSync _workspaceTabSync;
    private readonly WorkspaceLocalStateCoordinator _workspaceLocalState;
    private readonly ObservableCollection<WorkspacePaneGroup> _workspacePaneGroups = [];
    // _primaryPaneGroup is a compatibility fallback FolderPane (WorkspacePaneGroup) for normal single-pane mode.
    private readonly WorkspacePaneGroup _primaryPaneGroup;
    private WorkspaceSession _activeWorkspaceSession = null!;
    private WorkspacePaneGroup _activeWorkspacePaneGroup;
    private readonly WorkspaceService _workspaceService = new();
    private readonly bool _autoPerfRun;
    private bool _autoPerfStarted;
    private int _scrollTraceCount;
    private int _collectionChangedCount;
    private int _collectionAddCount;
    private int _collectionResetCount;
    private int _collectionRemoveCount;
    private int _itemsViewRefreshCount;
    private int _sortApplyCount;
    private int _sortClearCount;
    private int _filterPredicateCount;
    private int _fileEntryPropertyChangedCount;
    private int _fileEntryIconPropertyChangedCount;
    private int _selectionUserVersion;
    private int _scrollUserVersion;
    private readonly Dictionary<string, int> _itemsViewRefreshReasons = [];
    private readonly Dictionary<string, int> _fileEntryPropertyChangedNames = [];
#if DEBUG
    private int _selectionChangedCount;
    private int _scrollChangedCount;
    private int _requestBringIntoViewCount;
    private int _findScrollViewerCount;
#endif
    private readonly PaneFilterDelay _normalFilterDelay = new();
    private bool _isAltNavigationModifierDown;
    private bool _isRestoringTabState;
    private bool _isSwitchingTabs;
    private bool _isSwitchingWorkspacePane;
    private bool _isSwitchingSubTabByKey;
    private bool _suppressSelectionStatusUpdates;
    private bool _itemsFilterEnabled;
    private bool _isMutatingItemsForLoad;
    private bool _isFileOperationInProgress;
    private readonly FileWatcherRefreshCoordinator _fileWatcherRefreshCoordinator = new();
    private bool _driveListRefreshPending;
    private bool _driveListRefreshRunning;
    private bool _isSyncingPaneFilter;
    private Point? _tabDragStartPoint;
    private WorkspaceSession? _draggedTab;
    private WorkspaceSession? _pendingWorkspaceRenameSession;
    private Point? _pendingWorkspaceRenamePoint;
    private int _workspaceRenameClickGeneration;
    private Point? _subTabDragStartPoint;
    private FolderPane? _draggedSubTabPane;
    private FolderTab? _draggedSubTab;
    private FolderPane? _workspaceSubTabClosePaneBeforeClick;
    private FolderTab? _workspaceSubTabCloseActiveTabBeforeClick;
    private Point? _breadcrumbDragStartPoint;
    private Point? _fileDragStartPoint;
    private FileEntry? _fileDragStartEntry;
    private FolderPane? _fileDragStartPane;
    private ListView? _fileDragStartListView;
    private Point? _rangeSelectionStartPoint;
    private bool _rangeSelectionStartAdditive;
    // 最後に追加・明示クリックした項目をアンカーとする (Selection Anchor)
    private FileEntry? _workspaceSelectionAnchorEntry;
    private Point? _workspacePendingRangeSelectionStartPoint;
    private FileEntry? _workspacePendingRangeSelectionClickEntry;
    private bool _workspacePendingRangeSelectionStartAdditive;
    private ListView? _workspacePendingRangeSelectionListView;
    private FolderPane? _workspacePendingRangeSelectionPane;
    private FolderPane? _workspaceRangeSelectionPane;
    private FolderPane? _lastInteractedWorkspaceDisplayPane;
    private ListViewRangeSelectionSession? _workspaceRangeSelectionSession;
    private WorkspaceRangeSelectionAdorner? _workspaceRangeSelectionAdorner;
    private AdornerLayer? _workspaceRangeSelectionAdornerLayer;
    private FileEntry? _pendingSingleSelectionClickEntry;
    private Point? _pendingSingleSelectionClickPoint;
    private FolderPane? _pendingSingleSelectionClickPane;
    private ListView? _pendingSingleSelectionClickListView;
    private FileEntry? _activeRenameEntry;
    private FolderPane? _activeRenamePane;
    private TextBox? _activeRenameTextBox;
    private bool _activeRenameTextBoxMouseDown;
    private ListViewItem? _fileDropTargetItem;
    private readonly DispatcherTimer _fileTabHoverTimer = new() { Interval = FileTabHoverDelay };
    private string? _fileTabHoverTargetSessionId;
    private int _fileTabHoverGeneration;
    private readonly DispatcherTimer _subTabHoverTimer = new() { Interval = FileTabHoverDelay };

    private FolderPane? _subTabHoverPane;
    private FolderTab? _subTabHoverTarget;
    private readonly DispatcherTimer _subTabAutoScrollTimer = new() { Interval = SubTabAutoScrollInterval };
    private FolderPane? _subTabAutoScrollPane;
    private ScrollViewer? _subTabAutoScrollViewer;
    private ListBox? _subTabAutoScrollListBox;
    private Point? _subTabAutoScrollPointerPosition;
    private SubTabAutoScrollDirection _subTabAutoScrollDirection;
    private SubTabAutoScrollDragKind _subTabAutoScrollDragKind;
    private readonly DispatcherTimer _fileListDragAutoScrollTimer = new() { Interval = FileListDragAutoScrollInterval };
    private FolderPane? _fileListDragAutoScrollPane;
    private ListView? _fileListDragAutoScrollListView;
    private ScrollViewer? _fileListDragAutoScrollViewer;
    private Point? _fileListDragAutoScrollPointerPosition;
    private FileListDragAutoScrollDirection _fileListDragAutoScrollDirection;
    private readonly DispatcherTimer _mainTabHoverTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private WorkspaceSession? _mainTabHoverTarget;
    private ClosedWorkspaceSessionState? _lastClosedWorkspaceSession;
    private ClosedSubTabState? _lastClosedSubTab;
    private LastClosedKind _lastClosedKind = LastClosedKind.None;
    private string? _itemsOwnerStateId;
    private bool _isFileDragInProgress;
    private readonly FileListLoadController _loadController = new();

    private bool _isLoading
    {
        get => _loadController.IsLoading;
        set => _loadController.IsLoading = value;
    }
    private string? _currentLoadPath
    {
        get => _loadController.CurrentLoadPath;
        set => _loadController.CurrentLoadPath = value;
    }
    private string? _loadingStateId
    {
        get => _loadController.LoadingStateId;
        set => _loadController.LoadingStateId = value;
    }
    private string? _activeStateId
    {
        get => _loadController.ActiveStateId;
        set => _loadController.ActiveStateId = value;
    }
    private int _loadGeneration
    {
        get => _loadController.LoadGeneration;
        set => _loadController.LoadGeneration = value;
    }
    private string? _lastLoadRequestPath
    {
        get => _loadController.LastLoadRequestPath;
        set => _loadController.LastLoadRequestPath = value;
    }
    private int _lastLoadRequestId
    {
        get => _loadController.LastLoadRequestId;
        set => _loadController.LastLoadRequestId = value;
    }
    private CancellationTokenSource? _loadCancellation
    {
        get => _loadController.LoadCancellation;
        set => _loadController.LoadCancellation = value;
    }
    private bool _firstBatchDisplayed => _loadController.FirstDisplayMilliseconds > 0;
    private long _totalBindMilliseconds => _loadController.TotalBindMilliseconds;
    private long _maxBindMilliseconds => _loadController.MaxBindMilliseconds;
    private long _firstDisplayMilliseconds => _loadController.FirstDisplayMilliseconds;
    private int _bindBatchCount => _loadController.BindBatchCount;
    private int _addRangeCallCount => _loadController.AddRangeCallCount;
    private int _addRangeItemCount => _loadController.AddRangeItemCount;
    private int _diagnosticLoadId => _loadController.DiagnosticLoadId;
    private PendingFileOperation? _pendingFileOperation;
    private uint _internalClipboardSequence;
    private bool _isPreviewWebViewKeyboardFocused;
    private Dictionary<string, GridViewColumn> _columnsById = [];

    private int _workspaceSwitchGeneration;
    private CancellationTokenSource? _workspaceSwitchCancellation;

    private void WriteWorkspaceSwitchLog(string eventName, int switchId, string requestedSessionId, string reason)
    {
        var selectedSessionId = GetSelectedWorkspaceSession()?.Id ?? "null";
        var activeSessionId = _activeWorkspaceSession?.Id ?? "null";
        var msg = $"event={eventName} switchId={switchId} requestedSessionId={requestedSessionId} selectedSessionId={selectedSessionId} activeSessionId={activeSessionId} reason={reason}";
        
        if (IsWorkspaceSwitchSummaryEvent(eventName))
        {
            _performanceLogger.Write(msg);
        }
        else
        {
            PerfLog.WriteVerbose(msg);
        }

        if (IsDiagLogEnabled)
        {
            WriteDiagLog(msg);
        }
    }

    private static bool IsWorkspaceSwitchSummaryEvent(string eventName)
    {
        return string.Equals(eventName, "workspace-switch-request", StringComparison.Ordinal)
            || string.Equals(eventName, "workspace-switch-apply", StringComparison.Ordinal)
            || string.Equals(eventName, "workspace-switch-discard", StringComparison.Ordinal);
    }

    public ICollectionView ItemsView { get; }

    public ObservableCollection<FolderPane> WorkspaceDisplayPanes => _workspaceDisplayPanes;

    public ObservableCollection<WorkspaceSession> WorkspaceSessions => _workspaceSessions;

    public ObservableCollection<MainTabItem> MainTabs => _mainTabs;

    public ObservableCollection<PathBreadcrumbSegment> NormalPaneBreadcrumbSegments => _normalPaneBreadcrumbSegments;

    public static string WorkspacePaneColumnNameText => AppStrings.Get("ColumnName");

    public static string WorkspacePaneColumnSizeText => AppStrings.Get("ColumnSize");

    public static string WorkspacePaneColumnModifiedText => AppStrings.Get("ColumnModified");

    private WorkspaceSession? ActiveSession => GetSelectedWorkspaceSession() ?? _activeWorkspaceSession;

    private FolderTab? ActiveTab => GetActiveNavigationContext().Tab;

    private NavigationState? ActiveNavigation => ActiveTab?.Navigation;

    private WorkspaceTabState? ActiveTabState => ActiveTab?.State;


    private static FolderTab? GetSessionActiveTab(WorkspaceSession? session)
    {
        if (session is null)
        {
            return null;
        }

        var primaryPane = session.PaneGroups.FirstOrDefault(p => string.Equals(p.Id, "primary", StringComparison.OrdinalIgnoreCase)) ?? session.PaneGroups.FirstOrDefault();
        return primaryPane?.ActiveTab ?? primaryPane?.Tabs.FirstOrDefault();
    }

    private IEnumerable<FolderTab> EnumerateAllFolderTabs()
    {
        foreach (var session in _workspaceSessions)
        {
            foreach (var pane in session.PaneGroups)
            {
                foreach (var tab in pane.Tabs)
                {
                    yield return tab;
                }
            }
        }
    }

    private void ClearLastClosedStates()
    {
        _lastClosedWorkspaceSession = null;
        _lastClosedSubTab = null;
        _lastClosedKind = LastClosedKind.None;
    }

    private static FolderTab GetSessionRepresentativeTab(WorkspaceSession session)
    {
        var primaryPane = session.PaneGroups.FirstOrDefault(p =>
                string.Equals(p.Id, "primary", StringComparison.OrdinalIgnoreCase))
            ?? session.PaneGroups.FirstOrDefault();

        return session.ActivePaneGroup?.ActiveTab
            ?? primaryPane?.ActiveTab
            ?? primaryPane?.Tabs.FirstOrDefault()
            ?? new FolderTab(
                session.RootPath,
                viewMode: AppSettings.NormalizeDisplayMode(session.Workspace?.RootViewMode ?? FileDisplayMode.Details));
    }

    public static string GetCrashContextSnapshot()
    {
        lock (CrashContextGate)
        {
            return _crashContextSnapshot;
        }
    }

    public MainWindow(IReadOnlyList<SessionTabState> startTabs, int selectedTabIndex, SettingsService settingsService, SessionStateService sessionStateService)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _sessionStateService = sessionStateService;
        CurrentSubTabPlacement = _settingsService.Settings.SubTabPlacement;
        ShellVirtualFileClipboard.CleanupStaleExtractions();
        _userCommandService = new UserCommandService();
        _userCommandService.Load();

        var loadedSession = _sessionStateService.Load();
        _sessionFolderColumnWidths = ColumnLayoutService.NormalizeFolderColumnWidths(loadedSession.FolderColumnWidths) ?? new(System.StringComparer.OrdinalIgnoreCase);
        _sessionColumnWidths = ColumnLayoutService.NormalizeColumnWidths(loadedSession.ColumnWidths) ?? new(System.StringComparer.OrdinalIgnoreCase);
        ApplySessionWindowState(loadedSession);

        _workspaceController = new WorkspaceController();
        _workspaceTabSync = new WorkspaceSessionFolderTabSync(_primaryPaneTabs);
        _workspaceLocalState = new WorkspaceLocalStateCoordinator(
            _workspaceTabSync,
            _performanceLogger,
            Dispatcher,
            WorkspaceLocalStateSaveDelay,
            () => _activeWorkspaceSession,
            () => TabsControl.SelectedIndex,
            SaveSessionStateAsync);
        _workspaceSessionFactory = new WorkspaceSessionFactory(NormalizeSortColumn, () => AppSettings.NormalizeSubTabPlacement(_settingsService.Settings.SubTabPlacement));
        _primaryPaneGroup = new WorkspacePaneGroup("primary", _primaryPaneTabs, placement: AppSettings.NormalizeSubTabPlacement(_settingsService.Settings.SubTabPlacement), subTabBarWidth: AppSettings.NormalizeSubTabBarWidth(_settingsService.Settings.DefaultSubTabBarWidth));
        _activeWorkspacePaneGroup = _primaryPaneGroup;
        _statusSummary = new StatusSummaryService(_text);
        _statusSummaryCoordinator = new StatusSummaryCoordinator(
            _statusSummary,
            _performanceLogger,
            SetNormalStatusText,
            ShowDisconnectedStatus,
            UpdateCrashContextSnapshot);
        var themeError = ThemeManager.Apply(this, _settingsService.Settings.Theme, _settingsService.Settings.CustomThemeName);
        if (themeError != null)
        {
            StatusText.Text = themeError;
        }
        _deviceChangeService = new DeviceChangeService(this);
        ApplyDevListPerfOptions();
        _viewModeApplier = new ViewModeApplier(
            ItemsList,
            DetailsGridView,
            this,
            () => _devListPerfOptions.DiagnosticRowStyleEnabled);
        _renameFocus = new RenameFocusService(ItemsList);
        ApplyFontSettings();
        ApplyLocalizedText();
        InitializePreviewPaneSizeFromSettings();
        InitializePreviewPaneVisibilityFromSettings();
        InitializeColumns();
        _columnLayout = new ColumnLayoutService(
            _settingsService.Settings,
            DetailsGridView,
            _columnsById,
            _sessionFolderColumnWidths,
            _sessionColumnWidths);
        _selectionInteraction = new SelectionInteractionController(
            ItemsList,
            RangeSelectionOverlay,
            RangeSelectionRectangle,
            () => _isLoading,
            ClearFileDragStart,
            UpdateSelectedItemStatus,
            () => CompletePreviewRangeSelection(GetNormalFolderPane()));
        _navigationController = new NavigationController(this);
        _breadcrumbPathBar = new BreadcrumbPathBarController(
            BreadcrumbPanel,
            BreadcrumbScroller,
            PathBox,
            _text,
            () => ActiveNavigation?.CurrentPath ?? "",
            NavigateFromBreadcrumbAsync,
            NavigateFromPathBoxAsync,
            FocusAndSelectTextBox,
            rawPath => SetNormalStatusText(_text.Format("PathNotFound", rawPath)),
            ConfigureBreadcrumbDragButton);
        _viewModeController = new ViewModeController(
            _settingsService,
            _text,
            _performanceLogger,
            () => ActiveTabState?.ViewMode ?? _settingsService.Settings.DisplayMode,
            mode =>
            {
                if (ActiveTabState is not { } state)
                {
                    return;
                }

                state.ViewMode = AppSettings.NormalizeDisplayMode(mode);
                _workspaceLocalState.MarkDirty("view-mode");
            },
            () => GetSelectedEntries().Select(entry => entry.FullPath).ToList(),
            GetCurrentVerticalOffset,
            SaveColumnWidths,
            () => ApplyDisplayMode(ActiveTab),
            ApplyColumnSettings,
            RestoreSelection,
            RestoreScrollOffsetAsync,
            () => _items.Count);
        _tabOperations = new TabOperationsService(
            EnumerateAllFolderTabs,
            () => _settingsService.Settings.DisplayMode,
            NormalizeSortColumn);
        _tabContextMenus = new TabContextMenuController(
            _text,
            _performanceLogger,
            GetSessionActiveTab,
            () => CreateNewMainWindowTabAsync(),
            (path, sourceTab) => CreateNewMainWindowTabAsync(path, sourceTab),
            RestoreLastClosedTabAsync,
            CloseSessionAsync,
            CloseOtherSessionsAsync,
            CloseSessionsToRightAsync,
            BeginWorkspaceRename,
            ToggleWorkspaceLock,
            OpenTabInExplorer,
            SaveWorkspaceMenuItem_Click,
            SaveWorkspaceAsMenuItem_Click,
            OpenWorkspaceJsonMenuItem_Click,
            OpenWorkspaceFolderMenuItem_Click,
            session => GetMainTabItem(session)?.IsWorkspace == true,
            () => _lastClosedKind != LastClosedKind.None,
            () => _displayedWorkspaceSessionIds.Count <= 1);
        _folderWatchTabTracker = new FolderWatchTabTracker(
            EnumerateAllFolderTabs,
            _folderWatchService,
            _performanceLogger);
        _fileListHitTest = new FileListHitTestService(
            ItemsList,
            GetCurrentDisplayMode,
            GetVisibleColumnsWidth);
        _fileListInput = new FileListInputController(this);
        _scrollBehavior = new ScrollBehaviorService(
            ItemsList,
            AutoScrollOverlay,
            AutoScrollMarker,
            () => _selectionInteraction.IsSelecting,
            () => _isLoading,
            FindItemsScrollViewer);
        _fileTabHoverTimer.Tick += FileTabHoverTimer_Tick;
        _subTabHoverTimer.Tick += SubTabHoverTimer_Tick;
        _subTabAutoScrollTimer.Tick += SubTabAutoScrollTimer_Tick;
        _fileListDragAutoScrollTimer.Tick += FileListDragAutoScrollTimer_Tick;
        _mainTabHoverTimer.Tick += MainTabHoverTimer_Tick;
        _items.CollectionChanged += Items_CollectionChanged;
        _folderWatchService.ChangeObserved += FolderWatchService_ChangeObserved;
        _folderWatchService.FileMetadataChanged += FolderWatchService_FileMetadataChanged;
        _folderWatchService.Changed += FolderWatchService_Changed;
        _folderWatchService.WatchError += FolderWatchService_WatchError;
        _folderWatchService.RecoveryFailed += FolderWatchService_RecoveryFailed;
        _deviceChangeService.DrivesChanged += DeviceChangeService_DrivesChanged;

        AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(Window_PreviewKeyDown), true);
        AddHandler(Keyboard.PreviewKeyUpEvent, new KeyEventHandler(Window_PreviewKeyUp), true);
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(Window_PreviewMouseDown), true);
        AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(Window_PreviewMouseMoveDuringRangeSelection), true);
        AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(Window_PreviewMouseUpDuringRangeSelection), true);
        AddHandler(DragDrop.QueryContinueDragEvent, new QueryContinueDragEventHandler(WorkspacePaneSubTabAutoScroll_QueryContinueDrag), true);
        Deactivated += MainWindow_Deactivated;
        ItemsList.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(GridViewColumnHeader_Click));
        ItemsList.AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(ItemsList_PreviewMouseWheelDuringRangeSelection), true);
        ItemsList.AddHandler(FrameworkElement.RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(ItemsList_RequestBringIntoView), true);
        ItemsList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(ItemsList_ScrollChanged), true);
        FileListScrollDiagnostics.Attach(ItemsList);
        ItemsList.LostMouseCapture += ItemsList_LostMouseCapture;
        RangeSelectionOverlay.LostMouseCapture += RangeSelectionOverlay_LostMouseCapture;
        _primaryPaneTabs.CollectionChanged += Tabs_CollectionChanged;
        _workspaceSessions.CollectionChanged += WorkspaceSessions_CollectionChanged;

        _fileService = new FileService(new FileSystemEnumerator(() => _settingsService.Settings));
        _folderPaneController = new FolderPaneController(
            _workspaceDisplayPanes,
            _fileService,
            _specialLocationService,
            _driveAvailabilityService,
            _statusSummary,
            _text,
            _performanceLogger,
            _devListPerfOptions,
            () => _settingsService.Settings.SortFoldersFirst,
            ShouldLoadExtraColumns,
            (pane, state) => FindSessionContainingPane(pane) is { } session
                && _workspaceSessions.Contains(session)
                && ReferenceEquals(pane.ActiveTabState, state),
            GetFolderPaneListView);
        _workspacePaneUiController = new WorkspacePaneUiController(
            _workspacePaneGroups,
            _folderPaneController,
            WorkspacePaneRail,
            WorkspaceSplitGrid,
            ItemsListHost);
        _undoService = new UndoService(_fileOperationService);
        var effectiveStartTabs = _devListPerfOptions.SessionRestoreEnabled
            ? startTabs
            : Array.Empty<SessionTabState>();
        _performanceLogger.Write($"session-restore enabled={_devListPerfOptions.SessionRestoreEnabled} requestedTabs={startTabs.Count} restoredTabs={effectiveStartTabs.Count}");

        var initialSessions = new List<WorkspaceSession>();
        foreach (var tabState in effectiveStartTabs)
        {
            if (CreateInitialSession(tabState) is { } session)
            {
                initialSessions.Add(session);
            }
        }

        if (initialSessions.Count == 0)
        {
            initialSessions.Add(CreateSinglePaneSession(
                new FolderTab(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), viewMode: _settingsService.Settings.DisplayMode)));
        }

        var initialActiveSession = initialSessions[Math.Clamp(selectedTabIndex, 0, initialSessions.Count - 1)];
        _activeWorkspaceSession = initialActiveSession;

        foreach (var s in initialSessions)
        {
            _workspaceSessions.Add(s);
        }

        SynchronizeDisplayedWorkspaceState("startup-init");
        UpdateActiveWorkspaceSessionUi(initialActiveSession);
        _workspaceTabSync.ApplyToDisplay(_activeWorkspaceSession);
        _primaryPaneGroup.SelectedTabIndex = Math.Clamp(_activeWorkspaceSession.SelectedTabIndex, 0, Math.Max(0, _primaryPaneTabs.Count - 1));
        _activeWorkspaceSession.ActivePaneGroup ??= _primaryPaneGroup;

        _autoPerfRun = string.Equals(Environment.GetEnvironmentVariable("FILEKAKARI_PERF_AUTORUN"), "1", StringComparison.Ordinal);
        ItemsView = CollectionViewSource.GetDefaultView(_items);
        DataContext = this;
        WorkspacePaneList.ItemsSource = _workspacePaneGroups;
        TabsControl.ItemsSource = _mainTabs;
        WorkspaceSessionsHost.ItemContainerGenerator.StatusChanged += (_, _) =>
        {
            if (WorkspaceSessionsHost.ItemContainerGenerator.Status == System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated)
            {
                SynchronizeWorkspaceSessionHostVisibility("containers-ready");
            }
        };
        SelectWorkspaceSession(_activeWorkspaceSession);
        ApplyDisplayMode();
        ApplyColumnSettings();
        if (ActiveTab is { } startupTab)
        {
            ApplyTabSort(startupTab);
        }
        UpdateCrashContextSnapshot("startup");
        var closingInProgress = false;
        var savesCompletedForClose = false;
        Closing += async (_, args) =>
        {
            if (savesCompletedForClose) return;
            args.Cancel = true;
            if (closingInProgress) return;
            closingInProgress = true;
            _isClosingForSave = true;
            IsEnabled = false;
            try
            {
                await (_workspaceSaveCompletion?.Task ?? Task.CompletedTask);
                RememberPreviewPaneSize();
                SyncPreviewPaneSizeToSettings(_settingsService.Settings);
                CancelPreviewLoad();
                ClearWebViewForShutdown();
                _previewHostProcessManager?.Dispose();
                _deviceChangeService.Dispose();

                _folderWatchService.Dispose();
                _scrollBehavior.StopAutoScroll();
                _statusSummaryCoordinator.Dispose();
                _workspaceLocalState.Stop();
                if (_activeWorkspaceSession is not null)
                {
                    if (_activeWorkspaceSession.IsWorkspace)
                    {
                        foreach (var pane in _activeWorkspaceSession.PaneGroups)
                        {
                            SaveWorkspacePaneColumnWidths(pane);
                        }
                    }
                    else
                    {
                        SaveColumnWidths();
                    }
                }
                await _workspaceService.PendingSaves;
                try { await _settingsService.SaveCurrentAsync(); }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, _text.Get("NamedSessionSaveTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                if (!await SaveSessionSnapshotAsync())
                    MessageBox.Show(this, _text.Format("NamedSessionSaveFailed", _sessionStateService.SessionPath),
                        _text.Get("NamedSessionSaveTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, _text.Get("NamedSessionSaveTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                savesCompletedForClose = true;
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
        };

        Loaded += async (_, _) =>
        {
            await RestoreWorkspaceTabAsync(_activeWorkspaceSession);
            if (IsPreviewPaneActuallyVisible)
            {
                RefreshPreviewForActiveSelection("window-activated");
            }

            UpdateNavigationButtons();
            LogMemoryMetrics("startup");
        };


    }

    internal double ResolveNewPaneDefaultSubTabBarWidth()
    {
        return AppSettings.NormalizeSubTabBarWidth(_settingsService.Settings.DefaultSubTabBarWidth);
    }

    private WorkspaceSession CreateSinglePaneSession(FolderTab tab)
    {
        return _workspaceController.CreateSinglePaneSession(
            tab,
            AppSettings.NormalizeSubTabPlacement(_settingsService.Settings.SubTabPlacement),
            ResolveNewPaneDefaultSubTabBarWidth());
    }

    private void ApplyFontSettings()
    {
        var settings = _settingsService.Settings;
        settings.EnsureDefaults();
        var fontFamily = new FontFamily(ResolveFontFamilyName(settings.FontFamily));
        var fontSize = settings.FontSize;

        ItemsList.FontFamily = fontFamily;
        ItemsList.FontSize = fontSize;
        PathBox.FontFamily = fontFamily;
        PathBox.FontSize = fontSize;
        FilterBox.FontFamily = fontFamily;
        FilterBox.FontSize = fontSize;
        NormalPanePathBox.FontFamily = fontFamily;
        NormalPanePathBox.FontSize = fontSize;
        NormalPaneFilterBox.FontFamily = fontFamily;
        NormalPaneFilterBox.FontSize = fontSize;
        StatusText.FontFamily = fontFamily;
        StatusText.FontSize = fontSize;

        ApplyDisplayMode();
    }

    private static string? _lastResolvedFontFamilyInput;
    private static string? _lastResolvedFontFamilyName;

    private static string ResolveFontFamilyName(string fontFamily)
    {
        var requested = string.IsNullOrWhiteSpace(fontFamily)
            ? AppSettings.DefaultFontFamily
            : fontFamily.Trim();
        if (string.Equals(_lastResolvedFontFamilyInput, requested, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(_lastResolvedFontFamilyName))
        {
            return _lastResolvedFontFamilyName;
        }

        var resolved = IsInstalledFontFamily(requested) ? requested : AppSettings.DefaultFontFamily;
        _lastResolvedFontFamilyInput = requested;
        _lastResolvedFontFamilyName = resolved;
        return resolved;
    }

    private static bool IsInstalledFontFamily(string fontFamily)
    {
        return Fonts.SystemFontFamilies.Any(family =>
            string.Equals(family.Source, fontFamily, StringComparison.OrdinalIgnoreCase)
            || family.FamilyNames.Values.Any(name => string.Equals(name, fontFamily, StringComparison.OrdinalIgnoreCase)));
    }



    private void UpdateCrashContextSnapshot(string reason)
    {
        var selectedStateId = ActiveTab?.State.Id ?? "";
        var snapshot = $"reason={reason} stateId={selectedStateId} activeStateId={_activeStateId ?? ""} loadingStateId={_loadingStateId ?? ""} selectedIndex={TabsControl.SelectedIndex} tabCount={_workspaceSessions.Count}";
        lock (CrashContextGate)
        {
            _crashContextSnapshot = snapshot;
        }
    }

    private void LogException(string source, Exception exception, WorkspaceTabState? state = null)
    {
        UpdateCrashContextSnapshot(source);
        var stackFirst = exception.StackTrace?
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()
            ?.Trim() ?? "";
        _performanceLogger.Write($"exception source={source} type={exception.GetType().FullName} message=\"{exception.Message}\" stackFirst=\"{stackFirst}\" stateId={state?.Id ?? ""} activeStateId={_activeStateId ?? ""} loadingStateId={_loadingStateId ?? ""} selectedIndex={TabsControl.SelectedIndex} tabCount={_workspaceSessions.Count}");
    }

    private bool TryBeginLoadForState(WorkspaceTabState targetState, string path)
    {
        UpdateCrashContextSnapshot("load-begin");
        return _loadController.TryBeginLoadForState(targetState, path, _performanceLogger.Write);
    }

    private bool IsLoadCurrentForState(int loadId, WorkspaceTabState targetState)
    {
        return _loadController.IsLoadCurrentForState(loadId, targetState);
    }

    private void CancelLoadForDifferentState(WorkspaceTabState targetState, string reason)
    {
        if (_loadController.CancelLoadForDifferentState(targetState, reason, _performanceLogger.Write))
        {
            LoadingProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelActiveLoadForWorkspaceSwitch(WorkspaceSession targetSession, string reason)
    {
        if (GetSessionActiveTab(targetSession)?.State is { } targetState)
        {
            CancelLoadForDifferentState(targetState, reason);
        }
    }

    private async Task LoadFolderAsync(
        string path,
        ListViewRestoreState? restoreState = null,
        FolderTab? targetTab = null,
        FileListRestorePolicy policy = FileListRestorePolicy.ExactRestore,
        IReadOnlyList<FileEntry>? refreshItems = null)
    {
        using var previewSuppression = SuppressPreviewForProgrammaticSelection("reload");
        var loadTab = targetTab ?? ActiveTab;
        if (loadTab is null)
        {
            _performanceLogger.Write($"load-skip reason=no-active-tab path=\"{path}\"");
            return;
        }

        var loadState = loadTab.State;
        var sameAsActiveLoad = _isLoading && string.Equals(path, _currentLoadPath, StringComparison.OrdinalIgnoreCase);
        var sameAsPreviousRequest = string.Equals(path, _lastLoadRequestPath, StringComparison.OrdinalIgnoreCase);
        _performanceLogger.Write($"load-request nextId={_loadGeneration + 1} stateId={loadState.Id} activeStateId={_activeStateId ?? ""} path=\"{path}\" isLoading={_isLoading} loadingStateId={_loadingStateId ?? ""} currentPath=\"{_currentLoadPath}\" sameAsActiveLoad={sameAsActiveLoad} previousId={_lastLoadRequestId} sameAsPreviousRequest={sameAsPreviousRequest} restoringTab={_isRestoringTabState} switchingTabs={_isSwitchingTabs}");
        _lastLoadRequestPath = path;
        _lastLoadRequestId = _loadGeneration + 1;

        if (SpecialLocationService.IsSpecialUri(path))
        {
            if (!TryBeginLoadForState(loadState, path))
            {
                return;
            }

            loadTab.ClearDisconnected();
            await LoadThisPcAsync(path, loadTab);
            return;
        }

        if (refreshItems is null)
        {
            var availability = await _driveAvailabilityService.CheckAsync(path);
            if (!availability.IsAvailable)
            {
                await ClearNormalFolderLoadFailureAsync(loadTab, path, "load-availability", null);
                MarkActiveLocationDisconnected(availability, "load");
                return;
            }

            if (!await _driveAvailabilityService.DirectoryExistsAsync(path))
            {
                await ClearNormalFolderLoadFailureAsync(loadTab, path, "load-directory-not-found", null);
                SetNormalStatusText(_text.Format("PathNotFound", path));
                return;
            }
        }

        if (!TryBeginLoadForState(loadState, path))
        {
            return;
        }

        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        var token = _loadCancellation.Token;
        var loadId = _loadController.IncrementLoadGeneration();
        var stopwatch = Stopwatch.StartNew();
        _loadController.ResetBatchStats(loadId);
        ResetUpdateDiagnostics(loadId);

        SetFolderColumnHeaders();
        ApplyColumnSettings(loadTab);
        _currentLoadPath = path;
        loadTab.Navigation.SetCurrentPath(path);
        loadState.CurrentPath = path;
        loadTab.ClearDisconnected();
        loadTab.RefreshHeader();
        _activeWorkspacePaneGroup.RefreshDisplay();
        UpdateFolderWatchForOpenTabs();
        UpdatePathDisplay(loadTab.Navigation.CurrentPath);
        LoadingProgress.Visibility = Visibility.Visible;
        _isLoading = true;
        CancelPendingRenameClick();
        _activeRenameEntry = null;
        _activeRenamePane = null;
        _scrollBehavior.StopAutoScroll();
        if (_selectionInteraction.IsSelecting)
        {
            _selectionInteraction.Cancel();
        }

        _statusSummaryCoordinator.StatusMessagePrefix = null;
        SetNormalStatusText(_text.Get("LoadingZero"));
        UpdateWindowTitle();
        MutateItemsForLoad(() => _items.Clear());
        _itemsOwnerStateId = loadState.Id;
        var sortColumn = _devListPerfOptions.SortEnabled ? loadState.SortColumn : "__none";
        var sortAscending = loadState.SortAscending;
        var sortFoldersFirst = _settingsService.Settings.SortFoldersFirst;
        var extraColumnsEnabled = ShouldLoadExtraColumns(sortColumn);
        var enumerateMilliseconds = 0L;
        ClearItemsSort();
        _performanceLogger.Write($"load-start id={loadId} stateId={loadState.Id} paneId={loadState.PaneId} path=\"{path}\" viewMode={loadState.ViewMode} sort={sortColumn}:{sortAscending} sortEnabled={_devListPerfOptions.SortEnabled} reusedSnapshot={refreshItems is not null} shellIcons={_devListPerfOptions.ShellIconsEnabled} statusAggregation={_devListPerfOptions.StatusAggregationEnabled} extraColumns={extraColumnsEnabled} initialBatch={AdaptiveBatchSizer.MinimumSize} maxBatch={AdaptiveBatchSizer.MaximumSize} targetUiMs={AdaptiveBatchSizer.TargetMilliseconds}");

        try
        {
            await Task.Run(async () =>
            {
                var batchSizer = new AdaptiveBatchSizer();
                var batchSize = batchSizer.NextSize;
                var batch = new List<FileEntry>(batchSize);
                var enumerateStopwatch = Stopwatch.StartNew();

                foreach (var entry in refreshItems ?? _fileService.Enumerate(
                    path,
                    sortColumn,
                    sortAscending,
                    sortFoldersFirst,
                    extraColumnsEnabled,
                    token))
                {
                    token.ThrowIfCancellationRequested();
                    enumerateMilliseconds = enumerateStopwatch.ElapsedMilliseconds;
                    batch.Add(entry);

                    if (batch.Count >= batchSize)
                    {
                        await AddBatchAsync(batch, token, loadId, loadState, stopwatch, batchSizer);
                        batchSize = batchSizer.NextSize;
                        batch = new List<FileEntry>(batchSize);
                    }
                }

                if (batch.Count > 0)
                {
                    await AddBatchAsync(batch, token, loadId, loadState, stopwatch, batchSizer);
                }

                enumerateMilliseconds = enumerateStopwatch.ElapsedMilliseconds;
            }, token);

            if (!IsLoadCurrentForState(loadId, loadState))
            {
                stopwatch.Stop();
                _performanceLogger.Write($"load-complete-discard reason=state-not-active id={loadId} stateId={loadState.Id} activeStateId={_activeStateId ?? ""} loadingStateId={_loadingStateId ?? ""} path=\"{path}\" elapsedMs={stopwatch.ElapsedMilliseconds}");
                return;
            }

            if (loadId == _loadGeneration)
            {
                ApplyTabSort(loadState, applyFilter: true);
                if (GetNormalFolderPane() is { } normalPane)
                {
                    RefreshPaneItemsPreservingFilter(normalPane, "normal-load-complete", viewAlreadyUpdated: _devListPerfOptions.SortEnabled);
                }
                stopwatch.Stop();
                _statusSummaryCoordinator.StatusMessagePrefix = _text.Format("ItemsLoaded", _items.Count, stopwatch.ElapsedMilliseconds);
                RefreshCurrentFolderSummary();
                UpdateSelectedItemStatus();
                _performanceLogger.Write(
                    $"load-complete id={loadId} stateId={loadState.Id} paneId={loadState.PaneId} count={_items.Count} totalMs={stopwatch.ElapsedMilliseconds} firstDisplayMs={_firstDisplayMilliseconds} afterFirstDisplayMs={Math.Max(0, stopwatch.ElapsedMilliseconds - _firstDisplayMilliseconds)} enumerateMs={enumerateMilliseconds} icons=deferred bindBatches={_bindBatchCount} bindTotalMs={_totalBindMilliseconds} bindMaxMs={_maxBindMilliseconds} viewMode={loadState.ViewMode} virtualization={GetVirtualizationStatus()} memory={GetProcessMemoryStatus()} sort={sortColumn}:{sortAscending} updates={GetUpdateDiagnosticsStatus()} status={GetStatusDiagnosticsStatus()}");

                var restored = await RestoreListViewStateAsync(restoreState, loadTab, loadId, policy);
                if (!restored && _items.Count > 0)
                {
                    _performanceLogger.Write($"load-default-selection-suppressed id={loadId} count={_items.Count}");
                }

                var cacheMemoryBefore = GetProcessWorkingSetBytes();
                loadTab.StoreItems(loadTab.Navigation.CurrentPath, _items.ToList());
                _itemsOwnerStateId = loadState.Id;
                loadTab.ClearPendingExternalChange();
                ClearPendingFolderWatchRefresh(loadTab.Navigation.CurrentPath);
                UpdateFolderWatchForOpenTabs();
                var cacheMemoryAfter = GetProcessWorkingSetBytes();
                _performanceLogger.Write($"tab-cache-load-store id={loadId} stateId={loadState.Id} paneId={loadState.PaneId} path=\"{loadState.CurrentPath}\" items={_items.Count} memoryDeltaMb={(cacheMemoryAfter - cacheMemoryBefore) / 1024d / 1024d:N1} memory={GetProcessMemoryStatus()}");

                if (_autoPerfRun && !_autoPerfStarted)
                {
                    _autoPerfStarted = true;
                    await RunAutoPerfChecksAsync(loadId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            _performanceLogger.Write($"load-canceled id={loadId} elapsedMs={stopwatch.ElapsedMilliseconds} path=\"{path}\"");
        }
        catch (Exception ex)
        {
            if (IsLoadCurrentForState(loadId, loadState))
            {
                stopwatch.Stop();
                if (IsDeterministicFolderLoadFailure(ex))
                {
                    await ClearNormalFolderLoadFailureAsync(loadTab, path, "load-enumeration-failed", ex);
                }
                SetNormalStatusText(ex.Message);
                _performanceLogger.Write($"load-failed id={loadId} elapsedMs={stopwatch.ElapsedMilliseconds} error=\"{ex.Message}\"");
                MessageBox.Show(this, ex.Message, _text.Get("OpenFolderFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            if (loadId == _loadGeneration && string.Equals(_loadingStateId, loadState.Id, StringComparison.Ordinal))
            {
                _isLoading = false;
                _currentLoadPath = null;
                _loadingStateId = null;
                LoadingProgress.Visibility = Visibility.Collapsed;
                QueuePostLoadCleanup();
            }
        }
    }

    internal async Task ClearNormalFolderLoadFailureAsync(
        FolderTab targetTab,
        string requestedPath,
        string source,
        Exception? exception)
    {
        var state = targetTab.State;
        var ownerValid = ReferenceEquals(targetTab, ActiveTab)
            && string.Equals(_activeStateId, state.Id, StringComparison.Ordinal);
        if (!ownerValid)
        {
            _performanceLogger.Write($"folder-load-failure-skip source={source} stateId={state.Id} requestedPath=\"{requestedPath}\" generation={_loadGeneration} exceptionType={exception?.GetType().FullName ?? "none"} ownerValid=false generationValid=false skipReason=owner-mismatch");
            return;
        }

        _loadCancellation?.Cancel();
        var generation = _loadController.IncrementLoadGeneration();
        MutateItemsForLoad(() => _items.Clear());
        ItemsList.SelectedItems.Clear();
        FindItemsScrollViewer()?.ScrollToVerticalOffset(0);
        state.ClearItems();
        state.ClearPendingExternalChange();
        if (ActiveSession is { } session && GetNormalFolderPane() is { } normalPane)
        {
            DiscardPendingFolderWatchRefreshesForFailedPane(session, normalPane, state);
        }
        if (GetNormalFolderPane() is { } pane)
        {
            pane.FileList.ClearItemsAfterLoadFailure(requestedPath);
        }

        _itemsOwnerStateId = state.Id;
        _statusSummaryCoordinator.StatusMessagePrefix = null;
        _activeStateId = state.Id;
        _loadingStateId = null;
        _isLoading = false;
        _currentLoadPath = null;
        LoadingProgress.Visibility = Visibility.Collapsed;
        await CancelAndClearPreviewAsync("folder-load-failure");
        _performanceLogger.Write($"folder-load-failure-cleared source={source} sessionId={ActiveSession?.Id ?? "null"} paneId={state.PaneId} stateId={state.Id} requestedPath=\"{requestedPath}\" generation={generation} exceptionType={exception?.GetType().FullName ?? "none"} ownerValid=true generationValid=true listCleared=true previewCleared=true");
    }

    private static bool IsDeterministicFolderLoadFailure(Exception exception) =>
        exception is DirectoryNotFoundException
            or DriveNotFoundException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or PathTooLongException
            or IOException;

    private async Task LoadThisPcAsync(string path, FolderTab loadTab)
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        var token = _loadCancellation.Token;
        var loadId = _loadController.IncrementLoadGeneration();
        var stopwatch = Stopwatch.StartNew();
        _loadController.ResetBatchStats(loadId);
        ResetUpdateDiagnostics(loadId);

        SetThisPcColumnHeaders();
        _currentLoadPath = path;
        loadTab.Navigation.SetCurrentPath(path);
        loadTab.State.CurrentPath = path;
        loadTab.RefreshHeader();
        _activeWorkspacePaneGroup.RefreshDisplay();
        UpdateFolderWatchForOpenTabs();
        UpdatePathDisplay(loadTab.Navigation.CurrentPath);
        LoadingProgress.Visibility = Visibility.Visible;
        _isLoading = true;
        CancelPendingRenameClick();
        _scrollBehavior.StopAutoScroll();
        if (_selectionInteraction.IsSelecting)
        {
            _selectionInteraction.Cancel();
        }

        _statusSummaryCoordinator.StatusMessagePrefix = null;
        SetNormalStatusText(_text.Get("LoadingZero"));
        UpdateWindowTitle();
        MutateItemsForLoad(() => _items.Clear());
        var loadState = loadTab.State;
        _itemsOwnerStateId = loadState.Id;
        ClearItemsSort();
        _performanceLogger.Write($"load-start id={loadId} path=\"{path}\" view=this-pc statusAggregation={_devListPerfOptions.StatusAggregationEnabled}");

        try
        {
            var drives = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return _specialLocationService.EnumerateThisPc().ToList();
            }, token);

            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsLoadCurrentForState(loadId, loadState) || token.IsCancellationRequested)
                {
                    return;
                }

                MutateItemsForLoad(() => _items.AddRange(drives));
            }, DispatcherPriority.Background).Task.WaitAsync(token);

            if (!IsLoadCurrentForState(loadId, loadState))
            {
                stopwatch.Stop();
                _performanceLogger.Write($"load-complete-discard reason=state-not-active id={loadId} stateId={loadState.Id} activeStateId={_activeStateId ?? ""} loadingStateId={_loadingStateId ?? ""} path=\"{path}\" elapsedMs={stopwatch.ElapsedMilliseconds} view=this-pc");
                return;
            }

            if (loadId == _loadGeneration)
            {
                ApplyTabSort(loadState);
                if (GetNormalFolderPane() is { } normalPane)
                {
                    RefreshPaneItemsPreservingFilter(normalPane, "normal-special-load-complete");
                }
                stopwatch.Stop();
                _statusSummaryCoordinator.StatusMessagePrefix = _text.Format("DrivesLoaded", _items.Count, stopwatch.ElapsedMilliseconds);
                RefreshCurrentFolderSummary();
                UpdateSelectedItemStatus();
                _performanceLogger.Write($"load-complete id={loadId} stateId={loadState.Id} paneId={loadState.PaneId} count={_items.Count} totalMs={stopwatch.ElapsedMilliseconds} firstDisplayMs={_firstDisplayMilliseconds} afterFirstDisplayMs={Math.Max(0, stopwatch.ElapsedMilliseconds - _firstDisplayMilliseconds)} view=this-pc memory={GetProcessMemoryStatus()} updates={GetUpdateDiagnosticsStatus()} status={GetStatusDiagnosticsStatus()}");

                if (_items.Count > 0)
                {
                    _performanceLogger.Write($"load-default-selection-suppressed id={loadId} count={_items.Count} view=this-pc");
                }

                var cacheMemoryBefore = GetProcessWorkingSetBytes();
                loadTab.StoreItems(loadTab.Navigation.CurrentPath, _items.ToList());
                _itemsOwnerStateId = loadState.Id;
                loadTab.ClearPendingExternalChange();
                ClearPendingFolderWatchRefresh(loadTab.Navigation.CurrentPath);
                var cacheMemoryAfter = GetProcessWorkingSetBytes();
                _performanceLogger.Write($"tab-cache-load-store id={loadId} stateId={loadState.Id} paneId={loadState.PaneId} path=\"{loadState.CurrentPath}\" items={_items.Count} memoryDeltaMb={(cacheMemoryAfter - cacheMemoryBefore) / 1024d / 1024d:N1} memory={GetProcessMemoryStatus()}");
            }
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            _performanceLogger.Write($"load-canceled id={loadId} elapsedMs={stopwatch.ElapsedMilliseconds} path=\"{path}\"");
        }
        catch (Exception ex)
        {
            if (IsLoadCurrentForState(loadId, loadState))
            {
                stopwatch.Stop();
                SetNormalStatusText(ex.Message);
                _performanceLogger.Write($"load-failed id={loadId} elapsedMs={stopwatch.ElapsedMilliseconds} error=\"{ex.Message}\"");
            }
        }
        finally
        {
            if (loadId == _loadGeneration && string.Equals(_loadingStateId, loadState.Id, StringComparison.Ordinal))
            {
                _isLoading = false;
                _currentLoadPath = null;
                _loadingStateId = null;
                LoadingProgress.Visibility = Visibility.Collapsed;
                QueuePostLoadCleanup();
            }
        }
    }

    private void QueuePostLoadCleanup()
    {
        Dispatcher.BeginInvoke(
            new Action(async () =>
            {
                UpdateSelectedItemStatus();
                await ProcessPendingDriveListRefreshAsync();
            }),
            DispatcherPriority.Background);
    }

    private async Task AddBatchAsync(
        List<FileEntry> batch,
        CancellationToken token,
        int loadId,
        WorkspaceTabState loadState,
        Stopwatch stopwatch,
        AdaptiveBatchSizer batchSizer)
    {
        var waitForFirstDisplay = false;
        var isFirstBatch = !_firstBatchDisplayed;
        var batchQueuedMilliseconds = stopwatch.ElapsedMilliseconds;
        var dispatcherPriority = isFirstBatch
            ? DispatcherPriority.Render
            : DispatcherPriority.Background;

        await Dispatcher.InvokeAsync(() =>
        {
            if (!IsLoadCurrentForState(loadId, loadState) || token.IsCancellationRequested)
            {
                return;
            }

            var bindStopwatch = Stopwatch.StartNew();
            foreach (var entry in batch)
            {
                entry.PropertyChanged += FileEntry_PropertyChanged;
            }

            // Non-grouped views can retain their realized rows and selection on
            // single-item Add notifications. Keep the existing grouped path.
            var incrementalAppend = loadState.GroupMode == GroupMode.None
                && ItemsView.GroupDescriptions.Count == 0;
            MutateItemsForLoad(() =>
            {
                if (incrementalAppend)
                {
                    foreach (var entry in batch) _items.Add(entry);
                }
                else
                {
                    _items.AddRange(batch);
                }
            });
            bindStopwatch.Stop();

            var bindResult = _loadController.RecordBatchBound(
                bindStopwatch.ElapsedMilliseconds,
                batch.Count,
                stopwatch.ElapsedMilliseconds);

            var statusStopwatch = Stopwatch.StartNew();
            SetNormalStatusText(_text.Format("LoadingProgress", _items.Count, stopwatch.ElapsedMilliseconds));
            statusStopwatch.Stop();
            _statusSummaryCoordinator.RecordLoadingProgressSummary(statusStopwatch.ElapsedMilliseconds);

            var uiMilliseconds = bindStopwatch.Elapsed.TotalMilliseconds + statusStopwatch.Elapsed.TotalMilliseconds;
            batchSizer.Observe(batch.Count, uiMilliseconds);
            _performanceLogger.Write($"load-batch-budget id={loadId} batchItems={batch.Count} uiMs={uiMilliseconds:F2} nextBatch={batchSizer.NextSize} targetUiMs={AdaptiveBatchSizer.TargetMilliseconds} appendMode={(incrementalAppend ? "item-add" : "reset")}");

            if (bindResult.IsFirstBatch)
            {
                waitForFirstDisplay = true;
                _performanceLogger.Write($"first-batch-bound id={loadId} items={_items.Count} batchItems={batch.Count} queuedMs={batchQueuedMilliseconds} boundMs={bindResult.FirstDisplayMilliseconds} dispatcherWaitMs={Math.Max(0, bindResult.FirstDisplayMilliseconds - batchQueuedMilliseconds)} priority={dispatcherPriority}");
            }
        }, dispatcherPriority).Task.WaitAsync(token);

        if (waitForFirstDisplay)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _performanceLogger.Write($"first-display id={loadId} items={_items.Count} elapsedMs={stopwatch.ElapsedMilliseconds} sinceBoundMs={Math.Max(0, stopwatch.ElapsedMilliseconds - _firstDisplayMilliseconds)} virtualization={GetVirtualizationStatus()} memory={GetProcessMemoryStatus()} updates={GetUpdateDiagnosticsStatus()}");
            }, DispatcherPriority.Render).Task.WaitAsync(token);
        }
    }

    private async void ItemsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        await _fileListInput.HandleMouseDoubleClickAsync(e);
    }

    private async void ItemsList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        await _fileListInput.HandlePreviewMouseDownAsync(e);
    }

    private void ItemsList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        _fileListInput.HandlePreviewMouseMove(e);
    }

    private void MarkUserSelectionIntentDuringLoad(string reason)
    {
        if (!_isLoading || _listViewRestore.IsRestoring || _isMutatingItemsForLoad)
        {
            return;
        }

        _selectionUserVersion++;
        _performanceLogger.Write($"list-restore-selection-cancel-intent reason={reason} version={_selectionUserVersion} loadId={_diagnosticLoadId}");
    }

    private void MarkUserScrollIntentDuringLoad(string reason)
    {
        if (!_isLoading || _listViewRestore.IsRestoring || _isMutatingItemsForLoad)
        {
            return;
        }

        _scrollUserVersion++;
        _performanceLogger.Write($"list-restore-scroll-cancel-intent reason={reason} version={_scrollUserVersion} loadId={_diagnosticLoadId}");
    }

    private bool IsKeyboardFocusInsideItemsList()
    {
        return Keyboard.FocusedElement is DependencyObject focused
            && IsInsideItemsList(focused);
    }

    private bool IsKeyboardFocusInsidePreviewWebView()
    {
        return PreviewWebView.Visibility == Visibility.Visible
            && (PreviewWebView.IsKeyboardFocusWithin || _isPreviewWebViewKeyboardFocused);
    }

    private bool IsPreviewWebViewKeyEvent(KeyEventArgs e)
    {
        return ReferenceEquals(e.OriginalSource, PreviewWebView)
            || ReferenceEquals(e.Source, PreviewWebView);
    }

    private bool IsKeyboardFocusInsideActiveFileList()
    {
        return GetActivePreviewListView()?.IsKeyboardFocusWithin == true;
    }

    private static string GetClipboardContentKind()
    {
        try
        {
            var dataObject = Clipboard.GetDataObject();
            if (dataObject is null)
            {
                return "empty";
            }

            if (dataObject.GetDataPresent(DataFormats.FileDrop))
            {
                return "file-drop";
            }

            if (dataObject.GetDataPresent(DataFormats.UnicodeText))
            {
                return "unicode-text";
            }

            if (dataObject.GetDataPresent(DataFormats.Text))
            {
                return "text";
            }

            return "other";
        }
        catch (Exception ex)
        {
            return $"unavailable:{ex.GetType().Name}";
        }
    }

    private void LogClipboardStateAfterWebViewCopy(uint sequenceBefore)
    {
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var sequenceAfter = GetClipboardSequenceNumber();
            WriteDiagLog($"shortcut=ctrl-c post-webview-copy clipboardSequenceBefore={sequenceBefore} clipboardSequenceAfter={sequenceAfter} clipboardContent={GetClipboardContentKind()}");
        }));
    }

    private void PreviewWebView_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _isPreviewWebViewKeyboardFocused = true;
        if (IsDiagLogEnabled)
        {
            WriteDiagLog($"event=PreviewWebView.GotKeyboardFocus focused={Keyboard.FocusedElement?.GetType().FullName ?? "null"}");
        }
    }

    private void PreviewWebView_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _isPreviewWebViewKeyboardFocused = false;
        if (IsDiagLogEnabled)
        {
            WriteDiagLog($"event=PreviewWebView.LostKeyboardFocus focused={Keyboard.FocusedElement?.GetType().FullName ?? "null"}");
        }
    }

    private static bool IsSelectionKey(Key key)
    {
        return key is Key.Up
            or Key.Down
            or Key.Left
            or Key.Right
            or Key.Home
            or Key.End
            or Key.PageUp
            or Key.PageDown
            or Key.Space
            or Key.A;
    }

    private static bool IsScrollKey(Key key)
    {
        return key is Key.Up
            or Key.Down
            or Key.Home
            or Key.End
            or Key.PageUp
            or Key.PageDown;
    }

    private void ItemsList_DragOver(object sender, DragEventArgs e)
    {
        var pane = GetNormalFolderPane();
        UpdateFileListDragAutoScroll(pane, ItemsList, FindItemsScrollViewer(), e);
        if (GetMainTabDemotionTarget(e, ActiveSession, pane) is not null)
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            return;
        }

        _fileListInput.HandleDragOver(e);
    }

    private void ItemsList_DragLeave(object sender, DragEventArgs e)
    {
        StopFileListDragAutoScrollIfPointerOutside(ItemsList, e);
        _fileListInput.HandleDragLeave(e);
    }

    private async void ItemsList_Drop(object sender, DragEventArgs e)
    {
        StopFileListDragAutoScroll();
        if (GetMainTabDemotionTarget(e, ActiveSession, GetNormalFolderPane()) is { } demotionTarget)
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            await DemoteMainTabToSubTabAsync(
                demotionTarget.DraggedSession,
                demotionTarget.TargetPane,
                demotionTarget.TargetPane.Tabs.Count);
            return;
        }

        await _fileListInput.HandleDropAsync(e);
    }

    private async void ItemsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        await _fileListInput.HandlePreviewMouseLeftButtonUpAsync(e);
    }

    private void ItemsList_PreviewMouseWheelDuringRangeSelection(object sender, MouseWheelEventArgs e)
    {
        MarkUserScrollIntentDuringLoad("wheel");
        _selectionInteraction.HandleMouseWheel(e);
    }

    private void ItemsList_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
#if DEBUG
        if (_diagnosticLoadId != 0)
        {
            _requestBringIntoViewCount++;
        }
#endif
        if (_listViewRestore.IsRestoring || _isMutatingItemsForLoad)
        {
            e.Handled = true;
            return;
        }

        _selectionInteraction.HandleRequestBringIntoView(e);
    }

    private void ItemsList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
#if DEBUG
        if (_diagnosticLoadId != 0)
        {
            _scrollChangedCount++;
        }
#endif
        if (GetNormalFolderPane() is { } pane)
        {
            pane.ScrollOffset = e.VerticalOffset;
        }
    }

    private void ItemsList_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _selectionInteraction.HandleLostMouseCapture();
    }

    private void RangeSelectionOverlay_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _selectionInteraction.HandleLostMouseCapture();
    }

    private void Window_PreviewMouseMoveDuringRangeSelection(object sender, MouseEventArgs e)
    {
        if (_selectionInteraction.HandlePreviewMouseMove(e.GetPosition(ItemsList)))
        {
            e.Handled = true;
        }
    }

    private void Window_PreviewMouseUpDuringRangeSelection(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle
            && _scrollBehavior.CompleteMiddleButtonPress(e.GetPosition(ItemsList)))
        {
            e.Handled = true;
            return;
        }

        if (!_selectionInteraction.HandlePreviewMouseUp(e.ChangedButton))
        {
            return;
        }

        e.Handled = true;
        _ = ProcessPendingFolderWatchRefreshAsync();
        _ = ProcessPendingDriveListRefreshAsync();
    }

    private async void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (!TryCommitFileRenameOnExternalMouseDown(source))
        {
            CommitWorkspaceRenameOnExternalMouseDown(source);
        }

        TrackActiveRenameTextBoxMouseDown(source);

        if (e.ChangedButton == MouseButton.XButton1)
        {
            _scrollBehavior.StopAutoScroll();
            e.Handled = true;
            await NavigateBackAsync();
            return;
        }

        if (e.ChangedButton == MouseButton.XButton2)
        {
            _scrollBehavior.StopAutoScroll();
            e.Handled = true;
            await NavigateForwardAsync();
            return;
        }

        if (_scrollBehavior.IsAutoScrolling && !IsInsideItemsList(e.OriginalSource as DependencyObject))
        {
            _scrollBehavior.StopAutoScroll();
            _ = ProcessPendingFolderWatchRefreshAsync();
            _ = ProcessPendingDriveListRefreshAsync();
        }
    }

    private static readonly bool IsDiagLogEnabled =
        System.Environment.GetEnvironmentVariable("FILEKAKARI_DIAG_LOG") == "1";

    internal static bool IsVerbosePerfLogEnabled => PerfLog.IsVerboseEnabled;

    internal static void WriteDiagLog(string message)
    {
        if (!IsDiagLogEnabled) return;
        try
        {
            var line = $"[DIAG] {DateTime.Now:HH:mm:ss.fff} {message}";
            System.IO.File.AppendAllText(@"d:\Works\VScode\FileKakari-public\perf.log", line + Environment.NewLine);
        }
        catch { }
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var focused = Keyboard.FocusedElement;
        var focusedType = focused?.GetType().FullName ?? "null";
        if (IsDiagLogEnabled) WriteDiagLog($"event=PreviewKeyDown key={e.Key} systemKey={e.SystemKey} modifiers={Keyboard.Modifiers} leftAlt={Keyboard.IsKeyDown(Key.LeftAlt)} rightAlt={Keyboard.IsKeyDown(Key.RightAlt)} ctrl={Keyboard.IsKeyDown(Key.LeftCtrl)||Keyboard.IsKeyDown(Key.RightCtrl)} shift={Keyboard.IsKeyDown(Key.LeftShift)||Keyboard.IsKeyDown(Key.RightShift)} win={Keyboard.IsKeyDown(Key.LWin)||Keyboard.IsKeyDown(Key.RWin)} focused={focusedType} webViewFocusWithin={PreviewWebView.IsKeyboardFocusWithin} webViewFocusTracked={_isPreviewWebViewKeyboardFocused} handled={e.Handled}");

        var focusedTextBox = Keyboard.FocusedElement as TextBox;
        var isRenameTextBoxFocused = focusedTextBox?.DataContext is FileEntry
            || GetWorkspaceSession(focusedTextBox?.DataContext) is not null;

        if (e.Key == Key.Escape)
        {
            StopFileListDragAutoScroll();
            StopWorkspacePaneSubTabAutoScroll();
            HideTabInsertIndicator();
        }

        if (_scrollBehavior.IsAutoScrolling && e.Key == Key.Escape)
        {
            _scrollBehavior.StopAutoScroll();
            e.Handled = true;
            _ = ProcessPendingFolderWatchRefreshAsync();
            _ = ProcessPendingDriveListRefreshAsync();
            if (IsDiagLogEnabled) WriteDiagLog("PreviewKeyDown handled Escape auto-scroll");
            return;
        }

        if (_selectionInteraction.IsSelecting && e.Key == Key.Escape)
        {
            _selectionInteraction.Cancel();
            e.Handled = true;
            _ = ProcessPendingFolderWatchRefreshAsync();
            _ = ProcessPendingDriveListRefreshAsync();
            if (IsDiagLogEnabled) WriteDiagLog("PreviewKeyDown handled Escape selecting");
            return;
        }

        if (isRenameTextBoxFocused)
        {
            if (IsDiagLogEnabled) WriteDiagLog("PreviewKeyDown discarded reason=rename-focused");
            return;
        }

        if (_isLoading && IsKeyboardFocusInsideItemsList())
        {
            if (IsSelectionKey(e.Key))
            {
                MarkUserSelectionIntentDuringLoad("key");
            }

            if (IsScrollKey(e.Key))
            {
                MarkUserScrollIntentDuringLoad("key");
            }
        }

        if (IsAltKey(e))
        {
            _isAltNavigationModifierDown = true;
        }

        LogPreviewKeyInput("down", e, _isAltNavigationModifierDown);

        var modifiers = Keyboard.Modifiers;
        var hasControl = (modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        var hasShift = (modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        var hasAlt = (modifiers & ModifierKeys.Alt) == ModifierKeys.Alt;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        var altDown = Keyboard.IsKeyDown(Key.LeftAlt)
            || Keyboard.IsKeyDown(Key.RightAlt)
            || modifiers.HasFlag(ModifierKeys.Alt);

        var disallowedModifier = modifiers.HasFlag(ModifierKeys.Control)
            || modifiers.HasFlag(ModifierKeys.Shift)
            || modifiers.HasFlag(ModifierKeys.Windows);

        var isAltOnly = altDown && !disallowedModifier;

        var isWebViewFocused = IsKeyboardFocusInsidePreviewWebView();
        var isWebViewKeyEvent = IsPreviewWebViewKeyEvent(e);
        if (hasControl && (key == Key.A || key == Key.C) && (isWebViewFocused || isWebViewKeyEvent))
        {
            if (IsDiagLogEnabled)
            {
                WriteDiagLog($"shortcut=ctrl-{key} receiver=Window_PreviewKeyDown source={e.OriginalSource?.GetType().FullName ?? "null"} focused={focusedType} webViewFocusWithin={PreviewWebView.IsKeyboardFocusWithin} webViewFocusTracked={_isPreviewWebViewKeyboardFocused} webViewKeyEvent={isWebViewKeyEvent} handled=false fileCopyExecuted=false clipboardWrite=none");
                if (key == Key.C)
                {
                    LogClipboardStateAfterWebViewCopy(GetClipboardSequenceNumber());
                }
            }

            // Do not mark this event handled: WebView2 owns text selection and copying.
            return;
        }

        if (GetSelectedInternalPage() is not null)
        {
            if (IsDiagLogEnabled) WriteDiagLog($"PreviewKeyDown internal-page-focused. Check key={e.Key}");
            if (hasControl && e.Key == Key.Tab)
            {
                e.Handled = true;
                await SwitchTabByOffsetAsync(hasShift ? -1 : 1);
            }
            else if (hasControl && e.Key == Key.W && !hasShift)
            {
                e.Handled = true;
                await CloseActiveTabAsync();
            }
            else if (hasControl && GetTabShortcutIndex(e.Key) is { } tabIndex)
            {
                e.Handled = true;
                await SwitchToTabShortcutAsync(tabIndex);
            }

            return;
        }

        if (e.Key == Key.Enter && IsFocusedFilterTextBox())
        {
            e.Handled = true;
            ApplyActiveFilterImmediately("enter");
            return;
        }

        if (e.Key == Key.Escape && !isRenameTextBoxFocused)
        {
            if (ClearFilterIfNeeded("escape-key"))
            {
                e.Handled = true;
            }
            else if (_isPreviewMaximized)
            {
                e.Handled = true;
                SetPreviewMaximized(false);
                FocusActiveFileList();
            }
            else if (IsPreviewPaneActuallyVisible
                && (focusedTextBox is null || ReferenceEquals(focusedTextBox, PreviewTextBox)))
            {
                e.Handled = true;
                SetPreviewPaneVisibleByUser(false);
                FocusActiveFileList();
            }

            return;
        }

        MarkPreviewExplicitSelectionIntentForKeyboardNavigation(e.Key);
        if (HandlePreviewNavigationKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        // BrowserBack / BrowserForward keys mapping
        if (key == Key.BrowserBack)
        {
            if (IsDiagLogEnabled) WriteDiagLog("shortcut=browser-back matched=true");
            e.Handled = true;
            await NavigateBackAsync();
            return;
        }

        if (key == Key.BrowserForward)
        {
            if (IsDiagLogEnabled) WriteDiagLog("shortcut=browser-forward matched=true");
            e.Handled = true;
            await NavigateForwardAsync();
            return;
        }

        // Ctrl+[` (戻る) / `Ctrl+]` (進む) の処理
        // JISキーボード（Key.OemOpenBrackets / Key.OemCloseBrackets）に対応
        if (hasControl && !hasShift && !hasAlt)
        {
            if (key == Key.OemOpenBrackets)
            {
                e.Handled = true;
                if (IsDiagLogEnabled) WriteDiagLog("shortcut=ctrl-[ matched=true");
                await NavigateBackAsync();
                return;
            }
            if (key == Key.OemCloseBrackets)
            {
                e.Handled = true;
                if (IsDiagLogEnabled) WriteDiagLog("shortcut=ctrl-] matched=true");
                await NavigateForwardAsync();
                return;
            }
        }

        // サブタブ操作 (Ctrl+PageUp / PageDown, Ctrl+Shift+W)
        if (hasControl)
        {
            if (e.Key == Key.PageDown && !hasAlt && !hasShift)
            {
                e.Handled = true;
                await SwitchSubTabByOffsetAsync(1);
                return;
            }
            if (e.Key == Key.PageUp && !hasAlt && !hasShift)
            {
                e.Handled = true;
                await SwitchSubTabByOffsetAsync(-1);
                return;
            }
            if (e.Key == Key.W && hasShift && !hasAlt)
            {
                e.Handled = true;
                await CloseActiveSubTabAsync();
                return;
            }
        }

        // ペイン間移動 (F6, Shift+F6)
        if (e.Key == Key.F6 && !hasControl && !hasAlt)
        {
            e.Handled = true;
            await SwitchPaneFocusByOffsetAsync(hasShift ? -1 : 1);
            return;
        }

        if (e.Key == Key.F5)
        {
            e.Handled = true;
            await RefreshCurrentFolderAsync();
            return;
        }

        if (e.Key == Key.F3)
        {
            e.Handled = true;
            if (hasControl)
            {
                TogglePreviewMaximized();
            }
            else
            {
                TogglePreviewPaneByUser();
            }
            return;
        }

        if (hasControl)
        {
            if (e.Key == Key.Tab)
            {
                e.Handled = true;
                await SwitchTabByOffsetAsync(hasShift ? -1 : 1);
                return;
            }

            if (e.Key == Key.T && hasShift)
            {
                e.Handled = true;
                await RestoreLastClosedTabAsync();
                return;
            }

            if (e.Key == Key.T)
            {
                e.Handled = true;
                await CreateNewTabAsync();
                return;
            }

            if (e.Key == Key.W && !hasShift)
            {
                e.Handled = true;
                await CloseActiveTabAsync();
                return;
            }

            if (GetTabShortcutIndex(e.Key) is { } tabIndex)
            {
                e.Handled = true;
                await SwitchToTabShortcutAsync(tabIndex);
                return;
            }

            if (e.Key == Key.L)
            {
                e.Handled = true;
                BeginPanePathEdit();
                return;
            }

            if (e.Key == Key.F)
            {
                e.Handled = true;
                FocusPaneFilterBox();
                return;
            }
        }

        if (isAltOnly && key == Key.D)
        {
            e.Handled = true;
            BeginPanePathEdit();
            return;
        }

        if (focusedTextBox is not null)
        {
            return;
        }

        if (hasControl && e.Key == Key.A && IsKeyboardFocusInsideActiveFileList())
        {
            e.Handled = true;
            SelectAllVisibleItems();
            return;
        }

        if (hasControl && e.Key == Key.C && IsKeyboardFocusInsideActiveFileList())
        {
            e.Handled = true;
            if (IsDiagLogEnabled)
            {
                WriteDiagLog($"shortcut=ctrl-c receiver=Window_PreviewKeyDown source={e.OriginalSource?.GetType().FullName ?? "null"} focused={focusedType} webViewFocusWithin={PreviewWebView.IsKeyboardFocusWithin} webViewFocusTracked={_isPreviewWebViewKeyboardFocused} webViewKeyEvent=false handled=true fileCopyExecuted=true clipboardWrite=none internalClipboard=pending-file-operation clipboardContent={GetClipboardContentKind()}");
            }
            await SetPendingFileOperationAsync(PendingFileOperationKind.Copy);
            return;
        }

        if (hasControl && e.Key == Key.X)
        {
            e.Handled = true;
            await SetPendingFileOperationAsync(PendingFileOperationKind.Move);
            return;
        }

        if (hasControl && e.Key == Key.V)
        {
            e.Handled = true;
            await PastePendingFileOperationAsync();
            return;
        }

        if (hasControl && e.Key == Key.Z)
        {
            e.Handled = true;
            await UndoLastActionAsync();
            return;
        }

        if (hasControl && e.Key == Key.N)
        {
            e.Handled = true;
            if (hasShift)
            {
                await CreateNewItemAsync(NewItemKind.Folder);
            }
            else
            {
                await CreateNewItemAsync(NewItemKind.TextFile);
            }

            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await OpenSelectedAsync(hasControl);
            return;
        }

        if (e.Key == Key.Back)
        {
            var focusedElement = Keyboard.FocusedElement as DependencyObject;
            bool isInputControl = focusedElement is TextBox 
                || focusedElement is ComboBox 
                || focusedElement is System.Windows.Controls.Primitives.TextBoxBase
                || focusedElement is PasswordBox;

            bool isRenameActive = _activeRenameEntry?.IsRenaming == true 
                || (ActiveSession ?? _activeWorkspaceSession)?.IsRenaming == true;

            bool isImeComposing = e.Key == Key.ImeProcessed;

            if (IsInsideItemsList(focusedElement) 
                && !isRenameActive 
                && !isInputControl 
                && GetSelectedInternalPage() is null 
                && !isImeComposing)
            {
                e.Handled = true;
                await OpenParentAsync();
                return;
            }
        }

        if (e.Key is Key.Left or Key.Right
            && !hasControl
            && !hasAlt
            && !hasShift
            && Keyboard.Modifiers == ModifierKeys.None
            && TryGetHorizontalPaneFocusTarget(e.Key == Key.Left ? -1 : 1, out var targetPane))
        {
            // Consume the routed key before yielding to activation/loading.
            e.Handled = true;
            if (targetPane is not null)
            {
                await ActivateAndFocusWorkspacePaneAsync(targetPane);
            }
            return;
        }

        if (e.Key == Key.F2)
        {
            e.Handled = true;
            if (IsKeyboardFocusInsideMainTabs())
            {
                BeginWorkspaceRename(ActiveSession ?? _activeWorkspaceSession);
                return;
            }

            BeginRenameSelected();
            return;
        }

        if (e.Key == Key.Delete)
        {
            e.Handled = true;
            if (hasShift)
            {
                // TODO: Implement permanent delete separately from recycle-bin delete.
                _performanceLogger.Write("shortcut-todo key=Shift+Delete action=permanent-delete");
                return;
            }

            await DeleteSelectedAsync();
        }
    }

    private ListBox? FindSubTabBarListBoxForPane(FolderPane pane)
    {
        return FindVisualChildren<ListBox>(WorkspaceSessionsHost)
            .FirstOrDefault(lb => lb.DataContext is FolderPane p && string.Equals(p.Id, pane.Id, StringComparison.Ordinal));
    }



    private void FocusSelectedListViewItemOfActivePane()
    {
        if (GetActivePreviewListView() is { IsVisible: true, IsEnabled: true } listView)
        {
            listView.UpdateLayout();
            var targetItem = listView.SelectedItem ?? (listView.Items.Count > 0 ? listView.Items[0] : null);
            if (targetItem is not null
                && listView.ItemContainerGenerator.ContainerFromItem(targetItem) is ListViewItem container)
            {
                container.Focus();
                return;
            }

            listView.Focus();
        }
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        var focused = Keyboard.FocusedElement;
        var focusedType = focused?.GetType().FullName ?? "null";
        if (IsDiagLogEnabled) WriteDiagLog($"event=PreviewKeyUp key={e.Key} systemKey={e.SystemKey} modifiers={Keyboard.Modifiers} leftAlt={Keyboard.IsKeyDown(Key.LeftAlt)} rightAlt={Keyboard.IsKeyDown(Key.RightAlt)} ctrl={Keyboard.IsKeyDown(Key.LeftCtrl)||Keyboard.IsKeyDown(Key.RightCtrl)} shift={Keyboard.IsKeyDown(Key.LeftShift)||Keyboard.IsKeyDown(Key.RightShift)} win={Keyboard.IsKeyDown(Key.LWin)||Keyboard.IsKeyDown(Key.RWin)} focused={focusedType} handled={e.Handled}");

        if (IsAltKey(e))
        {
            _isAltNavigationModifierDown = false;
            LogPreviewKeyInput("up", e, _isAltNavigationModifierDown);
        }
    }

    private async Task OpenSelectedAsync(bool openDirectoryInNewTab = false)
    {
        var activePane = GetActiveFolderPane();
        var selectedEntries = activePane is not null
            ? GetSelectedEntries(activePane)
            : GetSelectedEntries();
        if (selectedEntries.Count != 1)
        {
            if (selectedEntries.Count > 1)
            {
                StatusText.Text = _text.Get("OpenSingleSelectionOnly");
            }
            return;
        }

        if (activePane is not null && IsWorkspaceDisplayPane(activePane))
        {
            if (openDirectoryInNewTab && selectedEntries[0].IsDirectory)
            {
                await CreateNewTabAsync(selectedEntries[0].FullPath, reuseExisting: true);
                return;
            }

            await OpenWorkspacePaneSelectionAsync(activePane, selectedEntries[0]);
            return;
        }

        await OpenEntryAsync(selectedEntries[0], openDirectoryInNewTab);
    }

    private async Task OpenEntryAsync(FileEntry entry, bool openDirectoryInNewTab = false)
    {
        if (!await EnsureActiveFolderReadyForOperationAsync("open"))
        {
            return;
        }

        if (!File.Exists(entry.FullPath) && !Directory.Exists(entry.FullPath))
        {
            StatusText.Text = _text.Get("OpenFailedMissing");
            return;
        }

        if (await _navigationController.TryOpenWorkspaceFileAsync(entry))
        {
            return;
        }

        if (await _navigationController.TryOpenDirectoryEntryAsync(entry, openDirectoryInNewTab))
        {
            return;
        }

        try
        {
            Process.Start(ExternalProcessStartInfo.CreateShellExecute(entry.FullPath, entry.ParentPath));
        }
        catch (Exception ex)
        {
            StatusText.Text = _text.Format("OpenFailedPrefix", ex.Message);
            MessageBox.Show(this, ex.Message, _text.Get("OpenFileFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }


    private async Task LaunchToolWithFileItemsAsync(FileEntry executableEntry, IReadOnlyList<FileDragItem> dragItems)
    {
        if (ShouldConfirmToolLaunch()
            && !ConfirmToolLaunch(executableEntry, dragItems.Count))
        {
            StatusText.Text = _text.Get("ToolLaunchCanceled");
            return;
        }

        try
        {
            var arguments = string.Join(" ", dragItems.Select(item => QuoteProcessArgument(item.SourcePath)));
            var startInfo = new ProcessStartInfo(executableEntry.FullPath)
            {
                Arguments = arguments,
                UseShellExecute = true
            };
            ExternalProcessStartInfo.ApplyWorkingDirectory(
                startInfo,
                ExternalProcessStartInfo.ResolveWorkingDirectoryForEntry(executableEntry));

            await Task.Run(() => Process.Start(startInfo));
            StatusText.Text = _text.Format("ToolLaunchStarted", executableEntry.Name, dragItems.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = _text.Format("ToolLaunchFailedPrefix", ex.Message);
            MessageBox.Show(this, ex.Message, _text.Get("ToolLaunchFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static bool ShouldConfirmToolLaunch()
    {
        return true;
    }

    private bool ConfirmToolLaunch(FileEntry executableEntry, int itemCount)
    {
        var result = MessageBox.Show(
            this,
            _text.Format("ToolLaunchConfirmMessage", executableEntry.FullPath, itemCount),
            _text.Get("ToolLaunchConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        return result == MessageBoxResult.Yes;
    }

    private static string QuoteProcessArgument(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        var pendingBackslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                pendingBackslashes++;
                continue;
            }

            if (character == '"')
            {
                builder.Append('\\', pendingBackslashes * 2 + 1);
                builder.Append('"');
                pendingBackslashes = 0;
                continue;
            }

            builder.Append('\\', pendingBackslashes);
            pendingBackslashes = 0;
            builder.Append(character);
        }

        builder.Append('\\', pendingBackslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    private string? GetItemsListFileDropTargetDirectory(DragEventArgs e)
    {
        if (ActiveNavigation is not { } navigation
            || SpecialLocationService.IsSpecialUri(navigation.CurrentPath)
            || !Directory.Exists(navigation.CurrentPath))
        {
            return null;
        }

        return GetFileDropTargetDirectory(navigation.CurrentPath, e);
    }

    private static string? GetFileDropTargetDirectory(string currentPath, DragEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(currentPath)
            || SpecialLocationService.IsSpecialUri(currentPath)
            || !Directory.Exists(currentPath))
        {
            return null;
        }

        var source = e.OriginalSource as DependencyObject;
        var item = FindVisualParent<ListViewItem>(source);
        if (item?.DataContext is FileEntry entry
            && entry.IsDirectory
            && FileListHitTestService.IsInsideFileNameHitTarget(source))
        {
            if (!string.IsNullOrWhiteSpace(entry.FullPath)
                && !SpecialLocationService.IsSpecialUri(entry.FullPath)
                && Directory.Exists(entry.FullPath))
            {
                return entry.FullPath;
            }
        }

        return currentPath;
    }

    private static FileEntry? GetFileDropTargetEntry(DragEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        var item = FindVisualParent<ListViewItem>(source);
        if (item?.DataContext is FileEntry { IsDirectory: true } entry
            && FileListHitTestService.IsInsideFileNameHitTarget(source))
        {
            if (!string.IsNullOrWhiteSpace(entry.FullPath)
                && !SpecialLocationService.IsSpecialUri(entry.FullPath)
                && Directory.Exists(entry.FullPath))
            {
                return entry;
            }
        }
        return null;
    }

    private static FileEntry? GetExecutableDropTargetEntry(DragEventArgs e)
    {
        return FindVisualParent<ListViewItem>(e.OriginalSource as DependencyObject)?.DataContext is FileEntry entry
            && IsExternalToolEntry(entry)
            ? entry
            : null;
    }

    private static IReadOnlyList<FileDragItem>? GetFileDragItems(DragEventArgs e)
    {
        return e.Data.GetDataPresent(FileDragFormat)
            ? e.Data.GetData(FileDragFormat) as IReadOnlyList<FileDragItem>
            : null;
    }

    private static IReadOnlyList<FileDragItem>? GetFileOperationDragItems(DragEventArgs e)
    {
        if (GetFileDragItems(e) is { } dragItems)
        {
            return dragItems.Any(item => item.IsTabOnly) ? null : dragItems;
        }

        return TryGetExternalFileDropItems(e)?
            .Select(item => new FileDragItem(item.SourcePath, item.Name, item.IsDirectory))
            .ToList();
    }

    private static IReadOnlyList<FileTransferItem>? TryGetExternalFileDropItems(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetData(DataFormats.FileDrop) is not string[] paths
            || paths.Length == 0)
        {
            return null;
        }

        var items = new List<FileTransferItem>(paths.Length);
        foreach (var path in paths)
        {
            var isDirectory = Directory.Exists(path);
            if (!isDirectory && !File.Exists(path))
            {
                return null;
            }

            var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            items.Add(new FileTransferItem(path, name, isDirectory));
        }

        return items;
    }

    private static FileDragItem? GetSingleExistingDirectoryDragItem(IReadOnlyList<FileDragItem>? dragItems)
    {
        if (dragItems is not { Count: 1 })
        {
            return null;
        }

        var item = dragItems[0];
        return item.IsDirectory && Directory.Exists(item.SourcePath)
            ? item
            : null;
    }

    private static string? GetSingleExistingDirectoryDropPath(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(BreadcrumbFolderDragFormat)
            && e.Data.GetData(BreadcrumbFolderDragFormat) is string breadcrumbPath
            && IsTabDropDirectoryPath(breadcrumbPath))
        {
            return breadcrumbPath;
        }

        if (GetSingleExistingDirectoryDragItem(GetFileDragItems(e)) is { } dragItem
            && IsTabDropDirectoryPath(dragItem.SourcePath))
        {
            return dragItem.SourcePath;
        }

        if (!e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetData(DataFormats.FileDrop) is not string[] paths
            || paths.Length != 1
            || !IsTabDropDirectoryPath(paths[0]))
        {
            return null;
        }

        return paths[0];
    }

    private static bool IsTabDropDirectoryPath(string path)
    {
        return !string.IsNullOrWhiteSpace(path)
            && !SpecialLocationService.IsSpecialUri(path)
            && Directory.Exists(path);
    }

    private static PendingFileOperationKind GetFileDropOperationKind(DragEventArgs e, string? targetDirectory = null)
    {
        if (IsExplicitCopyDrop(e))
        {
            return PendingFileOperationKind.Copy;
        }
        if ((e.KeyStates & DragDropKeyStates.ShiftKey) == DragDropKeyStates.ShiftKey)
        {
            return PendingFileOperationKind.Move;
        }

        if (!string.IsNullOrEmpty(targetDirectory))
        {
            string? firstSource = null;
            var dragItems = GetFileDragItems(e);
            if (dragItems is { Count: > 0 })
            {
                firstSource = dragItems[0].SourcePath;
            }
            else
            {
                var externalItems = TryGetExternalFileDropItems(e);
                if (externalItems is { Count: > 0 })
                {
                    firstSource = externalItems[0].SourcePath;
                }
            }

            if (!string.IsNullOrEmpty(firstSource))
            {
                try
                {
                    var sourceRoot = Path.GetPathRoot(firstSource);
                    var targetRoot = Path.GetPathRoot(targetDirectory);
                    if (!string.IsNullOrEmpty(sourceRoot) && !string.IsNullOrEmpty(targetRoot))
                    {
                        if (string.Equals(sourceRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            return PendingFileOperationKind.Move;
                        }
                        else
                        {
                            return PendingFileOperationKind.Copy;
                        }
                    }
                }
                catch
                {
                    // Fallback
                }
            }
        }

        return PendingFileOperationKind.Copy;
    }

    private static bool IsExplicitCopyDrop(DragEventArgs e)
    {
        return (e.KeyStates & DragDropKeyStates.ControlKey) == DragDropKeyStates.ControlKey;
    }

    private bool CanDropFileItems(IReadOnlyList<FileDragItem> dragItems, string targetDirectory, PendingFileOperationKind operationKind)
    {
        if (!Directory.Exists(targetDirectory))
        {
            return false;
        }

        if (dragItems.Any(item => item.IsTabOnly))
        {
            return false;
        }

        if (dragItems.Count > 0)
        {
            var allSameFolder = true;
            foreach (var item in dragItems)
            {
                try
                {
                    var itemDir = Path.GetDirectoryName(item.SourcePath);
                    if (!string.Equals(itemDir, targetDirectory, StringComparison.OrdinalIgnoreCase))
                    {
                        allSameFolder = false;
                        break;
                    }
                }
                catch
                {
                    allSameFolder = false;
                    break;
                }
            }
            if (allSameFolder)
            {
                if (operationKind != PendingFileOperationKind.Copy)
                {
                    return false;
                }
            }
        }

        foreach (var item in dragItems)
        {
            // if (string.Equals(item.SourcePath, executableEntry.FullPath, StringComparison.OrdinalIgnoreCase))
            // {
            //     return false;
            // }

            if (!File.Exists(item.SourcePath) && !Directory.Exists(item.SourcePath))
            {
                return false;
            }

            if (item.IsDirectory && IsSameOrChildDirectory(item.SourcePath, targetDirectory, sourceIsDirectory: true))
            {
                return false;
            }

            if (operationKind == PendingFileOperationKind.Move
                && !item.IsDirectory
                && IsSameOrChildDirectory(item.SourcePath, targetDirectory, sourceIsDirectory: false))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CanLaunchToolWithFileItems(IReadOnlyList<FileDragItem> dragItems, FileEntry executableEntry)
    {
        if (!IsExternalToolEntry(executableEntry) || !File.Exists(executableEntry.FullPath))
        {
            return false;
        }

        foreach (var item in dragItems)
        {
            if (!File.Exists(item.SourcePath) && !Directory.Exists(item.SourcePath))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsExternalToolEntry(FileEntry entry)
    {
        if (entry.IsDirectory)
        {
            return false;
        }

        return string.Equals(entry.Extension, "exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Extension, "bat", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Extension, "cmd", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOrChildDirectory(string sourcePath, string targetDirectory, bool sourceIsDirectory)
    {
        var fullTargetDirectory = EnsureTrailingSeparator(Path.GetFullPath(targetDirectory));
        if (!sourceIsDirectory)
        {
            var sourceParent = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
            return sourceParent is not null
                && string.Equals(EnsureTrailingSeparator(sourceParent), fullTargetDirectory, StringComparison.OrdinalIgnoreCase);
        }

        var fullSourceDirectory = EnsureTrailingSeparator(Path.GetFullPath(sourcePath));
        return fullTargetDirectory.StartsWith(fullSourceDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureTrailingSeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }

    private void HighlightFileDropTarget(FileEntry targetEntry)
    {
        HighlightFileDropTarget(ItemsList, targetEntry);
    }

    private void HighlightFileDropTarget(ListView listView, FileEntry targetEntry)
    {
        var item = listView.ItemContainerGenerator.ContainerFromItem(targetEntry) as ListViewItem;
        if (ReferenceEquals(_fileDropTargetItem, item))
        {
            return;
        }

        ClearFileDropHighlight();
        _fileDropTargetItem = item;
        if (_fileDropTargetItem is not null)
        {
            _fileDropTargetItem.Tag = FileDropTargetTag;
        }
    }

    private void ClearFileDropHighlight()
    {
        if (_fileDropTargetItem is not null && Equals(_fileDropTargetItem.Tag, FileDropTargetTag))
        {
            _fileDropTargetItem.ClearValue(FrameworkElement.TagProperty);
        }

        _fileDropTargetItem = null;
    }

    private void ClearFileDragStart()
    {
        _fileDragStartPoint = null;
        _fileDragStartEntry = null;
        _fileDragStartPane = null;
        _fileDragStartListView = null;
        _workspacePendingRangeSelectionStartPoint = null;
        _workspacePendingRangeSelectionClickEntry = null;
        _workspacePendingRangeSelectionStartAdditive = false;
        _workspacePendingRangeSelectionListView = null;
        _workspacePendingRangeSelectionPane = null;
        ClearRangeSelectionStart();
        _pendingSingleSelectionClickEntry = null;
        _pendingSingleSelectionClickPoint = null;
        _pendingSingleSelectionClickPane = null;
        _pendingSingleSelectionClickListView = null;
    }

    private void BeginFileDragStart(ListView sourceListView, FolderPane pane, FileEntry entry, Point startPoint)
    {
        _fileDragStartPoint = startPoint;
        _fileDragStartEntry = entry;
        _fileDragStartPane = pane;
        _fileDragStartListView = sourceListView;
    }

    private bool TryStartDrag(ListView sourceListView, FolderPane pane, MouseEventArgs e)
    {
        if (_fileDragStartPoint is not { } startPoint
            || _fileDragStartEntry is not { } dragEntry
            || !ReferenceEquals(_fileDragStartPane, pane)
            || !ReferenceEquals(_fileDragStartListView, sourceListView)
            || e.LeftButton != MouseButtonState.Pressed
            || pane.ActiveTabState is not { } state)
        {
            if (e.LeftButton != MouseButtonState.Pressed
                || pane.ActiveTabState is null)
            {
                ClearFileDragStart();
            }

            return false;
        }

        var position = e.GetPosition(sourceListView);
        if (Math.Abs(position.X - startPoint.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - startPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return false;
        }

        CancelPreviewExplicitMouseSelectionCandidateForDrag(
            sourceListView,
            pane,
            e,
            "file-drag-threshold");

        var isNormalPane = ReferenceEquals(pane, GetNormalFolderPane());
        if ((isNormalPane && _isLoading)
            || pane.IsLoading
            || IsRenameInteractionActive()
            || _selectionInteraction.IsSelecting
            || _scrollBehavior.IsAutoScrolling
            || !sourceListView.SelectedItems.Contains(dragEntry))
        {
            ClearFileDragStart();
            return false;
        }

        ClearPendingRenameClick();
        var tabOnlyDrag = SpecialLocationService.IsSpecialUri(state.CurrentPath);
        var dragItems = GetSelectedEntries(pane)
            .Where(entry => File.Exists(entry.FullPath) || Directory.Exists(entry.FullPath))
            .Where(entry => !tabOnlyDrag || entry.IsDirectory)
            .Select(entry => new FileDragItem(entry.FullPath, entry.Name, entry.IsDirectory, tabOnlyDrag))
            .ToList();
        if (dragItems.Count == 0)
        {
            ClearFileDragStart();
            return false;
        }

        StartFileDrag(sourceListView, dragItems);
        return true;
    }

    private void StartFileDrag(ListView sourceListView, IReadOnlyList<FileDragItem> dragItems)
    {
        try
        {
            PerfLog.WriteVerbose(
                $"file-drag-input inputSequenceId=none source=file-drag paneId={_fileDragStartPane?.Id ?? "null"} " +
                $"mouseDown=true dragCandidateCreated=true dragThresholdExceeded=true dragStarted=true " +
                $"explicitClickCanceled=true mouseUp=false previewRequested=false duplicateSuppressed=false handled=false itemCount={dragItems.Count}");
            var data = new DataObject(FileDragFormat, dragItems);
            if (!dragItems.Any(item => item.IsTabOnly))
            {
                var fileDropList = new StringCollection();
                foreach (var item in dragItems)
                {
                    fileDropList.Add(item.SourcePath);
                }

                data.SetFileDropList(fileDropList);
            }

            _isFileDragInProgress = true;
            _fileDragSourceSession = ActiveSession;
            DragDrop.DoDragDrop(sourceListView, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        finally
        {
            _isFileDragInProgress = false;
            _fileDragSourceSession = null;
            ClearFileDragStart();
            ClearFileDropHighlight();
            ClearFileTabHover();
            ClearWorkspacePaneSubTabHover();
            ClearMainTabHover();
            _ = ProcessPendingFolderWatchRefreshAsync();
            _ = ProcessPendingDriveListRefreshAsync();
        }
    }

    private void ClearRangeSelectionStart()
    {
        _rangeSelectionStartPoint = null;
        _rangeSelectionStartAdditive = false;
        ClearWorkspacePaneRangeSelection();
    }

    private void MutateItemsForLoad(Action action)
    {
        _isMutatingItemsForLoad = true;
        try
        {
            action();
        }
        finally
        {
            _isMutatingItemsForLoad = false;
        }
    }

    private void ClearPendingRenameClick()
    {
        _renameInteraction.ClearPendingClick();
    }

    private void CancelPendingRenameClick()
    {
        _renameInteraction.CancelPendingClick();
    }

    private bool IsRenameable(FileEntry entry)
    {
        if (SpecialLocationService.IsSpecialUri(entry.FullPath))
        {
            return false;
        }

        try
        {
            var dirName = Path.GetDirectoryName(entry.FullPath);
            if (string.IsNullOrEmpty(dirName))
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    private FolderPane? FindPaneContainingEntry(FileEntry entry)
    {
        if (ActiveSession is not { } session)
        {
            return null;
        }

        if (WorkspaceSplitGrid.Visibility == Visibility.Visible)
        {
            foreach (var pane in GetDisplayedWorkspacePanes())
            {
                if (pane.Items.Contains(entry))
                {
                    return pane;
                }
            }
        }
        else
        {
            var normalPane = GetNormalFolderPane();
            if (normalPane != null && normalPane.Items.Contains(entry))
            {
                return normalPane;
            }
        }

        return null;
    }

    private IList<FileEntry> GetPaneItems(FolderPane pane)
    {
        return IsWorkspaceDisplayPane(pane)
            ? pane.Items
            : _items;
    }

    private bool HasActiveRename()
    {
        if (_activeRenameEntry?.IsRenaming == true)
        {
            return true;
        }
        if (GetActiveFolderPane() is { } pane)
        {
            return _renameInteraction.HasActiveRename(GetPaneItems(pane));
        }
        return _renameInteraction.HasActiveRename(_items);
    }

    private bool IsRenameInteractionActive()
    {
        return _renameInteraction.IsCommitInProgress
            || _renameInteraction.IsCanceling
            || _activeRenameEntry?.IsRenaming == true;
    }

    private void ClearActiveRenameEntry(FileEntry entry)
    {
        if (ReferenceEquals(_activeRenameEntry, entry))
        {
            _activeRenameEntry = null;
            _activeRenamePane = null;
            _activeRenameTextBox = null;
            _activeRenameTextBoxMouseDown = false;
        }
    }

    private bool BlockIfRenameInProgress(string operation)
    {
        if (!HasActiveRename())
        {
            return false;
        }

        _performanceLogger.Write($"operation-blocked-rename operation={operation} path=\"{ActiveNavigation?.CurrentPath ?? ""}\"");
        return true;
    }

    private async Task OpenDirectoryInNewTabAsync(FileEntry entry)
    {
        if (!await EnsureActiveFolderReadyForOperationAsync("open-new-tab"))
        {
            return;
        }

        if (!entry.IsDirectory)
        {
            return;
        }

        if (!Directory.Exists(entry.FullPath))
        {
            StatusText.Text = _text.Get("OpenFailedMissing");
            return;
        }

        await CreateNewTabAsync(entry.FullPath, reuseExisting: true);
    }

    private async Task OpenParentAsync()
    {
        await _navigationController.OpenParentAsync();
    }

    private bool IsPathInDirectory(string path, string directory)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(directory))
        {
            return false;
        }
        try
        {
            var parent = Path.GetDirectoryName(path);
            return string.Equals(parent, directory, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void SelectItemInPaneByPath(FolderPane pane, string path, bool focus = true)
    {
        var paneItems = GetPaneItems(pane);
        var item = paneItems.FirstOrDefault(entry => string.Equals(entry.FullPath, path, StringComparison.OrdinalIgnoreCase));
        if (item is null)
        {
            return;
        }

        var listView = GetFolderPaneListView(pane);
        if (listView is not null)
        {
            using (SuppressPreviewForProgrammaticSelection("programmatic"))
            {
                listView.SelectedItem = item;
                listView.ScrollIntoView(item);
            }
            if (focus)
            {
                bool shouldFocus = true;
                if (Keyboard.FocusedElement is DependencyObject focusedElement)
                {
                    var focusedPane = GetWorkspacePaneFromSender(focusedElement);
                    if (focusedPane is not null && !string.Equals(focusedPane.Id, pane.Id, StringComparison.Ordinal))
                    {
                        shouldFocus = false;
                    }
                }
                if (shouldFocus)
                {
                    listView.Focus();
                }
            }
        }

        if (IsWorkspaceDisplayPane(pane))
        {
            SyncPaneSelectionFromListView(pane, listView!);
        }
        else
        {
            UpdateSelectedItemStatus();
        }
    }

    private void SelectItemByPath(string path)
    {
        SelectItemInPaneByPath(GetNormalFolderPane() ?? _primaryPaneGroup, path);
    }

    private void SelectItemsByPaths(IReadOnlyCollection<string> paths)
    {
        SelectItemsInPaneByPaths(GetNormalFolderPane() ?? _primaryPaneGroup, paths);
    }

    private async Task ApplySettingsAsync(AppSettings settings)
    {
        SaveColumnWidths();
        RememberPreviewPaneSize();
        SyncPreviewPaneSizeToSettings(settings);

        var prev = _settingsService.Settings;
        var previousTheme = prev.Theme;
        var previousCustomThemeName = prev.CustomThemeName;

        bool themeChanged = prev.Theme != settings.Theme
            || !string.Equals(prev.CustomThemeName, settings.CustomThemeName, StringComparison.OrdinalIgnoreCase);
        bool languageChanged = prev.Language != settings.Language;
        bool fontChanged = !string.Equals(prev.FontFamily, settings.FontFamily, StringComparison.OrdinalIgnoreCase)
            || Math.Abs(prev.FontSize - settings.FontSize) > 0.001;
        bool displayModeChanged = prev.DisplayMode != settings.DisplayMode;
        bool columnsChanged = !prev.VisibleColumns.SequenceEqual(settings.VisibleColumns, StringComparer.OrdinalIgnoreCase);
        bool sortFoldersFirstChanged = prev.SortFoldersFirst != settings.SortFoldersFirst;
        bool previewPlacementChanged = AppSettings.NormalizePreviewPanePlacement(prev.PreviewPanePlacement)
            != AppSettings.NormalizePreviewPanePlacement(settings.PreviewPanePlacement);

        var themeError = ThemeManager.Apply(this, settings.Theme, settings.CustomThemeName);
        if (themeError != null)
        {
            settings.Theme = previousTheme;
            settings.CustomThemeName = previousCustomThemeName;
            themeChanged = false;
        }

        // Check if we transition from not needing extra columns to needing extra columns
        bool prevRequiresExtra = prev.VisibleColumns.Any(ColumnLayoutService.RequiresExtraColumnMetadata);
        bool newRequiresExtra = settings.VisibleColumns.Any(ColumnLayoutService.RequiresExtraColumnMetadata);
        bool transitionToExtra = !prevRequiresExtra && newRequiresExtra;

        bool needsReload = prev.ShowHiddenFiles != settings.ShowHiddenFiles
            || prev.ShowSystemFiles != settings.ShowSystemFiles
            || languageChanged
            || transitionToExtra;

        await _settingsService.SaveAsync(settings);
        CurrentSubTabPlacement = _settingsService.Settings.SubTabPlacement;
        _columnLayout.UpdateSettings(_settingsService.Settings);
        if (languageChanged)
        {
            AppStrings.Configure(_settingsService.Settings.Language);
            ApplyLocalizedText();
        }
        if (fontChanged || displayModeChanged)
        {
            ApplyFontSettings();
        }
        if (previewPlacementChanged && !IsPreviewPaneTemporarilySuppressed)
        {
            ApplyPreviewPanePlacement();
        }
        if (columnsChanged || languageChanged)
        {
            ApplyColumnSettings();
        }

        if (WorkspaceSplitGrid.Visibility == Visibility.Visible && (columnsChanged || languageChanged || needsReload))
        {
            foreach (var pane in GetDisplayedWorkspacePanes())
            {
                if (columnsChanged || languageChanged)
                {
                    ApplyColumnSettingsToWorkspacePane(pane);
                }
                if (needsReload)
                {
                    await LoadFolderPaneItemsAsync(pane, restoreTrigger: "pane-load-complete");
                }
            }
        }

        if (ActiveTab is not { } activeTab || ActiveNavigation is not { } navigation)
        {
            return;
        }

        if (sortFoldersFirstChanged || languageChanged)
        {
            ApplyTabSort(activeTab);
        }
        SetNormalStatusText(themeError ?? _text.Get("SettingsSaved"));

        if (needsReload)
        {
            using (SuppressPreviewForProgrammaticSelection("reload"))
            {
                ItemsList.SelectedItems.Clear();
            }
            await RefreshItemsViewLayoutAsync();
            _performanceLogger.Write($"settings-apply-updates beforeReload updates={GetUpdateDiagnosticsStatus()}");
            await LoadFolderAsync(navigation.CurrentPath, targetTab: activeTab);
            await RefreshItemsViewLayoutAsync();
            _performanceLogger.Write($"settings-apply-updates afterReload updates={GetUpdateDiagnosticsStatus()}");
        }
        else if (themeChanged || fontChanged || displayModeChanged || columnsChanged || sortFoldersFirstChanged || languageChanged)
        {
            await RefreshItemsViewLayoutAsync();
        }
    }

    private void ItemsList_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (WorkspaceSplitGrid.Visibility != Visibility.Visible
            && GetNormalFolderPane() is { } pane
            && ActiveSession is { } session)
        {
            var oldPaneId = session.ActivePaneId;
            session.ActivePaneGroup = pane as WorkspacePaneGroup ?? session.ActivePaneGroup;
            session.ActivePaneId = pane.Id;
            WriteActivePaneRequestLog(
                "focus",
                oldPaneId,
                pane.Id,
                session.Id,
                _activeWorkspaceSession?.Id ?? "null",
                GetSelectedWorkspaceSession()?.Id ?? "null",
                accepted: true,
                "accepted");
        }
    }

    private const double SplitterGuardWidth = 6.0;

    private bool IsNearPaneSplitter(Point pointInListView, FrameworkElement listView)
    {
        if (listView.ActualWidth <= 0)
            return false;

        return pointInListView.X <= SplitterGuardWidth
            || pointInListView.X >= listView.ActualWidth - SplitterGuardWidth;
    }

    private void PrepareWorkspacePaneFileListLeftMouseDown(ListView listView, FolderPane pane, MouseButtonEventArgs e, bool activePaneChanged = false)
    {
        LogListViewClick(listView, pane, e, e.OriginalSource as DependencyObject);

        var position = e.GetPosition(listView);
        if (IsNearPaneSplitter(position, listView))
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        if (IsInsideActiveRenameTextBox(source))
        {
            ClearWorkspacePanePendingMouseInput();
            return;
        }

        var modifiers = Keyboard.Modifiers;
        var hasSelectionModifier = (modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != ModifierKeys.None;
        var hasControl = (modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        var hasShift = (modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
        var clickedEntry = FindVisualParent<ListViewItem>(source)?.DataContext as FileEntry;
        var dragEntry = GetWorkspacePaneDragEntryFromTextHitTarget(source);
        ClearFileDragStart();
        if (clickedEntry is not null && !IsInsideRenameTextBox(source))
        {
            BeginPreviewExplicitMouseSelectionCandidate(
                listView,
                pane,
                clickedEntry,
                position,
                dragEntry is not null);
        }

        if (clickedEntry is null)
        {
            if (TryClearFilterOnBackgroundDoubleClick(pane, e))
            {
                e.Handled = true;
                return;
            }
            if (e.ClickCount != 1
                || IsInsideScrollBar(source)
                || FindVisualParent<GridViewColumnHeader>(source) is not null)
            {
                return;
            }

            if (hasShift)
            {
                listView.Focus();
                return;
            }

            if (hasControl)
            {
                BeginPendingSelection(listView, pane, e.GetPosition(listView), additive: true);
                e.Handled = true;
                return;
            }

            if (!hasSelectionModifier)
            {
                BeginPendingSelection(listView, pane, e.GetPosition(listView), additive: false);
                e.Handled = true;
            }

            return;
        }

        if (dragEntry is null && clickedEntry is not null && !IsInsideScrollBar(source))
        {
            if (e.ClickCount == 1)
            {
                if (!hasShift)
                {
                    pane.SelectionAnchorEntry = clickedEntry;
                    _workspaceSelectionAnchorEntry = clickedEntry;
                }

                _workspacePendingRangeSelectionStartPoint = hasShift ? null : position;
                _workspacePendingRangeSelectionClickEntry = clickedEntry;
                _workspacePendingRangeSelectionStartAdditive = hasSelectionModifier;
                _workspacePendingRangeSelectionListView = listView;
                _workspacePendingRangeSelectionPane = pane;
                e.Handled = true;
                return;
            }
        }

        if (IsInsideScrollBar(source))
        {
            return;
        }

        if (dragEntry is not null)
        {
            if (!hasShift)
            {
                pane.SelectionAnchorEntry = dragEntry;
                _workspaceSelectionAnchorEntry = dragEntry;
            }
            BeginFileDragStart(listView, pane, dragEntry, position);

            if (e.ClickCount == 1 && listView.SelectedItems.Contains(dragEntry))
            {
                if (!hasSelectionModifier || (hasControl && !hasShift))
                {
                    _pendingSingleSelectionClickEntry = dragEntry;
                    _pendingSingleSelectionClickPoint = position;
                    _pendingSingleSelectionClickPane = pane;
                    _pendingSingleSelectionClickListView = listView;

                    if (!activePaneChanged
                        && !hasSelectionModifier
                        && (modifiers & ModifierKeys.Alt) == ModifierKeys.None
                        && GetFileEntryFromRenameHitTarget(source) is FileEntry renameEntry
                        && ReferenceEquals(renameEntry, dragEntry)
                        && listView.SelectedItems.Count == 1
                        && !dragEntry.IsRenaming)
                    {
                        _renameInteraction.SetPendingClick(dragEntry, position);
                    }
                    e.Handled = true;
                }
            }
        }

        if (e.ClickCount == 1
            && clickedEntry is not null
            && hasShift
            && !IsInsideRenameTextBox(source))
        {
            _workspacePendingRangeSelectionStartPoint = null;
            _workspacePendingRangeSelectionClickEntry = clickedEntry;
            _workspacePendingRangeSelectionStartAdditive = hasControl;
            _workspacePendingRangeSelectionListView = listView;
            _workspacePendingRangeSelectionPane = pane;
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 1
            && clickedEntry is not null
            && hasControl
            && !hasShift
            && !IsInsideRenameTextBox(source))
        {
            _pendingSingleSelectionClickEntry = clickedEntry;
            _pendingSingleSelectionClickPoint = position;
            _pendingSingleSelectionClickPane = pane;
            _pendingSingleSelectionClickListView = listView;
            e.Handled = true;
        }
    }

    private bool TryApplyWorkspacePanePendingSingleSelectionClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || sender is not ListView listView
            || _pendingSingleSelectionClickEntry is not { } entry
            || _pendingSingleSelectionClickPoint is not { } startPoint
            || _pendingSingleSelectionClickPane is not { } pane
            || !ReferenceEquals(_pendingSingleSelectionClickListView, listView)
            || !ReferenceEquals(listView.DataContext, pane)
            || !IsPaneOwnedByActiveWorkspaceSession(pane))
        {
            return false;
        }

        var currentPoint = e.GetPosition(listView);
        ClearFileDragStart();
        if (Math.Abs(currentPoint.X - startPoint.X) >= SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(currentPoint.Y - startPoint.Y) >= SystemParameters.MinimumVerticalDragDistance
            || !listView.Items.Contains(entry))
        {
            return false;
        }

        var modifiers = Keyboard.Modifiers;
        if ((modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            FileListSelectionHelper.ApplyControlSelection(listView, entry);
            pane.SelectionAnchorEntry = entry;
            _workspaceSelectionAnchorEntry = entry;
        }
        else
        {
            FileListSelectionHelper.ApplySingleSelection(listView, entry);
            pane.SelectionAnchorEntry = entry;
            _workspaceSelectionAnchorEntry = entry;
        }
        listView.Focus();
        SyncPaneSelectionFromListView(pane, listView);
        return true;
    }

    private static FileEntry? GetWorkspacePaneDragEntryFromTextHitTarget(DependencyObject? source)
    {
        if (FileListHitTestService.IsInsideFileNameHitTarget(source))
        {
            return FindVisualParent<ListViewItem>(source)?.DataContext as FileEntry;
        }

        return null;
    }

    private void WorkspacePaneFileList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is ListView previewListView
            && previewListView.DataContext is FolderPane previewPane)
        {
            CancelPreviewExplicitMouseSelectionCandidateForDrag(
                previewListView,
                previewPane,
                e,
                "workspace-pane-mouse-move");
        }

        if (HandleWorkspacePaneRangeSelectionMove(sender, e))
        {
            e.Handled = true;
            return;
        }

        if (sender is ListView listView
            && listView.DataContext is FolderPane pane
            && TryStartDrag(listView, pane, e))
        {
            e.Handled = true;
        }
    }

    private void BeginPendingSelection(ListView listView, FolderPane pane, Point startPoint, bool additive)
    {
        ClearFileDragStart();
        _workspaceRangeSelectionPane = pane;
        _workspaceRangeSelectionSession = new ListViewRangeSelectionSession(listView, startPoint, additive,
            rect => DrawWorkspacePaneRangeSelection(listView, rect));

        listView.Focus();
        EnsureWorkspaceRangeSelectionAdorner(listView);
        listView.CaptureMouse();
    }

    private bool HandleWorkspacePaneRangeSelectionMove(object sender, MouseEventArgs e)
    {
        if (sender is not ListView listView
            || listView.DataContext is not FolderPane pane
            || !IsPaneOwnedByActiveWorkspaceSession(pane))
        {
            return false;
        }

        if (_workspacePendingRangeSelectionStartPoint is { } pendingStart
            && ReferenceEquals(_workspacePendingRangeSelectionListView, listView)
            && ReferenceEquals(_workspacePendingRangeSelectionPane, pane))
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                ClearFileDragStart();
                return false;
            }

            var current = e.GetPosition(listView);
            if (Math.Abs(current.X - pendingStart.X) >= SystemParameters.MinimumHorizontalDragDistance
                || Math.Abs(current.Y - pendingStart.Y) >= SystemParameters.MinimumVerticalDragDistance)
            {
                var additive = _workspacePendingRangeSelectionStartAdditive;
                ClearFileDragStart();
                BeginPendingSelection(listView, pane, pendingStart, additive);
            }

            return true;
        }

        if (_workspaceRangeSelectionSession is null
            || !ReferenceEquals(_workspaceRangeSelectionSession.ListView, listView)
            || !ReferenceEquals(listView.DataContext, _workspaceRangeSelectionPane))
        {
            return false;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            CommitPendingSelection(listView, changedButton: MouseButton.Left);
            return true;
        }

        var currentPoint = e.GetPosition(listView);
        if (!_workspaceRangeSelectionSession.CheckMove(currentPoint))
        {
            return true;
        }

        _workspaceRangeSelectionSession.ApplySelection(currentPoint);
        return true;
    }

    private bool CommitPendingSelection(object sender, MouseButtonEventArgs e)
    {
        return CommitPendingSelection(sender, e.ChangedButton);
    }

    private bool CommitPendingSelection(object sender, MouseButton changedButton)
    {
        if (changedButton != MouseButton.Left
            || sender is not ListView listView
            || _workspaceRangeSelectionSession is null
            || !ReferenceEquals(_workspaceRangeSelectionSession.ListView, listView)
            || _workspaceRangeSelectionPane is not { } pane
            || !ReferenceEquals(listView.DataContext, pane)
            || !IsPaneOwnedByActiveWorkspaceSession(pane))
        {
            return false;
        }

        var moved = _workspaceRangeSelectionSession.Moved;
        if (!moved && !_workspaceRangeSelectionSession.Additive)
        {
            ClearSelectionForPane(pane, listView, updateStatus: false);
            pane.SelectionAnchorEntry = null;
        }
        else if (moved)
        {
            var anchorAfterRange = listView.SelectedItem as FileEntry
                ?? listView.SelectedItems.OfType<FileEntry>().FirstOrDefault();
            if (anchorAfterRange is not null)
            {
                pane.SelectionAnchorEntry = anchorAfterRange;
                _workspaceSelectionAnchorEntry = anchorAfterRange;
            }
        }

        if (listView.IsMouseCaptured)
        {
            listView.ReleaseMouseCapture();
        }

        ClearWorkspacePaneRangeSelection();
        SyncPaneSelectionFromListView(pane, listView);
        if (moved) CompletePreviewRangeSelection(pane);
        return true;
    }

    private void EnsureWorkspaceRangeSelectionAdorner(ListView listView)
    {
        if (_workspaceRangeSelectionAdorner is not null
            && ReferenceEquals(_workspaceRangeSelectionAdorner.AdornedElement, listView))
        {
            return;
        }

        ClearWorkspaceRangeSelectionAdorner();
        var layer = AdornerLayer.GetAdornerLayer(listView);
        if (layer is null)
        {
            return;
        }

        _workspaceRangeSelectionAdorner = new WorkspaceRangeSelectionAdorner(listView);
        _workspaceRangeSelectionAdornerLayer = layer;
        layer.Add(_workspaceRangeSelectionAdorner);
    }

    private void ClearWorkspaceRangeSelectionAdorner()
    {
        if (_workspaceRangeSelectionAdorner is not null
            && _workspaceRangeSelectionAdornerLayer is not null)
        {
            _workspaceRangeSelectionAdornerLayer.Remove(_workspaceRangeSelectionAdorner);
        }

        _workspaceRangeSelectionAdorner = null;
        _workspaceRangeSelectionAdornerLayer = null;
    }

    private static string? GetWorkspacePaneFileDropTargetDirectory(FolderPane pane, DragEventArgs e)
    {
        return pane.ActiveTabState is { } state
            ? GetFileDropTargetDirectory(state.CurrentPath, e)
            : null;
    }

    private FolderPane? FindWorkspacePaneById(string paneId)
    {
        return GetDisplayedWorkspacePanes().FirstOrDefault(pane => string.Equals(pane.Id, paneId, StringComparison.Ordinal));
    }





    private void WriteWorkspaceListViewDiagnostics(string eventName, ListView listView)
    {
        try
        {
            var pane = listView.DataContext as FolderPane;

            var owningSession = pane is null
                ? null
                : _workspaceSessions.FirstOrDefault(session =>
                    session.PaneGroups.Any(candidate =>
                        ReferenceEquals(candidate, pane)));

            var expectedPane = pane is null
                ? null
                : _activeWorkspaceSession?.PaneGroups.FirstOrDefault(candidate =>
                    string.Equals(
                        candidate.Id,
                        pane.Id,
                        StringComparison.Ordinal));

            var itemsSource = listView.ItemsSource;
            var dcPaneItems = pane?.FileList?.Items;
            var expectedItems = expectedPane?.FileList?.Items;

            WriteDiagLog(
                $"event={eventName} " +
                $"activeSessionId={_activeWorkspaceSession?.Id ?? "null"} " +
                $"dataContextOwningSessionId={owningSession?.Id ?? "not-found"} " +
                $"paneId={pane?.Id ?? "null"} " +
                $"paneHash={pane?.GetHashCode() ?? 0} " +
                $"expectedPaneHash={expectedPane?.GetHashCode() ?? 0} " +
                $"refEqualsDcExpected={ReferenceEquals(pane, expectedPane)} " +
                $"itemsSourceHash={itemsSource?.GetHashCode() ?? 0} " +
                $"dcPaneItemsHash={dcPaneItems?.GetHashCode() ?? 0} " +
                $"expectedItemsHash={expectedItems?.GetHashCode() ?? 0} " +
                $"refEqualsItemsDcPane={ReferenceEquals(itemsSource, dcPaneItems)} " +
                $"refEqualsItemsExpected={ReferenceEquals(itemsSource, expectedItems)} " +
                $"lvCount={listView.Items?.Count ?? -1} " +
                $"dcPaneCount={dcPaneItems?.Count ?? -1} " +
                $"expectedPaneCount={expectedItems?.Count ?? -1}");
        }
        catch (Exception ex)
        {
            try
            {
                WriteDiagLog($"event=workspace-listview-diag-error message=\"{ex.Message}\"");
            }
            catch { }
        }
    }

    private ListView? FindListViewForPane(FolderPane pane)
    {
        return FindVisualChildren<ListView>(WorkspaceSessionsHost)
            .FirstOrDefault(lv => ReferenceEquals(lv.DataContext, pane));
    }

    private void WorkspacePaneSubTabScroller_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(
            () => UpdateWorkspacePaneSubTabOverflowState(scrollViewer),
            DispatcherPriority.Loaded);
    }

    private void WorkspacePaneSubTabScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is ScrollViewer scrollViewer)
        {
            UpdateWorkspacePaneSubTabOverflowState(scrollViewer);
        }
    }

    private void WorkspacePaneSubTabScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is ScrollViewer scrollViewer)
        {
            UpdateWorkspacePaneSubTabOverflowState(scrollViewer);
        }
    }

    private static void UpdateWorkspacePaneSubTabOverflowState(ScrollViewer scrollViewer)
    {
        if (scrollViewer.DataContext is not FolderPane pane)
        {
            return;
        }

        const double offsetTolerance = 0.5;
        var offset = pane.SubTabIsVertical ? scrollViewer.VerticalOffset : scrollViewer.HorizontalOffset;
        var scrollableExtent = pane.SubTabIsVertical ? scrollViewer.ScrollableHeight : scrollViewer.ScrollableWidth;
        pane.UpdateSubTabOverflowState(
            offset > offsetTolerance,
            scrollableExtent - offset > offsetTolerance);
    }

    private void WorkspacePaneSubTabOverflowScrollButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FolderPane pane } button
            || button.CommandParameter is not string direction
            || FindSessionContainingPane(pane) is null
            || FindWorkspacePaneSubTabScroller(pane) is not { } scrollViewer)
        {
            return;
        }

        var isBackward = string.Equals(direction, "Backward", StringComparison.Ordinal);
        var viewport = pane.SubTabIsVertical ? scrollViewer.ViewportHeight : scrollViewer.ViewportWidth;
        var scrollableExtent = pane.SubTabIsVertical ? scrollViewer.ScrollableHeight : scrollViewer.ScrollableWidth;
        if (scrollableExtent <= 0)
        {
            return;
        }

        var delta = Math.Max(48, viewport * 0.7);
        if (pane.SubTabIsVertical)
        {
            var nextOffset = Math.Clamp(
                scrollViewer.VerticalOffset + (isBackward ? -delta : delta),
                0,
                scrollViewer.ScrollableHeight);
            scrollViewer.ScrollToVerticalOffset(nextOffset);
        }
        else
        {
            var nextOffset = Math.Clamp(
                scrollViewer.HorizontalOffset + (isBackward ? -delta : delta),
                0,
                scrollViewer.ScrollableWidth);
            scrollViewer.ScrollToHorizontalOffset(nextOffset);
        }

        UpdateWorkspacePaneSubTabOverflowState(scrollViewer);
        e.Handled = true;
    }

    private ScrollViewer? FindWorkspacePaneSubTabScroller(FolderPane pane)
    {
        return FindVisualChildren<ScrollViewer>(WorkspaceSessionsHost)
            .FirstOrDefault(scrollViewer =>
                ReferenceEquals(scrollViewer.DataContext, pane)
                && string.Equals(scrollViewer.Tag as string, "WorkspacePaneSubTabScroller", StringComparison.Ordinal));
    }

    private void UpdateFileListDragAutoScroll(
        FolderPane? pane,
        ListView listView,
        ScrollViewer? scrollViewer,
        DragEventArgs e)
    {
        if (pane is null
            || scrollViewer is null
            || GetFileOperationDragItems(e) is null
            || !ReferenceEquals(GetFolderPaneListView(pane), listView)
            || !ReferenceEquals(FindVisualChild<ScrollViewer>(listView), scrollViewer))
        {
            StopFileListDragAutoScroll();
            return;
        }

        var pointerPosition = e.GetPosition(listView);
        var direction = GetFileListDragAutoScrollDirection(listView, pointerPosition);
        if (direction == FileListDragAutoScrollDirection.None
            || scrollViewer.ScrollableHeight <= 0
            || (direction == FileListDragAutoScrollDirection.Up && scrollViewer.VerticalOffset <= 0.5)
            || (direction == FileListDragAutoScrollDirection.Down
                && scrollViewer.ScrollableHeight - scrollViewer.VerticalOffset <= 0.5))
        {
            StopFileListDragAutoScroll();
            return;
        }

        _fileListDragAutoScrollPane = pane;
        _fileListDragAutoScrollListView = listView;
        _fileListDragAutoScrollViewer = scrollViewer;
        _fileListDragAutoScrollPointerPosition = pointerPosition;
        _fileListDragAutoScrollDirection = direction;
        if (!_fileListDragAutoScrollTimer.IsEnabled)
        {
            _fileListDragAutoScrollTimer.Start();
        }
    }

    private static FileListDragAutoScrollDirection GetFileListDragAutoScrollDirection(
        ListView listView,
        Point pointerPosition)
    {
        if (listView.ActualHeight <= 0
            || pointerPosition.Y < 0
            || pointerPosition.Y > listView.ActualHeight)
        {
            return FileListDragAutoScrollDirection.None;
        }

        if (pointerPosition.Y <= FileListDragAutoScrollEdgeSize)
        {
            return FileListDragAutoScrollDirection.Up;
        }

        if (pointerPosition.Y >= listView.ActualHeight - FileListDragAutoScrollEdgeSize)
        {
            return FileListDragAutoScrollDirection.Down;
        }

        return FileListDragAutoScrollDirection.None;
    }

    private void FileListDragAutoScrollTimer_Tick(object? sender, EventArgs e)
    {
        var pane = _fileListDragAutoScrollPane;
        var listView = _fileListDragAutoScrollListView;
        var scrollViewer = _fileListDragAutoScrollViewer;
        var pointerPosition = _fileListDragAutoScrollPointerPosition;
        if (pane is null
            || listView is null
            || scrollViewer is null
            || pointerPosition is null
            || !listView.IsLoaded
            || !listView.IsVisible
            || !ReferenceEquals(GetFolderPaneListView(pane), listView)
            || !ReferenceEquals(FindVisualChild<ScrollViewer>(listView), scrollViewer))
        {
            StopFileListDragAutoScroll();
            return;
        }

        var direction = GetFileListDragAutoScrollDirection(listView, pointerPosition.Value);
        if (direction != _fileListDragAutoScrollDirection
            || direction == FileListDragAutoScrollDirection.None
            || scrollViewer.ScrollableHeight <= 0)
        {
            StopFileListDragAutoScroll();
            return;
        }

        var currentOffset = scrollViewer.VerticalOffset;
        var nextOffset = Math.Clamp(
            currentOffset + (direction == FileListDragAutoScrollDirection.Up
                ? -FileListDragAutoScrollStep
                : FileListDragAutoScrollStep),
            0,
            scrollViewer.ScrollableHeight);
        if (Math.Abs(nextOffset - currentOffset) <= 0.01)
        {
            StopFileListDragAutoScroll();
            return;
        }

        scrollViewer.ScrollToVerticalOffset(nextOffset);
        UpdateFileListDropTargetHighlightAtPosition(listView, pointerPosition.Value);
    }

    private void UpdateFileListDropTargetHighlightAtPosition(ListView listView, Point pointerPosition)
    {
        var hit = VisualTreeHelper.HitTest(listView, pointerPosition)?.VisualHit as DependencyObject;
        var item = FindVisualParent<ListViewItem>(hit);
        if (item?.DataContext is FileEntry { IsDirectory: true } entry
            && FileListHitTestService.IsInsideFileNameHitTarget(hit)
            && !string.IsNullOrWhiteSpace(entry.FullPath)
            && !SpecialLocationService.IsSpecialUri(entry.FullPath)
            && Directory.Exists(entry.FullPath))
        {
            ClearFileDropHighlight();
            HighlightFileDropTarget(listView, entry);
            return;
        }

        ClearFileDropHighlight();
    }

    private void StopFileListDragAutoScrollIfPointerOutside(ListView listView, DragEventArgs e)
    {
        if (!ReferenceEquals(_fileListDragAutoScrollListView, listView))
        {
            return;
        }

        var pointerPosition = e.GetPosition(listView);
        if (pointerPosition.X >= 0
            && pointerPosition.X <= listView.ActualWidth
            && pointerPosition.Y >= 0
            && pointerPosition.Y <= listView.ActualHeight)
        {
            return;
        }

        StopFileListDragAutoScroll();
    }

    private void StopFileListDragAutoScroll()
    {
        _fileListDragAutoScrollTimer.Stop();
        _fileListDragAutoScrollPane = null;
        _fileListDragAutoScrollListView = null;
        _fileListDragAutoScrollViewer = null;
        _fileListDragAutoScrollPointerPosition = null;
        _fileListDragAutoScrollDirection = FileListDragAutoScrollDirection.None;
    }

    private void UpdateWorkspacePaneSubTabAutoScroll(
        FolderPane pane,
        ListBox listBox,
        DragEventArgs e,
        SubTabAutoScrollDragKind dragKind)
    {
        if (dragKind == SubTabAutoScrollDragKind.None
            || FindWorkspacePaneSubTabScroller(pane) is not { } scrollViewer)
        {
            StopWorkspacePaneSubTabAutoScroll();
            return;
        }

        var pointerPosition = e.GetPosition(scrollViewer);
        var direction = GetWorkspacePaneSubTabAutoScrollDirection(pane, scrollViewer, pointerPosition);
        var scrollableExtent = pane.SubTabIsVertical ? scrollViewer.ScrollableHeight : scrollViewer.ScrollableWidth;
        var offset = pane.SubTabIsVertical ? scrollViewer.VerticalOffset : scrollViewer.HorizontalOffset;
        if (direction == SubTabAutoScrollDirection.None
            || scrollableExtent <= 0
            || (direction == SubTabAutoScrollDirection.Backward && offset <= 0.5)
            || (direction == SubTabAutoScrollDirection.Forward && scrollableExtent - offset <= 0.5))
        {
            StopWorkspacePaneSubTabAutoScroll();
            return;
        }

        _subTabAutoScrollPane = pane;
        _subTabAutoScrollViewer = scrollViewer;
        _subTabAutoScrollListBox = listBox;
        _subTabAutoScrollPointerPosition = pointerPosition;
        _subTabAutoScrollDirection = direction;
        _subTabAutoScrollDragKind = dragKind;
        if (!_subTabAutoScrollTimer.IsEnabled)
        {
            _subTabAutoScrollTimer.Start();
        }
    }

    private static SubTabAutoScrollDirection GetWorkspacePaneSubTabAutoScrollDirection(
        FolderPane pane,
        ScrollViewer scrollViewer,
        Point pointerPosition)
    {
        if (pane.SubTabIsVertical)
        {
            if (pointerPosition.Y <= SubTabAutoScrollEdgeSize)
            {
                return SubTabAutoScrollDirection.Backward;
            }

            if (pointerPosition.Y >= scrollViewer.ActualHeight - SubTabAutoScrollEdgeSize)
            {
                return SubTabAutoScrollDirection.Forward;
            }

            return SubTabAutoScrollDirection.None;
        }

        if (pointerPosition.X <= SubTabAutoScrollEdgeSize)
        {
            return SubTabAutoScrollDirection.Backward;
        }

        if (pointerPosition.X >= scrollViewer.ActualWidth - SubTabAutoScrollEdgeSize)
        {
            return SubTabAutoScrollDirection.Forward;
        }

        return SubTabAutoScrollDirection.None;
    }

    private void SubTabAutoScrollTimer_Tick(object? sender, EventArgs e)
    {
        var pane = _subTabAutoScrollPane;
        var scrollViewer = _subTabAutoScrollViewer;
        var listBox = _subTabAutoScrollListBox;
        var pointerPosition = _subTabAutoScrollPointerPosition;
        if (pane is null
            || scrollViewer is null
            || listBox is null
            || pointerPosition is null
            || !ReferenceEquals(FindWorkspacePaneSubTabScroller(pane), scrollViewer))
        {
            StopWorkspacePaneSubTabAutoScroll();
            return;
        }

        var direction = GetWorkspacePaneSubTabAutoScrollDirection(pane, scrollViewer, pointerPosition.Value);
        var scrollableExtent = pane.SubTabIsVertical ? scrollViewer.ScrollableHeight : scrollViewer.ScrollableWidth;
        var currentOffset = pane.SubTabIsVertical ? scrollViewer.VerticalOffset : scrollViewer.HorizontalOffset;
        if (direction != _subTabAutoScrollDirection
            || direction == SubTabAutoScrollDirection.None
            || scrollableExtent <= 0)
        {
            StopWorkspacePaneSubTabAutoScroll();
            return;
        }

        var nextOffset = Math.Clamp(
            currentOffset + (direction == SubTabAutoScrollDirection.Backward ? -SubTabAutoScrollStep : SubTabAutoScrollStep),
            0,
            scrollableExtent);
        if (Math.Abs(nextOffset - currentOffset) <= 0.01)
        {
            StopWorkspacePaneSubTabAutoScroll();
            return;
        }

        if (pane.SubTabIsVertical)
        {
            scrollViewer.ScrollToVerticalOffset(nextOffset);
        }
        else
        {
            scrollViewer.ScrollToHorizontalOffset(nextOffset);
        }

        UpdateWorkspacePaneSubTabOverflowState(scrollViewer);
        UpdateWorkspacePaneSubTabAutoScrollInsertIndicator(pane, listBox, scrollViewer, pointerPosition.Value, _subTabAutoScrollDragKind);
    }

    private void StopWorkspacePaneSubTabAutoScroll()
    {
        _subTabAutoScrollTimer.Stop();
        _subTabAutoScrollPane = null;
        _subTabAutoScrollViewer = null;
        _subTabAutoScrollListBox = null;
        _subTabAutoScrollPointerPosition = null;
        _subTabAutoScrollDirection = SubTabAutoScrollDirection.None;
        _subTabAutoScrollDragKind = SubTabAutoScrollDragKind.None;
    }

    private void WorkspacePaneSubTabAutoScroll_QueryContinueDrag(object sender, QueryContinueDragEventArgs e)
    {
        if (e.Action is DragAction.Cancel or DragAction.Drop)
        {
            StopFileListDragAutoScroll();
            StopWorkspacePaneSubTabAutoScroll();
            if (e.Action == DragAction.Cancel)
            {
                HideTabInsertIndicator();
            }
        }
    }

    private void MainWindow_Deactivated(object? sender, EventArgs e)
    {
        StopFileListDragAutoScroll();
        StopWorkspacePaneSubTabAutoScroll();
        HideTabInsertIndicator();
    }

    private void WorkspacePaneSubTabBar_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer
            || scrollViewer.DataContext is not FolderPane pane
            || pane.SubTabIsVertical
            || scrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        var nextOffset = Math.Clamp(
            scrollViewer.HorizontalOffset - e.Delta,
            0,
            scrollViewer.ScrollableWidth);
        scrollViewer.ScrollToHorizontalOffset(nextOffset);
        e.Handled = true;
    }

    private bool TryGetWorkspacePaneSubTabBarTarget(
        object sender,
        out ListBox listBox,
        out FolderPane pane)
    {
        if (sender is ListBox { DataContext: FolderPane listPane } directListBox
            && FindSessionContainingPane(listPane) is not null)
        {
            listBox = directListBox;
            pane = listPane;
            return true;
        }

        if (sender is FrameworkElement { DataContext: FolderPane hostPane } host
            && FindVisualChild<ListBox>(host) is { DataContext: FolderPane hostListPane } hostListBox
            && ReferenceEquals(hostPane, hostListPane)
            && FindSessionContainingPane(hostPane) is not null)
        {
            listBox = hostListBox;
            pane = hostPane;
            return true;
        }

        listBox = null!;
        pane = null!;
        return false;
    }

    private static bool IsWorkspacePaneSubTabBarBackgroundInput(DependencyObject? source)
    {
        return FindVisualParent<ListBox>(source) is null
            && FindVisualParent<Button>(source) is null
            && FindVisualParent<ScrollBar>(source) is null;
    }

    private async void WorkspacePaneSubTabBar_Drop(object sender, DragEventArgs e)
    {
        StopWorkspacePaneSubTabAutoScroll();
        ClearWorkspacePaneSubTabHover();
        HideTabInsertIndicator();
        if (TryGetWorkspacePaneSubTabBarTarget(sender, out var listBox, out var targetPane))
        {
            if (CanDropSubTab(targetPane, e) && e.Data.GetDataPresent(TabDragFormat))
            {
                var draggedSession = e.Data.GetData(TabDragFormat) as WorkspaceSession;
                if (draggedSession is not null
                    && !draggedSession.IsWorkspace
                    && draggedSession.PaneGroups.Count == 1
                    && draggedSession.PaneGroups[0].Tabs.Count == 1
                    && _workspaceSessions.Count > 1)
                {
                    var targetIndex = GetWorkspacePaneSubTabDragInsertDropTarget(listBox, targetPane, e).InsertIndex;
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                    await DemoteMainTabToSubTabAsync(draggedSession, targetPane, targetIndex);
                }
                return;
            }

            if (CanDropSubTab(targetPane, e)
                && _draggedSubTab is { } draggedTab
                && _draggedSubTabPane is WorkspacePaneGroup sourcePane
                && targetPane is WorkspacePaneGroup targetPaneGroup
                && FindSessionContainingPane(sourcePane) is { } sourceSession
                && FindSessionContainingPane(targetPaneGroup) is { } targetSession)
            {
                var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
                var targetTab = targetItem?.DataContext as FolderTab;
                if (ReferenceEquals(draggedTab, targetTab))
                {
                    e.Effects = DragDropEffects.None;
                    e.Handled = true;
                    return;
                }

                var targetIndex = GetWorkspacePaneSubTabDragInsertDropTarget(listBox, targetPane, e).InsertIndex;
                var isCopy = (e.KeyStates & DragDropKeyStates.ControlKey) == DragDropKeyStates.ControlKey;
                e.Effects = isCopy ? DragDropEffects.Copy : DragDropEffects.Move;
                e.Handled = true;

                if (isCopy)
                {
                    if (await CopySubTabToPane(sourceSession, sourcePane, draggedTab, targetSession, targetPaneGroup, targetIndex, listBox))
                    {
                        _performanceLogger.Write($"workspace-subtab-drop-copy sourceSessionId=\"{sourceSession.Id}\" targetSessionId=\"{targetSession.Id}\" sourcePaneId=\"{sourcePane.Id}\" targetPaneId=\"{targetPane.Id}\" tabId=\"{draggedTab.Id}\" targetIndex={targetIndex}");
                    }
                }
                else
                {
                    if (await MoveSubTabToPane(sourceSession, sourcePane, draggedTab, targetSession, targetPaneGroup, targetIndex, listBox))
                    {
                        _performanceLogger.Write($"workspace-subtab-drop-move sourceSessionId=\"{sourceSession.Id}\" targetSessionId=\"{targetSession.Id}\" sourcePaneId=\"{sourcePane.Id}\" targetPaneId=\"{targetPane.Id}\" tabId=\"{draggedTab.Id}\" targetIndex={targetIndex}");
                    }
                }
                return;
            }

            if (GetWorkspacePaneSubTabFolderDropPath(e) is { } folderPath)
            {
                var insertTarget = GetWorkspacePaneSubTabInsertDropTarget(listBox, targetPane, e);
                if (insertTarget.IsInsert)
                {
                    e.Effects = DragDropEffects.Link;
                    await CreateWorkspacePaneSubTabAtAsync(targetPane, folderPath, insertTarget.InsertIndex);
                    _performanceLogger.Write($"workspace-subtab-folder-drop-at paneId=\"{targetPane.Id}\" path=\"{folderPath}\" index={insertTarget.InsertIndex}");
                }
                else
                {
                    e.Effects = DragDropEffects.None;
                }
                e.Handled = true;
                return;
            }

            if (GetWorkspacePaneSubTabFileDropTarget(e) is { } fileDropTarget)
            {
                var dragItems = GetFileOperationDragItems(e);
                var targetDirectory = fileDropTarget.Navigation.CurrentPath;
                var operationKind = GetFileDropOperationKind(e, targetDirectory);
                if (dragItems is null || !CanDropFileItems(dragItems, targetDirectory, operationKind))
                {
                    e.Effects = DragDropEffects.None;
                    e.Handled = true;
                    return;
                }

                e.Effects = operationKind == PendingFileOperationKind.Copy
                    ? DragDropEffects.Copy
                    : DragDropEffects.Move;
                e.Handled = true;
                var transferItems = dragItems
                    .Select(item => new FileTransferItem(item.SourcePath, item.Name, item.IsDirectory))
                    .ToList();
                await ExecuteFileTransferAsync(
                    transferItems,
                    targetDirectory,
                    operationKind,
                    refreshActiveFolder: true,
                    refreshTab: fileDropTarget,
                    confirmNonSelfCopy: IsExplicitCopyDrop(e),
                    refreshPane: targetPane);
                return;
            }
        }

        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private static bool IsWorkspacePaneSubTabHoverDrag(DragEventArgs e)
    {
        return e.Data.GetDataPresent(FileDragFormat)
            || e.Data.GetDataPresent(BreadcrumbFolderDragFormat)
            || e.Data.GetDataPresent(DataFormats.FileDrop);
    }

    private static FolderTab? GetWorkspacePaneSubTabFileDropTarget(DragEventArgs e)
    {
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is not FolderTab tab
            || GetFileOperationDragItems(e) is null
            || SpecialLocationService.IsSpecialUri(tab.Navigation.CurrentPath)
            || !Directory.Exists(tab.Navigation.CurrentPath))
        {
            return null;
        }

        return tab;
    }

    private bool CanDropSubTab(FolderPane pane, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(TabDragFormat))
        {
            var targetSession = FindSessionContainingPane(pane);
            return GetMainTabDemotionTarget(e, targetSession, pane) is not null;
        }

        if (e.Data.GetDataPresent(SubTabDragFormat) && _draggedSubTab is not null && _draggedSubTabPane is not null)
        {
            var sourceSession = FindSessionContainingPane(_draggedSubTabPane);
            var targetSession = FindSessionContainingPane(pane);
            var isCopy = (e.KeyStates & DragDropKeyStates.ControlKey) == DragDropKeyStates.ControlKey;
            if (sourceSession is null
                || targetSession is null
                || !_draggedSubTabPane.Tabs.Contains(_draggedSubTab)
                || (!isCopy && targetSession.PaneGroups
                    .SelectMany(candidate => candidate.Tabs)
                    .Any(tab => !ReferenceEquals(tab, _draggedSubTab)
                        && string.Equals(tab.Id, _draggedSubTab.Id, StringComparison.Ordinal))))
            {
                return false;
            }

            if (ReferenceEquals(pane, _draggedSubTabPane))
            {
                return pane.Tabs.Count > 1 || isCopy;
            }
            return true;
        }

        return false;
    }

    private WorkspaceSession? FindSessionContainingPane(FolderPane pane)
    {
        return _workspaceSessions.FirstOrDefault(session =>
            session.PaneGroups.Any(candidate => ReferenceEquals(candidate, pane)));
    }

    private MainTabDemotionTarget? GetMainTabDemotionTarget(
        DragEventArgs e,
        WorkspaceSession? targetSession,
        FolderPane? explicitPane = null)
    {
        if (!e.Data.GetDataPresent(TabDragFormat)
            || e.Data.GetData(TabDragFormat) is not WorkspaceSession draggedSession
            || targetSession is null
            || ReferenceEquals(draggedSession, targetSession)
            || _workspaceSessions.Count <= 1
            || draggedSession.IsWorkspace
            || draggedSession.PaneGroups.Count != 1
            || draggedSession.PaneGroups[0].Tabs.Count != 1
            || ResolveMainTabDemotionPane(targetSession, explicitPane) is not { } targetPane)
        {
            return null;
        }

        return new MainTabDemotionTarget(draggedSession, targetPane);
    }

    private static FolderPane? ResolveMainTabDemotionPane(
        WorkspaceSession targetSession,
        FolderPane? explicitPane)
    {
        if (explicitPane is not null
            && targetSession.PaneGroups.Any(pane => ReferenceEquals(pane, explicitPane)))
        {
            return explicitPane;
        }

        if (targetSession.PaneGroups.Count == 1)
        {
            return targetSession.PaneGroups[0];
        }

        return targetSession.ActivePaneGroup
            ?? targetSession.PaneGroups.FirstOrDefault(pane =>
                string.Equals(pane.Id, targetSession.ActivePaneId, StringComparison.OrdinalIgnoreCase))
            ?? targetSession.PaneGroups.FirstOrDefault();
    }

    private static string? GetWorkspacePaneSubTabFolderDropPath(DragEventArgs e)
    {
        if (GetSingleExistingDirectoryDropPath(e) is not { } directoryPath)
        {
            return null;
        }

        return directoryPath;
    }

    private TabInsertDropTarget GetWorkspacePaneSubTabInsertDropTarget(
        ListBox listBox,
        FolderPane pane,
        DragEventArgs e)
    {
        var orientation = pane.SubTabDragOrientation;
        var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (targetItem is not null && targetItem.DataContext is FolderTab targetTab)
        {
            var targetIndex = pane.Tabs.IndexOf(targetTab);
            if (targetIndex < 0)
            {
                return TabInsertDropTarget.None;
            }

            var zone = GetTabDropZone(targetItem, e.GetPosition(targetItem), orientation);
            if (zone == TabDropZone.Center)
            {
                return new TabInsertDropTarget(false, targetIndex, zone, targetItem, orientation);
            }

            var insertIndex = zone == TabDropZone.Before ? targetIndex : targetIndex + 1;
            return new TabInsertDropTarget(true, insertIndex, zone, targetItem, orientation);
        }

        return new TabInsertDropTarget(true, pane.Tabs.Count, TabDropZone.After, GetLastSubTabItem(listBox, pane), orientation);
    }

    private TabInsertDropTarget GetWorkspacePaneSubTabDragInsertDropTarget(
        ListBox listBox,
        FolderPane pane,
        DragEventArgs e)
    {
        var orientation = pane.SubTabDragOrientation;
        var targetItem = FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (targetItem is not null && targetItem.DataContext is FolderTab targetTab)
        {
            var targetIndex = pane.Tabs.IndexOf(targetTab);
            if (targetIndex < 0)
            {
                return TabInsertDropTarget.None;
            }

            var insertAfterTarget = IsMouseAfterMiddle(targetItem, e.GetPosition(targetItem), orientation);
            return new TabInsertDropTarget(
                true,
                insertAfterTarget ? targetIndex + 1 : targetIndex,
                insertAfterTarget ? TabDropZone.After : TabDropZone.Before,
                targetItem,
                orientation);
        }

        return new TabInsertDropTarget(true, pane.Tabs.Count, TabDropZone.After, GetLastSubTabItem(listBox, pane), orientation);
    }

    private void UpdateWorkspacePaneSubTabAutoScrollInsertIndicator(
        FolderPane pane,
        ListBox listBox,
        ScrollViewer scrollViewer,
        Point pointerPosition,
        SubTabAutoScrollDragKind dragKind)
    {
        if (!ReferenceEquals(listBox.DataContext, pane)
            || !ReferenceEquals(FindWorkspacePaneSubTabScroller(pane), scrollViewer))
        {
            return;
        }

        var listBoxPosition = scrollViewer.TranslatePoint(pointerPosition, listBox);
        var insertTarget = dragKind switch
        {
            SubTabAutoScrollDragKind.SubTab => GetWorkspacePaneSubTabDragInsertDropTargetAtPosition(listBox, pane, listBoxPosition),
            SubTabAutoScrollDragKind.Folder => GetWorkspacePaneSubTabInsertDropTargetAtPosition(listBox, pane, listBoxPosition),
            _ => TabInsertDropTarget.None
        };

        if (insertTarget.IsInsert)
        {
            ShowTabInsertIndicator(listBox, insertTarget);
        }
        else
        {
            HideTabInsertIndicator();
        }
    }

    private TabInsertDropTarget GetWorkspacePaneSubTabInsertDropTargetAtPosition(
        ListBox listBox,
        FolderPane pane,
        Point listBoxPosition)
    {
        var orientation = pane.SubTabDragOrientation;
        var targetItem = GetWorkspacePaneSubTabItemAtPosition(listBox, listBoxPosition);
        if (targetItem is not null && targetItem.DataContext is FolderTab targetTab)
        {
            var targetIndex = pane.Tabs.IndexOf(targetTab);
            if (targetIndex < 0)
            {
                return TabInsertDropTarget.None;
            }

            var zone = GetTabDropZone(targetItem, listBox.TranslatePoint(listBoxPosition, targetItem), orientation);
            if (zone == TabDropZone.Center)
            {
                return new TabInsertDropTarget(false, targetIndex, zone, targetItem, orientation);
            }

            var insertIndex = zone == TabDropZone.Before ? targetIndex : targetIndex + 1;
            return new TabInsertDropTarget(true, insertIndex, zone, targetItem, orientation);
        }

        return new TabInsertDropTarget(true, pane.Tabs.Count, TabDropZone.After, GetLastSubTabItem(listBox, pane), orientation);
    }

    private TabInsertDropTarget GetWorkspacePaneSubTabDragInsertDropTargetAtPosition(
        ListBox listBox,
        FolderPane pane,
        Point listBoxPosition)
    {
        var orientation = pane.SubTabDragOrientation;
        var targetItem = GetWorkspacePaneSubTabItemAtPosition(listBox, listBoxPosition);
        if (targetItem is not null && targetItem.DataContext is FolderTab targetTab)
        {
            var targetIndex = pane.Tabs.IndexOf(targetTab);
            if (targetIndex < 0)
            {
                return TabInsertDropTarget.None;
            }

            var insertAfterTarget = IsMouseAfterMiddle(targetItem, listBox.TranslatePoint(listBoxPosition, targetItem), orientation);
            return new TabInsertDropTarget(
                true,
                insertAfterTarget ? targetIndex + 1 : targetIndex,
                insertAfterTarget ? TabDropZone.After : TabDropZone.Before,
                targetItem,
                orientation);
        }

        return new TabInsertDropTarget(true, pane.Tabs.Count, TabDropZone.After, GetLastSubTabItem(listBox, pane), orientation);
    }

    private static ListBoxItem? GetWorkspacePaneSubTabItemAtPosition(ListBox listBox, Point listBoxPosition)
    {
        return listBox.InputHitTest(listBoxPosition) is DependencyObject hit
            ? FindVisualParent<ListBoxItem>(hit)
            : null;
    }

    private static FrameworkElement? GetLastSubTabItem(ListBox listBox, FolderPane pane)
    {
        for (var index = pane.Tabs.Count - 1; index >= 0; index--)
        {
            if (listBox.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement item)
            {
                return item;
            }
        }

        return null;
    }

    private int GetSubTabDropTargetIndex(DragEventArgs e, FolderPane pane)
    {
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject) is not { } targetItem
            || targetItem.DataContext is not FolderTab targetTab)
        {
            var isDifferentPane = _draggedSubTabPane is not null && !ReferenceEquals(pane, _draggedSubTabPane);
            var defaultIndex = isDifferentPane ? pane.Tabs.Count : Math.Max(0, pane.Tabs.Count - 1);
            return Math.Clamp(defaultIndex, 0, pane.Tabs.Count);
        }

        var targetIndex = pane.Tabs.IndexOf(targetTab);
        if (targetIndex < 0)
        {
            var isDifferentPane = _draggedSubTabPane is not null && !ReferenceEquals(pane, _draggedSubTabPane);
            var defaultIndex = isDifferentPane ? pane.Tabs.Count : Math.Max(0, pane.Tabs.Count - 1);
            return Math.Clamp(defaultIndex, 0, pane.Tabs.Count);
        }

        var insertAfterTarget = e.GetPosition(targetItem).X > targetItem.ActualWidth / 2;
        var targetMoveIndex = insertAfterTarget ? targetIndex + 1 : targetIndex;

        var isCopy = (e.KeyStates & DragDropKeyStates.ControlKey) == DragDropKeyStates.ControlKey;
        if (!isCopy)
        {
            var sourceIndex = _draggedSubTab is { } draggedTab ? pane.Tabs.IndexOf(draggedTab) : -1;
            if (sourceIndex >= 0 && sourceIndex < targetMoveIndex)
            {
                targetMoveIndex--;
            }
        }

        return Math.Clamp(targetMoveIndex, 0, pane.Tabs.Count);
    }

    private async Task PromoteSubTabToMainTabAsync(FolderPane pane, FolderTab tab, int targetInsertIndex = -1)
    {
        if (_activeWorkspaceSession is not { } session)
        {
            return;
        }

        SaveActiveTabViewState();

        // 1. Remove the subtab from its original pane
        var wasActiveInSource = string.Equals(pane.SelectedTabId, tab.Id, StringComparison.Ordinal);
        var removedIndex = pane.Tabs.IndexOf(tab);
        pane.Tabs.Remove(tab);

        // 2. Fallback tab handling or pane deletion if the original pane becomes empty
        if (pane.Tabs.Count == 0)
        {
            if (session.PaneGroups.Count > 1)
            {
                CloseWorkspacePane(pane);
            }
            else
            {
                var fallbackPath = session.RootPath;
                var newTabId = $"tab_{Guid.NewGuid().ToString("N").Substring(0, 8)}";
                var state = session.GetOrCreateTabState(pane.Id, fallbackPath, FileDisplayMode.Details, "Name", true, id: newTabId);
                var fallbackTab = new FolderTab(fallbackPath, newTabId, FileDisplayMode.Details, state);
                pane.Tabs.Add(fallbackTab);
                pane.SelectedTabId = fallbackTab.Id;
                pane.ResolveTabHeaders();
                pane.RefreshDisplay();
            }
        }
        else
        {
            if (wasActiveInSource)
            {
                var fallbackIndex = Math.Clamp(removedIndex, 0, pane.Tabs.Count - 1);
                pane.SelectedTabId = pane.Tabs[fallbackIndex].Id;
            }
            pane.ResolveTabHeaders();
            pane.RefreshDisplay();
        }

        if (wasActiveInSource && pane.Tabs.Count > 0)
        {
            await LoadFolderPaneItemsAsync(pane, restoreTrigger: "subtab-selection-changed");
        }

        // 3. Remove tab's state from the original session dictionary
        session.UnregisterTabState(tab.Id, pane.Id);

        // 4. Create new single pane session using WorkspaceController
        var newSession = CreateSinglePaneSession(tab);

        // 5. Update the PaneId of the moved tab's state to "primary"
        tab.State.PaneId = "primary";

        // 6. Register tab states in the new session
        newSession.RegisterTabState(tab.State);
        var representativeTab = newSession.Tabs.FirstOrDefault();
        if (representativeTab is not null)
        {
            newSession.RegisterTabState(representativeTab.State);
        }

        // 7. Add new session to _workspaceSessions at calculated index and switch to it
        _isSwitchingTabs = true;
        try
        {
            if (targetInsertIndex >= 0)
            {
                var clampedIndex = Math.Clamp(targetInsertIndex, 0, _workspaceSessions.Count);
                _workspaceSessions.Insert(clampedIndex, newSession);
            }
            else
            {
                _workspaceSessions.Add(newSession);
            }
            _activeWorkspaceSession = newSession;
            UpdateActiveWorkspaceSessionUi(newSession);
            ApplyWorkspaceSessionToFolderTabs();
            RefreshWorkspaceDisplayPanes();
            SelectWorkspaceSession(newSession);
        }
        finally
        {
            _isSwitchingTabs = false;
        }


        // 8. Capture local state and restore
        _workspaceLocalState.Capture(markDirty: true, reason: "tabs");
        UpdateFolderWatchForOpenTabs();
        UpdateWindowTitle();
        await RestoreActiveTabAsync();
        ScheduleSessionSave("promote-subtab");
    }

    private async Task DemoteMainTabToSubTabAsync(WorkspaceSession draggedSession, FolderPane targetPane, int targetIndex)
    {
        var targetSession = FindSessionContainingPane(targetPane);
        if (targetSession is null
            || ReferenceEquals(targetSession, draggedSession)
            || _workspaceSessions.Count <= 1
            || draggedSession.IsWorkspace)
        {
            return;
        }

        if (draggedSession.PaneGroups.Count != 1 || draggedSession.PaneGroups[0].Tabs.Count != 1)
        {
            return;
        }

        var sourcePane = draggedSession.PaneGroups[0];
        var tab = sourcePane.Tabs[0];

        SaveActiveTabViewState();

        var clampedIndex = Math.Clamp(targetIndex, 0, targetPane.Tabs.Count);
        var oldPaneId = tab.State.PaneId;

        // Unregister from the dragged session
        draggedSession.UnregisterTabState(tab.Id, sourcePane.Id);

        // Update PaneId to targetPane.Id
        tab.State.PaneId = targetPane.Id;

        // Register tab state in the target session
        targetSession.RegisterTabState(tab.State);

        bool addedSuccessfully = false;
        try
        {
            targetPane.Tabs.Insert(clampedIndex, tab);
            targetPane.SelectedTabId = tab.Id;
            targetPane.ResolveTabHeaders();
            targetPane.RefreshDisplay();
            addedSuccessfully = true;
        }
        catch (Exception ex)
        {
            _performanceLogger.Write($"demote-insert-failed error=\"{ex.Message}\"");
        }

        if (!addedSuccessfully)
        {
            // Roll back
            tab.State.PaneId = oldPaneId;
            targetSession.UnregisterTabState(tab.Id, targetPane.Id);
            draggedSession.RegisterTabState(tab.State);
            return;
        }

        var closeResult = _workspaceController.CloseSession(_workspaceSessions, _activeWorkspaceSession, draggedSession);
        if (!closeResult.Success)
        {
            // Roll back insertion and registration
            try
            {
                targetPane.Tabs.Remove(tab);
                targetPane.ResolveTabHeaders();
                targetPane.RefreshDisplay();
            }
            catch { }
            tab.State.PaneId = oldPaneId;
            targetSession.UnregisterTabState(tab.Id, targetPane.Id);
            draggedSession.RegisterTabState(tab.State);
            return;
        }

        _isSwitchingTabs = true;
        try
        {
            _workspaceSessions.Remove(draggedSession);
            await ReconcileWorkspaceSessionsAfterMutationAsync(
                "demote-main-tab",
                targetSession,
                [draggedSession.Id]);
        }
        finally
        {
            _isSwitchingTabs = false;
        }

        targetPane.SelectedTabId = tab.Id;
        targetSession.ActivePaneId = targetPane.Id;
        if (targetPane is WorkspacePaneGroup wpg)
        {
            targetSession.ActivePaneGroup = wpg;
        }

        _workspaceLocalState.Capture(markDirty: true, reason: "tabs");
        UpdateFolderWatchForOpenTabs();
        UpdateWindowTitle();
        await RestoreActiveTabAsync();
        ScheduleSessionSave("demote-main-tab");
    }

    private void ToggleWorkspacePaneSubTabLock(FolderPane pane, FolderTab tab)
    {
        tab.SetFolderLocked(!tab.IsFolderLocked);
        pane.ResolveTabHeaders();
        pane.RefreshDisplay();
    }

    private static FolderPane? GetWorkspacePaneFromMenuItem(object sender)
    {
        if (sender is MenuItem menuItem)
        {
            if (menuItem.CommandParameter is FolderPane commandPane)
            {
                return commandPane;
            }

            DependencyObject? current = menuItem;
            while (current is not null)
            {
                if (current is ContextMenu contextMenu)
                {
                    if (contextMenu.Tag is FolderPane contextPane)
                    {
                        return contextPane;
                    }

                    if (contextMenu.PlacementTarget is FrameworkElement { Tag: FolderPane placementPane })
                    {
                        return placementPane;
                    }

                    if (contextMenu.PlacementTarget is DependencyObject placementTarget)
                    {
                        return GetWorkspacePaneFromSender(placementTarget);
                    }
                    break;
                }
                current = LogicalTreeHelper.GetParent(current) ?? VisualTreeHelper.GetParent(current);
            }
        }
        return null;
    }

    private void CloseWorkspacePane(FolderPane pane)
    {
        SaveWorkspacePanesViewState();
        if (_activeWorkspaceSession is not { } session)
        {
            return;
        }

        CloseWorkspacePane(session, pane);
    }

    private bool CloseWorkspacePane(WorkspaceSession session, FolderPane pane)
    {
        var isActiveSession = ReferenceEquals(session, _activeWorkspaceSession);

        // user pane の数が1つ以下なら閉じられない
        if (session.PaneGroups.Count <= 1)
        {
            if (isActiveSession)
            {
                StatusText.Text = "最後のペインは閉じられません。";
            }
            return false;
        }

        var index = pane is WorkspacePaneGroup wp ? session.PaneGroups.IndexOf(wp) : -1;
        if (index < 0)
        {
            return false;
        }

        var nextActivePane = session.ActivePaneGroup;
        if (ReferenceEquals(pane, session.ActivePaneGroup))
        {
            nextActivePane = index > 0 ? session.PaneGroups[index - 1] : session.PaneGroups[index + 1];
        }

        if (isActiveSession && ReferenceEquals(pane, _lastInteractedWorkspaceDisplayPane))
        {
            _lastInteractedWorkspaceDisplayPane = nextActivePane;
        }

        if (pane is WorkspacePaneGroup wpRemove) session.PaneGroups.Remove(wpRemove);

        // Close後に user pane が1つなら必ず単一 WorkspacePaneGroupDefinition へ畳む
        if (session.PaneGroups.Count == 1)
        {
            var remainingPane = session.PaneGroups[0];
            session.LayoutRoot = new WorkspacePaneGroupDefinition(remainingPane.Id, remainingPane.SelectedTabIndex, []);
        }
        else
        {
            var nextLayout = RemovePaneFromLayout(session.LayoutRoot, pane.Id, out var removed);
            session.LayoutRoot = removed
                ? nextLayout ?? BuildLayoutRootFromPaneGroups(session.PaneGroups, session.PaneSplitOrientation)
                : BuildLayoutRootFromPaneGroups(session.PaneGroups, session.PaneSplitOrientation);
        }

        // DisplayLayoutRoot は常に派生表示用として再生成する
        session.DisplayLayoutRoot = BuildDisplayLayoutRoot(session);

        session.ActivePaneGroup = nextActivePane;
        if (nextActivePane is not null)
        {
            session.ActivePaneId = nextActivePane.Id;
            if (isActiveSession)
            {
                _activeWorkspacePaneGroup = nextActivePane;
            }
        }

        if (isActiveSession)
        {
            RefreshWorkspaceDisplayPanes();
            UpdateFolderWatch();
            UpdateWindowTitle();
        }
        _workspaceLocalState.Capture(markDirty: true, reason: "close-pane");
        return true;
    }

    private void ShowWorkspacePaneActionPlaceholder(FolderPane pane, string actionName)
    {
        var currentPath = string.IsNullOrWhiteSpace(pane.CurrentPath)
            ? ""
            : $" ({pane.CurrentPath})";
        StatusText.Text = $"{actionName} は未実装です{currentPath}";
    }



    private void ScheduleWorkspacePaneActivation(FolderPane pane, bool refreshPreviewIfAlreadyActivated = false)
    {
        var scheduledSwitchGeneration = _workspaceSwitchGeneration;
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (scheduledSwitchGeneration != _workspaceSwitchGeneration)
                {
                    WriteActivePaneRequestLog(
                        "click",
                        _activeWorkspaceSession?.ActivePaneId ?? "null",
                        pane.Id,
                        ResolveActivePaneOwner(pane).Session?.Id,
                        _activeWorkspaceSession?.Id ?? "null",
                        GetSelectedWorkspaceSession()?.Id ?? "null",
                        accepted: false,
                        $"switch-generation-mismatch scheduledGeneration={scheduledSwitchGeneration} currentGeneration={_workspaceSwitchGeneration}");
                    return;
                }

                ActivateWorkspacePaneAfterDeferredInput(pane, refreshPreviewIfAlreadyActivated);
            }),
            DispatcherPriority.Background);
    }

    private bool TryRequestActivePane(FolderPane pane, string source, DependencyObject? eventSource = null)
    {
        var owner = eventSource is null ? ResolveActivePaneOwner(pane) : ResolveWorkspaceVisualOwner(eventSource);
        var targetSession = owner.Session ?? ResolveActivePaneOwner(pane).Session;
        var oldPaneId = targetSession?.ActivePaneId ?? _activeWorkspaceSession?.ActivePaneId ?? "null";
        var activeSessionId = _activeWorkspaceSession?.Id ?? "null";
        var selectedSessionId = GetSelectedWorkspaceSession()?.Id ?? "null";

        if (_activeWorkspaceSession is null)
        {
            WriteActivePaneRequestLog(source, oldPaneId, pane.Id, targetSession?.Id, activeSessionId, selectedSessionId, accepted: false, "no-active-session");
            return false;
        }

        if (_isSwitchingWorkspacePane)
        {
            WriteActivePaneRequestLog(source, oldPaneId, pane.Id, targetSession?.Id, activeSessionId, selectedSessionId, accepted: false, "switching-workspace-pane");
            return false;
        }

        if (targetSession is null || owner.Pane is null)
        {
            WriteActivePaneRequestLog(source, oldPaneId, pane.Id, targetSession?.Id, activeSessionId, selectedSessionId, accepted: false, "unresolved-visible-owner");
            return false;
        }

        if (!ReferenceEquals(owner.Pane, pane))
        {
            WriteActivePaneRequestLog(source, oldPaneId, pane.Id, targetSession.Id, activeSessionId, selectedSessionId, accepted: false, "owner-pane-mismatch");
            return false;
        }

        if (!IsSameWorkspaceSession(targetSession, _activeWorkspaceSession)
            || !IsSameWorkspaceSession(targetSession, GetSelectedWorkspaceSession()))
        {
            WriteActivePaneRequestLog(source, oldPaneId, pane.Id, targetSession.Id, activeSessionId, selectedSessionId, accepted: false, "inactive-session-pane");
            return false;
        }

        if (!targetSession.PaneGroups.Any(candidate => ReferenceEquals(candidate, pane)))
        {
            WriteActivePaneRequestLog(source, oldPaneId, pane.Id, targetSession.Id, activeSessionId, selectedSessionId, accepted: false, "pane-not-in-session");
            return false;
        }

        _lastInteractedWorkspaceDisplayPane = pane;
        if (pane is WorkspacePaneGroup paneGroup)
        {
            _activeWorkspacePaneGroup = paneGroup;
            targetSession.ActivePaneGroup = paneGroup;
            targetSession.ActivePaneId = paneGroup.Id;
        }

        UpdateWorkspacePaneActiveStates();
        WriteActivePaneRequestLog(source, oldPaneId, pane.Id, targetSession.Id, activeSessionId, selectedSessionId, accepted: true, "accepted");
        return true;
    }

    private WorkspaceVisualOwner ResolveActivePaneOwner(FolderPane pane)
    {
        if (_activeWorkspaceSession?.PaneGroups.Any(candidate => ReferenceEquals(candidate, pane)) == true)
        {
            return new WorkspaceVisualOwner(_activeWorkspaceSession, pane);
        }

        var session = _workspaceSessions.FirstOrDefault(candidate =>
            candidate.PaneGroups.Any(p => ReferenceEquals(p, pane)));
        return session is null
            ? new WorkspaceVisualOwner(null, null)
            : new WorkspaceVisualOwner(session, pane);
    }

    private void WriteActivePaneRequestLog(
        string source,
        string oldPaneId,
        string newPaneId,
        string? sessionId,
        string activeSessionId,
        string selectedSessionId,
        bool accepted,
        string reason)
    {
        PerfLog.WriteVerbose(
            $"active-pane-request source={source} oldPaneId={oldPaneId} newPaneId={newPaneId} " +
            $"sessionId={sessionId ?? "null"} activeSessionId={activeSessionId} selectedSessionId={selectedSessionId} " +
            $"isSwitchingWorkspacePane={_isSwitchingWorkspacePane} isSwitchingTabs={_isSwitchingTabs} " +
            $"restoreDepth={_workspaceSwitchRestoreDepth} accepted={(accepted ? "accepted" : "skipped")} reason={reason}");
    }

    private void RememberWorkspacePaneInteraction(FolderPane pane)
    {
        if (_activeWorkspaceSession is null
            || !IsWorkspaceDisplayPane(pane)
            || !IsPaneOwnedByActiveWorkspaceSession(pane))
        {
            return;
        }

        _lastInteractedWorkspaceDisplayPane = pane;
        if (pane is WorkspacePaneGroup paneGroup)
        {
            _activeWorkspacePaneGroup = paneGroup;
            _activeWorkspaceSession.ActivePaneGroup = paneGroup;
            _activeWorkspaceSession.ActivePaneId = paneGroup.Id;
        }
    }

    private void ActivateWorkspacePaneAfterDeferredInput(FolderPane pane, bool refreshPreviewIfAlreadyActivated = false)
    {
        if (_activeWorkspaceSession is null
            || !IsWorkspaceDisplayPane(pane)
            || !IsPaneOwnedByActiveWorkspaceSession(pane))
        {
            WriteActivePaneRequestLog(
                "click",
                _activeWorkspaceSession?.ActivePaneId ?? "null",
                pane.Id,
                ResolveActivePaneOwner(pane).Session?.Id,
                _activeWorkspaceSession?.Id ?? "null",
                GetSelectedWorkspaceSession()?.Id ?? "null",
                accepted: false,
                "inactive-session-pane");
            return;
        }

        if (!IsSameWorkspaceSession(_activeWorkspaceSession, GetSelectedWorkspaceSession()))
        {
            WriteActivePaneRequestLog(
                "click",
                _activeWorkspaceSession.ActivePaneId,
                pane.Id,
                ResolveActivePaneOwner(pane).Session?.Id,
                _activeWorkspaceSession.Id,
                GetSelectedWorkspaceSession()?.Id ?? "null",
                accepted: false,
                "selected-session-mismatch");
            return;
        }

        var previousActivePaneId = _activeWorkspaceSession.ActivePaneId;
        if (!TryRequestActivePane(pane, "click"))
        {
            return;
        }

        if (pane is WorkspacePaneGroup paneGroup)
        {
            var activePaneChanged = refreshPreviewIfAlreadyActivated
                || !string.Equals(previousActivePaneId, paneGroup.Id, StringComparison.Ordinal);
            EnsureWorkspacePaneHasFallbackTab(paneGroup);
            var rootOffset = _activeWorkspaceSession.Workspace?.HasRootPath == true ? 1 : 0;
            _activeWorkspaceSession.SelectedTabIndex = Math.Clamp(
                paneGroup.SelectedTabIndex + rootOffset,
                0,
                Math.Max(0, paneGroup.Tabs.Count));
            ApplyWorkspaceSessionToFolderTabs();
            paneGroup.RefreshDisplay();
            if (activePaneChanged)
            {
                BeginPreviewAwaitingExplicitSelection("active-workspace-pane-changed");
                ScheduleSessionSave("active-pane");
            }
            else
            {
                PreviewDiagnostics.Info(
                    "Preview",
                    $"RefreshPreviewForActiveSelection skipped source=\"active-workspace-pane-changed\" reason=\"same-active-pane\" paneId=\"{paneGroup.Id}\" generation={_previewGeneration}");
            }
        }

        UpdateWorkspacePaneActiveStates();
        UpdateWindowTitle();
    }

    private static FolderPane? GetWorkspacePaneFromSender(object sender)
    {
        if (sender is FolderPane folderPane)
        {
            return folderPane;
        }

        var current = sender as DependencyObject;
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: FolderPane pane })
            {
                return pane;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private FolderPane? GetActiveFolderPane()
    {
        var session = ActiveSession;
        if (session is null)
        {
            return null;
        }

        if (WorkspaceSplitGrid.Visibility == Visibility.Visible)
        {
            return (IsWorkspaceDisplayPane(_lastInteractedWorkspaceDisplayPane)
                    && IsPaneOwnedByActiveWorkspaceSession(_lastInteractedWorkspaceDisplayPane)
                    ? _lastInteractedWorkspaceDisplayPane
                    : null)
                ?? session.ActiveFolderPane
                ?? session.PaneGroups.FirstOrDefault(pane => string.Equals(pane.Id, "primary", StringComparison.OrdinalIgnoreCase))
                ?? session.PaneGroups.FirstOrDefault();
        }

        // Next integration point: normal mode still renders through ItemsList, but model-side
        // operations should continue moving toward this single FolderPane access path.
        return session.ActiveFolderPane ?? _primaryPaneGroup;
    }

    private FolderPane? GetNormalFolderPane()
    {
        if (ActiveSession is not { } session
            || session.IsWorkspace
            || WorkspaceSplitGrid.Visibility == Visibility.Visible)
        {
            return null;
        }

        return session.ActiveFolderPane ?? _primaryPaneGroup;
    }

    private void SyncActiveNormalPaneGroupCollapseState()
    {
        if (GetNormalFolderPane() is { } pane)
        {
            SyncGroupCollapseTabState(ItemsList, pane.ActiveTabState);
        }
    }

    private void SyncNormalPaneDisplayStateFromView(FolderPane pane)
    {
        // Drawing compatibility: normal mode still renders through ItemsList, so this is the
        // single boundary that copies view-owned state into the normal FolderPane model.
        pane.ScrollOffset = GetCurrentVerticalOffset();
        var selectedPaths = ItemsList.SelectedItems
            .OfType<FileEntry>()
            .Select(entry => entry.FullPath)
            .ToList();
        pane.SelectedPaths = selectedPaths;
        SyncNormalPaneStatusFromView(pane);
        SyncGroupCollapseTabState(ItemsList, pane.ActiveTabState);
        if (pane.ActiveTabState is { } state)
        {
            state.SelectedPaths = selectedPaths;
            state.VerticalOffset = pane.ScrollOffset;
        }
    }

    private bool IsWorkspaceDisplayPane(FolderPane? pane)
    {
        return pane is not null
            && WorkspaceSplitGrid.Visibility == Visibility.Visible
            && GetDisplayedWorkspacePanes().Any(candidate => ReferenceEquals(candidate, pane));
    }

    private bool IsPaneOwnedByActiveWorkspaceSession(FolderPane? pane)
    {
        return pane is not null
            && _activeWorkspaceSession is not null
            && _activeWorkspaceSession.PaneGroups.Any(candidate => ReferenceEquals(candidate, pane));
    }

    private ListView? GetFolderPaneListView(FolderPane pane)
    {
        return WorkspaceSplitGrid.Visibility == Visibility.Visible
            ? FindWorkspacePaneListView(WorkspaceSessionsHost, pane)
            : ItemsList;
    }

    private ListView? FindWorkspacePaneListView(DependencyObject root, FolderPane pane)
    {
        ListView? fallback = null;
        ListView? visibleOwnerFallback = null;
        ListView? visibleFallback = null;
        foreach (var listView in FindVisualChildren<ListView>(root))
        {
            if (!ReferenceEquals(listView.DataContext, pane))
            {
                continue;
            }

            fallback ??= listView;
            if (listView.IsVisible)
            {
                visibleFallback ??= listView;
            }

            var owner = ResolveWorkspaceVisualOwner(listView);
            if (ReferenceEquals(owner.Pane, pane) && listView.IsVisible)
            {
                visibleOwnerFallback ??= listView;
                if (IsSameWorkspaceSession(owner.Session, _activeWorkspaceSession)
                    && IsSameWorkspaceSession(owner.Session, GetSelectedWorkspaceSession()))
                {
                    return listView;
                }
            }
        }

        return visibleOwnerFallback ?? visibleFallback ?? fallback;
    }

    private IReadOnlyList<FileEntry> GetSelectedWorkspacePaneEntries(FolderPane pane)
    {
        return GetSelectedEntries(pane);
    }



    private bool TryGetDisplayedWorkspacePaneTab(FolderPane pane, out FolderTab tab)
    {
        tab = null!;
        var loadedStateId = pane.FileList.LoadedStateId;
        if (string.IsNullOrWhiteSpace(loadedStateId))
        {
            return false;
        }

        tab = pane.Tabs.FirstOrDefault(candidate =>
            string.Equals(candidate.State.Id, loadedStateId, StringComparison.Ordinal))!;
        return tab is not null;
    }

    private FolderTab GetDisplayedWorkspacePaneTabOrDefault(FolderPane pane, FolderTab fallbackTab)
    {
        return TryGetDisplayedWorkspacePaneTab(pane, out var displayedTab)
            ? displayedTab
            : fallbackTab;
    }

    private FolderTab? GetActiveFolderPaneTab(FolderPane pane)
    {
        if (pane.Tabs.Count == 0)
        {
            return null;
        }

        return pane.Tabs[Math.Clamp(pane.SelectedTabIndex, 0, pane.Tabs.Count - 1)];
    }

    private void WorkspacePaneFileList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (WorkspaceSplitGrid.Visibility != Visibility.Visible
            || sender is not FrameworkElement element
            || element.DataContext is not FolderPane pane)
        {
            return;
        }

        if (pane.FileList.ViewStateSyncSuppression.IsActive)
        {
            return;
        }

        if (TryGetDisplayedWorkspacePaneTab(pane, out var displayedTab))
        {
            if (ReferenceEquals(displayedTab, pane.ActiveTab))
            {
                pane.ScrollOffset = e.VerticalOffset;
            }

            displayedTab.State.VerticalOffset = e.VerticalOffset;
            if (displayedTab.State.GroupMode != GroupMode.None)
            {
                displayedTab.State.AnchorState = AnchorScrollService.CaptureAnchorState(GetFolderPaneListView(pane), displayedTab.State.GroupMode, e.VerticalOffset);
            }
            return;
        }

        PerfLog.WriteVerbose($"workspace-scroll-sync-skip reason=displayed-tab-unresolved paneId={pane.Id} loadedStateId=\"{pane.FileList.LoadedStateId ?? ""}\" activeStateId=\"{pane.ActiveTabState?.Id ?? ""}\" offset={e.VerticalOffset:N1}");
    }

    private void Tabs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_workspaceTabSync.IsApplying || _activeWorkspaceSession is null)
        {
            return;
        }

        _workspaceLocalState.QueueCapture(markDirty: true, reason: "tabs");
    }

    private void WorkspaceSessions_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                for (var i = 0; i < e.NewItems!.Count; i++)
                {
                    var session = (WorkspaceSession)e.NewItems[i]!;
                    _mainTabs.Insert(e.NewStartingIndex + i, MainTabItem.FromWorkspace(session));
                }
                break;

            case NotifyCollectionChangedAction.Remove:
                for (var i = 0; i < e.OldItems!.Count; i++)
                {
                    var tab = _mainTabs[e.OldStartingIndex];
                    _mainTabs.RemoveAt(e.OldStartingIndex);
                    tab.Dispose();
                }
                break;

            case NotifyCollectionChangedAction.Replace:
                for (var i = 0; i < e.NewItems!.Count; i++)
                {
                    var index = e.NewStartingIndex + i;
                    var oldTab = _mainTabs[index];
                    _mainTabs[index] = MainTabItem.FromWorkspace((WorkspaceSession)e.NewItems[i]!);
                    oldTab.Dispose();
                }
                break;

            case NotifyCollectionChangedAction.Move:
                _mainTabs.Move(e.OldStartingIndex, e.NewStartingIndex);
                break;

            case NotifyCollectionChangedAction.Reset:
                foreach (var tab in _mainTabs)
                {
                    tab.Dispose();
                }
                _mainTabs.Clear();
                foreach (var session in _workspaceSessions)
                {
                    _mainTabs.Add(MainTabItem.FromWorkspace(session));
                }
                break;
        }
    }

    private void SelectFolderTab(FolderTab? tab)
    {
        if (tab is null || _activeWorkspaceSession is null)
        {
            return;
        }

        var pane = _activeWorkspaceSession.PaneGroups
            .FirstOrDefault(candidate => candidate.Tabs.Contains(tab));
        if (pane is null)
        {
            return;
        }

        pane.SelectedTabIndex = pane.Tabs.IndexOf(tab);
        _activeWorkspaceSession.ActivePaneGroup = pane;
        _activeWorkspaceSession.SelectedTabIndex = pane.SelectedTabIndex;
        _activeWorkspacePaneGroup = pane;
    }

    private static WorkspaceSession? GetWorkspaceSession(object? item)
    {
        return item switch
        {
            MainTabItem tab => tab.WorkspaceSession,
            WorkspaceSession session => session,
            _ => null
        };
    }

    private bool _suppressWorkspaceLockForClickSequence;

    private async void TabsControl_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Remember the state before the first click can collapse the multi-view.
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 1)
        {
            _suppressWorkspaceLockForClickSequence = _displayedWorkspaceSessionIds.Count > 1
                || (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        }
        var source = e.OriginalSource as DependencyObject;
        var mainTab = FindVisualParent<TabItem>(source)?.DataContext as MainTabItem;
        if (e.ChangedButton != MouseButton.Left)
        {
            CancelScheduledWorkspaceRenameClick();
            ClearPendingWorkspaceRenameClick();
        }

        if (IsWorkspaceRenameTextBoxTarget(source))
        {
            return;
        }

        if (mainTab?.IsInternalPage == true)
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                TryCloseInternalPage(mainTab);
            }

            return;
        }

        if (GetWorkspaceSession(mainTab) is not { } session)
        {
            if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
            {
                e.Handled = true;
                var isReserved = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
                var activePath = ActiveNavigation?.CurrentPath ?? "";
                _performanceLogger.Write($"tab-empty-double-click path=\"{activePath}\" ctrl={isReserved}");
                if (!isReserved && ActiveTab is { } activeTab)
                {
                    await CreateNewMainWindowTabAsync(activePath, activeTab);
                }
            }

            return;
        }

        var tab = GetSessionActiveTab(session);
        if (tab is null)
        {
            return;
        }
        if (e.ChangedButton == MouseButton.Middle)
        {
            e.Handled = true;
            await CloseSessionAsync(session);
            return;
        }

        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2
            && !_suppressWorkspaceLockForClickSequence
            && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            e.Handled = true;
            ToggleWorkspaceLock(session);
        }
    }

    private async Task CreateNewTabAsync(string? path = null, bool reuseExisting = false)
    {
        if (_activeWorkspaceSession?.IsWorkspace == true)
        {
            if (GetActiveFolderPane() is { } activePane)
            {
                await CreateWorkspacePaneSubTabAsync(activePane, path, reuseExisting: reuseExisting);
            }
            return;
        }

        await CreateNewMainWindowTabAsync(path);
    }

    private async Task CreateNewMainWindowTabAsync(string? path = null, FolderTab? sourceTab = null, bool forceNewTab = false)
    {
        if (!forceNewTab)
        {
            sourceTab ??= ActiveTab;
        }

        string newTabPath;
        if (sourceTab is not null && ActiveNavigation?.CurrentPath is { } currentPath && !string.IsNullOrWhiteSpace(currentPath))
        {
            newTabPath = _tabOperations.ResolveNewTabPath(path, currentPath);
        }
        else
        {
            newTabPath = path ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        SaveActiveTabViewState();

        FolderTab tab;
        if (sourceTab is not null)
        {
            tab = _tabOperations.CreateNewTab(newTabPath, sourceTab);
            SeedNewTabCache(tab, sourceTab);
        }
        else
        {
            tab = new FolderTab(newTabPath, viewMode: _settingsService.Settings.DisplayMode);
        }

        var session = CreateSinglePaneSession(tab);
        var result = _workspaceController.AddSession(_activeWorkspaceSession, session);

        _isSwitchingTabs = true;
        try
        {
            _workspaceSessions.Add(session);
            _activeWorkspaceSession = session;
            UpdateActiveWorkspaceSessionUi(session);
            ApplyWorkspaceSessionToFolderTabs();
            RefreshWorkspaceDisplayPanes();
            SelectWorkspaceSession(session);
        }
        finally
        {
            _isSwitchingTabs = false;
        }

        _workspaceLocalState.Capture(markDirty: true, reason: "tabs");
        await RestoreActiveTabAsync();
    }

    private async Task OpenFolderInNewMainTabAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!SpecialLocationService.IsSpecialUri(path) && !Directory.Exists(path))
        {
            throw new DirectoryNotFoundException(_text.Get("OpenFailedMissing"));
        }

        await CreateNewMainWindowTabAsync(path, sourceTab: null, forceNewTab: true);
    }

    private async Task CreateWorkspacePaneSubTabAsync(
        FolderPane pane,
        string? path = null,
        FolderTab? sourceTab = null,
        bool reuseExisting = false)
    {
        if (_activeWorkspaceSession is null)
        {
            return;
        }

        var activeTab = pane.ActiveTab ?? pane.Tabs.FirstOrDefault();
        if (activeTab is null)
        {
            return;
        }
        if (reuseExisting && TabOperationsService.TrySelectExistingFolderTab(pane, path)) return;
        var paneCurrentPath = activeTab.Navigation.CurrentPath ?? _activeWorkspaceSession.RootPath;
        var paneNewTabPath = _tabOperations.ResolveNewTabPath(path, paneCurrentPath);

        var source = sourceTab ?? activeTab;
        var newTab = _tabOperations.CreateNewTab(paneNewTabPath, source);
        SeedNewTabCache(newTab, source);

        pane.AddTab(newTab);
        await _navigationController.NavigateWorkspacePaneToFolderAsync(pane, newTab.Navigation.CurrentPath, NavigationKind.New);
        _workspaceLocalState.QueueCapture(markDirty: true, reason: "new-subtab");
    }



    private void SeedNewTabCache(FolderTab tab, FolderTab? preferredSource)
    {
        var path = tab.Navigation.CurrentPath;
        var result = _tabOperations.SeedNewTabCache(tab, preferredSource, ActiveTab, _itemsOwnerStateId, _items);
        if (result.Kind == TabCacheSeedKind.Shared)
        {
            var sourcePane = FindPaneForTab(result.SourceTab!);
            var sourceIndex = sourcePane?.Tabs.IndexOf(result.SourceTab!) ?? -1;
            _performanceLogger.Write($"tab-cache-shared path=\"{path}\" items={result.ItemCount} sourceIndex={sourceIndex} memory={GetProcessMemoryStatus()}");
            return;
        }

        if (result.Kind == TabCacheSeedKind.Cloned)
        {
            _performanceLogger.Write($"tab-cache-cloned path=\"{path}\" items={result.ItemCount} memory={GetProcessMemoryStatus()}");
        }
    }

    private async Task CloseActiveTabAsync()
    {
        if (GetSelectedInternalPage() is { } internalPage)
        {
            TryCloseInternalPage(internalPage);
            return;
        }

        if (ActiveSession is not { } session)
        {
            return;
        }

        var activePane = session.ActivePaneGroup ?? session.PaneGroups.FirstOrDefault();
        if (activePane is not null && activePane.ActiveTab is { } activeSubTab)
        {
            await CloseWorkspacePaneSubTabAsync(activePane, activeSubTab);
        }
        else
        {
            await CloseSessionAsync(session);
        }
    }

    private async Task CloseSessionAsync(WorkspaceSession session)
    {
        var result = _workspaceController.CloseSession(_workspaceSessions, _activeWorkspaceSession, session);
        if (!result.Success)
        {
            return;
        }

        SaveAllActiveStates(result.RequiresSaveActiveLocalState);

        if (result.ClosedSessionIndex is { } index)
        {
            _lastClosedWorkspaceSession = new ClosedWorkspaceSessionState(session, index);
            _lastClosedKind = LastClosedKind.MainSession;
        }

        _isSwitchingTabs = true;
        try
        {
            _workspaceSessions.Remove(session);
            var nextSession = result.ActiveSession!;
            if (ReferenceEquals(nextSession, session))
            {
                nextSession = _workspaceSessions.FirstOrDefault(s => !ReferenceEquals(s, session))!;
            }
            await ReconcileWorkspaceSessionsAfterMutationAsync(
                "close-session",
                nextSession,
                [session.Id]);
        }
        finally
        {
            _isSwitchingTabs = false;
        }

        _workspaceLocalState.Capture(markDirty: true, reason: "tabs");
        UpdateFolderWatchForOpenTabs();
        await RestoreActiveTabAsync();
        LogMemoryMetrics("tab-closed");
    }


    private async Task RestoreLastClosedTabAsync()
    {
        if (_lastClosedKind == LastClosedKind.MainSession && _lastClosedWorkspaceSession is not null)
        {
            await RestoreLastClosedWorkspaceSessionAsync();
        }
        else if (_lastClosedKind == LastClosedKind.SubTab && _lastClosedSubTab is not null)
        {
            await RestoreLastClosedSubTabAsync();
        }
        else
        {
            if (_lastClosedWorkspaceSession is not null)
            {
                await RestoreLastClosedWorkspaceSessionAsync();
            }
            else if (_lastClosedSubTab is not null)
            {
                await RestoreLastClosedSubTabAsync();
            }
            else
            {
                _performanceLogger.Write("restore-closed-tab-skip reason=empty");
            }
        }
    }

    private async Task RestoreLastClosedWorkspaceSessionAsync()
    {
        if (_lastClosedWorkspaceSession is not { } closedSessionState)
        {
            return;
        }

        var session = closedSessionState.Session;
        var insertIndex = Math.Clamp(closedSessionState.Index, 0, _workspaceSessions.Count);

        SaveActiveTabViewState();
        _lastClosedWorkspaceSession = null;
        if (_lastClosedKind == LastClosedKind.MainSession)
        {
            _lastClosedKind = LastClosedKind.None;
        }

        var result = _workspaceController.InsertSession(insertIndex, _workspaceSessions, _activeWorkspaceSession, session);

        _isSwitchingTabs = true;
        try
        {
            _workspaceSessions.Insert(result.InsertIndex ?? insertIndex, session);
            _activeWorkspaceSession = session;
            UpdateActiveWorkspaceSessionUi(session);
            ApplyWorkspaceSessionToFolderTabs();
            RefreshWorkspaceDisplayPanes();
            SelectWorkspaceSession(session);
        }
        finally
        {
            _isSwitchingTabs = false;
        }

        _workspaceLocalState.Capture(markDirty: true, reason: "restore-session");
        UpdateFolderWatchForOpenTabs();
        await RestoreActiveTabAsync();
    }

    private async Task SwitchTabByOffsetAsync(int offset)
    {
        if (_mainTabs.Count != _workspaceSessions.Count)
        {
            if (_mainTabs.Count <= 1)
            {
                return;
            }

            var selectedIndex = Math.Max(0, TabsControl.SelectedIndex);
            TabsControl.SelectedIndex = (selectedIndex + offset + _mainTabs.Count) % _mainTabs.Count;
            return;
        }

        if (_workspaceSessions.Count <= 1)
        {
            return;
        }

        SaveActiveTabViewState();
        var nextIndex = (TabsControl.SelectedIndex + offset + _workspaceSessions.Count) % _workspaceSessions.Count;
        var nextSession = _workspaceSessions[nextIndex];

        var result = _workspaceController.TrySelectSession(_activeWorkspaceSession, nextSession);
        if (!result.Success)
        {
            return;
        }

        if (result.RequiresSaveActiveLocalState)
        {
            _workspaceLocalState.SaveActiveLocalState();
        }

        if (result.ActiveSessionChanged)
        {
            CancelActiveLoadForWorkspaceSwitch(nextSession, "workspace-shortcut-switch");
        }

        _isSwitchingTabs = true;
        try
        {
            var activeSession = result.ActiveSession!;
            _activeWorkspaceSession = activeSession;
            UpdateActiveWorkspaceSessionUi(activeSession);
            ApplyWorkspaceSessionToFolderTabs();
            RefreshWorkspaceDisplayPanes();
            TabsControl.SelectedIndex = nextIndex;
        }
        finally
        {
            _isSwitchingTabs = false;
        }

        _workspaceLocalState.Capture(markDirty: true, reason: "selected-tab");
        await RestoreActiveTabAsync();
    }

    private async Task SwitchToTabShortcutAsync(int shortcutIndex)
    {
        if (_mainTabs.Count != _workspaceSessions.Count)
        {
            if (_mainTabs.Count == 0)
            {
                return;
            }

            var targetIndex = shortcutIndex == 8
                ? _mainTabs.Count - 1
                : Math.Min(shortcutIndex, _mainTabs.Count - 1);
            TabsControl.SelectedIndex = targetIndex;
            return;
        }

        if (_workspaceSessions.Count == 0)
        {
            return;
        }

        var nextIndex = shortcutIndex == 8
            ? _workspaceSessions.Count - 1
            : Math.Min(shortcutIndex, _workspaceSessions.Count - 1);
        if (nextIndex == TabsControl.SelectedIndex)
        {
            return;
        }

        SaveActiveTabViewState();
        var nextSession = _workspaceSessions[nextIndex];

        var result = _workspaceController.TrySelectSession(_activeWorkspaceSession, nextSession);
        if (!result.Success)
        {
            return;
        }

        if (result.RequiresSaveActiveLocalState)
        {
            _workspaceLocalState.SaveActiveLocalState();
        }

        if (result.ActiveSessionChanged)
        {
            CancelActiveLoadForWorkspaceSwitch(nextSession, "workspace-shortcut-switch");
        }

        _isSwitchingTabs = true;
        try
        {
            var activeSession = result.ActiveSession!;
            _activeWorkspaceSession = activeSession;
            UpdateActiveWorkspaceSessionUi(activeSession);
            ApplyWorkspaceSessionToFolderTabs();
            RefreshWorkspaceDisplayPanes();
            TabsControl.SelectedIndex = nextIndex;
        }
        finally
        {
            _isSwitchingTabs = false;
        }

        _workspaceLocalState.Capture(markDirty: true, reason: "selected-tab");
        await RestoreActiveTabAsync();
    }


    private async Task CloseOtherSessionsAsync(WorkspaceSession session)
    {
        var result = _workspaceController.CloseOtherSessions(_workspaceSessions, _activeWorkspaceSession, session);
        if (!result.Success)
        {
            return;
        }

        SaveAllActiveStates();

        _isSwitchingTabs = true;
        try
        {
            var removedSessionIds = new List<string>();
            if (result.SessionsToRemove is { } toRemove)
            {
                foreach (var r in toRemove)
                {
                    _workspaceSessions.Remove(r);
                    removedSessionIds.Add(r.Id);
                }
            }

            await ReconcileWorkspaceSessionsAfterMutationAsync(
                "close-other-sessions",
                session,
                removedSessionIds);
        }
        finally
        {
            _isSwitchingTabs = false;
        }

        _workspaceLocalState.Capture(markDirty: true, reason: "tabs");
        await RestoreActiveTabAsync();
    }




    private async Task CloseSessionsToRightAsync(WorkspaceSession session)
    {
        var result = _workspaceController.CloseSessionsToRight(_workspaceSessions, _activeWorkspaceSession, session);
        if (!result.Success)
        {
            return;
        }

        SaveAllActiveStates();

        _isSwitchingTabs = true;
        try
        {
            var removedSessionIds = new List<string>();
            if (result.SessionsToRemove is { } toRemove)
            {
                foreach (var r in toRemove)
                {
                    _workspaceSessions.Remove(r);
                    removedSessionIds.Add(r.Id);
                }
            }

            var nextSession = result.ActiveSession!;
            await ReconcileWorkspaceSessionsAfterMutationAsync(
                "close-sessions-to-right",
                nextSession,
                removedSessionIds);
        }
        finally
        {
            _isSwitchingTabs = false;
        }

        _workspaceLocalState.Capture(markDirty: true, reason: "tabs");
        if (result.ActiveSessionChanged)
        {
            await RestoreActiveTabAsync();
        }
    }



    private ListViewRestoreState? CreateRestoreStateFromTab(FolderTab tab)
    {
        return ListViewRestoreService.CreateFromTab(tab, _selectionUserVersion, _scrollUserVersion);
    }

    private ListViewRestoreState? CreateNavigationViewRestoreState(
        FolderTab tab,
        string path,
        NavigationKind navigationKind)
    {
        if (navigationKind == NavigationKind.Up)
        {
            var sourcePath = tab.Navigation.CurrentPath;
            bool hasSavedState = tab.State.TryGetNavigationViewState(
                path,
                NormalizeSortColumn(tab.State.SortColumn),
                tab.State.SortAscending,
                "",
                out var savedViewState);

            if (hasSavedState)
            {
                return new ListViewRestoreState(
                    tab.State.Id,
                    path,
                    savedViewState.SelectedPaths,
                    savedViewState.SelectedPaths.FirstOrDefault(),
                    null,
                    savedViewState.VerticalOffset,
                    _selectionUserVersion,
                    _scrollUserVersion);
            }
            else
            {
                return new ListViewRestoreState(
                    tab.State.Id,
                    path,
                    [sourcePath],
                    sourcePath,
                    null,
                    0,
                    _selectionUserVersion,
                    _scrollUserVersion);
            }
        }

        if (navigationKind is NavigationKind.Back or NavigationKind.Forward)
        {
            var sourcePath = tab.Navigation.CurrentPath;
            bool hasSavedState = tab.State.TryGetNavigationViewState(
                path,
                NormalizeSortColumn(tab.State.SortColumn),
                tab.State.SortAscending,
                "",
                out var viewState);

            if (hasSavedState)
            {
                tab.State.VerticalOffset = viewState.VerticalOffset;
                tab.State.SelectedPaths = viewState.SelectedPaths.ToList();
                return new ListViewRestoreState(
                    tab.State.Id,
                    path,
                    viewState.SelectedPaths,
                    viewState.SelectedPaths.FirstOrDefault(),
                    null,
                    viewState.VerticalOffset,
                    _selectionUserVersion,
                    _scrollUserVersion);
            }
            else
            {
                var fallbackPaths = IsItemDirectChildOfFolder(sourcePath, path)
                    ? new List<string> { sourcePath }
                    : new List<string>();
                return new ListViewRestoreState(
                    tab.State.Id,
                    path,
                    fallbackPaths,
                    fallbackPaths.FirstOrDefault(),
                    null,
                    0,
                    _selectionUserVersion,
                    _scrollUserVersion);
            }
        }

        return null;
    }


    private async Task<bool> RestoreTabFromCacheAsync(FolderTab tab)
    {
        var targetState = tab.State;
        if (_isLoading || !string.IsNullOrEmpty(_loadingStateId))
        {
            _performanceLogger.Write($"cache-restore-skip reason=loading stateId={targetState.Id} activeStateId={_activeStateId ?? ""} loadingStateId={_loadingStateId ?? ""}");
            return true;
        }

        var cachedItems = tab.CachedItems;
        if (!tab.HasCachedItemsForCurrentPath || cachedItems is null)
        {
            _performanceLogger.Write($"cache-restore-miss stateId={targetState.Id} path=\"{targetState.CurrentPath}\" cachedPath=\"{tab.CachedPath}\"");
            return false;
        }

        var stopwatch = Stopwatch.StartNew();
        var memoryBefore = GetProcessWorkingSetBytes();
        _loadCancellation?.Cancel();
        _loadController.IncrementLoadGeneration();
        _loadingStateId = null;
        _activeStateId = targetState.Id;
        SetColumnHeadersForPath(tab.Navigation.CurrentPath);
        tab.Navigation.SetCurrentPath(tab.Navigation.CurrentPath);
        targetState.CurrentPath = tab.Navigation.CurrentPath;
        tab.RefreshHeader();
        UpdatePathDisplay(tab.Navigation.CurrentPath);
        LoadingProgress.Visibility = Visibility.Collapsed;
        _isLoading = false;
        _statusSummaryCoordinator.StatusMessagePrefix = null;
        UpdateWindowTitle();

        MutateItemsForLoad(() => _items.ReplaceAll(cachedItems));
        _itemsOwnerStateId = targetState.Id;
        ApplyTabSort(targetState);
        RefreshCurrentFolderSummary();
        RestoreSelection(targetState.SelectedPaths);
        UpdateNavigationButtons();
        UpdateFolderWatchForOpenTabs();
        await RestoreScrollOffsetAsync(targetState.VerticalOffset);
        stopwatch.Stop();
        var memoryAfter = GetProcessWorkingSetBytes();
        _performanceLogger.Write($"cache-restore-applied stateId={targetState.Id} paneId={targetState.PaneId} path=\"{targetState.CurrentPath}\" items={_items.Count} currentOperationAddRangeItems={cachedItems.Count} currentOperationAddRangeCalls=1 updatesScope=last-diagnostic-reset selected={targetState.SelectedPaths.Count} offset={targetState.VerticalOffset:N1} elapsedMs={stopwatch.ElapsedMilliseconds} memoryDeltaMb={(memoryAfter - memoryBefore) / 1024d / 1024d:N1} memory={GetProcessMemoryStatus()} updates={GetUpdateDiagnosticsStatus()} status={GetStatusDiagnosticsStatus()}");
        return true;
    }


    private double GetCurrentVerticalOffset()
    {
        return ListViewRestoreService.GetCurrentVerticalOffset(FindItemsScrollViewer);
    }

    private void SaveNavigationViewState(FolderTab tab)
    {
        var filterText = ReferenceEquals(ActiveTab, tab)
            ? FilterBox.Text
            : tab.State.FilterText;
        var verticalOffset = ReferenceEquals(ActiveTab, tab)
            ? GetCurrentVerticalOffset()
            : tab.State.VerticalOffset;
        var selectedPaths = ReferenceEquals(ActiveTab, tab)
            ? ItemsList.SelectedItems
                .OfType<FileEntry>()
                .Select(entry => entry.FullPath)
                .ToList()
            : tab.State.SelectedPaths;
        SaveNavigationViewState(tab, tab.Navigation.CurrentPath, filterText, verticalOffset, selectedPaths);
    }

    private void SaveWorkspacePaneNavigationViewState(FolderPane pane, FolderTab tab)
    {
        // A switched/partially restored view is not a new user state. Keep the
        // saved selection and offset until this pane has finished restoration.
        if (!pane.FileList.CanCaptureViewState(tab.State.Id, tab.Navigation.CurrentPath)
            || GetFolderPaneListView(pane) is not { } listView
            || !ReferenceEquals(listView.ItemsSource, pane.FileList.ItemsView))
        {
            return;
        }
        var targetTab = tab;
        var verticalOffset = GetFolderPaneVerticalOffset(pane);
        var selectedPaths = GetFolderPaneListView(pane)?.SelectedItems
            .OfType<FileEntry>()
            .Select(entry => entry.FullPath)
            .ToList()
            ?? pane.SelectedPaths;
        if (ReferenceEquals(targetTab, pane.ActiveTab))
        {
            pane.ScrollOffset = verticalOffset;
        }

        targetTab.State.VerticalOffset = verticalOffset;
        targetTab.State.SelectedPaths = selectedPaths;
        LogRestoredSelectionVisibility(pane, "save-viewstate");
        if (targetTab.State.GroupMode != GroupMode.None)
        {
            targetTab.State.AnchorState = AnchorScrollService.CaptureAnchorState(listView, targetTab.State.GroupMode, verticalOffset);
        }
        SaveNavigationViewState(targetTab, targetTab.Navigation.CurrentPath, targetTab.State.FilterText, verticalOffset, selectedPaths);

        if (_performanceLogger.IsEnabled)
        {
            var firstPath = selectedPaths.Count > 0 ? selectedPaths[0] : "";
            var lastPath = selectedPaths.Count > 0 ? selectedPaths[^1] : "";
            PerfLog.WriteVerbose($"workspace-save-state paneId={pane.Id} requestedTabStateId={tab.State.Id} savedTabStateId={targetTab.State.Id} loadedStateId=\"{pane.FileList.LoadedStateId ?? ""}\" path=\"{targetTab.Navigation.CurrentPath}\" offset={verticalOffset} selectedCount={selectedPaths.Count} first=\"{firstPath}\" last=\"{lastPath}\"");
        }
    }

    private NavigationViewState GetWorkspacePaneNavigationViewState(
        FolderTab tab,
        string path,
        NavigationKind navigationKind)
    {
        if (navigationKind == NavigationKind.Up)
        {
            bool hasSavedState = tab.State.TryGetNavigationViewState(
                path,
                NormalizeSortColumn(tab.State.SortColumn),
                tab.State.SortAscending,
                "",
                out var savedViewState);

            if (hasSavedState)
            {
                return savedViewState;
            }
            else
            {
                return new NavigationViewState(0, [tab.Navigation.CurrentPath]);
            }
        }

        if (navigationKind is NavigationKind.Back or NavigationKind.Forward)
        {
            bool hasSavedState = tab.State.TryGetNavigationViewState(
                path,
                NormalizeSortColumn(tab.State.SortColumn),
                tab.State.SortAscending,
                "",
                out var viewState);

            if (hasSavedState)
            {
                return viewState;
            }
            else
            {
                var fallbackPaths = IsItemDirectChildOfFolder(tab.Navigation.CurrentPath, path)
                    ? new List<string> { tab.Navigation.CurrentPath }
                    : new List<string>();
                return new NavigationViewState(0, fallbackPaths);
            }
        }

        return NavigationViewState.Empty;
    }

    private void SaveNavigationViewState(
        FolderTab tab,
        string path,
        string? filterText,
        double verticalOffset,
        IReadOnlyList<string> selectedPaths)
    {
        tab.State.SaveNavigationViewState(
            path,
            NormalizeSortColumn(tab.State.SortColumn),
            tab.State.SortAscending,
            filterText,
            verticalOffset,
            selectedPaths);
    }

    private double GetFolderPaneVerticalOffset(FolderPane pane)
    {
        if (GetFolderPaneListView(pane) is { } listView
            && FindVisualChild<ScrollViewer>(listView) is { } scrollViewer)
        {
            return scrollViewer.VerticalOffset;
        }

        return pane.ScrollOffset;
    }




    private async Task RestoreScrollOffsetAsync(double offset)
    {
        await Dispatcher.InvokeAsync(() =>
        {
            FindItemsScrollViewer()?.ScrollToVerticalOffset(offset);
        }, DispatcherPriority.ContextIdle);
    }

    private void RestoreSelection(IReadOnlyList<string> paths)
    {
        using var previewSuppression = SuppressPreviewForProgrammaticSelection("restore");
        _suppressSelectionStatusUpdates = true;
        try
        {
            _listViewRestore.RestoreSelection(ItemsList, _items, paths, UpdateSelectedItemStatus);
        }
        finally
        {
            Dispatcher.InvokeAsync(
                () => _suppressSelectionStatusUpdates = false,
                DispatcherPriority.ContextIdle);
        }
    }

    private async Task RestoreActiveTabAsync()
    {
        if (GetSelectedWorkspaceSession() is not { } targetSession)
        {
            _performanceLogger.Write($"tab-restore-skip reason=no-selected-tab selectedIndex={TabsControl.SelectedIndex} tabCount={_workspaceSessions.Count}");
            return;
        }

        await RestoreWorkspaceTabAsync(targetSession);
    }



    private static bool IsSameWorkspaceSession(WorkspaceSession? left, WorkspaceSession? right)
    {
        if (left is null || right is null)
        {
            return false;
        }
        return !string.IsNullOrWhiteSpace(left.Id)
            && string.Equals(left.Id, right.Id, StringComparison.Ordinal);
    }

    private bool IsLatestWorkspaceSwitchRequest(int switchId, WorkspaceSession requestedSession)
    {
        return switchId == _workspaceSwitchGeneration
            && IsSameWorkspaceSession(_activeWorkspaceSession, requestedSession)
            && IsSameWorkspaceSession(GetSelectedWorkspaceSession(), requestedSession);
    }

    private bool CanApplyWorkspaceSwitch(int switchId, WorkspaceSession requestedSession)
    {
        return IsLatestWorkspaceSwitchRequest(switchId, requestedSession)
            && _workspaceSessions.All(session =>
                session.IsActiveSession == IsSameWorkspaceSession(session, requestedSession));
    }

    private bool IsVisibleWorkspaceHostMatch(WorkspaceSession requestedSession, WorkspaceHitTestDiagnostics hitTestDiagnostics)
    {
        return hitTestDiagnostics.IsResolved
            && string.Equals(hitTestDiagnostics.SessionId, requestedSession.Id, StringComparison.Ordinal);
    }

    private bool EnsureWorkspaceSwitchDisplayState(int switchId, WorkspaceSession requestedSession)
    {
        if (IsWorkspaceSwitchDisplayStateValid(switchId, requestedSession))
        {
            return true;
        }

        WriteWorkspaceSwitchLog("workspace-switch-rebuild-display", switchId, requestedSession.Id, "display-binding-mismatch");
        RebuildWorkspaceSwitchDisplayState(switchId, requestedSession);
        return IsWorkspaceSwitchDisplayStateValid(switchId, requestedSession);
    }

    private void RebuildWorkspaceSwitchDisplayState(int switchId, WorkspaceSession requestedSession)
    {
        _activeWorkspaceSession = requestedSession;
        UpdateActiveWorkspaceSessionUi(requestedSession);
        EnsureWorkspaceLayoutRoot(requestedSession);
        EnsureWorkspaceDisplayLayoutRoot(requestedSession);
        RefreshWorkspaceDisplayPanes("workspace-switch-rebuild-display", switchId, requestedSession);
        SynchronizeWorkspaceSessionHostVisibility(requestedSession);
    }

    private bool IsWorkspaceSwitchDisplayStateValid(int switchId, WorkspaceSession requestedSession)
    {
        var selectedMatches = IsSameWorkspaceSession(GetSelectedWorkspaceSession(), requestedSession);
        var activeMatches = IsSameWorkspaceSession(_activeWorkspaceSession, requestedSession);
        var activeTrueSessionIds = _workspaceSessions
            .Where(session => session.IsActiveSession)
            .Select(session => session.Id)
            .ToList();
        var onlyRequestedActive = activeTrueSessionIds.Count == 1
            && string.Equals(activeTrueSessionIds[0], requestedSession.Id, StringComparison.Ordinal);
        var visibleHostSessionIds = GetVisibleWorkspaceHostSessionIds();
        var onlyRequestedVisibleHost = visibleHostSessionIds.Count == 1
            && string.Equals(visibleHostSessionIds[0], requestedSession.Id, StringComparison.Ordinal);
        var visibleListViewSessionIds = GetVisibleWorkspaceListViewOwnerSessionIds();
        var onlyRequestedVisibleListViews = visibleListViewSessionIds.Count > 0
            && visibleListViewSessionIds.All(id => string.Equals(id, requestedSession.Id, StringComparison.Ordinal));
        var displayPaneMatches = WorkspacePaneIdsMatch(_workspaceDisplayPanes.Select(pane => pane.Id), requestedSession.PaneGroups.Select(pane => pane.Id));
        var displayLayoutMatches = ReferenceEquals(WorkspaceDisplayLayoutRoot, requestedSession.DisplayLayoutRoot);

        var isValid = selectedMatches
            && activeMatches
            && onlyRequestedActive
            && onlyRequestedVisibleHost
            && onlyRequestedVisibleListViews
            && displayPaneMatches
            && displayLayoutMatches;

        if (!isValid)
        {
            WriteDiagLog(
                $"event=workspace-switch-display-mismatch " +
                $"switchId={switchId} " +
                $"requestedSessionId={requestedSession.Id} " +
                $"selectedSessionId={GetSelectedWorkspaceSession()?.Id ?? "null"} " +
                $"activeSessionId={_activeWorkspaceSession?.Id ?? "null"} " +
                $"activeTrueSessionIds=[{string.Join("|", activeTrueSessionIds)}] " +
                $"visibleHosts=[{string.Join("|", visibleHostSessionIds)}] " +
                $"visibleListViewOwnerSessionIds=[{string.Join("|", visibleListViewSessionIds)}] " +
                $"displayPaneIds=[{string.Join("|", _workspaceDisplayPanes.Select(pane => pane.Id))}] " +
                $"requestedPaneIds=[{string.Join("|", requestedSession.PaneGroups.Select(pane => pane.Id))}] " +
                $"displayLayoutMatches={displayLayoutMatches}");
        }

        return isValid;
    }

    private List<string> GetVisibleWorkspaceHostSessionIds()
    {
        return _workspaceSessions
            .Select(session => (session, host: GetWorkspaceSessionHostElement(session)))
            .Select(item => (item.session, item.host, rect: item.host is null ? Rect.Empty : GetRectRelativeToWorkspaceSessionsHost(item.host)))
            .Where(item => HasDisplayRect(item.host, item.rect))
            .Select(item => item.session.Id)
            .ToList();
    }

    private List<string> GetVisibleWorkspaceListViewOwnerSessionIds()
    {
        var result = new List<string>();
        foreach (var listView in FindVisualChildren<ListView>(WorkspaceSessionsHost))
        {
            var rect = GetRectRelativeToWorkspaceSessionsHost(listView);
            if (!HasDisplayRect(listView, rect))
            {
                continue;
            }

            var owner = ResolveWorkspaceVisualOwner(listView);
            if (owner.Session is not null)
            {
                result.Add(owner.Session.Id);
            }
        }

        return result;
    }

    private static bool WorkspacePaneIdsMatch(IEnumerable<string> left, IEnumerable<string> right)
    {
        return left.SequenceEqual(right, StringComparer.Ordinal);
    }

    public static readonly DependencyProperty IsSideBySideDisplayActiveProperty =
        DependencyProperty.Register(
            nameof(IsSideBySideDisplayActive),
            typeof(bool),
            typeof(MainWindow),
            new PropertyMetadata(false));

    public bool IsSideBySideDisplayActive
    {
        get => (bool)GetValue(IsSideBySideDisplayActiveProperty);
        set => SetValue(IsSideBySideDisplayActiveProperty, value);
    }

    public static readonly DependencyProperty CurrentSubTabPlacementProperty =
        DependencyProperty.Register(
            nameof(CurrentSubTabPlacement),
            typeof(SubTabPlacement),
            typeof(MainWindow),
            new PropertyMetadata(SubTabPlacement.Horizontal, OnCurrentSubTabPlacementChanged));

    public static readonly DependencyProperty CurrentSubTabWpfOrientationProperty =
        DependencyProperty.Register(
            nameof(CurrentSubTabWpfOrientation),
            typeof(System.Windows.Controls.Orientation),
            typeof(MainWindow),
            new PropertyMetadata(System.Windows.Controls.Orientation.Horizontal));

    public static readonly DependencyProperty CurrentSubTabDragOrientationProperty =
        DependencyProperty.Register(
            nameof(CurrentSubTabDragOrientation),
            typeof(TabStripOrientation),
            typeof(MainWindow),
            new PropertyMetadata(TabStripOrientation.Horizontal));

    public SubTabPlacement CurrentSubTabPlacement
    {
        get => (SubTabPlacement)GetValue(CurrentSubTabPlacementProperty);
        set => SetValue(CurrentSubTabPlacementProperty, value);
    }

    public System.Windows.Controls.Orientation CurrentSubTabWpfOrientation
    {
        get => (System.Windows.Controls.Orientation)GetValue(CurrentSubTabWpfOrientationProperty);
        private set => SetValue(CurrentSubTabWpfOrientationProperty, value);
    }

    public TabStripOrientation CurrentSubTabDragOrientation
    {
        get => (TabStripOrientation)GetValue(CurrentSubTabDragOrientationProperty);
        private set => SetValue(CurrentSubTabDragOrientationProperty, value);
    }

    private static void OnCurrentSubTabPlacementChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MainWindow window && e.NewValue is SubTabPlacement placement)
        {
            window.CurrentSubTabWpfOrientation = placement == SubTabPlacement.Vertical
                ? System.Windows.Controls.Orientation.Vertical
                : System.Windows.Controls.Orientation.Horizontal;
            window.CurrentSubTabDragOrientation = placement == SubTabPlacement.Vertical
                ? TabStripOrientation.Vertical
                : TabStripOrientation.Horizontal;
        }
    }

    private FrameworkElement? GetWorkspaceSessionHostContainer(WorkspaceSession session)
    {
        return WorkspaceSessionsHost.ItemContainerGenerator.ContainerFromItem(session) as FrameworkElement;
    }

    private void SynchronizeWorkspaceSessionHostVisibility(string reason = "sync")
    {
        IsSideBySideDisplayActive = _displayedWorkspaceSessionIds.Count >= 2;
        var displayedSessions = GetDisplayedWorkspaceSessionsInTabOrder();
        var primary = PrimaryDisplayedWorkspaceSession;
        var secondary = SecondaryDisplayedWorkspaceSession;
        var isSideBySide = displayedSessions.Count >= 2 && primary is not null && secondary is not null;

        int primaryCol = -1;
        int secondaryCol = -1;

        foreach (var session in _workspaceSessions)
        {
            session.IsActiveSession = IsSameWorkspaceSession(session, _activeWorkspaceSession);

            if (GetWorkspaceSessionHostContainer(session) is not { } container)
            {
                continue;
            }

            if (isSideBySide)
            {
                if (IsSameWorkspaceSession(session, primary))
                {
                    Grid.SetColumn(container, 0);
                    Grid.SetColumnSpan(container, 1);
                    container.Visibility = Visibility.Visible;
                    primaryCol = 0;
                }
                else if (IsSameWorkspaceSession(session, secondary))
                {
                    Grid.SetColumn(container, 1);
                    Grid.SetColumnSpan(container, 1);
                    container.Visibility = Visibility.Visible;
                    secondaryCol = 1;
                }
                else
                {
                    container.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                if (IsSameWorkspaceSession(session, primary ?? _activeWorkspaceSession))
                {
                    Grid.SetColumn(container, 0);
                    Grid.SetColumnSpan(container, 2);
                    container.Visibility = Visibility.Visible;
                    primaryCol = 0;
                }
                else
                {
                    container.Visibility = Visibility.Collapsed;
                }
            }
        }

        if (WorkspaceSideBySideDivider is not null)
        {
            WorkspaceSideBySideDivider.Visibility = isSideBySide ? Visibility.Visible : Visibility.Collapsed;
        }

        var displayedIds = string.Join(",", _displayedWorkspaceSessionIds);
        _performanceLogger.Write(
            $"workspace-layout-synced reason={reason} " +
            $"displayedSessionIds=[{displayedIds}] " +
            $"activeSessionId={_activeWorkspaceSession?.Id ?? "null"} " +
            $"primarySessionId={primary?.Id ?? "null"} " +
            $"secondarySessionId={secondary?.Id ?? "null"} " +
            $"mode={(isSideBySide ? "side-by-side" : "single")} " +
            $"primaryColumn={primaryCol} " +
            $"secondaryColumn={secondaryCol} " +
            $"visualTreeRecreated=false sessionLoadTriggered=false");
    }

    private void SynchronizeWorkspaceSessionHostVisibility(WorkspaceSession requestedSession)
    {
        SynchronizeWorkspaceSessionHostVisibility($"requested:{requestedSession.Id}");
    }

    private WorkspaceSession? FindWorkspaceSessionForPane(FolderPane pane)
    {
        return _workspaceSessions.FirstOrDefault(s => s.PaneGroups.Any(p => ReferenceEquals(p, pane)));
    }

    private enum FocusRestoreStrategy
    {
        None,
        PreserveCurrentFocus,
        RestoreToLastActivePane,
        RestoreToListView
    }

    private bool IsCurrentActiveSessionAndPane(
        WorkspaceSession? session,
        out string skipReason,
        FolderPane? pane = null,
        long? requestId = null)
    {
        if (session is null)
        {
            skipReason = "session-null";
            return false;
        }
        if (!IsSameWorkspaceSession(session, _activeWorkspaceSession))
        {
            skipReason = $"not-active-session(requested={session.Id},active={_activeWorkspaceSession?.Id ?? "null"})";
            return false;
        }
        if (!_displayedWorkspaceSessionIds.Contains(session.Id))
        {
            skipReason = $"session-not-displayed(session={session.Id})";
            return false;
        }
        if (pane is not null)
        {
            var activePaneGroup = session.ActivePaneGroup ?? _activeWorkspacePaneGroup;
            if (activePaneGroup is not null && !ReferenceEquals(pane, activePaneGroup))
            {
                skipReason = $"not-active-pane(requested={pane.Id},active={activePaneGroup.Id})";
                return false;
            }
        }
        if (requestId.HasValue && requestId.Value < _previewGeneration)
        {
            skipReason = $"obsolete-request-id(requested={requestId.Value},current={_previewGeneration})";
            return false;
        }

        skipReason = string.Empty;
        return true;
    }

    private WorkspaceSession? ResolveWorkspaceSession(DependencyObject? target)
    {
        if (target is null)
        {
            return null;
        }

        if (target is FrameworkElement fe)
        {
            if (fe.DataContext is WorkspaceSession sessionFromDataContext)
            {
                return sessionFromDataContext;
            }
            if (fe.Tag is WorkspaceSession sessionFromTag)
            {
                return sessionFromTag;
            }
            if (fe is ContextMenu cm && cm.PlacementTarget is DependencyObject cmTarget)
            {
                return ResolveWorkspaceSession(cmTarget);
            }
            if (fe is MenuItem mi)
            {
                var parentCm = ItemsControl.ItemsControlFromItemContainer(mi) as ContextMenu;
                if (parentCm?.PlacementTarget is DependencyObject miTarget)
                {
                    return ResolveWorkspaceSession(miTarget);
                }
            }
            if (fe is System.Windows.Controls.Primitives.Popup popup && popup.PlacementTarget is DependencyObject popupTarget)
            {
                return ResolveWorkspaceSession(popupTarget);
            }
        }
        else if (target is FrameworkContentElement fce)
        {
            if (fce.DataContext is WorkspaceSession sessionFromDataContext)
            {
                return sessionFromDataContext;
            }
            if (fce.Tag is WorkspaceSession sessionFromTag)
            {
                return sessionFromTag;
            }
            if (fce.Parent is DependencyObject fceParent)
            {
                return ResolveWorkspaceSession(fceParent);
            }
        }

        var visualOwner = ResolveWorkspaceVisualOwner(target);
        if (visualOwner.Session is { } ownerSession)
        {
            return ownerSession;
        }

        return null;
    }

    private bool _isActivatingWorkspaceSession;

    private async Task ActivateDisplayedWorkspaceSessionAsync(
        WorkspaceSession session,
        string source,
        FocusRestoreStrategy focusStrategy = FocusRestoreStrategy.PreserveCurrentFocus)
    {
        if (!_displayedWorkspaceSessionIds.Contains(session.Id))
        {
            _performanceLogger.Write($"workspace-activation-skipped reason=not-displayed sessionId={session.Id} source={source}");
            return;
        }

        var previousSession = _activeWorkspaceSession;
        var isSessionChange = !IsSameWorkspaceSession(previousSession, session);
        if (isSessionChange)
        {
            BeginPreviewAwaitingExplicitSelection(
                "workspace-active-session-switch",
                session,
                session.ActivePaneGroup);
        }

        bool focusRestoreRequested = focusStrategy != FocusRestoreStrategy.None;
        bool focusRestoreExecuted = false;

        _activeWorkspaceSession = session;
        UpdateActiveWorkspaceSessionUi(session);

        _isActivatingWorkspaceSession = true;
        try
        {
            SynchronizeDisplayedWorkspaceState($"activate:{source}");
        }
        finally
        {
            _isActivatingWorkspaceSession = false;
        }

        // Keep the legacy active-session projection in step with the new
        // Active Session.  Displayed-pane ownership itself is derived from
        // _displayedWorkspaceSessionIds and is never inferred from this list.
        RefreshWorkspaceDisplayPanes($"activate:{source}", 0, session);
        UpdateWindowTitle();
        UpdateNavigationButtons();
        SynchronizeSharedFilterBox(session);

        RefreshPreviewForActiveSelection($"workspace-activate:{source}");

        if (focusStrategy == FocusRestoreStrategy.RestoreToLastActivePane && isSessionChange)
        {
            if (session.ActivePaneGroup is { } activePane)
            {
                var lv = GetFolderPaneListView(activePane);
                if (lv is not null)
                {
                    lv.Focus();
                    focusRestoreExecuted = true;
                }
            }
        }
        else if (focusStrategy == FocusRestoreStrategy.RestoreToListView)
        {
            if (GetActiveFolderPane() is { } currentPane && GetFolderPaneListView(currentPane) is { } lv)
            {
                lv.Focus();
                focusRestoreExecuted = true;
            }
        }

        var currentFocused = System.Windows.Input.Keyboard.FocusedElement?.GetType().Name ?? "null";
        _performanceLogger.Write(
            $"workspace-session-activated " +
            $"source={source} " +
            $"previousActiveSessionId={previousSession?.Id ?? "null"} " +
            $"newActiveSessionId={session.Id} " +
            $"displayedSessionIds=[{string.Join(",", _displayedWorkspaceSessionIds)}] " +
            $"activePaneId={session.ActivePaneId} " +
            $"focusedElement={currentFocused} " +
            $"tabSelectionUpdated=true " +
            $"sharedUiUpdated=true " +
            $"previewRequested=true " +
            $"reloadTriggered=false " +
            $"loadCanceled=false " +
            $"visualTreeRecreated=false " +
            $"focusRestoreRequested={focusRestoreRequested} " +
            $"focusRestoreExecuted={focusRestoreExecuted}");

        await Task.CompletedTask;
    }

    private async void MainWindow_PreviewGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is not DependencyObject newTarget)
        {
            return;
        }

        var oldSession = ResolveWorkspaceSession(e.OldFocus as DependencyObject);
        var newSession = ResolveWorkspaceSession(newTarget);

        if (newSession is not null
            && _displayedWorkspaceSessionIds.Contains(newSession.Id)
            && !IsSameWorkspaceSession(oldSession, newSession)
            && !IsSameWorkspaceSession(newSession, _activeWorkspaceSession))
        {
            await ActivateDisplayedWorkspaceSessionAsync(
                newSession,
                "preview-got-keyboard-focus",
                FocusRestoreStrategy.PreserveCurrentFocus);
        }
    }

    private async void WorkspaceSplitGrid_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        var session = ResolveWorkspaceSession(source);
        if (session is { } s && _displayedWorkspaceSessionIds.Contains(s.Id))
        {
            if (!IsSameWorkspaceSession(s, _activeWorkspaceSession))
            {
                await ActivateDisplayedWorkspaceSessionAsync(
                    s,
                    "split-grid-mouse-down",
                    FocusRestoreStrategy.PreserveCurrentFocus);
            }
        }
    }

    private bool IsWorkspaceSwitchRestoreInProgress => _workspaceSwitchRestoreDepth > 0;

    private static bool IsProgrammaticWorkspaceRestoreTrigger(string trigger)
    {
        return string.Equals(trigger, "subtab-selection-changed", StringComparison.Ordinal)
            || string.Equals(trigger, "active-pane-change", StringComparison.Ordinal);
    }

    private void WriteWorkspaceVisibleHostMismatchDiagnostics(
        int switchId,
        string requestedSessionId,
        IReadOnlyList<WorkspaceHostDiagnostics> visibleHostDiagnostics,
        WorkspaceHitTestDiagnostics hitTestDiagnostics)
    {
        if (!hitTestDiagnostics.IsResolved)
        {
            return;
        }

        var selectedSessionId = GetSelectedWorkspaceSession()?.Id ?? "null";
        var activeSessionId = _activeWorkspaceSession?.Id ?? "null";
        var activeTrueSessionIds = string.Join(
            "|",
            _workspaceSessions.Where(session => session.IsActiveSession).Select(session => session.Id));
        var visibleHostSessionIds = string.Join(
            "|",
            visibleHostDiagnostics.Where(info => info.HasDisplayRect).Select(info => info.SessionId));

        WriteDiagLog(
            $"event=workspace-visible-host-mismatch " +
            $"switchId={switchId} " +
            $"requestedSessionId={requestedSessionId} " +
            $"selectedSessionId={selectedSessionId} " +
            $"activeSessionId={activeSessionId} " +
            $"isActiveSessionIds=[{activeTrueSessionIds}] " +
            $"visibleHostSessionIds=[{visibleHostSessionIds}] " +
            $"hitTestSessionId={hitTestDiagnostics.SessionId}");
    }

    private bool HasUnresolvedWorkspacePaneViews(WorkspaceSession workspaceSession)
    {
        return workspaceSession.PaneGroups.Any(pane => GetFolderPaneListView(pane) == null);
    }

    private void WriteWorkspacePaneDiagnostics(string eventName, int switchId, WorkspaceSession workspaceSession)
    {
        try
        {
            int displayPanesCount = _workspaceDisplayPanes.Count;
            int paneGroupsCount = workspaceSession.PaneGroups.Count;
            bool splitGridLoaded = WorkspaceSplitGrid.IsLoaded;
            bool splitGridVisible = WorkspaceSplitGrid.Visibility == Visibility.Visible;
            
            var listViewsStatus = string.Join(", ", workspaceSession.PaneGroups.Select(p => {
                var lv = GetFolderPaneListView(p);
                return lv != null ? $"pane={p.Id}:lv=Found(Loaded={lv.IsLoaded},Visible={lv.IsVisible})" : $"pane={p.Id}:lv=Null";
            }));

            WriteWorkspaceSwitchLog(eventName, switchId, workspaceSession.Id, 
                $"displayPanesCount={displayPanesCount} paneGroupsCount={paneGroupsCount} " +
                $"splitGridLoaded={splitGridLoaded} splitGridVisible={splitGridVisible} " +
                $"listViews=[{listViewsStatus}]");
        }
        catch (Exception ex)
        {
            PerfLog.WriteVerbose($"workspace-switch-diag-error message={ex.Message}");
        }
    }

    private void WriteWorkspaceLayoutSyncDiagnostics(string trigger, int switchId, WorkspaceSession? sourceSession)
    {
        try
        {
            var activeSession = _activeWorkspaceSession;
            var selectedSession = GetSelectedWorkspaceSession();
            var displayPaneIds = string.Join(",", _workspaceDisplayPanes.Select(pane => pane.Id));
            var paneGroupIds = string.Join(",", _workspacePaneGroups.Select(pane => pane.Id));

            WriteDiagLog(
                $"event=workspace-layout-sync " +
                $"trigger=\"{trigger}\" " +
                $"switchId={switchId} " +
                $"activeSessionId={activeSession?.Id ?? "null"} " +
                $"selectedSessionId={selectedSession?.Id ?? "null"} " +
                $"sourceSessionId={sourceSession?.Id ?? "null"} " +
                $"activeLayoutRoot=\"{DebugDumpLayout(activeSession?.LayoutRoot)}\" " +
                $"activeDisplayLayoutRoot=\"{DebugDumpLayout(activeSession?.DisplayLayoutRoot)}\" " +
                $"selectedLayoutRoot=\"{DebugDumpLayout(selectedSession?.LayoutRoot)}\" " +
                $"selectedDisplayLayoutRoot=\"{DebugDumpLayout(selectedSession?.DisplayLayoutRoot)}\" " +
                $"sourceLayoutRoot=\"{DebugDumpLayout(sourceSession?.LayoutRoot)}\" " +
                $"sourceDisplayLayoutRoot=\"{DebugDumpLayout(sourceSession?.DisplayLayoutRoot)}\" " +
                $"sharedLayoutRoot=\"not-present\" " +
                $"sharedDisplayLayoutRoot=\"{DebugDumpLayout(WorkspaceDisplayLayoutRoot)}\" " +
                $"displayPaneIds=[{displayPaneIds}] " +
                $"paneGroupIds=[{paneGroupIds}]");
        }
        catch (Exception ex)
        {
            try
            {
                WriteDiagLog($"event=workspace-layout-sync-error trigger=\"{EscapeDiagValue(trigger)}\" switchId={switchId} message=\"{EscapeDiagValue(ex.Message)}\"");
            }
            catch { }
        }
    }

    private List<WorkspaceHostDiagnostics> WriteWorkspaceVisibleHostDiagnostics(
        string eventName,
        int switchId,
        WorkspaceSession requestedSession)
    {
        var results = new List<WorkspaceHostDiagnostics>();
        try
        {
            var selectedSession = GetSelectedWorkspaceSession();
            var activeSessionId = _activeWorkspaceSession?.Id ?? "null";
            var selectedSessionId = selectedSession?.Id ?? "null";
            var activeTrueSessionIds = string.Join(
                "|",
                _workspaceSessions.Where(session => session.IsActiveSession).Select(session => session.Id));

            foreach (var session in _workspaceSessions)
            {
                var host = GetWorkspaceSessionHostElement(session);
                var rect = host is null ? Rect.Empty : GetRectRelativeToWorkspaceSessionsHost(host);
                var hasDisplayRect = HasDisplayRect(host, rect);
                var info = new WorkspaceHostDiagnostics(session.Id, hasDisplayRect);
                results.Add(info);

                WriteDiagLog(
                    $"event={eventName} " +
                    $"switchId={switchId} " +
                    $"requestedSessionId={requestedSession.Id} " +
                    $"selectedSessionId={selectedSessionId} " +
                    $"activeSessionId={activeSessionId} " +
                    $"activeTrueSessionIds=[{activeTrueSessionIds}] " +
                    $"sessionId={session.Id} " +
                    $"isActiveSession={session.IsActiveSession} " +
                    $"hostFound={host is not null} " +
                    $"visibility={host?.Visibility.ToString() ?? "null"} " +
                    $"isVisible={host?.IsVisible.ToString() ?? "null"} " +
                    $"opacity={FormatDouble(host?.Opacity)} " +
                    $"zIndex={FormatZIndex(host)} " +
                    $"actualWidth={FormatDouble(host?.ActualWidth)} " +
                    $"actualHeight={FormatDouble(host?.ActualHeight)} " +
                    $"rect={FormatRect(rect)} " +
                    $"hasDisplayRect={hasDisplayRect} " +
                    $"presentationSourceNull={FormatPresentationSourceNull(host)} " +
                    $"isHitTestVisible={host?.IsHitTestVisible.ToString() ?? "null"}");

                WriteWorkspacePrimaryListViewDiagnostics(eventName, switchId, requestedSession, session);
            }
        }
        catch (Exception ex)
        {
            try
            {
                WriteDiagLog($"event=workspace-visible-host-diag-error switchId={switchId} requestedSessionId={requestedSession.Id} message=\"{EscapeDiagValue(ex.Message)}\"");
            }
            catch { }
        }

        return results;
    }

    private void WriteWorkspacePrimaryListViewDiagnostics(
        string eventName,
        int switchId,
        WorkspaceSession requestedSession,
        WorkspaceSession owningSession)
    {
        var primaryPane = owningSession.PaneGroups.FirstOrDefault(pane =>
            string.Equals(pane.Id, "primary", StringComparison.Ordinal));
        var listView = primaryPane is null ? null : GetFolderPaneListView(primaryPane);
        var rect = listView is null ? Rect.Empty : GetRectRelativeToWorkspaceSessionsHost(listView);
        var collapsedAncestor = listView is not null && HasCollapsedAncestor(listView);

        WriteDiagLog(
            $"event={eventName}-primary-listview " +
            $"switchId={switchId} " +
            $"requestedSessionId={requestedSession.Id} " +
            $"owningSessionId={owningSession.Id} " +
            $"listViewFound={listView is not null} " +
            $"paneHash={primaryPane?.GetHashCode() ?? 0} " +
            $"itemsCount={listView?.Items.Count ?? -1} " +
            $"actualWidth={FormatDouble(listView?.ActualWidth)} " +
            $"actualHeight={FormatDouble(listView?.ActualHeight)} " +
            $"visibility={listView?.Visibility.ToString() ?? "null"} " +
            $"isVisible={listView?.IsVisible.ToString() ?? "null"} " +
            $"hasCollapsedAncestor={collapsedAncestor} " +
            $"rect={FormatRect(rect)}");
    }

    private WorkspaceHitTestDiagnostics WriteWorkspaceHitTestDiagnostics(
        string eventName,
        int switchId,
        WorkspaceSession requestedSession)
    {
        try
        {
            var center = new Point(WorkspaceSessionsHost.ActualWidth / 2, WorkspaceSessionsHost.ActualHeight / 2);
            var inputHit = WorkspaceSessionsHost.InputHitTest(center) as DependencyObject;
            var visualHit = VisualTreeHelper.HitTest(WorkspaceSessionsHost, center)?.VisualHit;
            var hitSource = visualHit ?? inputHit;
            var owner = ResolveWorkspaceVisualOwner(hitSource);
            var activeTrueSessionIds = string.Join(
                "|",
                _workspaceSessions.Where(session => session.IsActiveSession).Select(session => session.Id));
            var visibleHosts = string.Join(
                "|",
                _workspaceSessions
                    .Select(session => (session, host: GetWorkspaceSessionHostElement(session)))
                    .Select(item => (item.session, item.host, rect: item.host is null ? Rect.Empty : GetRectRelativeToWorkspaceSessionsHost(item.host)))
                    .Where(item => HasDisplayRect(item.host, item.rect))
                    .Select(item => item.session.Id));

            WriteDiagLog(
                $"event={eventName} " +
                $"switchId={switchId} " +
                $"requestedSessionId={requestedSession.Id} " +
                $"selectedSessionId={GetSelectedWorkspaceSession()?.Id ?? "null"} " +
                $"activeSessionId={_activeWorkspaceSession?.Id ?? "null"} " +
                $"activeTrueSessionIds=[{activeTrueSessionIds}] " +
                $"visibleHosts=[{visibleHosts}] " +
                $"hostCenter={FormatPoint(center)} " +
                $"inputHitType={inputHit?.GetType().Name ?? "null"} " +
                $"visualHitType={visualHit?.GetType().Name ?? "null"} " +
                $"hitSessionId={owner.Session?.Id ?? "unresolved"} " +
                $"hitPaneId={owner.Pane?.Id ?? "null"} " +
                $"hitPaneHash={owner.Pane?.GetHashCode() ?? 0}");

            return new WorkspaceHitTestDiagnostics(owner.Session?.Id, owner.Pane?.Id);
        }
        catch (Exception ex)
        {
            try
            {
                WriteDiagLog($"event=workspace-hit-test-error switchId={switchId} requestedSessionId={requestedSession.Id} message=\"{EscapeDiagValue(ex.Message)}\"");
            }
            catch { }

            return new WorkspaceHitTestDiagnostics(null, null);
        }
    }

    private FrameworkElement? GetWorkspaceSessionHostElement(WorkspaceSession session)
    {
        if (WorkspaceSessionsHost.ItemContainerGenerator.ContainerFromItem(session) is not DependencyObject container)
        {
            return null;
        }

        return FindVisualChildren<Grid>(container)
            .FirstOrDefault(grid => ReferenceEquals(grid.DataContext, session));
    }

    private WorkspaceVisualOwner ResolveWorkspaceVisualOwner(DependencyObject? source)
    {
        var current = source;
        FolderPane? pane = null;
        WorkspaceSession? sessionHost = null;
        FrameworkElement? sessionHostElement = null;

        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: FolderPane currentPane })
            {
                pane ??= currentPane;
            }

            if (current is FrameworkElement { DataContext: WorkspaceSession session })
            {
                sessionHost = session;
                sessionHostElement = current as FrameworkElement;
                break;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        if (sessionHost is null
            || sessionHostElement is null
            || !HasDisplayRect(sessionHostElement, GetRectRelativeToWorkspaceSessionsHost(sessionHostElement)))
        {
            return new WorkspaceVisualOwner(null, null);
        }

        if (pane is null)
        {
            return new WorkspaceVisualOwner(sessionHost, null);
        }

        return sessionHost.PaneGroups.Any(candidate => ReferenceEquals(candidate, pane))
            ? new WorkspaceVisualOwner(sessionHost, pane)
            : new WorkspaceVisualOwner(null, null);
    }

    private Rect GetRectRelativeToWorkspaceSessionsHost(FrameworkElement element)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return Rect.Empty;
        }

        try
        {
            return element
                .TransformToAncestor(WorkspaceSessionsHost)
                .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }
        catch
        {
            return Rect.Empty;
        }
    }

    private static bool HasDisplayRect(FrameworkElement? element, Rect rect)
    {
        return element is not null
            && element.Visibility == Visibility.Visible
            && element.IsVisible
            && element.Opacity > 0
            && PresentationSource.FromVisual(element) is not null
            && rect.Width > 0
            && rect.Height > 0;
    }

    private static bool HasCollapsedAncestor(DependencyObject source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is UIElement { Visibility: Visibility.Collapsed })
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private static string FormatRect(Rect rect)
    {
        return rect.IsEmpty
            ? "empty"
            : $"{FormatDouble(rect.X)},{FormatDouble(rect.Y)},{FormatDouble(rect.Width)},{FormatDouble(rect.Height)}";
    }

    private static string FormatPoint(Point point)
    {
        return $"{FormatDouble(point.X)},{FormatDouble(point.Y)}";
    }

    private static string FormatDouble(double? value)
    {
        return value is null ? "null" : value.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string FormatZIndex(FrameworkElement? element)
    {
        return element is null ? "null" : Panel.GetZIndex(element).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string FormatPresentationSourceNull(FrameworkElement? element)
    {
        return element is null ? "null" : (PresentationSource.FromVisual(element) is null).ToString();
    }

    private static string EscapeDiagValue(string value)
    {
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    private sealed record WorkspaceHostDiagnostics(string SessionId, bool HasDisplayRect);

    private sealed record WorkspaceHitTestDiagnostics(string? SessionId, string? PaneId)
    {
        public bool IsResolved => !string.IsNullOrWhiteSpace(SessionId);
    }

    private sealed record WorkspaceVisualOwner(WorkspaceSession? Session, FolderPane? Pane);

    private void ApplyWorkspaceSessionSelection(WorkspaceSession workspaceSession, int switchId = 0)
    {
        WriteWorkspaceLayoutSyncDiagnostics("ApplyWorkspaceSessionSelection:before", switchId, workspaceSession);
        _activeWorkspaceSession = workspaceSession;
        UpdateActiveWorkspaceSessionUi(workspaceSession);
        ApplyWorkspaceSessionToFolderTabs();
        _workspacePaneGroups.Clear();
        foreach (var paneGroup in workspaceSession.PaneGroups)
        {
            _workspacePaneGroups.Add(paneGroup);
        }

        _activeWorkspacePaneGroup = workspaceSession.ActivePaneGroup
            ?? workspaceSession.PaneGroups.FirstOrDefault()
            ?? _primaryPaneGroup;
        if (workspaceSession.ActivePaneGroup is null && _activeWorkspacePaneGroup is not null)
        {
            workspaceSession.ActivePaneGroup = _activeWorkspacePaneGroup;
        }

        _workspacePaneUiController.ShowWorkspace(workspaceSession.ActivePaneGroup);
        UpdatePathDisplay(workspaceSession.RootPath);
        WriteWorkspaceLayoutSyncDiagnostics("ApplyWorkspaceSessionSelection:before-refresh", switchId, workspaceSession);
        RefreshWorkspaceDisplayPanes("ApplyWorkspaceSessionSelection", switchId, workspaceSession);
        WriteWorkspaceLayoutSyncDiagnostics("ApplyWorkspaceSessionSelection:after", switchId, workspaceSession);
    }

    private void ApplyWorkspacePostLoadState(WorkspaceSession workspaceSession, int switchId)
    {
        if (!CanApplyWorkspaceSwitch(switchId, workspaceSession))
        {
            WriteWorkspaceSwitchLog("workspace-switch-discard", switchId, workspaceSession.Id, "stale-switch");
            return;
        }

        if (workspaceSession.IsWorkspace)
        {
            foreach (var pane in workspaceSession.PaneGroups.ToList())
            {
                if (!CanApplyWorkspaceSwitch(switchId, workspaceSession))
                {
                    WriteWorkspaceSwitchLog("workspace-switch-discard", switchId, workspaceSession.Id, "stale-switch");
                    return;
                }

                ApplyColumnSettingsToWorkspacePane(pane);
            }
        }
        else
        {
            foreach (var pane in workspaceSession.PaneGroups.ToList())
            {
                if (!CanApplyWorkspaceSwitch(switchId, workspaceSession))
                {
                    WriteWorkspaceSwitchLog("workspace-switch-discard", switchId, workspaceSession.Id, "stale-switch");
                    return;
                }

                ApplyColumnSettingsToWorkspacePane(pane);
            }

            if (!CanApplyWorkspaceSwitch(switchId, workspaceSession))
            {
                WriteWorkspaceSwitchLog("workspace-switch-discard", switchId, workspaceSession.Id, "stale-switch");
                return;
            }

            ApplyColumnSettings();
        }

        if (!CanApplyWorkspaceSwitch(switchId, workspaceSession))
        {
            WriteWorkspaceSwitchLog("workspace-switch-discard", switchId, workspaceSession.Id, "stale-switch");
            return;
        }

        UpdateWindowTitle();

        var activePane = GetActiveFolderPane();
        if (activePane is not null)
        {
            RestoreActiveWorkspacePaneFocus(activePane, switchId, workspaceSession);
        }
    }

    private void RestoreActiveWorkspacePaneFocus(FolderPane activePane, int switchId = 0, WorkspaceSession? requestedSession = null)
    {
        if (switchId > 0
            && requestedSession is not null
            && !CanApplyWorkspaceSwitch(switchId, requestedSession))
        {
            WriteWorkspaceSwitchLog("workspace-switch-discard", switchId, requestedSession.Id, "stale-switch");
            return;
        }

        var listView = GetFolderPaneListView(activePane);
        if (listView is null || !listView.IsVisible || !listView.IsEnabled)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (switchId > 0
                && requestedSession is not null
                && !CanApplyWorkspaceSwitch(switchId, requestedSession))
            {
                WriteWorkspaceSwitchLog("workspace-switch-discard", switchId, requestedSession.Id, "stale-switch");
                return;
            }

            if (!IsActive)
            {
                return;
            }

            if (GetSelectedInternalPage() is not null)
            {
                return;
            }

            if (IsRenameInteractionActive() || _isFileDragInProgress)
            {
                return;
            }

            if (Keyboard.FocusedElement is DependencyObject focusedElement)
            {
                if (focusedElement is TextBox
                    || FindVisualParent<ContextMenu>(focusedElement) is not null
                    || FindVisualParent<MenuItem>(focusedElement) is not null)
                {
                    return;
                }
            }

            var currentListView = GetFolderPaneListView(activePane);
            if (currentListView is null || !currentListView.IsVisible || !currentListView.IsEnabled)
            {
                return;
            }

            currentListView.Focus();
            Keyboard.Focus(currentListView);
        }), DispatcherPriority.ContextIdle);
    }

    private async void DeviceChangeService_DrivesChanged()
    {
        await RequestDriveListRefreshAsync();
    }

    private async Task RequestDriveListRefreshAsync()
    {
        if (ActiveNavigation is not { } navigation
            || !SpecialLocationService.IsSpecialUri(navigation.CurrentPath))
        {
            return;
        }

        _driveListRefreshPending = true;
        await ProcessPendingDriveListRefreshAsync();
    }

    private async Task ProcessPendingDriveListRefreshAsync()
    {
        if (!_driveListRefreshPending || _driveListRefreshRunning)
        {
            return;
        }

        if (ActiveNavigation is not { } navigation
            || !SpecialLocationService.IsSpecialUri(navigation.CurrentPath))
        {
            _driveListRefreshPending = false;
            return;
        }

        if (!CanRefreshDriveListFromDeviceChange())
        {
            _performanceLogger.Write($"drive-change-refresh-deferred loading={_isLoading} rename={IsRenameInteractionActive()} drag={_isFileDragInProgress} fileOperation={_isFileOperationInProgress} selecting={_selectionInteraction.IsSelecting} autoScroll={_scrollBehavior.IsAutoScrolling}");
            return;
        }

        _driveListRefreshRunning = true;
        _driveListRefreshPending = false;
        try
        {
            _performanceLogger.Write("drive-change-refresh path=\"special://this-pc\"");
            await NavigateToFolderAsync(SpecialLocationService.ThisPcUri, NavigationKind.Refresh);
        }
        finally
        {
            _driveListRefreshRunning = false;
        }
    }

    private bool CanRefreshDriveListFromDeviceChange()
    {
        return InputSuppressionService.CanProcessBackgroundRefresh(GetInputBusyState())
            && ActiveNavigation is { } navigation
            && SpecialLocationService.IsSpecialUri(navigation.CurrentPath);
    }



    private static string NormalizePathForComparison(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }
        try
        {
            if (SpecialLocationService.IsSpecialUri(path))
            {
                return path.TrimEnd('/', '\\').ToLowerInvariant();
            }

            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
            {
                return EnsureTrailingSlash(fullPath).ToLowerInvariant();
            }

            return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();
        }
        catch
        {
            return path.TrimEnd('/', '\\').ToLowerInvariant();
        }
    }

    private static string EnsureTrailingSlash(string path)
    {
        if (path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar))
        {
            return path;
        }
        return path + Path.DirectorySeparatorChar;
    }

    private FolderPane? FindPaneForTab(FolderTab tab)
    {
        if (tab is null) return null;
        if (_primaryPaneGroup?.Tabs.Contains(tab) == true)
        {
            return _primaryPaneGroup;
        }
        foreach (var pane in GetDisplayedWorkspacePanes())
        {
            if (pane.Tabs.Contains(tab))
            {
                return pane;
            }
        }
        return null;
    }


    private static string FormatTimestamp(DateTimeOffset? timestamp)
    {
        return timestamp?.ToString("O") ?? "";
    }

    private async Task<bool> EnsureActiveFolderReadyForOperationAsync(string operation)
    {
        if (ActiveNavigation is not { } navigation || ActiveTab is not { } activeTab)
        {
            _performanceLogger.Write($"operation-blocked-no-active-tab operation={operation} selectedIndex={TabsControl.SelectedIndex} tabCount={_workspaceSessions.Count}");
            return false;
        }

        if (SpecialLocationService.IsSpecialUri(navigation.CurrentPath))
        {
            return true;
        }

        if (activeTab.IsDisconnected)
        {
            ShowDisconnectedStatus();
            _performanceLogger.Write($"operation-blocked-disconnected operation={operation} path=\"{navigation.CurrentPath}\" reason=tab-state");
            return false;
        }

        return await EnsurePathReadyForOperationAsync(navigation.CurrentPath, operation);
    }

    private async Task<bool> EnsurePathReadyForOperationAsync(string path, string operation)
    {
        if (SpecialLocationService.IsSpecialUri(path))
        {
            return true;
        }

        var availability = await _driveAvailabilityService.CheckAsync(path);
        var activePath = ActiveNavigation?.CurrentPath;
        if (availability.IsAvailable)
        {
            if (string.Equals(path, activePath, StringComparison.OrdinalIgnoreCase))
            {
                ClearActiveLocationDisconnected();
            }

            return true;
        }

        if (string.Equals(path, activePath, StringComparison.OrdinalIgnoreCase))
        {
            MarkActiveLocationDisconnected(availability, operation);
        }
        else
        {
            ShowDisconnectedStatus();
            _performanceLogger.Write($"operation-blocked-disconnected operation={operation} path=\"{path}\" root=\"{availability.RootPath}\" exists={availability.RootExists} ready={availability.IsReady} error=\"{availability.Error}\"");
        }

        return false;
    }

    private void MarkActiveLocationDisconnected(DriveAvailabilityResult availability, string reason)
    {
        if (ActiveTab is not { } activeTab || ActiveNavigation is not { } navigation)
        {
            return;
        }

        activeTab.MarkDisconnected();
        UpdateFolderWatchForOpenTabs();
        ShowDisconnectedStatus();
        UpdateNavigationButtons();
        _performanceLogger.Write($"location-disconnected reason={reason} path=\"{navigation.CurrentPath}\" root=\"{availability.RootPath}\" exists={availability.RootExists} ready={availability.IsReady} error=\"{availability.Error}\"");
    }

    private void ClearActiveLocationDisconnected()
    {
        if (ActiveTab is not { } activeTab || ActiveNavigation is not { } navigation)
        {
            return;
        }

        if (activeTab.IsDisconnected)
        {
            _performanceLogger.Write($"location-reconnected path=\"{navigation.CurrentPath}\"");
        }

        activeTab.ClearDisconnected();
    }

    private void RefreshItemsView(string reason)
    {
        // A later metadata/rename refresh must restore value-based ordering.
        // Materialized column sorts deliberately leave WPF's comparer unset.
        if (_normalListHasMaterializedSort && ActiveTabState is { } state)
        {
            ApplyTabSort(state);
            return;
        }
        _itemsViewRefreshCount++;
        IncrementReason(_itemsViewRefreshReasons, reason);
        if (_isLoading)
        {
            _performanceLogger.Write($"view-refresh-during-load id={_diagnosticLoadId} reason={reason} count={_itemsViewRefreshCount} items={_items.Count} path=\"{_currentLoadPath}\"");
        }

        ItemsView.Refresh();
    }

    private void ResetUpdateDiagnostics(int loadId)
    {
        _collectionChangedCount = 0;
        _collectionAddCount = 0;
        _collectionResetCount = 0;
        _collectionRemoveCount = 0;
        _itemsViewRefreshCount = 0;
        _sortApplyCount = 0;
        _sortClearCount = 0;
        _filterPredicateCount = 0;
        _fileEntryPropertyChangedCount = 0;
        _fileEntryIconPropertyChangedCount = 0;
        _statusSummaryCoordinator.ResetDiagnostics();
        _itemsViewRefreshReasons.Clear();
        _fileEntryPropertyChangedNames.Clear();
#if DEBUG
        _selectionChangedCount = 0;
        _scrollChangedCount = 0;
        _requestBringIntoViewCount = 0;
        _findScrollViewerCount = 0;
        _scrollBehavior.ResetDiagnostics();
#endif
    }

    private string GetUpdateDiagnosticsStatus()
    {
        var status = $"collectionChanged={_collectionChangedCount},collectionAdd={_collectionAddCount},collectionReset={_collectionResetCount},collectionRemove={_collectionRemoveCount},addRangeCalls={_addRangeCallCount},addRangeItems={_addRangeItemCount},viewRefresh={_itemsViewRefreshCount},refreshReasons={FormatDiagnosticCounts(_itemsViewRefreshReasons)},sortApply={_sortApplyCount},sortClear={_sortClearCount},filterPredicate={_filterPredicateCount},fileEntryPropertyChanged={_fileEntryPropertyChangedCount},iconPropertyChanged={_fileEntryIconPropertyChangedCount},propertyNames={FormatDiagnosticCounts(_fileEntryPropertyChangedNames)}";
#if DEBUG
        status += $",selectionChanged={_selectionChangedCount},scrollChanged={_scrollChangedCount},requestBringIntoView={_requestBringIntoViewCount},findScrollViewer={_findScrollViewerCount},scrollTick={_scrollBehavior.DiagnosticTickCount}";
#endif
        return status;
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_diagnosticLoadId == 0)
        {
            return;
        }

        _collectionChangedCount++;
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                _collectionAddCount++;
                break;
            case NotifyCollectionChangedAction.Reset:
                _collectionResetCount++;
                break;
            case NotifyCollectionChangedAction.Remove:
                _collectionRemoveCount++;
                break;
        }
    }

    private void FileEntry_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_diagnosticLoadId == 0)
        {
            return;
        }

        var propertyName = string.IsNullOrWhiteSpace(e.PropertyName) ? "(empty)" : e.PropertyName!;
        _fileEntryPropertyChangedCount++;
        IncrementReason(_fileEntryPropertyChangedNames, propertyName);
        if (string.Equals(propertyName, nameof(FileEntry.Icon), StringComparison.Ordinal))
        {
            _fileEntryIconPropertyChangedCount++;
        }
    }

    private static void IncrementReason(Dictionary<string, int> counts, string reason)
    {
        counts.TryGetValue(reason, out var count);
        counts[reason] = count + 1;
    }

    private static string FormatDiagnosticCounts(Dictionary<string, int> counts)
    {
        if (counts.Count == 0)
        {
            return "none";
        }

        return string.Join("|", counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}:{pair.Value}"));
    }

    private async Task RefreshItemsViewLayoutAsync()
    {
        await Dispatcher.InvokeAsync(() =>
        {
            RefreshItemsView("refresh-layout");
            ItemsList.Items.Refresh();
            ItemsList.UpdateLayout();
        }, DispatcherPriority.ContextIdle);
    }

    private void ConfigureBreadcrumbDragButton(Button button)
    {
        button.PreviewMouseLeftButtonDown += BreadcrumbButton_PreviewMouseLeftButtonDown;
        button.PreviewMouseMove += BreadcrumbButton_PreviewMouseMove;
    }

    private void BreadcrumbButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _breadcrumbDragStartPoint = e.GetPosition(this);
    }

    private void BreadcrumbButton_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed
            || _breadcrumbDragStartPoint is not { } startPoint
            || sender is not Button { Tag: string targetPath }
            || !IsTabDropDirectoryPath(targetPath))
        {
            return;
        }

        var currentPoint = e.GetPosition(this);
        if (Math.Abs(currentPoint.X - startPoint.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(currentPoint.Y - startPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var data = new DataObject(BreadcrumbFolderDragFormat, targetPath);
        try
        {
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Link);
        }
        finally
        {
            _breadcrumbDragStartPoint = null;
            ClearWorkspacePaneSubTabHover();
            ClearMainTabHover();
        }
        e.Handled = true;
    }

    private InputBusyState GetInputBusyState()
    {
        return new InputBusyState(
            _isLoading,
            IsRenameInteractionActive(),
            _isFileDragInProgress,
            _isFileOperationInProgress,
            _selectionInteraction.IsSelecting,
            _scrollBehavior.IsAutoScrolling);
    }

    private static int? GetTabShortcutIndex(Key key)
    {
        if (key is >= Key.D1 and <= Key.D9)
        {
            return (int)key - (int)Key.D1;
        }

        if (key is >= Key.NumPad1 and <= Key.NumPad9)
        {
            return (int)key - (int)Key.NumPad1;
        }

        return null;
    }

    private static void FocusAndSelectTextBox(TextBox textBox)
    {
        textBox.Focus();
        Keyboard.Focus(textBox);
        textBox.SelectAll();
    }


    private static bool IsAltKey(KeyEventArgs e)
    {
        return e.Key is Key.LeftAlt or Key.RightAlt
            || e.SystemKey is Key.LeftAlt or Key.RightAlt
            || e.ImeProcessedKey is Key.LeftAlt or Key.RightAlt;
    }

    private void LogPreviewKeyInput(string phase, KeyEventArgs e, bool trackedAltDown)
    {
        var modifiers = Keyboard.Modifiers;
        var shouldLog = (modifiers & ModifierKeys.Alt) == ModifierKeys.Alt
            || trackedAltDown
            || IsAltKey(e)
            || e.Key is Key.Left or Key.Right
            || e.SystemKey is Key.Left or Key.Right
            || e.ImeProcessedKey is Key.Left or Key.Right
            || e.Key is Key.BrowserBack or Key.BrowserForward
            || e.SystemKey is Key.BrowserBack or Key.BrowserForward
            || e.ImeProcessedKey is Key.BrowserBack or Key.BrowserForward;

        if (!shouldLog)
        {
            return;
        }

        _performanceLogger.Write($"preview-key phase={phase} key={e.Key} systemKey={e.SystemKey} imeProcessedKey={e.ImeProcessedKey} modifiers={modifiers} trackedAltDown={trackedAltDown}");
    }

    private static bool IsInsideListViewItem(DependencyObject? source)
    {
        return FindVisualParent<ListViewItem>(source) is not null;
    }

    private FileEntry? GetFileEntryFromNameHitTarget(DependencyObject? source)
    {
        return _fileListHitTest.GetFileEntryFromNameHitTarget(source);
    }

    private static FileEntry? GetFileEntryFromItemHitTarget(DependencyObject? source)
    {
        return FindVisualParent<ListViewItem>(source)?.DataContext as FileEntry;
    }

    private FileEntry? GetFileEntryFromDisplayedContentHitTarget(DependencyObject? source)
    {
        return _fileListHitTest.GetFileEntryFromDisplayedContentHitTarget(source);
    }

    private FileEntry? GetFileEntryFromRenameHitTarget(DependencyObject? source)
    {
        return _fileListHitTest.GetFileEntryFromRenameHitTarget(source);
    }

    private FileEntry? GetFileEntryFromDoubleClickHit(DependencyObject? source, Point itemsListPosition)
    {
        return _fileListHitTest.GetFileEntryFromDoubleClickHit(source, itemsListPosition);
    }

    private double GetVisibleColumnsWidth()
    {
        return ItemsList.View is GridView gridView
            ? gridView.Columns.Cast<GridViewColumn>().Sum(column => Math.Max(0, column.ActualWidth))
            : ItemsList.ActualWidth;
    }

    private bool IsFileListBackgroundHit(DependencyObject? source)
    {
        return _fileListHitTest.IsFileListBackgroundHit(source);
    }

    private bool IsInsideRenameTextBox(DependencyObject? source)
    {
        return _fileListHitTest.IsInsideRenameTextBox(source);
    }

    private bool IsInsideActiveRenameTextBox(DependencyObject? source)
    {
        if (_activeRenameEntry?.IsRenaming != true || source is null)
        {
            return false;
        }

        if (_activeRenameTextBox is not null && IsDescendantOf(source, _activeRenameTextBox))
        {
            return true;
        }

        var textBox = source as TextBox ?? FindVisualParent<TextBox>(source);
        return textBox?.DataContext is FileEntry entry
            && ReferenceEquals(entry, _activeRenameEntry)
            && entry.IsRenaming;
    }

    private void TrackActiveRenameTextBoxMouseDown(DependencyObject? source)
    {
        _activeRenameTextBoxMouseDown = IsInsideActiveRenameTextBox(source);
        if (_activeRenameTextBoxMouseDown)
        {
            var textBox = source as TextBox ?? FindVisualParent<TextBox>(source);
            if (textBox is not null)
            {
                PrepareRenameTextBoxMouseInput(textBox);
            }
            else
            {
                ClearFileDragStart();
                ClearPendingRenameClick();
                ClearWorkspacePanePendingMouseInput();
            }
        }
    }

    private bool TryCommitFileRenameOnExternalMouseDown(DependencyObject? source)
    {
        if (_activeRenameEntry is not { IsRenaming: true } entry)
        {
            return false;
        }

        if (IsInsideActiveRenameTextBox(source))
        {
            return true;
        }

        var textBox = _activeRenameTextBox;
        _activeRenameTextBoxMouseDown = false;
        if (textBox?.DataContext is FileEntry textBoxEntry && ReferenceEquals(textBoxEntry, entry))
        {
            entry.RenameText = textBox.Text;
        }

        _ = CommitFileRenameFromExternalMouseDownAsync(entry, textBox);
        return true;
    }

    private async Task CommitFileRenameFromExternalMouseDownAsync(FileEntry entry, TextBox? textBox)
    {
        try
        {
            var committed = await CommitRenameAsync(entry);
            if (!committed && entry.IsRenaming && textBox is not null)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    textBox.Focus();
                    Keyboard.Focus(textBox);
                }, DispatcherPriority.ContextIdle);
            }
        }
        catch (Exception ex)
        {
            LogException("file-rename-external-mousedown", ex);
        }
    }

    private void PrepareRenameTextBoxMouseInput(TextBox textBox)
    {
        _activeRenameTextBox = textBox;
        _activeRenameTextBoxMouseDown = true;
        ClearFileDragStart();
        ClearPendingRenameClick();
        ClearWorkspacePanePendingMouseInput();
    }

    private void ClearWorkspacePanePendingMouseInput()
    {
        _workspacePendingRangeSelectionStartPoint = null;
        _workspacePendingRangeSelectionClickEntry = null;
        _workspacePendingRangeSelectionStartAdditive = false;
        _workspacePendingRangeSelectionListView = null;
        _workspacePendingRangeSelectionPane = null;
        _pendingSingleSelectionClickEntry = null;
        _pendingSingleSelectionClickPoint = null;
        _pendingSingleSelectionClickPane = null;
        _pendingSingleSelectionClickListView = null;
        ClearFileDragStart();
        ClearPendingRenameClick();
    }

    private static bool IsDescendantOf(DependencyObject source, DependencyObject ancestor)
    {
        var current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private bool IsInsideScrollBar(DependencyObject? source)
    {
        return _fileListHitTest.IsInsideScrollBar(source);
    }

    private bool IsInsideItemsList(DependencyObject? source)
    {
        return _fileListHitTest.IsInsideItemsList(source);
    }

    private IReadOnlyList<FileEntry> GetSelectedEntries()
    {
        return GetActiveFolderPane() is { } pane
            ? GetSelectedEntries(pane)
            : [];
    }

    private IReadOnlyList<FileEntry> GetSelectedEntries(FolderPane pane)
    {
        if (GetFolderPaneListView(pane) is { } listView)
        {
            return listView.SelectedItems.OfType<FileEntry>().ToList();
        }

        var selectedPaths = pane.SelectedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return pane.FileList.Items
            .Where(entry => selectedPaths.Contains(entry.FullPath))
            .ToList();
    }

    private void SelectAllVisibleItems()
    {
        if (GetActiveFolderPane() is { } activePane && IsWorkspaceDisplayPane(activePane))
        {
            if (GetFolderPaneListView(activePane) is { } listView)
            {
                listView.SelectAll();
                listView.Focus();
                SyncPaneSelectionFromListView(activePane, listView);
            }

            return;
        }

        ItemsList.SelectAll();
        ItemsList.Focus();
        UpdateSelectedItemStatus();
    }

    private string GetDiagnosticViewMode()
    {
        if (_devListPerfOptions.DiagnosticRowStyleEnabled)
        {
            return "gridview-diagnostic-style";
        }

        return (ActiveTab?.State.ViewMode ?? _settingsService.Settings.DisplayMode).ToString().ToLowerInvariant();
    }

    private int GetRealizedChildCount()
    {
        return FindVisualChild<VirtualizingStackPanel>(ItemsList)?.Children.Count ?? -1;
    }

    private ScrollViewer? FindItemsScrollViewer()
    {
#if DEBUG
        if (_diagnosticLoadId != 0)
        {
            _findScrollViewerCount++;
        }
#endif
        return FindVisualChild<ScrollViewer>(ItemsList);
    }

    internal static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typedChild)
            {
                return typedChild;
            }

            var result = FindVisualChild<T>(child);
            if (result is not null)
            {
                return result;
            }
        }

        return null;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typedChild)
            {
                yield return typedChild;
            }

            foreach (var descendant in FindVisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? source)
        where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T typedSource)
            {
                return typedSource;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }

    private sealed record FileDragItem(string SourcePath, string Name, bool IsDirectory, bool IsTabOnly = false);

    private sealed record ClosedSubTabState(string PaneId, ClosedTabState TabState);

    private sealed record MainTabDemotionTarget(
        WorkspaceSession DraggedSession,
        FolderPane TargetPane);

    private sealed record ClosedWorkspaceSessionState(WorkspaceSession Session, int Index);

    private enum LastClosedKind
    {
        None,
        MainSession,
        SubTab
    }

    private enum SubTabAutoScrollDirection
    {
        None,
        Backward,
        Forward
    }

    private enum FileListDragAutoScrollDirection
    {
        None,
        Up,
        Down
    }

    private enum SubTabAutoScrollDragKind
    {
        None,
        SubTab,
        Folder
    }

    private sealed class WorkspaceRangeSelectionAdorner : Adorner
    {
        private static readonly Brush SelectionFill = new SolidColorBrush(Color.FromArgb(0x33, 0x5D, 0x9C, 0xEC));
        private static readonly Pen SelectionStroke = new(new SolidColorBrush(Color.FromArgb(0xCC, 0x5D, 0x9C, 0xEC)), 1);
        private Rect _selectionRect = Rect.Empty;

        public WorkspaceRangeSelectionAdorner(UIElement adornedElement)
            : base(adornedElement)
        {
            IsHitTestVisible = false;
        }

        public void Update(Rect selectionRect)
        {
            _selectionRect = selectionRect;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            if (_selectionRect.IsEmpty)
            {
                return;
            }

            drawingContext.PushClip(new RectangleGeometry(new Rect(AdornedElement.RenderSize)));
            drawingContext.DrawRectangle(SelectionFill, SelectionStroke, _selectionRect);
            drawingContext.Pop();
        }
    }

    private string? GetCurrentActivePath()
    {
        return GetActiveNavigationContext().Path;
    }

    private string? GetCurrentActivePathForTitle()
    {
        return GetActiveNavigationContext().Path;
    }

    private void UpdateWindowTitle()
    {
        if (GetSelectedInternalPage() is { } internalPage)
        {
            Title = $"FileKakari - {internalPage.Title}";
            return;
        }

        var path = GetCurrentActivePathForTitle();
        Title = string.IsNullOrWhiteSpace(path)
            ? "FileKakari"
            : $"FileKakari - {path}";
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ThemeManager.UpdateWindowTitleBar(this);
        WriteDiagLog("OnSourceInitialized called");

        System.Windows.Interop.ComponentDispatcher.ThreadPreprocessMessage += ComponentDispatcher_ThreadPreprocessMessage;
        WriteDiagLog("ComponentDispatcher registered successfully");
    }

    private void ComponentDispatcher_ThreadPreprocessMessage(ref System.Windows.Interop.MSG msg, ref bool handled)
    {
        const int WM_SYSKEYDOWN = 0x0104;
        const int VK_LEFT = 0x25;
        const int VK_RIGHT = 0x27;
        const int VK_UP = 0x26;

        if (msg.message == WM_SYSKEYDOWN)
        {
            int vk = (int)msg.wParam;
            if (vk == VK_LEFT || vk == VK_RIGHT || vk == VK_UP)
            {
                var modifiers = Keyboard.Modifiers;
                var hasControl = modifiers.HasFlag(ModifierKeys.Control);
                var hasShift = modifiers.HasFlag(ModifierKeys.Shift);
                var hasWin = modifiers.HasFlag(ModifierKeys.Windows);

                var altDown = modifiers.HasFlag(ModifierKeys.Alt)
                    || Keyboard.IsKeyDown(Key.LeftAlt)
                    || Keyboard.IsKeyDown(Key.RightAlt);

                if (altDown && !hasControl && !hasShift && !hasWin)
                {
                    var focusedTextBox = Keyboard.FocusedElement as TextBox;
                    var isRenameTextBoxFocused = focusedTextBox?.DataContext is FileEntry
                        || GetWorkspaceSession(focusedTextBox?.DataContext) is not null;

                    if (isRenameTextBoxFocused)
                    {
                        if (IsDiagLogEnabled) WriteDiagLog($"ThreadPreprocessMessage msg=0x{msg.message:X4} discarded vk={vk} reason=rename-focused");
                        return;
                    }

                    if (GetSelectedInternalPage() is not null)
                    {
                        if (IsDiagLogEnabled) WriteDiagLog($"ThreadPreprocessMessage msg=0x{msg.message:X4} discarded vk={vk} reason=internal-page-focused");
                        return;
                    }

                    if (vk == VK_LEFT)
                    {
                        if (IsDiagLogEnabled) WriteDiagLog($"shortcut=alt-left matched=true (msg=0x{msg.message:X4})");
                        _ = NavigateBackAsync();
                        handled = true;
                    }
                    else if (vk == VK_RIGHT)
                    {
                        if (IsDiagLogEnabled) WriteDiagLog($"shortcut=alt-right matched=true (msg=0x{msg.message:X4})");
                        _ = NavigateForwardAsync();
                        handled = true;
                    }
                    else if (vk == VK_UP)
                    {
                        if (IsDiagLogEnabled) WriteDiagLog($"shortcut=alt-up matched=true (msg=0x{msg.message:X4})");
                        _ = OpenParentAsync();
                        handled = true;
                    }
                }
            }
        }
    }
}

public class ObjectsEqualConverter : System.Windows.Data.IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        if (values is null || values.Length < 2)
        {
            return false;
        }

        var first = values[0];
        var second = values[1];

        if (first == DependencyProperty.UnsetValue || second == DependencyProperty.UnsetValue)
        {
            return false;
        }

        if (first is null && second is null)
        {
            return true;
        }

        if (first is null || second is null)
        {
            return false;
        }

        return Equals(first, second);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, System.Globalization.CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}

public class PaneCountToColumnsConverter : System.Windows.Data.IValueConverter

{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        if (value is int count)
        {
            return Math.Max(1, count);
        }
        return 1;
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}
