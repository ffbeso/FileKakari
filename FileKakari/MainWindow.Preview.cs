using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FileKakari.Preview;

namespace FileKakari;


public partial class MainWindow
{
    private static readonly TimeSpan PreviewLoadDelay = TimeSpan.FromMilliseconds(200);
    private static readonly BuiltInTextPreviewProvider SharedTextPreviewProvider = new();
    private readonly FilePreviewController _filePreviewController = new(new IFilePreviewProvider[]
    {
        SharedTextPreviewProvider,
        BuiltInImagePreviewProvider.Shared,
        new WebViewPreviewProvider(),
        new ShellPreviewHandlerProvider()
    });
    private static readonly System.Collections.Generic.HashSet<string> OfficeExtensions = new(System.StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".docm", ".dot", ".dotx", ".dotm",
        ".xls", ".xlsx", ".xlsm", ".xlt", ".xltx", ".xltm",
        ".ppt", ".pptx", ".pptm", ".pot", ".potx", ".potm", ".pps", ".ppsx", ".ppsm"
    };
    private static readonly System.Collections.Generic.HashSet<string> ExcelExtensions = new(System.StringComparer.OrdinalIgnoreCase)
    {
        ".xls", ".xlsx", ".xlsm", ".xlsb", ".ods"
    };

    private static bool IsExcelPreviewExtension(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var ext = Path.GetExtension(path);
        return ExcelExtensions.Contains(ext);
    }

    private static TimeSpan GetPreviewLoadDelay(string? path)
    {
        if (BuiltInImagePreviewProvider.CanPreviewPath(path))
            return TimeSpan.FromMilliseconds(30);
        return IsExcelPreviewExtension(path)
            ? TimeSpan.FromMilliseconds(400)
            : PreviewLoadDelay;
    }
    private CancellationTokenSource? _previewCancellation;
    private int _previewGeneration;
    private int _previewRequestSequence;
    private string _activePreviewRequestId = "";
    private string? _previewOwnerSessionId;
    private string? _currentPreviewPath;
    private PreviewDisplayRequest? _activePreviewDisplayRequest;
    private string? _currentTempMediaHtmlPath;
    private int _currentTempMediaHtmlGeneration = -1;
    private int _currentWebViewMediaGeneration = -1;
    private string _currentWebViewMediaType = "";
    private bool _currentWebViewMediaAutoPlayVideoSetting;
    private bool _currentWebViewMediaAutoPlayAudioSetting;
    private bool _currentWebViewMediaEffectiveAutoPlay;
    private bool _currentWebViewMediaEffectiveMuted;
    private GridLength _previewPaneHeight = new(210);
    private GridLength _previewPaneWidth = new(280);
    private bool _isWebViewInitialized;
    private string? _currentWebViewUri;
    private string _currentWebViewRequestId = "";
    private string _clearingWebViewRequestId = "";
    private string _blankWebViewNavigationRequestId = "";
    private int _blankWebViewNavigationGeneration = -1;
    private int _webViewNavigationGeneration;
    private FilePreviewInfo? _currentWebViewFileInfo;
    private bool _hasRetriedCurrentMhtml;
    private bool _isClearingWebView;
    private bool _isPreviewPaneTemporarilySuppressedForSettings;
    private bool _previewPaneWasVisibleBeforeSettings;
    private int _suppressPreviewForProgrammaticSelection;
    private readonly Stack<string> _programmaticSelectionOrigins = new();
    private PreviewAwaitState? _previewAwaitState;
    private PreviewExplicitSelectionIntent? _previewExplicitSelectionIntent;
    private PreviewExplicitMouseSelectionCandidate? _previewExplicitMouseSelectionCandidate;
    private long _nextPreviewExplicitInputSequenceId;
    private bool _isPreviewMaximized;
    private GridLength _previousPreviewRowHeight;
    private GridLength _previousPreviewColumnWidth;
    private const double DefaultPreviewPaneWidth = 280;
    private const double DefaultPreviewPaneHeight = 210;
    private const double MinPreviewPaneSize = 100;
    private const double MinFileListPaneSize = 180;
    private const double PreviewSplitterSize = 5;
    private static readonly Guid WindowsTxtPreviewerClsid = new("1531D583-8375-4D3F-B5FB-D23BBD169F22");

    private PreviewHostProcessManager? _previewHostProcessManager;
    private PreviewHostControl? _previewHostControl;
    private PreviewHostSessionCoordinator? _previewHostCoordinator;
    private string _activePreviewHostPaneId = "primary";
    private string _activePreviewSelectionSignature = "";
    private int _isPreviewPaneVisibleForHost;


    private bool IsPreviewPaneEnabledByUser => _settingsService.Settings.IsPreviewPaneVisible == true;

    private bool IsPreviewPaneTemporarilySuppressed => _isPreviewPaneTemporarilySuppressedForSettings;

    private bool IsPreviewPaneActuallyVisible => PreviewPane.Visibility == Visibility.Visible;

    private void PreviewToggleButton_Click(object sender, RoutedEventArgs e)
    {
        TogglePreviewPaneByUser();
        FocusActiveFileList();
    }

    private void PreviewToolbarButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button)
        {
            return;
        }

        button.ToolTip = _text.Get("PreviewTitle");
        button.SetResourceReference(ForegroundProperty, "TextBrush");
    }

    private void TogglePreviewPaneByUser()
    {
        SetPreviewPaneVisibleByUser(!IsPreviewPaneActuallyVisible);
    }

    private void PreviewCloseButton_Click(object sender, RoutedEventArgs e)
    {
        SetPreviewPaneVisibleByUser(false);
        FocusActiveFileList();
    }

    private void PreviewPane_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var hasControl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        if (hasControl && e.OriginalSource is DependencyObject source
            && FindVisualParent<ImagePreviewTile>(source) is { } tile)
        {
            tile.ZoomWheel(e);
            return;
        }
        var isTextPreview = PreviewTextBox.Visibility == Visibility.Visible;
        if (!hasControl && isTextPreview)
        {
            return;
        }

        MoveActivePreviewSelection(e.Delta > 0 ? -1 : 1);
        e.Handled = true;
    }

    private bool MoveActivePreviewSelection(int delta)
    {
        if (!IsPreviewPaneActuallyVisible || GetActivePreviewListView() is not { } listView)
        {
            return false;
        }

        return FileListKeyboardNavigation.MoveSelection(listView, delta);
    }

    private bool MoveActivePreviewSelectionPage(int delta)
    {
        if (delta == 0 || GetActivePreviewListView() is not { } listView)
        {
            return false;
        }

        if (listView.SelectedIndex < 0)
        {
            return MoveActivePreviewSelection(delta > 0 ? 1 : -1);
        }

        var currentIndex = listView.SelectedIndex;
        var rowHeight = (listView.ItemContainerGenerator.ContainerFromIndex(currentIndex) as FrameworkElement)?.ActualHeight;
        var effectiveRowHeight = rowHeight is > 0 ? rowHeight.Value : 24d;
        var pageSize = Math.Max(1, (int)Math.Floor(listView.ActualHeight / effectiveRowHeight));
        return MoveActivePreviewSelection(delta * pageSize);
    }

    private ListView? GetActivePreviewListView()
    {
        return GetActiveFolderPane() is { } pane
            ? GetFolderPaneListView(pane)
            : null;
    }

    private void FocusActiveFileList()
    {
        if (GetActivePreviewListView() is { IsVisible: true, IsEnabled: true } listView)
        {
            listView.Focus();
        }
    }

    private bool HandlePreviewNavigationKey(Key key)
    {
        if (!IsPreviewPaneActuallyVisible
            || Keyboard.FocusedElement is TextBox
            || Keyboard.Modifiers != ModifierKeys.None)
        {
            return false;
        }

        return key switch
        {
            Key.Up => MoveActivePreviewSelection(-1),
            Key.Down => MoveActivePreviewSelection(1),
            Key.PageUp => MoveActivePreviewSelectionPage(-1),
            Key.PageDown => MoveActivePreviewSelectionPage(1),
            _ => false
        };
    }

    private void MarkPreviewExplicitSelectionIntentForKeyboardNavigation(Key key)
    {
        if (key is not (Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            || Keyboard.Modifiers != ModifierKeys.None
            || Keyboard.FocusedElement is not DependencyObject focused
            || GetActivePreviewListView() is not { } activeListView)
        {
            return;
        }

        var focusedListView = focused as ListView ?? FindVisualParent<ListView>(focused);
        if (ReferenceEquals(focusedListView, activeListView)
            && GetActiveFolderPane() is { } pane)
        {
            BeginPreviewExplicitSelectionInput(pane, "keyboard-navigation");
        }
    }

    private void SetPreviewPaneVisibleByUser(bool isVisible)
    {
        _settingsService.Settings.IsPreviewPaneVisible = isVisible;
        Volatile.Write(ref _isPreviewPaneVisibleForHost, isVisible ? 1 : 0);
        if (!isVisible)
        {
            if (_isPreviewMaximized)
            {
                SetPreviewMaximized(false);
            }
            RememberPreviewPaneSize();

            _ = CancelAndClearPreviewAsync("preview-pane-closed");
            PreviewTitleText.Text = "";
            PreviewPane.Visibility = Visibility.Collapsed;
            PreviewGridSplitter.Visibility = Visibility.Collapsed;
            ApplyPreviewPanePlacement(isVisible: false);
            return;
        }

        PreviewPane.Visibility = Visibility.Visible;
        PreviewGridSplitter.Visibility = Visibility.Visible;
        ApplyPreviewPanePlacement(isVisible: true);
        RefreshPreviewForActiveSelection("preview-pane-opened", explicitlyRequested: true);
    }

    private void InitializePreviewPaneVisibilityFromSettings()
    {
        if (!IsPreviewPaneEnabledByUser)
        {
            Volatile.Write(ref _isPreviewPaneVisibleForHost, 0);
            ApplyPreviewPanePlacement(isVisible: false);
            return;
        }

        Volatile.Write(ref _isPreviewPaneVisibleForHost, 1);
        PreviewPane.Visibility = Visibility.Visible;
        PreviewGridSplitter.Visibility = Visibility.Visible;
        ApplyPreviewPanePlacement(isVisible: true);
    }

    private void HidePreviewPaneForSettingsPage()
    {
        if (IsPreviewPaneTemporarilySuppressed)
        {
            return;
        }

        _previewPaneWasVisibleBeforeSettings = IsPreviewPaneActuallyVisible;
        _isPreviewPaneTemporarilySuppressedForSettings = true;
        Volatile.Write(ref _isPreviewPaneVisibleForHost, 0);
        _previewHostCoordinator?.CancelActiveAttempt("settings-page-opened");
        if (!_previewPaneWasVisibleBeforeSettings)
        {
            PerfLog.Write("[MainWindow.Preview] Settings page opened with preview pane already hidden");
            return;
        }

        RememberPreviewPaneSize();
        PreviewShellHostContainer.Visibility = Visibility.Collapsed;
        PreviewPane.Visibility = Visibility.Collapsed;
        PreviewGridSplitter.Visibility = Visibility.Collapsed;
        if (!_isPreviewMaximized)
        {
            ApplyPreviewPanePlacement(isVisible: false);
        }

        PerfLog.Write("[MainWindow.Preview] Preview pane temporarily hidden for settings page");
    }

    private void RestorePreviewPaneAfterSettingsPage()
    {
        if (!IsPreviewPaneTemporarilySuppressed)
        {
            return;
        }

        var shouldRestore = _previewPaneWasVisibleBeforeSettings;
        _previewPaneWasVisibleBeforeSettings = false;
        _isPreviewPaneTemporarilySuppressedForSettings = false;
        if (!shouldRestore)
        {
            PerfLog.Write("[MainWindow.Preview] Settings page closed with no preview pane restore needed");
            return;
        }

        Volatile.Write(ref _isPreviewPaneVisibleForHost, 1);
        PreviewShellHostContainer.Visibility = Visibility.Collapsed;
        PreviewPane.Visibility = Visibility.Visible;
        PreviewGridSplitter.Visibility = _isPreviewMaximized
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (!_isPreviewMaximized)
        {
            ApplyPreviewPanePlacement(isVisible: true);
        }

        PerfLog.Write("[MainWindow.Preview] Preview pane restored after settings page");
    }

    private void ApplyPreviewPanePlacement(bool? isVisible = null)
    {
        var visible = isVisible ?? IsPreviewPaneActuallyVisible;
        if (_isPreviewMaximized && visible)
        {
            return;
        }
        var placement = AppSettings.NormalizePreviewPanePlacement(_settingsService.Settings.PreviewPanePlacement);

        Grid.SetRow(ItemsListHost, 0);
        Grid.SetColumn(ItemsListHost, 0);
        Grid.SetRowSpan(ItemsListHost, 1);
        Grid.SetColumnSpan(ItemsListHost, 1);
        Grid.SetRow(PreviewGridSplitter, placement == PreviewPanePlacement.Right ? 0 : 1);
        Grid.SetColumn(PreviewGridSplitter, placement == PreviewPanePlacement.Right ? 1 : 0);
        Grid.SetRow(PreviewPane, placement == PreviewPanePlacement.Right ? 0 : 2);
        Grid.SetColumn(PreviewPane, placement == PreviewPanePlacement.Right ? 2 : 0);

        if (placement == PreviewPanePlacement.Right)
        {
            PreviewPaneRow.Height = new GridLength(0);
            PreviewSplitterRow.Height = new GridLength(0);
            PreviewSplitterColumn.Width = visible ? new GridLength(5) : new GridLength(0);
            PreviewPaneColumn.Width = visible
                ? GetPreviewPaneWidthLength()
                : new GridLength(0);
            PreviewGridSplitter.ResizeDirection = GridResizeDirection.Columns;
            PreviewGridSplitter.ResizeBehavior = GridResizeBehavior.PreviousAndNext;
            PreviewGridSplitter.Height = double.NaN;
            PreviewGridSplitter.Width = 5;
            PreviewGridSplitter.HorizontalAlignment = HorizontalAlignment.Stretch;
            PreviewGridSplitter.VerticalAlignment = VerticalAlignment.Stretch;
            PreviewPane.BorderThickness = new Thickness(1, 0, 0, 0);
            return;
        }

        PreviewSplitterColumn.Width = new GridLength(0);
        PreviewPaneColumn.Width = new GridLength(0);
        PreviewSplitterRow.Height = visible ? new GridLength(5) : new GridLength(0);
        PreviewPaneRow.Height = visible
            ? GetPreviewPaneHeightLength()
            : new GridLength(0);
        PreviewGridSplitter.ResizeDirection = GridResizeDirection.Rows;
        PreviewGridSplitter.ResizeBehavior = GridResizeBehavior.PreviousAndNext;
        PreviewGridSplitter.Height = 5;
        PreviewGridSplitter.Width = double.NaN;
        PreviewGridSplitter.HorizontalAlignment = HorizontalAlignment.Stretch;
        PreviewGridSplitter.VerticalAlignment = VerticalAlignment.Stretch;
        PreviewPane.BorderThickness = new Thickness(0, 1, 0, 0);
    }

    private void RememberPreviewPaneSize()
    {
        if (_isPreviewMaximized || !IsPreviewPaneActuallyVisible)
        {
            return;
        }

        var placement = AppSettings.NormalizePreviewPanePlacement(_settingsService.Settings.PreviewPanePlacement);
        if (placement == PreviewPanePlacement.Right)
        {
            RememberPreviewPaneWidth(PreviewPaneColumn.ActualWidth);
            return;
        }

        RememberPreviewPaneHeight(PreviewPaneRow.ActualHeight);
    }

    private void InitializePreviewPaneSizeFromSettings()
    {
        PreviewContentViewport.SizeChanged += (_, _) => QueueImagePreviewResize();
        if (ItemsListHost.Parent is FrameworkElement layout)
        {
            layout.SizeChanged += (_, _) => ConstrainPreviewPaneToLayout();
        }
        _previewPaneWidth = new GridLength(GetValidPreviewPaneSize(
            _settingsService.Settings.PreviewPaneWidth,
            DefaultPreviewPaneWidth));
        _previewPaneHeight = new GridLength(GetValidPreviewPaneSize(
            _settingsService.Settings.PreviewPaneHeight,
            DefaultPreviewPaneHeight));
        SyncPreviewPaneSizeToSettings(_settingsService.Settings);
    }

    private void ConstrainPreviewPaneToLayout()
    {
        if (_isPreviewMaximized || !IsPreviewPaneActuallyVisible) return;
        var placement = AppSettings.NormalizePreviewPanePlacement(_settingsService.Settings.PreviewPanePlacement);
        if (placement == PreviewPanePlacement.Right)
        {
            var width = ClampPreviewPaneSize(PreviewPaneColumn.Width.Value, placement);
            if (Math.Abs(width - PreviewPaneColumn.Width.Value) > 0.5)
                PreviewPaneColumn.Width = new GridLength(width);
        }
        else
        {
            var height = ClampPreviewPaneSize(PreviewPaneRow.Height.Value, placement);
            if (Math.Abs(height - PreviewPaneRow.Height.Value) > 0.5)
                PreviewPaneRow.Height = new GridLength(height);
        }
    }

    private GridLength GetPreviewPaneWidthLength()
    {
        var width = ClampPreviewPaneSize(
            GetValidPreviewPaneSize(_previewPaneWidth.Value, DefaultPreviewPaneWidth),
            PreviewPanePlacement.Right);
        RememberPreviewPaneWidth(width);
        return new GridLength(width);
    }

    private GridLength GetPreviewPaneHeightLength()
    {
        var height = ClampPreviewPaneSize(
            GetValidPreviewPaneSize(_previewPaneHeight.Value, DefaultPreviewPaneHeight),
            PreviewPanePlacement.Bottom);
        RememberPreviewPaneHeight(height);
        return new GridLength(height);
    }

    private void RememberPreviewPaneWidth(double width)
    {
        var value = GetValidPreviewPaneSize(width, DefaultPreviewPaneWidth);
        value = ClampPreviewPaneSize(value, PreviewPanePlacement.Right);
        if (value <= 0)
        {
            return;
        }

        _previewPaneWidth = new GridLength(value);
        _settingsService.Settings.PreviewPaneWidth = value;
    }

    private void RememberPreviewPaneHeight(double height)
    {
        var value = GetValidPreviewPaneSize(height, DefaultPreviewPaneHeight);
        value = ClampPreviewPaneSize(value, PreviewPanePlacement.Bottom);
        if (value <= 0)
        {
            return;
        }

        _previewPaneHeight = new GridLength(value);
        _settingsService.Settings.PreviewPaneHeight = value;
    }

    private void SyncPreviewPaneSizeToSettings(AppSettings settings)
    {
        settings.PreviewPaneWidth = GetValidPreviewPaneSize(_previewPaneWidth.Value, DefaultPreviewPaneWidth);
        settings.PreviewPaneHeight = GetValidPreviewPaneSize(_previewPaneHeight.Value, DefaultPreviewPaneHeight);
    }

    private double ClampPreviewPaneSize(double value, PreviewPanePlacement placement)
    {
        return PreviewPaneSizing.Clamp(value, GetPreviewLayoutAvailableSize(placement),
            MinPreviewPaneSize, MinFileListPaneSize, PreviewSplitterSize);
    }

    private double GetPreviewLayoutAvailableSize(PreviewPanePlacement placement)
    {
        var parent = ItemsListHost.Parent as FrameworkElement;
        var available = placement == PreviewPanePlacement.Right
            ? parent?.ActualWidth ?? ActualWidth
            : parent?.ActualHeight ?? ActualHeight;
        return double.IsNaN(available) || double.IsInfinity(available) ? 0 : available;
    }

    private static double GetValidPreviewPaneSize(double? value, double fallback)
    {
        if (value is { } actual
            && !double.IsNaN(actual)
            && !double.IsInfinity(actual)
            && actual > 0)
        {
            return Math.Max(MinPreviewPaneSize, actual);
        }

        return fallback;
    }

    private void RefreshPreviewForActiveSelection(
        string source = "refresh-active-selection",
        bool explicitlyRequested = false,
        bool forcedRefresh = false)
    {
        if (!IsPreviewPaneActuallyVisible || InternalPageHost.Visibility == Visibility.Visible)
        {
            PreviewDiagnostics.Info(
                "Preview",
                $"RefreshPreviewForActiveSelection skipped source=\"{source}\" visible={IsPreviewPaneActuallyVisible} internalPageVisible={InternalPageHost.Visibility == Visibility.Visible} generation={_previewGeneration}");
            return;
        }

        if (_activeWorkspaceSession is not null && !IsCurrentActiveSessionAndPane(_activeWorkspaceSession, out var skipReason, null, null))
        {
            PreviewDiagnostics.Info("Preview", $"RefreshPreviewForActiveSelection skipped source=\"{source}\" reason=\"{skipReason}\"");
            return;
        }

        var activePane = GetActiveFolderPane();
        if (!explicitlyRequested
            && activePane is not null
            && IsPreviewAwaitingExplicitSelection(activePane, out var awaitSource))
        {
            if (PreviewDiagnostics.IsEnabled)
            {
                PreviewDiagnostics.Info(
                    "Preview",
                    $"RefreshPreviewForActiveSelection skipped source=\"{source}\" reason=\"awaiting-explicit-selection\" " +
                    $"sessionId=\"{FindSessionContainingPane(activePane)?.Id ?? "null"}\" paneId=\"{activePane.Id}\" " +
                    $"previewAwaitSource=\"{awaitSource}\"");
            }
            return;
        }

        if (explicitlyRequested)
        {
            EndPreviewAwaitingExplicitSelection(activePane, $"explicit-request:{source}");
        }

        SchedulePreview(GetSelectedEntries(), source, forcedRefresh);
    }

    private IDisposable SuppressPreviewForProgrammaticSelection(string origin)
    {
        _suppressPreviewForProgrammaticSelection++;
        _programmaticSelectionOrigins.Push(origin);
        return new PreviewSelectionSuppressionScope(this, origin);
    }

    private bool IsPreviewSuppressedForProgrammaticSelection(out string origin)
    {
        origin = _programmaticSelectionOrigins.TryPeek(out var currentOrigin)
            ? currentOrigin
            : "programmatic";
        return _suppressPreviewForProgrammaticSelection > 0 || _listViewRestore.IsRestoring;
    }

    private void BeginPreviewAwaitingExplicitSelection(
        string source,
        WorkspaceSession? targetSession = null,
        FolderPane? targetPane = null)
    {
        targetPane ??= targetSession?.ActivePaneGroup ?? GetActiveFolderPane();
        var targetState = targetPane?.ActiveTabState;
        targetSession ??= targetPane is null ? _activeWorkspaceSession : FindSessionContainingPane(targetPane);
        var preserveMouseClickIntent = targetPane is not null
            && _previewExplicitMouseSelectionCandidate is { } mouseCandidate
            && _previewExplicitSelectionIntent is { } existingIntent
            && mouseCandidate.InputSequenceId == existingIntent.InputSequenceId
            && DoesPreviewOwnerMatch(mouseCandidate, targetPane);
        _previewAwaitState = targetPane is null
            ? null
            : new PreviewAwaitState(
                targetSession?.Id,
                targetPane.Id,
                targetState?.Id,
                _previewGeneration,
                source);
        if (!preserveMouseClickIntent)
        {
            _previewExplicitSelectionIntent = null;
        }

        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"preview-await source={source} sessionId={targetSession?.Id ?? "null"} paneId={targetPane?.Id ?? "null"} " +
                $"stateId={targetState?.Id ?? "null"} selectedItemExists={GetSelectedEntries().Count > 0} " +
                $"previewCleared={IsPreviewPaneActuallyVisible} previewAwaitingExplicitSelection={_previewAwaitState is not null}");
        }
        if (IsPreviewPaneActuallyVisible)
        {
            _ = CancelAndClearPreviewAsync($"selection-restore:{source}");
        }
    }

    private bool IsPreviewAwaitingExplicitSelection(FolderPane pane, out string source)
    {
        if (_previewAwaitState is { } awaitState && DoesPreviewOwnerMatch(awaitState, pane))
        {
            source = awaitState.Source;
            return true;
        }

        source = "";
        return false;
    }

    private void BeginPreviewExplicitSelectionInput(
        FolderPane pane,
        string source,
        long? existingInputSequenceId = null,
        bool deferCompletion = false)
    {
        var state = pane.ActiveTabState;
        var inputSequenceId = existingInputSequenceId
            ?? Interlocked.Increment(ref _nextPreviewExplicitInputSequenceId);
        var awaitStateMatched = IsPreviewAwaitingExplicitSelection(pane, out _);
        _previewExplicitSelectionIntent = new PreviewExplicitSelectionIntent(
            FindSessionContainingPane(pane)?.Id,
            pane.Id,
            state?.Id,
            inputSequenceId,
            source,
            SelectionChangedRaised: false);

        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"preview-explicit-input inputSequenceId={inputSequenceId} source={source} " +
                $"sessionId={_previewExplicitSelectionIntent.SessionId ?? "null"} paneId={pane.Id} stateId={state?.Id ?? "null"} " +
                $"awaitStateMatched={awaitStateMatched} awaitStateCleared=false selectionChangedRaised=false " +
                "explicitPreviewRequested=false duplicateSuppressed=false");
        }

        if (!deferCompletion)
        {
            QueuePreviewExplicitSelectionInputCompletion(pane, inputSequenceId);
        }
    }

    private void BeginPreviewExplicitMouseSelectionCandidate(
        ListView listView,
        FolderPane pane,
        FileEntry entry,
        Point startPoint,
        bool dragCandidateCreated)
    {
        CancelPreviewExplicitMouseSelectionCandidate("superseded");

        var inputSequenceId = Interlocked.Increment(ref _nextPreviewExplicitInputSequenceId);
        _previewExplicitMouseSelectionCandidate = new PreviewExplicitMouseSelectionCandidate(
            FindSessionContainingPane(pane)?.Id,
            pane.Id,
            pane.ActiveTabState?.Id,
            inputSequenceId,
            listView,
            entry,
            startPoint);
        BeginPreviewExplicitSelectionInput(
            pane,
            "mouse-click",
            inputSequenceId,
            deferCompletion: true);

        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"file-drag-input inputSequenceId={inputSequenceId} source=mouse-click " +
                $"paneId={pane.Id} mouseDown=true dragCandidateCreated={dragCandidateCreated} " +
                "dragThresholdExceeded=false dragStarted=false explicitClickCanceled=false " +
                "mouseUp=false previewRequested=false duplicateSuppressed=false handled=false");
        }
    }

    private void CancelPreviewExplicitMouseSelectionCandidateForDrag(
        ListView listView,
        FolderPane pane,
        MouseEventArgs e,
        string source)
    {
        if (_previewExplicitMouseSelectionCandidate is not { } candidate
            || !ReferenceEquals(candidate.ListView, listView)
            || !DoesPreviewOwnerMatch(candidate, pane)
            || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var position = e.GetPosition(listView);
        if (Math.Abs(position.X - candidate.StartPoint.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - candidate.StartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _previewExplicitMouseSelectionCandidate = null;
        if (_previewExplicitSelectionIntent?.InputSequenceId == candidate.InputSequenceId)
        {
            _previewExplicitSelectionIntent = null;
        }

        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"file-drag-input inputSequenceId={candidate.InputSequenceId} source={source} " +
                $"paneId={pane.Id} mouseDown=true dragCandidateCreated=true dragThresholdExceeded=true " +
                "dragStarted=false explicitClickCanceled=true mouseUp=false previewRequested=false " +
                "duplicateSuppressed=true handled=false");
        }
    }

    private void CompletePreviewExplicitMouseSelectionCandidate(
        ListView listView,
        FolderPane pane,
        MouseButtonEventArgs e,
        string source)
    {
        if (_previewExplicitMouseSelectionCandidate is not { } candidate
            || !ReferenceEquals(candidate.ListView, listView)
            || !DoesPreviewOwnerMatch(candidate, pane))
        {
            return;
        }

        _previewExplicitMouseSelectionCandidate = null;
        var position = e.GetPosition(listView);
        var exceededThreshold = Math.Abs(position.X - candidate.StartPoint.X) >= SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(position.Y - candidate.StartPoint.Y) >= SystemParameters.MinimumVerticalDragDistance;
        var selected = listView.SelectedItems.OfType<FileEntry>().Contains(candidate.Entry);
        if (e.ChangedButton != MouseButton.Left || exceededThreshold || !selected)
        {
            if (_previewExplicitSelectionIntent?.InputSequenceId == candidate.InputSequenceId)
            {
                _previewExplicitSelectionIntent = null;
            }

            if (PerfLog.IsVerboseWriteActive)
            {
                PerfLog.WriteVerbose(
                    $"file-drag-input inputSequenceId={candidate.InputSequenceId} source={source} paneId={pane.Id} " +
                    $"mouseDown=true dragCandidateCreated=true dragThresholdExceeded={exceededThreshold} " +
                    "dragStarted=false explicitClickCanceled=true mouseUp=true previewRequested=false " +
                    $"duplicateSuppressed=true skipReason={(e.ChangedButton != MouseButton.Left ? "non-left-mouse-up" : !selected ? "entry-not-selected" : "drag-threshold-exceeded")}");
            }
            return;
        }

        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"file-drag-input inputSequenceId={candidate.InputSequenceId} source={source} paneId={pane.Id} " +
                "mouseDown=true dragCandidateCreated=true dragThresholdExceeded=false dragStarted=false " +
                "explicitClickCanceled=false mouseUp=true previewRequested=false duplicateSuppressed=false handled=false");
        }
        QueuePreviewExplicitSelectionInputCompletion(pane, candidate.InputSequenceId);
    }

    private void CancelPreviewExplicitMouseSelectionCandidate(string skipReason)
    {
        if (_previewExplicitMouseSelectionCandidate is not { } candidate)
        {
            return;
        }

        _previewExplicitMouseSelectionCandidate = null;
        if (_previewExplicitSelectionIntent?.InputSequenceId == candidate.InputSequenceId)
        {
            _previewExplicitSelectionIntent = null;
        }

        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"file-drag-input inputSequenceId={candidate.InputSequenceId} source=mouse-click paneId={candidate.PaneId} " +
                $"explicitClickCanceled=true previewRequested=false duplicateSuppressed=true skipReason={skipReason}");
        }
    }

    private void CompletePreviewRangeSelection(FolderPane? pane)
    {
        if (pane is null || !ReferenceEquals(pane, GetActiveFolderPane())) return;

        CancelPreviewExplicitMouseSelectionCandidate("range-selection-completed");
        BeginPreviewExplicitSelectionInput(pane, "range-selection");
    }

    private void QueuePreviewExplicitSelectionInputCompletion(FolderPane pane, long inputSequenceId)
    {
        _ = Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() => CompletePreviewExplicitSelectionInput(pane, inputSequenceId)));
    }

    private void CompletePreviewExplicitSelectionInput(FolderPane pane, long inputSequenceId)
    {
        if (_previewExplicitSelectionIntent is not { } intent
            || intent.InputSequenceId != inputSequenceId
            || !DoesPreviewOwnerMatch(intent, pane))
        {
            if (PerfLog.IsVerboseWriteActive)
            {
                PerfLog.WriteVerbose(
                    $"preview-explicit-input inputSequenceId={inputSequenceId} source=dispatcher " +
                    "explicitPreviewRequested=false duplicateSuppressed=true skipReason=superseded-or-owner-changed");
            }
            return;
        }

        _previewExplicitSelectionIntent = null;
        var awaitStateMatched = IsPreviewAwaitingExplicitSelection(pane, out var awaitSource);
        if (awaitStateMatched)
        {
            _previewAwaitState = null;
        }

        if (!ReferenceEquals(pane, GetActiveFolderPane())
            || GetFolderPaneListView(pane) is not { } listView)
        {
            if (PerfLog.IsVerboseWriteActive)
            {
                PerfLog.WriteVerbose(
                    $"preview-explicit-input inputSequenceId={inputSequenceId} source={intent.Source} " +
                    $"sessionId={intent.SessionId ?? "null"} paneId={pane.Id} stateId={pane.ActiveTabState?.Id ?? "null"} " +
                    $"awaitStateMatched={awaitStateMatched} awaitStateCleared={awaitStateMatched} " +
                    $"selectionChangedRaised={intent.SelectionChangedRaised} explicitPreviewRequested=false duplicateSuppressed=false " +
                    "skipReason=inactive-or-unresolved-pane");
            }
            return;
        }

        var selectedEntries = listView.SelectedItems.OfType<FileEntry>().ToList();
        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"preview-explicit-input inputSequenceId={inputSequenceId} source={intent.Source} " +
                $"sessionId={intent.SessionId ?? "null"} paneId={pane.Id} stateId={pane.ActiveTabState?.Id ?? "null"} " +
                $"awaitStateMatched={awaitStateMatched} awaitStateCleared={awaitStateMatched} " +
                $"selectionChangedRaised={intent.SelectionChangedRaised} explicitPreviewRequested=true duplicateSuppressed=false " +
                $"awaitSource={awaitSource}");
        }
        RequestPreviewFromUserSelection(pane, selectedEntries, $"explicit-input:{intent.Source}:{inputSequenceId}");
    }

    private bool TryRecordPreviewExplicitSelectionChanged(FolderPane pane)
    {
        if (_previewExplicitSelectionIntent is not { } intent
            || !DoesPreviewOwnerMatch(intent, pane))
        {
            return false;
        }

        _previewExplicitSelectionIntent = intent with { SelectionChangedRaised = true };
        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"preview-explicit-input inputSequenceId={intent.InputSequenceId} source={intent.Source} " +
                $"sessionId={intent.SessionId ?? "null"} paneId={pane.Id} stateId={pane.ActiveTabState?.Id ?? "null"} " +
                "selectionChangedRaised=true explicitPreviewRequested=false duplicateSuppressed=true");
        }
        return true;
    }

    private void EndPreviewAwaitingExplicitSelection(FolderPane? pane, string source)
    {
        if (pane is null || !IsPreviewAwaitingExplicitSelection(pane, out _))
        {
            return;
        }

        _previewAwaitState = null;
        _previewExplicitSelectionIntent = null;
        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"preview-await-released source={source} sessionId={FindSessionContainingPane(pane)?.Id ?? "null"} " +
                $"paneId={pane.Id} stateId={pane.ActiveTabState?.Id ?? "null"} previewAwaitingExplicitSelection=false");
        }
    }

    private bool DoesPreviewOwnerMatch(PreviewOwnerState owner, FolderPane pane)
    {
        var state = pane.ActiveTabState;
        return string.Equals(owner.SessionId, FindSessionContainingPane(pane)?.Id, StringComparison.Ordinal)
            && string.Equals(owner.PaneId, pane.Id, StringComparison.Ordinal)
            && string.Equals(owner.StateId, state?.Id, StringComparison.Ordinal);
    }

    private void RequestPreviewFromUserSelection(FolderPane pane, IReadOnlyList<FileEntry> selectedEntries, string source)
    {
        if (PerfLog.IsVerboseWriteActive)
        {
            PerfLog.WriteVerbose(
                $"preview-selection source={source} sessionId={FindSessionContainingPane(pane)?.Id ?? "null"} paneId={pane.Id} " +
                $"selectedPath=\"{Path.GetFileName(selectedEntries.Count == 1 ? selectedEntries[0].FullPath : "")}\" " +
                "selectionChangeOrigin=user previewSuppressed=false previewRequested=true");
        }
        SchedulePreview(selectedEntries, source);
    }

    private void LogPreviewSelectionSuppressed(FolderPane pane, IReadOnlyList<FileEntry> selectedEntries, string source, string origin, string skipReason)
    {
        if (!PerfLog.IsVerboseWriteActive)
        {
            return;
        }

        PerfLog.WriteVerbose(
            $"preview-selection source={source} sessionId={FindSessionContainingPane(pane)?.Id ?? "null"} paneId={pane.Id} " +
            $"selectedPath=\"{Path.GetFileName(selectedEntries.Count == 1 ? selectedEntries[0].FullPath : "")}\" " +
            $"selectionChangeOrigin={origin} previewSuppressed=true previewRequested=false skipReason={skipReason}");
    }

    private sealed class PreviewSelectionSuppressionScope : IDisposable
    {
        private readonly MainWindow _owner;
        private readonly string _origin;
        private bool _disposed;

        public PreviewSelectionSuppressionScope(MainWindow owner, string origin)
        {
            _owner = owner;
            _origin = origin;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_owner._programmaticSelectionOrigins.Count > 0
                && string.Equals(_owner._programmaticSelectionOrigins.Peek(), _origin, StringComparison.Ordinal))
            {
                _owner._programmaticSelectionOrigins.Pop();
            }
            else
            {
                _owner._programmaticSelectionOrigins.Clear();
            }

            _owner._suppressPreviewForProgrammaticSelection = Math.Max(0, _owner._suppressPreviewForProgrammaticSelection - 1);
        }
    }

    private abstract record PreviewOwnerState(string? SessionId, string PaneId, string? StateId);

    private sealed record PreviewAwaitState(
        string? SessionId,
        string PaneId,
        string? StateId,
        int Generation,
        string Source) : PreviewOwnerState(SessionId, PaneId, StateId);

    private sealed record PreviewExplicitSelectionIntent(
        string? SessionId,
        string PaneId,
        string? StateId,
        long InputSequenceId,
        string Source,
        bool SelectionChangedRaised) : PreviewOwnerState(SessionId, PaneId, StateId);

    private sealed record PreviewExplicitMouseSelectionCandidate(
        string? SessionId,
        string PaneId,
        string? StateId,
        long InputSequenceId,
        ListView ListView,
        FileEntry Entry,
        Point StartPoint) : PreviewOwnerState(SessionId, PaneId, StateId);

    private enum PreviewDisplayRequestState
    {
        None,
        Scheduled,
        Loading,
        Displayed,
        Failed,
        Disposed
    }

    private sealed record PreviewFileRevision(long LastWriteTimeUtcTicks, long Length);

    private sealed record PreviewDisplayKey(
        string? SessionId,
        string PaneId,
        string? StateId,
        string NormalizedPath,
        FilePreviewKind? PreviewKind,
        bool PreviewPaneVisible,
        PreviewFileRevision FileRevision);

    private sealed record PreviewDisplayRequest(
        PreviewDisplayKey Key,
        PreviewDisplayRequestState State,
        string RequestId,
        int Generation);

    private PreviewDisplayKey? TryCreatePreviewDisplayKey(FileEntry entry)
    {
        var pane = GetActiveFolderPane();
        if (pane is null)
        {
            return null;
        }

        var session = FindSessionContainingPane(pane) ?? _activeWorkspaceSession;
        if (session is null || entry.Size is null)
        {
            return null;
        }

        return new PreviewDisplayKey(
            session.Id,
            pane.Id,
            pane.ActiveTabState?.Id,
            Path.GetFullPath(entry.FullPath),
            PreviewKind: null,
            PreviewPaneVisible: IsPreviewPaneActuallyVisible,
            new PreviewFileRevision(entry.ModifiedAt.ToUniversalTime().Ticks, entry.Size.Value));
    }

    private bool TrySuppressDuplicatePreviewRequest(PreviewDisplayKey requestedKey, string source)
    {
        if (_activePreviewDisplayRequest is not { } current
            || current.State is not (PreviewDisplayRequestState.Scheduled or PreviewDisplayRequestState.Loading or PreviewDisplayRequestState.Displayed)
            || !IsSamePreviewDisplayKey(current.Key, requestedKey))
        {
            return false;
        }

        if (PreviewDiagnostics.IsEnabled)
        {
            PreviewDiagnostics.Info(
                "Preview",
                $"preview-duplicate-skip source=\"{source}\" requestedKey=\"{FormatPreviewDisplayKey(requestedKey)}\" " +
                $"currentKey=\"{FormatPreviewDisplayKey(current.Key)}\" currentState={current.State} " +
                $"currentRequestId=\"{current.RequestId}\" duplicateSuppressed=true forcedRefresh=false " +
                "suppressionReason=\"same-active-preview\"");
        }
        return true;
    }

    private static bool IsSamePreviewDisplayKey(PreviewDisplayKey current, PreviewDisplayKey requested)
    {
        return string.Equals(current.SessionId, requested.SessionId, StringComparison.Ordinal)
            && string.Equals(current.PaneId, requested.PaneId, StringComparison.Ordinal)
            && string.Equals(current.StateId, requested.StateId, StringComparison.Ordinal)
            && string.Equals(current.NormalizedPath, requested.NormalizedPath, StringComparison.OrdinalIgnoreCase)
            && current.PreviewPaneVisible == requested.PreviewPaneVisible
            && current.FileRevision == requested.FileRevision
            // The provider kind is resolved asynchronously.  A request with an unknown kind
            // matches the already-resolved kind for this same display identity.
            && (requested.PreviewKind is null
                || current.PreviewKind is null
                || current.PreviewKind == requested.PreviewKind);
    }

    private void UpdateActivePreviewDisplayState(
        string requestId,
        int generation,
        PreviewDisplayRequestState state,
        FilePreviewKind? previewKind,
        string source,
        string reason)
    {
        if (_activePreviewDisplayRequest is not { } current
            || !string.Equals(current.RequestId, requestId, StringComparison.Ordinal)
            || current.Generation != generation)
        {
            return;
        }

        var key = previewKind is null || current.Key.PreviewKind == previewKind
            ? current.Key
            : current.Key with { PreviewKind = previewKind };
        _activePreviewDisplayRequest = current with { Key = key, State = state };
        LogPreviewDisplayState("preview-request-state", source, _activePreviewDisplayRequest, forcedRefresh: false, reason);
    }

    private void MarkActivePreviewDisplayDisposed(string reason)
    {
        if (_activePreviewDisplayRequest is not { } current
            || current.State == PreviewDisplayRequestState.Disposed)
        {
            return;
        }

        _activePreviewDisplayRequest = current with { State = PreviewDisplayRequestState.Disposed };
        LogPreviewDisplayState("preview-request-state", reason, _activePreviewDisplayRequest, forcedRefresh: false, "disposed");
    }

    private static string FormatPreviewDisplayKey(PreviewDisplayKey key)
    {
        var pathHash = StringComparer.OrdinalIgnoreCase.GetHashCode(key.NormalizedPath).ToString("X8");
        var fileName = Path.GetFileName(key.NormalizedPath);
        return $"sessionId={key.SessionId ?? "null"};paneId={key.PaneId};stateId={key.StateId ?? "null"};" +
            $"fileName={fileName};pathHash={pathHash};kind={key.PreviewKind?.ToString() ?? "pending"};" +
            $"visible={key.PreviewPaneVisible};revision={key.FileRevision.LastWriteTimeUtcTicks}:{key.FileRevision.Length}";
    }

    private static void LogPreviewDisplayState(
        string eventName,
        string source,
        PreviewDisplayRequest request,
        bool forcedRefresh,
        string reason)
    {
        if (!PreviewDiagnostics.IsEnabled)
        {
            return;
        }

        PreviewDiagnostics.Info(
            "Preview",
            $"{eventName} source=\"{source}\" key=\"{FormatPreviewDisplayKey(request.Key)}\" " +
            $"state={request.State} requestId=\"{request.RequestId}\" generation={request.Generation} " +
            $"forcedRefresh={forcedRefresh} reason=\"{reason}\"");
    }

    private void SchedulePreview(IReadOnlyList<FileEntry> selectedEntries, string source = "unspecified", bool forcedRefresh = false)
    {
        if (!IsPreviewPaneActuallyVisible)
        {
            PreviewDiagnostics.Info("Preview", $"SchedulePreview skipped source=\"{source}\" reason=\"preview-pane-hidden\" generation={_previewGeneration}");
            return;
        }

        PreviewDisplayKey? requestedKey = null;
        if (selectedEntries.Count == 1 && !selectedEntries[0].IsDirectory)
        {
            requestedKey = TryCreatePreviewDisplayKey(selectedEntries[0]);
            if (!forcedRefresh
                && requestedKey is not null
                && TrySuppressDuplicatePreviewRequest(requestedKey, source))
            {
                return;
            }
        }

        var generation = Interlocked.Increment(ref _previewGeneration);
        var requestId = CreatePreviewRequestId(generation);
        Volatile.Write(ref _activePreviewRequestId, requestId);
        Volatile.Write(ref _isPreviewPaneVisibleForHost, IsPreviewPaneActuallyVisible ? 1 : 0);
        _previewOwnerSessionId = _activeWorkspaceSession?.Id;
        var selectedPath = selectedEntries.Count == 1 ? selectedEntries[0].FullPath : "";
        var activePaneForSignature = GetActiveFolderPane();
        var selectionSignature = $"{_previewOwnerSessionId ?? ""}|{activePaneForSignature?.Id ?? ""}|{activePaneForSignature?.ActiveTabState?.Id ?? ""}|{selectedPath}";
        Volatile.Write(ref _activePreviewSelectionSignature, selectionSignature);
        _previewHostCoordinator?.CancelActiveAttempt("superseded-by-schedule");
        PreviewDiagnostics.LogTiming("Preview request accepted", requestId, generation, selectedPath);
        PreviewDiagnostics.Info(
            "Preview",
            $"SchedulePreview requestId=\"{requestId}\" source=\"{source}\" selectedCount={selectedEntries.Count} path=\"{selectedPath}\" generation={generation} previousGeneration={generation - 1} initializationPending={!_isWebViewInitialized}");
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = null;

        if (requestedKey is not null)
        {
            _activePreviewDisplayRequest = new PreviewDisplayRequest(
                requestedKey,
                PreviewDisplayRequestState.Scheduled,
                requestId,
                generation);
            LogPreviewDisplayState("preview-request-state", source, _activePreviewDisplayRequest, forcedRefresh, "scheduled");
        }
        else
        {
            _activePreviewDisplayRequest = null;
        }

        if (selectedEntries.Count == 0)
        {
            _currentPreviewPath = null;
            PreviewLoadingBar.Visibility = Visibility.Collapsed;
            _ = ShowNoSelectionDelayedAsync(generation, requestId, source);
            return;
        }

        if (selectedEntries.Count != 1)
        {
            _currentPreviewPath = null;
            if (AreAllSelectedEntriesPreviewableImages(selectedEntries))
            {
                _previewCancellation = new CancellationTokenSource();
                var tileCount = Math.Min(4, selectedEntries.Count);
                var tilePaths = new string[tileCount];
                for (var i = 0; i < tileCount; i++)
                {
                    tilePaths[i] = selectedEntries[i].FullPath;
                }
                _ = ShowImageTilesAsync(tilePaths,
                    selectedEntries.Count, generation, _previewCancellation.Token);
                return;
            }
            PreviewDiagnostics.Info("Preview", $"SchedulePreview no-load requestId=\"{requestId}\" source=\"{source}\" reason=\"multi-selection\" selectedCount={selectedEntries.Count} generation={generation}");
            PreviewTitleText.Text = "";
            ReplacePreviewWithMessage(_text.Get("ImagePreviewMixedSelection"));
            return;
        }

        var entry = selectedEntries[0];
        PreviewTitleText.Text = entry.Name;
        if (entry.IsDirectory)
        {
            _currentPreviewPath = null;
            PreviewDiagnostics.Info("Preview", $"SchedulePreview no-load requestId=\"{requestId}\" source=\"{source}\" reason=\"directory\" path=\"{entry.FullPath}\" generation={generation}");
            ReplacePreviewWithMessage(_text.Get("PreviewFoldersUnsupported"));
            return;
        }

        _currentPreviewPath = entry.FullPath;
        _previewCancellation = new CancellationTokenSource();
        _ = LoadPreviewAsync(entry.FullPath, generation, requestId, source, _previewCancellation.Token);
    }

    private static bool AreAllSelectedEntriesPreviewableImages(IReadOnlyList<FileEntry> selectedEntries)
    {
        for (var i = 0; i < selectedEntries.Count; i++)
        {
            var entry = selectedEntries[i];
            if (entry.IsDirectory || !BuiltInImagePreviewProvider.CanPreviewPath(entry.FullPath))
            {
                return false;
            }
        }

        return selectedEntries.Count > 0;
    }

    private async Task ShowNoSelectionDelayedAsync(int generation, string requestId, string source)
    {
        await Task.Delay(PreviewLoadDelay);

        if (generation != _previewGeneration
            || !IsPreviewPaneActuallyVisible
            || InternalPageHost.Visibility == Visibility.Visible)
        {
            PreviewDiagnostics.Info(
                "Preview",
                $"ShowNoSelectionDelayedAsync skipped requestId=\"{requestId}\" source=\"{source}\" reason=\"state-changed\" requested={generation} current={_previewGeneration} visible={IsPreviewPaneActuallyVisible} internalPageVisible={InternalPageHost.Visibility == Visibility.Visible}");
            return;
        }

        if (GetActiveFolderPane() is { } activePane
            && IsPreviewAwaitingExplicitSelection(activePane, out _))
        {
            PreviewDiagnostics.Info("Preview", $"ShowNoSelectionDelayedAsync skipped requestId=\"{requestId}\" source=\"{source}\" reason=\"awaiting-explicit-selection\"");
            PreviewTitleText.Text = "";
            ReplacePreviewWithMessage(_text.Get("PreviewSelectFile"));
            return;
        }

        var selectedEntries = GetSelectedEntries();
        if (selectedEntries.Count > 0)
        {
            SchedulePreview(selectedEntries, "show-no-selection-delayed-selection-restored");
            return;
        }

        PreviewTitleText.Text = "";
        ReplacePreviewWithMessage(_text.Get("PreviewSelectFile"));
    }

    private async Task LoadPreviewAsync(string path, int generation, string requestId, string requestSource, CancellationToken cancellationToken)
    {
        try
        {
            PreviewDiagnostics.Info("Preview", $"LoadPreviewAsync start requestId=\"{requestId}\" source=\"{requestSource}\" path=\"{path}\" generation={generation} currentGeneration={_previewGeneration}");
            var loadDelay = GetPreviewLoadDelay(path);
            await Task.Delay(loadDelay, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _previewGeneration)
            {
                PreviewDiagnostics.Info("Preview", $"LoadPreviewAsync skipped after-delay requestId=\"{requestId}\" reason=\"generation-mismatch\" path=\"{path}\" requested={generation} current={_previewGeneration}");
                return;
            }

            PreviewLoadingBar.Visibility = Visibility.Visible;

            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
            cancellationToken.ThrowIfCancellationRequested();

            double scaleX = 1.0;
            double scaleY = 1.0;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget is not null)
            {
                scaleX = source.CompositionTarget.TransformToDevice.M11;
                scaleY = source.CompositionTarget.TransformToDevice.M22;
            }

            // Content controls have an eight-DIP margin on each side.
            var targetWidth = Math.Max(1, PreviewContentViewport.ActualWidth - 16);
            var targetHeight = Math.Max(1, PreviewContentViewport.ActualHeight - 16);

            UpdateActivePreviewDisplayState(
                requestId,
                generation,
                PreviewDisplayRequestState.Loading,
                previewKind: null,
                requestSource,
                "provider-loading");
            var result = await _filePreviewController.LoadAsync(
                path,
                targetWidth,
                targetHeight,
                scaleX,
                scaleY,
                generation,
                requestId,
                requestSource,
                cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _previewGeneration)
            {
                PreviewDiagnostics.Info("Preview", $"LoadPreviewAsync skipped result requestId=\"{requestId}\" reason=\"generation-mismatch\" path=\"{path}\" requested={generation} current={_previewGeneration}");
                return;
            }

            var displayed = await ShowPreviewResultAsync(result, generation, requestId, requestSource, cancellationToken);
            UpdateActivePreviewDisplayState(
                requestId,
                generation,
                displayed ? PreviewDisplayRequestState.Displayed : PreviewDisplayRequestState.Failed,
                result.Kind,
                requestSource,
                displayed ? "provider-displayed" : $"provider-{result.Status.ToString().ToLowerInvariant()}");
            PreviewDiagnostics.Info("Preview", $"LoadPreviewAsync end requestId=\"{requestId}\" source=\"{requestSource}\" path=\"{path}\" generation={generation} currentGeneration={_previewGeneration} status={result.Status} kind={result.Kind}");
        }
        catch (OperationCanceledException)
        {
            PreviewDiagnostics.Info("Preview", $"LoadPreviewAsync canceled requestId=\"{requestId}\" source=\"{requestSource}\" path=\"{path}\" generation={generation} currentGeneration={_previewGeneration}");
        }
        finally
        {
            if (generation == _previewGeneration)
            {
                PreviewLoadingBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task<bool> ShowPreviewResultAsync(
        FilePreviewResult result,
        int generation,
        string requestId,
        string source,
        CancellationToken cancellationToken)
    {
        PreviewDiagnostics.Info(
            "Preview",
            $"ShowPreviewResultAsync start requestId=\"{requestId}\" source=\"{source}\" path=\"{result.FileInfo?.FullPath ?? ""}\" generation={generation} currentGeneration={_previewGeneration} status={result.Status} kind={result.Kind}");
        var displayed = result.Status == FilePreviewStatus.Success;
        switch (result.Status)
        {
            case FilePreviewStatus.Success when result.Kind == FilePreviewKind.Text:
                ApplyTextPreview(result, generation, cancellationToken, "BuiltInTextPreviewProvider");
                break;

            case FilePreviewStatus.Success when result.Kind == FilePreviewKind.Image && result.ImageSource is not null:
                if (generation != _previewGeneration)
                {
                    PreviewDiagnostics.Info("Preview", $"ShowPreviewResultAsync skipped requestId=\"{requestId}\" reason=\"generation-mismatch\" requested={generation} current={_previewGeneration} kind=Image");
                    return false;
                }

                ReplacePreviewWithImage(result);
                break;

            case FilePreviewStatus.Success when result.Kind == FilePreviewKind.Shell && result.Clsid is not null:
                PreviewDiagnostics.Info("Preview", $"Provider result requestId=\"{requestId}\" kind=\"Shell\" path=\"{result.FileInfo?.FullPath ?? ""}\" clsid=\"{result.Clsid.Value:B}\" generation={generation}");
                displayed = await ReplacePreviewWithPreviewHostAsync(result.FileInfo?.FullPath ?? "", result.Clsid.Value, result.FileInfo, generation, requestId, cancellationToken);
                break;


            case FilePreviewStatus.Success when result.Kind == FilePreviewKind.WebView && result.FileInfo is not null:
                PreviewDiagnostics.Info("Preview", $"Provider result requestId=\"{requestId}\" kind=\"WebView\" path=\"{result.FileInfo.FullPath}\" generation={generation}");
                LogPreviewUiState("Before WebView preview", generation, result.FileInfo.FullPath);
                ReplacePreviewWithWebView(result.FileInfo.FullPath, result.FileInfo, generation, requestId);
                break;



            case FilePreviewStatus.Unsupported when result.FileInfo is not null:
                if (!string.IsNullOrEmpty(result.ErrorMessage))
                {
                    ReplacePreviewWithUnsupportedInfo(result.FileInfo, result.ErrorMessage, "");
                }
                else
                {
                    ReplacePreviewWithUnsupportedInfo(result.FileInfo);
                }
                break;

            case FilePreviewStatus.Unsupported:
                ReplacePreviewWithMessage(_text.Get("PreviewUnsupported"));
                break;

            case FilePreviewStatus.TooLarge when result.FileInfo is not null:
                ReplacePreviewWithUnsupportedInfo(
                    result.FileInfo,
                    _text.Format("PreviewTooLarge", FormatPreviewSize(result.SizeLimit ?? 0)),
                    "");
                break;

            case FilePreviewStatus.TooLarge:
                ReplacePreviewWithMessage(_text.Format("PreviewTooLarge", FormatPreviewSize(result.SizeLimit ?? 0)));
                break;

            case FilePreviewStatus.Missing:
                ReplacePreviewWithMessage(_text.Get("PreviewMissing"));
                break;

            default:
                ReplacePreviewWithMessage(_text.Format("PreviewLoadFailed", result.ErrorMessage ?? _text.Get("PreviewUnknownError")));
                break;
        }

        PreviewDiagnostics.Info(
            "Preview",
            $"ShowPreviewResultAsync end requestId=\"{requestId}\" source=\"{source}\" path=\"{result.FileInfo?.FullPath ?? ""}\" generation={generation} currentGeneration={_previewGeneration} status={result.Status} kind={result.Kind}");
        return displayed;
    }

    private string CreatePreviewRequestId(int generation)
    {
        var sequence = Interlocked.Increment(ref _previewRequestSequence);
        return $"preview-{sequence}-{generation}";
    }

    private void LogPreviewUiState(string label, int generation, string path)
    {
        PreviewDiagnostics.Verbose(
            "Preview",
            $"{label} path=\"{path}\" generation={generation} currentGeneration={_previewGeneration} webViewVisibility={PreviewWebView.Visibility} shellHostVisibility={PreviewShellHostContainer.Visibility} textVisibility={PreviewTextBox.Visibility} imageVisibility={PreviewImageScrollViewer.Visibility} unsupportedVisibility={PreviewUnsupportedCard.Visibility} messageVisibility={PreviewMessageText.Visibility}");
    }

    private void ApplyTextPreview(
        FilePreviewResult result,
        int generation,
        CancellationToken cancellationToken,
        string source)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation != _previewGeneration)
        {
            PreviewDiagnostics.Verbose("Preview", $"ApplyTextPreview skipped reason=\"generation-mismatch\" source=\"{source}\" current={_previewGeneration} requested={generation} path=\"{result.FileInfo?.FullPath ?? ""}\"");
            return;
        }

        var text = result.Text ?? "";
        LogTextPreviewPayload(
            "ApplyTextPreview payload",
            result.FileInfo?.FullPath ?? "",
            text,
            generation,
            result.Status,
            result.Kind,
            source,
            result.EncodingName);
        ReplacePreviewWithText(text, generation, cancellationToken, source, result.FileInfo?.FullPath ?? "");
    }

    private void ReplacePreviewWithText(
        string text,
        int generation,
        CancellationToken cancellationToken,
        string source,
        string path)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation != _previewGeneration)
        {
            PreviewDiagnostics.Verbose("Preview", $"ReplacePreviewWithText skipped before-clear reason=\"generation-mismatch\" source=\"{source}\" current={_previewGeneration} requested={generation} path=\"{path}\"");
            return;
        }

        var beforeLength = PreviewTextBox.Text?.Length ?? 0;
        PreviewDiagnostics.Verbose(
            "Preview",
            $"Text UI set before source=\"{source}\" path=\"{path}\" generation={generation} currentGeneration={_previewGeneration} control=\"PreviewTextBox\" beforeLength={beforeLength} incomingLength={text.Length} visibility={PreviewTextBox.Visibility} isVisible={PreviewTextBox.IsVisible} opacity={PreviewTextBox.Opacity} fontFamily=\"{PreviewTextBox.FontFamily}\" fontSize={PreviewTextBox.FontSize} foreground=\"{PreviewTextBox.Foreground}\" background=\"{PreviewTextBox.Background}\" textWrapping={PreviewTextBox.TextWrapping} cancellationRequested={cancellationToken.IsCancellationRequested}");

        ClearPreviewContent();

        if (generation != _previewGeneration)
        {
            PreviewDiagnostics.Verbose("Preview", $"ReplacePreviewWithText skipped after-clear reason=\"generation-mismatch\" source=\"{source}\" current={_previewGeneration} requested={generation} path=\"{path}\"");
            return;
        }

        PreviewTextBox.Text = text;
        PreviewTextBox.Visibility = Visibility.Visible;

        PreviewDiagnostics.Verbose(
            "Preview",
            $"Text UI set after source=\"{source}\" path=\"{path}\" generation={generation} currentGeneration={_previewGeneration} control=\"PreviewTextBox\" afterLength={PreviewTextBox.Text.Length} visibility={PreviewTextBox.Visibility} isVisible={PreviewTextBox.IsVisible} opacity={PreviewTextBox.Opacity} fontFamily=\"{PreviewTextBox.FontFamily}\" fontSize={PreviewTextBox.FontSize} foreground=\"{PreviewTextBox.Foreground}\" background=\"{PreviewTextBox.Background}\" textWrapping={PreviewTextBox.TextWrapping} cancellationRequested={cancellationToken.IsCancellationRequested}");
    }

    private void ReplacePreviewWithImage(FilePreviewResult result)
    {
        _ = ShowImageTilesAsync(new[] { result.FileInfo!.FullPath }, 1, _previewGeneration,
            _previewCancellation?.Token ?? CancellationToken.None, result);
    }



    private void ReplacePreviewWithMessage(string message)
    {
        ClearPreviewContent();
        ShowPreviewMessage(message);
    }

    private void ReplacePreviewWithUnsupportedInfo(FilePreviewInfo fileInfo, string? customTitle = null, string? customHint = null)
    {
        ClearPreviewContent();
        PreviewInfoNameText.Text = fileInfo.FileName;
        PreviewInfoExtensionText.Text = string.IsNullOrWhiteSpace(fileInfo.Extension)
            ? _text.Get("PreviewInfoNoExtension")
            : fileInfo.Extension;
        PreviewInfoSizeText.Text = FormatPreviewFileSize(fileInfo.Size);
        PreviewInfoModifiedText.Text = fileInfo.LastWriteTime.ToString("g");
        PreviewInfoPathText.Text = fileInfo.FullPath;

        PreviewUnsupportedTitleText.Text = customTitle ?? _text.Get("PreviewUnsupportedTitle");
        PreviewUnsupportedHintText.Text = customHint ?? _text.Get("PreviewUnsupportedHint");

        PreviewUnsupportedCard.Visibility = Visibility.Visible;
    }

    private PreviewHostSessionCoordinator EnsurePreviewHostCoordinator()
    {
        _previewHostCoordinator ??= new PreviewHostSessionCoordinator(new WpfPreviewHostFactory(this));
        return _previewHostCoordinator;
    }

    private sealed class WpfPreviewHostFactory : IPreviewHostFactory
    {
        private readonly MainWindow _owner;

        public WpfPreviewHostFactory(MainWindow owner)
        {
            _owner = owner;
        }

        public async Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken)
        {
            var manager = new PreviewHostProcessManager();
            var started = await manager.StartAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!started || cancellationToken.IsCancellationRequested)
            {
                manager.Dispose();
                return null;
            }

            try
            {
                return await _owner.Dispatcher.InvokeAsync(() =>
                {
                    if (cancellationToken.IsCancellationRequested || _owner._isClosingForSave)
                    {
                        manager.Dispose();
                        return null;
                    }

                    var control = new PreviewHostControl(manager, ownsProcessManager: false);
                    _owner._previewHostProcessManager = manager;
                    _owner._previewHostControl = control;
                    _owner.PreviewShellHostContainer.Child = control;
                    _owner.ApplyShellPreviewHostBackground();
                    _owner.PreviewShellHostContainer.Visibility = Visibility.Visible;
                    return (IPreviewHostInstance?)new WpfPreviewHostInstance(_owner, manager, control);
                });
            }
            catch (TaskCanceledException)
            {
                manager.Dispose();
                return null;
            }
        }
    }

    private sealed class WpfPreviewHostInstance : IPreviewHostInstance
    {
        private readonly MainWindow _owner;
        private readonly PreviewHostProcessManager _manager;
        private readonly PreviewHostControl _control;
        private int _disposed;

        public WpfPreviewHostInstance(MainWindow owner, PreviewHostProcessManager manager, PreviewHostControl control)
        {
            _owner = owner;
            _manager = manager;
            _control = control;
            _manager.OnPreviewLoaded += HandlePreviewLoaded;
            _manager.OnPreviewFailed += HandlePreviewFailed;
            _manager.OnPreviewUnloaded += HandlePreviewUnloaded;
            _manager.OnProcessError += HandleProcessError;
            _manager.OnDisconnected += HandleDisconnected;
        }

        public PreviewHostControl Control => _control;
        public int HostProcessId => _manager.HostProcessId;
        public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _manager.IsConnected;

        public event Action<PreviewLoadedEvent>? PreviewLoaded;
        public event Action<PreviewFailedEvent>? PreviewFailed;
        public event Action<PreviewUnloadedEvent>? PreviewUnloaded;
        public event Action<ProcessErrorEvent>? ProcessError;
        public event Action<string>? Disconnected;

        private void HandlePreviewLoaded(PreviewLoadedEvent evt) => PreviewLoaded?.Invoke(evt);
        private void HandlePreviewFailed(PreviewFailedEvent evt) => PreviewFailed?.Invoke(evt);
        private void HandlePreviewUnloaded(PreviewUnloadedEvent evt) => PreviewUnloaded?.Invoke(evt);
        private void HandleProcessError(ProcessErrorEvent evt) => ProcessError?.Invoke(evt);
        private void HandleDisconnected(string reason) => Disconnected?.Invoke(reason);

        public async Task<bool> EnsureAttachedAsync(string requestId, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_manager.IsConnected)
            {
                return false;
            }

            Task<bool> attachTask;
            try
            {
                attachTask = await _owner.Dispatcher.InvokeAsync(() =>
                {
                    if (Volatile.Read(ref _disposed) != 0 || !_manager.IsConnected)
                    {
                        return Task.FromResult(false);
                    }

                    if (!ReferenceEquals(_owner.PreviewShellHostContainer.Child, _control))
                    {
                        _owner.PreviewShellHostContainer.Child = _control;
                    }
                    _owner.ApplyShellPreviewHostBackground();
                    _owner.PreviewShellHostContainer.Visibility = Visibility.Visible;

                    PreviewDiagnostics.Info(
                        "PreviewHost",
                        $"Request state BEFORE attach requestId=\"{requestId}\" HostPID={_manager.HostProcessId} PipeIsConnected={_manager.IsConnected} IsAttached={_control.IsAttached} ChildHwnd=0x{_manager.ChildHwnd:X}");
                    return _control.EnsureAttachedAsync(requestId, timeout, cancellationToken);
                });
            }
            catch (TaskCanceledException)
            {
                return false;
            }

            var isAttached = await attachTask.ConfigureAwait(false);
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"Request state AFTER attach requestId=\"{requestId}\" isAttached={isAttached} HostPID={_manager.HostProcessId} PipeIsConnected={_manager.IsConnected} IsAttached={_control.IsAttached} ChildHwnd=0x{_manager.ChildHwnd:X}");
            return isAttached;
        }

        public Task<bool> SendLoadPreviewAsync(string paneId, string filePath, string clsid, int widthPx, int heightPx, string requestId, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult(false);
            }

            return _manager.LoadPreviewAsync(paneId, filePath, clsid, widthPx, heightPx, requestId, cancellationToken);
        }

        public Task<bool> SendUnloadPreviewAsync(string paneId, string requestId)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult(false);
            }

            return _manager.UnloadPreviewAsync(paneId, requestId);
        }

        public Task<PreviewHostSendStatus> SendUnloadPreviewDetailedAsync(string paneId, string requestId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.FromResult(PreviewHostSendStatus.Disposed);
            }

            return _manager.UnloadPreviewDetailedAsync(paneId, requestId, timeout, cancellationToken);
        }

        public async Task DisposeAsync()
        {
            await DetachAndDisposeUiControlAsync().ConfigureAwait(false);
            // Dispose runs process shutdown/termination in the background without blocking the UI thread.
            _manager.Dispose();
        }

        public async Task<bool> DisposeAndWaitExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            await DetachAndDisposeUiControlAsync().ConfigureAwait(false);
            return await _manager.DisposeAndWaitExitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }

        private async Task DetachAndDisposeUiControlAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _manager.OnPreviewLoaded -= HandlePreviewLoaded;
            _manager.OnPreviewFailed -= HandlePreviewFailed;
            _manager.OnPreviewUnloaded -= HandlePreviewUnloaded;
            _manager.OnProcessError -= HandleProcessError;
            _manager.OnDisconnected -= HandleDisconnected;

            try
            {
                if (_owner.Dispatcher.CheckAccess())
                {
                    DisposeUiControlOnUiThread();
                }
                else if (!_owner.Dispatcher.HasShutdownStarted)
                {
                    await _owner.Dispatcher.InvokeAsync(DisposeUiControlOnUiThread);
                }
            }
            catch (TaskCanceledException)
            {
            }
        }

        private void DisposeUiControlOnUiThread()
        {
            if (ReferenceEquals(_owner.PreviewShellHostContainer.Child, _control))
            {
                _owner.PreviewShellHostContainer.Child = null;
            }

            if (ReferenceEquals(_owner._previewHostControl, _control))
            {
                _owner._previewHostControl = null;
            }

            if (ReferenceEquals(_owner._previewHostProcessManager, _manager))
            {
                _owner._previewHostProcessManager = null;
            }

            try
            {
                _control.Dispose();
            }
            catch (Exception ex)
            {
                PreviewDiagnostics.Error("PreviewHost", $"PreviewHostControl dispose failed HostPID={_manager.HostProcessId} msg=\"{ex.Message}\"");
            }
        }
    }

    private Task<(int WidthPx, int HeightPx)> GetPreviewHostSizePxAsync()
    {
        if (Dispatcher.CheckAccess())
        {
            return Task.FromResult(ReadPreviewHostSizePxOnUiThread());
        }

        return Dispatcher.InvokeAsync(ReadPreviewHostSizePxOnUiThread).Task;
    }

    private (int WidthPx, int HeightPx) ReadPreviewHostSizePxOnUiThread()
    {
        double scaleX = 1.0;
        double scaleY = 1.0;
        var visual = (Visual?)_previewHostControl ?? PreviewShellHostContainer;
        var source = PresentationSource.FromVisual(visual);
        if (source?.CompositionTarget is not null)
        {
            scaleX = source.CompositionTarget.TransformToDevice.M11;
            scaleY = source.CompositionTarget.TransformToDevice.M22;
        }

        var wPx = _previewHostControl is not null
            ? Math.Max(1, (int)Math.Ceiling(_previewHostControl.ActualWidth * scaleX))
            : 0;
        var hPx = _previewHostControl is not null
            ? Math.Max(1, (int)Math.Ceiling(_previewHostControl.ActualHeight * scaleY))
            : 0;
        if (wPx <= 1 || hPx <= 1)
        {
            wPx = Math.Max(1, (int)Math.Ceiling(PreviewShellHostContainer.ActualWidth * scaleX));
            hPx = Math.Max(1, (int)Math.Ceiling(PreviewShellHostContainer.ActualHeight * scaleY));
            if (wPx <= 1 || hPx <= 1)
            {
                wPx = 800;
                hPx = 600;
            }
        }

        return (wPx, hPx);
    }

    private async Task<bool> ReplacePreviewWithPreviewHostAsync(
        string path,
        Guid clsid,
        FilePreviewInfo? fileInfo,
        int generation,
        string requestId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation != Volatile.Read(ref _previewGeneration)
            || !string.Equals(requestId, Volatile.Read(ref _activePreviewRequestId), StringComparison.Ordinal))
        {
            PreviewDiagnostics.Info("PreviewHost", $"ReplacePreviewWithPreviewHost skipped requestId=\"{requestId}\" reason=\"generation-mismatch\" current={_previewGeneration} requested={generation}");
            return false;
        }

        var expectedSelectionSignature = Volatile.Read(ref _activePreviewSelectionSignature);
        PreviewDiagnostics.Info(
            "PreviewHost",
            $"ReplacePreviewWithPreviewHost START requestId=\"{requestId}\" fileName=\"{Path.GetFileName(path)}\" clsid=\"{clsid:B}\" generation={generation}");

        // 1. Clear only built-in preview content
        ClearBuiltInPreviewContent();

        // 2. Set loading request ID owner
        SetLoadingRequestId(requestId);

        // 3. Execute load with completion monitoring, timeout, and at most 1 automatic host recovery retry
        var coordinator = EnsurePreviewHostCoordinator();
        var loadRequest = new PreviewHostLoadRequest(
            BaseRequestId: requestId,
            Generation: generation,
            PaneId: _activePreviewHostPaneId,
            FilePath: path,
            Clsid: clsid.ToString("B"),
            GetSizePxAsync: GetPreviewHostSizePxAsync,
            IsStillValid: () =>
                !_isClosingForSave
                && Volatile.Read(ref _isPreviewPaneVisibleForHost) != 0
                && generation == Volatile.Read(ref _previewGeneration)
                && string.Equals(requestId, Volatile.Read(ref _activePreviewRequestId), StringComparison.Ordinal)
                && string.Equals(expectedSelectionSignature, Volatile.Read(ref _activePreviewSelectionSignature), StringComparison.Ordinal));

        PreviewHostLoadOutcome outcome;
        try
        {
            outcome = await coordinator.ExecuteLoadAsync(loadRequest, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            ClearLoadingRequestId(requestId);
            return false;
        }

        ClearLoadingRequestId(requestId);

        if (outcome.Status == PreviewHostLoadStatus.Cancelled
            || generation != _previewGeneration
            || !string.Equals(requestId, _activePreviewRequestId, StringComparison.Ordinal)
            || !IsPreviewPaneActuallyVisible)
        {
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"ReplacePreviewWithPreviewHost finished as cancelled/stale requestId=\"{requestId}\" effectiveReq=\"{outcome.EffectiveRequestId}\" gen={generation} attempts={outcome.Attempts} recoveries={outcome.RecoveryCount} elapsedMs={outcome.ElapsedMs} reason=\"{outcome.Reason}\"");
            return false;
        }

        if (outcome.Status == PreviewHostLoadStatus.Loaded)
        {
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"ReplacePreviewWithPreviewHost LOADED requestId=\"{requestId}\" effectiveReq=\"{outcome.EffectiveRequestId}\" gen={generation} hostPid={outcome.HostProcessId} attempts={outcome.Attempts} recoveries={outcome.RecoveryCount} elapsedMs={outcome.ElapsedMs}");
            SchedulePostLoadLayoutCorrection(
                baseRequestId: requestId,
                effectiveRequestId: outcome.EffectiveRequestId,
                generation: generation,
                filePath: outcome.LoadedEvent?.FilePath ?? path,
                cancellationToken: cancellationToken);
            return true;
        }

        PreviewDiagnostics.Error(
            "PreviewHost",
            $"ReplacePreviewWithPreviewHost FAILED requestId=\"{requestId}\" effectiveReq=\"{outcome.EffectiveRequestId}\" gen={generation} status={outcome.Status} hostPid={outcome.HostProcessId} attempts={outcome.Attempts} recoveries={outcome.RecoveryCount} elapsedMs={outcome.ElapsedMs} reason=\"{outcome.Reason}\"");

        ShowPreviewHostFailureFallback(path, fileInfo);
        return false;
    }

    private void ShowPreviewHostFailureFallback(string path, FilePreviewInfo? fileInfo)
    {
        var ext = Path.GetExtension(path);
        var isOffice = !string.IsNullOrEmpty(ext) && OfficeExtensions.Contains(ext);
        if (fileInfo is not null)
        {
            if (isOffice)
            {
                ReplacePreviewWithUnsupportedInfo(
                    fileInfo,
                    _text.Get("PreviewOfficeFailedTitle"),
                    _text.Get("PreviewOfficeFailedHint"));
            }
            else
            {
                ReplacePreviewWithUnsupportedInfo(
                    fileInfo,
                    _text.Get("PreviewUnsupportedTitle"),
                    _text.Get("PreviewUnsupportedHint"));
            }
            return;
        }

        ReplacePreviewWithMessage(_text.Get("PreviewUnsupported"));
    }

    private void SchedulePostLoadLayoutCorrection(string baseRequestId, string effectiveRequestId, int generation, string filePath, CancellationToken cancellationToken)
    {
        var loadedTimestamp = DateTime.Now;
        var hostSnapshot = _previewHostControl;
        if (hostSnapshot is null)
        {
            return;
        }

        PreviewDiagnostics.Info(
            "PreviewHost",
            $"[req=\"{effectiveRequestId}\" baseReq=\"{baseRequestId}\" gen={generation}] PreviewLoaded confirmed. Scheduling delayed layout correction...");

        _ = Dispatcher.InvokeAsync(async () =>
        {
            var execTimestamp = DateTime.Now;
            var delayMs = (execTimestamp - loadedTimestamp).TotalMilliseconds;

            if (cancellationToken.IsCancellationRequested
                || !string.Equals(baseRequestId, _activePreviewRequestId, StringComparison.Ordinal)
                || generation != _previewGeneration
                || !IsPreviewPaneActuallyVisible
                || !ReferenceEquals(hostSnapshot, _previewHostControl))
            {
                PreviewDiagnostics.Info(
                    "PreviewHost",
                    $"[req=\"{effectiveRequestId}\" gen={generation}] Delayed layout correction cancelled: state changed (active=\"{_activePreviewRequestId}\" currentGen={_previewGeneration} visible={IsPreviewPaneActuallyVisible}).");
                return;
            }

            PreviewDiagnostics.Info("PreviewHost", $"[req=\"{effectiveRequestId}\" gen={generation}] Executing delayed layout correction (delay={delayMs:F1}ms).");
            await hostSnapshot.RequestResizeAsync(isCorrection: true, requestId: effectiveRequestId, generation: generation).ConfigureAwait(true);

            if (IsExcelPreviewExtension(filePath) && ReferenceEquals(hostSnapshot, _previewHostControl))
            {
                await CorrectExcelPreviewLayoutAsync(baseRequestId, effectiveRequestId, generation, hostSnapshot, cancellationToken);
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private async Task CorrectExcelPreviewLayoutAsync(string baseRequestId, string effectiveRequestId, int generation, PreviewHostControl host, CancellationToken cancellationToken)
    {
        // DoPreview returning does not mean Excel has finished laying out its children.
        // Give its message loop time to finish, then reproduce a real resize, twice at most.
        foreach (var delay in new[] { 250, 750 })
        {
            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (cancellationToken.IsCancellationRequested ||
                generation != _previewGeneration || !string.Equals(baseRequestId, _activePreviewRequestId, StringComparison.Ordinal) ||
                !IsPreviewPaneActuallyVisible || !ReferenceEquals(host, _previewHostControl) ||
                !host.IsAttached || !host.ProcessManager.IsConnected)
                return;

            var status = await host.ProcessManager.SendAuxiliaryMessageAsync(
                new RefreshExcelLayoutCommand { RequestId = effectiveRequestId }).ConfigureAwait(true);
            if (status != PreviewHostSendStatus.Sent)
            {
                PreviewDiagnostics.Error("PreviewHost", $"Excel layout correction did not complete requestId={effectiveRequestId} status={status}");
                if (status is PreviewHostSendStatus.Disposed
                    or PreviewHostSendStatus.Disconnected
                    or PreviewHostSendStatus.TransportError
                    or PreviewHostSendStatus.TimedOutDuringWrite
                    or PreviewHostSendStatus.CanceledBeforeLock
                    or PreviewHostSendStatus.CanceledDuringWrite)
                {
                    return;
                }
            }
        }
    }



    private async Task<bool> ReplacePreviewWithShellAsync(

        string path,
        Guid clsid,
        FilePreviewInfo? fileInfo,
        int generation,
        string requestId,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 2;

        if (DevListPerfOptions.FromEnvironment().OutOfProcPreviewEnabled)
        {
            PreviewDiagnostics.Info("PreviewShell", $"Stage P1-A OutOfProc PreviewHost starting... requestId=\"{requestId}\" path=\"{path}\"");
            var procMgr = new FileKakari.Preview.PreviewHostProcessManager();
            var startSuccess = await procMgr.StartAsync().ConfigureAwait(true);
            if (startSuccess && generation == _previewGeneration && string.Equals(requestId, _activePreviewRequestId, StringComparison.Ordinal))
            {
                var ctrl = new FileKakari.Preview.PreviewHostControl(procMgr, ownsProcessManager: true);
                ClearPreviewContent();
                ApplyShellPreviewHostBackground();
                PreviewShellHostContainer.Child = ctrl;
                PreviewShellHostContainer.Visibility = Visibility.Visible;
                PreviewDiagnostics.Info("PreviewShell", $"Stage P1-A OutOfProc PreviewHost attached successfully. HostPID={procMgr.HostProcessId}");
                return true;
            }
            else
            {
                procMgr.Dispose();
                PreviewDiagnostics.Error("PreviewShell", $"Stage P1-A OutOfProc PreviewHost start failed or canceled. Falling back.");
            }
        }

        for (var attempt = 1; attempt <= maxAttempts; attempt++)

        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _previewGeneration || !string.Equals(requestId, _activePreviewRequestId, StringComparison.Ordinal))
            {
                PreviewDiagnostics.Info("PreviewShell", $"ReplacePreviewWithShell skipped requestId=\"{requestId}\" reason=\"generation-mismatch\" current={_previewGeneration} requested={generation} path=\"{path}\"");
                return false;
            }

            var initializationPreference = attempt == 1
                ? ShellPreviewInitializationPreference.Default
                : ShellPreviewInitializationPreference.FileFirst;
            PreviewDiagnostics.Info("PreviewShell", $"ShellPreviewHost create start requestId=\"{requestId}\" provider=\"ShellPreviewHandlerProvider\" path=\"{path}\" clsid=\"{clsid:B}\" attempt={attempt} mode={initializationPreference}");
            ShellPreviewHost? shellHost = null;
            try
            {
                shellHost = new ShellPreviewHost(
                    path,
                    clsid,
                    requestId,
                    initializationPreference,
                    generation,
                    isCurrentGenerationCheck: () => generation == _previewGeneration && string.Equals(requestId, _activePreviewRequestId, StringComparison.Ordinal),
                    cancellationToken: cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (generation != _previewGeneration || !string.Equals(requestId, _activePreviewRequestId, StringComparison.Ordinal))
                {
                    PreviewDiagnostics.Info("PreviewShell", $"ReplacePreviewWithShell skipped before-visual-tree-add requestId=\"{requestId}\" reason=\"generation-mismatch\" current={_previewGeneration} requested={generation} path=\"{path}\"");
                    shellHost.Dispose();
                    return false;
                }

                ClearPreviewContent();
                ApplyShellPreviewHostBackground();
                PreviewShellHostContainer.Child = shellHost;
                PreviewShellHostContainer.Visibility = Visibility.Visible;
                PreviewDiagnostics.LogTiming("Preview visible (ShellHost)", requestId, generation, path);
                PreviewDiagnostics.Info("PreviewShell", $"ShellPreviewHost create complete hostInstanceId={shellHost.HostInstanceId} requestId=\"{requestId}\" provider=\"ShellPreviewHandlerProvider\" path=\"{path}\" clsid=\"{clsid:B}\" attempt={attempt} mode={initializationPreference} created=true initialized=true");
                return true;
            }
            catch (Exception ex)
            {
                PreviewDiagnostics.Error("PreviewShell", $"ShellPreviewHost create failed requestId=\"{requestId}\" path=\"{path}\" clsid=\"{clsid:B}\" HRESULT=0x{ex.HResult:X8} reason=\"{ex.Message}\" attempt={attempt}");
                if (shellHost is not null && !ReferenceEquals(PreviewShellHostContainer.Child, shellHost))
                {
                    try
                    {
                        shellHost.Dispose();
                    }
                    catch (Exception disposeEx)
                    {
                        PreviewDiagnostics.Error("PreviewShell", $"Local host dispose failed requestId=\"{requestId}\" reason=\"{disposeEx.Message}\"");
                    }
                }
                ClearShellPreviewHost();

                if (ShouldRetryShellPreview(clsid, ex) && attempt < maxAttempts)
                {
                    PreviewDiagnostics.Info("PreviewShell", $"Retry scheduled requestId=\"{requestId}\" path=\"{path}\" clsid=\"{clsid:B}\" delayMs=150");
                    await Task.Delay(150, cancellationToken);
                    continue;
                }

                PreviewDiagnostics.Info("PreviewShell", $"Fallback requestId=\"{requestId}\" reason=\"shell-host-failed\" path=\"{path}\" clsid=\"{clsid:B}\"");
                await FallbackFromShellToBuiltInTextAsync(path, fileInfo, generation, requestId, cancellationToken, ex);
                return false;
            }
        }

        return false;
    }

    private static bool ShouldRetryShellPreview(Guid clsid, Exception exception)
    {
        if (exception.Data.Contains(ShellPreviewHost.AllInitializersENoInterfaceDataKey))
        {
            PreviewDiagnostics.Info("PreviewShell", $"Retry skipped reason=\"all-initializers-e-nointerface\" clsid=\"{clsid:B}\" shellHResult=0x{exception.HResult:X8}");
            return false;
        }

        if (clsid == WindowsTxtPreviewerClsid)
        {
            PreviewDiagnostics.Info("PreviewShell", $"Retry skipped reason=\"windows-txt-previewer-no-initializer\" clsid=\"{clsid:B}\" shellHResult=0x{exception.HResult:X8}");
            return false;
        }

        return true;
    }

    private async Task FallbackFromShellToBuiltInTextAsync(
        string path,
        FilePreviewInfo? fileInfo,
        int generation,
        string requestId,
        CancellationToken cancellationToken,
        Exception shellException)
    {
        var ext = Path.GetExtension(path);
        var isOffice = OfficeExtensions.Contains(ext ?? "");

        if (isOffice)
        {
            PreviewDiagnostics.Info("PreviewShell", $"Office fallback requestId=\"{requestId}\" path=\"{path}\" reason=\"possible-protected-view-or-mark-of-the-web\"");
        }
        else
        {
            var textProvider = SharedTextPreviewProvider;
            if (!textProvider.CanPreview(path))
            {
                PreviewDiagnostics.Info("PreviewShell", $"Fallback skipped requestId=\"{requestId}\" path=\"{path}\" ext=\"{ext}\" reason=\"not-text-preview-type\"");
                if (fileInfo is not null)
                {
                    ReplacePreviewWithUnsupportedInfo(fileInfo);
                }
                return;
            }

            try
            {
                PreviewDiagnostics.Info("PreviewShell", $"Fallback to provider=\"BuiltInTextPreviewProvider\" requestId=\"{requestId}\" path=\"{path}\" ext=\"{ext}\"");
                var result = await textProvider
                    .CreatePreviewAsync(new PreviewRequest(path) { RequestId = requestId, Source = "shell-fallback", Generation = generation }, cancellationToken);

                if (generation != _previewGeneration)
                {
                    PreviewDiagnostics.Info("PreviewShell", $"Fallback skipped requestId=\"{requestId}\" reason=\"generation-mismatch\" current={_previewGeneration} requested={generation}");
                    return;
                }

                LogTextPreviewPayload(
                    "Shell fallback text loaded",
                    path,
                    result.Text ?? "",
                    generation,
                    result.Status,
                    result.Kind,
                    "ShellFallbackBuiltInTextPreviewProvider",
                    result.EncodingName);

                if (result.Status == FilePreviewStatus.Success && result.Kind == FilePreviewKind.Text)
                {
                    PreviewDiagnostics.Info("PreviewShell", $"Fallback selected provider=\"BuiltInTextPreviewProvider\" requestId=\"{requestId}\" path=\"{path}\"");
                    ApplyTextPreview(result, generation, cancellationToken, "ShellFallbackBuiltInTextPreviewProvider");
                    return;
                }

                PreviewDiagnostics.Info("PreviewShell", $"Fallback provider result requestId=\"{requestId}\" status={result.Status} kind={result.Kind} path=\"{path}\"");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                PreviewDiagnostics.Error("PreviewShell", $"Fallback provider failed requestId=\"{requestId}\" HRESULT=0x{ex.HResult:X8} reason=\"{ex.Message}\" path=\"{path}\"");
            }
        }

        if (fileInfo is not null)
        {
            if (isOffice)
            {
                PreviewDiagnostics.Info("PreviewShell", $"Fallback display=\"office-protected-view-message\" requestId=\"{requestId}\"");
                ReplacePreviewWithUnsupportedInfo(
                    fileInfo,
                    _text.Get("PreviewOfficeFailedTitle"),
                    _text.Get("PreviewOfficeFailedHint"));
            }
            else
            {
                PreviewDiagnostics.Info("PreviewShell", $"Fallback display=\"unsupported-metadata-card\" requestId=\"{requestId}\" shellHResult=0x{shellException.HResult:X8}");
                ReplacePreviewWithUnsupportedInfo(fileInfo);
            }
        }
        else
        {
            if (isOffice)
            {
                ReplacePreviewWithMessage(
                    _text.Get("PreviewOfficeFailedTitle") + "\n\n" + _text.Get("PreviewOfficeFailedHint"));
            }
            else
            {
                PreviewDiagnostics.Info("PreviewShell", $"Fallback display=\"generic-unsupported-message\" requestId=\"{requestId}\" shellHResult=0x{shellException.HResult:X8}");
                ReplacePreviewWithMessage(_text.Get("PreviewUnsupported"));
            }
        }
    }

    private void ClearShellPreviewHost(bool failOnDisposeFailure = false, bool skipOutOfProcUnload = false)
    {
        if (!skipOutOfProcUnload)
        {
            if (_previewHostCoordinator is not null)
            {
                _ = _previewHostCoordinator.UnloadPreviewAsync(_activePreviewHostPaneId);
            }
            else if (_previewHostProcessManager is not null)
            {
                _ = _previewHostProcessManager.UnloadPreviewAsync(_activePreviewHostPaneId);
            }
        }

        if (PreviewShellHostContainer.Child is IDisposable disposableHost && !ReferenceEquals(disposableHost, _previewHostControl))
        {
            PreviewDiagnostics.Verbose("PreviewShell", "ClearShellPreviewHost disposing active host");
            try
            {
                disposableHost.Dispose();
                PreviewDiagnostics.Verbose("PreviewShell", "ClearShellPreviewHost disposed");
            }
            catch (Exception ex)
            {
                PreviewDiagnostics.Error("PreviewShell", $"ClearShellPreviewHost dispose failed reason=\"{ex.Message}\"");
                if (failOnDisposeFailure)
                {
                    throw;
                }
            }
        }

        ApplyShellPreviewHostBackground();
        PreviewShellHostContainer.Visibility = Visibility.Collapsed;
    }


    private void ApplyShellPreviewHostBackground()
    {
        PreviewShellHostContainer.SetResourceReference(Border.BackgroundProperty, "PanelBackgroundBrush");
    }


    private static void LogTextPreviewPayload(
        string label,
        string path,
        string text,
        int generation,
        FilePreviewStatus status,
        FilePreviewKind kind,
        string source,
        string? encodingName)
    {
        if (!PreviewDiagnostics.IsVerboseWriteActive)
        {
            return;
        }

        var lineCount = CountLines(text);
        PreviewDiagnostics.Verbose(
            "Preview",
            $"{label} source=\"{source}\" path=\"{path}\" length={text.Length} lineCount={lineCount} generation={generation} status={status} kind={kind} encoding=\"{encodingName ?? ""}\"");
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        var count = 1;
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                count++;
            }
        }

        return count;
    }



    private static bool IsVideoPreviewPath(string path)
    {
        var extension = Path.GetExtension(path);
        return string.Equals(extension, ".mp4", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".webm", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAudioPreviewPath(string path)
    {
        var extension = Path.GetExtension(path);
        return string.Equals(extension, ".mp3", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".m4a", StringComparison.OrdinalIgnoreCase);
    }

    private static bool RequiresCustomMediaHtml(string path)
    {
        var extension = Path.GetExtension(path);
        return string.Equals(extension, ".mp4", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".mp3", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".m4a", StringComparison.OrdinalIgnoreCase);
    }

    private void ClearNonVideoPreviewContent()
    {
        ClearImageTiles();
        PreviewDiagnostics.Info("Preview", $"ClearNonVideoPreviewContent requestId=\"{_activePreviewRequestId}\" generation={_previewGeneration}");
        PreviewTextBox.Text = "";
        PreviewTextBox.Visibility = Visibility.Collapsed;
        PreviewImageScrollViewer.Visibility = Visibility.Collapsed;
        PreviewUnsupportedCard.Visibility = Visibility.Collapsed;
        PreviewMessageText.Visibility = Visibility.Collapsed;
        ClearShellPreviewHost();
        _ = ClearWebViewAsync("clear-non-video-content");
    }

    private string? _activePreviewLoadingRequestId;

    private void SetLoadingRequestId(string requestId)
    {
        _activePreviewLoadingRequestId = requestId;
        PreviewLoadingBar.Visibility = Visibility.Visible;
        PreviewDiagnostics.Info("Preview", $"Loading owner set requestId=\"{requestId}\"");
    }

    private void ClearLoadingRequestId(string? requestId = null)
    {
        if (string.IsNullOrEmpty(requestId) || string.Equals(requestId, _activePreviewLoadingRequestId, StringComparison.Ordinal))
        {
            PreviewLoadingBar.Visibility = Visibility.Collapsed;
            PreviewDiagnostics.Info("Preview", $"Loading owner cleared requestId=\"{requestId}\" (previousOwner=\"{_activePreviewLoadingRequestId}\")");
            _activePreviewLoadingRequestId = null;
        }
    }

    private void ClearBuiltInPreviewContent(bool keepWebView = false)
    {
        ClearImageTiles();
        PreviewTextBox.Text = "";
        PreviewTextBox.Visibility = Visibility.Collapsed;
        PreviewImageScrollViewer.Visibility = Visibility.Collapsed;
        PreviewUnsupportedCard.Visibility = Visibility.Collapsed;
        PreviewMessageText.Visibility = Visibility.Collapsed;
        ClearLoadingRequestId();
        if (!keepWebView)
        {
            _ = ClearWebViewAsync("preview-type-changed");
        }
    }


    private void ClearAllPreviewContent(bool keepWebView = false, bool failOnShellHostDisposeFailure = false, bool skipOutOfProcUnload = false)
    {
        PreviewDiagnostics.Info("Preview", $"ClearAllPreviewContent requestId=\"{_activePreviewRequestId}\" generation={_previewGeneration} keepWebView={keepWebView}");
        ClearBuiltInPreviewContent(keepWebView);
        ClearShellPreviewHost(failOnShellHostDisposeFailure, skipOutOfProcUnload);
    }

    private void ClearPreviewContent(bool keepWebView = false, bool failOnShellHostDisposeFailure = false, bool skipOutOfProcUnload = false)
    {
        ClearAllPreviewContent(keepWebView, failOnShellHostDisposeFailure, skipOutOfProcUnload);
    }


    private void ShowPreviewMessage(string message)
    {
        PreviewMessageText.Text = message;
        PreviewMessageText.Visibility = Visibility.Visible;
    }

    private void CancelPreviewLoad()
    {
        var previousGeneration = _previewGeneration;
        var generation = Interlocked.Increment(ref _previewGeneration);
        Volatile.Write(ref _activePreviewSelectionSignature, "");
        PreviewDiagnostics.Info("Preview", $"CancelPreviewLoad requestId=\"{_activePreviewRequestId}\" previousGeneration={previousGeneration} generation={generation}");
        _previewHostCoordinator?.CancelActiveAttempt("cancel-preview-load");
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = null;
        MarkActivePreviewDisplayDisposed("cancel-preview-load");
    }

    private async Task CancelAndClearPreviewAsync(string reason, bool failOnShellHostDisposeFailure = false)
    {
        var path = _currentPreviewPath ?? "";
        PreviewDiagnostics.Info("Preview", $"CancelAndClearPreviewAsync start requestId=\"{_activePreviewRequestId}\" reason=\"{reason}\" path=\"{path}\" generation={_previewGeneration}");
        CancelPreviewLoad();
        var clearGeneration = Volatile.Read(ref _previewGeneration);
        ClearPreviewContent(keepWebView: true, failOnShellHostDisposeFailure, skipOutOfProcUnload: failOnShellHostDisposeFailure);
        var cleared = await PreviewAsyncClearRunner.ExecuteAsync(
            clearGeneration,
            () => Volatile.Read(ref _previewGeneration),
            failOnShellHostDisposeFailure ? () => EnsurePreviewHostUnloadedForReleaseAsync(reason) : null,
            () => ClearWebViewAsync(reason),
            () =>
            {
                _currentPreviewPath = null;
                _previewOwnerSessionId = null;
                MarkActivePreviewDisplayDisposed(reason);
            }).ConfigureAwait(true);
        if (!cleared)
        {
            PreviewDiagnostics.Info("Preview", $"CancelAndClearPreviewAsync skipped stale cleanup reason=\"{reason}\" clearGeneration={clearGeneration} currentGeneration={Volatile.Read(ref _previewGeneration)}");
            return;
        }
        PreviewDiagnostics.Info("Preview", $"CancelAndClearPreviewAsync end requestId=\"{_activePreviewRequestId}\" reason=\"{reason}\" path=\"{path}\" generation={_previewGeneration}");
    }

    private async Task EnsurePreviewHostUnloadedForReleaseAsync(string reason)
    {
        if (_previewHostCoordinator is not null)
        {
            var outcome = await _previewHostCoordinator.EnsureUnloadedForReleaseAsync(
                _activePreviewHostPaneId,
                requestId: $"release-{_previewGeneration}-{Guid.NewGuid():N}").ConfigureAwait(true);
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"EnsurePreviewHostUnloadedForReleaseAsync reason=\"{reason}\" status={outcome.Status} req=\"{outcome.EffectiveRequestId}\" attempts={outcome.Attempts} hostPid={outcome.HostProcessId} detail=\"{outcome.Reason}\"");
            if (!outcome.IsReleased)
            {
                throw new InvalidOperationException(
                    $"PreviewHost failed to confirm preview unload before file operation (status={outcome.Status}, reason={outcome.Reason}).");
            }
            return;
        }

        if (_previewHostProcessManager is { IsConnected: true } manager)
        {
            var status = await manager.UnloadPreviewDetailedAsync(_activePreviewHostPaneId).ConfigureAwait(true);
            if (status != PreviewHostSendStatus.Sent)
            {
                var exited = await manager.DisposeAndWaitExitAsync(PreviewHostSessionCoordinator.DefaultHostExitTimeout).ConfigureAwait(true);
                if (!exited)
                {
                    throw new InvalidOperationException($"PreviewHost unload and termination could not be confirmed (status={status}).");
                }
            }
        }
    }

    private static string FormatPreviewSize(long bytes)
    {
        return bytes >= 1024 * 1024
            ? $"{bytes / (1024 * 1024):N0} MB"
            : $"{bytes / 1024:N0} KB";
    }

    private static string FormatPreviewFileSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes:N0} B" : $"{value:N1} {units[unit]}";
    }

    private async void ReplacePreviewWithWebView(string path, FilePreviewInfo fileInfo, int generation, string requestId)
    {
        PreviewDiagnostics.Info("PreviewWebView", $"Navigation preparing requestId=\"{requestId}\" path=\"{path}\" generation={generation}");
        LogPreviewUiState("WebView before clear", generation, path);
        ClearPreviewContent(keepWebView: true);
        LogPreviewUiState("WebView after clear", generation, path);

        try
        {
            if (RequiresCustomMediaHtml(path))
            {
                var originalMediaPath = path;
                var isVideo = IsVideoPreviewPath(path);
                var isAudio = IsAudioPreviewPath(path);
                var autoPlayVideoSetting = _settingsService.Settings.AutoPlayVideoPreview;
                var loopVideoSetting = _settingsService.Settings.LoopVideoPreview;
                var document = MediaPreviewHtmlBuilder.Build(
                    path,
                    isVideo,
                    isAudio,
                    autoPlayVideoSetting,
                    loopVideoSetting);

                try
                {
                    DeleteCurrentTempMediaHtml();
                }
                catch (Exception ex)
                {
                    PreviewDiagnostics.Error("PreviewMedia", $"Temporary media HTML delete failed reason=\"{ex.Message}\"");
                }

                try
                {
                    var tempHtmlPath = PreviewTemporaryFileManager.CreateMediaPreviewHtmlPath(generation);
                    await PreviewTemporaryFileManager.WriteMediaPreviewHtmlAsync(tempHtmlPath, document.Html);
                    if (generation != _previewGeneration)
                    {
                        PreviewTemporaryFileManager.DeleteMediaPreviewHtml(
                            tempHtmlPath,
                            generation,
                            "generation-mismatch-after-write");
                        return;
                    }

                    _currentTempMediaHtmlPath = tempHtmlPath;
                    _currentTempMediaHtmlGeneration = generation;
                    _currentWebViewMediaGeneration = generation;
                    _currentWebViewMediaType = document.MediaType;
                    _currentWebViewMediaAutoPlayVideoSetting = autoPlayVideoSetting;
                    _currentWebViewMediaAutoPlayAudioSetting = false;
                    _currentWebViewMediaEffectiveAutoPlay = document.EffectiveAutoPlay;
                    _currentWebViewMediaEffectiveMuted = document.EffectiveMuted;
                    path = tempHtmlPath;
                    if (string.Equals(document.MediaType, "video", StringComparison.OrdinalIgnoreCase))
                    {
                        PreviewDiagnostics.Verbose("PreviewMedia", $"Build\r\nmediaType=\"video\"\r\nautoPlaySetting={autoPlayVideoSetting.ToString().ToLowerInvariant()}\r\neffectiveAutoPlay={document.EffectiveAutoPlay.ToString().ToLowerInvariant()}\r\neffectiveMuted={document.EffectiveMuted.ToString().ToLowerInvariant()}\r\ngeneration={generation}");
                    }
                    else
                    {
                        PreviewDiagnostics.Verbose("PreviewMedia", $"Build\r\nmediaType=\"audio\"\r\nautoPlaySetting=false\r\neffectiveAutoPlay=false\r\neffectiveMuted=false\r\ngeneration={generation}");
                    }
                }
                catch (Exception ex)
                {
                    PreviewDiagnostics.Error("PreviewMedia", $"Temporary media HTML create failed reason=\"{ex.Message}\"");
                }
            }

            PreviewDiagnostics.Info("PreviewWebView", $"InitializeWebViewAsync begin requestId=\"{requestId}\" generation={generation}");
            bool wasInitialized = _isWebViewInitialized;
            await InitializeWebViewAsync();
            PreviewDiagnostics.Info("PreviewWebView", $"InitializeWebViewAsync completed requestId=\"{requestId}\" generation={generation}");

            if (generation != _previewGeneration)
            {
                PreviewDiagnostics.Info("PreviewWebView", $"Navigate skipped requestId=\"{requestId}\" reason=\"generation-mismatch\" current={_previewGeneration} requested={generation}");
                return;
            }

            if (PreviewWebView.CoreWebView2 is null)
            {
                throw new InvalidOperationException("CoreWebView2 is null after initialization.");
            }

            _webViewNavigationGeneration = generation;
            _currentWebViewRequestId = requestId;
            _currentWebViewFileInfo = fileInfo;
            _isClearingWebView = false;
            _hasRetriedCurrentMhtml = false;

            bool justInitialized = !wasInitialized;
            if (justInitialized)
            {
                var ext = Path.GetExtension(path);
                if (string.Equals(ext, ".mht", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ext, ".mhtml", StringComparison.OrdinalIgnoreCase))
                {
                    PreviewDiagnostics.Verbose("PreviewWebView", $"MHTML first-load candidate path=\"{path}\" generation={generation}");
                    PreviewDiagnostics.Verbose("PreviewWebView", $"Delaying navigation for MHTML after WebView2 initialization generation={generation}");
                    await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    if (generation != _previewGeneration)
                    {
                        PreviewDiagnostics.Info("PreviewWebView", $"Navigate skipped after delay requestId=\"{requestId}\" reason=\"generation-mismatch\" current={_previewGeneration} requested={generation}");
                        return;
                    }
                }
            }

            PreviewDiagnostics.Verbose("PreviewWebView", $"Hide WebView before navigation generation={generation}");
            PreviewDiagnostics.Verbose("PreviewWebView", $"WebView visibility changed Hidden reason=\"Hiding before navigation\" generation={generation}");
            PreviewWebView.Visibility = Visibility.Hidden;
            LogPreviewUiState("WebView before navigate", generation, path);

            var absoluteUri = new Uri(path).AbsoluteUri;
            _currentWebViewUri = absoluteUri; // Track target URI before navigating
            PreviewDiagnostics.LogTiming("Source/Navigate start", requestId, generation, path);
            PreviewDiagnostics.Info("PreviewWebView", $"Navigation started requestId=\"{requestId}\" uri=\"{absoluteUri}\" generation={generation}");
            PreviewWebView.CoreWebView2.Navigate(absoluteUri);
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewWebView", $"Navigation failed requestId=\"{requestId}\" reason=\"{ex.Message}\"");

            _ = ClearWebViewAsync("navigation-failed");
            LogPreviewUiState("WebView after initialization failure clear", generation, path);

            if (generation != _previewGeneration)
            {
                PreviewDiagnostics.Info("PreviewWebView", $"Fallback skipped requestId=\"{requestId}\" reason=\"generation-mismatch\" current={_previewGeneration} requested={generation}");
                return;
            }

            bool isMedia = RequiresCustomMediaHtml(path);

            if (!isMedia && ShellPreviewHandlerRegistry.TryGetPreviewHandlerClsid(path, out var clsid))
            {
                PreviewDiagnostics.Info("PreviewWebView", $"Fallback to provider=\"ShellPreviewHandlerProvider\" requestId=\"{requestId}\" reason=\"{ex.Message}\" path=\"{path}\"");
                await ReplacePreviewWithPreviewHostAsync(path, clsid, fileInfo, generation, requestId, CancellationToken.None);
            }

            else
            {
                PreviewDiagnostics.Info("PreviewWebView", $"Fallback to unsupported requestId=\"{requestId}\" reason=\"{ex.Message}\" path=\"{path}\" isMedia={isMedia}");
                ReplacePreviewWithUnsupportedInfo(fileInfo);
            }
        }
    }

    private async System.Threading.Tasks.Task InitializeWebViewAsync()
    {
        if (_isWebViewInitialized)
        {
            return;
        }

        PreviewDiagnostics.Verbose("PreviewWebView", "CoreWebView2 initialization started");

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userDataFolder = Path.Combine(localAppData, "FileKakari", "WebView2");

        PreviewDiagnostics.Verbose("PreviewWebView", $"WebView2 UserDataFolder=\"{userDataFolder}\"");

        var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, userDataFolder);
        await PreviewWebView.EnsureCoreWebView2Async(env);

        // Security restrictions on WebView2 settings
        PreviewWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
        // Keep WebView2's standard context menu enabled so selected PDF/HTML text can be copied.
        PreviewWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
        PreviewWebView.CoreWebView2.Settings.AreHostObjectsAllowed = false;
        PreviewWebView.CoreWebView2.Settings.IsWebMessageEnabled = false;
        PreviewWebView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;

        // Register security events to lock down navigation, new windows, and downloads
        PreviewWebView.CoreWebView2.NavigationStarting += CoreWebView2_NavigationStarting;
        PreviewWebView.CoreWebView2.NavigationCompleted += CoreWebView2_NavigationCompleted;
        PreviewWebView.CoreWebView2.NewWindowRequested += CoreWebView2_NewWindowRequested;
        PreviewWebView.CoreWebView2.DownloadStarting += CoreWebView2_DownloadStarting;

        _isWebViewInitialized = true;
        PreviewDiagnostics.Verbose("PreviewWebView", "CoreWebView2 initialization completed");
    }

    private void CoreWebView2_NavigationStarting(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2NavigationStartingEventArgs e)
    {
        var uri = e.Uri;
        if (_isClearingWebView && string.Equals(uri, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(_currentWebViewUri))
            {
                PreviewDiagnostics.Info(
                    "PreviewWebView",
                    $"NavigationStarting requestId=\"{_blankWebViewNavigationRequestId}\" uri=\"{uri}\" reason=\"about-blank-clear\" generation={_previewGeneration} navigationGeneration={_blankWebViewNavigationGeneration}");
                return;
            }

            e.Cancel = true;
            PreviewDiagnostics.Info(
                "PreviewWebView",
                $"Navigation blocked requestId=\"{_currentWebViewRequestId}\" reason=\"stale-about-blank-clear\" uri=\"{uri}\" currentWebViewUri=\"{_currentWebViewUri}\" generation={_previewGeneration} navigationGeneration={_webViewNavigationGeneration}");
            return;
        }

        bool allowed = false;
        try
        {
            if (!string.IsNullOrEmpty(_currentWebViewUri))
            {
                var targetUriObj = new Uri(_currentWebViewUri);
                var currentUriObj = new Uri(uri);
                if (string.Equals(targetUriObj.AbsoluteUri, currentUriObj.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
                {
                    allowed = true;
                }
            }
        }
        catch
        {
            allowed = string.Equals(uri, _currentWebViewUri, StringComparison.OrdinalIgnoreCase);
        }

        PreviewDiagnostics.LogTiming("NavigationStarting", _currentWebViewRequestId, _previewGeneration, uri);
        PreviewDiagnostics.Info("PreviewWebView", $"NavigationStarting requestId=\"{_currentWebViewRequestId}\" uri=\"{uri}\" currentWebViewUri=\"{_currentWebViewUri ?? ""}\" allowed={allowed} generation={_previewGeneration} navigationGeneration={_webViewNavigationGeneration}");

        if (allowed)
        {
            return;
        }

        // Block all document redirections, link clicks or page jumps
        e.Cancel = e.Cancel || true;
        PreviewDiagnostics.Info("PreviewWebView", $"Navigation blocked requestId=\"{_currentWebViewRequestId}\" reason=\"external-navigation-or-redirection\" uri=\"{uri}\"");
    }

    private void CoreWebView2_NewWindowRequested(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        PreviewDiagnostics.Info("PreviewWebView", $"Navigation blocked reason=\"new-window\" uri=\"{e.Uri}\"");
    }

    private void CoreWebView2_DownloadStarting(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2DownloadStartingEventArgs e)
    {
        e.Cancel = true;
        PreviewDiagnostics.Info("PreviewWebView", $"Navigation blocked reason=\"download\" uri=\"{e.DownloadOperation.Uri}\"");
    }

    private void CoreWebView2_NavigationCompleted(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
    {
        var currentUri = PreviewWebView.Source?.AbsoluteUri ?? _currentWebViewUri ?? "";
        if (string.Equals(currentUri, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            var completedRequestId = string.IsNullOrEmpty(_blankWebViewNavigationRequestId)
                ? _clearingWebViewRequestId
                : _blankWebViewNavigationRequestId;
            if (!string.IsNullOrEmpty(_currentWebViewUri))
            {
                PreviewDiagnostics.Info(
                    "PreviewWebView",
                    $"NavigationCompleted ignored requestId=\"{completedRequestId}\" uri=\"{currentUri}\" reason=\"stale-about-blank-clear\" currentWebViewUri=\"{_currentWebViewUri}\" generation={_previewGeneration} navigationGeneration={_webViewNavigationGeneration} blankGeneration={_blankWebViewNavigationGeneration}");
                return;
            }

            _isClearingWebView = false;
            PreviewDiagnostics.Info("PreviewWebView", $"NavigationCompleted requestId=\"{completedRequestId}\" uri=\"{currentUri}\" reason=\"about-blank-clear\" generation={_previewGeneration} navigationGeneration={_webViewNavigationGeneration}");
            _clearingWebViewRequestId = "";
            _blankWebViewNavigationRequestId = "";
            _blankWebViewNavigationGeneration = -1;
            // Do not show for blank page transitions (like ClearWebView)
            return;
        }

        var completedGen = _webViewNavigationGeneration;
        if (completedGen != _previewGeneration)
        {
            PreviewDiagnostics.Info("PreviewWebView", $"NavigationCompleted ignored requestId=\"{_currentWebViewRequestId}\" reason=\"generation-mismatch\" current={_previewGeneration} completed={completedGen} uri=\"{currentUri}\"");
            return;
        }

        var ext = Path.GetExtension(currentUri);
        bool isMediaOrAudio = string.Equals(ext, ".mp4", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(ext, ".webm", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(ext, ".mp3", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(ext, ".m4a", StringComparison.OrdinalIgnoreCase);

        if (e.IsSuccess || isMediaOrAudio)
        {
            PreviewDiagnostics.LogTiming("NavigationCompleted", _currentWebViewRequestId, completedGen, currentUri);
            PreviewDiagnostics.Info("PreviewWebView", $"NavigationCompleted requestId=\"{_currentWebViewRequestId}\" uri=\"{currentUri}\" success={e.IsSuccess} isMediaOrAudio={isMediaOrAudio} generation={completedGen}");
            PreviewDiagnostics.Verbose("PreviewWebView", $"WebView visibility changed Visible reason=\"Navigation completed\" generation={completedGen}");
            PreviewWebView.Visibility = Visibility.Visible;
            PreviewDiagnostics.LogTiming("Preview visible (WebView)", _currentWebViewRequestId, completedGen, currentUri);

            if (e.IsSuccess && PreviewTemporaryFileManager.IsMediaPreviewHtmlUri(currentUri))
            {
                _ = LogMediaPlaybackStateAsync(completedGen);
            }
        }
        else
        {
            PreviewDiagnostics.Error("PreviewWebView", $"Navigation failed requestId=\"{_currentWebViewRequestId}\" uri=\"{currentUri}\" webErrorStatus={e.WebErrorStatus} generation={completedGen}");

            bool isMhtml = string.Equals(ext, ".mht", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(ext, ".mhtml", StringComparison.OrdinalIgnoreCase);

            if (isMhtml && !_hasRetriedCurrentMhtml && completedGen == _previewGeneration)
            {
                _hasRetriedCurrentMhtml = true;
                PreviewDiagnostics.Info("PreviewWebView", $"Navigation retry requestId=\"{_currentWebViewRequestId}\" uri=\"{currentUri}\" reason=\"mhtml-first-load-failed\" generation={completedGen}");
                PreviewWebView.CoreWebView2.Navigate(currentUri);
            }
            else
            {
                PreviewDiagnostics.Error("PreviewWebView", $"Navigation failed uri=\"{currentUri}\" error={e.WebErrorStatus}");
                PreviewDiagnostics.Verbose("PreviewWebView", $"WebView visibility changed Collapsed reason=\"Navigation failed\" generation={completedGen}");
                PreviewWebView.Visibility = Visibility.Collapsed;

                if (_currentWebViewFileInfo is not null)
                {
                    ReplacePreviewWithUnsupportedInfo(_currentWebViewFileInfo);
                }
            }
        }
    }

    private async Task ClearWebViewAsync(string reason)
    {
        var requestId = _currentWebViewRequestId;
        _clearingWebViewRequestId = requestId;
        var activeGen = _webViewNavigationGeneration;
        PreviewDiagnostics.LogTiming($"ClearWebViewAsync start (reason={reason})", requestId, _previewGeneration, _currentPreviewPath ?? "");
        var swClearWv = System.Diagnostics.Stopwatch.StartNew();
        PreviewDiagnostics.Info("PreviewWebView", $"ClearWebViewAsync start requestId=\"{requestId}\" reason=\"{reason}\" generation={_previewGeneration} navigationGeneration={_webViewNavigationGeneration} initialized={_isWebViewInitialized}");
        if (!_isWebViewInitialized || PreviewWebView.CoreWebView2 == null)
        {
            try
            {
                DeleteCurrentTempMediaHtml();
            }
            catch (Exception ex)
            {
                PreviewDiagnostics.Error("PreviewMedia", $"Temporary media HTML delete failed reason=\"{ex.Message}\"");
            }
            _currentWebViewUri = null;
            _currentWebViewRequestId = "";
            _currentWebViewFileInfo = null;
            _blankWebViewNavigationRequestId = "";
            _blankWebViewNavigationGeneration = -1;
            _currentWebViewMediaGeneration = -1;
            _currentWebViewMediaType = "";
            PreviewDiagnostics.Verbose("PreviewWebView", $"WebView visibility changed Collapsed reason=\"Clearing WebView\" generation={_previewGeneration}");
            PreviewWebView.Visibility = Visibility.Collapsed;
            swClearWv.Stop();
            PreviewDiagnostics.LogTiming($"ClearWebViewAsync end (reason={reason})", requestId, _previewGeneration, "", swClearWv.ElapsedMilliseconds);
            PreviewDiagnostics.Info("PreviewWebView", $"ClearWebViewAsync end requestId=\"{requestId}\" reason=\"{reason}\" mode=\"not-initialized\" generation={_previewGeneration}");
            return;
        }

        var currentUri = PreviewWebView.Source?.AbsoluteUri ?? _currentWebViewUri ?? "";
        var isMediaHtml = PreviewTemporaryFileManager.IsMediaPreviewHtmlUri(currentUri);

        if (isMediaHtml)
        {
            var js = @"(() => {
                const media = document.querySelector('video, audio');
                if (media) {
                    media.pause();
                    media.removeAttribute('src');
                    media.load();
                    return 'ok';
                }
                return 'no-media';
            })()";
            var stopped = await StopWebViewMediaIfOwnerAsync(
                () => PreviewWebView.CoreWebView2.ExecuteScriptAsync(js),
                TimeSpan.FromMilliseconds(2000),
                () => IsCurrentWebViewClearOwner(requestId, activeGen),
                () => PreviewWebView.CoreWebView2.Stop(),
                error => PreviewDiagnostics.Error("PreviewWebView", error)).ConfigureAwait(true);
            if (stopped)
            {
                PreviewDiagnostics.Verbose("PreviewWebView", $"Media stopped\r\nreason=\"{reason}\"\r\ngeneration={activeGen}");
            }
            else
            {
                PreviewDiagnostics.Info(
                    "PreviewWebView",
                    $"ClearWebViewAsync skipped CoreWebView2.Stop requestId=\"{requestId}\" reason=\"owner-changed\" clearReason=\"{reason}\" currentRequestId=\"{_currentWebViewRequestId}\" clearGeneration={activeGen} currentNavigationGeneration={_webViewNavigationGeneration} previewGeneration={_previewGeneration}");
            }
        }

        if (!IsCurrentWebViewClearOwner(requestId, activeGen))
        {
            PreviewDiagnostics.Info(
                "PreviewWebView",
                $"ClearWebViewAsync skipped requestId=\"{requestId}\" reason=\"owner-changed\" clearReason=\"{reason}\" currentRequestId=\"{_currentWebViewRequestId}\" clearGeneration={activeGen} currentNavigationGeneration={_webViewNavigationGeneration} previewGeneration={_previewGeneration}");
            return;
        }

        _currentWebViewUri = null;
        _currentWebViewRequestId = "";
        _currentWebViewFileInfo = null;
        _currentWebViewMediaGeneration = -1;
        _currentWebViewMediaType = "";
        _isClearingWebView = true;
        _blankWebViewNavigationRequestId = requestId;
        _blankWebViewNavigationGeneration = activeGen;

        try
        {
            PreviewDiagnostics.Info("PreviewWebView", $"ClearWebView navigating to about:blank requestId=\"{requestId}\" generation={_previewGeneration} navigationGeneration={activeGen}");
            PreviewWebView.CoreWebView2.Navigate("about:blank");
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewWebView", $"ClearWebView navigate failed reason=\"{ex.Message}\"");
        }

        try
        {
            DeleteCurrentTempMediaHtml();
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewMedia", $"Temporary media HTML delete failed reason=\"{ex.Message}\"");
        }

        PreviewDiagnostics.Verbose("PreviewWebView", $"WebView visibility changed Collapsed reason=\"Clearing WebView\" generation={_previewGeneration}");
        PreviewWebView.Visibility = Visibility.Collapsed;
        swClearWv.Stop();
        PreviewDiagnostics.LogTiming($"ClearWebViewAsync end (reason={reason})", requestId, _previewGeneration, "", swClearWv.ElapsedMilliseconds);
        PreviewDiagnostics.Info("PreviewWebView", $"ClearWebViewAsync end requestId=\"{requestId}\" reason=\"{reason}\" generation={_previewGeneration} navigationGeneration={activeGen}");
    }

    private bool IsCurrentWebViewClearOwner(string requestId, int navigationGeneration)
    {
        return navigationGeneration == _webViewNavigationGeneration
            && string.Equals(requestId, _currentWebViewRequestId, StringComparison.Ordinal);
    }

    internal static async Task<bool> StopWebViewMediaIfOwnerAsync(
        Func<Task> executeStopScriptAsync,
        TimeSpan scriptTimeout,
        Func<bool> isStillClearOwner,
        Action stopWebView,
        Action<string>? onError = null)
    {
        var stopCalled = false;
        try
        {
            var jsTask = executeStopScriptAsync();
            var delayTask = Task.Delay(scriptTimeout);
            var completedTask = await Task.WhenAny(jsTask, delayTask).ConfigureAwait(true);
            if (completedTask == jsTask)
            {
                await jsTask.ConfigureAwait(true);
            }
            else
            {
                onError?.Invoke("Media stop JS execution timed out.");
            }
        }
        catch (Exception ex)
        {
            onError?.Invoke($"Media stop JS failed reason=\"{ex.Message}\"");
        }
        finally
        {
            if (isStillClearOwner())
            {
                stopCalled = true;
                try
                {
                    stopWebView();
                }
                catch (Exception ex)
                {
                    onError?.Invoke($"CoreWebView2.Stop failed reason=\"{ex.Message}\"");
                }
            }
        }

        return stopCalled;
    }

    private void ClearWebViewForShutdown()
    {
        Volatile.Write(ref _isPreviewPaneVisibleForHost, 0);
        if (_previewHostCoordinator is not null)
        {
            _ = _previewHostCoordinator.DisposeAsync();
        }
        try
        {
            PreviewWebView.CoreWebView2?.Stop();
            PreviewWebView.Source = new Uri("about:blank");
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Verbose("PreviewWebView", $"ClearWebViewForShutdown best-effort failed reason=\"{ex.Message}\"");
        }

        try
        {
            DeleteCurrentTempMediaHtml();
        }
        catch
        {
            // Ignore
        }
    }

    private void TogglePreviewMaximized()
    {
        SetPreviewMaximized(!_isPreviewMaximized);
    }

    private void SetPreviewMaximized(bool maximized)
    {
        if (_isPreviewMaximized == maximized)
        {
            return;
        }

        _isPreviewMaximized = maximized;
        PreviewDiagnostics.Verbose("Preview", $"SetPreviewMaximized maximized={maximized}");

        if (maximized)
        {
            // Save state prior to maximize
            RememberPreviewPaneSize();
            _previousPreviewRowHeight = PreviewPaneRow.Height;
            _previousPreviewColumnWidth = PreviewPaneColumn.Width;

            ItemsListHost.Visibility = Visibility.Collapsed;
            PreviewGridSplitter.Visibility = Visibility.Collapsed;

            var placement = AppSettings.NormalizePreviewPanePlacement(_settingsService.Settings.PreviewPanePlacement);
            if (placement == PreviewPanePlacement.Right)
            {
                PreviewSplitterColumn.Width = new GridLength(0);
                PreviewPaneColumn.Width = new GridLength(1, GridUnitType.Star);
            }
            else
            {
                PreviewSplitterRow.Height = new GridLength(0);
                PreviewPaneRow.Height = new GridLength(1, GridUnitType.Star);
            }

            PreviewDiagnostics.Verbose("Preview", "Preview maximize enabled");
        }
        else
        {
            ItemsListHost.Visibility = Visibility.Visible;
            PreviewGridSplitter.Visibility = Visibility.Visible;

            ApplyPreviewPanePlacement(isVisible: true);

            PreviewDiagnostics.Verbose("Preview", "Preview maximize disabled");
            PreviewDiagnostics.Verbose("Preview", "Preview maximize layout restored");
        }

        if (PreviewMaximizeButton is not null)
        {
            PreviewMaximizeButton.Content = maximized ? "\uE923" : "\uE922";
            PreviewMaximizeButton.ToolTip = _text.Get(maximized ? "PreviewRestore" : "PreviewMaximize");
        }

        // Run UpdateLayout to notify HwndHost and WebView2
        PreviewShellHostContainer.UpdateLayout();
        PreviewWebView.UpdateLayout();
    }

    private void PreviewMaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        TogglePreviewMaximized();
    }

    private async Task LogMediaPlaybackStateAsync(int generation)
    {
        await Task.Delay(700);
        if (generation != _previewGeneration)
        {
            return;
        }

        try
        {
            var isCurrentMedia = generation == _currentWebViewMediaGeneration;
            var mediaType = isCurrentMedia ? _currentWebViewMediaType : "";
            var autoPlayVideoSetting = isCurrentMedia && _currentWebViewMediaAutoPlayVideoSetting;
            var autoPlayAudioSetting = isCurrentMedia && _currentWebViewMediaAutoPlayAudioSetting;
            var expectedAutoPlay = isCurrentMedia && _currentWebViewMediaEffectiveAutoPlay;
            var expectedMuted = isCurrentMedia && _currentWebViewMediaEffectiveMuted;
            var js = @"(() => {
                var media = document.getElementById('media');
                if (!media) return JSON.stringify({ error: 'No media element found' });
                var playError = window.playError || '';
                var autoplaySatisfied = media.autoplay ? (!media.paused || media.currentTime > 0 || !!playError) : true;
                var stoppedSatisfied = media.autoplay ? true : (media.paused && media.currentTime < 0.1);
                return JSON.stringify({
                    paused: media.paused,
                    muted: media.muted,
                    autoplay: media.autoplay,
                    currentTime: media.currentTime,
                    readyState: media.readyState,
                    playError: playError,
                    autoplaySatisfied: autoplaySatisfied,
                    stoppedSatisfied: stoppedSatisfied
                });
            })()";

            if (_isWebViewInitialized && PreviewWebView.CoreWebView2 != null)
            {
                var jsonResult = await PreviewWebView.CoreWebView2.ExecuteScriptAsync(js);
                if (!string.IsNullOrEmpty(jsonResult) && jsonResult != "null")
                {
                    try
                    {
                        var rawJson = System.Text.Json.JsonSerializer.Deserialize<string>(jsonResult);
                        if (!string.IsNullOrEmpty(rawJson))
                        {
                            using (var doc = System.Text.Json.JsonDocument.Parse(rawJson))
                            {
                                var root = doc.RootElement;
                                if (root.TryGetProperty("error", out _))
                                {
                                    PreviewDiagnostics.Error("PreviewMedia", $"Media state query reported error: {rawJson}");
                                }
                                else
                                {
                                    var paused = root.GetProperty("paused").GetBoolean().ToString().ToLowerInvariant();
                                    var mutedVal = root.GetProperty("muted").GetBoolean().ToString().ToLowerInvariant();
                                    var autoplay = root.GetProperty("autoplay").GetBoolean().ToString().ToLowerInvariant();
                                    var currentTime = root.GetProperty("currentTime").GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture);
                                    var readyState = root.GetProperty("readyState").GetInt32().ToString();
                                    var playError = root.GetProperty("playError").GetString() ?? "";

                                    PreviewDiagnostics.Verbose("PreviewMedia", $"State\r\nmediaType=\"{mediaType}\"\r\nexpectedAutoPlay={expectedAutoPlay.ToString().ToLowerInvariant()}\r\nexpectedMuted={expectedMuted.ToString().ToLowerInvariant()}\r\npaused={paused}\r\nmuted={mutedVal}\r\nplayError=\"{playError}\"\r\ngeneration={generation}");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        PreviewDiagnostics.Error("PreviewMedia", $"Failed to parse media state JSON. Raw={jsonResult}. Error={ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewMedia", $"Media state query failed reason=\"{ex.Message}\"");
        }
    }

    private void DeleteCurrentTempMediaHtml()
    {
        if (string.IsNullOrEmpty(_currentTempMediaHtmlPath))
        {
            return;
        }

        var path = _currentTempMediaHtmlPath;
        var ownerGeneration = _currentTempMediaHtmlGeneration;
        _currentTempMediaHtmlPath = null;
        _currentTempMediaHtmlGeneration = -1;

        PreviewTemporaryFileManager.DeleteMediaPreviewHtml(path, ownerGeneration, "owner-cleared");
    }
}
