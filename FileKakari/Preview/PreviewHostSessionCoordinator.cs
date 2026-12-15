using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FileKakari.Preview;

public interface IPreviewHostInstance
{
    int HostProcessId { get; }
    bool IsConnected { get; }

    event Action<PreviewLoadedEvent>? PreviewLoaded;
    event Action<PreviewFailedEvent>? PreviewFailed;
    event Action<string>? Disconnected;

    Task<bool> EnsureAttachedAsync(string requestId, TimeSpan timeout, CancellationToken cancellationToken);
    Task<bool> SendLoadPreviewAsync(string paneId, string filePath, string clsid, int widthPx, int heightPx, string requestId, CancellationToken cancellationToken = default);
    Task<bool> SendUnloadPreviewAsync(string paneId, string requestId);
    Task<PreviewHostSendStatus> SendUnloadPreviewDetailedAsync(string paneId, string requestId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => SendUnloadPreviewFallbackAsync(paneId, requestId);

    private async Task<PreviewHostSendStatus> SendUnloadPreviewFallbackAsync(string paneId, string requestId)
    {
        var sent = await SendUnloadPreviewAsync(paneId, requestId).ConfigureAwait(false);
        return sent ? PreviewHostSendStatus.Sent : PreviewHostSendStatus.Disconnected;
    }

    Task DisposeAsync();
}

public interface IPreviewHostFactory
{
    Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken);
}

public sealed record PreviewHostLoadRequest(
    string BaseRequestId,
    int Generation,
    string PaneId,
    string FilePath,
    string Clsid,
    Func<Task<(int WidthPx, int HeightPx)>> GetSizePxAsync,
    Func<bool> IsStillValid);

public enum PreviewHostLoadStatus
{
    Loaded,
    FailedHandler,
    FailedHost,
    Cancelled
}

public sealed record PreviewHostLoadOutcome(
    PreviewHostLoadStatus Status,
    string EffectiveRequestId,
    int Attempts,
    int RecoveryCount,
    long ElapsedMs,
    int HostProcessId,
    string Reason,
    PreviewLoadedEvent? LoadedEvent = null,
    PreviewFailedEvent? FailedEvent = null);

public sealed class PreviewHostSessionCoordinator
{
    public static readonly TimeSpan DefaultAttachTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultLoadTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultOfficeLoadTimeout = TimeSpan.FromSeconds(15);
    public const int DefaultMaxAutoRetries = 1;

    private static readonly HashSet<string> OfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".docm", ".dot", ".dotx", ".dotm",
        ".xls", ".xlsx", ".xlsm", ".xlsb", ".xlt", ".xltx", ".xltm", ".ods",
        ".ppt", ".pptx", ".pptm", ".pot", ".potx", ".potm", ".pps", ".ppsx", ".ppsm"
    };

    private readonly IPreviewHostFactory _hostFactory;
    private readonly TimeSpan _attachTimeout;
    private readonly TimeSpan _defaultLoadTimeout;
    private readonly TimeSpan _officeLoadTimeout;
    private readonly int _maxAutoRetries;
    private readonly SemaphoreSlim _hostGate = new(1, 1);
    private readonly object _attemptLock = new();

    private IPreviewHostInstance? _currentHost;
    private HostEventSubscription? _currentSubscription;
    private PendingAttempt? _activeAttempt;
    private bool _disposed;

    public PreviewHostSessionCoordinator(
        IPreviewHostFactory hostFactory,
        TimeSpan? attachTimeout = null,
        TimeSpan? defaultLoadTimeout = null,
        TimeSpan? officeLoadTimeout = null,
        int maxAutoRetries = DefaultMaxAutoRetries)
    {
        _hostFactory = hostFactory ?? throw new ArgumentNullException(nameof(hostFactory));
        _attachTimeout = attachTimeout ?? DefaultAttachTimeout;
        _defaultLoadTimeout = defaultLoadTimeout ?? DefaultLoadTimeout;
        _officeLoadTimeout = officeLoadTimeout ?? DefaultOfficeLoadTimeout;
        _maxAutoRetries = Math.Max(0, maxAutoRetries);
    }

    public IPreviewHostInstance? CurrentHost => Volatile.Read(ref _currentHost);

    public TimeSpan GetLoadTimeout(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && OfficeExtensions.Contains(ext)
            ? _officeLoadTimeout
            : _defaultLoadTimeout;
    }

    public void CancelActiveAttempt(string reason)
    {
        PendingAttempt? attempt;
        lock (_attemptLock)
        {
            attempt = _activeAttempt;
            _activeAttempt = null;
        }

        if (attempt is not null)
        {
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"CancelActiveAttempt req=\"{attempt.RequestId}\" baseReq=\"{attempt.BaseRequestId}\" gen={attempt.Generation} attempt={attempt.AttemptNumber} hostPid={attempt.Host.HostProcessId} reason=\"{reason}\"");
            attempt.TryComplete(AttemptResult.Cancelled(reason));
        }
    }

    public async Task<bool> UnloadPreviewAsync(
        string paneId,
        string requestId = "",
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        CancelActiveAttempt("unload-preview");
        var host = Volatile.Read(ref _currentHost);
        if (host is null || !host.IsConnected)
        {
            return false;
        }

        var status = await host.SendUnloadPreviewDetailedAsync(
            paneId,
            requestId,
            timeout ?? PreviewHostProcessManager.DefaultAuxiliarySendTimeout,
            cancellationToken).ConfigureAwait(false);

        if (status == PreviewHostSendStatus.Sent)
        {
            return true;
        }

        PreviewDiagnostics.Error(
            "PreviewHost",
            $"[Coordinator] UnloadPreview did not complete req=\"{requestId}\" hostPid={host.HostProcessId} status={status}");

        // Only invalidate the host when pipe framing/connection integrity is lost so locked file handles
        // held by an unresponsive/broken PreviewHost process are released; never restart on pre-lock timeout/cancel.
        if (status is PreviewHostSendStatus.TimedOutDuringWrite
            or PreviewHostSendStatus.CanceledDuringWrite
            or PreviewHostSendStatus.TransportError)
        {
            await InvalidateHostAsync(host, $"unload-failed:{status}").ConfigureAwait(false);
        }

        return false;
    }

    public async Task<PreviewHostLoadOutcome> ExecuteLoadAsync(
        PreviewHostLoadRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var totalSw = Stopwatch.StartNew();
        CancelActiveAttempt("superseded-by-new-request");

        var maxAttempts = 1 + _maxAutoRetries;
        var recoveryCount = 0;
        var lastHostPid = 0;
        var lastReason = "unknown";
        var effectiveRequestId = request.BaseRequestId;
        var loadTimeout = GetLoadTimeout(request.FilePath);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (_disposed || cancellationToken.IsCancellationRequested || !request.IsStillValid())
            {
                return BuildCancelledOutcome(request, effectiveRequestId, attempt - 1, recoveryCount, totalSw.ElapsedMilliseconds, lastHostPid, "cancelled-before-attempt");
            }

            effectiveRequestId = attempt == 1
                ? request.BaseRequestId
                : $"{request.BaseRequestId}-r{attempt - 1}";

            var attemptSw = Stopwatch.StartNew();
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"[Coordinator] Attempt START baseReq=\"{request.BaseRequestId}\" req=\"{effectiveRequestId}\" gen={request.Generation} attempt={attempt}/{maxAttempts} recoveryCount={recoveryCount} timeoutMs={loadTimeout.TotalMilliseconds:F0} fileName=\"{Path.GetFileName(request.FilePath)}\"");

            // 1. Ensure healthy host instance
            var host = await EnsureHealthyHostAsync(request, effectiveRequestId, attempt, cancellationToken).ConfigureAwait(false);
            if (_disposed || cancellationToken.IsCancellationRequested || !request.IsStillValid())
            {
                return BuildCancelledOutcome(request, effectiveRequestId, attempt, recoveryCount, totalSw.ElapsedMilliseconds, host?.HostProcessId ?? lastHostPid, "cancelled-after-host-start");
            }

            if (host is null)
            {
                lastReason = "host-start-failed";
                PreviewDiagnostics.Error(
                    "PreviewHost",
                    $"[Coordinator] Host start failed baseReq=\"{request.BaseRequestId}\" req=\"{effectiveRequestId}\" gen={request.Generation} attempt={attempt} elapsedMs={attemptSw.ElapsedMilliseconds} reason=\"{lastReason}\"");

                if (attempt <= _maxAutoRetries && CanRetry(request, cancellationToken))
                {
                    recoveryCount++;
                    continue;
                }

                return new PreviewHostLoadOutcome(
                    PreviewHostLoadStatus.FailedHost,
                    effectiveRequestId,
                    attempt,
                    recoveryCount,
                    totalSw.ElapsedMilliseconds,
                    lastHostPid,
                    lastReason);
            }

            lastHostPid = host.HostProcessId;

            // 2. Ensure attached (enforce _attachTimeout even if host implementation hangs)
            bool isAttached;
            try
            {
                var attachTask = host.EnsureAttachedAsync(effectiveRequestId, _attachTimeout, cancellationToken);
                try
                {
                    isAttached = await attachTask.WaitAsync(_attachTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    ObserveFaultedTask(attachTask);
                    isAttached = false;
                }
            }
            catch (OperationCanceledException)
            {
                return BuildCancelledOutcome(request, effectiveRequestId, attempt, recoveryCount, totalSw.ElapsedMilliseconds, lastHostPid, "cancelled-during-attach");
            }

            if (_disposed || cancellationToken.IsCancellationRequested || !request.IsStillValid())
            {
                return BuildCancelledOutcome(request, effectiveRequestId, attempt, recoveryCount, totalSw.ElapsedMilliseconds, lastHostPid, "cancelled-after-attach");
            }

            if (!isAttached)
            {
                lastReason = host.IsConnected ? "attach-timeout" : "host-disconnected-during-attach";
                PreviewDiagnostics.Error(
                    "PreviewHost",
                    $"[Coordinator] Attach failed baseReq=\"{request.BaseRequestId}\" req=\"{effectiveRequestId}\" gen={request.Generation} attempt={attempt} hostPid={lastHostPid} elapsedMs={attemptSw.ElapsedMilliseconds} reason=\"{lastReason}\"");

                await InvalidateHostAsync(host, lastReason).ConfigureAwait(false);

                if (attempt <= _maxAutoRetries && CanRetry(request, cancellationToken))
                {
                    recoveryCount++;
                    continue;
                }

                return new PreviewHostLoadOutcome(
                    PreviewHostLoadStatus.FailedHost,
                    effectiveRequestId,
                    attempt,
                    recoveryCount,
                    totalSw.ElapsedMilliseconds,
                    lastHostPid,
                    lastReason);
            }

            // 3. Register completion watcher BEFORE GetSizePx/SendLoadPreview to avoid missing immediate responses/disconnects
            using var timeoutCts = new CancellationTokenSource(loadTimeout);
            using var pending = new PendingAttempt(
                host,
                request.BaseRequestId,
                effectiveRequestId,
                request.Generation,
                attempt,
                cancellationToken,
                timeoutCts.Token);
            SetActiveAttempt(pending);

            using var cancelReg = cancellationToken.Register(() => pending.TryComplete(AttemptResult.Cancelled("caller-canceled")));
            using var timeoutReg = timeoutCts.Token.Register(() => pending.TryComplete(AttemptResult.HostFault("load-timeout")));

            AttemptResult attemptResult;
            try
            {
                if (!host.IsConnected)
                {
                    pending.TryComplete(AttemptResult.HostFault("host-disconnected-before-send"));
                }
                else
                {
                    // Race GetSizePxAsync against pending.Task so cancellation/timeout/superseding exits immediately
                    // and a late size result can never trigger SendLoadPreviewAsync.
                    var sizeTask = request.GetSizePxAsync();
                    var firstCompleted = await Task.WhenAny(sizeTask, pending.Task).ConfigureAwait(false);
                    if (!ReferenceEquals(firstCompleted, sizeTask))
                    {
                        ObserveFaultedTask(sizeTask);
                    }
                    else
                    {
                        var (wPx, hPx) = await sizeTask.ConfigureAwait(false);

                        // Re-verify all validity invariants AFTER async GetSizePxAsync completes and BEFORE sending LoadPreview.
                        if (_disposed
                            || cancellationToken.IsCancellationRequested
                            || !request.IsStillValid()
                            || pending.IsCompleted
                            || pending.Task.IsCompleted
                            || !IsCurrentActiveAttempt(pending))
                        {
                            pending.TryComplete(AttemptResult.Cancelled("stale-after-get-size"));
                        }
                        else if (!ReferenceEquals(Volatile.Read(ref _currentHost), host) || !host.IsConnected)
                        {
                            pending.TryComplete(AttemptResult.HostFault("host-changed-or-disconnected-after-get-size"));
                        }
                        else
                        {
                            // Race SendLoadPreviewAsync against pending.Task so a hung IPC send still honors loadTimeout
                            // and CancelActiveAttempt cancels pending.SendCancellationToken directly.
                            var sendTask = SendLoadGuardedAsync(
                                host,
                                request,
                                Math.Max(1, wPx),
                                Math.Max(1, hPx),
                                effectiveRequestId,
                                pending.SendCancellationToken,
                                pending);
                            var sendOrPending = await Task.WhenAny(sendTask, pending.Task).ConfigureAwait(false);
                            if (!ReferenceEquals(sendOrPending, sendTask))
                            {
                                ObserveFaultedTask(sendTask);
                            }
                            else
                            {
                                await sendTask.ConfigureAwait(false);
                            }
                        }
                    }
                }

                attemptResult = await pending.Task.ConfigureAwait(false);
            }
            finally
            {
                ClearActiveAttempt(pending);
            }

            attemptSw.Stop();

            if (_disposed || cancellationToken.IsCancellationRequested || !request.IsStillValid() || attemptResult.Kind == AttemptResultKind.Cancelled)
            {
                var cancelReason = attemptResult.Kind == AttemptResultKind.Cancelled
                    ? attemptResult.Reason
                    : "state-invalid-after-attempt";
                return BuildCancelledOutcome(request, effectiveRequestId, attempt, recoveryCount, totalSw.ElapsedMilliseconds, lastHostPid, cancelReason);
            }

            switch (attemptResult.Kind)
            {
                case AttemptResultKind.Loaded:
                    PreviewDiagnostics.Info(
                        "PreviewHost",
                        $"[Coordinator] Attempt SUCCEEDED baseReq=\"{request.BaseRequestId}\" req=\"{effectiveRequestId}\" gen={request.Generation} attempt={attempt} recoveryCount={recoveryCount} hostPid={lastHostPid} attemptElapsedMs={attemptSw.ElapsedMilliseconds} totalElapsedMs={totalSw.ElapsedMilliseconds}");
                    return new PreviewHostLoadOutcome(
                        PreviewHostLoadStatus.Loaded,
                        effectiveRequestId,
                        attempt,
                        recoveryCount,
                        totalSw.ElapsedMilliseconds,
                        lastHostPid,
                        "loaded",
                        LoadedEvent: attemptResult.LoadedEvent);

                case AttemptResultKind.FailedHandler:
                    // File-specific / unsupported handler errors must NOT restart the preview host.
                    PreviewDiagnostics.Error(
                        "PreviewHost",
                        $"[Coordinator] Handler failed (no restart) baseReq=\"{request.BaseRequestId}\" req=\"{effectiveRequestId}\" gen={request.Generation} attempt={attempt} hostPid={lastHostPid} stage=\"{attemptResult.FailedEvent?.Stage}\" code=0x{attemptResult.FailedEvent?.ErrorCode ?? 0:X8} elapsedMs={attemptSw.ElapsedMilliseconds}");
                    return new PreviewHostLoadOutcome(
                        PreviewHostLoadStatus.FailedHandler,
                        effectiveRequestId,
                        attempt,
                        recoveryCount,
                        totalSw.ElapsedMilliseconds,
                        lastHostPid,
                        attemptResult.Reason,
                        FailedEvent: attemptResult.FailedEvent);

                case AttemptResultKind.HostFault:
                    lastReason = attemptResult.Reason;
                    PreviewDiagnostics.Error(
                        "PreviewHost",
                        $"[Coordinator] Host fault detected baseReq=\"{request.BaseRequestId}\" req=\"{effectiveRequestId}\" gen={request.Generation} attempt={attempt}/{maxAttempts} recoveryCount={recoveryCount} hostPid={lastHostPid} elapsedMs={attemptSw.ElapsedMilliseconds} reason=\"{lastReason}\"");

                    await InvalidateHostAsync(host, lastReason).ConfigureAwait(false);

                    if (attempt <= _maxAutoRetries && CanRetry(request, cancellationToken))
                    {
                        recoveryCount++;
                        PreviewDiagnostics.Info(
                            "PreviewHost",
                            $"[Coordinator] Scheduling automatic recovery retry baseReq=\"{request.BaseRequestId}\" gen={request.Generation} nextAttempt={attempt + 1} recoveryCount={recoveryCount} reason=\"{lastReason}\"");
                        continue;
                    }

                    return new PreviewHostLoadOutcome(
                        PreviewHostLoadStatus.FailedHost,
                        effectiveRequestId,
                        attempt,
                        recoveryCount,
                        totalSw.ElapsedMilliseconds,
                        lastHostPid,
                        lastReason);
            }
        }

        return new PreviewHostLoadOutcome(
            PreviewHostLoadStatus.FailedHost,
            effectiveRequestId,
            maxAttempts,
            recoveryCount,
            totalSw.ElapsedMilliseconds,
            lastHostPid,
            lastReason);
    }

    public async Task DisposeAsync()
    {
        _disposed = true;
        CancelActiveAttempt("coordinator-dispose");

        IPreviewHostInstance? hostToDispose = null;
        await _hostGate.WaitAsync().ConfigureAwait(false);
        try
        {
            hostToDispose = DetachCurrentHostLocked("coordinator-dispose");
        }
        finally
        {
            _hostGate.Release();
        }

        if (hostToDispose is not null)
        {
            try
            {
                await hostToDispose.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PreviewDiagnostics.Error("PreviewHost", $"[Coordinator] DisposeAsync exception: {ex.Message}");
            }
        }
    }

    private bool CanRetry(PreviewHostLoadRequest request, CancellationToken cancellationToken)
    {
        return !_disposed && !cancellationToken.IsCancellationRequested && request.IsStillValid();
    }

    private static PreviewHostLoadOutcome BuildCancelledOutcome(
        PreviewHostLoadRequest request,
        string effectiveRequestId,
        int attempts,
        int recoveryCount,
        long elapsedMs,
        int hostPid,
        string reason)
    {
        PreviewDiagnostics.Info(
            "PreviewHost",
            $"[Coordinator] Attempt CANCELLED baseReq=\"{request.BaseRequestId}\" req=\"{effectiveRequestId}\" gen={request.Generation} attempts={attempts} recoveryCount={recoveryCount} hostPid={hostPid} elapsedMs={elapsedMs} reason=\"{reason}\"");
        return new PreviewHostLoadOutcome(
            PreviewHostLoadStatus.Cancelled,
            effectiveRequestId,
            attempts,
            recoveryCount,
            elapsedMs,
            hostPid,
            reason);
    }

    private async Task<IPreviewHostInstance?> EnsureHealthyHostAsync(
        PreviewHostLoadRequest request,
        string requestId,
        int attempt,
        CancellationToken cancellationToken)
    {
        await _hostGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || cancellationToken.IsCancellationRequested || !request.IsStillValid())
            {
                return null;
            }

            if (_currentHost is { IsConnected: true } existing)
            {
                PreviewDiagnostics.Info(
                    "PreviewHost",
                    $"[Coordinator] Host reused req=\"{requestId}\" gen={request.Generation} attempt={attempt} hostPid={existing.HostProcessId}");
                return existing;
            }

            var staleHost = DetachCurrentHostLocked("host-unhealthy-before-start");
            if (staleHost is not null)
            {
                // Dispose stale host without blocking start of replacement host.
                _ = SafeDisposeHostAsync(staleHost, "replace-unhealthy-host");
            }

            PreviewDiagnostics.Info(
                "PreviewHost",
                $"[Coordinator] Starting new PreviewHost req=\"{requestId}\" gen={request.Generation} attempt={attempt}");

            var newHost = await _hostFactory.CreateAndStartAsync(cancellationToken).ConfigureAwait(false);
            if (newHost is null)
            {
                return null;
            }

            if (_disposed || cancellationToken.IsCancellationRequested || !request.IsStillValid())
            {
                _ = SafeDisposeHostAsync(newHost, "cancelled-immediately-after-start");
                return null;
            }

            AttachCurrentHostLocked(newHost);
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"[Coordinator] New PreviewHost ready req=\"{requestId}\" gen={request.Generation} attempt={attempt} hostPid={newHost.HostProcessId}");
            return newHost;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _hostGate.Release();
        }
    }

    private async Task InvalidateHostAsync(IPreviewHostInstance expectedHost, string reason)
    {
        IPreviewHostInstance? hostToDispose = null;
        await _hostGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_currentHost, expectedHost))
            {
                hostToDispose = DetachCurrentHostLocked(reason);
            }
        }
        finally
        {
            _hostGate.Release();
        }

        if (hostToDispose is not null)
        {
            await SafeDisposeHostAsync(hostToDispose, reason).ConfigureAwait(false);
        }
    }

    private static async Task SafeDisposeHostAsync(IPreviewHostInstance host, string reason)
    {
        try
        {
            PreviewDiagnostics.Info("PreviewHost", $"[Coordinator] Disposing host hostPid={host.HostProcessId} reason=\"{reason}\"");
            await host.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewHost", $"[Coordinator] Host dispose failed hostPid={host.HostProcessId} reason=\"{reason}\" msg=\"{ex.Message}\"");
        }
    }

    private void AttachCurrentHostLocked(IPreviewHostInstance host)
    {
        Action<PreviewLoadedEvent> onLoaded = evt => HandleHostPreviewLoaded(host, evt);
        Action<PreviewFailedEvent> onFailed = evt => HandleHostPreviewFailed(host, evt);
        Action<string> onDisconnected = reason => HandleHostDisconnected(host, reason);

        host.PreviewLoaded += onLoaded;
        host.PreviewFailed += onFailed;
        host.Disconnected += onDisconnected;

        _currentSubscription = new HostEventSubscription(host, onLoaded, onFailed, onDisconnected);
        Volatile.Write(ref _currentHost, host);
    }

    private IPreviewHostInstance? DetachCurrentHostLocked(string reason)
    {
        var host = _currentHost;
        var subscription = _currentSubscription;
        _currentSubscription = null;
        Volatile.Write(ref _currentHost, null);

        if (subscription is not null)
        {
            subscription.Detach();
            PreviewDiagnostics.Info("PreviewHost", $"[Coordinator] Host events detached hostPid={subscription.Host.HostProcessId} reason=\"{reason}\"");
        }

        return host;
    }

    private void SetActiveAttempt(PendingAttempt pending)
    {
        PendingAttempt? previous;
        lock (_attemptLock)
        {
            previous = _activeAttempt;
            _activeAttempt = pending;
        }

        previous?.TryComplete(AttemptResult.Cancelled("replaced-by-newer-attempt"));
    }

    private bool IsCurrentActiveAttempt(PendingAttempt pending)
    {
        lock (_attemptLock)
        {
            return ReferenceEquals(_activeAttempt, pending);
        }
    }

    private static async Task SendLoadGuardedAsync(
        IPreviewHostInstance host,
        PreviewHostLoadRequest request,
        int widthPx,
        int heightPx,
        string effectiveRequestId,
        CancellationToken sendCancellationToken,
        PendingAttempt pending)
    {
        try
        {
            var sent = await host.SendLoadPreviewAsync(
                request.PaneId,
                request.FilePath,
                request.Clsid,
                widthPx,
                heightPx,
                effectiveRequestId,
                sendCancellationToken).ConfigureAwait(false);

            if (!sent)
            {
                pending.TryComplete(AttemptResult.HostFault("send-failed"));
            }
        }
        catch (OperationCanceledException)
        {
            // Caller cancellation or loadTimeout already completes pending via registered callbacks.
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error(
                "PreviewHost",
                $"[Coordinator] SendLoadPreviewAsync exception req=\"{effectiveRequestId}\" hostPid={host.HostProcessId} msg=\"{ex.Message}\"");
            pending.TryComplete(AttemptResult.HostFault($"send-exception:{ex.GetType().Name}"));
        }
    }

    private static void ObserveFaultedTask(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ClearActiveAttempt(PendingAttempt pending)
    {
        lock (_attemptLock)
        {
            if (ReferenceEquals(_activeAttempt, pending))
            {
                _activeAttempt = null;
            }
        }
    }

    private void HandleHostPreviewLoaded(IPreviewHostInstance senderHost, PreviewLoadedEvent evt)
    {
        PendingAttempt? active;
        lock (_attemptLock)
        {
            active = _activeAttempt;
        }

        if (active is null
            || !ReferenceEquals(active.Host, senderHost)
            || !ReferenceEquals(Volatile.Read(ref _currentHost), senderHost)
            || !string.Equals(evt.RequestId, active.RequestId, StringComparison.Ordinal))
        {
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"[Coordinator] Stale PreviewLoaded ignored req=\"{evt.RequestId}\" activeReq=\"{active?.RequestId ?? "none"}\" senderHostPid={senderHost.HostProcessId} currentHostPid={Volatile.Read(ref _currentHost)?.HostProcessId ?? 0}");
            return;
        }

        active.TryComplete(AttemptResult.Loaded(evt));
    }

    private void HandleHostPreviewFailed(IPreviewHostInstance senderHost, PreviewFailedEvent evt)
    {
        PendingAttempt? active;
        lock (_attemptLock)
        {
            active = _activeAttempt;
        }

        if (active is null
            || !ReferenceEquals(active.Host, senderHost)
            || !ReferenceEquals(Volatile.Read(ref _currentHost), senderHost)
            || !string.Equals(evt.RequestId, active.RequestId, StringComparison.Ordinal))
        {
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"[Coordinator] Stale PreviewFailed ignored req=\"{evt.RequestId}\" activeReq=\"{active?.RequestId ?? "none"}\" senderHostPid={senderHost.HostProcessId} currentHostPid={Volatile.Read(ref _currentHost)?.HostProcessId ?? 0}");
            return;
        }

        if (string.Equals(evt.Stage, "AttachNotReady", StringComparison.OrdinalIgnoreCase))
        {
            active.TryComplete(AttemptResult.HostFault("attach-not-ready"));
            return;
        }

        active.TryComplete(AttemptResult.FailedHandler(evt));
    }

    private void HandleHostDisconnected(IPreviewHostInstance senderHost, string reason)
    {
        PendingAttempt? active;
        lock (_attemptLock)
        {
            active = _activeAttempt;
        }

        if (active is not null && ReferenceEquals(active.Host, senderHost))
        {
            active.TryComplete(AttemptResult.HostFault($"host-disconnected:{reason}"));
            return;
        }

        PreviewDiagnostics.Info(
            "PreviewHost",
            $"[Coordinator] Idle host disconnected hostPid={senderHost.HostProcessId} reason=\"{reason}\"");
    }

    private sealed class HostEventSubscription
    {
        public IPreviewHostInstance Host { get; }
        private readonly Action<PreviewLoadedEvent> _onLoaded;
        private readonly Action<PreviewFailedEvent> _onFailed;
        private readonly Action<string> _onDisconnected;

        public HostEventSubscription(
            IPreviewHostInstance host,
            Action<PreviewLoadedEvent> onLoaded,
            Action<PreviewFailedEvent> onFailed,
            Action<string> onDisconnected)
        {
            Host = host;
            _onLoaded = onLoaded;
            _onFailed = onFailed;
            _onDisconnected = onDisconnected;
        }

        public void Detach()
        {
            Host.PreviewLoaded -= _onLoaded;
            Host.PreviewFailed -= _onFailed;
            Host.Disconnected -= _onDisconnected;
        }
    }

    private sealed class PendingAttempt : IDisposable
    {
        private readonly TaskCompletionSource<AttemptResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _sendCts;
        private readonly object _sendCtsLock = new();
        private int _completed;
        private bool _sendCtsDisposed;

        public PendingAttempt(
            IPreviewHostInstance host,
            string baseRequestId,
            string requestId,
            int generation,
            int attemptNumber,
            CancellationToken callerToken,
            CancellationToken timeoutToken)
        {
            Host = host;
            BaseRequestId = baseRequestId;
            RequestId = requestId;
            Generation = generation;
            AttemptNumber = attemptNumber;
            _sendCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeoutToken);
        }

        public IPreviewHostInstance Host { get; }
        public string BaseRequestId { get; }
        public string RequestId { get; }
        public int Generation { get; }
        public int AttemptNumber { get; }
        public bool IsCompleted => Volatile.Read(ref _completed) != 0;
        public Task<AttemptResult> Task => _tcs.Task;
        public CancellationToken SendCancellationToken => _sendCts.Token;

        public bool TryComplete(AttemptResult result)
        {
            if (Interlocked.CompareExchange(ref _completed, 1, 0) != 0)
            {
                return false;
            }

            try
            {
                // Cancel any waiting IPC send BEFORE signalling _tcs so continuations
                // cannot run Dispose() before _sendCts.Cancel() executes.
                if (result.Kind is AttemptResultKind.Cancelled or AttemptResultKind.HostFault)
                {
                    CancelSend();
                }
            }
            finally
            {
                _tcs.TrySetResult(result);
            }

            return true;
        }

        private void CancelSend()
        {
            lock (_sendCtsLock)
            {
                if (_sendCtsDisposed)
                {
                    return;
                }

                try
                {
                    _sendCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void Dispose()
        {
            lock (_sendCtsLock)
            {
                if (_sendCtsDisposed)
                {
                    return;
                }

                _sendCtsDisposed = true;
                _sendCts.Dispose();
            }
        }
    }

    private enum AttemptResultKind
    {
        Loaded,
        FailedHandler,
        HostFault,
        Cancelled
    }

    private sealed record AttemptResult(
        AttemptResultKind Kind,
        string Reason,
        PreviewLoadedEvent? LoadedEvent = null,
        PreviewFailedEvent? FailedEvent = null)
    {
        public static AttemptResult Loaded(PreviewLoadedEvent evt) => new(AttemptResultKind.Loaded, "loaded", LoadedEvent: evt);
        public static AttemptResult FailedHandler(PreviewFailedEvent evt) => new(AttemptResultKind.FailedHandler, $"handler-failed:{evt.Stage}", FailedEvent: evt);
        public static AttemptResult HostFault(string reason) => new(AttemptResultKind.HostFault, reason);
        public static AttemptResult Cancelled(string reason) => new(AttemptResultKind.Cancelled, reason);
    }
}
