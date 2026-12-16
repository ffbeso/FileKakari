using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FileKakari.Preview;

internal static class PreviewHostUnloadReleaseChecks
{
    public static async Task RunAllAsync(Func<string, Func<Task>, Task> checkAsync, string fixturesDirectory)
    {
        await checkAsync("unload-release-waits-for-preview-unloaded-ack-before-delete", () => VerifyUnloadWaitsForAckBeforeDeleteAsync(fixturesDirectory));
        await checkAsync("unload-release-retries-after-prelock-send-timeout-without-losing-request", () => VerifyUnloadRetriesAfterPreLockTimeoutAsync(fixturesDirectory));
        await checkAsync("unload-release-falls-back-to-host-disposal-when-ack-missing", () => VerifyUnloadAckMissingFallbackAndFailureNotificationAsync(fixturesDirectory));
        await checkAsync("unload-stale-request-does-not-clear-subsequent-load", () => VerifyStaleUnloadDoesNotAffectSubsequentLoadAsync(fixturesDirectory));
        await checkAsync("unload-retry-race-before-pending-registration-never-sends-after-load-b", () => VerifyUnloadRetryRaceBeforeRegistrationAsync(fixturesDirectory));
        await checkAsync("unload-initial-connection-check-interrupted-by-load-b-never-sends-stale-unload", () => VerifyUnloadInitialConnectionCheckRaceAsync(fixturesDirectory));
        await checkAsync("unload-release-failure-state-persists-until-host-exits", () => VerifyReleaseFailureStatePersistsUntilHostExitsAsync(fixturesDirectory));
        await checkAsync("unload-session-exception-reports-failure-and-triggers-host-termination-fallback", () => VerifyShellSessionUnloadExceptionTriggersFallbackAsync(fixturesDirectory));
        await checkAsync("unload-concurrent-release-while-host-terminating-never-false-succeeds", () => VerifyConcurrentReleaseWhileHostTerminatingAsync(fixturesDirectory));
        await checkAsync("unload-normal-comm-failure-tracks-unconfirmed-host-for-subsequent-release", () => VerifyNormalUnloadFailureTracksUnconfirmedHostAsync(fixturesDirectory));
        await checkAsync("preview-async-clear-preserves-newer-preview-state-after-host-a-exit", () => VerifyAsyncClearPreservesNewerPreviewStateAsync(fixturesDirectory));
        await checkAsync("preview-clear-webview-skips-stale-stop-when-owner-changed", VerifyClearWebViewStopOwnershipGuardAsync);
        await checkAsync("process-manager-strict-exit-confirmation-and-concurrent-dispose", VerifyProcessManagerStrictExitConfirmationAsync);
    }

    private static async Task VerifyUnloadWaitsForAckBeforeDeleteAsync(string fixturesDirectory)
    {
        var targetFile = Path.Combine(fixturesDirectory, $"unload-delay-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(targetFile, "preview-lock-test");

        using var server = new RealPipeFileLockHostServer(targetFile, unloadDelayMs: 120, sendUnloadAck: true);
        server.Start();

        var coordinator = new PreviewHostSessionCoordinator(
            server.Factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 1);

        try
        {
            var load = await coordinator.ExecuteLoadAsync(CreateRequest("req-lock-delay", 1, targetFile), CancellationToken.None);
            Require(load.Status == PreviewHostLoadStatus.Loaded, $"Initial load failed: {load.Status}");
            Require(!CanOpenExclusive(targetFile), "Test setup expected file to be locked while previewed.");

            var outcome = await coordinator.EnsureUnloadedForReleaseAsync("primary", "unload-delay-1", sendTimeout: TimeSpan.FromSeconds(2), ackTimeout: TimeSpan.FromSeconds(2));
            Require(outcome.Status == PreviewHostUnloadStatus.UnloadedAckReceived && outcome.IsReleased,
                $"Expected UnloadedAckReceived, got {outcome.Status} ({outcome.Reason}).");
            Require(CanOpenExclusive(targetFile), "File was still locked immediately after unload returned (did not wait for PreviewUnloaded).");
            File.Delete(targetFile);
            Require(!File.Exists(targetFile), "Test file could not be deleted after unload.");
            Require(server.HostStartCount == 1 && coordinator.CurrentHost is { IsConnected: true },
                $"Healthy host was unnecessarily restarted (starts={server.HostStartCount}).");
        }
        finally
        {
            await coordinator.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    private static async Task VerifyUnloadRetriesAfterPreLockTimeoutAsync(string fixturesDirectory)
    {
        var targetFile = Path.Combine(fixturesDirectory, $"unload-stall-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(targetFile, "preview-lock-stall");

        using var server = new RealPipeFileLockHostServer(targetFile, unloadDelayMs: 20, sendUnloadAck: true);
        server.Start();

        var coordinator = new PreviewHostSessionCoordinator(
            server.Factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 1);

        try
        {
            var load = await coordinator.ExecuteLoadAsync(CreateRequest("req-lock-stall", 1, targetFile), CancellationToken.None);
            Require(load.Status == PreviewHostLoadStatus.Loaded && server.ActiveManager is not null, "Initial load failed.");
            Require(!CanOpenExclusive(targetFile), "Test setup expected file to be locked.");

            var sendLock = GetSendLock(server.ActiveManager!);
            await sendLock.WaitAsync();
            _ = Task.Run(async () =>
            {
                await Task.Delay(90);
                sendLock.Release();
            });

            // 1st attempt times out before lock (60ms), then lock releases at 90ms; retry must succeed without losing request or restarting healthy host.
            var outcome = await coordinator.EnsureUnloadedForReleaseAsync("primary", "unload-stall-1", sendTimeout: TimeSpan.FromMilliseconds(60), ackTimeout: TimeSpan.FromSeconds(2));
            Require(outcome.Status == PreviewHostUnloadStatus.UnloadedAckReceived && outcome.IsReleased && outcome.Attempts == 2,
                $"Unload request did not recover via retry: status={outcome.Status} attempts={outcome.Attempts} reason={outcome.Reason}");
            Require(CanOpenExclusive(targetFile), "File remained locked after transient pre-lock send timeout.");
            File.Delete(targetFile);
            Require(!File.Exists(targetFile), "Test file could not be deleted.");
            Require(server.HostStartCount == 1 && coordinator.CurrentHost is { IsConnected: true },
                $"Healthy host should not be restarted after transient lock stall (starts={server.HostStartCount}).");
        }
        finally
        {
            await coordinator.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    private static async Task VerifyUnloadAckMissingFallbackAndFailureNotificationAsync(string fixturesDirectory)
    {
        var targetFile = Path.Combine(fixturesDirectory, $"unload-missing-ack-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(targetFile, "preview-lock-missing-ack");

        // Server receives UnloadPreview but never sends PreviewUnloaded and never closes file until host is disposed.
        using var server = new RealPipeFileLockHostServer(targetFile, unloadDelayMs: 0, sendUnloadAck: false);
        server.Start();

        var coordinator = new PreviewHostSessionCoordinator(
            server.Factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 1);

        try
        {
            var load = await coordinator.ExecuteLoadAsync(CreateRequest("req-missing-ack", 1, targetFile), CancellationToken.None);
            Require(load.Status == PreviewHostLoadStatus.Loaded, "Initial load failed.");
            Require(!CanOpenExclusive(targetFile), "Test setup expected file to be locked.");

            var outcome = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-missing-1",
                sendTimeout: TimeSpan.FromSeconds(1),
                ackTimeout: TimeSpan.FromMilliseconds(120),
                hostExitTimeout: TimeSpan.FromSeconds(2));
            Require(outcome.Status == PreviewHostUnloadStatus.ReleasedByHostTermination && outcome.IsReleased,
                $"Expected ReleasedByHostTermination on missing ack, got {outcome.Status} ({outcome.Reason}).");
            Require(coordinator.CurrentHost is null, "Unresponsive host was not disposed on missing PreviewUnloaded ack.");
            Require(CanOpenExclusive(targetFile), "File remained locked even after missing-ack fallback.");
            File.Delete(targetFile);
            Require(!File.Exists(targetFile), "Test file could not be deleted after host disposal.");

            // Case B: If host termination itself cannot be confirmed, EnsureUnloadedForReleaseAsync MUST report Failed (!IsReleased) so delete fails safely.
            var stuckFactory = new StuckDisposeHostFactory();
            var stuckCoord = new PreviewHostSessionCoordinator(stuckFactory);
            var stuckLoad = await stuckCoord.ExecuteLoadAsync(CreateRequest("req-stuck-host", 1, @"C:\dummy\stuck.xlsx"), CancellationToken.None);
            Require(stuckLoad.Status == PreviewHostLoadStatus.Loaded, "Stuck-host setup load failed.");

            var failedOutcome = await stuckCoord.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-stuck-host",
                sendTimeout: TimeSpan.FromMilliseconds(80),
                ackTimeout: TimeSpan.FromMilliseconds(80),
                hostExitTimeout: TimeSpan.FromMilliseconds(80));
            Require(failedOutcome.Status == PreviewHostUnloadStatus.Failed && !failedOutcome.IsReleased,
                $"Unreleasable host must report Failed to block deletion, got {failedOutcome.Status} ({failedOutcome.Reason}).");
            stuckFactory.ReleaseStuckDispose();
            await stuckCoord.DisposeAsync();
        }
        finally
        {
            await coordinator.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    private static async Task VerifyStaleUnloadDoesNotAffectSubsequentLoadAsync(string fixturesDirectory)
    {
        var fileA = Path.Combine(fixturesDirectory, $"unload-race-A-{Guid.NewGuid():N}.xlsx");
        var fileB = Path.Combine(fixturesDirectory, $"unload-race-B-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(fileA, "A");
        await File.WriteAllTextAsync(fileB, "B");

        using var server = new RealPipeFileLockHostServer(fileA, unloadDelayMs: 10, sendUnloadAck: true);
        server.Start();

        var coordinator = new PreviewHostSessionCoordinator(
            server.Factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 1);

        try
        {
            var loadA = await coordinator.ExecuteLoadAsync(CreateRequest("req-race-A", 1, fileA), CancellationToken.None);
            Require(loadA.Status == PreviewHostLoadStatus.Loaded && server.ActiveManager is not null, "Initial load A failed.");

            var sendLock = GetSendLock(server.ActiveManager!);
            await sendLock.WaitAsync();
            Task<bool> staleUnloadTask;
            Task<PreviewHostLoadOutcome> loadBTask;
            try
            {
                // Start non-blocking Unload for A while _sendLock is held, then immediately start Load B.
                staleUnloadTask = coordinator.UnloadPreviewAsync("primary", "unload-stale-A", TimeSpan.FromSeconds(2));
                await Task.Delay(30);
                loadBTask = coordinator.ExecuteLoadAsync(CreateRequest("req-race-B", 2, fileB), CancellationToken.None);
                await Task.Delay(30);
            }
            finally
            {
                sendLock.Release();
            }

            var loadBOutcome = await loadBTask.WaitAsync(TimeSpan.FromSeconds(3));
            _ = await staleUnloadTask.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(40);

            Require(loadBOutcome.Status == PreviewHostLoadStatus.Loaded, $"Load B failed: {loadBOutcome.Status} ({loadBOutcome.Reason}).");
            Require(!server.ReceivedUnloadRequestIds.Contains("unload-stale-A"),
                $"Stale UnloadPreview was sent after subsequent Load B started. Unloads={string.Join(",", server.ReceivedUnloadRequestIds)}");
            Require(server.HostStartCount == 1 && coordinator.CurrentHost is { IsConnected: true },
                $"Healthy host restarted unexpectedly during stale-unload/new-load race (starts={server.HostStartCount}).");
        }
        finally
        {
            await coordinator.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    private static bool CanOpenExclusive(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static SemaphoreSlim GetSendLock(PreviewHostProcessManager manager)
        => (SemaphoreSlim)typeof(PreviewHostProcessManager).GetField("_sendLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;

    private static PreviewHostLoadRequest CreateRequest(string requestId, int generation, string path)
    {
        return new PreviewHostLoadRequest(
            BaseRequestId: requestId,
            Generation: generation,
            PaneId: "primary",
            FilePath: path,
            Clsid: "{00020827-0000-0000-C000-000000000046}",
            GetSizePxAsync: () => Task.FromResult((800, 600)),
            IsStillValid: () => true);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class RealPipeFileLockHostServer : IDisposable
    {
        private readonly string _pipeName = $"FileKakari.TestUnloadLock.{Guid.NewGuid():N}";
        private readonly string _token = "token-unload-lock";
        private readonly string _lockFilePath;
        private readonly int _unloadDelayMs;
        private readonly bool _sendUnloadAck;
        private readonly bool _unloadAckSuccess;
        private readonly string _unloadAckError;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lockGate = new();
        private FileStream? _lockedHandle;
        private NamedPipeServerStream? _serverPipe;
        private Task? _serverTask;

        public RealPipeFileLockHostServer(
            string lockFilePath,
            int unloadDelayMs,
            bool sendUnloadAck,
            bool unloadAckSuccess = true,
            string unloadAckError = "")
        {
            _lockFilePath = lockFilePath;
            _unloadDelayMs = unloadDelayMs;
            _sendUnloadAck = sendUnloadAck;
            _unloadAckSuccess = unloadAckSuccess;
            _unloadAckError = unloadAckError;
            Factory = new ServerHostFactory(this);
        }

        public IPreviewHostFactory Factory { get; }
        public int HostStartCount { get; private set; }
        public PreviewHostProcessManager? ActiveManager { get; private set; }
        public ConcurrentQueue<string> ReceivedUnloadRequestIds { get; } = new();
        public ConcurrentQueue<string> ReceivedCommands { get; } = new();
        public Action? OnIsConnectedCheck { get; set; }

        public void Start()
        {
            _serverPipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _serverTask = Task.Run(RunServerLoopAsync);
        }

        private async Task RunServerLoopAsync()
        {
            try
            {
                await _serverPipe!.WaitForConnectionAsync(_cts.Token);
                using var reader = new StreamReader(_serverPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                using var writer = new StreamWriter(_serverPipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true);

                var init = await reader.ReadLineAsync(_cts.Token);
                if (init is null) return;

                await writer.WriteLineAsync(JsonSerializer.Serialize(new ReadyEvent { ProtocolVersion = 1, HostProcessId = 8787 }));
                await writer.FlushAsync();

                while (!_cts.Token.IsCancellationRequested && _serverPipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (line is null) break;

                    using var doc = JsonDocument.Parse(line);
                    var type = doc.RootElement.GetProperty("type").GetString() ?? "";
                    var reqId = doc.RootElement.TryGetProperty("requestId", out var r) ? r.GetString() ?? "" : "";

                    if (type == "LoadPreview")
                    {
                        ReceivedCommands.Enqueue($"LoadPreview:{reqId}");
                        var path = doc.RootElement.GetProperty("filePath").GetString() ?? "";
                        AcquireFileLock(path);
                        await writer.WriteLineAsync(JsonSerializer.Serialize(new PreviewLoadedEvent
                        {
                            RequestId = reqId,
                            PaneId = "primary",
                            FilePath = path,
                            ElapsedMs = 3
                        }));
                        await writer.FlushAsync();
                    }
                    else if (type == "UnloadPreview")
                    {
                        ReceivedCommands.Enqueue($"UnloadPreview:{reqId}");
                        ReceivedUnloadRequestIds.Enqueue(reqId);
                        if (_sendUnloadAck)
                        {
                            if (_unloadDelayMs > 0)
                            {
                                await Task.Delay(_unloadDelayMs, _cts.Token);
                            }
                            if (_unloadAckSuccess)
                            {
                                ReleaseFileLock();
                            }
                            await writer.WriteLineAsync(JsonSerializer.Serialize(new PreviewUnloadedEvent
                            {
                                RequestId = reqId,
                                PaneId = "primary",
                                Success = _unloadAckSuccess,
                                ErrorMessage = _unloadAckError
                            }));
                            await writer.FlushAsync();
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                ReleaseFileLock();
                _serverPipe?.Dispose();
            }
        }

        private void AcquireFileLock(string path)
        {
            lock (_lockGate)
            {
                _lockedHandle?.Dispose();
                _lockedHandle = File.Exists(path)
                    ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
                    : null;
            }
        }

        internal void ReleaseFileLock()
        {
            lock (_lockGate)
            {
                _lockedHandle?.Dispose();
                _lockedHandle = null;
            }
        }

        private int _disposed;

        public async Task DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            ReleaseFileLock();
            if (_serverTask is not null)
            {
                try { await _serverTask; } catch { }
            }
            _cts.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            ReleaseFileLock();
            _cts.Dispose();
        }

        private sealed class ServerHostFactory : IPreviewHostFactory
        {
            private readonly RealPipeFileLockHostServer _owner;
            public ServerHostFactory(RealPipeFileLockHostServer owner) => _owner = owner;

            public async Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken)
            {
                var mgr = new PreviewHostProcessManager(null, _owner._pipeName, _owner._token, (_, _, _) => null);
                if (!await mgr.StartAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), cancellationToken))
                {
                    await mgr.DisposeAsync();
                    return null;
                }

                _owner.HostStartCount++;
                _owner.ActiveManager = mgr;
                return new ServerHostInstance(_owner, mgr);
            }
        }

        private sealed class ServerHostInstance : IPreviewHostInstance
        {
            private readonly RealPipeFileLockHostServer _owner;
            private readonly PreviewHostProcessManager _manager;

            public ServerHostInstance(RealPipeFileLockHostServer owner, PreviewHostProcessManager manager)
            {
                _owner = owner;
                _manager = manager;
                _manager.OnPreviewLoaded += HandleLoaded;
                _manager.OnPreviewFailed += HandleFailed;
                _manager.OnPreviewUnloaded += HandleUnloaded;
                _manager.OnDisconnected += HandleDisconnected;
            }

            public int HostProcessId => _manager.HostProcessId;
            public bool IsConnected
            {
                get
                {
                    _owner.OnIsConnectedCheck?.Invoke();
                    return _manager.IsConnected;
                }
            }
            public event Action<PreviewLoadedEvent>? PreviewLoaded;
            public event Action<PreviewFailedEvent>? PreviewFailed;
            public event Action<PreviewUnloadedEvent>? PreviewUnloaded;
            public event Action<string>? Disconnected;

            private void HandleLoaded(PreviewLoadedEvent evt) => PreviewLoaded?.Invoke(evt);
            private void HandleFailed(PreviewFailedEvent evt) => PreviewFailed?.Invoke(evt);
            private void HandleUnloaded(PreviewUnloadedEvent evt) => PreviewUnloaded?.Invoke(evt);
            private void HandleDisconnected(string reason) => Disconnected?.Invoke(reason);

            public Task<bool> EnsureAttachedAsync(string requestId, TimeSpan timeout, CancellationToken cancellationToken)
                => Task.FromResult(_manager.IsConnected);

            public Task<bool> SendLoadPreviewAsync(string paneId, string filePath, string clsid, int widthPx, int heightPx, string requestId, CancellationToken cancellationToken = default)
                => _manager.LoadPreviewAsync(paneId, filePath, clsid, widthPx, heightPx, requestId, cancellationToken);

            public Task<bool> SendUnloadPreviewAsync(string paneId, string requestId)
                => _manager.UnloadPreviewAsync(paneId, requestId);

            public Task<PreviewHostSendStatus> SendUnloadPreviewDetailedAsync(string paneId, string requestId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => _manager.UnloadPreviewDetailedAsync(paneId, requestId, timeout, cancellationToken);

            public async Task DisposeAsync()
            {
                _manager.OnPreviewLoaded -= HandleLoaded;
                _manager.OnPreviewFailed -= HandleFailed;
                _manager.OnPreviewUnloaded -= HandleUnloaded;
                _manager.OnDisconnected -= HandleDisconnected;
                // Simulate OS releasing file handles when the owned PreviewHost process terminates.
                await _manager.DisposeAsync();
                _owner.ReleaseFileLock();
            }

            public async Task<bool> DisposeAndWaitExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            {
                await DisposeAsync().ConfigureAwait(false);
                return true;
            }
        }
    }

    private sealed class StuckDisposeHostFactory : IPreviewHostFactory
    {
        private readonly TaskCompletionSource _releaseDispose = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ReleaseStuckDispose() => _releaseDispose.TrySetResult();

        public Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken)
            => Task.FromResult<IPreviewHostInstance?>(new StuckDisposeHost(_releaseDispose.Task));

        private sealed class StuckDisposeHost : IPreviewHostInstance
        {
            private readonly Task _releaseTask;
            public StuckDisposeHost(Task releaseTask) => _releaseTask = releaseTask;

            public int HostProcessId => 9999;
            public bool IsConnected => true;
            public event Action<PreviewLoadedEvent>? PreviewLoaded;
            public event Action<PreviewFailedEvent>? PreviewFailed { add { } remove { } }
            public event Action<PreviewUnloadedEvent>? PreviewUnloaded { add { } remove { } }
            public event Action<string>? Disconnected { add { } remove { } }

            public Task<bool> EnsureAttachedAsync(string requestId, TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult(true);
            public Task<bool> SendLoadPreviewAsync(string paneId, string filePath, string clsid, int widthPx, int heightPx, string requestId, CancellationToken cancellationToken = default)
            {
                PreviewLoaded?.Invoke(new PreviewLoadedEvent { RequestId = requestId, PaneId = paneId, FilePath = filePath, ElapsedMs = 1 });
                return Task.FromResult(true);
            }
            public Task<bool> SendUnloadPreviewAsync(string paneId, string requestId) => Task.FromResult(true);
            public Task<PreviewHostSendStatus> SendUnloadPreviewDetailedAsync(string paneId, string requestId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => Task.FromResult(PreviewHostSendStatus.Sent); // Never emits PreviewUnloaded
            public Task DisposeAsync() => _releaseTask;
        }
    }

    private static async Task VerifyUnloadRetryRaceBeforeRegistrationAsync(string fixturesDirectory)
    {
        // Deterministic race test for BOTH normal UnloadPreviewAsync and release EnsureUnloadedForReleaseAsync:
        // Attempt 1 times out before _sendLock -> attempt 2 passes the loop-top generation check ->
        // BEFORE PendingUnload registration, Load B starts, acquires _sendLock, sends LoadPreview(B), and completes ->
        // Attempt 2 resumes: stale UnloadPreview MUST NOT be sent after Load B!
        await VerifyUnloadRetryRaceCaseAsync(fixturesDirectory, isReleaseUnload: false);
        await VerifyUnloadRetryRaceCaseAsync(fixturesDirectory, isReleaseUnload: true);
    }

    private static async Task VerifyUnloadRetryRaceCaseAsync(string fixturesDirectory, bool isReleaseUnload)
    {
        var label = isReleaseUnload ? "release" : "normal";
        var fileA = Path.Combine(fixturesDirectory, $"unload-race-{label}-a-{Guid.NewGuid():N}.xlsx");
        var fileB = Path.Combine(fixturesDirectory, $"unload-race-{label}-b-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(fileA, "file-a");
        await File.WriteAllTextAsync(fileB, "file-b");

        using var server = new RealPipeFileLockHostServer(fileA, unloadDelayMs: 0, sendUnloadAck: true);
        server.Start();

        var coordinator = new PreviewHostSessionCoordinator(
            server.Factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 1);

        try
        {
            var loadA = await coordinator.ExecuteLoadAsync(CreateRequest($"req-race-{label}-a", 1, fileA), CancellationToken.None);
            Require(loadA.Status == PreviewHostLoadStatus.Loaded && server.ActiveManager is not null,
                $"Initial Load A ({label}) failed: {loadA.Status}");

            var sendLock = GetSendLock(server.ActiveManager!);
            await sendLock.WaitAsync();
            var lockReleased = false;
            Task<PreviewHostLoadOutcome>? loadBTask = null;

            coordinator.OnBeforeRegisterUnloadForTest = async attempt =>
            {
                if (attempt != 2)
                {
                    return;
                }

                // Deterministically release _sendLock and execute Load B to completion in the exact
                // window AFTER attempt 2's generation check and BEFORE PendingUnload registration.
                if (!lockReleased)
                {
                    lockReleased = true;
                    sendLock.Release();
                }

                loadBTask = coordinator.ExecuteLoadAsync(CreateRequest($"req-race-{label}-b", 2, fileB), CancellationToken.None);
                var loadBOutcome = await loadBTask.WaitAsync(TimeSpan.FromSeconds(3));
                Require(loadBOutcome.Status == PreviewHostLoadStatus.Loaded,
                    $"Load B ({label}) failed during retry race window: {loadBOutcome.Status} ({loadBOutcome.Reason})");
            };

            try
            {
                if (isReleaseUnload)
                {
                    var unloadOutcome = await coordinator.EnsureUnloadedForReleaseAsync(
                        "primary",
                        $"unload-race-{label}",
                        sendTimeout: TimeSpan.FromMilliseconds(50),
                        ackTimeout: TimeSpan.FromSeconds(1));
                    Require(unloadOutcome.Status == PreviewHostUnloadStatus.SupersededByNewLoad,
                        $"Release unload ({label}) expected SupersededByNewLoad, got {unloadOutcome.Status} ({unloadOutcome.Reason}).");
                }
                else
                {
                    var unloadSent = await coordinator.UnloadPreviewAsync(
                        "primary",
                        $"unload-race-{label}",
                        timeout: TimeSpan.FromMilliseconds(50));
                    Require(!unloadSent,
                        $"Normal unload ({label}) unexpectedly returned true (stale unload was sent after Load B!).");
                }
            }
            finally
            {
                coordinator.OnBeforeRegisterUnloadForTest = null;
                if (!lockReleased)
                {
                    lockReleased = true;
                    sendLock.Release();
                }
            }

            Require(loadBTask is not null && loadBTask.IsCompletedSuccessfully,
                $"Deterministic hook did not execute Load B on retry attempt 2 ({label}).");

            // Give the pipe a brief moment to flush any erroneously transmitted stale UnloadPreview.
            await Task.Delay(50);

            var commands = server.ReceivedCommands.ToArray();
            var loadBIndex = Array.FindLastIndex(commands, c => c.StartsWith($"LoadPreview:req-race-{label}-b", StringComparison.Ordinal));
            Require(loadBIndex >= 0, $"Server did not record Load B ({label}). Commands={string.Join(", ", commands)}");
            var staleUnloadsAfterLoadB = commands.Skip(loadBIndex + 1).Where(c => c.StartsWith("UnloadPreview:", StringComparison.Ordinal)).ToArray();
            Require(staleUnloadsAfterLoadB.Length == 0,
                $"Stale UnloadPreview was sent AFTER Load B ({label})! Commands={string.Join(", ", commands)}");
            Require(server.HostStartCount == 1 && coordinator.CurrentHost is { IsConnected: true },
                $"Host was unnecessarily restarted during retry race ({label}, starts={server.HostStartCount}).");
        }
        finally
        {
            await coordinator.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    private static async Task VerifyUnloadInitialConnectionCheckRaceAsync(string fixturesDirectory)
    {
        await VerifyUnloadInitialConnectionCheckCaseAsync(fixturesDirectory, isReleaseUnload: false);
        await VerifyUnloadInitialConnectionCheckCaseAsync(fixturesDirectory, isReleaseUnload: true);
    }

    private static async Task VerifyUnloadInitialConnectionCheckCaseAsync(string fixturesDirectory, bool isReleaseUnload)
    {
        var label = isReleaseUnload ? "release" : "normal";
        var fileA = Path.Combine(fixturesDirectory, $"unload-conn-race-{label}-a-{Guid.NewGuid():N}.xlsx");
        var fileB = Path.Combine(fixturesDirectory, $"unload-conn-race-{label}-b-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(fileA, "file-a");
        await File.WriteAllTextAsync(fileB, "file-b");

        using var server = new RealPipeFileLockHostServer(fileA, unloadDelayMs: 0, sendUnloadAck: true);
        server.Start();

        var coordinator = new PreviewHostSessionCoordinator(
            server.Factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 1);

        try
        {
            var loadA = await coordinator.ExecuteLoadAsync(CreateRequest($"req-conn-{label}-a", 1, fileA), CancellationToken.None);
            Require(loadA.Status == PreviewHostLoadStatus.Loaded, $"Initial Load A ({label}) failed: {loadA.Status}");

            // Arm deterministic interruption during the very first host.IsConnected check inside Unload:
            // Load B executes to completion while Unload is checking host.IsConnected.
            var armed = 1;
            PreviewHostLoadOutcome? loadBOutcome = null;
            server.OnIsConnectedCheck = () =>
            {
                if (Interlocked.Exchange(ref armed, 0) != 1)
                {
                    return;
                }

                loadBOutcome = Task.Run(() =>
                    coordinator.ExecuteLoadAsync(CreateRequest($"req-conn-{label}-b", 2, fileB), CancellationToken.None))
                    .WaitAsync(TimeSpan.FromSeconds(3))
                    .GetAwaiter()
                    .GetResult();
            };

            try
            {
                if (isReleaseUnload)
                {
                    var outcome = await coordinator.EnsureUnloadedForReleaseAsync(
                        "primary",
                        $"unload-conn-{label}",
                        sendTimeout: TimeSpan.FromSeconds(1),
                        ackTimeout: TimeSpan.FromSeconds(1));
                    Require(outcome.Status == PreviewHostUnloadStatus.SupersededByNewLoad,
                        $"Release unload ({label}) interrupted during IsConnected expected SupersededByNewLoad, got {outcome.Status} ({outcome.Reason}).");
                }
                else
                {
                    var sent = await coordinator.UnloadPreviewAsync(
                        "primary",
                        $"unload-conn-{label}",
                        timeout: TimeSpan.FromSeconds(1));
                    Require(!sent,
                        $"Normal unload ({label}) interrupted during initial IsConnected unexpectedly returned true (stale unload sent after Load B!).");
                }
            }
            finally
            {
                server.OnIsConnectedCheck = null;
            }

            Require(loadBOutcome is { Status: PreviewHostLoadStatus.Loaded },
                $"Load B ({label}) did not complete during initial IsConnected check (outcome={loadBOutcome?.Status}).");

            await Task.Delay(50);

            var commands = server.ReceivedCommands.ToArray();
            var loadBIndex = Array.FindLastIndex(commands, c => c.StartsWith($"LoadPreview:req-conn-{label}-b", StringComparison.Ordinal));
            Require(loadBIndex >= 0, $"Server did not record Load B ({label}). Commands={string.Join(", ", commands)}");
            var staleUnloadsAfterLoadB = commands.Skip(loadBIndex + 1).Where(c => c.StartsWith("UnloadPreview:", StringComparison.Ordinal)).ToArray();
            Require(staleUnloadsAfterLoadB.Length == 0,
                $"Stale UnloadPreview was sent AFTER Load B ({label}) during initial connection check! Commands={string.Join(", ", commands)}");
            Require(server.HostStartCount == 1 && coordinator.CurrentHost is { IsConnected: true },
                $"Host was unnecessarily restarted ({label}, starts={server.HostStartCount}).");
        }
        finally
        {
            await coordinator.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    private static async Task VerifyReleaseFailureStatePersistsUntilHostExitsAsync(string fixturesDirectory)
    {
        var targetFile = Path.Combine(fixturesDirectory, $"unload-persist-fail-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(targetFile, "persist-failure-state");

        var stuckFactory = new StuckDisposeHostFactory();
        var coordinator = new PreviewHostSessionCoordinator(
            stuckFactory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 0);

        try
        {
            var load = await coordinator.ExecuteLoadAsync(CreateRequest("req-persist-fail", 1, targetFile), CancellationToken.None);
            Require(load.Status == PreviewHostLoadStatus.Loaded, $"Initial load failed: {load.Status}");

            // Call #1 while host cannot terminate: MUST fail (IsReleased == false).
            var first = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-persist-1",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(60),
                hostExitTimeout: TimeSpan.FromMilliseconds(60));
            Require(!first.IsReleased && first.Status == PreviewHostUnloadStatus.Failed,
                $"1st release call on un-terminable host expected Failed/IsReleased=false, got {first.Status} (IsReleased={first.IsReleased}, reason={first.Reason}).");

            // Call #2 immediately afterwards while host STILL cannot terminate:
            // MUST NOT falsely succeed with NoActiveHost; MUST still return Failed/IsReleased=false!
            var second = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-persist-2",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(60),
                hostExitTimeout: TimeSpan.FromMilliseconds(60));
            Require(!second.IsReleased && second.Status == PreviewHostUnloadStatus.Failed,
                $"2nd consecutive release call on un-terminable host falsely succeeded: status={second.Status}, IsReleased={second.IsReleased}, reason={second.Reason}.");

            // Now allow the stuck host to exit: next release call MUST confirm termination and recover cleanly!
            stuckFactory.ReleaseStuckDispose();
            var third = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-persist-3",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(60),
                hostExitTimeout: TimeSpan.FromSeconds(2));
            Require(third.IsReleased && third.Status == PreviewHostUnloadStatus.ReleasedByHostTermination,
                $"3rd release call after host exit did not recover cleanly: status={third.Status}, IsReleased={third.IsReleased}, reason={third.Reason}.");

            // Subsequent call with no active host and no unconfirmed hosts returns NoActiveHost.
            var fourth = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-persist-4",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(60),
                hostExitTimeout: TimeSpan.FromSeconds(2));
            Require(fourth.IsReleased && fourth.Status == PreviewHostUnloadStatus.NoActiveHost,
                $"4th release call after recovery expected NoActiveHost, got {fourth.Status} ({fourth.Reason}).");
        }
        finally
        {
            stuckFactory.ReleaseStuckDispose();
            await coordinator.DisposeAsync();
        }
    }

    private static async Task VerifyShellSessionUnloadExceptionTriggersFallbackAsync(string fixturesDirectory)
    {
        // Part 1: Direct ShellPreviewSession.Unload() exception check (must NOT report Success == true).
        using (var session = new FileKakari.PreviewHost.ShellPreviewSession())
        {
            var throwingHandler = new ThrowingPreviewHandler();
            typeof(FileKakari.PreviewHost.ShellPreviewSession)
                .GetField("_currentHandler", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(session, throwingHandler);
            typeof(FileKakari.PreviewHost.ShellPreviewSession)
                .GetField("_currentFilePath", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(session, "dummy.xlsx");

            var result = session.Unload("req-handler-throw");
            Require(!result.Success && !string.IsNullOrWhiteSpace(result.ErrorMessage),
                $"ShellPreviewSession.Unload() hid handler exception as success (Success={result.Success}, Error='{result.ErrorMessage}').");
            Require(!session.HasActiveSession && string.IsNullOrEmpty(session.CurrentFilePath),
                "ShellPreviewSession.Unload() did not clear session fields after handler exception.");
        }

        // Part 2: End-to-end real NamedPipe check when PreviewUnloaded reports Success=false:
        // Coordinator MUST NOT accept it as UnloadedAckReceived; it must fall back to host termination and release the file lock.
        var targetFile = Path.Combine(fixturesDirectory, $"unload-handler-err-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(targetFile, "preview-handler-unload-error");

        using var server = new RealPipeFileLockHostServer(
            targetFile,
            unloadDelayMs: 0,
            sendUnloadAck: true,
            unloadAckSuccess: false,
            unloadAckError: "HandlerUnload failed: simulated COM error");
        server.Start();

        var coordinator = new PreviewHostSessionCoordinator(
            server.Factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 0);

        try
        {
            var load = await coordinator.ExecuteLoadAsync(CreateRequest("req-handler-err", 1, targetFile), CancellationToken.None);
            Require(load.Status == PreviewHostLoadStatus.Loaded, $"Initial load failed: {load.Status}");
            Require(!CanOpenExclusive(targetFile), "Test setup expected file to be locked while previewed.");

            var outcome = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-handler-err-1",
                sendTimeout: TimeSpan.FromSeconds(1),
                ackTimeout: TimeSpan.FromSeconds(1),
                hostExitTimeout: TimeSpan.FromSeconds(2));

            Require(outcome.Status == PreviewHostUnloadStatus.ReleasedByHostTermination && outcome.IsReleased,
                $"Expected ReleasedByHostTermination fallback on PreviewUnloaded(Success=false), got {outcome.Status} ({outcome.Reason}).");
            Require(outcome.Reason.Contains("preview-unload-handler-failed", StringComparison.Ordinal),
                $"Expected failure reason to retain unload handler failure context, got '{outcome.Reason}'.");
            Require(coordinator.CurrentHost is null, "Broken host was not detached after PreviewUnloaded(Success=false) fallback.");
            Require(CanOpenExclusive(targetFile), "File remained locked after fallback host termination.");
            File.Delete(targetFile);
            Require(!File.Exists(targetFile), "File could not be deleted after fallback host termination.");
        }
        finally
        {
            await coordinator.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    private sealed class ThrowingPreviewHandler : FileKakari.PreviewHost.NativeMethods.IPreviewHandler
    {
        public void SetWindow(IntPtr hwnd, ref FileKakari.PreviewHost.NativeMethods.RECT rect) { }
        public void SetRect(ref FileKakari.PreviewHost.NativeMethods.RECT rect) { }
        public void DoPreview() { }
        public void Unload() => throw new System.Runtime.InteropServices.COMException("Simulated COM Unload failure", unchecked((int)0x80004005));
        public void SetFocus() { }
        public void QueryFocus(out IntPtr phwnd) => phwnd = IntPtr.Zero;
        public void TranslateAccelerator(ref FileKakari.PreviewHost.NativeMethods.MSG pmsg) { }
    }

    private static async Task VerifyConcurrentReleaseWhileHostTerminatingAsync(string fixturesDirectory)
    {
        var targetFile = Path.Combine(fixturesDirectory, $"unload-concurrent-term-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(targetFile, "concurrent-termination");

        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new ControlledExitHostFactory(
            pid: 42001,
            unloadStatus: PreviewHostSendStatus.Sent,
            onDisposeStarted: () => disposeEntered.TrySetResult(),
            disposeGateTask: allowExit.Task);

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 0);

        try
        {
            var load = await coordinator.ExecuteLoadAsync(CreateRequest("req-conc-term", 1, targetFile), CancellationToken.None);
            Require(load.Status == PreviewHostLoadStatus.Loaded, $"Initial load failed: {load.Status}");

            // Release #1 times out waiting for ack and enters host termination (DisposeAndWaitExitAsync).
            var release1Task = coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-conc-1",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(50),
                hostExitTimeout: TimeSpan.FromSeconds(3));

            await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // While Release #1 is still awaiting host exit (after detaching _currentHost),
            // concurrent Release #2 MUST NOT falsely succeed with NoActiveHost.
            var release2 = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-conc-2",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(50),
                hostExitTimeout: TimeSpan.FromMilliseconds(60));
            Require(!release2.IsReleased && release2.Status == PreviewHostUnloadStatus.Failed,
                $"Concurrent release while host was terminating falsely succeeded: status={release2.Status}, IsReleased={release2.IsReleased}, reason={release2.Reason}.");

            // Now allow host exit to finish: Release #1 confirms termination and removes host from tracking.
            allowExit.TrySetResult();
            var release1 = await release1Task.WaitAsync(TimeSpan.FromSeconds(2));
            Require(release1.IsReleased && release1.Status == PreviewHostUnloadStatus.ReleasedByHostTermination,
                $"Release #1 did not confirm termination after host exited: status={release1.Status}, reason={release1.Reason}.");

            // After confirmed exit, subsequent release sees NoActiveHost (host was removed from tracking).
            var release3 = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-conc-3",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(50),
                hostExitTimeout: TimeSpan.FromSeconds(1));
            Require(release3.IsReleased && release3.Status == PreviewHostUnloadStatus.NoActiveHost,
                $"Post-exit release expected NoActiveHost, got {release3.Status} ({release3.Reason}).");
        }
        finally
        {
            allowExit.TrySetResult();
            await coordinator.DisposeAsync();
        }
    }

    private static async Task VerifyNormalUnloadFailureTracksUnconfirmedHostAsync(string fixturesDirectory)
    {
        var targetFile = Path.Combine(fixturesDirectory, $"unload-normal-fail-{Guid.NewGuid():N}.xlsx");
        await File.WriteAllTextAsync(targetFile, "normal-unload-comm-fail");

        var canExit = false;
        var factory = new ControlledExitHostFactory(
            pid: 42002,
            unloadStatus: PreviewHostSendStatus.TimedOutDuringWrite,
            canConfirmExit: () => Volatile.Read(ref canExit));

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 0);

        try
        {
            var load = await coordinator.ExecuteLoadAsync(CreateRequest("req-norm-fail", 1, targetFile), CancellationToken.None);
            Require(load.Status == PreviewHostLoadStatus.Loaded, $"Initial load failed: {load.Status}");

            // Normal UnloadPreviewAsync encounters write timeout -> invalidates host.
            // Host fails exit confirmation, so it MUST remain tracked.
            var unloadSent = await coordinator.UnloadPreviewAsync("primary", "unload-norm-1", timeout: TimeSpan.FromMilliseconds(200));
            Require(!unloadSent, "Expected UnloadPreviewAsync to return false on TimedOutDuringWrite.");

            // Subsequent release request MUST NOT falsely succeed with NoActiveHost while invalidated host has not exited!
            var releaseWhileAlive = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-norm-rel-1",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(50),
                hostExitTimeout: TimeSpan.FromMilliseconds(80));
            Require(!releaseWhileAlive.IsReleased && releaseWhileAlive.Status == PreviewHostUnloadStatus.Failed,
                $"Release after normal unload comm-failure falsely succeeded while host exit was unconfirmed: status={releaseWhileAlive.Status}, reason={releaseWhileAlive.Reason}.");

            // Once the invalidated host confirms exit, release recovers cleanly and untracks it.
            Volatile.Write(ref canExit, true);
            var releaseAfterExit = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-norm-rel-2",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(50),
                hostExitTimeout: TimeSpan.FromSeconds(1));
            Require(releaseAfterExit.IsReleased && releaseAfterExit.Status == PreviewHostUnloadStatus.ReleasedByHostTermination,
                $"Release after invalidated host exited expected ReleasedByHostTermination, got {releaseAfterExit.Status} ({releaseAfterExit.Reason}).");

            var releaseFinal = await coordinator.EnsureUnloadedForReleaseAsync(
                "primary",
                "unload-norm-rel-3",
                sendTimeout: TimeSpan.FromMilliseconds(200),
                ackTimeout: TimeSpan.FromMilliseconds(50),
                hostExitTimeout: TimeSpan.FromSeconds(1));
            Require(releaseFinal.IsReleased && releaseFinal.Status == PreviewHostUnloadStatus.NoActiveHost,
                $"Final release expected NoActiveHost after host untracked, got {releaseFinal.Status} ({releaseFinal.Reason}).");
        }
        finally
        {
            Volatile.Write(ref canExit, true);
            await coordinator.DisposeAsync();
        }
    }

    private static async Task VerifyAsyncClearPreservesNewerPreviewStateAsync(string fixturesDirectory)
    {
        var fileA = Path.Combine(fixturesDirectory, $"async-clear-a-{Guid.NewGuid():N}.xlsx");
        var fileB = Path.Combine(fixturesDirectory, $"async-clear-b-{Guid.NewGuid():N}.pdf");
        await File.WriteAllTextAsync(fileA, "file-a");
        await File.WriteAllTextAsync(fileB, "file-b");

        // Scenario 1: Host A is awaiting termination in EnsureUnloadedForReleaseAsync while Preview B starts
        // and loads on Host B. When Host A finishes exiting, B's WebView, path, owner, and display state MUST remain intact.
        var hostADisposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowHostAExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SequentialHostFactory(
            () => new ControlledExitHostFactory(
                pid: 43001,
                unloadStatus: PreviewHostSendStatus.Sent,
                onDisposeStarted: () => hostADisposeEntered.TrySetResult(),
                disposeGateTask: allowHostAExit.Task).CreateAndStartAsync(CancellationToken.None),
            () => new ControlledExitHostFactory(
                pid: 43002,
                unloadStatus: PreviewHostSendStatus.Sent).CreateAndStartAsync(CancellationToken.None));

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 0);

        try
        {
            var previewGeneration = 1;
            string? currentPath = fileA;
            string? ownerSessionId = "session-A";
            string? webViewUri = "file:///A";
            string displayState = "Displayed:A";
            var webViewClearCount = 0;

            var loadA = await coordinator.ExecuteLoadAsync(CreateRequest("req-clear-a", 1, fileA), CancellationToken.None);
            Require(loadA.Status == PreviewHostLoadStatus.Loaded && loadA.HostProcessId == 43001,
                $"Initial Load A failed: status={loadA.Status}, pid={loadA.HostProcessId}");

            // Simulate CancelPreviewLoad() + CancelAndClearPreviewAsync("delete-target", failOnShellHostDisposeFailure: true)
            var clearGeneration = Interlocked.Increment(ref previewGeneration);
            var clearTask = PreviewAsyncClearRunner.ExecuteAsync(
                clearGeneration,
                () => Volatile.Read(ref previewGeneration),
                async () =>
                {
                    var outcome = await coordinator.EnsureUnloadedForReleaseAsync(
                        "primary",
                        "unload-clear-a",
                        sendTimeout: TimeSpan.FromMilliseconds(200),
                        ackTimeout: TimeSpan.FromMilliseconds(50),
                        hostExitTimeout: TimeSpan.FromSeconds(3));
                    Require(outcome.IsReleased, $"Host A release unexpectedly failed: {outcome.Status} ({outcome.Reason})");
                },
                () =>
                {
                    Interlocked.Increment(ref webViewClearCount);
                    webViewUri = null;
                    return Task.CompletedTask;
                },
                () =>
                {
                    currentPath = null;
                    ownerSessionId = null;
                    displayState = "Disposed";
                });

            // Wait until Host A is detached and awaiting termination.
            await hostADisposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // While Host A is STILL terminating, start Preview B (new generation, new WebView/path/owner/display state, Host B loaded).
            var genB = Interlocked.Increment(ref previewGeneration);
            currentPath = fileB;
            ownerSessionId = "session-B";
            webViewUri = "file:///B.pdf";
            displayState = "Displayed:B";

            var loadB = await coordinator.ExecuteLoadAsync(CreateRequest("req-clear-b", genB, fileB), CancellationToken.None);
            Require(loadB.Status == PreviewHostLoadStatus.Loaded && loadB.HostProcessId == 43002,
                $"Load B while Host A terminating failed: status={loadB.Status}, pid={loadB.HostProcessId}");

            // Allow Host A to finish exiting so the stale CancelAndClearPreviewAsync resumes.
            allowHostAExit.TrySetResult();
            var completedClear = await clearTask.WaitAsync(TimeSpan.FromSeconds(2));

            Require(!completedClear, "Stale CancelAndClearPreviewAsync should report skipped (false) when generation advanced.");
            Require(Volatile.Read(ref webViewClearCount) == 0 && webViewUri == "file:///B.pdf",
                $"Stale async clear wiped newer Preview B WebView (clearCount={webViewClearCount}, uri={webViewUri ?? "null"}).");
            Require(currentPath == fileB, $"Stale async clear wiped newer Preview B path (currentPath={currentPath ?? "null"}).");
            Require(ownerSessionId == "session-B", $"Stale async clear wiped newer Preview B owner (owner={ownerSessionId ?? "null"}).");
            Require(displayState == "Displayed:B", $"Stale async clear corrupted newer Preview B display state (state={displayState}).");
            Require(coordinator.CurrentHost is { HostProcessId: 43002, IsConnected: true },
                $"Host B did not remain active after Host A finished exiting (currentPid={coordinator.CurrentHost?.HostProcessId ?? 0}).");

            // Scenario 2: Preview B starts during ClearWebViewAsync (no host release wait) -> post-WebView state reset must be skipped.
            var gen2 = Interlocked.Increment(ref previewGeneration);
            var webViewEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWebView = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clearTask2 = PreviewAsyncClearRunner.ExecuteAsync(
                gen2,
                () => Volatile.Read(ref previewGeneration),
                ensureHostUnloadedAsync: null,
                async () =>
                {
                    webViewEntered.TrySetResult();
                    await releaseWebView.Task;
                },
                () =>
                {
                    currentPath = null;
                    ownerSessionId = null;
                    displayState = "Disposed";
                });
            await webViewEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Interlocked.Increment(ref previewGeneration);
            currentPath = fileB;
            ownerSessionId = "session-B2";
            displayState = "Displayed:B2";
            releaseWebView.TrySetResult();
            var completedClear2 = await clearTask2.WaitAsync(TimeSpan.FromSeconds(2));
            Require(!completedClear2 && currentPath == fileB && ownerSessionId == "session-B2" && displayState == "Displayed:B2",
                $"Stale post-WebView cleanup overwrote newer preview state (completed={completedClear2}, path={currentPath}, owner={ownerSessionId}, state={displayState}).");

            // Scenario 3: Uninterrupted clear still clears WebView, path, owner, and display state normally.
            var gen3 = Interlocked.Increment(ref previewGeneration);
            var uninterruptedWebViewCleared = false;
            var completedClear3 = await PreviewAsyncClearRunner.ExecuteAsync(
                gen3,
                () => Volatile.Read(ref previewGeneration),
                ensureHostUnloadedAsync: null,
                () =>
                {
                    uninterruptedWebViewCleared = true;
                    return Task.CompletedTask;
                },
                () =>
                {
                    currentPath = null;
                    ownerSessionId = null;
                    displayState = "Disposed";
                });
            Require(completedClear3 && uninterruptedWebViewCleared && currentPath is null && ownerSessionId is null && displayState == "Disposed",
                $"Uninterrupted clear did not clear preview state cleanly (completed={completedClear3}, wv={uninterruptedWebViewCleared}, path={currentPath}, owner={ownerSessionId}, state={displayState}).");
        }
        finally
        {
            allowHostAExit.TrySetResult();
            await coordinator.DisposeAsync();
        }
    }

    private sealed class SequentialHostFactory : IPreviewHostFactory
    {
        private readonly Queue<Func<Task<IPreviewHostInstance?>>> _creators;
        public SequentialHostFactory(params Func<Task<IPreviewHostInstance?>>[] creators)
            => _creators = new Queue<Func<Task<IPreviewHostInstance?>>>(creators);

        public Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken)
            => _creators.Count > 0 ? _creators.Dequeue().Invoke() : Task.FromResult<IPreviewHostInstance?>(null);
    }

    private static async Task VerifyClearWebViewStopOwnershipGuardAsync()
    {
        // Case 1: New WebView navigation starts while media stop JS is awaiting -> Stop() MUST NOT be called.
        var currentReqId = "req-video-A";
        var navGen = 1;
        var staleStopCalls = 0;
        var jsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishJs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var clearReqId = currentReqId;
        var clearNavGen = navGen;
        var staleStopTask = FileKakari.MainWindow.StopWebViewMediaIfOwnerAsync(
            async () =>
            {
                jsStarted.TrySetResult();
                await finishJs.Task;
            },
            TimeSpan.FromSeconds(2),
            () => clearNavGen == Volatile.Read(ref navGen) && string.Equals(clearReqId, currentReqId, StringComparison.Ordinal),
            () => Interlocked.Increment(ref staleStopCalls));

        await jsStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Transition to new WebView preview B while A's stop JS is still in flight.
        Interlocked.Increment(ref navGen);
        currentReqId = "req-pdf-B";
        finishJs.TrySetResult();

        var staleStopped = await staleStopTask.WaitAsync(TimeSpan.FromSeconds(2));
        Require(!staleStopped && Volatile.Read(ref staleStopCalls) == 0,
            $"Stale ClearWebViewAsync called CoreWebView2.Stop() after new navigation started (stopped={staleStopped}, calls={staleStopCalls}).");

        // Case 2: Timeout during media stop JS after new navigation started -> Stop() MUST NOT be called.
        var timeoutStaleStopCalls = 0;
        var timeoutClearGen = Volatile.Read(ref navGen);
        var timeoutClearReq = currentReqId;
        var neverCompletingJs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutStaleTask = FileKakari.MainWindow.StopWebViewMediaIfOwnerAsync(
            () => neverCompletingJs.Task,
            TimeSpan.FromMilliseconds(50),
            () => timeoutClearGen == Volatile.Read(ref navGen) && string.Equals(timeoutClearReq, currentReqId, StringComparison.Ordinal),
            () => Interlocked.Increment(ref timeoutStaleStopCalls));

        Interlocked.Increment(ref navGen);
        currentReqId = "req-pdf-C";
        var timeoutStaleStopped = await timeoutStaleTask.WaitAsync(TimeSpan.FromSeconds(2));
        Require(!timeoutStaleStopped && Volatile.Read(ref timeoutStaleStopCalls) == 0,
            $"Timed-out stale ClearWebViewAsync called CoreWebView2.Stop() after owner changed (stopped={timeoutStaleStopped}, calls={timeoutStaleStopCalls}).");

        // Case 3: Normal media stop while still owner -> Stop() MUST be called once.
        var normalStopCalls = 0;
        var normalClearGen = Volatile.Read(ref navGen);
        var normalClearReq = currentReqId;
        var normalStopped = await FileKakari.MainWindow.StopWebViewMediaIfOwnerAsync(
            () => Task.CompletedTask,
            TimeSpan.FromSeconds(2),
            () => normalClearGen == Volatile.Read(ref navGen) && string.Equals(normalClearReq, currentReqId, StringComparison.Ordinal),
            () => Interlocked.Increment(ref normalStopCalls));
        Require(normalStopped && Volatile.Read(ref normalStopCalls) == 1,
            $"Normal media stop did not call CoreWebView2.Stop() once (stopped={normalStopped}, calls={normalStopCalls}).");

        // Case 4: Timeout during media stop JS while still owner -> Stop() MUST still be called once.
        var timeoutOwnerStopCalls = 0;
        var timeoutErrorLogged = false;
        var timeoutOwnerStopped = await FileKakari.MainWindow.StopWebViewMediaIfOwnerAsync(
            () => neverCompletingJs.Task,
            TimeSpan.FromMilliseconds(50),
            () => normalClearGen == Volatile.Read(ref navGen) && string.Equals(normalClearReq, currentReqId, StringComparison.Ordinal),
            () => Interlocked.Increment(ref timeoutOwnerStopCalls),
            msg => { if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)) timeoutErrorLogged = true; });
        Require(timeoutOwnerStopped && Volatile.Read(ref timeoutOwnerStopCalls) == 1 && timeoutErrorLogged,
            $"Timed-out media stop while still owner did not execute Stop() (stopped={timeoutOwnerStopped}, calls={timeoutOwnerStopCalls}, logged={timeoutErrorLogged}).");
    }

    private sealed class ControlledExitHostFactory : IPreviewHostFactory
    {
        private readonly int _pid;
        private readonly PreviewHostSendStatus _unloadStatus;
        private readonly Action? _onDisposeStarted;
        private readonly Task? _disposeGateTask;
        private readonly Func<bool>? _canConfirmExit;

        public ControlledExitHostFactory(
            int pid,
            PreviewHostSendStatus unloadStatus,
            Action? onDisposeStarted = null,
            Task? disposeGateTask = null,
            Func<bool>? canConfirmExit = null)
        {
            _pid = pid;
            _unloadStatus = unloadStatus;
            _onDisposeStarted = onDisposeStarted;
            _disposeGateTask = disposeGateTask;
            _canConfirmExit = canConfirmExit;
        }

        public Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken)
            => Task.FromResult<IPreviewHostInstance?>(new ControlledExitHost(_pid, _unloadStatus, _onDisposeStarted, _disposeGateTask, _canConfirmExit));

        private sealed class ControlledExitHost : IPreviewHostInstance
        {
            private readonly PreviewHostSendStatus _unloadStatus;
            private readonly Action? _onDisposeStarted;
            private readonly Task? _disposeGateTask;
            private readonly Func<bool>? _canConfirmExit;

            public ControlledExitHost(
                int pid,
                PreviewHostSendStatus unloadStatus,
                Action? onDisposeStarted,
                Task? disposeGateTask,
                Func<bool>? canConfirmExit)
            {
                HostProcessId = pid;
                _unloadStatus = unloadStatus;
                _onDisposeStarted = onDisposeStarted;
                _disposeGateTask = disposeGateTask;
                _canConfirmExit = canConfirmExit;
            }

            public int HostProcessId { get; }
            public bool IsConnected { get; private set; } = true;
            public event Action<PreviewLoadedEvent>? PreviewLoaded;
            public event Action<PreviewFailedEvent>? PreviewFailed { add { } remove { } }
            public event Action<PreviewUnloadedEvent>? PreviewUnloaded { add { } remove { } }
            public event Action<string>? Disconnected { add { } remove { } }

            public Task<bool> EnsureAttachedAsync(string requestId, TimeSpan timeout, CancellationToken cancellationToken)
                => Task.FromResult(IsConnected);

            public Task<bool> SendLoadPreviewAsync(string paneId, string filePath, string clsid, int widthPx, int heightPx, string requestId, CancellationToken cancellationToken = default)
            {
                PreviewLoaded?.Invoke(new PreviewLoadedEvent { RequestId = requestId, PaneId = paneId, FilePath = filePath, ElapsedMs = 1 });
                return Task.FromResult(true);
            }

            public Task<bool> SendUnloadPreviewAsync(string paneId, string requestId)
                => Task.FromResult(_unloadStatus == PreviewHostSendStatus.Sent);

            public Task<PreviewHostSendStatus> SendUnloadPreviewDetailedAsync(string paneId, string requestId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => Task.FromResult(_unloadStatus);

            public Task DisposeAsync()
            {
                IsConnected = false;
                _onDisposeStarted?.Invoke();
                return _disposeGateTask ?? Task.CompletedTask;
            }

            public async Task<bool> DisposeAndWaitExitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
            {
                IsConnected = false;
                _onDisposeStarted?.Invoke();
                if (_disposeGateTask is not null)
                {
                    try
                    {
                        await _disposeGateTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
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

                return _canConfirmExit?.Invoke() ?? true;
            }
        }
    }

    private static async Task VerifyProcessManagerStrictExitConfirmationAsync()
    {
        // Case 1: Real unstarted Process throws InvalidOperationException on HasExited/Kill/WaitForExit.
        // CleanupResourcesInBackground completing must NOT be treated as confirmed process exit.
        var unstartedMgr = new PreviewHostProcessManager(null, $"FileKakari.TestExitCheck.{Guid.NewGuid():N}", "token-exit", (_, _, _) => null);
        using var unstartedProcess = new Process();
        typeof(PreviewHostProcessManager)
            .GetField("_process", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(unstartedMgr, unstartedProcess);

        var unstartedExited = await unstartedMgr.DisposeAndWaitExitAsync(TimeSpan.FromSeconds(2));
        Require(!unstartedExited, "PreviewHostProcessManager treated HasExited/exit-check exception as confirmed exit (returned true).");

        // Case 2: Kill() throws exception (e.g., Access Denied) while process is still alive -> MUST return false.
        var killFailProcess = new FakeManagedHostProcess(pid: 41001)
        {
            HasExitedFunc = () => false,
            WaitForExitFunc = _ => false,
            KillAction = () => throw new System.ComponentModel.Win32Exception(5, "Access is denied")
        };
        var killFailMgr = new PreviewHostProcessManager(null, $"FileKakari.TestKillFail.{Guid.NewGuid():N}", "token-kill-fail", (_, _, _) => null, killFailProcess);
        var killFailResult = await killFailMgr.DisposeAndWaitExitAsync(TimeSpan.FromSeconds(2));
        Require(!killFailResult, "Kill() failure was erroneously treated as confirmed exit.");
        Require(killFailProcess.KillCallCount == 1 && !killFailProcess.Disposed,
            $"Expected 1 Kill() attempt and unconfirmed process retained (kills={killFailProcess.KillCallCount}, disposed={killFailProcess.Disposed}).");

        // Case 3: WaitForExit fails (returns false) even after Kill() -> MUST return false, then recover when process exits later.
        var eventuallyExits = false;
        var waitFailProcess = new FakeManagedHostProcess(pid: 41002)
        {
            HasExitedFunc = () => Volatile.Read(ref eventuallyExits),
            WaitForExitFunc = _ => Volatile.Read(ref eventuallyExits),
            KillAction = () => { }
        };
        var waitFailMgr = new PreviewHostProcessManager(null, $"FileKakari.TestWaitFail.{Guid.NewGuid():N}", "token-wait-fail", (_, _, _) => null, waitFailProcess);
        var waitFailResult1 = await waitFailMgr.DisposeAndWaitExitAsync(TimeSpan.FromSeconds(2));
        Require(!waitFailResult1 && !waitFailProcess.Disposed,
            $"WaitForExit failure was erroneously treated as confirmed exit (result={waitFailResult1}, disposed={waitFailProcess.Disposed}).");

        // Second check while still alive must still return false.
        var waitFailResult2 = await waitFailMgr.DisposeAndWaitExitAsync(TimeSpan.FromSeconds(2));
        Require(!waitFailResult2, "Repeated check on still-running process erroneously returned true.");

        // Once the process actually exits, next check confirms exit and disposes the handle.
        Volatile.Write(ref eventuallyExits, true);
        var waitRecoveredResult = await waitFailMgr.DisposeAndWaitExitAsync(TimeSpan.FromSeconds(2));
        Require(waitRecoveredResult && waitFailProcess.Disposed,
            $"Process exit recovery failed (result={waitRecoveredResult}, disposed={waitFailProcess.Disposed}).");

        // Case 4: HasExited throws exception after WaitForExit -> MUST return false.
        var hasExitedThrowsCalls = 0;
        var exitCheckErrorProcess = new FakeManagedHostProcess(pid: 41003)
        {
            HasExitedFunc = () =>
            {
                if (Interlocked.Increment(ref hasExitedThrowsCalls) >= 2)
                {
                    throw new InvalidOperationException("simulated-exit-check-failure");
                }
                return false;
            },
            WaitForExitFunc = _ => true,
            KillAction = () => { }
        };
        var exitCheckErrMgr = new PreviewHostProcessManager(null, $"FileKakari.TestExitErr.{Guid.NewGuid():N}", "token-exit-err", (_, _, _) => null, exitCheckErrorProcess);
        var exitCheckErrResult = await exitCheckErrMgr.DisposeAndWaitExitAsync(TimeSpan.FromSeconds(2));
        Require(!exitCheckErrResult, "HasExited exception after WaitForExit was erroneously treated as confirmed exit.");

        // Case 5: Concurrent Dispose / DisposeAsync / DisposeAndWaitExitAsync must share the exact same exit-confirmation Task.
        using var waitEntered = new ManualResetEventSlim(false);
        using var allowExit = new ManualResetEventSlim(false);
        var concurrentExited = false;
        var concurrentProcess = new FakeManagedHostProcess(pid: 41004)
        {
            HasExitedFunc = () => Volatile.Read(ref concurrentExited),
            WaitForExitFunc = _ =>
            {
                waitEntered.Set();
                allowExit.Wait(TimeSpan.FromSeconds(3));
                Volatile.Write(ref concurrentExited, true);
                return true;
            },
            KillAction = () => { }
        };
        var concurrentMgr = new PreviewHostProcessManager(null, $"FileKakari.TestConcurrentDispose.{Guid.NewGuid():N}", "token-concurrent", (_, _, _) => null, concurrentProcess);

        // Hammer concurrent Dispose() and DisposeAsync() from multiple threads simultaneously.
        using var startBarrier = new Barrier(6);
        var tasks = new Task[6];
        var returnedDisposeTasks = new Task[5];
        tasks[0] = Task.Run(() =>
        {
            startBarrier.SignalAndWait();
            concurrentMgr.Dispose();
        });
        for (var i = 0; i < 5; i++)
        {
            var idx = i;
            tasks[i + 1] = Task.Run(() =>
            {
                startBarrier.SignalAndWait();
                returnedDisposeTasks[idx] = concurrentMgr.DisposeAsync();
            });
        }
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2));
        Require(waitEntered.Wait(TimeSpan.FromSeconds(2)), "Cleanup task never entered WaitForExit.");

        // Every concurrent caller must have received the EXACT same shared Task instance, and it must still be running!
        for (var i = 1; i < returnedDisposeTasks.Length; i++)
        {
            Require(ReferenceEquals(returnedDisposeTasks[0], returnedDisposeTasks[i]),
                $"Concurrent DisposeAsync returned distinct task instances (index {i}).");
        }
        Require(!returnedDisposeTasks[0].IsCompleted,
            "Concurrent DisposeAsync returned an already-completed task before process exit finished.");

        // Calling DisposeAndWaitExitAsync concurrently must wait until exit actually finishes, not return early.
        var waitExitTask = concurrentMgr.DisposeAndWaitExitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(40);
        Require(!waitExitTask.IsCompleted, "DisposeAndWaitExitAsync returned before the shared exit-confirmation task finished.");

        allowExit.Set();
        var concurrentConfirmed = await waitExitTask.WaitAsync(TimeSpan.FromSeconds(2));
        await returnedDisposeTasks[0].WaitAsync(TimeSpan.FromSeconds(2));
        Require(concurrentConfirmed && concurrentProcess.Disposed && concurrentProcess.KillCallCount == 0,
            $"Concurrent dispose did not confirm graceful exit cleanly (confirmed={concurrentConfirmed}, disposed={concurrentProcess.Disposed}, kills={concurrentProcess.KillCallCount}).");
    }

    private sealed class FakeManagedHostProcess : IManagedHostProcess
    {
        private int _killCallCount;
        public FakeManagedHostProcess(int pid) => Id = pid;

        public int Id { get; }
        public bool Disposed { get; private set; }
        public int KillCallCount => Volatile.Read(ref _killCallCount);
        public Func<bool> HasExitedFunc { get; set; } = () => true;
        public Func<int, bool> WaitForExitFunc { get; set; } = _ => true;
        public Action KillAction { get; set; } = () => { };

        public bool HasExited => HasExitedFunc();
        public bool WaitForExit(int milliseconds) => WaitForExitFunc(milliseconds);
        public void Kill()
        {
            Interlocked.Increment(ref _killCallCount);
            KillAction();
        }
        public void Dispose() => Disposed = true;
    }
}
