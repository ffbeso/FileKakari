using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FileKakari;

sealed class FolderPaneController
{
    private readonly ObservableCollection<FolderPane> _displayPanes;
    private readonly FileService _fileService;
    private readonly SpecialLocationService _specialLocationService;
    private readonly DriveAvailabilityService _driveAvailabilityService;
    private readonly StatusSummaryService _statusSummary;
    private readonly LocalizationService _text;
    private readonly PerformanceLogger _performanceLogger;
    private readonly DevListPerfOptions _devListPerfOptions;
    private readonly Func<bool> _sortFoldersFirst;
    private readonly Func<string, bool> _shouldLoadExtraColumns;
    private readonly Func<FolderPane, WorkspaceTabState, bool> _isCurrentPaneOwner;
    private readonly Func<FolderPane, ListView?>? _getListView;

    internal FolderPaneController(
        ObservableCollection<FolderPane> displayPanes,
        FileService fileService,
        SpecialLocationService specialLocationService,
        DriveAvailabilityService driveAvailabilityService,
        StatusSummaryService statusSummary,
        LocalizationService text,
        PerformanceLogger performanceLogger,
        DevListPerfOptions devListPerfOptions,
        Func<bool> sortFoldersFirst,
        Func<string, bool> shouldLoadExtraColumns,
        Func<FolderPane, WorkspaceTabState, bool> isCurrentPaneOwner,
        Func<FolderPane, ListView?>? getListView = null)
    {
        _displayPanes = displayPanes;
        _fileService = fileService;
        _specialLocationService = specialLocationService;
        _driveAvailabilityService = driveAvailabilityService;
        _statusSummary = statusSummary;
        _text = text;
        _performanceLogger = performanceLogger;
        _devListPerfOptions = devListPerfOptions;
        _sortFoldersFirst = sortFoldersFirst;
        _shouldLoadExtraColumns = shouldLoadExtraColumns;
        _isCurrentPaneOwner = isCurrentPaneOwner;
        _getListView = getListView;
    }

    internal void ClearDisplayPanes()
    {
        _displayPanes.Clear();
    }

    internal void RefreshDisplayPanes(WorkspaceSession session, bool isActivePaneActive)
    {
        var nextPanes = new List<FolderPane>();
        foreach (var paneGroup in session.PaneGroups)
        {
            paneGroup.IsActive = ReferenceEquals(paneGroup, session.ActivePaneGroup) && isActivePaneActive;
            nextPanes.Add(paneGroup);
        }

        ReplaceDisplayPanes(nextPanes);
    }

    internal async Task LoadDisplayPanesAsync(Dispatcher dispatcher)
    {
        var panes = _displayPanes.ToList();
        if (panes.Count == 0)
        {
            return;
        }

        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        PerfLog.WriteVerbose($"folder-pane-display-load-start panes={panes.Count} detail=\"{string.Join("|", panes.Select(pane => $"{pane.Id}:{pane.ActiveTabState?.CurrentPath ?? ""}"))}\"");
        await Task.WhenAll(panes.Select(LoadPaneItemsAsync));
        await dispatcher.InvokeAsync(() =>
        {
            foreach (var pane in panes)
            {
                pane.RefreshDisplay();
            }
        }, DispatcherPriority.ContextIdle);
        PerfLog.WriteVerbose($"folder-pane-display-load-complete panes={panes.Count} detail=\"{string.Join("|", panes.Select(pane => $"{pane.Id}:{pane.FileList.Items.Count}"))}\"");
    }

    internal Task LoadPaneItemsAsync(FolderPane pane)
    {
        return LoadPaneItemsAsync(pane, CancellationToken.None);
    }

    internal async Task<bool> LoadPaneItemsAsync(FolderPane pane, CancellationToken cancellationToken, bool refreshDateGroups = false,
        Stopwatch? subTabTimer = null)
    {
        var targetState = pane.ActiveTabState;
        if (targetState is null)
        {
            pane.FileList.StatusText = "";
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var requestedPath = targetState.CurrentPath;
        var loadGeneration = pane.FileList.BeginLoad(targetState.Id, requestedPath);
        pane.FileList.SubTabTimer = subTabTimer;
        var enumerationCompleted = false;
        _ = VerifyInactiveTabPathsAsync(pane);

        if (SpecialLocationService.IsSpecialUri(targetState.CurrentPath))
        {
            targetState.SetPathMissing(false);
            pane.FileList.IsPathMissing = false;
            await LoadSpecialLocationItemsAsync(pane, targetState, cancellationToken, loadGeneration);
            return false;
        }

        if (subTabTimer is not null && targetState.GroupMode != GroupMode.None
            && targetState.CachedItems is { Count: >= 500 })
        {
            // Let the tab highlight paint before WPF lays out the grouped rows.
            // Recheck ownership and cache validity after yielding.
            pane.FileList.StatusText = _text.Get("SubTabSwitching");
            // Do not lay out the old rows under the newly selected tab. Keep a
            // focused list visible for keyboard switches and inline editing.
            var list = _getListView?.Invoke(pane);
            var hideOutgoing = list is { Visibility: Visibility.Visible, IsKeyboardFocusWithin: false }
                && ReferenceEquals(list.DataContext, pane);
            try
            {
                if (hideOutgoing) list!.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed);
                await Dispatcher.Yield(DispatcherPriority.Loaded);
            }
            finally
            {
                if (hideOutgoing) list!.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(pane.ActiveTabState, targetState)
                || !pane.FileList.IsLoadCurrent(loadGeneration, targetState.Id, requestedPath)) return false;
        }

        // Measure folder listing duration (ms) for performance logging
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        if (CanRestorePaneCache(pane, targetState)
            && targetState.CachedItems is { } cachedItems)
        {
            // A superseded enumeration cannot clear its flag in finally. This
            // generation restores synchronously and must not block new drags.
            pane.IsLoading = false;
            targetState.SetPathMissing(false);
            pane.FileList.IsPathMissing = false;
            var cachedSortFoldersFirst = _sortFoldersFirst();
            if (CanReuseDisplayedItems(pane, targetState, cachedItems, cachedSortFoldersFirst))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ApplyViewStateToPane(pane, targetState, cachedSortFoldersFirst);
                UpdateStatus(pane);
                pane.RefreshDisplay();
                PerfLog.WriteVerbose(
                    $"folder-pane-display-reuse paneId={pane.Id} stateId={targetState.Id} " +
                    $"path=\"{targetState.CurrentPath}\" items={pane.FileList.Items.Count}");
                _ = VerifyCachedDirectoryExistsAsync(pane, targetState, requestedPath, loadGeneration);
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var cachePublishTimer = Stopwatch.StartNew();
            using (pane.FileList.ItemsView.DeferRefresh())
            {
                pane.FileList.ReplaceItems(targetState.CurrentPath, cachedItems, targetState.LastLoadedAt, targetState.Id, reuseGroupCache: true);
                ApplyViewStateToPane(pane, targetState, cachedSortFoldersFirst);
            }
            PerfLog.WriteTiming($"pane-cache-publish pane={pane.Id} state={targetState.Id} generation={loadGeneration} count={cachedItems.Count} elapsedMs={cachePublishTimer.Elapsed.TotalMilliseconds:F2} includesDeferredRefresh=true");
            MainWindow.WriteDiagLog(BuildReplaceCompleteLog(pane, targetState));
            stopwatch.Stop();
            if (targetState.LastLoadElapsedMs is null)
            {
                targetState.LastLoadElapsedMs = stopwatch.ElapsedMilliseconds;
            }
            UpdateStatus(pane);
            pane.RefreshDisplay();
            MainWindow.SyncPaneGroupCollapseState(pane);
            _performanceLogger.Write($"folder-pane-cache-restore paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" items={pane.FileList.Items.Count} lastLoaded=\"{FormatTimestamp(pane.FileList.LastLoadedAt)}\" lastExternalChange=\"{FormatTimestamp(pane.FileList.LastExternalChangeAt)}\"");
            _ = VerifyCachedDirectoryExistsAsync(pane, targetState, requestedPath, loadGeneration);
            return false;
        }

        if (!await _driveAvailabilityService.DirectoryExistsAsync(targetState.CurrentPath))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ClearPaneAfterLoadFailure(pane, targetState, requestedPath, loadGeneration, "directory-not-found", null);
            if (pane.FileList.IsLoadCurrent(loadGeneration, targetState.Id, requestedPath))
            {
                pane.IsLoading = false;
            }
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!IsCurrentPaneLoadOwner(pane, targetState, requestedPath, loadGeneration)) return false;
        targetState.SetPathMissing(false);
        pane.FileList.IsPathMissing = false;
        pane.IsLoading = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            pane.FileList.StatusText = _text.Get("LoadingZero");
            var sortColumn = _devListPerfOptions.SortEnabled ? targetState.SortColumn : "__none";
            var sortAscending = targetState.SortAscending;
            var sortFoldersFirst = _sortFoldersFirst();
            var extraColumnsEnabled = _shouldLoadExtraColumns(sortColumn);
            // Sorted enumeration makes every published prefix correctly ordered.
            // Grouped panes keep the existing snapshot path and tie-breaking order.
            var enumerationSortColumn = sortColumn;
            _performanceLogger.Write($"folder-pane-load-start paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" sort={sortColumn}:{sortAscending} shellIcons={_devListPerfOptions.ShellIconsEnabled}");

            var groupMode = targetState.GroupMode;
            var (items, preparedGroups) = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entries = _fileService.Enumerate(
                    requestedPath,
                    enumerationSortColumn,
                    sortAscending,
                    sortFoldersFirst,
                    extraColumnsEnabled,
                    cancellationToken).ToList();
                enumerationCompleted = true;

                // These new entries are still private to the worker. Never read
                // live pane rows or the tab's mutable state from this thread.
                FileListGroupCache? groups = null;
                if (groupMode != GroupMode.None && !refreshDateGroups && entries.Count >= 2048)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    groups = new FileListGroupCache();
                    groups.EnsureRepresentatives(entries, groupMode, sortColumn, sortAscending, sortFoldersFirst);
                }
                return (entries, groups);
            }, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            if (!IsCurrentPaneLoadOwner(pane, targetState, requestedPath, loadGeneration))
            {
                LogLoadFailureSkip(pane, targetState, requestedPath, loadGeneration, "owner-or-generation-mismatch", null);
                return false;
            }

            if (refreshDateGroups && targetState.GroupMode == GroupMode.Date
                && pane.FileList.IsLoadedFor(targetState.Id, requestedPath)
                && sortColumn == pane.FileList.DisplaySortColumn && sortColumn == targetState.SortColumn
                && sortAscending == targetState.SortAscending && sortAscending == pane.FileList.DisplaySortAscending
                && sortFoldersFirst == pane.FileList.DisplaySortFoldersFirst
                && _getListView?.Invoke(pane) is { } listView
                && ReferenceEquals(listView.ItemsSource, pane.FileList.ItemsView)
                && DateGroupRefresh.TryApply(listView, pane.FileList.LastLoadedAt, items))
            {
                targetState.StoreItems(requestedPath, pane.FileList.Items.ToArray());
                pane.FileList.LastLoadedAt = targetState.LastLoadedAt;
                targetState.ClearPendingExternalChange();
                targetState.LastLoadElapsedMs = stopwatch.ElapsedMilliseconds;
                _ = UpdateStatusAsync(pane, listView.SelectedItems.OfType<FileEntry>().ToArray());
                pane.RefreshDisplay();
                _performanceLogger.Write($"folder-pane-date-group-diff paneId={pane.Id} items={items.Count}");
                return true;
            }

            AnchorScrollState? capturedAnchor = null;
            if (targetState.GroupMode != GroupMode.None
                && pane.FileList.PendingDeleteScrollRestoreState is null)
            {
                // The view can still contain the previous subtab here. Restore
                // the requested tab's saved anchor, never that previous view.
                capturedAnchor = targetState.AnchorState;
            }

            if (targetState.GroupMode == GroupMode.None && items.Count > AdaptiveBatchSizer.MinimumSize)
            {
                var published = await StagedFileListPublisher.PublishAsync(
                    pane.FileList, items, requestedPath, targetState.Id,
                    () => IsCurrentPaneLoadOwner(pane, targetState, requestedPath, loadGeneration),
                    () => ApplyViewStateToPane(pane, targetState, sortFoldersFirst),
                    (count, uiMs, nextSize) =>
                    {
                        pane.FileList.StatusText = _text.Format("LoadingProgress", count, stopwatch.ElapsedMilliseconds);
                        _performanceLogger.Write($"folder-pane-batch paneId={pane.Id} generation={loadGeneration} items={count} uiMs={uiMs:F2} nextBatch={nextSize}");
                    }, cancellationToken);
                if (!published) return false;
                // The user may have changed grouping while batches were being added.
                // Rebuild group representatives/indexes from the complete collection.
                if (targetState.GroupMode != GroupMode.None)
                    ApplyViewStateToPane(pane, targetState, _sortFoldersFirst());
                targetState.StoreItems(requestedPath, items);
                pane.FileList.LastLoadedAt = targetState.LastLoadedAt;
            }
            else
            {
                targetState.StoreItems(requestedPath, items);
                using (pane.FileList.ItemsView.DeferRefresh())
                {
                    pane.FileList.ReplaceItems(requestedPath, items, targetState.LastLoadedAt, targetState.Id,
                        preparedGroups: groupMode == targetState.GroupMode ? preparedGroups : null);
                    ApplyViewStateToPane(pane, targetState, sortFoldersFirst);
                }
            }
            targetState.ClearPendingExternalChange();
            if (pane.FileList.PendingDeleteScrollRestoreState is null)
            {
                pane.FileList.PendingAnchorScrollState = capturedAnchor;
            }
            MainWindow.WriteDiagLog(BuildReplaceCompleteLog(pane, targetState));
            stopwatch.Stop();
            targetState.LastLoadElapsedMs = stopwatch.ElapsedMilliseconds;
            UpdateStatus(pane);
            pane.RefreshDisplay();
            long groupBuildMs = pane.FileList.SimilarNameIndex?.LastBuildElapsedMs ?? 0;
            _performanceLogger.Write($"folder-pane-load-complete paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" items={pane.FileList.Items.Count} groupBuildMs={groupBuildMs} icons=deferred lastLoaded=\"{FormatTimestamp(pane.FileList.LastLoadedAt)}\"");
        }
        catch (OperationCanceledException ex)
        {
            _performanceLogger.Write($"folder-pane-load-cancelled paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" message=\"{ex.Message}\"");
            throw;
        }
        catch (Exception ex)
        {
            if (!enumerationCompleted && IsDeterministicFolderLoadFailure(ex))
            {
                ClearPaneAfterLoadFailure(pane, targetState, requestedPath, loadGeneration, "enumeration-failed", ex);
            }
            else
            {
                pane.FileList.StatusText = ex.Message;
                _performanceLogger.Write($"folder-pane-load-failed paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" type={ex.GetType().FullName} message=\"{ex.Message}\"");
            }
        }
        finally
        {
            if (pane.FileList.IsLoadCurrent(loadGeneration, targetState.Id, requestedPath))
            {
                pane.FileList.IsPublishingItems = false;
                pane.IsLoading = false;
            }
        }
        return false;
    }

    private bool IsCurrentPaneLoadOwner(FolderPane pane, WorkspaceTabState state, string path, long generation) =>
        pane.FileList.IsLoadCurrent(generation, state.Id, path)
        && ReferenceEquals(pane.ActiveTabState, state)
        && _isCurrentPaneOwner(pane, state);

    private void ClearPaneAfterLoadFailure(FolderPane pane, WorkspaceTabState state, string path, long generation, string reason, Exception? exception)
    {
        if (!IsCurrentPaneLoadOwner(pane, state, path, generation))
        {
            LogLoadFailureSkip(pane, state, path, generation, "owner-or-generation-mismatch", exception);
            return;
        }

        var isPathMissing = exception is null or DirectoryNotFoundException or DriveNotFoundException;
        state.SetPathMissing(isPathMissing);
        pane.FileList.ClearItemsAfterLoadFailure(path, isPathMissing);
        state.ClearItems();
        state.ClearPendingExternalChange();
        pane.RefreshDisplay();
        pane.FileList.StatusText = exception is null ? _text.Format("PathNotFound", path) : exception.Message;
        _performanceLogger.Write($"folder-pane-load-failure-cleared source={reason} paneId={pane.Id} stateId={state.Id} requestedPath=\"{path}\" generation={generation} exceptionType={exception?.GetType().FullName ?? "none"} ownerValid=true generationValid=true listCleared=true");
    }

    private void LogLoadFailureSkip(FolderPane pane, WorkspaceTabState state, string path, long generation, string skipReason, Exception? exception)
    {
        _performanceLogger.Write($"folder-pane-load-failure-skip paneId={pane.Id} stateId={state.Id} requestedPath=\"{path}\" generation={generation} exceptionType={exception?.GetType().FullName ?? "none"} ownerValid={_isCurrentPaneOwner(pane, state)} generationValid={pane.FileList.IsLoadCurrent(generation, state.Id, path)} skipReason={skipReason}");
    }

    private static bool IsDeterministicFolderLoadFailure(Exception exception) =>
        exception is DirectoryNotFoundException
            or DriveNotFoundException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException
            or PathTooLongException
            or IOException;

    internal void ApplyFilter(FolderPane pane, string filter, bool refreshUnchanged = true)
    {
        pane.FileList.SetDisplayFilterText(filter);
        if (string.IsNullOrWhiteSpace(filter))
        {
            CollectionViewUpdate.SetFilterAndRefresh(pane.FileList.ItemsView, null, refreshUnchanged);
        }
        else
        {
            CollectionViewUpdate.SetFilterAndRefresh(pane.FileList.ItemsView, item =>
                item is FileEntry entry
                && entry.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase), refreshUnchanged);
        }
    }

    internal void UpdateStatus(FolderPane pane)
    {
        if (pane.FileList.IsPathMissing || pane.ActiveTabState?.IsPathMissing == true)
        {
            var missingPath = pane.ActiveTabState?.CurrentPath ?? pane.FileList.CurrentPath;
            pane.FileList.StatusText = _text.Format("PathNotFound", missingPath);
            return;
        }

        var currentSummary = BuildCurrentViewSummary(pane);
        pane.FileList.StatusText = _statusSummary.BuildStatusSummary(
            currentSummary,
            pane.FileList.StatusMessagePrefix,
            [],
            selectedSizeText: null, elapsedMs: pane.ActiveTabState?.LastLoadElapsedMs, subTabTimer: pane.FileList.SubTabTimer);
    }

    internal async Task UpdateStatusAsync(FolderPane pane, IReadOnlyList<FileEntry> selectedEntries)
    {
        var owner = pane.ActiveTabState;
        if (pane.FileList.IsPathMissing || pane.ActiveTabState?.IsPathMissing == true)
        {
            var missingPath = pane.ActiveTabState?.CurrentPath ?? pane.FileList.CurrentPath;
            pane.FileList.StatusText = _text.Format("PathNotFound", missingPath);
            return;
        }
        var currentSummary = BuildCurrentViewSummary(pane);
        string Summary(string? size) => _statusSummary.BuildStatusSummary(
            currentSummary, pane.FileList.StatusMessagePrefix, selectedEntries,
            size, elapsedMs: owner?.LastLoadElapsedMs, subTabTimer: pane.FileList.SubTabTimer);

        var version = pane.FileList.SetStatus(Summary(null));
        if (selectedEntries.Count == 0 || !_devListPerfOptions.StatusAggregationEnabled) return;

        var selectedSize = await Task.Run(() => StatusSummaryService.SumKnownFileSizes(selectedEntries, CancellationToken.None));
        if (pane.FileList.StatusVersion == version && ReferenceEquals(owner, pane.ActiveTabState))
            pane.FileList.StatusText = Summary(StatusSummaryService.FormatSize(selectedSize));
    }

    private void ReplaceDisplayPanes(IEnumerable<FolderPane> panes)
    {
        var nextPanes = panes.ToList();
        for (var i = _displayPanes.Count - 1; i >= 0; i--)
        {
            if (!nextPanes.Contains(_displayPanes[i]))
            {
                _displayPanes.RemoveAt(i);
            }
        }

        for (var i = 0; i < nextPanes.Count; i++)
        {
            var pane = nextPanes[i];
            if (i < _displayPanes.Count && ReferenceEquals(_displayPanes[i], pane))
            {
                continue;
            }

            if (_displayPanes.Contains(pane))
            {
                _displayPanes.Move(_displayPanes.IndexOf(pane), i);
            }
            else
            {
                _displayPanes.Insert(i, pane);
            }
        }
    }

    private string BuildCurrentViewSummary(FolderPane pane)
    {
        return _statusSummary.BuildCurrentViewSummary(
            pane.FileList.Items,
            pane.FileList.ItemsView,
            pane.ActiveTabState?.FilterText,
            _devListPerfOptions.StatusAggregationEnabled,
            isSpecialLocation: pane.ActiveTabState is { } state && SpecialLocationService.IsSpecialUri(state.CurrentPath));
    }

    private async Task LoadSpecialLocationItemsAsync(FolderPane pane, WorkspaceTabState targetState, CancellationToken cancellationToken, long loadGeneration)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        if (CanRestorePaneCache(pane, targetState)
            && targetState.CachedItems is { } cachedItems)
        {
            var sortFoldersFirst = _sortFoldersFirst();
            if (CanReuseDisplayedItems(pane, targetState, cachedItems, sortFoldersFirst))
            {
                cancellationToken.ThrowIfCancellationRequested();
                UpdateStatus(pane);
                pane.RefreshDisplay();
                PerfLog.WriteVerbose(
                    $"folder-pane-display-reuse paneId={pane.Id} stateId={targetState.Id} " +
                    $"path=\"{targetState.CurrentPath}\" items={pane.FileList.Items.Count} special=true");
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentPaneLoadOwner(pane, targetState, targetState.CurrentPath, loadGeneration))
            {
                LogLoadFailureSkip(pane, targetState, targetState.CurrentPath, loadGeneration, "owner-or-generation-mismatch", null);
                return;
            }
            pane.FileList.ApplySort(targetState.SortColumn, targetState.SortAscending, sortFoldersFirst, null);
            pane.FileList.ReplaceItems(targetState.CurrentPath, cachedItems, targetState.LastLoadedAt, targetState.Id);
            MainWindow.WriteDiagLog(BuildReplaceCompleteLog(pane, targetState));
            ApplyFilter(pane, targetState.FilterText);
            stopwatch.Stop();
            if (targetState.LastLoadElapsedMs is null)
            {
                targetState.LastLoadElapsedMs = stopwatch.ElapsedMilliseconds;
            }
            UpdateStatus(pane);
            pane.RefreshDisplay();
            MainWindow.SyncPaneGroupCollapseState(pane);
            _performanceLogger.Write($"folder-pane-cache-restore paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" items={pane.FileList.Items.Count} lastLoaded=\"{FormatTimestamp(pane.FileList.LastLoadedAt)}\" special=true");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        pane.IsLoading = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            pane.FileList.StatusText = _text.Get("LoadingZero");
            _performanceLogger.Write($"folder-pane-load-start paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" view=this-pc");

            var items = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return _specialLocationService.EnumerateThisPc().ToList();
            }, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            targetState.StoreItems(targetState.CurrentPath, items);
            targetState.ClearPendingExternalChange();
            pane.FileList.ApplySort(targetState.SortColumn, targetState.SortAscending, _sortFoldersFirst(), null);
            pane.FileList.ReplaceItems(targetState.CurrentPath, items, targetState.LastLoadedAt, targetState.Id);
            MainWindow.WriteDiagLog(BuildReplaceCompleteLog(pane, targetState));
            ApplyFilter(pane, targetState.FilterText);
            stopwatch.Stop();
            targetState.LastLoadElapsedMs = stopwatch.ElapsedMilliseconds;
            UpdateStatus(pane);
            pane.RefreshDisplay();
            _performanceLogger.Write($"folder-pane-load-complete paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" items={pane.FileList.Items.Count} view=this-pc lastLoaded=\"{FormatTimestamp(pane.FileList.LastLoadedAt)}\"");
        }
        catch (OperationCanceledException ex)
        {
            _performanceLogger.Write($"folder-pane-load-cancelled paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" message=\"{ex.Message}\" view=this-pc");
            throw;
        }
        catch (Exception ex)
        {
            pane.FileList.StatusText = ex.Message;
            _performanceLogger.Write($"folder-pane-load-failed paneId={pane.Id} stateId={targetState.Id} path=\"{targetState.CurrentPath}\" type={ex.GetType().FullName} message=\"{ex.Message}\" view=this-pc");
        }
        finally
        {
            if (pane.FileList.IsLoadCurrent(loadGeneration, targetState.Id, targetState.CurrentPath))
            {
                pane.IsLoading = false;
            }
        }
    }

    private async Task VerifyCachedDirectoryExistsAsync(FolderPane pane, WorkspaceTabState targetState, string requestedPath, long loadGeneration)
    {
        if (string.IsNullOrWhiteSpace(requestedPath) || SpecialLocationService.IsSpecialUri(requestedPath))
        {
            return;
        }

        if (await _driveAvailabilityService.DirectoryExistsAsync(requestedPath))
        {
            return;
        }

        ClearPaneAfterLoadFailure(pane, targetState, requestedPath, loadGeneration, "cached-directory-not-found", null);
    }

    private async Task VerifyInactiveTabPathsAsync(FolderPane pane)
    {
        var activeState = pane.ActiveTabState;
        var inactiveTabs = pane.Tabs.Where(t => !ReferenceEquals(t.State, activeState)).ToList();
        foreach (var tab in inactiveTabs)
        {
            var path = tab.Navigation.CurrentPath;
            if (string.IsNullOrWhiteSpace(path) || SpecialLocationService.IsSpecialUri(path))
            {
                tab.SetPathMissing(false);
                continue;
            }

            var exists = await _driveAvailabilityService.DirectoryExistsAsync(path);
            if (!string.Equals(tab.Navigation.CurrentPath, path, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!exists)
            {
                tab.State.ClearItems();
            }

            tab.SetPathMissing(!exists);
        }
    }

    private static bool CanRestorePaneCache(FolderPane pane, WorkspaceTabState targetState)
    {
        return targetState.CachedItems is not null
            && !targetState.IsPathMissing
            && !targetState.HasPendingExternalChange
            && string.Equals(targetState.CachedPath, targetState.CurrentPath, StringComparison.OrdinalIgnoreCase)
            && (pane.FileList.LastExternalChangeAt is null
                || (targetState.LastLoadedAt is not null
                    && targetState.LastLoadedAt >= pane.FileList.LastExternalChangeAt));
    }

    private static bool CanReuseDisplayedItems(
        FolderPane pane,
        WorkspaceTabState targetState,
        IReadOnlyList<FileEntry> cachedItems,
        bool sortFoldersFirst)
    {
        return pane.FileList.IsLoadedFor(targetState.Id, targetState.CurrentPath)
            && pane.FileList.LastLoadedAt == targetState.LastLoadedAt
            && pane.FileList.Items.Count == cachedItems.Count
            && string.Equals(pane.FileList.DisplaySortColumn, targetState.SortColumn, StringComparison.Ordinal)
            && pane.FileList.DisplaySortAscending == targetState.SortAscending
            && pane.FileList.DisplaySortFoldersFirst == sortFoldersFirst
            && string.Equals(pane.FileList.DisplayFilterText, targetState.FilterText, StringComparison.Ordinal);
    }

    private static string FormatTimestamp(DateTimeOffset? timestamp)
    {
        return timestamp?.ToString("O") ?? "";
    }

    private static string BuildReplaceCompleteLog(FolderPane pane, WorkspaceTabState targetState)
    {
        return $"event=folder-pane-replace-complete paneId={pane.Id} stateId={targetState.Id} " +
            $"path=\"{targetState.CurrentPath}\" count={pane.FileList.Items.Count} " +
            $"firstItem=\"{FormatEntryPath(pane.FileList.Items.FirstOrDefault())}\" " +
            $"lastItem=\"{FormatEntryPath(pane.FileList.Items.LastOrDefault())}\" " +
            $"loadedPath=\"{pane.FileList.LoadedPath ?? ""}\" loadedStateId=\"{pane.FileList.LoadedStateId ?? ""}\" " +
            $"paneCurrentPath=\"{pane.CurrentPath}\" activeTabPath=\"{pane.ActiveTabState?.CurrentPath ?? ""}\" " +
            $"paneHash={pane.GetHashCode()}";
    }

    private static string FormatEntryPath(FileEntry? entry)
    {
        return entry?.FullPath?.Replace("\"", "\\\"", StringComparison.Ordinal) ?? "";
    }

    private void ApplyViewStateToPane(FolderPane pane, WorkspaceTabState targetState, bool sortFoldersFirst)
    {
        using var refresh = pane.FileList.ItemsView.DeferRefresh();
        SimilarNameGroupIndex? groupIndex = targetState.GroupMode == GroupMode.SimilarName
            ? pane.FileList.EnsureSimilarNameIndex()
            : null;

        var listView = _getListView?.Invoke(pane);
        if (listView is not null)
        {
            FileGroupHelper.ApplyGroupMode(listView, targetState.GroupMode, groupIndex);
        }
        else
        {
            FileGroupHelper.ApplyGroupMode(pane.FileList, targetState.GroupMode, groupIndex);
        }
        pane.FileList.ApplySort(targetState.SortColumn, targetState.SortAscending, sortFoldersFirst, null, targetState.GroupMode);
        ApplyFilter(pane, targetState.FilterText, refreshUnchanged: false);
    }
}
