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

internal static class PreviewHostAuxiliaryIpcChecks
{
    public static async Task RunAllAsync(Func<string, Func<Task>, Task> checkAsync)
    {
        await checkAsync("aux-ipc-send-lock-timeout-preserves-healthy-host", VerifySendLockTimeoutAndFaultDistinctionAsync);
        await checkAsync("aux-ipc-resize-failure-allows-same-size-retry-without-infinite-loop", VerifyResizeFailureAndSameSizeRetryAsync);
        await checkAsync("aux-ipc-resize-coalesces-latest-and-blocks-stale-overwrite", VerifyResizeCoalescingAndStaleOverwritePreventionAsync);
        await checkAsync("aux-ipc-show-hide-rapid-toggle-coalesces-and-preserves-order", VerifyShowHideRapidToggleAsync);
        await checkAsync("aux-ipc-host-swap-isolates-old-requests", VerifyHostSwapIsolatesOldRequestsAsync);
        await checkAsync("aux-ipc-write-fault-recovers-on-next-load-and-unload-releases-host", VerifyWriteFaultRecoveryAndUnloadHandlingAsync);
        await checkAsync("aux-ipc-normal-operations-never-restart-host", VerifyNormalAuxiliaryOperationsNoRestartAsync);
        await checkAsync("aux-ipc-visibility-preserved-after-reset", VerifyVisibilityPreservedAfterResetAsync);
        await checkAsync("aux-ipc-resize-preserved-after-reset", VerifyResizePreservedAfterResetAsync);
        await checkAsync("aux-ipc-resize-exception-on-stale-epoch-preserves-new-pending", VerifyResizeExceptionOnStaleEpochPreservesNewPendingAsync);
        await checkAsync("aux-ipc-visibility-exception-on-stale-epoch-preserves-new-pending", VerifyVisibilityExceptionOnStaleEpochPreservesNewPendingAsync);
    }

    private static async Task VerifySendLockTimeoutAndFaultDistinctionAsync()
    {
        var pipeName = $"FileKakari.TestAuxTimeout.{Guid.NewGuid():N}";
        var closePipeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await serverPipe.WaitForConnectionAsync();
                using var reader = new StreamReader(serverPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                using var writer = new StreamWriter(serverPipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true);
                _ = await reader.ReadLineAsync(); // Initialize
                await writer.WriteLineAsync(JsonSerializer.Serialize(new ReadyEvent { ProtocolVersion = 1, HostProcessId = 8181 }));
                await writer.FlushAsync();

                // Read exactly one post-lock-release Show command, then stop reading so the subsequent write stalls in-flight.
                _ = await reader.ReadLineAsync();
                await closePipeTcs.Task;
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                serverPipe.Dispose();
            }
        });

        var disconnectCount = 0;
        var disconnectReason = "";
        var mgr = new PreviewHostProcessManager(null, pipeName, "token-aux-timeout", (_, _, _) => null);
        mgr.OnDisconnected += reason =>
        {
            disconnectReason = reason;
            Interlocked.Increment(ref disconnectCount);
        };

        try
        {
            var started = await mgr.StartAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
            Require(started && mgr.IsConnected, "Manager failed to connect for auxiliary IPC timeout test.");

            var sendLock = (SemaphoreSlim)typeof(PreviewHostProcessManager).GetField("_sendLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(mgr)!;
            await sendLock.WaitAsync();
            try
            {
                var shortTimeout = TimeSpan.FromMilliseconds(60);

                var showStatus = await mgr.SendAuxiliaryMessageAsync(new ShowCommand { PaneId = "active-pane" }, shortTimeout);
                var hideStatus = await mgr.SendAuxiliaryMessageAsync(new HideCommand { PaneId = "active-pane" }, shortTimeout);
                var resizeStatus = await mgr.SendAuxiliaryMessageAsync(new ResizeCommand { PaneId = "active-pane", WidthPx = 640, HeightPx = 480, DpiX = 1.0, DpiY = 1.0 }, shortTimeout);
                var refreshStatus = await mgr.SendAuxiliaryMessageAsync(new RefreshExcelLayoutCommand { RequestId = "req-1" }, shortTimeout);
                var unloadStatus = await mgr.UnloadPreviewDetailedAsync("primary", "req-unload", shortTimeout);

                Require(showStatus == PreviewHostSendStatus.TimedOutBeforeLock, $"Show expected TimedOutBeforeLock, got {showStatus}.");
                Require(hideStatus == PreviewHostSendStatus.TimedOutBeforeLock, $"Hide expected TimedOutBeforeLock, got {hideStatus}.");
                Require(resizeStatus == PreviewHostSendStatus.TimedOutBeforeLock, $"Resize expected TimedOutBeforeLock, got {resizeStatus}.");
                Require(refreshStatus == PreviewHostSendStatus.TimedOutBeforeLock, $"RefreshExcelLayout expected TimedOutBeforeLock, got {refreshStatus}.");
                Require(unloadStatus == PreviewHostSendStatus.TimedOutBeforeLock, $"UnloadPreview expected TimedOutBeforeLock, got {unloadStatus}.");

                // Caller cancellation before lock must be distinguished and keep host healthy.
                using var cancelCts = new CancellationTokenSource();
                cancelCts.Cancel();
                var canceledStatus = await mgr.SendAuxiliaryMessageAsync(new ShowCommand { PaneId = "active-pane" }, shortTimeout, cancelCts.Token);
                Require(canceledStatus == PreviewHostSendStatus.CanceledBeforeLock, $"Expected CanceledBeforeLock, got {canceledStatus}.");
            }
            finally
            {
                sendLock.Release();
            }

            // Pre-lock timeout/cancel must NEVER disconnect or tear down a healthy host.
            Require(Volatile.Read(ref disconnectCount) == 0 && mgr.IsConnected,
                $"Pre-lock timeout/cancel unexpectedly disconnected healthy host (disconnects={disconnectCount}, isConnected={mgr.IsConnected}).");

            // After lock release, a normal auxiliary message succeeds on the same host.
            var recoveredSend = await mgr.SendAuxiliaryMessageAsync(new ShowCommand { PaneId = "active-pane" }, TimeSpan.FromSeconds(1));
            Require(recoveredSend == PreviewHostSendStatus.Sent, $"Send failed after lock release: {recoveredSend}.");
            Require(Volatile.Read(ref disconnectCount) == 0 && mgr.IsConnected, "Healthy host disconnected after successful send.");

            // Now server has stopped reading (zero-buffer pipe): next write stalls in-flight and MUST return TimedOutDuringWrite + trigger disconnect.
            var stalledWriteStatus = await mgr.SendAuxiliaryMessageAsync(new ResizeCommand { PaneId = "active-pane", WidthPx = 800, HeightPx = 600, DpiX = 1.0, DpiY = 1.0 }, TimeSpan.FromMilliseconds(80));
            Require(stalledWriteStatus == PreviewHostSendStatus.TimedOutDuringWrite,
                $"Stalled pipe write expected TimedOutDuringWrite, got {stalledWriteStatus}.");
            Require(Volatile.Read(ref disconnectCount) == 1 && !mgr.IsConnected && disconnectReason == "send-timed-out-during-write",
                $"Write-stage timeout did not trigger single disconnect notification (count={disconnectCount}, isConnected={mgr.IsConnected}, reason='{disconnectReason}').");

            // Sending on disconnected host returns Disconnected.
            var disconnectedStatus = await mgr.SendAuxiliaryMessageAsync(new HideCommand { PaneId = "active-pane" }, TimeSpan.FromMilliseconds(80));
            Require(disconnectedStatus == PreviewHostSendStatus.Disconnected, $"Expected Disconnected, got {disconnectedStatus}.");

            // Disposed host must return Disposed without firing additional disconnects.
            mgr.Dispose();
            var disposedStatus = await mgr.SendAuxiliaryMessageAsync(new HideCommand { PaneId = "active-pane" }, TimeSpan.FromMilliseconds(100));
            Require(disposedStatus == PreviewHostSendStatus.Disposed, $"Expected Disposed after Dispose(), got {disposedStatus}.");
            Require(Volatile.Read(ref disconnectCount) == 1, "Disposed send unexpectedly fired an extra OnDisconnected.");
        }
        finally
        {
            closePipeTcs.TrySetResult();
            await mgr.DisposeAsync();
            await serverTask;
        }
    }

    private static async Task VerifyResizeFailureAndSameSizeRetryAsync()
    {
        var sender = new FakeAuxiliarySender();
        var attemptCount = 0;
        sender.SendHandler = (msg, _) =>
        {
            if (msg is ResizeCommand)
            {
                var n = Interlocked.Increment(ref attemptCount);
                return Task.FromResult(n == 1
                    ? PreviewHostSendStatus.TimedOutBeforeLock
                    : PreviewHostSendStatus.Sent);
            }
            return Task.FromResult(PreviewHostSendStatus.Sent);
        };

        var currentTarget = new PreviewHostResizeTarget(800, 600, 1.25, 1.25, IsValid: true);
        using var controller = new PreviewHostAuxiliaryIpcController(
            sender,
            canSendResize: () => true,
            readResizeTarget: () => currentTarget,
            sendTimeout: TimeSpan.FromMilliseconds(80),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

        // 1. First resize fails with TimedOutBeforeLock -> last-sent must remain unset and no infinite retry.
        await controller.RequestResizeAsync();
        await Task.Delay(30);
        Require(Volatile.Read(ref attemptCount) == 1, $"Expected exactly 1 attempt on failure (no infinite retry), got {attemptCount}.");
        Require(controller.LastSentWidthPx == -1 && controller.LastSentHeightPx == -1,
            $"LastSent size was updated despite failed send: {controller.LastSentWidthPx}x{controller.LastSentHeightPx}.");

        // 2. Retrying the EXACT SAME size must not be skipped and must now succeed.
        await controller.RequestResizeAsync();
        Require(Volatile.Read(ref attemptCount) == 2, $"Same size after failure was skipped (attempts={attemptCount}).");
        Require(controller.LastSentWidthPx == 800 && controller.LastSentHeightPx == 600 && controller.LastSentDpiX == 1.25 && controller.LastSentDpiY == 1.25,
            $"LastSent size/DPI not updated after successful retry: {controller.LastSentWidthPx}x{controller.LastSentHeightPx} dpi={controller.LastSentDpiX}x{controller.LastSentDpiY}.");

        // 3. Subsequent non-correction resize with identical size/DPI is deduplicated.
        await controller.RequestResizeAsync(isCorrection: false);
        Require(Volatile.Read(ref attemptCount) == 2, $"Identical size after success was redundantly resent (attempts={attemptCount}).");
    }

    private static async Task VerifyResizeCoalescingAndStaleOverwritePreventionAsync()
    {
        // Part A: Coalesce burst resizes while a send is in flight onto the latest size.
        {
            var sender = new FakeAuxiliarySender();
            var sentSizes = new ConcurrentQueue<(int W, int H)>();
            var firstSendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstSend = new TaskCompletionSource<PreviewHostSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callNumber = 0;

            sender.SendHandler = (msg, _) =>
            {
                if (msg is ResizeCommand r)
                {
                    sentSizes.Enqueue((r.WidthPx, r.HeightPx));
                    if (Interlocked.Increment(ref callNumber) == 1)
                    {
                        firstSendStarted.TrySetResult();
                        return releaseFirstSend.Task;
                    }
                }
                return Task.FromResult(PreviewHostSendStatus.Sent);
            };

            var target = new PreviewHostResizeTarget(400, 300, 1.0, 1.0, IsValid: true);
            using var controller = new PreviewHostAuxiliaryIpcController(
                sender,
                canSendResize: () => true,
                readResizeTarget: () => target,
                sendTimeout: TimeSpan.FromSeconds(1),
                resizeCoalesceDelay: TimeSpan.FromMilliseconds(10));

            var pump = controller.RequestResizeAsync();
            await firstSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Burst intermediate sizes while first send is in flight
            target = new PreviewHostResizeTarget(500, 350, 1.0, 1.0, IsValid: true);
            _ = controller.RequestResizeAsync();
            target = new PreviewHostResizeTarget(650, 450, 1.0, 1.0, IsValid: true);
            _ = controller.RequestResizeAsync();
            target = new PreviewHostResizeTarget(920, 700, 1.5, 1.5, IsValid: true);
            _ = controller.RequestResizeAsync();

            releaseFirstSend.TrySetResult(PreviewHostSendStatus.Sent);
            await pump.WaitAsync(TimeSpan.FromSeconds(2));

            var list = sentSizes.ToArray();
            Require(list.Length == 2, $"Expected 2 coalesced sends (initial + latest), got {list.Length}.");
            Require(list[0] == (400, 300) && list[1] == (920, 700), $"Unexpected coalesced sequence: {string.Join(" -> ", list)}.");
            Require(controller.LastSentWidthPx == 920 && controller.LastSentHeightPx == 700 && controller.LastSentDpiX == 1.5,
                "Controller did not retain latest sent size/DPI.");
        }

        // Part B: Stale in-flight send completing after Reset() must NOT overwrite reset state.
        {
            var sender = new FakeAuxiliarySender();
            var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStaleSend = new TaskCompletionSource<PreviewHostSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

            sender.SendHandler = (_, _) =>
            {
                sendStarted.TrySetResult();
                return releaseStaleSend.Task;
            };

            var target = new PreviewHostResizeTarget(500, 400, 1.0, 1.0, IsValid: true);
            using var controller = new PreviewHostAuxiliaryIpcController(
                sender,
                canSendResize: () => true,
                readResizeTarget: () => target,
                sendTimeout: TimeSpan.FromSeconds(1),
                resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

            var pump = controller.RequestResizeAsync();
            await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Reset occurs (e.g., detach/re-attach) before the stale send completes
            controller.Reset("detach-reset");
            releaseStaleSend.TrySetResult(PreviewHostSendStatus.Sent);
            await pump.WaitAsync(TimeSpan.FromSeconds(2));

            Require(controller.LastSentWidthPx == -1 && controller.LastSentHeightPx == -1,
                $"Stale send completion overwrote reset state: {controller.LastSentWidthPx}x{controller.LastSentHeightPx}.");
        }
    }

    private static async Task VerifyShowHideRapidToggleAsync()
    {
        var pipeName = $"FileKakari.TestShowHide.{Guid.NewGuid():N}";
        var receivedTypes = new ConcurrentQueue<string>();
        var hideFinalTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var showFinalTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectFinalShow = 0;
        var stopServerCts = new CancellationTokenSource();

        var serverPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await serverPipe.WaitForConnectionAsync(stopServerCts.Token);
                using var reader = new StreamReader(serverPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                using var writer = new StreamWriter(serverPipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true);

                _ = await reader.ReadLineAsync(stopServerCts.Token); // Initialize
                await writer.WriteLineAsync(JsonSerializer.Serialize(new ReadyEvent { ProtocolVersion = 1, HostProcessId = 8282 }));
                await writer.FlushAsync();

                while (!stopServerCts.IsCancellationRequested && serverPipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync(stopServerCts.Token);
                    if (line is null) break;
                    using var doc = JsonDocument.Parse(line);
                    var type = doc.RootElement.GetProperty("type").GetString() ?? "";
                    receivedTypes.Enqueue(type);
                    if (type == "Hide" && Volatile.Read(ref expectFinalShow) == 0)
                    {
                        hideFinalTcs.TrySetResult();
                    }
                    else if (type == "Show" && Volatile.Read(ref expectFinalShow) == 1)
                    {
                        showFinalTcs.TrySetResult();
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                serverPipe.Dispose();
            }
        });

        var disconnectCount = 0;
        var mgr = new PreviewHostProcessManager(null, pipeName, "token-show-hide", (_, _, _) => null);
        mgr.OnDisconnected += _ => Interlocked.Increment(ref disconnectCount);

        try
        {
            Require(await mgr.StartAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)), "Manager failed to start for Show/Hide test.");
            using var controller = new PreviewHostAuxiliaryIpcController(
                new ProcessManagerAuxiliarySender(mgr),
                canSendResize: () => true,
                readResizeTarget: () => new PreviewHostResizeTarget(800, 600, 1.0, 1.0, true));

            // Rapid toggle ending in Hide
            _ = controller.RequestVisibilityAsync(true);
            _ = controller.RequestVisibilityAsync(false);
            _ = controller.RequestVisibilityAsync(true);
            var pump1 = controller.RequestVisibilityAsync(false);
            await pump1.WaitAsync(TimeSpan.FromSeconds(2));
            await hideFinalTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(25);

            var seq1 = receivedTypes.ToArray();
            Require(seq1.Length >= 1 && seq1[^1] == "Hide",
                $"Rapid Show/Hide toggle did not converge on Hide. Received={string.Join(",", seq1)}");
            Require(Volatile.Read(ref disconnectCount) == 0 && mgr.IsConnected,
                "Rapid Show/Hide toggle unexpectedly disconnected healthy host.");

            // Rapid toggle ending in Show
            Volatile.Write(ref expectFinalShow, 1);
            _ = controller.RequestVisibilityAsync(false);
            var pump2 = controller.RequestVisibilityAsync(true);
            await pump2.WaitAsync(TimeSpan.FromSeconds(2));
            await showFinalTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(25);

            var seq2 = receivedTypes.ToArray();
            Require(seq2[^1] == "Show",
                $"Second rapid toggle did not converge on Show. Received={string.Join(",", seq2)}");
            Require(Volatile.Read(ref disconnectCount) == 0 && mgr.IsConnected,
                "Second Show/Hide toggle unexpectedly disconnected healthy host.");
        }
        finally
        {
            stopServerCts.Cancel();
            await mgr.DisposeAsync();
            await serverTask;
            stopServerCts.Dispose();
        }
    }

    private static async Task VerifyHostSwapIsolatesOldRequestsAsync()
    {
        var oldSender = new FakeAuxiliarySender { HostProcessId = 1001 };
        var newSender = new FakeAuxiliarySender { HostProcessId = 1002 };
        var oldSendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldSend = new TaskCompletionSource<PreviewHostSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newSentSizes = new ConcurrentQueue<(int W, int H)>();

        oldSender.SendHandler = (_, _) =>
        {
            oldSendStarted.TrySetResult();
            return releaseOldSend.Task;
        };
        newSender.SendHandler = (msg, _) =>
        {
            if (msg is ResizeCommand r)
            {
                newSentSizes.Enqueue((r.WidthPx, r.HeightPx));
            }
            return Task.FromResult(PreviewHostSendStatus.Sent);
        };

        var oldController = new PreviewHostAuxiliaryIpcController(
            oldSender,
            canSendResize: () => true,
            readResizeTarget: () => new PreviewHostResizeTarget(300, 200, 1.0, 1.0, true),
            sendTimeout: TimeSpan.FromSeconds(1),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

        var oldPump = oldController.RequestResizeAsync();
        await oldSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Host swap: dispose old controller & old host, create new controller on new host.
        oldController.Dispose();
        oldSender.IsConnected = false;

        using var newController = new PreviewHostAuxiliaryIpcController(
            newSender,
            canSendResize: () => true,
            readResizeTarget: () => new PreviewHostResizeTarget(1024, 768, 1.25, 1.25, true),
            sendTimeout: TimeSpan.FromSeconds(1),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

        await newController.RequestResizeAsync();

        // Release old in-flight send and try late requests on disposed old controller.
        releaseOldSend.TrySetResult(PreviewHostSendStatus.Sent);
        await oldPump.WaitAsync(TimeSpan.FromSeconds(2));
        await oldController.RequestResizeAsync();
        await oldController.RequestVisibilityAsync(false);

        Require(oldController.LastSentWidthPx == -1, "Disposed old controller updated state from stale completion.");
        Require(newController.LastSentWidthPx == 1024 && newController.LastSentHeightPx == 768,
            $"New controller state was affected by old controller: {newController.LastSentWidthPx}x{newController.LastSentHeightPx}.");
        Require(newSentSizes.SequenceEqual([(1024, 768)]),
            $"Unexpected resize commands sent to new host: {string.Join(",", newSentSizes)}");
    }

    private static async Task VerifyWriteFaultRecoveryAndUnloadHandlingAsync()
    {
        // Part A: Auxiliary write-time timeout / transport fault triggers host disconnect -> next LoadPreview recovers automatically.
        {
            var factory = new AuxiliaryScenarioHostFactory();
            var host1 = factory.EnqueueHost(host =>
            {
                host.LoadHandler = (reqId, path, h) =>
                {
                    h.EmitLoaded(reqId, path);
                    return Task.FromResult(true);
                };
            });
            var host2 = factory.EnqueueHost(host =>
            {
                host.LoadHandler = (reqId, path, h) =>
                {
                    h.EmitLoaded(reqId, path);
                    return Task.FromResult(true);
                };
            });

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromMilliseconds(200),
                defaultLoadTimeout: TimeSpan.FromMilliseconds(300),
                officeLoadTimeout: TimeSpan.FromMilliseconds(300),
                maxAutoRetries: 1);

            var initial = await coordinator.ExecuteLoadAsync(CreateRequest("req-init", 1, @"C:\dummy\a.xlsx"), CancellationToken.None);
            Require(initial.Status == PreviewHostLoadStatus.Loaded && factory.CreatedHosts.Count == 1, "Initial load failed.");

            // Simulate auxiliary IPC write timeout disconnecting host1
            host1.SimulateAuxiliaryWriteTimeoutDisconnect();
            Require(!host1.IsConnected, "Host1 should be marked disconnected after write-stage timeout.");

            // Next LoadPreview must automatically recover by disposing host1 and creating host2.
            var recovered = await coordinator.ExecuteLoadAsync(CreateRequest("req-after-aux-fault", 2, @"C:\dummy\b.xlsx"), CancellationToken.None);
            Require(recovered.Status == PreviewHostLoadStatus.Loaded, $"LoadPreview did not recover after auxiliary write fault: {recovered.Status} ({recovered.Reason}).");
            Require(host1.Disposed && !host2.Disposed && recovered.HostProcessId == host2.HostProcessId,
                "Coordinator did not replace faulted host with clean host2.");
            await coordinator.DisposeAsync();
        }

        // Part B: UnloadPreview distinguishes pre-lock timeout (keep healthy host) vs write-stage timeout (invalidate host to release file lock).
        {
            var factory = new AuxiliaryScenarioHostFactory();
            var host1 = factory.EnqueueHost(host =>
            {
                host.LoadHandler = (reqId, path, h) =>
                {
                    h.EmitLoaded(reqId, path);
                    return Task.FromResult(true);
                };
            });
            var host2 = factory.EnqueueHost(host =>
            {
                host.LoadHandler = (reqId, path, h) =>
                {
                    h.EmitLoaded(reqId, path);
                    return Task.FromResult(true);
                };
            });

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromMilliseconds(200),
                defaultLoadTimeout: TimeSpan.FromMilliseconds(300),
                officeLoadTimeout: TimeSpan.FromMilliseconds(300),
                maxAutoRetries: 1);

            var load1 = await coordinator.ExecuteLoadAsync(CreateRequest("req-u1", 1, @"C:\dummy\u1.xlsx"), CancellationToken.None);
            Require(load1.Status == PreviewHostLoadStatus.Loaded, "Initial load for unload test failed.");

            // 1. Pre-lock timeout on UnloadPreview must NOT dispose/restart a healthy host.
            host1.UnloadStatus = PreviewHostSendStatus.TimedOutBeforeLock;
            var unloadPreLock = await coordinator.UnloadPreviewAsync("primary", "unload-prelock");
            Require(!unloadPreLock, "Pre-lock timed-out unload should return false.");
            Require(!host1.Disposed && ReferenceEquals(coordinator.CurrentHost, host1),
                "Pre-lock timeout on UnloadPreview unexpectedly restarted/disposed healthy host.");

            // 2. Write-stage timeout on UnloadPreview MUST invalidate host1 so file handle is released.
            host1.UnloadStatus = PreviewHostSendStatus.TimedOutDuringWrite;
            var unloadDuringWrite = await coordinator.UnloadPreviewAsync("primary", "unload-during-write");
            Require(!unloadDuringWrite, "Write-timeout unload should return false.");
            Require(host1.Disposed && coordinator.CurrentHost is null,
                "Write-stage timeout on UnloadPreview did not invalidate host to release locked file.");

            // 3. Subsequent load cleanly starts host2.
            var load2 = await coordinator.ExecuteLoadAsync(CreateRequest("req-u2", 2, @"C:\dummy\u2.xlsx"), CancellationToken.None);
            Require(load2.Status == PreviewHostLoadStatus.Loaded && load2.HostProcessId == host2.HostProcessId,
                $"Subsequent load after unload recovery failed: {load2.Status}.");
            await coordinator.DisposeAsync();
        }
    }

    private static async Task VerifyNormalAuxiliaryOperationsNoRestartAsync()
    {
        var pipeName = $"FileKakari.TestAuxNormal.{Guid.NewGuid():N}";
        var receivedTypes = new ConcurrentQueue<string>();
        var stopServerCts = new CancellationTokenSource();

        var serverPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await serverPipe.WaitForConnectionAsync(stopServerCts.Token);
                using var reader = new StreamReader(serverPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                using var writer = new StreamWriter(serverPipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true);

                _ = await reader.ReadLineAsync(stopServerCts.Token); // Initialize
                await writer.WriteLineAsync(JsonSerializer.Serialize(new ReadyEvent { ProtocolVersion = 1, HostProcessId = 8383 }));
                await writer.FlushAsync();

                while (!stopServerCts.IsCancellationRequested && serverPipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync(stopServerCts.Token);
                    if (line is null) break;

                    using var doc = JsonDocument.Parse(line);
                    var type = doc.RootElement.GetProperty("type").GetString() ?? "";
                    var reqId = doc.RootElement.TryGetProperty("requestId", out var r) ? r.GetString() ?? "" : "";
                    receivedTypes.Enqueue(type);

                    if (type == "LoadPreview")
                    {
                        var path = doc.RootElement.GetProperty("filePath").GetString() ?? "";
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
                        await writer.WriteLineAsync(JsonSerializer.Serialize(new PreviewUnloadedEvent
                        {
                            RequestId = reqId,
                            PaneId = "primary"
                        }));
                        await writer.FlushAsync();
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                serverPipe.Dispose();
            }
        });

        var hostStarts = 0;
        PreviewHostProcessManager? activeManager = null;
        var factory = new DelegatePreviewHostFactory(async ct =>
        {
            var mgr = new PreviewHostProcessManager(null, pipeName, "token-aux-normal", (_, _, _) => null);
            if (!await mgr.StartAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), ct))
            {
                await mgr.DisposeAsync();
                return null;
            }
            Interlocked.Increment(ref hostStarts);
            activeManager = mgr;
            return new RealManagerHostAdapter(mgr);
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(3),
            officeLoadTimeout: TimeSpan.FromSeconds(3),
            maxAutoRetries: 1);

        try
        {
            var r1 = await coordinator.ExecuteLoadAsync(CreateRequest("req-n1", 1, @"C:\dummy\n1.xlsx"), CancellationToken.None);
            Require(r1.Status == PreviewHostLoadStatus.Loaded && activeManager is not null, "Normal load 1 failed.");

            using var aux = new PreviewHostAuxiliaryIpcController(
                new ProcessManagerAuxiliarySender(activeManager!),
                canSendResize: () => true,
                readResizeTarget: () => new PreviewHostResizeTarget(800, 600, 1.0, 1.0, true),
                resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

            await aux.RequestResizeAsync();
            var refreshStatus = await activeManager!.SendAuxiliaryMessageAsync(new RefreshExcelLayoutCommand { RequestId = "req-n1" });
            Require(refreshStatus == PreviewHostSendStatus.Sent, $"RefreshExcelLayout failed: {refreshStatus}.");
            await aux.RequestVisibilityAsync(false);
            await aux.RequestVisibilityAsync(true);

            var unloaded = await coordinator.UnloadPreviewAsync("primary", "unload-n1");
            Require(unloaded, "Normal UnloadPreview failed.");

            var r2 = await coordinator.ExecuteLoadAsync(CreateRequest("req-n2", 2, @"C:\dummy\n2.xlsx"), CancellationToken.None);
            Require(r2.Status == PreviewHostLoadStatus.Loaded, "Normal load 2 failed.");

            Require(Volatile.Read(ref hostStarts) == 1 && activeManager.IsConnected,
                $"Normal auxiliary operations triggered unexpected host restart (starts={hostStarts}).");
            var seen = receivedTypes.ToArray();
            Require(seen.Contains("Resize") && seen.Contains("RefreshExcelLayout") && seen.Contains("Hide") && seen.Contains("Show") && seen.Contains("UnloadPreview"),
                $"Not all auxiliary commands reached host: {string.Join(",", seen)}");
        }
        finally
        {
            stopServerCts.Cancel();
            await coordinator.DisposeAsync();
            await serverTask;
            stopServerCts.Dispose();
        }
    }

    private static async Task VerifyVisibilityPreservedAfterResetAsync()
    {
        // Case A: Hide -> Reset -> Show must send Show after Hide completes.
        await RunVisibilityResetSequenceAsync(initialVisible: false, afterResetVisible: true, expectedFinalType: "Show");

        // Case B: Show -> Reset -> Hide must send Hide after Show completes.
        await RunVisibilityResetSequenceAsync(initialVisible: true, afterResetVisible: false, expectedFinalType: "Hide");

        // Case C: Rapid repeated pump-exit vs RequestVisibilityAsync race must never strand the final state.
        {
            var sender = new FakeAuxiliarySender();
            var received = new ConcurrentQueue<string>();
            sender.SendHandler = async (msg, _) =>
            {
                await Task.Yield();
                received.Enqueue(msg.Type);
                return PreviewHostSendStatus.Sent;
            };

            using var controller = new PreviewHostAuxiliaryIpcController(
                sender,
                canSendResize: () => true,
                readResizeTarget: () => new PreviewHostResizeTarget(800, 600, 1.0, 1.0, true));

            for (var i = 0; i < 200; i++)
            {
                var p1 = controller.RequestVisibilityAsync(i % 2 == 0);
                controller.Reset($"race-{i}");
                var p2 = controller.RequestVisibilityAsync(i % 2 != 0);
                await Task.WhenAll(p1, p2).WaitAsync(TimeSpan.FromSeconds(2));
            }

            var finalPump = controller.RequestVisibilityAsync(true);
            await finalPump.WaitAsync(TimeSpan.FromSeconds(2));
            var all = received.ToArray();
            Require(all.Length > 0 && all[^1] == "Show", $"Visibility pump race stranded final Show. Last={(all.Length > 0 ? all[^1] : "none")}");
        }
    }

    private static async Task RunVisibilityResetSequenceAsync(bool initialVisible, bool afterResetVisible, string expectedFinalType)
    {
        var sender = new FakeAuxiliarySender();
        var received = new ConcurrentQueue<string>();
        var firstSendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSend = new TaskCompletionSource<PreviewHostSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        sender.SendHandler = (msg, _) =>
        {
            received.Enqueue(msg.Type);
            if (Interlocked.Increment(ref callCount) == 1)
            {
                firstSendStarted.TrySetResult();
                return releaseFirstSend.Task;
            }
            return Task.FromResult(PreviewHostSendStatus.Sent);
        };

        using var controller = new PreviewHostAuxiliaryIpcController(
            sender,
            canSendResize: () => true,
            readResizeTarget: () => new PreviewHostResizeTarget(800, 600, 1.0, 1.0, true));

        var firstPump = controller.RequestVisibilityAsync(initialVisible);
        await firstSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Reset occurs while the first Show/Hide is still in flight, then the opposite visibility is requested.
        controller.Reset("reset-during-visibility-send");
        var secondPump = controller.RequestVisibilityAsync(afterResetVisible);

        releaseFirstSend.TrySetResult(PreviewHostSendStatus.Sent);
        await Task.WhenAll(firstPump, secondPump).WaitAsync(TimeSpan.FromSeconds(2));

        var sentTypes = received.ToArray();
        Require(sentTypes.Length == 2 && sentTypes[^1] == expectedFinalType,
            $"Visibility request after Reset was lost. Sequence={string.Join(" -> ", sentTypes)}, expected final={expectedFinalType}.");
    }

    private static async Task VerifyResizePreservedAfterResetAsync()
    {
        var sender = new FakeAuxiliarySender();
        var sentSizes = new ConcurrentQueue<(int W, int H)>();
        var firstSendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSend = new TaskCompletionSource<PreviewHostSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        sender.SendHandler = (msg, _) =>
        {
            if (msg is ResizeCommand r)
            {
                sentSizes.Enqueue((r.WidthPx, r.HeightPx));
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    firstSendStarted.TrySetResult();
                    return releaseFirstSend.Task;
                }
            }
            return Task.FromResult(PreviewHostSendStatus.Sent);
        };

        var currentTarget = new PreviewHostResizeTarget(400, 300, 1.0, 1.0, IsValid: true);
        using var controller = new PreviewHostAuxiliaryIpcController(
            sender,
            canSendResize: () => true,
            readResizeTarget: () => currentTarget,
            sendTimeout: TimeSpan.FromSeconds(1),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

        var p1 = controller.RequestResizeAsync();
        await firstSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Reset occurs while first resize is in flight, then a new resize is queued for the new epoch.
        controller.Reset("reset-during-resize-send");
        currentTarget = new PreviewHostResizeTarget(900, 700, 1.25, 1.25, IsValid: true);
        var p2 = controller.RequestResizeAsync();

        releaseFirstSend.TrySetResult(PreviewHostSendStatus.Sent);
        await Task.WhenAll(p1, p2).WaitAsync(TimeSpan.FromSeconds(2));

        var list = sentSizes.ToArray();
        Require(list.Length == 2 && list[0] == (400, 300) && list[1] == (900, 700),
            $"Resize request after Reset was lost or misordered. Sent={string.Join(" -> ", list)}");
        Require(controller.LastSentWidthPx == 900 && controller.LastSentHeightPx == 700 && controller.LastSentDpiX == 1.25,
            $"Controller did not record new-epoch Resize size/DPI: {controller.LastSentWidthPx}x{controller.LastSentHeightPx} dpi={controller.LastSentDpiX}");

        // Case B: Reset occurs inside readResizeTarget before Send (previously returned Disposed and cleared new-epoch pending resize!)
        var sender2 = new FakeAuxiliarySender();
        var sentSizes2 = new ConcurrentQueue<(int W, int H)>();
        sender2.SendHandler = (msg, _) =>
        {
            if (msg is ResizeCommand r) sentSizes2.Enqueue((r.WidthPx, r.HeightPx));
            return Task.FromResult(PreviewHostSendStatus.Sent);
        };

        var resetInjected = false;
        var target2 = new PreviewHostResizeTarget(320, 240, 1.0, 1.0, IsValid: true);
        PreviewHostAuxiliaryIpcController? controller2 = null;
        controller2 = new PreviewHostAuxiliaryIpcController(
            sender2,
            canSendResize: () => true,
            readResizeTarget: () =>
            {
                if (!resetInjected)
                {
                    resetInjected = true;
                    controller2!.Reset("reset-before-resize-send");
                    target2 = new PreviewHostResizeTarget(1100, 820, 1.5, 1.5, IsValid: true);
                    _ = controller2.RequestResizeAsync();
                    return new PreviewHostResizeTarget(320, 240, 1.0, 1.0, IsValid: true);
                }
                return target2;
            },
            sendTimeout: TimeSpan.FromSeconds(1),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

        using (controller2)
        {
            await controller2.RequestResizeAsync().WaitAsync(TimeSpan.FromSeconds(2));
            var list2 = sentSizes2.ToArray();
            Require(list2.SequenceEqual([(1100, 820)]),
                $"New-epoch resize after pre-send Reset was lost. Sent={string.Join(" -> ", list2)}");
            Require(controller2.LastSentWidthPx == 1100 && controller2.LastSentHeightPx == 820,
                $"Controller did not record post-reset resize: {controller2.LastSentWidthPx}x{controller2.LastSentHeightPx}");
        }
    }

    private static async Task VerifyResizeExceptionOnStaleEpochPreservesNewPendingAsync()
    {
        // Case 1: Stale-epoch Resize throws IOException after Reset + new-epoch RequestResizeAsync.
        await VerifyStaleResizeExceptionCaseAsync(
            () => new IOException("simulated-stale-resize-io-error"),
            (960, 720, 1.25));

        // Case 2: Stale-epoch Resize throws an unexpected exception type after Reset + new-epoch RequestResizeAsync.
        await VerifyStaleResizeExceptionCaseAsync(
            () => new NotSupportedException("simulated-stale-resize-unexpected-error"),
            (1024, 768, 1.5));

        // Case 3: Same-epoch exception must stop without infinite retries.
        var sameEpochSender = new FakeAuxiliarySender();
        var sameEpochAttempts = 0;
        sameEpochSender.SendHandler = (_, _) =>
        {
            Interlocked.Increment(ref sameEpochAttempts);
            return Task.FromException<PreviewHostSendStatus>(new IOException("same-epoch-io-error"));
        };

        using (var sameEpochController = new PreviewHostAuxiliaryIpcController(
            sameEpochSender,
            canSendResize: () => true,
            readResizeTarget: () => new PreviewHostResizeTarget(640, 480, 1.0, 1.0, IsValid: true),
            sendTimeout: TimeSpan.FromSeconds(1),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5)))
        {
            await sameEpochController.RequestResizeAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Require(Volatile.Read(ref sameEpochAttempts) == 1,
                $"Same-epoch resize exception must not retry infinitely (attempts={sameEpochAttempts}).");
            Require(sameEpochController.LastSentWidthPx == -1,
                $"Failed resize must not update LastSentWidthPx (got {sameEpochController.LastSentWidthPx}).");
        }

        // Case 4: Dispose while stale resize throws must not send any subsequent resize.
        var disposedSender = new FakeAuxiliarySender();
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeThrow = new TaskCompletionSource<PreviewHostSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCalls = 0;
        disposedSender.SendHandler = (_, _) =>
        {
            if (Interlocked.Increment(ref disposeCalls) == 1)
            {
                disposeStarted.TrySetResult();
                return disposeThrow.Task;
            }
            return Task.FromResult(PreviewHostSendStatus.Sent);
        };

        var disposedController = new PreviewHostAuxiliaryIpcController(
            disposedSender,
            canSendResize: () => true,
            readResizeTarget: () => new PreviewHostResizeTarget(500, 400, 1.0, 1.0, IsValid: true),
            sendTimeout: TimeSpan.FromSeconds(1),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

        var pDispose = disposedController.RequestResizeAsync();
        await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        disposedController.Reset("reset-before-dispose");
        _ = disposedController.RequestResizeAsync();
        disposedController.Dispose();
        disposeThrow.TrySetException(new IOException("throw-after-dispose"));
        await pDispose.WaitAsync(TimeSpan.FromSeconds(2));
        await disposedController.RequestResizeAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Require(Volatile.Read(ref disposeCalls) == 1,
            $"Disposed controller sent unexpected resize after stale exception (calls={disposeCalls}).");
    }

    private static async Task VerifyStaleResizeExceptionCaseAsync(
        Func<Exception> exceptionFactory,
        (int W, int H, double Dpi) newTarget)
    {
        var sender = new FakeAuxiliarySender();
        var sentSizes = new ConcurrentQueue<(int W, int H)>();
        var firstSendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSend = new TaskCompletionSource<PreviewHostSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;

        sender.SendHandler = (msg, _) =>
        {
            if (msg is ResizeCommand r)
            {
                sentSizes.Enqueue((r.WidthPx, r.HeightPx));
                if (Interlocked.Increment(ref sendCount) == 1)
                {
                    firstSendStarted.TrySetResult();
                    return releaseFirstSend.Task;
                }
            }
            return Task.FromResult(PreviewHostSendStatus.Sent);
        };

        var currentTarget = new PreviewHostResizeTarget(420, 310, 1.0, 1.0, IsValid: true);
        using var controller = new PreviewHostAuxiliaryIpcController(
            sender,
            canSendResize: () => true,
            readResizeTarget: () => currentTarget,
            sendTimeout: TimeSpan.FromSeconds(1),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

        var p1 = controller.RequestResizeAsync();
        await firstSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        controller.Reset("reset-before-stale-resize-exception");
        currentTarget = new PreviewHostResizeTarget(newTarget.W, newTarget.H, newTarget.Dpi, newTarget.Dpi, IsValid: true);
        var p2 = controller.RequestResizeAsync();

        releaseFirstSend.TrySetException(exceptionFactory());
        await Task.WhenAll(p1, p2).WaitAsync(TimeSpan.FromSeconds(2));

        var list = sentSizes.ToArray();
        Require(list.Length == 2 && list[0] == (420, 310) && list[1] == (newTarget.W, newTarget.H),
            $"New-epoch Resize was lost after stale-epoch exception ({exceptionFactory().GetType().Name}). Sent={string.Join(" -> ", list)}");
        Require(controller.LastSentWidthPx == newTarget.W && controller.LastSentHeightPx == newTarget.H && controller.LastSentDpiX == newTarget.Dpi,
            $"Controller did not record new-epoch Resize after stale-epoch exception: {controller.LastSentWidthPx}x{controller.LastSentHeightPx} dpi={controller.LastSentDpiX}");
    }

    private static async Task VerifyVisibilityExceptionOnStaleEpochPreservesNewPendingAsync()
    {
        // Case 1: Stale Hide throws IOException -> Reset -> Show must still be delivered.
        await VerifyStaleVisibilityExceptionCaseAsync(() => new IOException("stale-visibility-io-error"));

        // Case 2: Stale Hide throws unexpected exception type -> Reset -> Show must still be delivered.
        await VerifyStaleVisibilityExceptionCaseAsync(() => new NotSupportedException("stale-visibility-unexpected-error"));

        // Case 3: Same-epoch exception must stop without infinite retries.
        var sameEpochSender = new FakeAuxiliarySender();
        var sameEpochAttempts = 0;
        sameEpochSender.SendHandler = (_, _) =>
        {
            Interlocked.Increment(ref sameEpochAttempts);
            return Task.FromException<PreviewHostSendStatus>(new NotSupportedException("same-epoch-visibility-error"));
        };

        using (var controller = new PreviewHostAuxiliaryIpcController(
            sameEpochSender,
            canSendResize: () => true,
            readResizeTarget: () => new PreviewHostResizeTarget(100, 100, 1.0, 1.0, IsValid: true),
            sendTimeout: TimeSpan.FromSeconds(1),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5)))
        {
            await controller.RequestVisibilityAsync(true).WaitAsync(TimeSpan.FromSeconds(2));
            Require(Volatile.Read(ref sameEpochAttempts) == 1,
                $"Same-epoch visibility exception must not retry infinitely (attempts={sameEpochAttempts}).");
        }
    }

    private static async Task VerifyStaleVisibilityExceptionCaseAsync(Func<Exception> exceptionFactory)
    {
        var sender = new FakeAuxiliarySender();
        var sentTypes = new ConcurrentQueue<string>();
        var firstSendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSend = new TaskCompletionSource<PreviewHostSendStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCount = 0;

        sender.SendHandler = (msg, _) =>
        {
            sentTypes.Enqueue(msg.Type);
            if (Interlocked.Increment(ref sendCount) == 1)
            {
                firstSendStarted.TrySetResult();
                return releaseFirstSend.Task;
            }
            return Task.FromResult(PreviewHostSendStatus.Sent);
        };

        using var controller = new PreviewHostAuxiliaryIpcController(
            sender,
            canSendResize: () => true,
            readResizeTarget: () => new PreviewHostResizeTarget(100, 100, 1.0, 1.0, IsValid: true),
            sendTimeout: TimeSpan.FromSeconds(1),
            resizeCoalesceDelay: TimeSpan.FromMilliseconds(5));

        var p1 = controller.RequestVisibilityAsync(false);
        await firstSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        controller.Reset("reset-before-stale-visibility-exception");
        var p2 = controller.RequestVisibilityAsync(true);

        releaseFirstSend.TrySetException(exceptionFactory());
        await Task.WhenAll(p1, p2).WaitAsync(TimeSpan.FromSeconds(2));

        var list = sentTypes.ToArray();
        Require(list.SequenceEqual(["Hide", "Show"]),
            $"New-epoch Show was lost after stale-epoch Visibility exception ({exceptionFactory().GetType().Name}). Sent={string.Join(" -> ", list)}");
    }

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

    private sealed class FakeAuxiliarySender : IPreviewHostAuxiliarySender
    {
        public bool IsConnected { get; set; } = true;
        public int HostProcessId { get; set; } = 9001;
        public Func<IpcMessageBase, CancellationToken, Task<PreviewHostSendStatus>> SendHandler { get; set; }
            = (_, _) => Task.FromResult(PreviewHostSendStatus.Sent);

        public Task<PreviewHostSendStatus> SendAuxiliaryMessageAsync<T>(
            T message,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) where T : IpcMessageBase
        {
            if (!IsConnected) return Task.FromResult(PreviewHostSendStatus.Disconnected);
            return SendHandler(message, cancellationToken);
        }
    }

    private sealed class DelegatePreviewHostFactory : IPreviewHostFactory
    {
        private readonly Func<CancellationToken, Task<IPreviewHostInstance?>> _create;
        public DelegatePreviewHostFactory(Func<CancellationToken, Task<IPreviewHostInstance?>> create) => _create = create;
        public Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken) => _create(cancellationToken);
    }

    private sealed class RealManagerHostAdapter : IPreviewHostInstance
    {
        private readonly PreviewHostProcessManager _manager;
        public RealManagerHostAdapter(PreviewHostProcessManager manager)
        {
            _manager = manager;
            _manager.OnPreviewLoaded += HandleLoaded;
            _manager.OnPreviewFailed += HandleFailed;
            _manager.OnDisconnected += HandleDisconnected;
        }

        public int HostProcessId => _manager.HostProcessId;
        public bool IsConnected => _manager.IsConnected;
        public event Action<PreviewLoadedEvent>? PreviewLoaded;
        public event Action<PreviewFailedEvent>? PreviewFailed;
        public event Action<string>? Disconnected;

        private void HandleLoaded(PreviewLoadedEvent evt) => PreviewLoaded?.Invoke(evt);
        private void HandleFailed(PreviewFailedEvent evt) => PreviewFailed?.Invoke(evt);
        private void HandleDisconnected(string reason) => Disconnected?.Invoke(reason);

        public Task<bool> EnsureAttachedAsync(string requestId, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(_manager.IsConnected);

        public Task<bool> SendLoadPreviewAsync(string paneId, string filePath, string clsid, int widthPx, int heightPx, string requestId, CancellationToken cancellationToken = default)
            => _manager.LoadPreviewAsync(paneId, filePath, clsid, widthPx, heightPx, requestId, cancellationToken);

        public Task<bool> SendUnloadPreviewAsync(string paneId, string requestId)
            => _manager.UnloadPreviewAsync(paneId, requestId);

        public Task<PreviewHostSendStatus> SendUnloadPreviewDetailedAsync(string paneId, string requestId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => _manager.UnloadPreviewDetailedAsync(paneId, requestId, timeout, cancellationToken);

        public Task DisposeAsync()
        {
            _manager.OnPreviewLoaded -= HandleLoaded;
            _manager.OnPreviewFailed -= HandleFailed;
            _manager.OnDisconnected -= HandleDisconnected;
            return _manager.DisposeAsync();
        }
    }

    private sealed class AuxiliaryScenarioHostFactory : IPreviewHostFactory
    {
        private readonly Queue<AuxiliaryScenarioHost> _queue = new();
        private int _nextPid = 20000;
        public List<AuxiliaryScenarioHost> CreatedHosts { get; } = new();

        public AuxiliaryScenarioHost EnqueueHost(Action<AuxiliaryScenarioHost> configure)
        {
            var host = new AuxiliaryScenarioHost(Interlocked.Increment(ref _nextPid));
            configure(host);
            _queue.Enqueue(host);
            return host;
        }

        public Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var host = _queue.Count > 0 ? _queue.Dequeue() : new AuxiliaryScenarioHost(Interlocked.Increment(ref _nextPid));
            CreatedHosts.Add(host);
            return Task.FromResult<IPreviewHostInstance?>(host);
        }
    }

    private sealed class AuxiliaryScenarioHost : IPreviewHostInstance
    {
        public AuxiliaryScenarioHost(int pid) => HostProcessId = pid;
        public int HostProcessId { get; }
        public bool IsConnected { get; private set; } = true;
        public bool Disposed { get; private set; }
        public PreviewHostSendStatus UnloadStatus { get; set; } = PreviewHostSendStatus.Sent;
        public Func<string, string, AuxiliaryScenarioHost, Task<bool>> LoadHandler { get; set; }
            = (reqId, path, h) => { h.EmitLoaded(reqId, path); return Task.FromResult(true); };

        public event Action<PreviewLoadedEvent>? PreviewLoaded;
        public event Action<PreviewFailedEvent>? PreviewFailed { add { } remove { } }
        public event Action<string>? Disconnected;

        public Task<bool> EnsureAttachedAsync(string requestId, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult(IsConnected && !Disposed);

        public Task<bool> SendLoadPreviewAsync(string paneId, string filePath, string clsid, int widthPx, int heightPx, string requestId, CancellationToken cancellationToken = default)
            => IsConnected && !Disposed ? LoadHandler(requestId, filePath, this) : Task.FromResult(false);

        public Task<bool> SendUnloadPreviewAsync(string paneId, string requestId)
            => Task.FromResult(UnloadStatus == PreviewHostSendStatus.Sent);

        public Task<PreviewHostSendStatus> SendUnloadPreviewDetailedAsync(string paneId, string requestId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult(UnloadStatus);

        public void EmitLoaded(string reqId, string path)
            => PreviewLoaded?.Invoke(new PreviewLoadedEvent { RequestId = reqId, PaneId = "primary", FilePath = path, ElapsedMs = 4 });

        public void SimulateAuxiliaryWriteTimeoutDisconnect()
        {
            IsConnected = false;
            Disconnected?.Invoke("send-timed-out-during-write");
        }

        public Task DisposeAsync()
        {
            IsConnected = false;
            Disposed = true;
            return Task.CompletedTask;
        }
    }
}
