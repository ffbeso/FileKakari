using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;


namespace FileKakari.PreviewHost;

public sealed class PreviewHostServer : IDisposable
{
    private readonly string _pipeName;
    private readonly int _expectedParentPid;
    private readonly string _expectedSessionToken;
    private NamedPipeServerStream? _pipeServer;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly AutoResetEvent _wakeEvent = new(initialState: false);
    private readonly object _wakeLock = new();
    private bool _wakeEventDisposed;
    private int _disposeState;

    private readonly ConcurrentQueue<(Action Action, string RequestId)> _staActionQueue = new();
    private readonly ShellPreviewSession _previewSession = new();
    private uint _staThreadId;
    private int _shutdownState = 0; // 0: Running, 1: ShutdownRequested, 2: ShutdownCompleted
    private string _activeRequestId = "";
    private string _loadedRequestId = "";

    public int ShutdownState => Volatile.Read(ref _shutdownState);
    internal WaitHandle WakeWaitHandle => _wakeEvent;
    internal bool HasPendingStaActions => !_staActionQueue.IsEmpty;

    private IntPtr _hostHwnd = IntPtr.Zero;
    private IntPtr _parentHwnd = IntPtr.Zero;
    private readonly NativeMethods.WndProcDelegate _windowProc;
    private int _currentWidth = 400;
    private int _currentHeight = 300;
    private double _currentDpiX = 1.0;
    private double _currentDpiY = 1.0;


    public event Action? OnShutdownRequested;

    public PreviewHostServer(string pipeName, int parentPid, string sessionToken)
    {
        _pipeName = pipeName;
        _expectedParentPid = parentPid;
        _expectedSessionToken = sessionToken;
        _windowProc = WndProc;
    }

    public void SetStaThreadId(uint threadId)
    {
        _staThreadId = threadId;
    }

    public int ProcessPendingStaActions(int maxActions = int.MaxValue)
    {
        var processed = 0;
        while (processed < maxActions && _staActionQueue.TryDequeue(out var item))
        {
            if (Volatile.Read(ref _shutdownState) == 2)
            {
                break;
            }

            processed++;
            try
            {
                using var dpiContext = new WindowDpiContext(_hostHwnd);
                item.Action();
            }
            catch (Exception ex)
            {
                _ = SendMessageAsync(new ProcessErrorEventMessage
                {
                    RequestId = item.RequestId,
                    ErrorMessage = $"STA action error: {ex.Message}"
                });
            }
        }

        return processed;
    }

    internal void EnqueueStaAction(Action action, string requestId = "")
    {
        if (Volatile.Read(ref _shutdownState) != 0)
        {
            return;
        }

        _staActionQueue.Enqueue((action, requestId));
        SignalWake();
    }

    internal void SignalWake()
    {
        lock (_wakeLock)
        {
            if (_wakeEventDisposed)
            {
                return;
            }

            try
            {
                _wakeEvent.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void RequestShutdown()
    {
        if (Interlocked.CompareExchange(ref _shutdownState, 1, 0) != 0)
        {
            SignalWake();
            return;
        }

        _staActionQueue.Enqueue((() =>
        {
            try
            {
                _previewSession.Unload();
                if (_hostHwnd != IntPtr.Zero)
                {
                    NativeMethods.DestroyWindow(_hostHwnd);
                    _hostHwnd = IntPtr.Zero;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _shutdownState, 2);
                _cts.Cancel();
                OnShutdownRequested?.Invoke();
            }
        }, ""));

        SignalWake();
    }




    public async Task RunAsync()
    {
        try
        {
            // Security: Restrict pipe to current user only
            var pipeSecurity = new PipeSecurity();
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser is not null)
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    currentUser,
                    PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
                    AccessControlType.Allow));
            }

            _pipeServer = NamedPipeServerStreamAcl.Create(
                _pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                0,
                pipeSecurity);

            await _pipeServer.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);

            _reader = new StreamReader(_pipeServer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
            _writer = new StreamWriter(_pipeServer, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 1024, leaveOpen: true);

            // Read Initialize Command
            var line = await _reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
            if (line is null)
            {
                return;
            }

            using var doc = JsonDocument.Parse(line);
            var type = doc.RootElement.GetProperty("type").GetString();
            if (type != "Initialize")
            {
                return;
            }

            var parentPid = doc.RootElement.GetProperty("parentProcessId").GetInt32();
            var token = doc.RootElement.GetProperty("sessionToken").GetString();

            if (parentPid != _expectedParentPid || token != _expectedSessionToken)
            {
                await SendMessageAsync(new ProcessErrorEventMessage { ErrorMessage = "Unauthorized handshake" }).ConfigureAwait(false);
                return;
            }

            // Handshake valid: Send Ready
            await SendMessageAsync(new ReadyEventMessage
            {
                ProtocolVersion = 1,
                HostProcessId = Process.GetCurrentProcess().Id
            }).ConfigureAwait(false);

            // Command Processing Loop
            while (!_cts.Token.IsCancellationRequested && _pipeServer.IsConnected)
            {
                var msgLine = await _reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (msgLine is null)
                {
                    break;
                }

                if (msgLine.Length > 65536)
                {
                    continue;
                }

                ProcessCommand(msgLine);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            try
            {
                await SendMessageAsync(new ProcessErrorEventMessage { ErrorMessage = ex.Message }).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private void ProcessCommand(string json)
    {
        var requestId = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.GetProperty("type").GetString();
            requestId = root.TryGetProperty("requestId", out var reqEl) ? reqEl.GetString() ?? "" : "";

            switch (type)
            {
                case "Attach":
                    var parentHwnd = new IntPtr(root.GetProperty("parentHwnd").GetInt64());
                    var paneId = root.GetProperty("paneId").GetString() ?? "";
                    var wPx = root.GetProperty("widthPx").GetInt32();
                    var hPx = root.GetProperty("heightPx").GetInt32();
                    var dpiX = root.TryGetProperty("dpiX", out var dx) ? dx.GetDouble() : 1.0;
                    var dpiY = root.TryGetProperty("dpiY", out var dy) ? dy.GetDouble() : 1.0;

                    var attachReqId = requestId;
                    EnqueueStaAction(() =>
                    {
                        AttachToParent(parentHwnd, wPx, hPx, dpiX, dpiY);
                        _ = SendMessageAsync(new AttachedEventMessage
                        {
                            RequestId = attachReqId,
                            ChildHwnd = _hostHwnd.ToInt64(),
                            ParentHwnd = parentHwnd.ToInt64(),
                            PaneId = paneId
                        });

                    }, attachReqId);
                    break;

                case "Resize":
                    var resPaneId = root.GetProperty("paneId").GetString() ?? "";
                    var newWPx = root.GetProperty("widthPx").GetInt32();
                    var newHPx = root.GetProperty("heightPx").GetInt32();
                    var resDpiX = root.TryGetProperty("dpiX", out var rdx) ? rdx.GetDouble() : 1.0;
                    var resDpiY = root.TryGetProperty("dpiY", out var rdy) ? rdy.GetDouble() : 1.0;

                    var resizeReqId = requestId;
                    EnqueueStaAction(() =>
                    {
                        ResizeHost(newWPx, newHPx, resDpiX, resDpiY);
                        var (clientWidthPx, clientHeightPx) = GetHostClientSize(newWPx, newHPx);
                        _previewSession.Resize(clientWidthPx, clientHeightPx);
                        _ = SendMessageAsync(new ResizedEventMessage
                        {
                            RequestId = resizeReqId,
                            PaneId = resPaneId,
                            WidthPx = newWPx,
                            HeightPx = newHPx
                        });
                    }, resizeReqId);
                    break;

                case "RefreshExcelLayout":
                    var refreshReqId = requestId;
                    EnqueueStaAction(() => RefreshExcelLayout(refreshReqId), refreshReqId);
                    break;

                case "LoadPreview":
                    var loadPaneId = root.GetProperty("paneId").GetString() ?? "";
                    var filePath = root.GetProperty("filePath").GetString() ?? "";
                    var clsid = root.GetProperty("previewHandlerClsid").GetString() ?? "";
                    var loadWPx = root.GetProperty("widthPx").GetInt32();
                    var loadHPx = root.GetProperty("heightPx").GetInt32();

                    Volatile.Write(ref _activeRequestId, requestId);
                    var captureReqId = requestId;
                    HostPerfLog.Write($"[Server.ProcessCommand] LoadPreview command received req=\"{captureReqId}\" fileName=\"{Path.GetFileName(filePath)}\" clsid='{clsid}'");

                    EnqueueStaAction(() =>
                    {
                        if (Volatile.Read(ref _shutdownState) != 0)
                        {
                            HostPerfLog.Write($"[Server.StaAction] LoadPreview skipped (shutdown) req=\"{captureReqId}\"");
                            return;
                        }

                        var currentActiveBeforeLoad = Volatile.Read(ref _activeRequestId);
                        if (!string.Equals(currentActiveBeforeLoad, captureReqId, StringComparison.Ordinal))
                        {
                            HostPerfLog.Write($"[Server.StaAction] LoadPreview skipped before-load (superseded) req=\"{captureReqId}\" activeReq=\"{currentActiveBeforeLoad}\"");
                            return;
                        }

                        if (_parentHwnd == IntPtr.Zero || _hostHwnd == IntPtr.Zero)
                        {
                            HostPerfLog.Write($"[Server.StaAction] LoadPreview FAILED req=\"{captureReqId}\" stage=AttachNotReady");
                            _ = SendMessageAsync(new PreviewFailedEventMessage
                            {
                                RequestId = captureReqId,
                                PaneId = loadPaneId,
                                Stage = "AttachNotReady",
                                ErrorCode = -1,
                                Message = "Parent or host window is not attached.",
                                ElapsedMs = 0
                            });
                            return;
                        }

                        _loadedRequestId = "";
                        var (clientWidthPx, clientHeightPx) = GetHostClientSize(loadWPx, loadHPx);
                        HostPerfLog.Write($"[Server.StaAction] LoadPreview executing req=\"{captureReqId}\" threadId={Environment.CurrentManagedThreadId}");
                        var res = _previewSession.Load(captureReqId, filePath, clsid, _hostHwnd, clientWidthPx, clientHeightPx);

                        var currentActiveAfterLoad = Volatile.Read(ref _activeRequestId);
                        if (!string.Equals(currentActiveAfterLoad, captureReqId, StringComparison.Ordinal))
                        {
                            HostPerfLog.Write($"[Server.StaAction] LoadPreview completed but inactive req=\"{captureReqId}\" activeReq=\"{currentActiveAfterLoad}\"");
                            return;
                        }

                        if (res.Success)
                        {
                            _loadedRequestId = captureReqId;
                            HostPerfLog.Write($"[Server.SendMessage] PreviewLoaded req=\"{captureReqId}\" elapsedMs={res.ElapsedMs}");
                            _ = SendMessageAsync(new PreviewLoadedEventMessage
                            {
                                RequestId = captureReqId,
                                PaneId = loadPaneId,
                                FilePath = filePath,
                                PreviewHandlerClsid = clsid,
                                ElapsedMs = res.ElapsedMs
                            });
                        }
                        else
                        {
                            HostPerfLog.Write($"[Server.SendMessage] PreviewFailed req=\"{captureReqId}\" stage={res.Stage} code=0x{res.ErrorCode:X8} msg='{res.ErrorMessage}' elapsedMs={res.ElapsedMs}");
                            _ = SendMessageAsync(new PreviewFailedEventMessage
                            {
                                RequestId = captureReqId,
                                PaneId = loadPaneId,
                                Stage = res.Stage,
                                ErrorCode = res.ErrorCode,
                                Message = res.ErrorMessage,
                                ElapsedMs = res.ElapsedMs
                            });
                        }
                    }, captureReqId);
                    break;

                case "UnloadPreview":
                    var unloadPaneId = root.GetProperty("paneId").GetString() ?? "";
                    var unloadReqId = requestId;
                    Volatile.Write(ref _activeRequestId, "");
                    HostPerfLog.Write($"[Server.ProcessCommand] UnloadPreview command received req=\"{unloadReqId}\"");
                    EnqueueStaAction(() =>
                    {
                        if (Volatile.Read(ref _shutdownState) != 0)
                        {
                            return;
                        }

                        _loadedRequestId = "";
                        var unloadResult = _previewSession.Unload(unloadReqId);
                        HostPerfLog.Write($"[Server.SendMessage] PreviewUnloaded req=\"{unloadReqId}\" success={unloadResult.Success} msg='{unloadResult.ErrorMessage}'");
                        _ = SendMessageAsync(new PreviewUnloadedEventMessage
                        {
                            RequestId = unloadReqId,
                            PaneId = unloadPaneId,
                            Success = unloadResult.Success,
                            ErrorMessage = unloadResult.ErrorMessage
                        });
                    }, unloadReqId);
                    break;

                case "Show":
                    var showPaneId = root.GetProperty("paneId").GetString() ?? "";
                    var showReqId = requestId;
                    EnqueueStaAction(() =>
                    {
                        if (Volatile.Read(ref _shutdownState) != 0)
                        {
                            return;
                        }

                        ShowHost(true);
                        _ = SendMessageAsync(new ShownEventMessage { RequestId = showReqId, PaneId = showPaneId });
                    }, showReqId);
                    break;

                case "Hide":
                    var hidePaneId = root.GetProperty("paneId").GetString() ?? "";
                    var hideReqId = requestId;
                    EnqueueStaAction(() =>
                    {
                        if (Volatile.Read(ref _shutdownState) != 0)
                        {
                            return;
                        }

                        ShowHost(false);
                        _ = SendMessageAsync(new HiddenEventMessage { RequestId = hideReqId, PaneId = hidePaneId });
                    }, hideReqId);
                    break;

                case "SetFocus":
                    var focusPaneId = root.GetProperty("paneId").GetString() ?? "";
                    _ = SendMessageAsync(new FocusedEventMessage { RequestId = requestId, PaneId = focusPaneId });
                    break;

                case "Ping":
                    _ = SendMessageAsync(new PongEventMessage { RequestId = requestId });
                    break;

                case "Shutdown":
                    RequestShutdown();
                    break;
            }
        }
        catch (Exception ex)
        {
            _ = SendMessageAsync(new ProcessErrorEventMessage
            {
                RequestId = requestId,
                ErrorMessage = ex.Message
            });
        }
    }


    private void RefreshExcelLayout(string requestId)
    {
        // Validate on the STA too: the UI's request can become stale while queued in IPC.
        var activeRequestId = Volatile.Read(ref _activeRequestId);
        if (string.IsNullOrEmpty(requestId) || requestId != activeRequestId ||
            requestId != _loadedRequestId || !_previewSession.HasActiveSession ||
            _hostHwnd == IntPtr.Zero || !NativeMethods.IsWindowVisible(_hostHwnd))
            return;
        var extension = Path.GetExtension(_previewSession.CurrentFilePath).ToLowerInvariant();
        if (extension is not (".xls" or ".xlsx" or ".xlsm" or ".xlsb" or ".ods")) return;

        // Read the current bounds, never a size captured before a user resize.
        var (width, height) = GetHostClientSize(_currentWidth, _currentHeight);
        if (width <= 1 || height <= 1) return;
        HostPerfLog.Write($"[Excel.LayoutRefresh] req={requestId} size={width}x{height}");
        try
        {
            ResizeHost(width - 1, height - 1, _currentDpiX, _currentDpiY);
            _previewSession.Resize(width - 1, height - 1);
        }
        finally
        {
            ResizeHost(width, height, _currentDpiX, _currentDpiY);
            _previewSession.Resize(width, height);
        }
    }

    private void AttachToParent(IntPtr parentHwnd, int widthPx, int heightPx, double dpiX, double dpiY)
    {
        using var dpiContext = new WindowDpiContext(parentHwnd);
        var parentContext = NativeMethods.GetWindowDpiAwarenessContext(parentHwnd);
        if (_hostHwnd != IntPtr.Zero && !NativeMethods.AreDpiAwarenessContextsEqual(
                parentContext, NativeMethods.GetWindowDpiAwarenessContext(_hostHwnd)))
            throw new InvalidOperationException("Preview host DPI context differs from the new parent; restart the preview host.");

        _parentHwnd = parentHwnd;
        _currentWidth = widthPx;

        _currentHeight = heightPx;
        _currentDpiX = dpiX;
        _currentDpiY = dpiY;

        if (_hostHwnd == IntPtr.Zero)
        {
            _hostHwnd = CreateHostWindow();
        }

        // The HWND is created as a child with the parent's DPI context, before any COM activation.
        Marshal.SetLastPInvokeError(0);
        if (NativeMethods.SetParent(_hostHwnd, parentHwnd) == IntPtr.Zero && Marshal.GetLastWin32Error() != 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Preview SetParent failed.");

        // 3. SetWindowPos with SWP_FRAMECHANGED
        if (!NativeMethods.SetWindowPos(
            _hostHwnd,
            IntPtr.Zero,
            0,
            0,
            widthPx,
            heightPx,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_SHOWWINDOW))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Preview SetWindowPos failed.");

        HostPerfLog.Write($"[DPI.Attach] parentContext={parentContext} hostContext={NativeMethods.GetWindowDpiAwarenessContext(_hostHwnd)} parentDpi={NativeMethods.GetDpiForWindow(parentHwnd)} hostDpi={NativeMethods.GetDpiForWindow(_hostHwnd)} scale={dpiX}x{dpiY} size={widthPx}x{heightPx}");
    }

    private void ResizeHost(int widthPx, int heightPx, double dpiX, double dpiY)
    {
        _currentWidth = widthPx;
        _currentHeight = heightPx;
        _currentDpiX = dpiX;
        _currentDpiY = dpiY;

        if (_hostHwnd != IntPtr.Zero)
        {
            if (!NativeMethods.MoveWindow(_hostHwnd, 0, 0, Math.Max(0, widthPx), Math.Max(0, heightPx), true))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Preview MoveWindow failed.");
            var size = GetHostClientSize(widthPx, heightPx);
            HostPerfLog.Write($"[DPI.Resize] requested={widthPx}x{heightPx} client={size.WidthPx}x{size.HeightPx} parentDpi={NativeMethods.GetDpiForWindow(_parentHwnd)} hostDpi={NativeMethods.GetDpiForWindow(_hostHwnd)} scale={dpiX}x{dpiY}");
        }
    }

    private (int WidthPx, int HeightPx) GetHostClientSize(int fallbackWidthPx, int fallbackHeightPx)
    {
        if (_hostHwnd != IntPtr.Zero && NativeMethods.GetClientRect(_hostHwnd, out var rect))
        {
            return (Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top));
        }

        return (Math.Max(1, fallbackWidthPx), Math.Max(1, fallbackHeightPx));
    }

    private void ShowHost(bool show)
    {
        if (_hostHwnd != IntPtr.Zero)
        {
            NativeMethods.ShowWindow(_hostHwnd, show ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);
        }
    }

    private IntPtr CreateHostWindow()
    {
        var hInstance = NativeMethods.GetModuleHandle(null);
        var wndClass = new NativeMethods.WNDCLASSEX
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            style = 3, // CS_HREDRAW | CS_VREDRAW
            lpfnWndProc = _windowProc,
            hInstance = hInstance,
            lpszClassName = "FileKakari_PreviewHost_WndClass"
        };

        if (NativeMethods.RegisterClassEx(ref wndClass) == 0 && Marshal.GetLastWin32Error() != 1410) // ERROR_CLASS_ALREADY_EXISTS
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Preview window class registration failed.");

        var hwnd = NativeMethods.CreateWindowEx(
            0,
            "FileKakari_PreviewHost_WndClass",
            "FileKakari Preview Host Window",
            NativeMethods.WS_CHILD | NativeMethods.WS_CLIPSIBLINGS | NativeMethods.WS_CLIPCHILDREN,
            0,
            0,
            _currentWidth,
            _currentHeight,
            _parentHwnd,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Preview window creation failed.");
        return hwnd;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WM_PAINT:
                {
                    var hdc = NativeMethods.BeginPaint(hWnd, out var ps);
                    NativeMethods.GetClientRect(hWnd, out var rect);

                    // Background fill (Dark theme style #1E1E1E)
                    var bgBrush = NativeMethods.CreateSolidBrush(0x001E1E1E);
                    NativeMethods.FillRect(hdc, ref rect, bgBrush);
                    NativeMethods.DeleteObject(bgBrush);

                    NativeMethods.EndPaint(hWnd, ref ps);
                    return IntPtr.Zero;
                }

            case NativeMethods.WM_DESTROY:
                _hostHwnd = IntPtr.Zero;
                return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    public async Task SendMessageAsync<T>(T message)
    {
        if (_writer is null || _pipeServer is not { IsConnected: true })
        {
            return;
        }

        var json = JsonSerializer.Serialize(message);
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(json.AsMemory(), _cts.Token).ConfigureAwait(false);
            await _writer.FlushAsync(_cts.Token).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            _sendLock.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        RequestShutdown();

        try
        {
            _writer?.Flush();
            _writer?.Dispose();
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }

        try
        {
            _reader?.Dispose();
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }

        try
        {
            _pipeServer?.Dispose();
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }

        _sendLock.Dispose();
        _cts.Dispose();
        lock (_wakeLock)
        {
            _wakeEventDisposed = true;
            _wakeEvent.Dispose();
        }
    }
}

// IPC Message classes for PreviewHost -> FileKakari
internal class EventBase
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = "";
}

internal sealed class ReadyEventMessage : EventBase
{
    public ReadyEventMessage() { Type = "Ready"; }

    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; set; }

    [JsonPropertyName("hostProcessId")]
    public int HostProcessId { get; set; }
}

internal sealed class AttachedEventMessage : EventBase
{
    public AttachedEventMessage() { Type = "Attached"; }

    [JsonPropertyName("childHwnd")]
    public long ChildHwnd { get; set; }

    [JsonPropertyName("parentHwnd")]
    public long ParentHwnd { get; set; }

    [JsonPropertyName("paneId")]
    public string PaneId { get; set; } = "";
}


internal sealed class ResizedEventMessage : EventBase
{
    public ResizedEventMessage() { Type = "Resized"; }

    [JsonPropertyName("paneId")]
    public string PaneId { get; set; } = "";

    [JsonPropertyName("widthPx")]
    public int WidthPx { get; set; }

    [JsonPropertyName("heightPx")]
    public int HeightPx { get; set; }
}

internal sealed class ShownEventMessage : EventBase
{
    public ShownEventMessage() { Type = "Shown"; }

    [JsonPropertyName("paneId")]
    public string PaneId { get; set; } = "";
}

internal sealed class HiddenEventMessage : EventBase
{
    public HiddenEventMessage() { Type = "Hidden"; }

    [JsonPropertyName("paneId")]
    public string PaneId { get; set; } = "";
}

internal sealed class FocusedEventMessage : EventBase
{
    public FocusedEventMessage() { Type = "Focused"; }

    [JsonPropertyName("paneId")]
    public string PaneId { get; set; } = "";
}

internal sealed class PongEventMessage : EventBase
{
    public PongEventMessage() { Type = "Pong"; }
}

internal sealed class ProcessErrorEventMessage : EventBase
{
    public ProcessErrorEventMessage() { Type = "ProcessError"; }

    [JsonPropertyName("errorMessage")]
    public string ErrorMessage { get; set; } = "";
}

internal sealed class PreviewLoadedEventMessage : EventBase
{
    public PreviewLoadedEventMessage() { Type = "PreviewLoaded"; }

    [JsonPropertyName("paneId")]
    public string PaneId { get; set; } = "";

    [JsonPropertyName("filePath")]
    public string FilePath { get; set; } = "";

    [JsonPropertyName("previewHandlerClsid")]
    public string PreviewHandlerClsid { get; set; } = "";

    [JsonPropertyName("elapsedMs")]
    public long ElapsedMs { get; set; }
}

internal sealed class PreviewFailedEventMessage : EventBase
{
    public PreviewFailedEventMessage() { Type = "PreviewFailed"; }

    [JsonPropertyName("paneId")]
    public string PaneId { get; set; } = "";

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "";

    [JsonPropertyName("errorCode")]
    public int ErrorCode { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("elapsedMs")]
    public long ElapsedMs { get; set; }
}

internal sealed class PreviewUnloadedEventMessage : EventBase
{
    public PreviewUnloadedEventMessage() { Type = "PreviewUnloaded"; }

    [JsonPropertyName("paneId")]
    public string PaneId { get; set; } = "";

    [JsonPropertyName("success")]
    public bool Success { get; set; } = true;

    [JsonPropertyName("errorMessage")]
    public string ErrorMessage { get; set; } = "";
}
