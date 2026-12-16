using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace FileKakari.Preview;

public sealed class PreviewHostControl : HwndHost
{
    private readonly PreviewHostProcessManager _processManager;
    private readonly PreviewHostAuxiliaryIpcController _auxiliaryIpc;
    private readonly bool _ownsProcessManager;
    private readonly object _attachLock = new();
    private static long _attachRequestSequence;
    private IntPtr _containerHwnd = IntPtr.Zero;
    private long _currentChildHwndValue;
    private TaskCompletionSource<bool>? _attachTcs;
    private string? _activeAttachRequestId;
    private bool _attachCommandSentForCurrentHwnd;

    public PreviewHostProcessManager ProcessManager => _processManager;
    public bool IsAttached { get; private set; }


    public PreviewHostControl(PreviewHostProcessManager processManager, bool ownsProcessManager = false)
    {
        _processManager = processManager ?? throw new ArgumentNullException(nameof(processManager));
        _ownsProcessManager = ownsProcessManager;
        _auxiliaryIpc = new PreviewHostAuxiliaryIpcController(
            new ProcessManagerAuxiliarySender(_processManager),
            canSendResize: () => !_isDisposed && IsAttached && _currentChildHwndValue != 0,
            readResizeTarget: ReadCurrentResizeTarget,
            onBeforeResizeSend: LogBeforeResizeSend);
        _processManager.OnAttached += ProcessManager_OnAttached;
        _processManager.OnProcessError += ProcessManager_OnProcessError;
        _processManager.OnExited += ProcessManager_OnExited;
        _processManager.OnDisconnected += ProcessManager_OnDisconnected;
        IsVisibleChanged += PreviewHostControl_IsVisibleChanged;
    }

    private void PreviewHostControl_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_isDisposed || !_processManager.IsConnected)
        {
            return;
        }

        if ((bool)e.NewValue)
        {
            _ = _auxiliaryIpc.RequestVisibilityAsync(isVisible: true);
            _ = RequestResizeAsync(isCorrection: true);
        }
        else
        {
            _ = _auxiliaryIpc.RequestVisibilityAsync(isVisible: false);
        }
    }

    private void ProcessManager_OnAttached(AttachedEvent evt)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => ProcessManager_OnAttached(evt));
            return;
        }
        if (_isDisposed) return;

        TaskCompletionSource<bool>? tcsToComplete = null;
        lock (_attachLock)
        {
            if (evt.ParentHwnd == _currentChildHwndValue && evt.ChildHwnd != 0)
            {
                IsAttached = true;
                _activeAttachRequestId = null;
                tcsToComplete = _attachTcs;
            }
        }

        if (tcsToComplete is not null || (IsAttached && evt.ParentHwnd == _currentChildHwndValue && evt.ChildHwnd != 0))
        {
            PreviewDiagnostics.Info("PreviewHostControl", $"AttachedEvent accepted. parentHwnd=0x{evt.ParentHwnd:X} childHwnd=0x{evt.ChildHwnd:X} HostPID={_processManager.HostProcessId}");
            tcsToComplete?.TrySetResult(true);
            _ = RequestResizeAsync(isCorrection: true);
        }
        else
        {
            PreviewDiagnostics.Info("PreviewHostControl", $"AttachedEvent rejected (mismatch). evt.ParentHwnd=0x{evt.ParentHwnd:X} current=0x{_currentChildHwndValue:X}");
        }
        InvalidateMeasure();
    }

    private void ProcessManager_OnProcessError(ProcessErrorEvent evt)
    {
        if (_isDisposed || string.IsNullOrEmpty(evt.RequestId))
        {
            return;
        }

        bool matchesActiveAttach;
        lock (_attachLock)
        {
            matchesActiveAttach = !IsAttached
                && _attachTcs is not null
                && !_attachTcs.Task.IsCompleted
                && string.Equals(evt.RequestId, _activeAttachRequestId, StringComparison.Ordinal);
        }

        if (!matchesActiveAttach)
        {
            return;
        }

        PreviewDiagnostics.Error(
            "PreviewHostControl",
            $"[req=\"{evt.RequestId}\"] Attach failed early via ProcessError: {evt.ErrorMessage} HostPID={_processManager.HostProcessId}");
        ResetIsAttached($"attach-process-error:{evt.ErrorMessage}");
    }

    private void ProcessManager_OnExited()
    {
        ResetIsAttached("ProcessManager_OnExited");
    }

    private void ProcessManager_OnDisconnected(string reason)
    {
        ResetIsAttached($"ProcessManager_OnDisconnected:{reason}");
    }

    public void ResetIsAttached(string reason)
    {
        TaskCompletionSource<bool>? previousTcs;
        bool shouldLog;
        bool previousIsAttached;
        long currentHwnd;
        lock (_attachLock)
        {
            shouldLog = IsAttached || _currentChildHwndValue != 0 || _attachTcs is not null;
            previousIsAttached = IsAttached;
            currentHwnd = _currentChildHwndValue;
            IsAttached = false;
            _attachCommandSentForCurrentHwnd = false;
            _activeAttachRequestId = null;
            previousTcs = _attachTcs;
            _attachTcs = null;
        }

        _auxiliaryIpc.Reset(reason);

        if (shouldLog)
        {
            PreviewDiagnostics.Info("PreviewHostControl", $"IsAttached reset reason=\"{reason}\" previousIsAttached={previousIsAttached} currentHwnd=0x{currentHwnd:X} HostPID={_processManager.HostProcessId}");
        }

        if (previousTcs is not null && !previousTcs.Task.IsCompleted)
        {
            previousTcs.TrySetResult(false);
        }
    }

    public async Task<bool> EnsureAttachedAsync(string requestId, TimeSpan timeout, System.Threading.CancellationToken cancellationToken)
    {
        if (_isDisposed || !_processManager.IsConnected)
        {
            PreviewDiagnostics.Error("PreviewHostControl", $"[req=\"{requestId}\"] EnsureAttached aborted: disposed={_isDisposed} isConnected={_processManager.IsConnected} HostPID={_processManager.HostProcessId}");
            return false;
        }

        var attachSw = System.Diagnostics.Stopwatch.StartNew();
        TaskCompletionSource<bool> tcs;
        bool shouldSendAttachCommand;
        long currentHwnd;
        lock (_attachLock)
        {
            if (IsAttached && _currentChildHwndValue != 0)
            {
                PreviewDiagnostics.Info("PreviewHostControl", $"[req=\"{requestId}\"] existing attach reused. hwnd=0x{_currentChildHwndValue:X} IsAttached={IsAttached} HostPID={_processManager.HostProcessId} IsConnected={_processManager.IsConnected}");
                return true;
            }

            if (_attachTcs is null || _attachTcs.Task.IsCompleted)
            {
                _attachTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _attachCommandSentForCurrentHwnd = false;
            }

            tcs = _attachTcs;
            currentHwnd = _currentChildHwndValue;
            shouldSendAttachCommand = currentHwnd != 0 && !_attachCommandSentForCurrentHwnd;
            if (shouldSendAttachCommand)
            {
                _attachCommandSentForCurrentHwnd = true;
                _activeAttachRequestId = requestId;
            }
        }

        PreviewDiagnostics.Info("PreviewHostControl", $"[req=\"{requestId}\"] EnsureAttached start. IsAttached={IsAttached} currentHwnd=0x{currentHwnd:X} shouldSend={shouldSendAttachCommand} HostPID={_processManager.HostProcessId} IsConnected={_processManager.IsConnected}");

        if (shouldSendAttachCommand)
        {
            double scaleX = 1.0;
            double scaleY = 1.0;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget is not null)
            {
                scaleX = source.CompositionTarget.TransformToDevice.M11;
                scaleY = source.CompositionTarget.TransformToDevice.M22;
            }

            var pixelWidth = Math.Max(1, (int)Math.Ceiling(ActualWidth * scaleX));
            var pixelHeight = Math.Max(1, (int)Math.Ceiling(ActualHeight * scaleY));

            PreviewDiagnostics.Info("PreviewHostControl", $"[req=\"{requestId}\"] explicit attach sent. hwnd=0x{currentHwnd:X} size={pixelWidth}x{pixelHeight} HostPID={_processManager.HostProcessId}");
            using var sendCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sendCts.CancelAfter(timeout);

            bool sent;
            try
            {
                sent = await _processManager.SendMessageAsync(new AttachCommand
                {
                    RequestId = requestId,
                    ParentHwnd = currentHwnd,
                    PaneId = "active-pane",
                    WidthPx = pixelWidth,
                    HeightPx = pixelHeight,
                    DpiX = scaleX,
                    DpiY = scaleY
                }, sendCts.Token).WaitAsync(sendCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                PreviewDiagnostics.Error("PreviewHostControl", $"[req=\"{requestId}\"] AttachCommand send timed out after {timeout.TotalMilliseconds:F0}ms. HostPID={_processManager.HostProcessId}");
                ResetIsAttached("attach-send-timeout");
                return false;
            }

            if (!sent)
            {
                PreviewDiagnostics.Error("PreviewHostControl", $"[req=\"{requestId}\"] AttachCommand send failed. HostPID={_processManager.HostProcessId}");
                ResetIsAttached("attach-send-failed");
                return false;
            }
        }

        var remainingTimeout = timeout - attachSw.Elapsed;
        if (remainingTimeout <= TimeSpan.Zero)
        {
            PreviewDiagnostics.Error("PreviewHostControl", $"[req=\"{requestId}\"] Attach timeout exhausted before wait. HostPID={_processManager.HostProcessId}");
            return false;
        }

        return await WaitForAttachedAsync(tcs, requestId, remainingTimeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> WaitForAttachedAsync(
        TaskCompletionSource<bool> tcs,
        string requestId,
        TimeSpan timeout,
        System.Threading.CancellationToken cancellationToken)
    {
        if (IsAttached && _currentChildHwndValue != 0)
        {
            return true;
        }

        try
        {
            // Use WaitAsync so one caller's timeout/cancellation never cancels a shared attach TCS.
            var res = await tcs.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            if (res)
            {
                PreviewDiagnostics.Info("PreviewHostControl", $"[req=\"{requestId}\"] Attach completed successfully. HostPID={_processManager.HostProcessId}");
            }
            return res;
        }
        catch (TimeoutException)
        {
            PreviewDiagnostics.Error("PreviewHostControl", $"[req=\"{requestId}\"] Attach timeout after {timeout.TotalMilliseconds:F0}ms. HostPID={_processManager.HostProcessId}");
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _containerHwnd = hwndParent.Handle;

        double scaleX = 1.0;
        double scaleY = 1.0;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            scaleX = source.CompositionTarget.TransformToDevice.M11;
            scaleY = source.CompositionTarget.TransformToDevice.M22;
        }

        var pixelWidth = Math.Max(1, (int)Math.Ceiling(ActualWidth * scaleX));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(ActualHeight * scaleY));

        // Create a static win32 container child window
        var hwndChild = CreateWindowEx(
            0,
            "static",
            "",
            WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
            0,
            0,
            pixelWidth,
            pixelHeight,
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (hwndChild != IntPtr.Zero)
        {
            long childHwndValue;
            var initialAttachRequestId = $"initial-attach-{System.Threading.Interlocked.Increment(ref _attachRequestSequence)}";
            lock (_attachLock)
            {
                IsAttached = false;
                _currentChildHwndValue = hwndChild.ToInt64();
                childHwndValue = _currentChildHwndValue;
                if (_attachTcs is null || _attachTcs.Task.IsCompleted)
                {
                    _attachTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                _attachCommandSentForCurrentHwnd = true;
                _activeAttachRequestId = initialAttachRequestId;
            }

            PreviewDiagnostics.Info("PreviewHostControl", $"BuildWindowCore created container HWND=0x{childHwndValue:X} req=\"{initialAttachRequestId}\" HostPID={_processManager.HostProcessId}");
            // Send Attach IPC to PreviewHost with container HWND and Physical Pixels
            _ = SendInitialAttachAsync(initialAttachRequestId, childHwndValue, pixelWidth, pixelHeight, scaleX, scaleY);
        }

        return new HandleRef(this, hwndChild);
    }

    private async Task SendInitialAttachAsync(string requestId, long childHwndValue, int pixelWidth, int pixelHeight, double scaleX, double scaleY)
    {
        using var sendCts = new System.Threading.CancellationTokenSource(PreviewHostSessionCoordinator.DefaultAttachTimeout);
        var sent = await _processManager.SendMessageAsync(new AttachCommand
        {
            RequestId = requestId,
            ParentHwnd = childHwndValue,
            PaneId = "active-pane",
            WidthPx = pixelWidth,
            HeightPx = pixelHeight,
            DpiX = scaleX,
            DpiY = scaleY
        }, sendCts.Token).ConfigureAwait(false);

        if (!sent)
        {
            ResetIsAttached("initial-attach-send-failed");
        }
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        ResetIsAttached("DestroyWindowCore");
        lock (_attachLock)
        {
            _currentChildHwndValue = 0;
        }
        if (_processManager.IsConnected)
        {
            _ = _auxiliaryIpc.SendImmediateHideOnDestroyAsync();
        }
        if (hwnd.Handle != IntPtr.Zero)
        {
            DestroyWindow(hwnd.Handle);
        }
    }

    private bool _isDisposed;

    public int LastSentWidthPx => _auxiliaryIpc.LastSentWidthPx;
    public int LastSentHeightPx => _auxiliaryIpc.LastSentHeightPx;

    public RECT GetHostClientRect()
    {
        if (_currentChildHwndValue != 0)
        {
            GetClientRect(new IntPtr(_currentChildHwndValue), out var rect);
            return rect;
        }
        return default;
    }

    public Task RequestResizeAsync(bool isCorrection = false, string? requestId = null, int generation = 0)
    {
        if (_isDisposed) return Task.CompletedTask;
        return _auxiliaryIpc.RequestResizeAsync(isCorrection, requestId, generation);
    }

    private PreviewHostResizeTarget ReadCurrentResizeTarget()
    {
        if (_isDisposed || !IsAttached || _currentChildHwndValue == 0)
        {
            return default;
        }

        double scaleX = 1.0;
        double scaleY = 1.0;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            scaleX = source.CompositionTarget.TransformToDevice.M11;
            scaleY = source.CompositionTarget.TransformToDevice.M22;
        }

        var pixelWidth = Math.Max(0, (int)Math.Ceiling(ActualWidth * scaleX));
        var pixelHeight = Math.Max(0, (int)Math.Ceiling(ActualHeight * scaleY));

        var clientRect = GetHostClientRect();
        if (pixelWidth > 0 && pixelHeight > 0 && clientRect.Right > clientRect.Left && clientRect.Bottom > clientRect.Top)
        {
            pixelWidth = clientRect.Right - clientRect.Left;
            pixelHeight = clientRect.Bottom - clientRect.Top;
        }

        return new PreviewHostResizeTarget(pixelWidth, pixelHeight, scaleX, scaleY, IsValid: true);
    }

    private void LogBeforeResizeSend(
        bool isCorrection,
        string? requestId,
        int generation,
        PreviewHostResizeTarget target,
        int prevWidth,
        int prevHeight)
    {
        if (isCorrection)
        {
            if (PreviewDiagnostics.IsEnabled)
            {
                var clientRect = GetHostClientRect();
                PreviewDiagnostics.Info("PreviewHostControl", $"[req=\"{requestId}\" gen={generation}] Delayed layout correction executing. ActualSize={ActualWidth:F1}x{ActualHeight:F1} scale={target.DpiX:F2}x{target.DpiY:F2} DIP->px={target.WidthPx}x{target.HeightPx} GetClientRect=({clientRect.Left},{clientRect.Top},{clientRect.Right},{clientRect.Bottom}) w={clientRect.Right - clientRect.Left} h={clientRect.Bottom - clientRect.Top} prevSent={prevWidth}x{prevHeight} newSent={target.WidthPx}x{target.HeightPx}");
            }
        }
        else if (PreviewDiagnostics.IsVerboseWriteActive)
        {
            var clientRect = GetHostClientRect();
            PreviewDiagnostics.Verbose("PreviewHostControl", $"Resize sent. ActualSize={ActualWidth:F1}x{ActualHeight:F1} scale={target.DpiX:F2}x{target.DpiY:F2} DIP->px={target.WidthPx}x{target.HeightPx} GetClientRect=({clientRect.Left},{clientRect.Top},{clientRect.Right},{clientRect.Bottom})");
        }
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        // HwndHost has now applied its rounded/clipped native bounds. A size-only
        // notification can precede this update and read the previous client rectangle.
        _ = RequestResizeAsync();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _ = RequestResizeAsync(isCorrection: false);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _ = RequestResizeAsync(isCorrection: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _isDisposed = true;
            _auxiliaryIpc.Dispose();
            ResetIsAttached("Dispose");
            IsVisibleChanged -= PreviewHostControl_IsVisibleChanged;
            _processManager.OnAttached -= ProcessManager_OnAttached;
            _processManager.OnProcessError -= ProcessManager_OnProcessError;
            _processManager.OnExited -= ProcessManager_OnExited;
            _processManager.OnDisconnected -= ProcessManager_OnDisconnected;
            if (_ownsProcessManager)
            {
                _processManager.Dispose();
            }
        }
        base.Dispose(disposing);
    }


    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);
}
