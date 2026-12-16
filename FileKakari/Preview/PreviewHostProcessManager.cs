using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FileKakari.Preview;

public enum PreviewHostSendStatus
{
    Sent,
    Disposed,
    Disconnected,
    CanceledBeforeLock,
    TimedOutBeforeLock,
    CanceledDuringWrite,
    TimedOutDuringWrite,
    TransportError
}

internal interface IManagedHostProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    bool WaitForExit(int milliseconds);
    void Kill();
}

public sealed class PreviewHostProcessManager : IDisposable
{
    private sealed class SystemManagedHostProcess : IManagedHostProcess
    {
        private readonly Process _process;

        public SystemManagedHostProcess(Process process)
        {
            _process = process;
        }

        public int Id => _process.Id;
        public bool HasExited => _process.HasExited;
        public bool WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);
        public void Kill() => _process.Kill();
        public void Dispose() => _process.Dispose();
    }

    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultReadyTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultAuxiliarySendTimeout = TimeSpan.FromSeconds(2);

    private readonly string? _customExePath;
    private readonly Func<string, int, string, Process?>? _processStarter;
    private Process? _process;
    private IManagedHostProcess? _managedProcess;
    private IManagedHostProcess? _unconfirmedProcess;
    private NamedPipeClientStream? _pipeClient;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly PreviewHostJobObject _jobObject = new();
    private readonly object _disposeLock = new();
    private int _disposeState;
    private int _disconnectNotified;
    private Task<bool>? _cleanupTask;
    private readonly string _sessionToken;
    private readonly string _pipeName;

    public PreviewHostProcessManager()
        : this(customExePath: null, customPipeName: null, customSessionToken: null, processStarter: null, managedProcessOverride: null)
    {
    }

    internal PreviewHostProcessManager(
        string? customExePath,
        string? customPipeName,
        string? customSessionToken,
        Func<string, int, string, Process?>? processStarter,
        IManagedHostProcess? managedProcessOverride = null)
    {
        _customExePath = customExePath;
        _pipeName = string.IsNullOrEmpty(customPipeName)
            ? $"FileKakari.PreviewHost.{Process.GetCurrentProcess().Id}.{Guid.NewGuid():N}"
            : customPipeName;
        _sessionToken = string.IsNullOrEmpty(customSessionToken)
            ? Guid.NewGuid().ToString("N")
            : customSessionToken;
        _processStarter = processStarter;
        _managedProcess = managedProcessOverride;
        if (managedProcessOverride is not null)
        {
            HostProcessId = managedProcessOverride.Id;
        }
    }

    public bool IsDisposed => Volatile.Read(ref _disposeState) != 0;
    public bool IsConnected =>
        Volatile.Read(ref _disposeState) == 0
        && Volatile.Read(ref _disconnectNotified) == 0
        && _pipeClient is { IsConnected: true }
        && IsProcessAliveForConnection();

    private bool IsProcessAliveForConnection()
    {
        var managed = _managedProcess;
        if (managed is not null)
        {
            try { return !managed.HasExited; }
            catch { return false; }
        }

        var process = _process;
        if (process is not null)
        {
            try { return !process.HasExited; }
            catch { return false; }
        }

        return true;
    }
    public int HostProcessId { get; private set; }
    public long ChildHwnd { get; private set; }

    public event Action<AttachedEvent>? OnAttached;
    public event Action<ResizedEvent>? OnResized;
    public event Action<ProcessErrorEvent>? OnProcessError;
    public event Action<PreviewLoadedEvent>? OnPreviewLoaded;
    public event Action<PreviewFailedEvent>? OnPreviewFailed;
    public event Action<PreviewUnloadedEvent>? OnPreviewUnloaded;
    public event Action<string>? OnDisconnected;
    public event Action? OnExited;

    public async Task<bool> LoadPreviewAsync(string paneId, string filePath, string clsid, int widthPx, int heightPx, string requestId = "", CancellationToken cancellationToken = default)
    {
        var cmd = new LoadPreviewCommand
        {
            RequestId = string.IsNullOrEmpty(requestId) ? Guid.NewGuid().ToString("N") : requestId,
            PaneId = paneId,
            FilePath = filePath,
            PreviewHandlerClsid = clsid,
            WidthPx = widthPx,
            HeightPx = heightPx
        };
        return await SendMessageAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> UnloadPreviewAsync(string paneId, string requestId = "", CancellationToken cancellationToken = default)
    {
        var status = await UnloadPreviewDetailedAsync(paneId, requestId, DefaultAuxiliarySendTimeout, cancellationToken).ConfigureAwait(false);
        return status == PreviewHostSendStatus.Sent;
    }

    public Task<PreviewHostSendStatus> UnloadPreviewDetailedAsync(
        string paneId,
        string requestId = "",
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var cmd = new UnloadPreviewCommand
        {
            RequestId = string.IsNullOrEmpty(requestId) ? Guid.NewGuid().ToString("N") : requestId,
            PaneId = paneId
        };
        return SendAuxiliaryMessageAsync(cmd, timeout, cancellationToken);
    }

    public Task<PreviewHostSendStatus> SendAuxiliaryMessageAsync<T>(
        T message,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) where T : IpcMessageBase
    {
        return SendMessageDetailedAsync(message, timeout ?? DefaultAuxiliarySendTimeout, cancellationToken);
    }


    public async Task<bool> StartAsync(
        TimeSpan? connectTimeout = null,
        TimeSpan? readyTimeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveConnectTimeout = connectTimeout ?? DefaultConnectTimeout;
        var effectiveReadyTimeout = readyTimeout ?? DefaultReadyTimeout;
        var currentPid = Process.GetCurrentProcess().Id;

        try
        {
            if (_processStarter is not null)
            {
                _process = _processStarter(_pipeName, currentPid, _sessionToken);
            }
            else
            {
                var exePath = _customExePath ?? PreviewHostPathResolver.ResolvePreviewHostPath();
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                {
                    PreviewDiagnostics.Error("PreviewHost", "PreviewHost.exe path not found.");
                    return false;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--pipe \"{_pipeName}\" --parent-pid {currentPid} --token \"{_sessionToken}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                _process = Process.Start(startInfo);
                if (_process is null)
                {
                    PreviewDiagnostics.Error("PreviewHost", "Failed to start PreviewHost process.");
                    return false;
                }

                _process.OutputDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        PreviewDiagnostics.Info("PreviewHostStdOut", e.Data);
                        PerfLog.Write($"[PreviewHostHostLog] {e.Data}");
                    }
                };
                _process.ErrorDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        PreviewDiagnostics.Error("PreviewHostStdErr", e.Data);
                        PerfLog.Write($"[PreviewHostHostErr] {e.Data}");
                    }
                };
                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();
            }

            if (_process is not null)
            {
                HostProcessId = _process.Id;
                _process.EnableRaisingEvents = true;
                var processRef = _process;
                processRef.Exited += (s, e) =>
                {
                    var exitCode = -1;
                    try { exitCode = processRef.ExitCode; } catch { }
                    PreviewDiagnostics.Info("PreviewHost", $"PreviewHost process exited. HostPID={HostProcessId} Code={exitCode}");
                    if (Volatile.Read(ref _disposeState) == 0)
                    {
                        OnExited?.Invoke();
                        NotifyDisconnected($"process-exited:code={exitCode}");
                    }
                };

                _jobObject.AddProcess(_process);
            }

            // Connect Named Pipe
            _pipeClient = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken))
            {
                connectCts.CancelAfter(effectiveConnectTimeout);
                await _pipeClient.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }

            _reader = new StreamReader(_pipeClient, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
            _writer = new StreamWriter(_pipeClient, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 1024, leaveOpen: true);

            // Send Initialize Command with explicit timeout bound
            var initCmd = new InitializeCommand
            {
                ParentProcessId = currentPid,
                SessionToken = _sessionToken
            };
            using (var initCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken))
            {
                initCts.CancelAfter(effectiveReadyTimeout);
                bool initSent;
                try
                {
                    initSent = await SendMessageAsync(initCmd, initCts.Token)
                        .WaitAsync(initCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_cts.IsCancellationRequested)
                {
                    PreviewDiagnostics.Error("PreviewHost", $"Initialize send timed out after {effectiveReadyTimeout.TotalMilliseconds:F0}ms. HostPID={HostProcessId}");
                    Dispose();
                    return false;
                }

                if (!initSent)
                {
                    PreviewDiagnostics.Error("PreviewHost", $"Failed to send Initialize command. HostPID={HostProcessId}");
                    Dispose();
                    return false;
                }
            }

            // Wait for Ready event with explicit timeout
            string? readyLine;
            using (var readyCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken))
            {
                readyCts.CancelAfter(effectiveReadyTimeout);
                try
                {
                    readyLine = await _reader.ReadLineAsync(readyCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_cts.IsCancellationRequested)
                {
                    PreviewDiagnostics.Error("PreviewHost", $"Ready handshake timed out after {effectiveReadyTimeout.TotalMilliseconds:F0}ms. HostPID={HostProcessId}");
                    Dispose();
                    return false;
                }
            }

            if (readyLine is null)
            {
                PreviewDiagnostics.Error("PreviewHost", $"Received null response for Ready message. HostPID={HostProcessId}");
                Dispose();
                return false;
            }

            var readyEvent = JsonSerializer.Deserialize<ReadyEvent>(readyLine);
            if (readyEvent?.Type != "Ready")
            {
                PreviewDiagnostics.Error("PreviewHost", $"Unexpected initial message from PreviewHost: {readyLine}");
                Dispose();
                return false;
            }

            if (readyEvent.HostProcessId > 0)
            {
                HostProcessId = readyEvent.HostProcessId;
            }
            PreviewDiagnostics.Info("PreviewHost", $"PreviewHost connected successfully. HostPID={HostProcessId}");

            // Start listening task
            _ = ListenLoopAsync();

            return true;
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewHost", $"StartAsync failed: {ex.Message} HostPID={HostProcessId}");
            Dispose();
            return false;
        }
    }

    public async Task<bool> SendMessageAsync<T>(T message, CancellationToken cancellationToken = default) where T : IpcMessageBase
    {
        var status = await SendMessageDetailedAsync(message, timeout: null, cancellationToken).ConfigureAwait(false);
        return status == PreviewHostSendStatus.Sent;
    }

    public async Task<PreviewHostSendStatus> SendMessageDetailedAsync<T>(
        T message,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) where T : IpcMessageBase
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            PreviewDiagnostics.Info("PreviewHost", $"SendMessage skipped (host disposing/disposed) req=\"{message.RequestId}\" msgType={typeof(T).Name} hostPid={HostProcessId}");
            return PreviewHostSendStatus.Disposed;
        }

        if (_writer is null || !IsConnected)
        {
            PreviewDiagnostics.Error("PreviewHost", $"SendMessageAsync skipped (not connected or writer null) req=\"{message.RequestId}\" msgType={typeof(T).Name} isConnected={IsConnected} hostPid={HostProcessId}");
            return PreviewHostSendStatus.Disconnected;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            PreviewDiagnostics.Info("PreviewHost", $"[IPC Send CANCELED] req=\"{message.RequestId}\" msgType={message.Type} stage=before-lock hostPid={HostProcessId}");
            return PreviewHostSendStatus.CanceledBeforeLock;
        }

        var reqId = message.RequestId;
        var json = JsonSerializer.Serialize(message);
        PreviewDiagnostics.Info("PreviewHost", $"[IPC Send START] req=\"{reqId}\" msgType={message.Type} hostPid={HostProcessId} pipeConnected={_pipeClient?.IsConnected}");

        var lockAcquired = false;
        var writeStarted = false;
        CancellationTokenSource? timeoutCts = null;
        try
        {
            if (timeout.HasValue)
            {
                timeoutCts = new CancellationTokenSource(timeout.Value);
            }

            using var linkedCts = timeoutCts is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken, timeoutCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);

            await _sendLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            lockAcquired = true;

            if (Volatile.Read(ref _disposeState) != 0)
            {
                PreviewDiagnostics.Info("PreviewHost", $"[IPC Send CANCELED] req=\"{reqId}\" msgType={message.Type} stage=disposed-after-lock hostPid={HostProcessId}");
                return PreviewHostSendStatus.Disposed;
            }

            if (linkedCts.IsCancellationRequested)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    PreviewDiagnostics.Info("PreviewHost", $"[IPC Send CANCELED] req=\"{reqId}\" msgType={message.Type} stage=after-lock-before-write hostPid={HostProcessId}");
                    return PreviewHostSendStatus.CanceledBeforeLock;
                }

                if (timeoutCts is { IsCancellationRequested: true })
                {
                    PreviewDiagnostics.Error("PreviewHost", $"[IPC Send TIMEOUT] req=\"{reqId}\" msgType={message.Type} stage=after-lock-before-write timeoutMs={timeout!.Value.TotalMilliseconds:F0} hostPid={HostProcessId}");
                    return PreviewHostSendStatus.TimedOutBeforeLock;
                }

                return PreviewHostSendStatus.Disposed;
            }

            if (_writer is null || !IsConnected)
            {
                PreviewDiagnostics.Error("PreviewHost", $"[IPC Send SKIPPED] req=\"{reqId}\" msgType={message.Type} reason=\"disconnected-before-write\" hostPid={HostProcessId}");
                return PreviewHostSendStatus.Disconnected;
            }

            writeStarted = true;
            await _writer.WriteLineAsync(json.AsMemory(), linkedCts.Token).ConfigureAwait(false);
            await _writer.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            PreviewDiagnostics.Info("PreviewHost", $"[IPC Send COMPLETE] req=\"{reqId}\" msgType={message.Type} hostPid={HostProcessId}");
            return PreviewHostSendStatus.Sent;
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _disposeState) != 0 || _cts.IsCancellationRequested)
            {
                PreviewDiagnostics.Info("PreviewHost", $"[IPC Send CANCELED] req=\"{reqId}\" msgType={message.Type} stage=host-disposed writeStarted={writeStarted} hostPid={HostProcessId}");
                return PreviewHostSendStatus.Disposed;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                PreviewDiagnostics.Info("PreviewHost", $"[IPC Send CANCELED] req=\"{reqId}\" msgType={message.Type} writeStarted={writeStarted} hostPid={HostProcessId}");
                if (writeStarted)
                {
                    NotifyDisconnected("send-canceled-during-write");
                    return PreviewHostSendStatus.CanceledDuringWrite;
                }

                return PreviewHostSendStatus.CanceledBeforeLock;
            }

            if (timeoutCts is { IsCancellationRequested: true })
            {
                PreviewDiagnostics.Error("PreviewHost", $"[IPC Send TIMEOUT] req=\"{reqId}\" msgType={message.Type} writeStarted={writeStarted} timeoutMs={timeout!.Value.TotalMilliseconds:F0} hostPid={HostProcessId}");
                if (writeStarted)
                {
                    // Partial/stalled write compromises pipe framing integrity; trigger recovery on next load.
                    NotifyDisconnected("send-timed-out-during-write");
                    return PreviewHostSendStatus.TimedOutDuringWrite;
                }

                // Timeout occurred only while waiting for _sendLock; do NOT tear down a healthy host.
                return PreviewHostSendStatus.TimedOutBeforeLock;
            }

            return PreviewHostSendStatus.CanceledBeforeLock;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposeState) != 0)
        {
            PreviewDiagnostics.Info("PreviewHost", $"[IPC Send CANCELED] req=\"{reqId}\" msgType={message.Type} stage=disposed writeStarted={writeStarted} hostPid={HostProcessId}");
            return PreviewHostSendStatus.Disposed;
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            PreviewDiagnostics.Info("PreviewHost", $"[IPC Send CANCELED] req=\"{reqId}\" msgType={message.Type} stage=token-disposed writeStarted={writeStarted} hostPid={HostProcessId}");
            return writeStarted ? PreviewHostSendStatus.CanceledDuringWrite : PreviewHostSendStatus.CanceledBeforeLock;
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewHost", $"[IPC Send EXCEPTION] req=\"{reqId}\" msgType={message.Type} hostPid={HostProcessId} msg=\"{ex.Message}\"");
            NotifyDisconnected($"send-exception:{ex.GetType().Name}");
            return PreviewHostSendStatus.TransportError;
        }
        finally
        {
            timeoutCts?.Dispose();
            if (lockAcquired)
            {
                try { _sendLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void NotifyDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _disconnectNotified, 1) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _disposeState) != 0)
        {
            return;
        }

        PreviewDiagnostics.Error("PreviewHost", $"PreviewHost disconnected. HostPID={HostProcessId} reason=\"{reason}\"");
        OnDisconnected?.Invoke(reason);
    }

    private async Task ListenLoopAsync()
    {
        var exitReason = "listen-loop-ended";
        try
        {
            while (!_cts.Token.IsCancellationRequested && _reader is not null && IsConnected)
            {
                try
                {
                    var line = await _reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        PreviewDiagnostics.Info("PreviewHost", $"[IPC Receive EOF] Pipe stream reached EOF. HostPID={HostProcessId}");
                        exitReason = "pipe-eof";
                        break;
                    }

                    if (line.Length > PreviewHostIpcProtocol.MaxMessageLength)
                    {
                        PreviewDiagnostics.Error("PreviewHost", "Received message exceeding max length limit.");
                        continue;
                    }

                    using var doc = JsonDocument.Parse(line);
                    var type = doc.RootElement.GetProperty("type").GetString();

                    switch (type)
                    {
                        case "Attached":
                            var attached = JsonSerializer.Deserialize<AttachedEvent>(line);
                            if (attached is not null)
                            {
                                ChildHwnd = attached.ChildHwnd;
                                PreviewDiagnostics.Info("PreviewHost", $"[IPC Recv Attached] req=\"{attached.RequestId}\" hostPid={HostProcessId} childHwnd=0x{attached.ChildHwnd:X} parentHwnd=0x{attached.ParentHwnd:X}");
                                OnAttached?.Invoke(attached);
                            }
                            break;

                        case "Resized":
                            var resized = JsonSerializer.Deserialize<ResizedEvent>(line);
                            if (resized is not null)
                            {
                                PreviewDiagnostics.Info("PreviewHost", $"[IPC Recv Resized] req=\"{resized.RequestId}\" hostPid={HostProcessId} size={resized.WidthPx}x{resized.HeightPx}");
                                OnResized?.Invoke(resized);
                            }
                            break;

                        case "ProcessError":
                            var procErr = JsonSerializer.Deserialize<ProcessErrorEvent>(line);
                            if (procErr is not null)
                            {
                                PreviewDiagnostics.Error("PreviewHost", $"[IPC Recv ProcessError] req=\"{procErr.RequestId}\" hostPid={HostProcessId} msg=\"{procErr.ErrorMessage}\"");
                                OnProcessError?.Invoke(procErr);
                            }
                            break;

                        case "PreviewLoaded":
                            var loaded = JsonSerializer.Deserialize<PreviewLoadedEvent>(line);
                            if (loaded is not null)
                            {
                                PreviewDiagnostics.Info("PreviewHost", $"[IPC Recv PreviewLoaded] req=\"{loaded.RequestId}\" hostPid={HostProcessId} elapsedMs={loaded.ElapsedMs} fileName=\"{Path.GetFileName(loaded.FilePath)}\"");
                                OnPreviewLoaded?.Invoke(loaded);
                            }
                            break;

                        case "PreviewFailed":
                            var failed = JsonSerializer.Deserialize<PreviewFailedEvent>(line);
                            if (failed is not null)
                            {
                                PreviewDiagnostics.Error("PreviewHost", $"[IPC Recv PreviewFailed] req=\"{failed.RequestId}\" hostPid={HostProcessId} stage={failed.Stage} code=0x{failed.ErrorCode:X8} msg=\"{failed.Message}\" elapsedMs={failed.ElapsedMs}");
                                OnPreviewFailed?.Invoke(failed);
                            }
                            break;

                        case "PreviewUnloaded":
                            var unloaded = JsonSerializer.Deserialize<PreviewUnloadedEvent>(line);
                            if (unloaded is not null)
                            {
                                PreviewDiagnostics.Info("PreviewHost", $"[IPC Recv PreviewUnloaded] req=\"{unloaded.RequestId}\" hostPid={HostProcessId}");
                                OnPreviewUnloaded?.Invoke(unloaded);
                            }
                            break;

                        case "Pong":
                            // Heartbeat response
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    exitReason = "canceled";
                    break;
                }
                catch (JsonException ex)
                {
                    PreviewDiagnostics.Error("PreviewHost", $"ListenLoopAsync malformed JSON: {ex.Message} HostPID={HostProcessId}");
                }
                catch (Exception ex)
                {
                    PreviewDiagnostics.Error("PreviewHost", $"ListenLoopAsync exception: {ex.Message} HostPID={HostProcessId}");
                    exitReason = $"read-exception:{ex.GetType().Name}";
                    break;
                }
            }
        }
        finally
        {
            if (Volatile.Read(ref _disposeState) == 0)
            {
                NotifyDisconnected(exitReason);
            }
        }
    }

    public Task DisposeAsync()
    {
        lock (_disposeLock)
        {
            return StartOrGetCleanupTaskLocked();
        }
    }

    public async Task<bool> DisposeAndWaitExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Task<bool> exitTask;
        lock (_disposeLock)
        {
            exitTask = StartOrGetCleanupTaskLocked();
            if (exitTask.IsCompleted
                && (!exitTask.IsCompletedSuccessfully || !exitTask.Result)
                && _unconfirmedProcess is not null)
            {
                var retryProcess = _unconfirmedProcess;
                var hostPid = HostProcessId;
                exitTask = Task.Run(() => TerminateAndConfirmProcessExit(retryProcess, hostPid));
                _cleanupTask = exitTask;
            }
        }

        try
        {
            return await exitTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            PreviewDiagnostics.Error("PreviewHost", $"DisposeAndWaitExitAsync timed out after {timeout.TotalMilliseconds:F0}ms. HostPID={HostProcessId}");
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_disposeLock)
        {
            _ = StartOrGetCleanupTaskLocked();
        }
    }

    private Task<bool> StartOrGetCleanupTaskLocked()
    {
        if (_cleanupTask is not null)
        {
            return _cleanupTask;
        }

        Interlocked.Exchange(ref _disposeState, 1);

        // Never block the UI thread on IPC shutdown or process termination.
        var writer = _writer;
        var reader = _reader;
        var pipeClient = _pipeClient;
        var managedProcess = _managedProcess ?? (_process is not null ? new SystemManagedHostProcess(_process) : null);
        var hostPid = HostProcessId;

        _writer = null;
        _reader = null;
        _pipeClient = null;
        _process = null;
        _managedProcess = null;

        _cleanupTask = Task.Run(() => CleanupResourcesInBackground(writer, reader, pipeClient, managedProcess, hostPid));
        return _cleanupTask;
    }

    private bool CleanupResourcesInBackground(
        StreamWriter? writer,
        StreamReader? reader,
        NamedPipeClientStream? pipeClient,
        IManagedHostProcess? process,
        int hostPid)
    {
        if (writer is not null && pipeClient is { IsConnected: true } && TryIsProcessAliveForShutdown(process))
        {
            var lockAcquired = false;
            try
            {
                lockAcquired = _sendLock.Wait(100);
                if (lockAcquired)
                {
                    using var shutdownCts = new CancellationTokenSource(150);
                    var json = JsonSerializer.Serialize(new ShutdownCommand());
                    var writeTask = Task.Run(async () =>
                    {
                        await writer.WriteLineAsync(json.AsMemory(), shutdownCts.Token).ConfigureAwait(false);
                        await writer.FlushAsync(shutdownCts.Token).ConfigureAwait(false);
                    });
                    writeTask.Wait(150);
                }
            }
            catch (AggregateException ex) when (ex.InnerException is not null && IsExpectedShutdownException(ex.InnerException)) { }
            catch (Exception ex) when (IsExpectedShutdownException(ex)) { }
            catch { }
            finally
            {
                if (lockAcquired)
                {
                    try { _sendLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        try { _cts.Cancel(); } catch (ObjectDisposedException) { }

        try { pipeClient?.Dispose(); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }

        try { writer?.Dispose(); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }

        try { reader?.Dispose(); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }

        var exitConfirmed = process is null || TerminateAndConfirmProcessExit(process, hostPid);

        try { _jobObject.Dispose(); } catch { }
        try { _sendLock.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }

        return exitConfirmed;
    }

    private static bool TryIsProcessAliveForShutdown(IManagedHostProcess? process)
    {
        if (process is null)
        {
            return true;
        }

        try
        {
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private bool TerminateAndConfirmProcessExit(IManagedHostProcess process, int hostPid)
    {
        var exitConfirmed = false;
        try
        {
            if (process.HasExited)
            {
                exitConfirmed = true;
                return true;
            }

            if (process.WaitForExit(300) && process.HasExited)
            {
                exitConfirmed = true;
                return true;
            }

            PreviewDiagnostics.Info("PreviewHost", $"Killing unresponsive PreviewHost process. HostPID={hostPid}");
            process.Kill();

            if (process.WaitForExit(300) && process.HasExited)
            {
                exitConfirmed = true;
                return true;
            }

            PreviewDiagnostics.Error("PreviewHost", $"PreviewHost process did not confirm exit after Kill(). HostPID={hostPid}");
            return false;
        }
        catch (Exception ex)
        {
            PreviewDiagnostics.Error("PreviewHost", $"PreviewHost termination/exit confirmation failed: {ex.Message} HostPID={hostPid}");
            return false;
        }
        finally
        {
            if (exitConfirmed)
            {
                lock (_disposeLock)
                {
                    if (ReferenceEquals(_unconfirmedProcess, process))
                    {
                        _unconfirmedProcess = null;
                    }
                }

                try { process.Dispose(); } catch { }
            }
            else
            {
                lock (_disposeLock)
                {
                    _unconfirmedProcess = process;
                }
            }
        }
    }

    private static bool IsExpectedShutdownException(Exception exception)
    {
        return exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException;
    }
}
