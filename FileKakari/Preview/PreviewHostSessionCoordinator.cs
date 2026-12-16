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
    event Action<PreviewUnloadedEvent>? PreviewUnloaded { add { } remove { } }
    event Action<ProcessErrorEvent>? ProcessError { add { } remove { } }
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

    async Task<bool> DisposeAndWaitExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        try
        {
            await DisposeAsync().WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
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

public enum PreviewHostUnloadStatus
{
    NoActiveHost,
    UnloadedAckReceived,
    ReleasedByHostTermination,
    SupersededByNewLoad,
    Failed
}

public sealed record PreviewHostUnloadOutcome(
    PreviewHostUnloadStatus Status,
    string EffectiveRequestId,
    int Attempts,
    int HostProcessId,
    string Reason)
{
    public bool IsReleased => Status is PreviewHostUnloadStatus.NoActiveHost
        or PreviewHostUnloadStatus.UnloadedAckReceived
        or PreviewHostUnloadStatus.ReleasedByHostTermination;
}

public sealed class PreviewHostSessionCoordinator
{
    public static readonly TimeSpan DefaultAttachTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultLoadTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultOfficeLoadTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultUnloadAckTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultHostExitTimeout = TimeSpan.FromSeconds(2);
    public const int DefaultMaxAutoRetries = 1;
    private const int MaxUnloadPreLockRetries = 1;
    private static readonly TimeSpan UnloadPreLockRetryDelay = TimeSpan.FromMilliseconds(25);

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
    private readonly List<IPreviewHostInstance> _unconfirmedTerminatingHosts = new();
    private readonly object _attemptLock = new();
    private readonly object _unloadLock = new();

    private IPreviewHostInstance? _currentHost;
    private HostEventSubscription? _currentSubscription;
    private PendingAttempt? _activeAttempt;
    private PendingAttach? _activeAttach;
    private PendingUnload? _activeUnload;
    private long _operationSequence;
    private long _unloadRequestSequence;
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

    // Deterministic test hook invoked after the loop-top generation check and immediately before PendingUnload registration.
    internal Func<int, Task>? OnBeforeRegisterUnloadForTest { get; set; }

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
        PendingAttach? attach;
        lock (_attemptLock)
        {
            attempt = _activeAttempt;
            _activeAttempt = null;
            attach = _activeAttach;
            _activeAttach = null;
        }

        attach?.TryCancel(reason);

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
        var opSeq = GetCurrentOperationSequence();
        CancelActiveAttempt("unload-preview");
        var host = Volatile.Read(ref _currentHost);
        if (host is null || !host.IsConnected)
        {
            return false;
        }

        var effectiveTimeout = timeout ?? PreviewHostProcessManager.DefaultAuxiliarySendTimeout;
        var baseReqId = string.IsNullOrEmpty(requestId)
            ? $"unload-{Interlocked.Increment(ref _unloadRequestSequence)}"
            : requestId;

        for (var attempt = 1; attempt <= 1 + MaxUnloadPreLockRetries; attempt++)
        {
            if (_disposed || cancellationToken.IsCancellationRequested || GetCurrentOperationSequence() != opSeq)
            {
                return false;
            }

            if (!ReferenceEquals(Volatile.Read(ref _currentHost), host) || !host.IsConnected)
            {
                return false;
            }

            var effectiveReqId = attempt == 1 ? baseReqId : $"{baseReqId}-r{attempt - 1}";
            if (OnBeforeRegisterUnloadForTest is { } beforeRegister)
            {
                await beforeRegister(attempt).ConfigureAwait(false);
            }

            using var pendingUnload = new PendingUnload(host, effectiveReqId, opSeq, cancellationToken);
            if (!TryRegisterActiveUnload(pendingUnload, opSeq))
            {
                return false;
            }

            try
            {
                var status = await host.SendUnloadPreviewDetailedAsync(
                    paneId,
                    effectiveReqId,
                    effectiveTimeout,
                    pendingUnload.SendCancellationToken).ConfigureAwait(false);

                if (status == PreviewHostSendStatus.Sent)
                {
                    return true;
                }

                if (_disposed || cancellationToken.IsCancellationRequested || GetCurrentOperationSequence() != opSeq)
                {
                    return false;
                }

                PreviewDiagnostics.Error(
                    "PreviewHost",
                    $"[Coordinator] UnloadPreview did not complete req=\"{effectiveReqId}\" attempt={attempt} hostPid={host.HostProcessId} status={status}");

                if (status == PreviewHostSendStatus.TimedOutBeforeLock && attempt <= MaxUnloadPreLockRetries)
                {
                    try
                    {
                        await Task.Delay(UnloadPreLockRetryDelay, pendingUnload.SendCancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return false;
                    }
                    continue;
                }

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
            finally
            {
                ClearActiveUnload(pendingUnload);
            }
        }

        return false;
    }

    public async Task<PreviewHostUnloadOutcome> EnsureUnloadedForReleaseAsync(
        string paneId,
        string requestId = "",
        TimeSpan? sendTimeout = null,
        TimeSpan? ackTimeout = null,
        TimeSpan? hostExitTimeout = null,
        CancellationToken cancellationToken = default)
    {
        var opSeq = GetCurrentOperationSequence();
        CancelActiveAttempt("unload-for-release");
        var host = Volatile.Read(ref _currentHost);
        var baseReqId = string.IsNullOrEmpty(requestId)
            ? $"unload-release-{Interlocked.Increment(ref _unloadRequestSequence)}"
            : requestId;

        var effectiveSendTimeout = sendTimeout ?? PreviewHostProcessManager.DefaultAuxiliarySendTimeout;
        var effectiveAckTimeout = ackTimeout ?? DefaultUnloadAckTimeout;
        var effectiveHostExitTimeout = hostExitTimeout ?? DefaultHostExitTimeout;

        if (host is null)
        {
            var pending = await ConfirmUnconfirmedTerminatingHostsAsync(effectiveHostExitTimeout, cancellationToken).ConfigureAwait(false);
            if (!pending.AllConfirmed)
            {
                return new PreviewHostUnloadOutcome(
                    PreviewHostUnloadStatus.Failed,
                    baseReqId,
                    0,
                    pending.LastHostPid,
                    "previous-host-termination-unconfirmed");
            }

            if (pending.HadTracked)
            {
                return new PreviewHostUnloadOutcome(
                    PreviewHostUnloadStatus.ReleasedByHostTermination,
                    baseReqId,
                    0,
                    pending.LastHostPid,
                    "previous-host-termination-confirmed");
            }

            return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.NoActiveHost, baseReqId, 0, 0, "no-active-host");
        }

        var hostPid = host.HostProcessId;
        var lastReqId = baseReqId;
        var attempts = 0;
        var failureReason = "unload-unknown";

        if (!host.IsConnected)
        {
            failureReason = "host-not-connected-before-unload";
            return await FallbackInvalidateHostForReleaseAsync(
                host, opSeq, lastReqId, attempts, effectiveHostExitTimeout, failureReason, cancellationToken).ConfigureAwait(false);
        }

        for (var attempt = 1; attempt <= 1 + MaxUnloadPreLockRetries; attempt++)
        {
            if (GetCurrentOperationSequence() != opSeq)
            {
                return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.SupersededByNewLoad, lastReqId, attempts, hostPid, "superseded-before-send");
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.Failed, lastReqId, attempts, hostPid, "caller-canceled");
            }

            attempts = attempt;
            var effectiveReqId = attempt == 1 ? baseReqId : $"{baseReqId}-r{attempt - 1}";
            lastReqId = effectiveReqId;

            if (OnBeforeRegisterUnloadForTest is { } beforeRegister)
            {
                await beforeRegister(attempt).ConfigureAwait(false);
            }

            using var pendingUnload = new PendingUnload(host, effectiveReqId, opSeq, cancellationToken);
            if (!TryRegisterActiveUnload(pendingUnload, opSeq))
            {
                return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.SupersededByNewLoad, effectiveReqId, attempts, hostPid, "superseded-at-registration");
            }

            try
            {
                var status = await host.SendUnloadPreviewDetailedAsync(
                    paneId,
                    effectiveReqId,
                    effectiveSendTimeout,
                    pendingUnload.SendCancellationToken).ConfigureAwait(false);

                if (GetCurrentOperationSequence() != opSeq)
                {
                    return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.SupersededByNewLoad, effectiveReqId, attempts, hostPid, "superseded-after-send");
                }

                if (status == PreviewHostSendStatus.Sent)
                {
                    // Distinguish send success from PreviewUnloaded confirmation: wait asynchronously for the matching ack.
                    UnloadWaitResult waitResult;
                    try
                    {
                        waitResult = await pendingUnload.Task.WaitAsync(effectiveAckTimeout, cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        waitResult = UnloadWaitResult.AckTimeout;
                    }
                    catch (OperationCanceledException)
                    {
                        if (GetCurrentOperationSequence() != opSeq)
                        {
                            return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.SupersededByNewLoad, effectiveReqId, attempts, hostPid, "superseded-during-ack-wait");
                        }
                        return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.Failed, effectiveReqId, attempts, hostPid, "caller-canceled-during-ack-wait");
                    }

                    if (waitResult.Kind == UnloadWaitResultKind.AckReceived)
                    {
                        var pending = await ConfirmUnconfirmedTerminatingHostsAsync(effectiveHostExitTimeout, cancellationToken).ConfigureAwait(false);
                        if (!pending.AllConfirmed)
                        {
                            return new PreviewHostUnloadOutcome(
                                PreviewHostUnloadStatus.Failed,
                                effectiveReqId,
                                attempts,
                                pending.LastHostPid,
                                "previous-host-termination-unconfirmed");
                        }

                        PreviewDiagnostics.Info(
                            "PreviewHost",
                            $"[Coordinator] UnloadPreview ack confirmed req=\"{effectiveReqId}\" attempt={attempt} hostPid={hostPid}");
                        return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.UnloadedAckReceived, effectiveReqId, attempts, hostPid, "preview-unloaded-ack");
                    }

                    if (waitResult.Kind == UnloadWaitResultKind.Superseded)
                    {
                        return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.SupersededByNewLoad, effectiveReqId, attempts, hostPid, waitResult.Reason);
                    }

                    failureReason = waitResult.Reason;
                    PreviewDiagnostics.Error(
                        "PreviewHost",
                        $"[Coordinator] UnloadPreview ack missing/interrupted req=\"{effectiveReqId}\" attempt={attempt} hostPid={hostPid} reason=\"{failureReason}\"");
                    break;
                }

                failureReason = $"send-status:{status}";
                PreviewDiagnostics.Error(
                    "PreviewHost",
                    $"[Coordinator] UnloadPreview for release failed send req=\"{effectiveReqId}\" attempt={attempt} hostPid={hostPid} status={status}");

                if (status == PreviewHostSendStatus.TimedOutBeforeLock && attempt <= MaxUnloadPreLockRetries)
                {
                    try
                    {
                        await Task.Delay(UnloadPreLockRetryDelay, pendingUnload.SendCancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (GetCurrentOperationSequence() != opSeq)
                        {
                            return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.SupersededByNewLoad, effectiveReqId, attempts, hostPid, "superseded-during-retry-delay");
                        }
                        return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.Failed, effectiveReqId, attempts, hostPid, "caller-canceled-during-retry-delay");
                    }
                    continue;
                }

                break;
            }
            finally
            {
                ClearActiveUnload(pendingUnload);
            }
        }

        // Unrecoverable unload failure (ack missing, persistent lock timeout, write timeout, or disconnect):
        // tear down ONLY the owned host instance and await exit so OS file handles are released.
        return await FallbackInvalidateHostForReleaseAsync(
            host, opSeq, lastReqId, attempts, effectiveHostExitTimeout, failureReason, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PreviewHostUnloadOutcome> FallbackInvalidateHostForReleaseAsync(
        IPreviewHostInstance targetHost,
        long opSeq,
        string requestId,
        int attempts,
        TimeSpan hostExitTimeout,
        string failureReason,
        CancellationToken cancellationToken)
    {
        if (GetCurrentOperationSequence() != opSeq)
        {
            return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.SupersededByNewLoad, requestId, attempts, targetHost.HostProcessId, "superseded-before-host-disposal");
        }

        IPreviewHostInstance hostToDispose;
        await _hostGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (GetCurrentOperationSequence() != opSeq)
            {
                return new PreviewHostUnloadOutcome(PreviewHostUnloadStatus.SupersededByNewLoad, requestId, attempts, targetHost.HostProcessId, "superseded-before-host-detach");
            }

            hostToDispose = ReferenceEquals(_currentHost, targetHost)
                ? DetachCurrentHostLocked($"release-fallback:{failureReason}") ?? targetHost
                : targetHost;
            TrackUnconfirmedTerminatingHostLocked(hostToDispose);
        }
        finally
        {
            _hostGate.Release();
        }

        PreviewDiagnostics.Error(
            "PreviewHost",
            $"[Coordinator] Falling back to host termination for preview file release req=\"{requestId}\" hostPid={targetHost.HostProcessId} reason=\"{failureReason}\"");

        var exited = await hostToDispose.DisposeAndWaitExitAsync(hostExitTimeout, cancellationToken).ConfigureAwait(false);
        if (exited)
        {
            await RemoveUnconfirmedTerminatingHostAsync(hostToDispose).ConfigureAwait(false);
            var pending = await ConfirmUnconfirmedTerminatingHostsAsync(hostExitTimeout, cancellationToken).ConfigureAwait(false);
            if (!pending.AllConfirmed)
            {
                return new PreviewHostUnloadOutcome(
                    PreviewHostUnloadStatus.Failed,
                    requestId,
                    attempts,
                    pending.LastHostPid,
                    "previous-host-termination-unconfirmed");
            }

            return new PreviewHostUnloadOutcome(
                PreviewHostUnloadStatus.ReleasedByHostTermination,
                requestId,
                attempts,
                targetHost.HostProcessId,
                $"released-by-host-termination:{failureReason}");
        }

        PreviewDiagnostics.Error(
            "PreviewHost",
            $"[Coordinator] Host termination could not be confirmed within {hostExitTimeout.TotalMilliseconds:F0}ms req=\"{requestId}\" hostPid={targetHost.HostProcessId} reason=\"{failureReason}\"");
        return new PreviewHostUnloadOutcome(
            PreviewHostUnloadStatus.Failed,
            requestId,
            attempts,
            targetHost.HostProcessId,
            $"host-termination-unconfirmed:{failureReason}");
    }

    private void TrackUnconfirmedTerminatingHostLocked(IPreviewHostInstance host)
    {
        for (var i = 0; i < _unconfirmedTerminatingHosts.Count; i++)
        {
            if (ReferenceEquals(_unconfirmedTerminatingHosts[i], host))
            {
                return;
            }
        }

        _unconfirmedTerminatingHosts.Add(host);
    }

    private async Task RemoveUnconfirmedTerminatingHostAsync(IPreviewHostInstance host)
    {
        await _hostGate.WaitAsync().ConfigureAwait(false);
        try
        {
            for (var i = _unconfirmedTerminatingHosts.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_unconfirmedTerminatingHosts[i], host))
                {
                    _unconfirmedTerminatingHosts.RemoveAt(i);
                }
            }
        }
        finally
        {
            _hostGate.Release();
        }
    }

    private async Task<(bool HadTracked, bool AllConfirmed, int LastHostPid)> ConfirmUnconfirmedTerminatingHostsAsync(
        TimeSpan hostExitTimeout,
        CancellationToken cancellationToken)
    {
        IPreviewHostInstance[] snapshot;
        await _hostGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_unconfirmedTerminatingHosts.Count == 0)
            {
                return (false, true, 0);
            }

            snapshot = _unconfirmedTerminatingHosts.ToArray();
        }
        finally
        {
            _hostGate.Release();
        }

        var allConfirmed = true;
        var lastConfirmedPid = 0;
        var lastFailedPid = 0;
        foreach (var trackedHost in snapshot)
        {
            var exited = await trackedHost.DisposeAndWaitExitAsync(hostExitTimeout, cancellationToken).ConfigureAwait(false);
            if (exited)
            {
                lastConfirmedPid = trackedHost.HostProcessId;
                await RemoveUnconfirmedTerminatingHostAsync(trackedHost).ConfigureAwait(false);
            }
            else
            {
                allConfirmed = false;
                lastFailedPid = trackedHost.HostProcessId;
                PreviewDiagnostics.Error(
                    "PreviewHost",
                    $"[Coordinator] Previously unconfirmed host still has not exited hostPid={trackedHost.HostProcessId}");
            }
        }

        return (true, allConfirmed, allConfirmed ? lastConfirmedPid : lastFailedPid);
    }

    public async Task<PreviewHostLoadOutcome> ExecuteLoadAsync(
        PreviewHostLoadRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var totalSw = Stopwatch.StartNew();
        AdvanceOperationSequenceAndCancelPendingUnloads("superseded-by-new-load");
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

            // 2. Ensure attached (enforce _attachTimeout and fail early on matching host/request ProcessError)
            bool isAttached;
            string? attachFailureReason = null;
            using (var pendingAttach = new PendingAttach(host, effectiveRequestId, cancellationToken))
            {
                SetActiveAttach(pendingAttach);
                try
                {
                    var attachTask = host.EnsureAttachedAsync(effectiveRequestId, _attachTimeout, pendingAttach.AttachCancellationToken);
                    try
                    {
                        var firstCompleted = await Task.WhenAny(attachTask, pendingAttach.ErrorTask)
                            .WaitAsync(_attachTimeout, cancellationToken)
                            .ConfigureAwait(false);
                        if (ReferenceEquals(firstCompleted, pendingAttach.ErrorTask))
                        {
                            ObserveFaultedTask(attachTask);
                            isAttached = false;
                            attachFailureReason = await pendingAttach.ErrorTask.ConfigureAwait(false);
                        }
                        else
                        {
                            try
                            {
                                isAttached = await attachTask.ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (pendingAttach.IsFailed)
                            {
                                isAttached = false;
                                attachFailureReason = await pendingAttach.ErrorTask.ConfigureAwait(false);
                            }

                            if (!isAttached && pendingAttach.IsFailed)
                            {
                                attachFailureReason = await pendingAttach.ErrorTask.ConfigureAwait(false);
                            }
                        }
                    }
                    catch (TimeoutException)
                    {
                        ObserveFaultedTask(attachTask);
                        isAttached = false;
                        attachFailureReason = "attach-timeout";
                    }
                }
                catch (OperationCanceledException)
                {
                    return BuildCancelledOutcome(request, effectiveRequestId, attempt, recoveryCount, totalSw.ElapsedMilliseconds, lastHostPid, pendingAttach.CancelReason ?? "cancelled-during-attach");
                }
                finally
                {
                    ClearActiveAttach(pendingAttach);
                }

                if (pendingAttach.IsCancelled)
                {
                    return BuildCancelledOutcome(request, effectiveRequestId, attempt, recoveryCount, totalSw.ElapsedMilliseconds, lastHostPid, pendingAttach.CancelReason ?? "cancelled-during-attach");
                }
            }

            if (_disposed || cancellationToken.IsCancellationRequested || !request.IsStillValid())
            {
                return BuildCancelledOutcome(request, effectiveRequestId, attempt, recoveryCount, totalSw.ElapsedMilliseconds, lastHostPid, "cancelled-after-attach");
            }

            if (!isAttached)
            {
                lastReason = attachFailureReason ?? (host.IsConnected ? "attach-timeout" : "host-disconnected-during-attach");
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
        CancelPendingUnloads("coordinator-dispose");
        CancelActiveAttempt("coordinator-dispose");

        IPreviewHostInstance? hostToDispose = null;
        IPreviewHostInstance[] unconfirmedHosts;
        await _hostGate.WaitAsync().ConfigureAwait(false);
        try
        {
            hostToDispose = DetachCurrentHostLocked("coordinator-dispose");
            unconfirmedHosts = _unconfirmedTerminatingHosts.ToArray();
            _unconfirmedTerminatingHosts.Clear();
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

        foreach (var unconfirmed in unconfirmedHosts)
        {
            try
            {
                await unconfirmed.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PreviewDiagnostics.Error("PreviewHost", $"[Coordinator] DisposeAsync unconfirmed host exception: {ex.Message}");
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
                TrackUnconfirmedTerminatingHostLocked(staleHost);
                // Dispose stale host without blocking start of replacement host.
                _ = DisposeAndUntrackHostAsync(staleHost, "replace-unhealthy-host");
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
                TrackUnconfirmedTerminatingHostLocked(newHost);
                _ = DisposeAndUntrackHostAsync(newHost, "cancelled-immediately-after-start");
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
                if (hostToDispose is not null)
                {
                    TrackUnconfirmedTerminatingHostLocked(hostToDispose);
                }
            }
        }
        finally
        {
            _hostGate.Release();
        }

        if (hostToDispose is not null)
        {
            await DisposeAndUntrackHostAsync(hostToDispose, reason).ConfigureAwait(false);
        }
    }

    private async Task DisposeAndUntrackHostAsync(IPreviewHostInstance host, string reason)
    {
        try
        {
            PreviewDiagnostics.Info("PreviewHost", $"[Coordinator] Disposing host hostPid={host.HostProcessId} reason=\"{reason}\"");
            var exited = await host.DisposeAndWaitExitAsync(DefaultHostExitTimeout).ConfigureAwait(false);
            if (exited)
            {
                await RemoveUnconfirmedTerminatingHostAsync(host).ConfigureAwait(false);
            }
            else
            {
                PreviewDiagnostics.Error("PreviewHost", $"[Coordinator] Host exit not confirmed during dispose hostPid={host.HostProcessId} reason=\"{reason}\"");
            }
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
        Action<PreviewUnloadedEvent> onUnloaded = evt => HandleHostPreviewUnloaded(host, evt);
        Action<ProcessErrorEvent> onProcessError = evt => HandleHostProcessError(host, evt);
        Action<string> onDisconnected = reason => HandleHostDisconnected(host, reason);

        host.PreviewLoaded += onLoaded;
        host.PreviewFailed += onFailed;
        host.PreviewUnloaded += onUnloaded;
        host.ProcessError += onProcessError;
        host.Disconnected += onDisconnected;

        _currentSubscription = new HostEventSubscription(host, onLoaded, onFailed, onUnloaded, onProcessError, onDisconnected);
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

    private void SetActiveAttach(PendingAttach pending)
    {
        PendingAttach? previous;
        lock (_attemptLock)
        {
            previous = _activeAttach;
            _activeAttach = pending;
        }

        previous?.TryCancel("replaced-by-newer-attach");
    }

    private void ClearActiveAttach(PendingAttach pending)
    {
        lock (_attemptLock)
        {
            if (ReferenceEquals(_activeAttach, pending))
            {
                _activeAttach = null;
            }
        }
    }

    private void HandleHostProcessError(IPreviewHostInstance senderHost, ProcessErrorEvent evt)
    {
        if (string.IsNullOrEmpty(evt.RequestId))
        {
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"[Coordinator] ProcessError without requestId ignored senderHostPid={senderHost.HostProcessId} msg=\"{evt.ErrorMessage}\"");
            return;
        }

        PendingAttach? activeAttach;
        lock (_attemptLock)
        {
            activeAttach = _activeAttach;
        }

        if (activeAttach is null
            || !ReferenceEquals(activeAttach.Host, senderHost)
            || !ReferenceEquals(Volatile.Read(ref _currentHost), senderHost)
            || !string.Equals(evt.RequestId, activeAttach.RequestId, StringComparison.Ordinal))
        {
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"[Coordinator] Unrelated ProcessError ignored req=\"{evt.RequestId}\" activeAttachReq=\"{activeAttach?.RequestId ?? "none"}\" senderHostPid={senderHost.HostProcessId} currentHostPid={Volatile.Read(ref _currentHost)?.HostProcessId ?? 0} msg=\"{evt.ErrorMessage}\"");
            return;
        }

        var reason = string.IsNullOrWhiteSpace(evt.ErrorMessage)
            ? "attach-process-error"
            : $"attach-process-error:{evt.ErrorMessage}";
        PreviewDiagnostics.Error(
            "PreviewHost",
            $"[Coordinator] Attach ProcessError matched req=\"{evt.RequestId}\" hostPid={senderHost.HostProcessId} msg=\"{evt.ErrorMessage}\"");
        activeAttach.TryFail(reason);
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

    private long GetCurrentOperationSequence()
    {
        lock (_unloadLock)
        {
            return _operationSequence;
        }
    }

    private void AdvanceOperationSequenceAndCancelPendingUnloads(string reason)
    {
        PendingUnload? active;
        lock (_unloadLock)
        {
            _operationSequence++;
            active = _activeUnload;
            _activeUnload = null;
        }

        active?.TryComplete(UnloadWaitResult.Superseded(reason));
    }

    private bool TryRegisterActiveUnload(PendingUnload pending, long expectedOpSeq)
    {
        PendingUnload? previous;
        lock (_unloadLock)
        {
            if (_disposed || _operationSequence != expectedOpSeq)
            {
                return false;
            }

            previous = _activeUnload;
            _activeUnload = pending;
        }

        previous?.TryComplete(UnloadWaitResult.Superseded("replaced-by-newer-unload"));
        return true;
    }

    private void ClearActiveUnload(PendingUnload pending)
    {
        lock (_unloadLock)
        {
            if (ReferenceEquals(_activeUnload, pending))
            {
                _activeUnload = null;
            }
        }
    }

    private void CancelPendingUnloads(string reason)
    {
        PendingUnload? active;
        lock (_unloadLock)
        {
            active = _activeUnload;
            _activeUnload = null;
        }

        active?.TryComplete(UnloadWaitResult.Superseded(reason));
    }

    private void HandleHostPreviewUnloaded(IPreviewHostInstance senderHost, PreviewUnloadedEvent evt)
    {
        PendingUnload? active;
        lock (_unloadLock)
        {
            active = _activeUnload;
        }

        if (active is null
            || !ReferenceEquals(active.Host, senderHost)
            || !string.Equals(evt.RequestId, active.RequestId, StringComparison.Ordinal))
        {
            PreviewDiagnostics.Info(
                "PreviewHost",
                $"[Coordinator] Stale PreviewUnloaded ignored req=\"{evt.RequestId}\" activeUnloadReq=\"{active?.RequestId ?? "none"}\" senderHostPid={senderHost.HostProcessId}");
            return;
        }

        if (!evt.Success)
        {
            var reason = string.IsNullOrWhiteSpace(evt.ErrorMessage)
                ? "preview-unload-handler-failed"
                : $"preview-unload-handler-failed:{evt.ErrorMessage}";
            PreviewDiagnostics.Error(
                "PreviewHost",
                $"[Coordinator] PreviewUnloaded reported failure req=\"{evt.RequestId}\" hostPid={senderHost.HostProcessId} msg=\"{evt.ErrorMessage}\"");
            active.TryComplete(UnloadWaitResult.UnloadFailed(reason));
            return;
        }

        active.TryComplete(UnloadWaitResult.AckReceived);
    }

    private void HandleHostDisconnected(IPreviewHostInstance senderHost, string reason)
    {
        PendingUnload? activeUnload;
        lock (_unloadLock)
        {
            activeUnload = _activeUnload;
        }

        if (activeUnload is not null && ReferenceEquals(activeUnload.Host, senderHost))
        {
            activeUnload.TryComplete(UnloadWaitResult.HostDisconnected($"host-disconnected:{reason}"));
        }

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
        private readonly Action<PreviewUnloadedEvent> _onUnloaded;
        private readonly Action<ProcessErrorEvent> _onProcessError;
        private readonly Action<string> _onDisconnected;

        public HostEventSubscription(
            IPreviewHostInstance host,
            Action<PreviewLoadedEvent> onLoaded,
            Action<PreviewFailedEvent> onFailed,
            Action<PreviewUnloadedEvent> onUnloaded,
            Action<ProcessErrorEvent> onProcessError,
            Action<string> onDisconnected)
        {
            Host = host;
            _onLoaded = onLoaded;
            _onFailed = onFailed;
            _onUnloaded = onUnloaded;
            _onProcessError = onProcessError;
            _onDisconnected = onDisconnected;
        }

        public void Detach()
        {
            Host.PreviewLoaded -= _onLoaded;
            Host.PreviewFailed -= _onFailed;
            Host.PreviewUnloaded -= _onUnloaded;
            Host.ProcessError -= _onProcessError;
            Host.Disconnected -= _onDisconnected;
        }
    }

    private sealed class PendingAttach : IDisposable
    {
        private readonly TaskCompletionSource<string> _errorTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _attachCts;
        private readonly object _ctsLock = new();
        private int _state; // 0 = active, 1 = failed, 2 = cancelled
        private bool _disposed;

        public PendingAttach(IPreviewHostInstance host, string requestId, CancellationToken callerToken)
        {
            Host = host;
            RequestId = requestId;
            _attachCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        }

        public IPreviewHostInstance Host { get; }
        public string RequestId { get; }
        public Task<string> ErrorTask => _errorTcs.Task;
        public CancellationToken AttachCancellationToken => _attachCts.Token;
        public bool IsFailed => Volatile.Read(ref _state) == 1;
        public bool IsCancelled => Volatile.Read(ref _state) == 2;
        public string? CancelReason { get; private set; }

        public bool TryFail(string reason)
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                return false;
            }

            try
            {
                CancelToken();
            }
            finally
            {
                _errorTcs.TrySetResult(reason);
            }

            return true;
        }

        public bool TryCancel(string reason)
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) != 0)
            {
                return false;
            }

            CancelReason = reason;
            try
            {
                CancelToken();
            }
            finally
            {
                _errorTcs.TrySetCanceled();
            }

            return true;
        }

        private void CancelToken()
        {
            lock (_ctsLock)
            {
                if (_disposed)
                {
                    return;
                }

                try { _attachCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            lock (_ctsLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _attachCts.Dispose();
            }
        }
    }

    private enum UnloadWaitResultKind
    {
        AckReceived,
        AckTimeout,
        UnloadFailed,
        HostDisconnected,
        Superseded
    }

    private sealed record UnloadWaitResult(UnloadWaitResultKind Kind, string Reason)
    {
        public static readonly UnloadWaitResult AckReceived = new(UnloadWaitResultKind.AckReceived, "preview-unloaded-ack");
        public static readonly UnloadWaitResult AckTimeout = new(UnloadWaitResultKind.AckTimeout, "unload-ack-timeout");
        public static UnloadWaitResult UnloadFailed(string reason) => new(UnloadWaitResultKind.UnloadFailed, reason);
        public static UnloadWaitResult HostDisconnected(string reason) => new(UnloadWaitResultKind.HostDisconnected, reason);
        public static UnloadWaitResult Superseded(string reason) => new(UnloadWaitResultKind.Superseded, reason);
    }

    private sealed class PendingUnload : IDisposable
    {
        private readonly TaskCompletionSource<UnloadWaitResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _sendCts;
        private readonly object _ctsLock = new();
        private int _completed;
        private bool _disposed;

        public PendingUnload(IPreviewHostInstance host, string requestId, long operationSequence, CancellationToken callerToken)
        {
            Host = host;
            RequestId = requestId;
            OperationSequence = operationSequence;
            _sendCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        }

        public IPreviewHostInstance Host { get; }
        public string RequestId { get; }
        public long OperationSequence { get; }
        public Task<UnloadWaitResult> Task => _tcs.Task;
        public CancellationToken SendCancellationToken => _sendCts.Token;

        public bool TryComplete(UnloadWaitResult result)
        {
            if (Interlocked.CompareExchange(ref _completed, 1, 0) != 0)
            {
                return false;
            }

            try
            {
                if (result.Kind is UnloadWaitResultKind.Superseded or UnloadWaitResultKind.HostDisconnected)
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
            lock (_ctsLock)
            {
                if (_disposed)
                {
                    return;
                }

                try { _sendCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            lock (_ctsLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _sendCts.Dispose();
            }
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
