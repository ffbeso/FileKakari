using System.IO;
using System.Threading;

namespace FileKakari;

public sealed class FolderWatchService : IDisposable
{
    private static readonly TimeSpan RefreshDebounce = TimeSpan.FromMilliseconds(200);
    private readonly object _gate = new();
    private readonly Dictionary<string, WatcherState> _watchers = new(StringComparer.OrdinalIgnoreCase);
    // A ticket represents one uninterrupted request to watch a particular folder.
    private readonly Dictionary<string, object> _recoveries = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal event Action<string>? RecoveryFailed;

    public event Action<string>? Changed;

    public event Action<IReadOnlyList<string>>? FileMetadataChanged;

    public event Action<string>? ChangeObserved;

    public event Action<string, Exception?>? WatchError;

    public IReadOnlyList<string> CurrentPaths
    {
        get
        {
            lock (_gate)
            {
                return _watchers.Keys.ToList();
            }
        }
    }

    public void Start(string path)
    {
        SetWatchedFolders([path]);
    }

    public void SetWatchedFolders(IEnumerable<string> paths)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            var requestedPaths = paths
                .Where(CanWatchFolder)
                .Select(NormalizeFolderPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var path in _watchers.Keys.Where(path => !requestedPaths.Contains(path)).ToList())
            {
                StopLocked(path);
            }

            foreach (var path in _recoveries.Keys.Where(path => !requestedPaths.Contains(path)).ToArray())
                _recoveries.Remove(path);

            foreach (var path in requestedPaths)
            {
                if (_watchers.ContainsKey(path) || _recoveries.ContainsKey(path))
                {
                    continue;
                }

                if (StartLocked(path) is { } error)
                {
                    ScheduleRecoveryLocked(path);
                    WatchError?.Invoke(path, error);
                }
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _recoveries.Clear();
            foreach (var path in _watchers.Keys.ToList())
            {
                StopLocked(path);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Stop();
        }
    }

    public static bool CanWatchFolder(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return false;
            }

            var root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return false;
            }

            var drive = new DriveInfo(root);
            return drive.IsReady
                && (drive.DriveType == DriveType.Fixed
                    || drive.DriveType == DriveType.Removable
                    || drive.DriveType == DriveType.Ram);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private Exception? StartLocked(string path)
    {
        try
        {
            var watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName
                    | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite
                    | NotifyFilters.Size
                    | NotifyFilters.CreationTime
            };
            var state = new WatcherState(path, watcher);
            _watchers.Add(path, state);
            watcher.Created += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Changed += OnChanged;
            watcher.Renamed += OnRenamed;
            watcher.Error += OnError;
            watcher.EnableRaisingEvents = true;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            StopLocked(path);
            return ex;
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        var watchedRoot = GetStatePath(sender);
        PerfLog.Write($"folder-watch-raw type={e.ChangeType} path=\"{e.FullPath}\" watchedRoot=\"{watchedRoot ?? ""}\"");
        if (e.ChangeType == WatcherChangeTypes.Changed)
        {
            QueueFileMetadataChanged(sender, e.FullPath);
        }
        else
        {
            QueueChanged(sender, e.FullPath);
        }

        ChangeObserved?.Invoke(e.FullPath);
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        var watchedRoot = GetStatePath(sender);
        PerfLog.Write($"folder-watch-raw type={e.ChangeType} path=\"{e.FullPath}\" oldPath=\"{e.OldFullPath}\" watchedRoot=\"{watchedRoot ?? ""}\"");
        QueueChanged(sender, e.FullPath);
        ChangeObserved?.Invoke(e.FullPath);
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        string? failedPath = null;
        lock (_gate)
        {
            var state = FindStateLocked(sender);
            if (state is not null)
            {
                failedPath = state.Path;
                StopLocked(state.Path);
                ScheduleRecoveryLocked(state.Path);
            }
        }

        if (!string.IsNullOrWhiteSpace(failedPath))
        {
            WatchError?.Invoke(failedPath, e.GetException());
        }
    }

    private void ScheduleRecoveryLocked(string path)
    {
        var ticket = new object();
        _recoveries[path] = ticket;
        _ = RecoverAsync(path, ticket);
    }

    private async Task RecoverAsync(string path, object ticket)
    {
        foreach (var delay in new[] { 250, 1000, 3000 })
        {
            await Task.Delay(delay).ConfigureAwait(false);
            Exception? error;
            lock (_gate)
            {
                if (_disposed || !_recoveries.TryGetValue(path, out var current) || current != ticket) return;
                error = StartLocked(path);
                if (error is null) _recoveries.Remove(path);
            }
            if (error is null)
            {
                // A full refresh after registration covers notifications lost during the outage.
                ChangeObserved?.Invoke(path);
                Changed?.Invoke(path);
                return;
            }
            PerfLog.Write($"folder-watch-retry path={path} error={error.Message}");
        }
        lock (_gate)
        {
            if (!_recoveries.TryGetValue(path, out var current) || current != ticket) return;
            _recoveries.Remove(path);
        }
        RecoveryFailed?.Invoke(path);
    }

    private void QueueChanged(object sender, string changedPath)
    {
        lock (_gate)
        {
            var state = FindStateLocked(sender);
            if (state is null)
            {
                return;
            }

            var previousPath = state.PendingChangedPath;
            state.PendingChangedPath = string.IsNullOrWhiteSpace(changedPath) ? state.Path : changedPath;
            PerfLog.Write(
                $"folder-watch-debounce-pending action={(string.IsNullOrWhiteSpace(previousPath) ? "enqueue" : "replace")} " +
                $"refreshType=full changedPath=\"{state.PendingChangedPath}\" previousPath=\"{previousPath ?? ""}\" watchedRoot=\"{state.Path}\"");
            state.DebounceTimer ??= new Timer(OnDebounceElapsed, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            state.DebounceTimer.Change(RefreshDebounce, Timeout.InfiniteTimeSpan);
            PerfLog.Write($"folder-watch-debounce-scheduled refreshType=full changedPath=\"{state.PendingChangedPath}\" watchedRoot=\"{state.Path}\" delayMs={(int)RefreshDebounce.TotalMilliseconds}");
        }
    }

    private void QueueFileMetadataChanged(object sender, string changedPath)
    {
        lock (_gate)
        {
            var state = FindStateLocked(sender);
            if (state is null)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(changedPath))
            {
                var added = state.PendingMetadataChangedPaths.Add(changedPath);
                PerfLog.Write(
                    $"folder-watch-debounce-pending action={(added ? "enqueue" : "merge")} " +
                    $"refreshType=metadata changedPath=\"{changedPath}\" watchedRoot=\"{state.Path}\" pendingCount={state.PendingMetadataChangedPaths.Count}");
            }

            state.DebounceTimer ??= new Timer(OnDebounceElapsed, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            state.DebounceTimer.Change(RefreshDebounce, Timeout.InfiniteTimeSpan);
            PerfLog.Write($"folder-watch-debounce-scheduled refreshType=metadata changedPath=\"{changedPath}\" watchedRoot=\"{state.Path}\" delayMs={(int)RefreshDebounce.TotalMilliseconds}");
        }
    }

    private void OnDebounceElapsed(object? stateObject)
    {
        string? changedPath;
        List<string> metadataChangedPaths;
        lock (_gate)
        {
            if (stateObject is not WatcherState state || !_watchers.TryGetValue(state.Path, out var active) || active != state)
            {
                return;
            }

            changedPath = state.PendingChangedPath;
            metadataChangedPaths = state.PendingMetadataChangedPaths.ToList();
            state.PendingChangedPath = null;
            state.PendingMetadataChangedPaths.Clear();
        }

        if (!string.IsNullOrWhiteSpace(changedPath))
        {
            PerfLog.Write($"folder-watch-debounce-execute refreshType=full changedPath=\"{changedPath}\"");
            Changed?.Invoke(changedPath);
            return;
        }

        if (metadataChangedPaths.Count > 0)
        {
            PerfLog.Write($"folder-watch-debounce-execute refreshType=metadata changes={metadataChangedPaths.Count}");
            FileMetadataChanged?.Invoke(metadataChangedPaths);
        }
    }

    private string? GetStatePath(object sender)
    {
        lock (_gate)
        {
            return FindStateLocked(sender)?.Path;
        }
    }

    private WatcherState? FindStateLocked(object sender)
    {
        return _watchers.Values.FirstOrDefault(state => ReferenceEquals(state.Watcher, sender));
    }

    private void StopLocked(string path)
    {
        if (!_watchers.Remove(path, out var state))
        {
            return;
        }

        state.DebounceTimer?.Dispose();
        state.PendingChangedPath = null;
        state.PendingMetadataChangedPaths.Clear();
        state.Watcher.EnableRaisingEvents = false;
        state.Watcher.Created -= OnChanged;
        state.Watcher.Deleted -= OnChanged;
        state.Watcher.Changed -= OnChanged;
        state.Watcher.Renamed -= OnRenamed;
        state.Watcher.Error -= OnError;
        state.Watcher.Dispose();
    }

    public static string NormalizeFolderPath(string path)
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed class WatcherState(string path, FileSystemWatcher watcher)
    {
        public string Path { get; } = path;

        public FileSystemWatcher Watcher { get; } = watcher;

        public Timer? DebounceTimer { get; set; }

        public string? PendingChangedPath { get; set; }

        public HashSet<string> PendingMetadataChangedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
