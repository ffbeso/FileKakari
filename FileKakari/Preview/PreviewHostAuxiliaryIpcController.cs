using System;
using System.Threading;
using System.Threading.Tasks;

namespace FileKakari.Preview;

public readonly record struct PreviewHostResizeTarget(
    int WidthPx,
    int HeightPx,
    double DpiX,
    double DpiY,
    bool IsValid);

public interface IPreviewHostAuxiliarySender
{
    bool IsConnected { get; }
    int HostProcessId { get; }
    Task<PreviewHostSendStatus> SendAuxiliaryMessageAsync<T>(
        T message,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) where T : IpcMessageBase;
}

internal sealed class ProcessManagerAuxiliarySender : IPreviewHostAuxiliarySender
{
    private readonly PreviewHostProcessManager _processManager;

    public ProcessManagerAuxiliarySender(PreviewHostProcessManager processManager)
    {
        _processManager = processManager ?? throw new ArgumentNullException(nameof(processManager));
    }

    public bool IsConnected => _processManager.IsConnected;
    public int HostProcessId => _processManager.HostProcessId;

    public Task<PreviewHostSendStatus> SendAuxiliaryMessageAsync<T>(
        T message,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) where T : IpcMessageBase
    {
        return _processManager.SendAuxiliaryMessageAsync(message, timeout, cancellationToken);
    }
}

/// <summary>
/// Manages coalesced Resize and Show/Hide auxiliary IPC commands for a single PreviewHostControl lifetime.
/// Guarantees bounded send timeout, updates last-sent resize state only on confirmed send,
/// prevents stale completions from overwriting newer state or a reset/swapped host, and avoids infinite retries.
/// </summary>
public sealed class PreviewHostAuxiliaryIpcController : IDisposable
{
    public static readonly TimeSpan DefaultResizeCoalesceDelay = TimeSpan.FromMilliseconds(16);

    private readonly IPreviewHostAuxiliarySender _sender;
    private readonly Func<bool> _canSendResize;
    private readonly Func<PreviewHostResizeTarget> _readResizeTarget;
    private readonly Action<bool, string?, int, PreviewHostResizeTarget, int, int>? _onBeforeResizeSend;
    private readonly TimeSpan _sendTimeout;
    private readonly TimeSpan _resizeCoalesceDelay;
    private readonly object _gate = new();

    private bool _disposed;
    private long _stateEpoch;

    // Resize state
    private int _lastSentWidthPx = -1;
    private int _lastSentHeightPx = -1;
    private double _lastSentDpiX;
    private double _lastSentDpiY;
    private long _resizeSequence;
    private long _lastAppliedResizeSequence;
    private bool _resizePending;
    private bool _resizeCorrection;
    private string? _resizeRequestId;
    private int _resizeGeneration;
    private bool _resizePumpRunning;
    private Task? _resizePump;
    private CancellationTokenSource? _activeResizeSendCts;

    // Visibility (Show / Hide) state
    private bool _visibilityPending;
    private bool _desiredVisible;
    private long _visibilitySequence;
    private bool _visibilityPumpRunning;
    private Task? _visibilityPump;
    private CancellationTokenSource? _activeVisibilitySendCts;

    public PreviewHostAuxiliaryIpcController(
        IPreviewHostAuxiliarySender sender,
        Func<bool> canSendResize,
        Func<PreviewHostResizeTarget> readResizeTarget,
        Action<bool, string?, int, PreviewHostResizeTarget, int, int>? onBeforeResizeSend = null,
        TimeSpan? sendTimeout = null,
        TimeSpan? resizeCoalesceDelay = null)
    {
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _canSendResize = canSendResize ?? throw new ArgumentNullException(nameof(canSendResize));
        _readResizeTarget = readResizeTarget ?? throw new ArgumentNullException(nameof(readResizeTarget));
        _onBeforeResizeSend = onBeforeResizeSend;
        _sendTimeout = sendTimeout ?? PreviewHostProcessManager.DefaultAuxiliarySendTimeout;
        _resizeCoalesceDelay = resizeCoalesceDelay ?? DefaultResizeCoalesceDelay;
    }

    public int LastSentWidthPx { get { lock (_gate) return _lastSentWidthPx; } }
    public int LastSentHeightPx { get { lock (_gate) return _lastSentHeightPx; } }
    public double LastSentDpiX { get { lock (_gate) return _lastSentDpiX; } }
    public double LastSentDpiY { get { lock (_gate) return _lastSentDpiY; } }

    public Task RequestVisibilityAsync(bool isVisible)
    {
        lock (_gate)
        {
            if (_disposed || !_sender.IsConnected)
            {
                return Task.CompletedTask;
            }

            _desiredVisible = isVisible;
            _visibilityPending = true;
            _visibilitySequence++;

            // Coalesce onto the single visibility pump without cancelling an in-flight write
            // (cancelling a healthy write would unnecessarily disconnect the host).
            if (!_visibilityPumpRunning)
            {
                _visibilityPumpRunning = true;
                _visibilityPump = FlushVisibilityAsync();
            }

            return _visibilityPump!;
        }
    }

    public Task<PreviewHostSendStatus> SendImmediateHideOnDestroyAsync()
    {
        if (!_sender.IsConnected)
        {
            return Task.FromResult(PreviewHostSendStatus.Disconnected);
        }

        return _sender.SendAuxiliaryMessageAsync(
            new HideCommand { PaneId = "active-pane" },
            _sendTimeout);
    }

    public Task RequestResizeAsync(bool isCorrection = false, string? requestId = null, int generation = 0)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            _resizePending = true;
            _resizeCorrection |= isCorrection;
            if (isCorrection)
            {
                _resizeRequestId = requestId;
                _resizeGeneration = generation;
            }
            _resizeSequence++;

            if (!_resizePumpRunning)
            {
                _resizePumpRunning = true;
                _resizePump = FlushResizeAsync();
            }

            return _resizePump!;
        }
    }

    public void Reset(string reason)
    {
        lock (_gate)
        {
            // Advance epoch so any in-flight completion cannot overwrite reset state,
            // without interrupting a healthy write.
            _stateEpoch++;
            _lastSentWidthPx = -1;
            _lastSentHeightPx = -1;
            _lastSentDpiX = 0;
            _lastSentDpiY = 0;
            _lastAppliedResizeSequence = _resizeSequence;
            _resizePending = false;
            _resizeCorrection = false;
            _visibilityPending = false;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? resizeCts;
        CancellationTokenSource? visibilityCts;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stateEpoch++;
            _resizePending = false;
            _resizeCorrection = false;
            _visibilityPending = false;
            resizeCts = _activeResizeSendCts;
            _activeResizeSendCts = null;
            visibilityCts = _activeVisibilitySendCts;
            _activeVisibilitySendCts = null;
        }

        SafeCancel(resizeCts);
        SafeCancel(visibilityCts);
    }

    private async Task FlushVisibilityAsync()
    {
        try
        {
            while (true)
            {
                bool visibleToSend;
                long epochSnapshot;
                long sequenceSnapshot;
                CancellationTokenSource sendCts;

                lock (_gate)
                {
                    if (_disposed || !_visibilityPending || !_sender.IsConnected)
                    {
                        _visibilityPending = false;
                        _visibilityPumpRunning = false;
                        return;
                    }

                    visibleToSend = _desiredVisible;
                    epochSnapshot = _stateEpoch;
                    sequenceSnapshot = _visibilitySequence;
                    _visibilityPending = false;
                    sendCts = new CancellationTokenSource();
                    _activeVisibilitySendCts = sendCts;
                }

                PreviewHostSendStatus status;
                try
                {
                    IpcMessageBase command = visibleToSend
                        ? new ShowCommand { PaneId = "active-pane" }
                        : new HideCommand { PaneId = "active-pane" };
                    status = await _sender.SendAuxiliaryMessageAsync(command, _sendTimeout, sendCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    PreviewDiagnostics.Error("PreviewHostControl", $"Visibility IPC failed visible={visibleToSend}: {ex.Message}");
                    status = PreviewHostSendStatus.TransportError;
                }
                finally
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_activeVisibilitySendCts, sendCts))
                        {
                            _activeVisibilitySendCts = null;
                        }
                    }
                    sendCts.Dispose();
                }

                lock (_gate)
                {
                    if (_disposed)
                    {
                        _visibilityPending = false;
                        _visibilityPumpRunning = false;
                        return;
                    }

                    if (epochSnapshot != _stateEpoch)
                    {
                        // Ignore the stale epoch's completion status, but continue flushing if a newer
                        // epoch registered a pending visibility request after Reset().
                        if (_visibilityPending && _sender.IsConnected)
                        {
                            continue;
                        }

                        _visibilityPending = false;
                        _visibilityPumpRunning = false;
                        return;
                    }

                    if (status is PreviewHostSendStatus.Disposed or PreviewHostSendStatus.Disconnected or PreviewHostSendStatus.TransportError or PreviewHostSendStatus.TimedOutDuringWrite)
                    {
                        _visibilityPending = false;
                        _visibilityPumpRunning = false;
                        return;
                    }

                    // Never loop infinitely on failure; only continue if a newer visibility toggle arrived.
                    if (!_visibilityPending || _visibilitySequence == sequenceSnapshot)
                    {
                        _visibilityPumpRunning = false;
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewHostControl", $"Visibility pump unexpected error: {ex.Message}");
            lock (_gate)
            {
                _visibilityPending = false;
                _visibilityPumpRunning = false;
            }
        }
    }

    private async Task FlushResizeAsync()
    {
        try
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_disposed || !_resizePending)
                    {
                        _resizePumpRunning = false;
                        return;
                    }
                }

                // Coalesce burst resize notifications onto the latest layout bounds.
                if (_resizeCoalesceDelay > TimeSpan.Zero)
                {
                    await Task.Delay(_resizeCoalesceDelay);
                }

                bool isCorrection;
                string? requestId;
                int generation;
                long epochSnapshot;
                long sequenceSnapshot;

                lock (_gate)
                {
                    if (_disposed || !_resizePending)
                    {
                        _resizePumpRunning = false;
                        return;
                    }

                    isCorrection = _resizeCorrection;
                    requestId = _resizeRequestId;
                    generation = _resizeGeneration;
                    epochSnapshot = _stateEpoch;
                    sequenceSnapshot = _resizeSequence;
                    _resizePending = false;
                    _resizeCorrection = false;
                }

                var (status, staleEpoch) = await SendCurrentResizeAsync(isCorrection, requestId, generation, epochSnapshot, sequenceSnapshot);
                lock (_gate)
                {
                    if (_disposed)
                    {
                        _resizePending = false;
                        _resizeCorrection = false;
                        _resizePumpRunning = false;
                        return;
                    }

                    if (staleEpoch || epochSnapshot != _stateEpoch)
                    {
                        // Ignore stale-epoch outcome without clearing newer-epoch pending resize requests.
                        if (_resizePending)
                        {
                            continue;
                        }

                        _resizePumpRunning = false;
                        return;
                    }

                    if (status is PreviewHostSendStatus.Disposed or PreviewHostSendStatus.Disconnected or PreviewHostSendStatus.TransportError or PreviewHostSendStatus.TimedOutDuringWrite)
                    {
                        // Stop flushing on dead host; do not retry infinitely.
                        _resizePending = false;
                        _resizeCorrection = false;
                        _resizePumpRunning = false;
                        return;
                    }

                    if (!_resizePending)
                    {
                        _resizePumpRunning = false;
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewHostControl", $"Resize pump unexpected error: {ex.Message}");
            lock (_gate)
            {
                _resizePending = false;
                _resizeCorrection = false;
                _resizePumpRunning = false;
            }
        }
    }

    private async Task<(PreviewHostSendStatus Status, bool StaleEpoch)> SendCurrentResizeAsync(
        bool isCorrection,
        string? requestId,
        int generation,
        long epochSnapshot,
        long sequenceSnapshot)
    {
        if (!_sender.IsConnected || !_canSendResize())
        {
            return (PreviewHostSendStatus.Disconnected, false);
        }

        var target = _readResizeTarget();
        if (!target.IsValid)
        {
            return (PreviewHostSendStatus.CanceledBeforeLock, false);
        }

        int prevWidth;
        int prevHeight;
        CancellationTokenSource sendCts;
        lock (_gate)
        {
            if (_disposed)
            {
                return (PreviewHostSendStatus.Disposed, false);
            }

            if (epochSnapshot != _stateEpoch)
            {
                return (PreviewHostSendStatus.CanceledBeforeLock, true);
            }

            if (!isCorrection
                && target.WidthPx == _lastSentWidthPx
                && target.HeightPx == _lastSentHeightPx
                && target.DpiX == _lastSentDpiX
                && target.DpiY == _lastSentDpiY)
            {
                return (PreviewHostSendStatus.Sent, false);
            }

            prevWidth = _lastSentWidthPx;
            prevHeight = _lastSentHeightPx;
            sendCts = new CancellationTokenSource();
            _activeResizeSendCts = sendCts;
        }

        _onBeforeResizeSend?.Invoke(isCorrection, requestId, generation, target, prevWidth, prevHeight);

        PreviewHostSendStatus status;
        var threwException = false;
        try
        {
            status = await _sender.SendAuxiliaryMessageAsync(
                new ResizeCommand
                {
                    PaneId = "active-pane",
                    WidthPx = target.WidthPx,
                    HeightPx = target.HeightPx,
                    DpiX = target.DpiX,
                    DpiY = target.DpiY
                },
                _sendTimeout,
                sendCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            threwException = true;
            PreviewDiagnostics.Error("PreviewHostControl", $"Resize IPC failed target={target.WidthPx}x{target.HeightPx}: {ex.Message}");
            status = PreviewHostSendStatus.TransportError;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeResizeSendCts, sendCts))
                {
                    _activeResizeSendCts = null;
                }
            }
            sendCts.Dispose();
        }

        bool isStaleEpoch;
        lock (_gate)
        {
            isStaleEpoch = epochSnapshot != _stateEpoch;
            if (status == PreviewHostSendStatus.Sent
                && !_disposed
                && !isStaleEpoch
                && sequenceSnapshot >= _lastAppliedResizeSequence)
            {
                _lastSentWidthPx = target.WidthPx;
                _lastSentHeightPx = target.HeightPx;
                _lastSentDpiX = target.DpiX;
                _lastSentDpiY = target.DpiY;
                _lastAppliedResizeSequence = sequenceSnapshot;
            }
        }

        if (!threwException && status != PreviewHostSendStatus.Sent && !isStaleEpoch)
        {
            PreviewDiagnostics.Error(
                "PreviewHostControl",
                $"Resize send did not succeed status={status} target={target.WidthPx}x{target.HeightPx} HostPID={_sender.HostProcessId}");
        }

        return (status, isStaleEpoch);
    }

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
