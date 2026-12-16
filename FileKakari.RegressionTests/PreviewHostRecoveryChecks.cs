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
using FileKakari.PreviewHost;

internal static class PreviewHostRecoveryChecks
{
    public static async Task RunAllAsync(Func<string, Func<Task>, Task> checkAsync)
    {
        await checkAsync("preview-host-recovery-on-load-timeout", VerifyLoadTimeoutRecoveryAsync);
        await checkAsync("preview-host-recovery-on-send-failure-disconnect-and-attach-timeout", VerifyTransportAndAttachFaultRecoveryAsync);
        await checkAsync("preview-host-timeout-and-disconnect-race-recovers-once", VerifyConcurrentTimeoutAndDisconnectRecoversOnceAsync);
        await checkAsync("preview-host-retry-limit-and-next-selection-recovery", VerifyRetryLimitAndSubsequentNormalSelectionAsync);
        await checkAsync("preview-host-stale-response-after-selection-change-and-hide", VerifySelectionChangeAndDelayedResponseIsolationAsync);
        await checkAsync("preview-host-no-restart-on-handler-error-or-cancel", VerifyNoRestartOnHandlerErrorOrCancelAsync);
        await checkAsync("preview-host-process-manager-ipc-and-nonblocking-dispose", VerifyProcessManagerIpcAndNonBlockingDisposeAsync);
        await checkAsync("preview-host-server-queue-skips-superseded-and-clears-on-unload", VerifyPreviewHostServerQueueBehaviorAsync);
        await checkAsync("preview-host-recovery-when-send-load-hangs", VerifySendLoadHangTimesOutAndRecoversAsync);
        await checkAsync("preview-host-stale-request-not-sent-after-delayed-get-size", VerifyStaleRequestNotSentAfterDelayedGetSizeAsync);
        await checkAsync("preview-host-attach-hang-times-out-and-recovers", VerifyAttachHangTimesOutAndRecoversAsync);
        await checkAsync("preview-host-process-manager-send-lock-timeout", VerifyProcessManagerSendLockTimeoutAsync);
        await checkAsync("preview-host-cancel-active-attempt-cancels-pending-send", VerifyCancelActiveAttemptCancelsPendingSendOnRealPipeAsync);
        await checkAsync("preview-host-cancel-dispose-race-repeated", VerifyCancelDisposeRaceRepeatedAsync);
        await checkAsync("preview-host-attach-process-error-early-recovery", VerifyAttachProcessErrorEarlyRecoveryAsync);
        await checkAsync("preview-host-attach-unrelated-process-error-no-restart", VerifyAttachUnrelatedProcessErrorDoesNotRestartAsync);
        await checkAsync("preview-host-attach-process-error-respects-retry-limit", VerifyAttachProcessErrorRespectsRetryLimitAsync);
        await checkAsync("preview-host-attach-process-error-cancel-race-recovers", VerifyAttachProcessErrorCancelRaceRecoversAsync);
        await checkAsync("preview-host-server-attach-error-includes-request-id", VerifyPreviewHostServerAttachErrorCarriesRequestIdAsync);
        await checkAsync("preview-host-sta-event-driven-idle-and-latency", VerifyStaEventDrivenIdleAndLatencyAsync);
        await checkAsync("preview-host-sta-burst-ipc-ordering-and-no-drops", VerifyStaBurstOrderingAndNoDropsAsync);
        await checkAsync("preview-host-sta-shutdown-lifecycle-and-wm-quit", VerifyStaShutdownLifecycleAndWmQuitAsync);
        await checkAsync("preview-host-sta-exits-on-server-disconnect-and-fault", VerifyStaExitsOnServerDisconnectAndFaultAsync);
        await checkAsync("preview-host-sta-fairness-win32-flood-and-sta-storm", VerifyStaFairnessUnderContinuousLoadAsync);
    }

    private static async Task VerifyLoadTimeoutRecoveryAsync()
    {
        var factory = new FakePreviewHostFactory();
        factory.EnqueueHost(host => host.LoadBehavior = (_, _, _) => LoadBehaviorResult.Hang);
        factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(15);
                h.EmitLoaded(reqId, path);
            });
            return LoadBehaviorResult.Sent;
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromMilliseconds(150),
            defaultLoadTimeout: TimeSpan.FromMilliseconds(80),
            officeLoadTimeout: TimeSpan.FromMilliseconds(80),
            maxAutoRetries: 1);

        var outcome = await coordinator.ExecuteLoadAsync(
            CreateRequest("req-1", generation: 1, @"C:\dummy\book.xlsx", () => true),
            CancellationToken.None);

        Require(outcome.Status == PreviewHostLoadStatus.Loaded, $"Expected Loaded after timeout recovery, got {outcome.Status} ({outcome.Reason}).");
        Require(outcome.Attempts == 2, $"Expected 2 attempts, got {outcome.Attempts}.");
        Require(outcome.RecoveryCount == 1, $"Expected 1 recovery, got {outcome.RecoveryCount}.");
        Require(outcome.EffectiveRequestId == "req-1-r1", $"Expected new retry requestId 'req-1-r1', got '{outcome.EffectiveRequestId}'.");
        Require(factory.CreatedHosts.Count == 2, $"Expected 2 hosts created, got {factory.CreatedHosts.Count}.");
        Require(factory.CreatedHosts[0].Disposed, "Timed-out first host was not disposed.");
        Require(factory.CreatedHosts[0].TotalEventSubscriberCount == 0, "Old host still retained event subscribers.");
        Require(!factory.CreatedHosts[1].Disposed, "Healthy recovered host was unexpectedly disposed.");
        Require(factory.CreatedHosts[1].TotalEventSubscriberCount == 4, "Recovered host should have exactly 4 coordinator event subscriptions.");
        Require(outcome.HostProcessId == factory.CreatedHosts[1].HostProcessId, "Outcome did not report recovered host PID.");

        await coordinator.DisposeAsync();
        Require(factory.CreatedHosts[1].Disposed && factory.CreatedHosts[1].TotalEventSubscriberCount == 0, "Coordinator DisposeAsync did not clean up active host.");
    }

    private static async Task VerifyTransportAndAttachFaultRecoveryAsync()
    {
        // 1. Send failure -> recover once -> succeed
        {
            var factory = new FakePreviewHostFactory();
            factory.EnqueueHost(host => host.LoadBehavior = (_, _, _) => LoadBehaviorResult.SendFailed);
            factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
            {
                h.EmitLoaded(reqId, path);
                return LoadBehaviorResult.Sent;
            });

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromMilliseconds(100),
                defaultLoadTimeout: TimeSpan.FromMilliseconds(200),
                officeLoadTimeout: TimeSpan.FromMilliseconds(200));

            var outcome = await coordinator.ExecuteLoadAsync(
                CreateRequest("req-send", 1, @"C:\dummy\a.xlsx", () => true),
                CancellationToken.None);

            Require(outcome.Status == PreviewHostLoadStatus.Loaded && outcome.RecoveryCount == 1 && factory.CreatedHosts.Count == 2,
                $"Send-failure recovery failed: {outcome.Status} recoveries={outcome.RecoveryCount} hosts={factory.CreatedHosts.Count}");
            Require(factory.CreatedHosts[0].Disposed, "Send-failed host was not disposed.");
            await coordinator.DisposeAsync();
        }

        // 2. Host unexpected disconnect/exit after send -> recover once -> succeed
        {
            var factory = new FakePreviewHostFactory();
            factory.EnqueueHost(host => host.LoadBehavior = (_, _, h) =>
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(15);
                    h.SimulateDisconnect("process-exited:code=-1073741819");
                });
                return LoadBehaviorResult.Sent;
            });
            factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
            {
                h.EmitLoaded(reqId, path);
                return LoadBehaviorResult.Sent;
            });

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromMilliseconds(100),
                defaultLoadTimeout: TimeSpan.FromMilliseconds(500),
                officeLoadTimeout: TimeSpan.FromMilliseconds(500));

            var outcome = await coordinator.ExecuteLoadAsync(
                CreateRequest("req-crash", 2, @"C:\dummy\b.xlsx", () => true),
                CancellationToken.None);

            Require(outcome.Status == PreviewHostLoadStatus.Loaded && outcome.RecoveryCount == 1 && factory.CreatedHosts.Count == 2,
                $"Crash/disconnect recovery failed: {outcome.Status} recoveries={outcome.RecoveryCount} hosts={factory.CreatedHosts.Count}");
            Require(factory.CreatedHosts[0].Disposed, "Crashed host was not disposed.");
            await coordinator.DisposeAsync();
        }

        // 3. Attach timeout -> recover once -> succeed
        {
            var factory = new FakePreviewHostFactory();
            factory.EnqueueHost(host => host.AttachResult = false);
            factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
            {
                h.EmitLoaded(reqId, path);
                return LoadBehaviorResult.Sent;
            });

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromMilliseconds(60),
                defaultLoadTimeout: TimeSpan.FromMilliseconds(200),
                officeLoadTimeout: TimeSpan.FromMilliseconds(200));

            var outcome = await coordinator.ExecuteLoadAsync(
                CreateRequest("req-attach", 3, @"C:\dummy\c.xlsx", () => true),
                CancellationToken.None);

            Require(outcome.Status == PreviewHostLoadStatus.Loaded && outcome.RecoveryCount == 1 && factory.CreatedHosts.Count == 2,
                $"Attach-timeout recovery failed: {outcome.Status} recoveries={outcome.RecoveryCount} hosts={factory.CreatedHosts.Count}");
            Require(factory.CreatedHosts[0].Disposed, "Attach-failed host was not disposed.");
            await coordinator.DisposeAsync();
        }
    }

    private static async Task VerifyConcurrentTimeoutAndDisconnectRecoversOnceAsync()
    {
        var factory = new FakePreviewHostFactory();
        factory.EnqueueHost(host => host.LoadBehavior = (_, _, h) =>
        {
            // Fire disconnect right around the timeout window to verify single-winner resolution.
            _ = Task.Run(async () =>
            {
                await Task.Delay(55);
                h.SimulateDisconnect("pipe-eof");
                h.SimulateDisconnect("process-exited:code=1");
            });
            return LoadBehaviorResult.Hang;
        });
        factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(15);
                h.EmitLoaded(reqId, path);
            });
            return LoadBehaviorResult.Sent;
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromMilliseconds(100),
            defaultLoadTimeout: TimeSpan.FromMilliseconds(60),
            officeLoadTimeout: TimeSpan.FromMilliseconds(60),
            maxAutoRetries: 1);

        var outcome = await coordinator.ExecuteLoadAsync(
            CreateRequest("req-race", 1, @"C:\dummy\race.xlsx", () => true),
            CancellationToken.None);

        Require(outcome.Status == PreviewHostLoadStatus.Loaded, $"Expected Loaded, got {outcome.Status} ({outcome.Reason}).");
        Require(outcome.RecoveryCount == 1 && outcome.Attempts == 2, $"Expected exactly 1 recovery, got attempts={outcome.Attempts} recoveries={outcome.RecoveryCount}.");
        Require(factory.CreatedHosts.Count == 2, $"Duplicate recovery spawned extra hosts: {factory.CreatedHosts.Count}.");
        await coordinator.DisposeAsync();
    }

    private static async Task VerifyRetryLimitAndSubsequentNormalSelectionAsync()
    {
        var factory = new FakePreviewHostFactory();
        // Two consecutive host failures for request 1
        factory.EnqueueHost(host => host.LoadBehavior = (_, _, _) => LoadBehaviorResult.Hang);
        factory.EnqueueHost(host => host.LoadBehavior = (_, _, h) =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(15);
                h.SimulateDisconnect("pipe-eof");
            });
            return LoadBehaviorResult.Sent;
        });
        // Third host for next user selection succeeds immediately
        factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
        {
            h.EmitLoaded(reqId, path);
            return LoadBehaviorResult.Sent;
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromMilliseconds(100),
            defaultLoadTimeout: TimeSpan.FromMilliseconds(70),
            officeLoadTimeout: TimeSpan.FromMilliseconds(70),
            maxAutoRetries: 1);

        var failedOutcome = await coordinator.ExecuteLoadAsync(
            CreateRequest("req-double-fail", 1, @"C:\dummy\broken.xlsx", () => true),
            CancellationToken.None);

        Require(failedOutcome.Status == PreviewHostLoadStatus.FailedHost, $"Expected FailedHost after 2 failures, got {failedOutcome.Status}.");
        Require(failedOutcome.Attempts == 2 && failedOutcome.RecoveryCount == 1, $"Retry limit violated: attempts={failedOutcome.Attempts} recoveries={failedOutcome.RecoveryCount}.");
        Require(factory.CreatedHosts.Count == 2, $"Expected 2 hosts for failed operation, got {factory.CreatedHosts.Count}.");
        Require(factory.CreatedHosts[0].Disposed && factory.CreatedHosts[1].Disposed, "Both failed hosts must be disposed.");
        Require(factory.CreatedHosts[0].TotalEventSubscriberCount == 0 && factory.CreatedHosts[1].TotalEventSubscriberCount == 0,
            "Disposed hosts leaked event subscriptions.");

        var nextOutcome = await coordinator.ExecuteLoadAsync(
            CreateRequest("req-next-ok", 2, @"C:\dummy\ok.xlsx", () => true),
            CancellationToken.None);

        Require(nextOutcome.Status == PreviewHostLoadStatus.Loaded, $"Next normal selection failed: {nextOutcome.Status} ({nextOutcome.Reason}).");
        Require(nextOutcome.Attempts == 1 && nextOutcome.RecoveryCount == 0, $"Next selection unexpectedly retried: attempts={nextOutcome.Attempts} recoveries={nextOutcome.RecoveryCount}.");
        Require(factory.CreatedHosts.Count == 3, $"Expected 3 total hosts, got {factory.CreatedHosts.Count}.");
        Require(factory.CreatedHosts[2].TotalEventSubscriberCount == 4, "Active host subscription count drifted.");

        // Reuse healthy host for another normal selection without restarting
        var reuseOutcome = await coordinator.ExecuteLoadAsync(
            CreateRequest("req-reuse-ok", 3, @"C:\dummy\ok2.xlsx", () => true),
            CancellationToken.None);
        Require(reuseOutcome.Status == PreviewHostLoadStatus.Loaded && reuseOutcome.RecoveryCount == 0 && factory.CreatedHosts.Count == 3,
            "Healthy host was unnecessarily restarted during normal navigation.");

        await coordinator.DisposeAsync();
    }

    private static async Task VerifySelectionChangeAndDelayedResponseIsolationAsync()
    {
        var factory = new FakePreviewHostFactory();
        var host1LoadStarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowHost2Response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        FakePreviewHostInstance? firstHostRef = null;
        factory.EnqueueHost(host =>
        {
            firstHostRef = host;
            host.LoadBehavior = (reqId, _, _) =>
            {
                host1LoadStarted.TrySetResult(reqId);
                return LoadBehaviorResult.Hang;
            };
        });
        factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
        {
            _ = Task.Run(async () =>
            {
                await allowHost2Response.Task;
                h.EmitLoaded(reqId, path);
            });
            return LoadBehaviorResult.Sent;
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromMilliseconds(100),
            defaultLoadTimeout: TimeSpan.FromMilliseconds(300),
            officeLoadTimeout: TimeSpan.FromMilliseconds(300),
            maxAutoRetries: 1);

        var activeGeneration = 1;
        var previewVisible = true;
        using var ctsA = new CancellationTokenSource();

        var taskA = coordinator.ExecuteLoadAsync(
            CreateRequest("req-A", 1, @"C:\dummy\A.xlsx", () => previewVisible && activeGeneration == 1),
            ctsA.Token);

        var firstReqId = await host1LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Require(firstReqId == "req-A", "First request did not reach host.");

        // Move selection to file B while A is still waiting.
        activeGeneration = 2;
        ctsA.Cancel();

        var outcomeA = await taskA;
        Require(outcomeA.Status == PreviewHostLoadStatus.Cancelled, $"Expected A to be Cancelled, got {outcomeA.Status}.");
        Require(outcomeA.RecoveryCount == 0, $"Cancelled request A must not trigger recovery (recoveries={outcomeA.RecoveryCount}).");
        Require(factory.CreatedHosts.Count == 1, $"Cancelled request A must not spawn a new host (hosts={factory.CreatedHosts.Count}).");

        // Now start file B on a new host after host1 disconnects, and fire a delayed response from host1 for A.
        firstHostRef!.SimulateDisconnect("old-host-died-later");
        using var ctsB = new CancellationTokenSource();
        var taskB = coordinator.ExecuteLoadAsync(
            CreateRequest("req-B", 2, @"C:\dummy\B.xlsx", () => previewVisible && activeGeneration == 2),
            ctsB.Token);

        // Wait briefly so B is actively waiting on host2
        await Task.Delay(40);
        Require(!taskB.IsCompleted, "Request B completed prematurely.");

        // Old host emits delayed Loaded & Failed events for A and even tries matching req-B from the wrong host instance.
        firstHostRef.EmitLoaded("req-A", @"C:\dummy\A.xlsx");
        firstHostRef.EmitFailed("req-B", "DoPreview", -1, "stale-host-error");
        await Task.Delay(30);
        Require(!taskB.IsCompleted, "Delayed response from old host corrupted or completed request B.");

        // Complete B normally
        allowHost2Response.TrySetResult();
        var outcomeB = await taskB;
        Require(outcomeB.Status == PreviewHostLoadStatus.Loaded && outcomeB.EffectiveRequestId == "req-B",
            $"Request B failed after stale host responses: {outcomeB.Status} ({outcomeB.Reason}).");

        // Verify F3 hide while waiting cancels without recovery retry
        previewVisible = false;
        var hiddenOutcome = await coordinator.ExecuteLoadAsync(
            CreateRequest("req-hidden", 3, @"C:\dummy\C.xlsx", () => previewVisible && activeGeneration == 3),
            CancellationToken.None);
        Require(hiddenOutcome.Status == PreviewHostLoadStatus.Cancelled && hiddenOutcome.RecoveryCount == 0,
            $"Hidden preview pane should cancel without recovery: {hiddenOutcome.Status}.");

        await coordinator.DisposeAsync();
    }

    private static async Task VerifyNoRestartOnHandlerErrorOrCancelAsync()
    {
        var factory = new FakePreviewHostFactory();
        factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
        {
            if (path.EndsWith("corrupt.xlsx", StringComparison.OrdinalIgnoreCase))
            {
                h.EmitFailed(reqId, "DoPreview", unchecked((int)0x80004005), "Protected view / handler error");
            }
            else
            {
                h.EmitLoaded(reqId, path);
            }
            return LoadBehaviorResult.Sent;
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromMilliseconds(100),
            defaultLoadTimeout: TimeSpan.FromMilliseconds(200),
            officeLoadTimeout: TimeSpan.FromMilliseconds(200),
            maxAutoRetries: 1);

        var failed = await coordinator.ExecuteLoadAsync(
            CreateRequest("req-corrupt", 1, @"C:\dummy\corrupt.xlsx", () => true),
            CancellationToken.None);

        Require(failed.Status == PreviewHostLoadStatus.FailedHandler, $"Expected FailedHandler, got {failed.Status}.");
        Require(failed.Attempts == 1 && failed.RecoveryCount == 0, $"Handler error must not retry/restart: attempts={failed.Attempts} recoveries={failed.RecoveryCount}.");
        Require(factory.CreatedHosts.Count == 1 && !factory.CreatedHosts[0].Disposed, "Host was unnecessarily restarted on handler error.");

        var nextOk = await coordinator.ExecuteLoadAsync(
            CreateRequest("req-good", 2, @"C:\dummy\good.xlsx", () => true),
            CancellationToken.None);

        Require(nextOk.Status == PreviewHostLoadStatus.Loaded && factory.CreatedHosts.Count == 1,
            $"Same host should serve next file without restart: status={nextOk.Status} hosts={factory.CreatedHosts.Count}.");

        await coordinator.DisposeAsync();
    }

    private static async Task VerifyProcessManagerIpcAndNonBlockingDisposeAsync()
    {
        // 1. Unconnected SendMessageAsync returns false (does not silently succeed)
        using (var unconnected = new PreviewHostProcessManager())
        {
            var sent = await unconnected.LoadPreviewAsync("primary", @"C:\dummy\a.xlsx", "{00000000-0000-0000-0000-000000000000}", 400, 300, "req-unconnected");
            Require(!sent, "LoadPreviewAsync returned true when host was not connected.");
        }

        // 2. Ready handshake timeout does not hang StartAsync
        {
            var pipeName = $"FileKakari.TestReadyTimeout.{Guid.NewGuid():N}";
            using var serverPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var serverTask = Task.Run(async () =>
            {
                await serverPipe.WaitForConnectionAsync();
                using var reader = new StreamReader(serverPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                _ = await reader.ReadLineAsync();
                // Intentionally never send Ready
                await Task.Delay(500);
            });

            using var mgr = new PreviewHostProcessManager(null, pipeName, "token-timeout", (_, _, _) => null);
            var sw = Stopwatch.StartNew();
            var started = await mgr.StartAsync(
                connectTimeout: TimeSpan.FromMilliseconds(500),
                readyTimeout: TimeSpan.FromMilliseconds(120));
            sw.Stop();
            Require(!started, "StartAsync unexpectedly succeeded when server never sent Ready.");
            Require(sw.ElapsedMilliseconds < 2000, $"Ready timeout took too long: {sw.ElapsedMilliseconds}ms.");
            await mgr.DisposeAsync();
            try { serverPipe.Dispose(); } catch { }
            try { await serverTask; } catch { }
        }

        // 3. Connected pipe EOF triggers OnDisconnected, subsequent send returns false, and Dispose() does not block caller
        {
            var pipeName = $"FileKakari.TestDisconnect.{Guid.NewGuid():N}";
            var token = "token-disconnect";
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
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new ReadyEvent { ProtocolVersion = 1, HostProcessId = 4242 }));
                    await writer.FlushAsync();
                    await closePipeTcs.Task;
                }
                finally
                {
                    serverPipe.Dispose();
                }
            });

            var disconnectedReason = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var mgr = new PreviewHostProcessManager(null, pipeName, token, (_, _, _) => null);
            mgr.OnDisconnected += reason => disconnectedReason.TrySetResult(reason);

            var started = await mgr.StartAsync(
                connectTimeout: TimeSpan.FromMilliseconds(1000),
                readyTimeout: TimeSpan.FromMilliseconds(1000));
            Require(started && mgr.IsConnected && mgr.HostProcessId == 4242, "Manager failed to connect to test pipe server.");

            // Drop server pipe to simulate abrupt host exit/disconnect
            closePipeTcs.TrySetResult();
            var reason = await disconnectedReason.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Require(!string.IsNullOrEmpty(reason), "OnDisconnected did not report a reason.");
            Require(!mgr.IsConnected, "Manager remained IsConnected=true after pipe EOF.");

            var sentAfterDisconnect = await mgr.SendMessageAsync(new PingCommand { RequestId = "ping-after-eof" });
            Require(!sentAfterDisconnect, "SendMessageAsync returned true after pipe disconnect.");

            var disposeSw = Stopwatch.StartNew();
            mgr.Dispose();
            disposeSw.Stop();
            Require(disposeSw.ElapsedMilliseconds < 100, $"Dispose() blocked caller thread for {disposeSw.ElapsedMilliseconds}ms.");
            await mgr.DisposeAsync();
            await serverTask;
        }
    }

    private static Task VerifyPreviewHostServerQueueBehaviorAsync()
    {
        using var server = new PreviewHostServer($"queue-test-{Guid.NewGuid():N}", Environment.ProcessId, "test-token");
        var processCommand = typeof(PreviewHostServer).GetMethod("ProcessCommand", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var activeReqField = typeof(PreviewHostServer).GetField("_activeRequestId", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // Queue req-old followed immediately by req-new before STA runs: req-old must be skipped before load.
        processCommand.Invoke(server, [JsonSerializer.Serialize(new
        {
            type = "LoadPreview",
            requestId = "req-old",
            paneId = "primary",
            filePath = @"C:\nonexistent\old.xlsx",
            previewHandlerClsid = "{00000000-0000-0000-0000-000000000000}",
            widthPx = 400,
            heightPx = 300
        })]);
        processCommand.Invoke(server, [JsonSerializer.Serialize(new
        {
            type = "LoadPreview",
            requestId = "req-new",
            paneId = "primary",
            filePath = @"C:\nonexistent\new.xlsx",
            previewHandlerClsid = "{00000000-0000-0000-0000-000000000000}",
            widthPx = 400,
            heightPx = 300
        })]);

        Require((string?)activeReqField.GetValue(server) == "req-new", "PreviewHostServer did not track latest LoadPreview requestId.");

        // UnloadPreview must clear _activeRequestId so queued LoadPreview is skipped before executing.
        processCommand.Invoke(server, [JsonSerializer.Serialize(new
        {
            type = "UnloadPreview",
            requestId = "req-unload",
            paneId = "primary"
        })]);
        Require(string.IsNullOrEmpty((string?)activeReqField.GetValue(server)), "UnloadPreview did not clear _activeRequestId.");

        server.ProcessPendingStaActions();
        server.RequestShutdown();
        server.ProcessPendingStaActions();
        return Task.CompletedTask;
    }

    private static async Task VerifySendLoadHangTimesOutAndRecoversAsync()
    {
        var releaseHungSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakePreviewHostFactory();
        factory.EnqueueHost(host => host.CustomSendLoadAsync = (_, _, _, _, _, _) => releaseHungSend.Task);
        factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(15);
                h.EmitLoaded(reqId, path);
            });
            return LoadBehaviorResult.Sent;
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromMilliseconds(100),
            defaultLoadTimeout: TimeSpan.FromMilliseconds(80),
            officeLoadTimeout: TimeSpan.FromMilliseconds(80),
            maxAutoRetries: 1);

        var loadTask = coordinator.ExecuteLoadAsync(
            CreateRequest("req-send-hang", 1, @"C:\dummy\hang-send.xlsx", () => true),
            CancellationToken.None);

        var completedInTime = await Task.WhenAny(loadTask, Task.Delay(TimeSpan.FromSeconds(2))) == loadTask;
        Require(completedInTime, "ExecuteLoadAsync hung when SendLoadPreviewAsync never completed.");

        var outcome = await loadTask;
        Require(outcome.Status == PreviewHostLoadStatus.Loaded, $"Expected Loaded after send-hang timeout recovery, got {outcome.Status} ({outcome.Reason}).");
        Require(outcome.Attempts == 2 && outcome.RecoveryCount == 1, $"Expected 2 attempts / 1 recovery, got attempts={outcome.Attempts} recoveries={outcome.RecoveryCount}.");
        Require(outcome.EffectiveRequestId == "req-send-hang-r1", $"Expected retry requestId 'req-send-hang-r1', got '{outcome.EffectiveRequestId}'.");
        Require(factory.CreatedHosts.Count == 2 && factory.CreatedHosts[0].Disposed, "Hung host was not disposed and replaced.");

        // Releasing the old hung send after recovery must not interfere with the new host.
        releaseHungSend.TrySetResult(false);
        await Task.Delay(25);
        Require(!factory.CreatedHosts[1].Disposed && factory.CreatedHosts[1].IsConnected, "Delayed completion of old hung send interfered with recovered host.");

        var followUp = await coordinator.ExecuteLoadAsync(
            CreateRequest("req-after-send-hang", 2, @"C:\dummy\next.xlsx", () => true),
            CancellationToken.None);
        Require(followUp.Status == PreviewHostLoadStatus.Loaded && factory.CreatedHosts.Count == 2,
            $"Follow-up load on recovered host failed or caused extra restart: status={followUp.Status} hosts={factory.CreatedHosts.Count}.");

        await coordinator.DisposeAsync();
    }

    private static async Task VerifyStaleRequestNotSentAfterDelayedGetSizeAsync()
    {
        var factory = new FakePreviewHostFactory();
        FakePreviewHostInstance? sharedHost = null;
        factory.EnqueueHost(host =>
        {
            sharedHost = host;
            host.LoadBehavior = (reqId, path, h) =>
            {
                h.EmitLoaded(reqId, path);
                return LoadBehaviorResult.Sent;
            };
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromMilliseconds(150),
            defaultLoadTimeout: TimeSpan.FromMilliseconds(500),
            officeLoadTimeout: TimeSpan.FromMilliseconds(500),
            maxAutoRetries: 1);

        var activeGeneration = 1;
        var aSizeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseASize = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ctsA = new CancellationTokenSource();

        var requestA = new PreviewHostLoadRequest(
            BaseRequestId: "req-A-delayed-size",
            Generation: 1,
            PaneId: "primary",
            FilePath: @"C:\dummy\A.xlsx",
            Clsid: "{00020827-0000-0000-C000-000000000046}",
            GetSizePxAsync: () =>
            {
                aSizeEntered.TrySetResult();
                return releaseASize.Task;
            },
            IsStillValid: () => activeGeneration == 1);

        var taskA = coordinator.ExecuteLoadAsync(requestA, ctsA.Token);
        await aSizeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // While A is waiting for GetSizePxAsync, user selects B; B completes on the same host.
        activeGeneration = 2;
        ctsA.Cancel();

        var requestB = CreateRequest("req-B-current", 2, @"C:\dummy\B.xlsx", () => activeGeneration == 2);
        var outcomeB = await coordinator.ExecuteLoadAsync(requestB, CancellationToken.None);
        Require(outcomeB.Status == PreviewHostLoadStatus.Loaded, $"Request B did not load: {outcomeB.Status} ({outcomeB.Reason}).");

        // Now complete A's delayed GetSizePxAsync; A must NOT send LoadPreview to the host.
        releaseASize.TrySetResult((800, 600));
        var outcomeA = await taskA.WaitAsync(TimeSpan.FromSeconds(2));
        Require(outcomeA.Status == PreviewHostLoadStatus.Cancelled, $"Expected request A to be Cancelled, got {outcomeA.Status}.");
        await Task.Delay(25);

        Require(sharedHost is not null, "Shared host was not created.");
        Require(!sharedHost!.SentLoadRequestIds.Contains("req-A-delayed-size"),
            $"Stale request A was sent after delayed GetSizePxAsync. Sent={string.Join(",", sharedHost.SentLoadRequestIds)}");
        Require(sharedHost.SentLoadRequestIds.SequenceEqual(["req-B-current"]),
            $"Unexpected load requests sent to host: {string.Join(",", sharedHost.SentLoadRequestIds)}");

        // Sub-case 2: GetSizePxAsync completes synchronously right as IsStillValid becomes false (even without CancellationToken)
        var stillValidC = true;
        var requestC = new PreviewHostLoadRequest(
            BaseRequestId: "req-C-invalid-after-size",
            Generation: 3,
            PaneId: "primary",
            FilePath: @"C:\dummy\C.xlsx",
            Clsid: "{00020827-0000-0000-C000-000000000046}",
            GetSizePxAsync: () =>
            {
                stillValidC = false;
                return Task.FromResult((800, 600));
            },
            IsStillValid: () => stillValidC);

        var outcomeC = await coordinator.ExecuteLoadAsync(requestC, CancellationToken.None);
        Require(outcomeC.Status == PreviewHostLoadStatus.Cancelled, $"Expected request C to be Cancelled after size invalidated, got {outcomeC.Status}.");
        Require(!sharedHost.SentLoadRequestIds.Contains("req-C-invalid-after-size"),
            $"Stale request C was sent even though IsStillValid became false during GetSizePxAsync. Sent={string.Join(",", sharedHost.SentLoadRequestIds)}");

        await coordinator.DisposeAsync();
    }

    private static async Task VerifyAttachHangTimesOutAndRecoversAsync()
    {
        var neverCompletesAttach = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakePreviewHostFactory();
        factory.EnqueueHost(host => host.CustomEnsureAttachedAsync = (_, _, _) => neverCompletesAttach.Task);
        factory.EnqueueHost(host => host.LoadBehavior = (reqId, path, h) =>
        {
            h.EmitLoaded(reqId, path);
            return LoadBehaviorResult.Sent;
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromMilliseconds(80),
            defaultLoadTimeout: TimeSpan.FromMilliseconds(200),
            officeLoadTimeout: TimeSpan.FromMilliseconds(200),
            maxAutoRetries: 1);

        var loadTask = coordinator.ExecuteLoadAsync(
            CreateRequest("req-attach-hang", 1, @"C:\dummy\attach-hang.xlsx", () => true),
            CancellationToken.None);

        var completedInTime = await Task.WhenAny(loadTask, Task.Delay(TimeSpan.FromSeconds(2))) == loadTask;
        Require(completedInTime, "ExecuteLoadAsync hung when EnsureAttachedAsync never completed.");

        var outcome = await loadTask;
        Require(outcome.Status == PreviewHostLoadStatus.Loaded && outcome.RecoveryCount == 1 && factory.CreatedHosts.Count == 2,
            $"Attach-hang recovery failed: status={outcome.Status} recoveries={outcome.RecoveryCount} hosts={factory.CreatedHosts.Count}");
        Require(factory.CreatedHosts[0].Disposed, "Attach-hung host was not disposed.");

        neverCompletesAttach.TrySetResult(false);
        await coordinator.DisposeAsync();
    }

    private static async Task VerifyProcessManagerSendLockTimeoutAsync()
    {
        var pipeName = $"FileKakari.TestSendLockTimeout.{Guid.NewGuid():N}";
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
                await writer.WriteLineAsync(JsonSerializer.Serialize(new ReadyEvent { ProtocolVersion = 1, HostProcessId = 5151 }));
                await writer.FlushAsync();
                await closePipeTcs.Task;
            }
            finally
            {
                serverPipe.Dispose();
            }
        });

        var mgr = new PreviewHostProcessManager(null, pipeName, "token-lock", (_, _, _) => null);
        try
        {
            var started = await mgr.StartAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            Require(started && mgr.IsConnected, "Manager failed to connect for send-lock timeout test.");

            // Hold _sendLock to simulate a stalled preceding write.
            var sendLock = (SemaphoreSlim)typeof(PreviewHostProcessManager).GetField("_sendLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(mgr)!;
            await sendLock.WaitAsync();
            try
            {
                using var sendTimeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
                var sw = Stopwatch.StartNew();
                var sent = await mgr.LoadPreviewAsync("primary", @"C:\dummy\locked.xlsx", "{00020827-0000-0000-C000-000000000046}", 800, 600, "req-locked", sendTimeoutCts.Token);
                sw.Stop();

                Require(!sent, "LoadPreviewAsync unexpectedly returned true while _sendLock was held.");
                Require(sw.ElapsedMilliseconds < 1500, $"LoadPreviewAsync did not honor send cancellation timeout (elapsed={sw.ElapsedMilliseconds}ms).");
            }
            finally
            {
                sendLock.Release();
            }
        }
        finally
        {
            closePipeTcs.TrySetResult();
            await mgr.DisposeAsync();
            await serverTask;
        }
    }

    private static async Task VerifyCancelActiveAttemptCancelsPendingSendOnRealPipeAsync()
    {
        var pipeName = $"FileKakari.TestCancelSend.{Guid.NewGuid():N}";
        var receivedLoadRequestIds = new ConcurrentQueue<string>();
        var receivedUnloadRequestIds = new ConcurrentQueue<string>();
        var unloadReceivedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bLoadedOnServerTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopServerCts = new CancellationTokenSource();

        var serverPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await serverPipe.WaitForConnectionAsync(stopServerCts.Token);
                using var reader = new StreamReader(serverPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                using var writer = new StreamWriter(serverPipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true);

                var initLine = await reader.ReadLineAsync(stopServerCts.Token);
                if (initLine is null) return;

                await writer.WriteLineAsync(JsonSerializer.Serialize(new ReadyEvent { ProtocolVersion = 1, HostProcessId = 6161 }));
                await writer.FlushAsync();

                while (!stopServerCts.IsCancellationRequested && serverPipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync(stopServerCts.Token);
                    if (line is null) break;

                    using var doc = JsonDocument.Parse(line);
                    var type = doc.RootElement.GetProperty("type").GetString();
                    var reqId = doc.RootElement.TryGetProperty("requestId", out var r) ? r.GetString() ?? "" : "";

                    if (type == "LoadPreview")
                    {
                        receivedLoadRequestIds.Enqueue(reqId);
                        var filePath = doc.RootElement.GetProperty("filePath").GetString() ?? "";
                        await writer.WriteLineAsync(JsonSerializer.Serialize(new PreviewLoadedEvent
                        {
                            RequestId = reqId,
                            PaneId = "primary",
                            FilePath = filePath,
                            ElapsedMs = 5
                        }));
                        await writer.FlushAsync();
                        if (reqId == "req-after-supersede-B")
                        {
                            bLoadedOnServerTcs.TrySetResult(reqId);
                        }
                    }
                    else if (type == "UnloadPreview")
                    {
                        receivedUnloadRequestIds.Enqueue(reqId);
                        unloadReceivedTcs.TrySetResult(reqId);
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

        var factory = new RealPipePreviewHostFactory(pipeName, "token-cancel-send");
        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(5),
            officeLoadTimeout: TimeSpan.FromSeconds(5),
            maxAutoRetries: 1);

        try
        {
            // Warm up host once so we can hold its _sendLock deterministically.
            var warmup = await coordinator.ExecuteLoadAsync(
                CreateRequest("req-warmup", 1, @"C:\dummy\warmup.xlsx", () => true),
                CancellationToken.None);
            Require(warmup.Status == PreviewHostLoadStatus.Loaded, $"Warmup failed: {warmup.Status} ({warmup.Reason}).");
            Require(factory.CreatedCount == 1 && factory.CurrentManager is not null, "Expected single real-pipe host after warmup.");

            var sendLock = (SemaphoreSlim)typeof(PreviewHostProcessManager).GetField("_sendLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(factory.CurrentManager)!;

            // Case 1: CancelActiveAttempt("settings-page-opened") WITHOUT cancelling caller CancellationToken
            await sendLock.WaitAsync();
            try
            {
                var loadTask = coordinator.ExecuteLoadAsync(
                    CreateRequest("req-cancelled-settings", 2, @"C:\dummy\settings.xlsx", () => true),
                    CancellationToken.None);

                await WaitUntilSendWaitingAsync(sendLock, loadTask);
                coordinator.CancelActiveAttempt("settings-page-opened");

                var outcome = await loadTask.WaitAsync(TimeSpan.FromSeconds(2));
                Require(outcome.Status == PreviewHostLoadStatus.Cancelled,
                    $"Case 1 (settings-page-opened) expected Cancelled, got {outcome.Status} ({outcome.Reason}).");
            }
            finally
            {
                sendLock.Release();
            }

            await Task.Delay(80);
            Require(!receivedLoadRequestIds.Contains("req-cancelled-settings"),
                $"Cancelled LoadPreview (settings-page-opened) leaked to pipe after _sendLock release. Received={string.Join(",", receivedLoadRequestIds)}");
            Require(factory.CreatedCount == 1 && factory.CurrentManager!.IsConnected,
                "Case 1 caused unexpected host disconnect or restart.");

            // Case 2: CancelActiveAttempt("superseded-by-schedule") WITHOUT cancelling caller CancellationToken, then run B
            await sendLock.WaitAsync();
            Task<PreviewHostLoadOutcome> supersededTask;
            try
            {
                supersededTask = coordinator.ExecuteLoadAsync(
                    CreateRequest("req-cancelled-superseded", 3, @"C:\dummy\superseded.xlsx", () => true),
                    CancellationToken.None);

                await WaitUntilSendWaitingAsync(sendLock, supersededTask);
                coordinator.CancelActiveAttempt("superseded-by-schedule");

                var supersededOutcome = await supersededTask.WaitAsync(TimeSpan.FromSeconds(2));
                Require(supersededOutcome.Status == PreviewHostLoadStatus.Cancelled,
                    $"Case 2 (superseded-by-schedule) expected Cancelled, got {supersededOutcome.Status} ({supersededOutcome.Reason}).");
            }
            finally
            {
                sendLock.Release();
            }

            var outcomeB = await coordinator.ExecuteLoadAsync(
                CreateRequest("req-after-supersede-B", 4, @"C:\dummy\B.xlsx", () => true),
                CancellationToken.None);
            Require(outcomeB.Status == PreviewHostLoadStatus.Loaded, $"Follow-up request B failed: {outcomeB.Status} ({outcomeB.Reason}).");
            await bLoadedOnServerTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Require(!receivedLoadRequestIds.Contains("req-cancelled-superseded"),
                $"Cancelled LoadPreview (superseded-by-schedule) leaked to pipe after _sendLock release. Received={string.Join(",", receivedLoadRequestIds)}");
            Require(factory.CreatedCount == 1 && factory.CurrentManager!.IsConnected,
                "Case 2 caused unexpected host disconnect or restart.");

            // Case 3: UnloadPreviewAsync cancels waiting LoadPreview WITHOUT cancelling caller CancellationToken
            await sendLock.WaitAsync();
            Task<bool> unloadTask;
            try
            {
                var loadBeforeUnload = coordinator.ExecuteLoadAsync(
                    CreateRequest("req-cancelled-unload", 5, @"C:\dummy\unload.xlsx", () => true),
                    CancellationToken.None);

                await WaitUntilSendWaitingAsync(sendLock, loadBeforeUnload);
                unloadTask = coordinator.UnloadPreviewAsync("primary", "req-unload-verify");

                var unloadCancelOutcome = await loadBeforeUnload.WaitAsync(TimeSpan.FromSeconds(2));
                Require(unloadCancelOutcome.Status == PreviewHostLoadStatus.Cancelled,
                    $"Case 3 (UnloadPreviewAsync) expected Cancelled, got {unloadCancelOutcome.Status} ({unloadCancelOutcome.Reason}).");
            }
            finally
            {
                sendLock.Release();
            }

            var unloadSent = await unloadTask.WaitAsync(TimeSpan.FromSeconds(2));
            Require(unloadSent, "UnloadPreviewAsync did not send after _sendLock release.");
            await unloadReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(50);

            Require(!receivedLoadRequestIds.Contains("req-cancelled-unload"),
                $"Cancelled LoadPreview (unload) leaked to pipe after _sendLock release. Received={string.Join(",", receivedLoadRequestIds)}");
            Require(receivedUnloadRequestIds.Contains("req-unload-verify"),
                "UnloadPreview command was not received by server.");
            Require(factory.CreatedCount == 1 && factory.CurrentManager!.IsConnected,
                "Case 3 caused unexpected host disconnect or restart.");
        }
        finally
        {
            stopServerCts.Cancel();
            await coordinator.DisposeAsync();
            await serverTask;
            stopServerCts.Dispose();
        }
    }

    private static async Task VerifyCancelDisposeRaceRepeatedAsync()
    {
        var iterations = 200;
        if (int.TryParse(Environment.GetEnvironmentVariable("FILEKAKARI_PREVIEW_STRESS_ITERATIONS"), out var configured) && configured > 0)
        {
            iterations = configured;
        }

        var pipeName = $"FileKakari.TestCancelDisposeRace.{Guid.NewGuid():N}";
        var leakedLoadCount = 0;
        var leakedSample = new ConcurrentQueue<string>();
        var sentinelReceivedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopServerCts = new CancellationTokenSource();

        var serverPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await serverPipe.WaitForConnectionAsync(stopServerCts.Token);
                using var reader = new StreamReader(serverPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
                using var writer = new StreamWriter(serverPipe, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true);

                var initLine = await reader.ReadLineAsync(stopServerCts.Token);
                if (initLine is null) return;

                await writer.WriteLineAsync(JsonSerializer.Serialize(new ReadyEvent { ProtocolVersion = 1, HostProcessId = 7171 }));
                await writer.FlushAsync();

                while (!stopServerCts.IsCancellationRequested && serverPipe.IsConnected)
                {
                    var line = await reader.ReadLineAsync(stopServerCts.Token);
                    if (line is null) break;

                    using var doc = JsonDocument.Parse(line);
                    var type = doc.RootElement.GetProperty("type").GetString();
                    var reqId = doc.RootElement.TryGetProperty("requestId", out var r) ? r.GetString() ?? "" : "";

                    if (type == "LoadPreview")
                    {
                        var filePath = doc.RootElement.GetProperty("filePath").GetString() ?? "";
                        if (reqId.StartsWith("req-race-", StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref leakedLoadCount);
                            if (leakedSample.Count < 10)
                            {
                                leakedSample.Enqueue(reqId);
                            }
                        }

                        await writer.WriteLineAsync(JsonSerializer.Serialize(new PreviewLoadedEvent
                        {
                            RequestId = reqId,
                            PaneId = "primary",
                            FilePath = filePath,
                            ElapsedMs = 1
                        }));
                        await writer.FlushAsync();

                        if (reqId == "req-sentinel-flush")
                        {
                            sentinelReceivedTcs.TrySetResult(reqId);
                        }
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

        var factory = new RealPipePreviewHostFactory(pipeName, "token-cancel-dispose-race");
        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromSeconds(1),
            defaultLoadTimeout: TimeSpan.FromSeconds(5),
            officeLoadTimeout: TimeSpan.FromSeconds(5),
            maxAutoRetries: 1);

        try
        {
            var warmup = await coordinator.ExecuteLoadAsync(
                CreateRequest("req-warmup-race", 1, @"C:\dummy\warmup.xlsx", () => true),
                CancellationToken.None);
            Require(warmup.Status == PreviewHostLoadStatus.Loaded, $"Warmup failed: {warmup.Status} ({warmup.Reason}).");
            Require(factory.CreatedCount == 1 && factory.CurrentManager is not null, "Expected single real-pipe host.");

            var sendLock = (SemaphoreSlim)typeof(PreviewHostProcessManager).GetField("_sendLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(factory.CurrentManager)!;
            var sw = Stopwatch.StartNew();

            await sendLock.WaitAsync();
            try
            {
                for (var i = 0; i < iterations; i++)
                {
                    var reqId = $"req-race-{i}";
                    var loadTask = coordinator.ExecuteLoadAsync(
                        CreateRequest(reqId, i + 2, @"C:\dummy\race.xlsx", () => true),
                        CancellationToken.None);

                    coordinator.CancelActiveAttempt("stress-cancel");
                    var outcome = await loadTask.WaitAsync(TimeSpan.FromSeconds(2));
                    Require(outcome.Status == PreviewHostLoadStatus.Cancelled,
                        $"Iteration {i} expected Cancelled, got {outcome.Status} ({outcome.Reason}).");
                }
            }
            finally
            {
                sendLock.Release();
            }

            // Send a sentinel LoadPreview to flush any queued pipe writes on the same connection.
            var sentinelOutcome = await coordinator.ExecuteLoadAsync(
                CreateRequest("req-sentinel-flush", iterations + 10, @"C:\dummy\sentinel.xlsx", () => true),
                CancellationToken.None);
            Require(sentinelOutcome.Status == PreviewHostLoadStatus.Loaded, $"Sentinel load failed: {sentinelOutcome.Status}.");
            await sentinelReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            sw.Stop();

            var leaked = Volatile.Read(ref leakedLoadCount);
            Require(leaked == 0,
                $"Leaked {leaked} cancelled LoadPreview request(s) across {iterations} iterations. Sample={string.Join(",", leakedSample)}");
            Require(factory.CreatedCount == 1 && factory.CurrentManager!.IsConnected,
                $"Host unexpectedly restarted or disconnected during {iterations}-iteration stress test (hosts={factory.CreatedCount}).");
            Console.WriteLine($"[CancelDisposeRace] iterations={iterations} leaked=0 elapsedMs={sw.ElapsedMilliseconds}");
        }
        finally
        {
            stopServerCts.Cancel();
            await coordinator.DisposeAsync();
            await serverTask;
            stopServerCts.Dispose();
        }
    }

    private static async Task WaitUntilSendWaitingAsync(SemaphoreSlim sendLock, Task loadTask)
    {
        // Give ExecuteLoadAsync time to reach PreviewHostProcessManager._sendLock.WaitAsync.
        for (var i = 0; i < 40; i++)
        {
            if (loadTask.IsCompleted)
            {
                return;
            }
            await Task.Delay(5);
        }
    }

    private sealed class RealPipePreviewHostFactory : IPreviewHostFactory
    {
        private readonly string _pipeName;
        private readonly string _token;

        public RealPipePreviewHostFactory(string pipeName, string token)
        {
            _pipeName = pipeName;
            _token = token;
        }

        public int CreatedCount { get; private set; }
        public PreviewHostProcessManager? CurrentManager { get; private set; }

        public async Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken)
        {
            var manager = new PreviewHostProcessManager(null, _pipeName, _token, (_, _, _) => null);
            var started = await manager.StartAsync(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), cancellationToken);
            if (!started)
            {
                await manager.DisposeAsync();
                return null;
            }

            CreatedCount++;
            CurrentManager = manager;
            return new RealPipePreviewHostInstance(manager);
        }
    }

    private sealed class RealPipePreviewHostInstance : IPreviewHostInstance
    {
        private readonly PreviewHostProcessManager _manager;

        public RealPipePreviewHostInstance(PreviewHostProcessManager manager)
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

        public Task DisposeAsync()
        {
            _manager.OnPreviewLoaded -= HandleLoaded;
            _manager.OnPreviewFailed -= HandleFailed;
            _manager.OnDisconnected -= HandleDisconnected;
            return _manager.DisposeAsync();
        }
    }

    private static PreviewHostLoadRequest CreateRequest(string requestId, int generation, string path, Func<bool> isStillValid)
    {
        return new PreviewHostLoadRequest(
            BaseRequestId: requestId,
            Generation: generation,
            PaneId: "primary",
            FilePath: path,
            Clsid: "{00020827-0000-0000-C000-000000000046}",
            GetSizePxAsync: () => Task.FromResult((800, 600)),
            IsStillValid: isStillValid);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task VerifyAttachProcessErrorEarlyRecoveryAsync()
    {
        var factory = new FakePreviewHostFactory();
        // Host 1: hangs in EnsureAttachedAsync, emits matching ProcessError after 25ms.
        factory.EnqueueHost(host =>
        {
            host.CustomEnsureAttachedAsync = async (reqId, timeout, ct) =>
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(25);
                    host.EmitProcessError(reqId, "STA action error: Preview window creation failed.");
                });
                await Task.Delay(Timeout.Infinite, ct);
                return false;
            };
        });
        // Host 2: attaches and loads cleanly.
        factory.EnqueueHost(host => host.AttachResult = true);

        var attachTimeout = TimeSpan.FromMilliseconds(2000);
        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: attachTimeout,
            defaultLoadTimeout: TimeSpan.FromSeconds(2),
            officeLoadTimeout: TimeSpan.FromSeconds(2),
            maxAutoRetries: 1);

        var sw = Stopwatch.StartNew();
        var outcome = await coordinator.ExecuteLoadAsync(CreateRequest("req-attach-procerr", 1, @"C:\test\doc.pdf", () => true), CancellationToken.None);
        sw.Stop();

        Console.WriteLine($"[AttachEarlyRecovery] attachTimeoutMs={attachTimeout.TotalMilliseconds:F0} recoveredMs={sw.ElapsedMilliseconds} status={outcome.Status} attempts={outcome.Attempts} recoveries={outcome.RecoveryCount}");
        Require(outcome.Status == PreviewHostLoadStatus.Loaded, $"Expected Loaded after early attach recovery, got {outcome.Status} ({outcome.Reason}).");
        Require(outcome.Attempts == 2 && outcome.RecoveryCount == 1, $"Expected attempts=2 recoveries=1, got attempts={outcome.Attempts} recoveries={outcome.RecoveryCount}.");
        Require(sw.ElapsedMilliseconds < 800,
            $"Attach ProcessError did not trigger early recovery (waited {sw.ElapsedMilliseconds}ms vs {attachTimeout.TotalMilliseconds:F0}ms timeout).");
        Require(factory.CreatedHosts.Count == 2 && factory.CreatedHosts[0].Disposed && factory.CreatedHosts[0].TotalEventSubscriberCount == 0,
            "Failed host was not disposed/unsubscribed cleanly after early attach recovery.");
        await coordinator.DisposeAsync();
    }

    private static async Task VerifyAttachUnrelatedProcessErrorDoesNotRestartAsync()
    {
        // Case A & B: Wrong RequestId and empty RequestId during Attach wait MUST be ignored (0 restarts).
        var factory = new FakePreviewHostFactory();
        factory.EnqueueHost(host =>
        {
            host.CustomEnsureAttachedAsync = async (reqId, _, ct) =>
            {
                // Emit unrelated requestId and empty requestId ProcessError while waiting for Attach.
                host.EmitProcessError("unrelated-other-req", "STA action error: unrelated");
                host.EmitProcessError("", "STA action error: background no-request-id");
                await Task.Delay(40, ct);
                return true;
            };
        });

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromSeconds(2),
            defaultLoadTimeout: TimeSpan.FromSeconds(2),
            officeLoadTimeout: TimeSpan.FromSeconds(2),
            maxAutoRetries: 1);

        var outcomeA = await coordinator.ExecuteLoadAsync(CreateRequest("req-attach-ignore-1", 1, @"C:\test\a.pdf", () => true), CancellationToken.None);
        Require(outcomeA.Status == PreviewHostLoadStatus.Loaded && outcomeA.Attempts == 1 && outcomeA.RecoveryCount == 0 && factory.CreatedHosts.Count == 1,
            $"Unrelated/empty ProcessError during Attach unexpectedly restarted host: status={outcomeA.Status} attempts={outcomeA.Attempts} hosts={factory.CreatedHosts.Count}");

        // Case D: ProcessError after Attach succeeded (while idle / during Load) MUST NOT restart host.
        var activeHost = factory.CreatedHosts[0];
        activeHost.CustomEnsureAttachedAsync = null;
        activeHost.AttachResult = true;
        activeHost.LoadBehavior = (reqId, path, h) =>
        {
            _ = Task.Run(async () =>
            {
                h.EmitProcessError(reqId, "non-attach process error during load");
                await Task.Delay(25);
                h.EmitLoaded(reqId, path);
            });
            return LoadBehaviorResult.Sent;
        };
        var outcomeD = await coordinator.ExecuteLoadAsync(CreateRequest("req-post-attach-err", 2, @"C:\test\b.pdf", () => true), CancellationToken.None);
        Require(outcomeD.Status == PreviewHostLoadStatus.Loaded && outcomeD.Attempts == 1 && outcomeD.RecoveryCount == 0 && factory.CreatedHosts.Count == 1,
            $"ProcessError after Attach unexpectedly restarted host: status={outcomeD.Status} hosts={factory.CreatedHosts.Count}");
        await coordinator.DisposeAsync();

        // Case C: Stale/previous host emitting ProcessError with the NEW host's RequestId MUST NOT restart the new host.
        var staleFactory = new FakePreviewHostFactory();
        FakePreviewHostInstance? host1Ref = null;
        staleFactory.EnqueueHost(host =>
        {
            host1Ref = host;
            host.CustomEnsureAttachedAsync = async (reqId, timeout, ct) =>
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(15);
                    host.EmitProcessError(reqId, "host1 attach failed");
                });
                await Task.Delay(Timeout.Infinite, ct);
                return false;
            };
        });
        staleFactory.EnqueueHost(host =>
        {
            host.CustomEnsureAttachedAsync = async (reqId, _, ct) =>
            {
                // While Host 2 is attaching for reqId ("req-stale-host-r1"), OLD Host 1 emits a matching RequestId error!
                host1Ref!.EmitProcessError(reqId, "stale host1 late error with host2 requestId");
                await Task.Delay(40, ct);
                return true;
            };
        });

        var staleCoordinator = new PreviewHostSessionCoordinator(
            staleFactory,
            attachTimeout: TimeSpan.FromSeconds(2),
            defaultLoadTimeout: TimeSpan.FromSeconds(2),
            officeLoadTimeout: TimeSpan.FromSeconds(2),
            maxAutoRetries: 1);

        var outcomeC = await staleCoordinator.ExecuteLoadAsync(CreateRequest("req-stale-host", 1, @"C:\test\c.pdf", () => true), CancellationToken.None);
        Require(outcomeC.Status == PreviewHostLoadStatus.Loaded && outcomeC.Attempts == 2 && outcomeC.RecoveryCount == 1 && staleFactory.CreatedHosts.Count == 2,
            $"Stale host ProcessError affected replacement host: status={outcomeC.Status} attempts={outcomeC.Attempts} hosts={staleFactory.CreatedHosts.Count}");
        await staleCoordinator.DisposeAsync();
    }

    private static async Task VerifyAttachProcessErrorRespectsRetryLimitAsync()
    {
        var factory = new FakePreviewHostFactory();
        // Both Host 1 and Host 2 fail Attach via matching ProcessError -> must stop at maxAutoRetries=1 without waiting 2000ms.
        for (var i = 0; i < 2; i++)
        {
            factory.EnqueueHost(host =>
            {
                host.CustomEnsureAttachedAsync = async (reqId, timeout, ct) =>
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(15);
                        host.EmitProcessError(reqId, "STA action error: Preview SetWindowPos failed.");
                    });
                    await Task.Delay(Timeout.Infinite, ct);
                    return false;
                };
            });
        }
        // Host 3: healthy host for subsequent selection recovery.
        factory.EnqueueHost(host => host.AttachResult = true);

        var coordinator = new PreviewHostSessionCoordinator(
            factory,
            attachTimeout: TimeSpan.FromMilliseconds(2000),
            defaultLoadTimeout: TimeSpan.FromSeconds(2),
            officeLoadTimeout: TimeSpan.FromSeconds(2),
            maxAutoRetries: 1);

        var sw = Stopwatch.StartNew();
        var failed = await coordinator.ExecuteLoadAsync(CreateRequest("req-attach-limit", 1, @"C:\test\limit.pdf", () => true), CancellationToken.None);
        sw.Stop();

        Require(failed.Status == PreviewHostLoadStatus.FailedHost && failed.Attempts == 2 && failed.RecoveryCount == 1 && factory.CreatedHosts.Count == 2,
            $"Retry limit not respected on repeated Attach ProcessError: status={failed.Status} attempts={failed.Attempts} recoveries={failed.RecoveryCount} hosts={factory.CreatedHosts.Count}");
        Require(failed.Reason.StartsWith("attach-process-error:", StringComparison.Ordinal),
            $"Expected attach-process-error reason, got '{failed.Reason}'.");
        Require(sw.ElapsedMilliseconds < 800,
            $"Repeated Attach ProcessError waited for timeout instead of failing early (elapsed={sw.ElapsedMilliseconds}ms).");

        // Next user selection recovers cleanly on Host 3.
        var recovered = await coordinator.ExecuteLoadAsync(CreateRequest("req-attach-next", 2, @"C:\test\next.pdf", () => true), CancellationToken.None);
        Require(recovered.Status == PreviewHostLoadStatus.Loaded && recovered.Attempts == 1 && recovered.RecoveryCount == 0 && factory.CreatedHosts.Count == 3,
            $"Next selection failed to recover after attach retry limit: status={recovered.Status} attempts={recovered.Attempts} hosts={factory.CreatedHosts.Count}");
        await coordinator.DisposeAsync();
    }

    private static async Task VerifyAttachProcessErrorCancelRaceRecoversAsync()
    {
        // Case 1: Deterministic synchronous cancellation callback completes attachTask BEFORE PendingAttach.TryFail reaches _errorTcs.TrySetResult.
        {
            var factory = new FakePreviewHostFactory();
            factory.EnqueueHost(host =>
            {
                host.CustomEnsureAttachedAsync = (reqId, timeout, ct) =>
                {
                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.None);
                    ct.Register(() =>
                    {
                        tcs.TrySetCanceled(ct);
                        // Hold CancelToken() synchronously so attachTask cancellation strictly precedes _errorTcs.TrySetResult.
                        Thread.Sleep(40);
                    });
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(15);
                        host.EmitProcessError(reqId, "sync-cancel-race");
                    });
                    return tcs.Task;
                };
            });
            factory.EnqueueHost(host => host.AttachResult = true);

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromSeconds(2),
                defaultLoadTimeout: TimeSpan.FromSeconds(2),
                officeLoadTimeout: TimeSpan.FromSeconds(2),
                maxAutoRetries: 1);

            var outcome = await coordinator.ExecuteLoadAsync(CreateRequest("req-sync-cancel-race", 1, @"C:\test\sync.pdf", () => true), CancellationToken.None);
            Require(outcome.Status == PreviewHostLoadStatus.Loaded && outcome.Attempts == 2 && outcome.RecoveryCount == 1 && factory.CreatedHosts.Count == 2,
                $"Synchronous cancel race misclassified ProcessError as Cancelled instead of recovering: status={outcome.Status} attempts={outcome.Attempts} recoveries={outcome.RecoveryCount} reason={outcome.Reason}");
            await coordinator.DisposeAsync();
        }

        // Case 2: Task.WaitAsync attach wait with ProcessError -> early recovery (repeated to cover scheduling order).
        for (var round = 0; round < 5; round++)
        {
            var factory = new FakePreviewHostFactory();
            factory.EnqueueHost(host =>
            {
                host.CustomEnsureAttachedAsync = async (reqId, timeout, ct) =>
                {
                    var neverAttached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(10);
                        host.EmitProcessError(reqId, $"wait-async-race-{round}");
                    });
                    return await neverAttached.Task.WaitAsync(timeout, ct);
                };
            });
            factory.EnqueueHost(host => host.AttachResult = true);

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromSeconds(2),
                defaultLoadTimeout: TimeSpan.FromSeconds(2),
                officeLoadTimeout: TimeSpan.FromSeconds(2),
                maxAutoRetries: 1);

            var outcome = await coordinator.ExecuteLoadAsync(CreateRequest($"req-waitasync-race-{round}", round + 1, @"C:\test\waitasync.pdf", () => true), CancellationToken.None);
            Require(outcome.Status == PreviewHostLoadStatus.Loaded && outcome.Attempts == 2 && outcome.RecoveryCount == 1,
                $"Task.WaitAsync attach wait failed to recover (round={round}): status={outcome.Status} attempts={outcome.Attempts} recoveries={outcome.RecoveryCount} reason={outcome.Reason}");
            await coordinator.DisposeAsync();
        }

        // Case 3: Task.Delay attach wait (both throwing OCE and returning false on cancel) -> early recovery.
        {
            var factory = new FakePreviewHostFactory();
            factory.EnqueueHost(host =>
            {
                host.CustomEnsureAttachedAsync = async (reqId, timeout, ct) =>
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(10);
                        host.EmitProcessError(reqId, "delay-cancel-returns-false");
                    });
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        return false;
                    }
                    return false;
                };
            });
            factory.EnqueueHost(host => host.AttachResult = true);

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromSeconds(2),
                defaultLoadTimeout: TimeSpan.FromSeconds(2),
                officeLoadTimeout: TimeSpan.FromSeconds(2),
                maxAutoRetries: 1);

            var outcome = await coordinator.ExecuteLoadAsync(CreateRequest("req-delay-race", 1, @"C:\test\delay.pdf", () => true), CancellationToken.None);
            Require(outcome.Status == PreviewHostLoadStatus.Loaded && outcome.Attempts == 2 && outcome.RecoveryCount == 1,
                $"Task.Delay attach wait failed to recover: status={outcome.Status} attempts={outcome.Attempts} recoveries={outcome.RecoveryCount} reason={outcome.Reason}");
            await coordinator.DisposeAsync();
        }

        // Case 4a: External caller cancellation during Attach wait -> Cancelled with 0 restarts.
        {
            var factory = new FakePreviewHostFactory();
            var attachEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            factory.EnqueueHost(host =>
            {
                host.CustomEnsureAttachedAsync = async (reqId, timeout, ct) =>
                {
                    attachEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return false;
                };
            });

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromSeconds(2),
                defaultLoadTimeout: TimeSpan.FromSeconds(2),
                officeLoadTimeout: TimeSpan.FromSeconds(2),
                maxAutoRetries: 1);

            using var callerCts = new CancellationTokenSource();
            var loadTask = coordinator.ExecuteLoadAsync(CreateRequest("req-ext-cancel-attach", 1, @"C:\test\ext.pdf", () => true), callerCts.Token);
            await attachEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            callerCts.Cancel();

            var outcome = await loadTask.WaitAsync(TimeSpan.FromSeconds(2));
            Require(outcome.Status == PreviewHostLoadStatus.Cancelled && outcome.RecoveryCount == 0 && factory.CreatedHosts.Count == 1 && !factory.CreatedHosts[0].Disposed,
                $"External cancellation during Attach unexpectedly triggered recovery/restart: status={outcome.Status} recoveries={outcome.RecoveryCount} hosts={factory.CreatedHosts.Count}");
            await coordinator.DisposeAsync();
        }

        // Case 4b: Subsequent Load supersedes Attach wait -> old Load Cancelled with 0 restarts, new Load succeeds on same host.
        {
            var factory = new FakePreviewHostFactory();
            var attachAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstAttach = 1;
            factory.EnqueueHost(host =>
            {
                host.CustomEnsureAttachedAsync = async (reqId, timeout, ct) =>
                {
                    if (Interlocked.Exchange(ref firstAttach, 0) == 1)
                    {
                        attachAEntered.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                        return false;
                    }
                    return true;
                };
            });

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromSeconds(2),
                defaultLoadTimeout: TimeSpan.FromSeconds(2),
                officeLoadTimeout: TimeSpan.FromSeconds(2),
                maxAutoRetries: 1);

            var loadATask = coordinator.ExecuteLoadAsync(CreateRequest("req-attach-superseded-a", 1, @"C:\test\a.pdf", () => true), CancellationToken.None);
            await attachAEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var loadB = await coordinator.ExecuteLoadAsync(CreateRequest("req-attach-superseded-b", 2, @"C:\test\b.pdf", () => true), CancellationToken.None);
            var loadA = await loadATask.WaitAsync(TimeSpan.FromSeconds(2));

            Require(loadA.Status == PreviewHostLoadStatus.Cancelled && loadA.RecoveryCount == 0,
                $"Superseded Attach did not cancel cleanly without recovery: status={loadA.Status} recoveries={loadA.RecoveryCount}");
            Require(loadB.Status == PreviewHostLoadStatus.Loaded && loadB.RecoveryCount == 0 && factory.CreatedHosts.Count == 1,
                $"Subsequent Load B did not reuse healthy host: status={loadB.Status} recoveries={loadB.RecoveryCount} hosts={factory.CreatedHosts.Count}");
            await coordinator.DisposeAsync();
        }

        // Case 5: Repeated synchronous cancel-race ProcessError still respects maxAutoRetries=1 and preserves attach-process-error reason.
        {
            var factory = new FakePreviewHostFactory();
            for (var i = 0; i < 2; i++)
            {
                factory.EnqueueHost(host =>
                {
                    host.CustomEnsureAttachedAsync = (reqId, timeout, ct) =>
                    {
                        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.None);
                        ct.Register(() =>
                        {
                            tcs.TrySetCanceled(ct);
                            Thread.Sleep(30);
                        });
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(10);
                            host.EmitProcessError(reqId, "sync-cancel-limit");
                        });
                        return tcs.Task;
                    };
                });
            }

            var coordinator = new PreviewHostSessionCoordinator(
                factory,
                attachTimeout: TimeSpan.FromSeconds(2),
                defaultLoadTimeout: TimeSpan.FromSeconds(2),
                officeLoadTimeout: TimeSpan.FromSeconds(2),
                maxAutoRetries: 1);

            var outcome = await coordinator.ExecuteLoadAsync(CreateRequest("req-sync-cancel-limit", 1, @"C:\test\sync-limit.pdf", () => true), CancellationToken.None);
            Require(outcome.Status == PreviewHostLoadStatus.FailedHost && outcome.Attempts == 2 && outcome.RecoveryCount == 1 && factory.CreatedHosts.Count == 2,
                $"Repeated sync-cancel-race ProcessError did not respect retry limit: status={outcome.Status} attempts={outcome.Attempts} recoveries={outcome.RecoveryCount} hosts={factory.CreatedHosts.Count}");
            Require(outcome.Reason == "attach-process-error:sync-cancel-limit",
                $"Expected exact failure reason 'attach-process-error:sync-cancel-limit', got '{outcome.Reason}'.");
            await coordinator.DisposeAsync();
        }
    }

    private static async Task VerifyPreviewHostServerAttachErrorCarriesRequestIdAsync()
    {
        var pipeName = $"FileKakari.TestAttachProcErr.{Guid.NewGuid():N}";
        using var serverPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var clientPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var waitConnTask = serverPipe.WaitForConnectionAsync();
        await clientPipe.ConnectAsync(2000);
        await waitConnTask;

        using var server = new PreviewHostServer(pipeName, Process.GetCurrentProcess().Id, "token");
        using var serverWriter = new StreamWriter(serverPipe, new UTF8Encoding(false), leaveOpen: true);
        using var clientReader = new StreamReader(clientPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);

        typeof(PreviewHostServer)
            .GetField("_pipeServer", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(server, serverPipe);
        typeof(PreviewHostServer)
            .GetField("_writer", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(server, serverWriter);

        var processCommand = typeof(PreviewHostServer)
            .GetMethod("ProcessCommand", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // Send Attach with an invalid parentHwnd (-1) so CreateWindowEx / AttachToParent throws Win32Exception on STA.
        var attachJson = JsonSerializer.Serialize(new AttachCommand
        {
            RequestId = "req-attach-win32-fail",
            ParentHwnd = -1,
            PaneId = "active-pane",
            WidthPx = 400,
            HeightPx = 300,
            DpiX = 1.0,
            DpiY = 1.0
        });
        processCommand.Invoke(server, [attachJson]);
        server.ProcessPendingStaActions();

        var line = await clientReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Require(!string.IsNullOrWhiteSpace(line), "PreviewHostServer did not emit ProcessErrorEventMessage when Attach threw.");

        var evt = JsonSerializer.Deserialize<ProcessErrorEvent>(line!);
        Require(evt is not null && evt.Type == "ProcessError", $"Expected ProcessError event, got '{line}'.");
        Require(string.Equals(evt!.RequestId, "req-attach-win32-fail", StringComparison.Ordinal),
            $"PreviewHostServer Attach ProcessError lost RequestId! Expected 'req-attach-win32-fail', got '{evt.RequestId}'. Line={line}");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(IntPtr hThread, out long ct, out long et, out long kt, out long ut);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool QueryThreadCycleTime(IntPtr hThread, out ulong cycleTime);

    private static async Task VerifyStaEventDrivenIdleAndLatencyAsync()
    {
        using var server = new PreviewHostServer($"test-sta-idle-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
        var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loopReady = new ManualResetEventSlim(false);
        StaLoopStats stats = default;
        ulong cyclesBeforeIdle = 0;
        ulong cyclesAfterIdle = 0;
        long cpuTicksBeforeIdle = 0;
        long cpuTicksAfterIdle = 0;
        IntPtr staThreadPseudoHandle = IntPtr.Zero;

        var staThread = new Thread(() =>
        {
            server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
            staThreadPseudoHandle = GetCurrentThread();
            stats = FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();

        Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "STA message loop did not start in time.");

        // Capture thread CPU / cycles right before 1000ms idle period (on the STA thread itself).
        using var snap1 = new ManualResetEventSlim(false);
        server.EnqueueStaAction(() =>
        {
            QueryThreadCycleTime(GetCurrentThread(), out cyclesBeforeIdle);
            GetThreadTimes(GetCurrentThread(), out _, out _, out var k, out var u);
            cpuTicksBeforeIdle = k + u;
            snap1.Set();
        });
        Require(snap1.Wait(TimeSpan.FromSeconds(2)), "Initial STA snapshot did not execute.");

        // 1000ms pure idle: event-driven loop should remain blocked in MsgWaitForMultipleObjectsEx with 0 periodic wakeups.
        await Task.Delay(1000);

        using var snap2 = new ManualResetEventSlim(false);
        server.EnqueueStaAction(() =>
        {
            QueryThreadCycleTime(GetCurrentThread(), out cyclesAfterIdle);
            GetThreadTimes(GetCurrentThread(), out _, out _, out var k, out var u);
            cpuTicksAfterIdle = k + u;
            snap2.Set();
        });
        Require(snap2.Wait(TimeSpan.FromSeconds(2)), "Post-idle STA snapshot did not execute.");

        // Measure 30 unaligned STA enqueue-to-start latencies (same 3.5ms spin offset as pre-fix baseline).
        var latenciesMs = new double[30];
        using var actionDone = new ManualResetEventSlim(false);
        for (var i = 0; i < latenciesMs.Length; i++)
        {
            var spinSw = Stopwatch.StartNew();
            while (spinSw.Elapsed.TotalMilliseconds < 3.5)
            {
                Thread.SpinWait(50);
            }

            actionDone.Reset();
            var idx = i;
            var sw = Stopwatch.StartNew();
            server.EnqueueStaAction(() =>
            {
                sw.Stop();
                latenciesMs[idx] = sw.Elapsed.TotalMilliseconds;
                actionDone.Set();
            }, $"lat-{i}");
            Require(actionDone.Wait(TimeSpan.FromSeconds(2)), $"Latency probe action {i} timed out.");
        }

        server.RequestShutdown();
        Require(staThread.Join(TimeSpan.FromSeconds(2)), "STA thread did not exit after RequestShutdown.");
        Require(server.ShutdownState == 2, $"Expected ShutdownState=2, got {server.ShutdownState}.");

        Array.Sort(latenciesMs);
        double sum = 0;
        foreach (var v in latenciesMs) sum += v;
        var avgMs = sum / latenciesMs.Length;
        var p50Ms = latenciesMs[latenciesMs.Length / 2];
        var p95Ms = latenciesMs[(int)(latenciesMs.Length * 0.95)];
        var maxMs = latenciesMs[^1];
        var idleCpuMs = (cpuTicksAfterIdle - cpuTicksBeforeIdle) / 10000.0;
        var idleCycles = cyclesAfterIdle >= cyclesBeforeIdle ? cyclesAfterIdle - cyclesBeforeIdle : 0UL;

        // Total wakeups across entire test (snap1 + snap2 + 30 latency actions + shutdown <= ~36; zero periodic 10ms polling wakeups!).
        Console.WriteLine(
            $"[StaEventLoopMetrics] totalWakeups={stats.WaitWakeupCount} idle1000msCpuMs={idleCpuMs:F3} idle1000msCycles={idleCycles} " +
            $"latencyAvgMs={avgMs:F3} latencyP50Ms={p50Ms:F3} latencyP95Ms={p95Ms:F3} latencyMaxMs={maxMs:F3}");

        // With 10ms polling, 1000ms idle alone produces ~63 wakeups plus ~33 during latency loop (~96+ total).
        // With event-driven MsgWaitForMultipleObjectsEx, total wakeups must be close to the exact signal count (<= 45).
        Require(stats.WaitWakeupCount <= 45,
            $"STA loop woke up too many times ({stats.WaitWakeupCount}); periodic polling may still be active.");
        Require(avgMs < 2.0,
            $"Event-driven STA enqueue-to-start latency was too high (avg={avgMs:F3}ms, max={maxMs:F3}ms).");
    }

    private static Task VerifyStaBurstOrderingAndNoDropsAsync()
    {
        using var server = new PreviewHostServer($"test-sta-burst-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
        var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loopReady = new ManualResetEventSlim(false);
        var executed = new List<int>(300);
        var allOnSta = true;
        var staThreadManagedId = 0;
        using var burst1Done = new ManualResetEventSlim(false);
        using var burst2Done = new ManualResetEventSlim(false);

        var staThread = new Thread(() =>
        {
            staThreadManagedId = Environment.CurrentManagedThreadId;
            server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
            FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();

        Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "STA burst test loop did not start.");

        // Burst 1: 150 rapid consecutive actions.
        for (var i = 0; i < 150; i++)
        {
            var seq = i;
            server.EnqueueStaAction(() =>
            {
                if (Environment.CurrentManagedThreadId != staThreadManagedId
                    || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                {
                    allOnSta = false;
                }
                executed.Add(seq);
                if (seq == 149) burst1Done.Set();
            }, $"burst-{seq}");
        }
        Require(burst1Done.Wait(TimeSpan.FromSeconds(2)), "Burst 1 did not complete in time.");

        // Brief idle pause so STA returns to MsgWaitForMultipleObjectsEx, then Burst 2: 150 more rapid actions.
        Thread.Sleep(25);
        for (var i = 150; i < 300; i++)
        {
            var seq = i;
            server.EnqueueStaAction(() =>
            {
                if (Environment.CurrentManagedThreadId != staThreadManagedId
                    || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                {
                    allOnSta = false;
                }
                executed.Add(seq);
                if (seq == 299) burst2Done.Set();
            }, $"burst-{seq}");
        }
        Require(burst2Done.Wait(TimeSpan.FromSeconds(2)), "Burst 2 did not complete in time.");

        server.RequestShutdown();
        Require(staThread.Join(TimeSpan.FromSeconds(2)), "STA thread did not exit after burst test.");
        Require(allOnSta, "One or more STA actions did not execute on the STA thread.");
        Require(executed.Count == 300, $"Expected 300 executed STA actions, got {executed.Count}.");
        for (var i = 0; i < 300; i++)
        {
            Require(executed[i] == i, $"STA action order mismatch at index {i}: expected {i}, got {executed[i]}.");
        }

        return Task.CompletedTask;
    }

    private static Task VerifyStaShutdownLifecycleAndWmQuitAsync()
    {
        // Case 1: Startup-immediate shutdown (RequestShutdown called BEFORE RunMessageLoop begins).
        {
            using var server = new PreviewHostServer($"test-sta-shut-start-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
            var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.RequestShutdown();

            StaLoopStats stats = default;
            var staThread = new Thread(() =>
            {
                server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
                stats = FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task);
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(staThread.Join(TimeSpan.FromSeconds(2)), "Startup-immediate shutdown did not exit STA loop.");
            Require(server.ShutdownState == 2 && stats.WaitWakeupCount == 0,
                $"Startup-immediate shutdown unexpected state (ShutdownState={server.ShutdownState}, wakeups={stats.WaitWakeupCount}).");
        }

        // Case 2: Shutdown while idle waiting in MsgWaitForMultipleObjectsEx.
        {
            using var server = new PreviewHostServer($"test-sta-shut-idle-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
            var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loopReady = new ManualResetEventSlim(false);
            var staThread = new Thread(() =>
            {
                server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
                FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "Idle-shutdown STA loop did not start.");
            Thread.Sleep(50);

            var sw = Stopwatch.StartNew();
            server.RequestShutdown();
            Require(staThread.Join(TimeSpan.FromSeconds(2)), "Idle shutdown did not exit STA loop.");
            sw.Stop();
            Require(server.ShutdownState == 2 && sw.ElapsedMilliseconds < 500,
                $"Idle shutdown failed/slow (ShutdownState={server.ShutdownState}, elapsedMs={sw.ElapsedMilliseconds}).");
        }

        // Case 3: Shutdown requested while STA is actively executing a running action.
        {
            using var server = new PreviewHostServer($"test-sta-shut-busy-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
            var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loopReady = new ManualResetEventSlim(false);
            using var actionStarted = new ManualResetEventSlim(false);
            using var releaseAction = new ManualResetEventSlim(false);
            var actionFinished = false;

            var staThread = new Thread(() =>
            {
                server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
                FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "Busy-shutdown STA loop did not start.");
            server.EnqueueStaAction(() =>
            {
                actionStarted.Set();
                releaseAction.Wait(TimeSpan.FromSeconds(2));
                actionFinished = true;
            }, "busy-action");

            Require(actionStarted.Wait(TimeSpan.FromSeconds(2)), "Busy action did not start.");
            server.RequestShutdown();
            releaseAction.Set();
            Require(staThread.Join(TimeSpan.FromSeconds(2)), "Busy shutdown did not exit STA loop.");
            Require(actionFinished && server.ShutdownState == 2,
                $"Busy shutdown state mismatch (actionFinished={actionFinished}, ShutdownState={server.ShutdownState}).");
        }

        // Case 4: WM_QUIT posted directly to STA thread while idle waiting.
        {
            using var server = new PreviewHostServer($"test-sta-wmquit-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
            var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loopReady = new ManualResetEventSlim(false);
            uint staWin32Tid = 0;

            var staThread = new Thread(() =>
            {
                staWin32Tid = FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId();
                server.SetStaThreadId(staWin32Tid);
                FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "WM_QUIT STA loop did not start.");
            Thread.Sleep(50);

            var posted = FileKakari.PreviewHost.NativeMethods.PostThreadMessage(
                staWin32Tid,
                FileKakari.PreviewHost.NativeMethods.WM_QUIT,
                IntPtr.Zero,
                IntPtr.Zero);
            Require(posted, "PostThreadMessage(WM_QUIT) failed — STA message queue was not initialized.");
            Require(staThread.Join(TimeSpan.FromSeconds(2)), "WM_QUIT did not terminate STA loop.");
            Require(server.ShutdownState == 2, $"WM_QUIT left unexpected ShutdownState={server.ShutdownState}.");
        }

        return Task.CompletedTask;
    }

    private static async Task VerifyStaExitsOnServerDisconnectAndFaultAsync()
    {
        // Case 1: Server task completes normally (IPC disconnect) while STA is idle -> immediate exit.
        {
            using var server = new PreviewHostServer($"test-sta-disc-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
            var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loopReady = new ManualResetEventSlim(false);

            var staThread = new Thread(() =>
            {
                server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
                FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "Disconnect STA loop did not start.");
            await Task.Delay(50);

            var sw = Stopwatch.StartNew();
            serverTcs.TrySetResult();
            Require(staThread.Join(TimeSpan.FromSeconds(2)), "STA loop did not exit when serverTask completed.");
            sw.Stop();
            Require(server.ShutdownState == 2 && sw.ElapsedMilliseconds < 500,
                $"Server disconnect exit failed/slow (ShutdownState={server.ShutdownState}, elapsedMs={sw.ElapsedMilliseconds}).");
        }

        // Case 2: Server task faults with an exception while STA is idle -> immediate clean exit (no hang).
        {
            using var server = new PreviewHostServer($"test-sta-fault-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
            var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loopReady = new ManualResetEventSlim(false);

            var staThread = new Thread(() =>
            {
                server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
                FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "Fault STA loop did not start.");
            await Task.Delay(50);

            serverTcs.TrySetException(new IOException("simulated server crash"));
            Require(staThread.Join(TimeSpan.FromSeconds(2)), "STA loop hung when serverTask faulted.");
            Require(server.ShutdownState == 2, $"Server fault left unexpected ShutdownState={server.ShutdownState}.");
        }

        // Case 3: Real NamedPipe disconnect stops reader task and terminates STA loop cleanly.
        {
            var pipeName = $"FileKakari.TestStaPipeDisc.{Guid.NewGuid():N}";
            using var serverPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var clientPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            var waitConn = serverPipe.WaitForConnectionAsync();
            await clientPipe.ConnectAsync(2000);
            await waitConn;

            using var server = new PreviewHostServer(pipeName, Process.GetCurrentProcess().Id, "token");
            using var serverReader = new StreamReader(serverPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
            using var loopReady = new ManualResetEventSlim(false);

            var readLoopTask = Task.Run(async () =>
            {
                try
                {
                    while (await serverReader.ReadLineAsync() is not null) { }
                }
                catch (IOException) { }
                finally
                {
                    server.RequestShutdown();
                }
            });

            var staThread = new Thread(() =>
            {
                server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
                FileKakari.PreviewHost.Program.RunMessageLoop(server, readLoopTask, () => loopReady.Set());
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "Real-pipe disconnect STA loop did not start.");
            await Task.Delay(40);

            // Disconnect parent/client pipe -> reader receives EOF -> RequestShutdown -> STA exits immediately.
            clientPipe.Dispose();
            await readLoopTask.WaitAsync(TimeSpan.FromSeconds(2));
            Require(staThread.Join(TimeSpan.FromSeconds(2)), "STA loop did not exit on real NamedPipe disconnect.");
            Require(server.ShutdownState == 2, $"Real-pipe disconnect left unexpected ShutdownState={server.ShutdownState}.");
        }
    }

    private static Task VerifyStaFairnessUnderContinuousLoadAsync()
    {
        // Test 1: Continuous Win32 message flood must NOT starve STA actions or Shutdown.
        // We create a message-only window on the STA thread whose WndProc re-posts WM_APP+1
        // until the STA action executes (bounded safety cap so pre-fix reproduction terminates cleanly for reporting).
        {
            using var server = new PreviewHostServer($"test-sta-win32-flood-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
            var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loopReady = new ManualResetEventSlim(false);
            using var staActionExecuted = new ManualResetEventSlim(false);

            const uint WM_FLOOD = FileKakari.PreviewHost.NativeMethods.WM_APP + 1;
            const int SafetyFloodCap = 500;
            var win32Handled = 0;
            var win32HandledWhenStaRan = -1;
            var staRan = 0;
            IntPtr msgHwnd = IntPtr.Zero;

            FileKakari.PreviewHost.NativeMethods.WndProcDelegate? wndProc = null;
            wndProc = (hWnd, msg, wParam, lParam) =>
            {
                if (msg == WM_FLOOD)
                {
                    var count = Interlocked.Increment(ref win32Handled);
                    // Continuously feed new Win32 messages while STA action has not yet run (up to safety cap).
                    if (Volatile.Read(ref staRan) == 0 && count < SafetyFloodCap)
                    {
                        PostMessage(hWnd, WM_FLOOD, IntPtr.Zero, IntPtr.Zero);
                    }
                    return IntPtr.Zero;
                }
                return FileKakari.PreviewHost.NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
            };

            var staThread = new Thread(() =>
            {
                server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
                var className = $"FileKakari_FairnessTest_{Guid.NewGuid():N}";
                var hInst = FileKakari.PreviewHost.NativeMethods.GetModuleHandle(null);
                var wc = new FileKakari.PreviewHost.NativeMethods.WNDCLASSEX
                {
                    cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FileKakari.PreviewHost.NativeMethods.WNDCLASSEX>(),
                    lpfnWndProc = wndProc,
                    hInstance = hInst,
                    lpszClassName = className
                };
                FileKakari.PreviewHost.NativeMethods.RegisterClassEx(ref wc);
                msgHwnd = FileKakari.PreviewHost.NativeMethods.CreateWindowEx(
                    0, className, "", 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, hInst, IntPtr.Zero);

                try
                {
                    FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
                }
                finally
                {
                    if (msgHwnd != IntPtr.Zero)
                    {
                        FileKakari.PreviewHost.NativeMethods.DestroyWindow(msgHwnd);
                    }
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(loopReady.Wait(TimeSpan.FromSeconds(2)) && msgHwnd != IntPtr.Zero, "Win32 flood test window/loop did not start.");

            // Kick off a continuous Win32 message storm (seed multiple queued messages) and enqueue an STA action.
            for (var i = 0; i < 8; i++)
            {
                PostMessage(msgHwnd, WM_FLOOD, IntPtr.Zero, IntPtr.Zero);
            }
            server.EnqueueStaAction(() =>
            {
                win32HandledWhenStaRan = Volatile.Read(ref win32Handled);
                Volatile.Write(ref staRan, 1);
                staActionExecuted.Set();
                server.RequestShutdown();
            }, "sta-under-win32-flood");

            Require(staActionExecuted.Wait(TimeSpan.FromSeconds(2)), "STA action did not execute during Win32 message flood.");
            Require(staThread.Join(TimeSpan.FromSeconds(2)), "STA loop did not exit after Shutdown under Win32 flood.");
            GC.KeepAlive(wndProc);

            Console.WriteLine($"[StaFairnessWin32Flood] win32HandledBeforeStaAction={win32HandledWhenStaRan} totalWin32Handled={win32Handled}");
            // With 64-message batch fairness, STA action must run well before the 500-message flood cap (at <= 64 + initial seed margin).
            Require(win32HandledWhenStaRan <= 128,
                $"STA action was starved by continuous Win32 messages (win32HandledWhenStaRan={win32HandledWhenStaRan}, cap={SafetyFloodCap}).");
            Require(server.ShutdownState == 2, $"Shutdown did not complete cleanly under Win32 flood (state={server.ShutdownState}).");
        }

        // Test 2: Continuous self-re-enqueuing STA action storm must NOT starve WM_QUIT processing.
        {
            using var server = new PreviewHostServer($"test-sta-storm-wmquit-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
            var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loopReady = new ManualResetEventSlim(false);
            using var stormStarted = new ManualResetEventSlim(false);

            const int SafetyStormCap = 500;
            uint staWin32Tid = 0;
            var staStormCount = 0;
            var wmQuitPostedAtCount = -1;

            var staThread = new Thread(() =>
            {
                staWin32Tid = FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId();
                server.SetStaThreadId(staWin32Tid);
                FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "STA storm test loop did not start.");

            Action? reEnqueueAction = null;
            reEnqueueAction = () =>
            {
                var c = Interlocked.Increment(ref staStormCount);
                if (c == 1)
                {
                    stormStarted.Set();
                }
                if (c < SafetyStormCap && server.ShutdownState == 0)
                {
                    server.EnqueueStaAction(reEnqueueAction!, $"storm-{c}");
                }
            };

            // Seed initial burst and let it continuously self-re-enqueue while posting WM_QUIT immediately.
            server.EnqueueStaAction(reEnqueueAction, "storm-0");
            Require(stormStarted.Wait(TimeSpan.FromSeconds(2)), "STA storm did not start.");

            wmQuitPostedAtCount = Volatile.Read(ref staStormCount);
            var posted = FileKakari.PreviewHost.NativeMethods.PostThreadMessage(
                staWin32Tid,
                FileKakari.PreviewHost.NativeMethods.WM_QUIT,
                IntPtr.Zero,
                IntPtr.Zero);
            Require(posted, "PostThreadMessage(WM_QUIT) failed during STA storm.");

            Require(staThread.Join(TimeSpan.FromSeconds(2)), "STA loop did not exit on WM_QUIT during STA storm.");
            var totalStormRan = Volatile.Read(ref staStormCount);
            Console.WriteLine($"[StaFairnessWmQuit] wmQuitPostedAt={wmQuitPostedAtCount} totalStormActionsRan={totalStormRan} shutdownState={server.ShutdownState}");

            // With 64-action batch fairness, WM_QUIT must be processed after at most ~1-2 batches (well below SafetyStormCap=500!).
            Require(totalStormRan < SafetyStormCap,
                $"WM_QUIT was starved by continuous STA actions (ran all {totalStormRan} actions up to cap={SafetyStormCap} before checking WM_QUIT!).");
            Require(server.ShutdownState == 2, $"Shutdown did not complete cleanly on WM_QUIT during STA storm (state={server.ShutdownState}).");
        }

        // Test 3: Continuous batch exceeding 64-item limit (e.g., 400 items) preserves exact FIFO order with zero drops.
        {
            using var server = new PreviewHostServer($"test-sta-batch-order-{Guid.NewGuid():N}", Process.GetCurrentProcess().Id, "token");
            var serverTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loopReady = new ManualResetEventSlim(false);
            using var allDone = new ManualResetEventSlim(false);
            const int TotalItems = 400;
            var results = new List<int>(TotalItems);
            var allSta = true;
            var staManagedId = 0;

            var staThread = new Thread(() =>
            {
                staManagedId = Environment.CurrentManagedThreadId;
                server.SetStaThreadId(FileKakari.PreviewHost.NativeMethods.GetCurrentThreadId());
                FileKakari.PreviewHost.Program.RunMessageLoop(server, serverTcs.Task, () => loopReady.Set());
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();

            Require(loopReady.Wait(TimeSpan.FromSeconds(2)), "Batch order STA loop did not start.");

            for (var i = 0; i < TotalItems; i++)
            {
                var seq = i;
                server.EnqueueStaAction(() =>
                {
                    if (Environment.CurrentManagedThreadId != staManagedId
                        || Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                    {
                        allSta = false;
                    }
                    results.Add(seq);
                    if (seq == TotalItems - 1) allDone.Set();
                }, $"batch-{seq}");
            }

            Require(allDone.Wait(TimeSpan.FromSeconds(2)), "400-item STA batch did not complete in time.");
            server.RequestShutdown();
            Require(staThread.Join(TimeSpan.FromSeconds(2)), "Batch order STA loop did not exit.");
            Require(allSta && results.Count == TotalItems && server.ShutdownState == 2,
                $"400-item batch failed invariants (allSta={allSta}, count={results.Count}, shutdown={server.ShutdownState}).");
            for (var i = 0; i < TotalItems; i++)
            {
                Require(results[i] == i, $"Batch FIFO order mismatch at {i}: got {results[i]}.");
            }
        }

        return Task.CompletedTask;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    private enum LoadBehaviorResult
    {
        Sent,
        SendFailed,
        Hang
    }

    private sealed class FakePreviewHostFactory : IPreviewHostFactory
    {
        private readonly Queue<Action<FakePreviewHostInstance>> _configurations = new();
        private int _nextPid = 10000;
        public List<FakePreviewHostInstance> CreatedHosts { get; } = new();

        public void EnqueueHost(Action<FakePreviewHostInstance> configure)
        {
            _configurations.Enqueue(configure);
        }

        public Task<IPreviewHostInstance?> CreateAndStartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var host = new FakePreviewHostInstance(Interlocked.Increment(ref _nextPid));
            if (_configurations.Count > 0)
            {
                _configurations.Dequeue()(host);
            }
            CreatedHosts.Add(host);
            return Task.FromResult<IPreviewHostInstance?>(host);
        }
    }

    private sealed class FakePreviewHostInstance : IPreviewHostInstance
    {
        private int _subscriberCount;
        private event Action<PreviewLoadedEvent>? _previewLoaded;
        private event Action<PreviewFailedEvent>? _previewFailed;
        private event Action<ProcessErrorEvent>? _processError;
        private event Action<string>? _disconnected;

        public FakePreviewHostInstance(int pid)
        {
            HostProcessId = pid;
        }

        public int HostProcessId { get; }
        public bool IsConnected { get; private set; } = true;
        public bool Disposed { get; private set; }
        public bool AttachResult { get; set; } = true;
        public int TotalEventSubscriberCount => Volatile.Read(ref _subscriberCount);
        public ConcurrentQueue<string> SentLoadRequestIds { get; } = new();
        public Func<string, TimeSpan, CancellationToken, Task<bool>>? CustomEnsureAttachedAsync { get; set; }
        public Func<string, string, string, int, int, string, Task<bool>>? CustomSendLoadAsync { get; set; }
        public Func<string, string, FakePreviewHostInstance, LoadBehaviorResult> LoadBehavior { get; set; } = (reqId, path, host) =>
        {
            host.EmitLoaded(reqId, path);
            return LoadBehaviorResult.Sent;
        };

        public event Action<PreviewLoadedEvent>? PreviewLoaded
        {
            add { _previewLoaded += value; Interlocked.Increment(ref _subscriberCount); }
            remove { _previewLoaded -= value; Interlocked.Decrement(ref _subscriberCount); }
        }

        public event Action<PreviewFailedEvent>? PreviewFailed
        {
            add { _previewFailed += value; Interlocked.Increment(ref _subscriberCount); }
            remove { _previewFailed -= value; Interlocked.Decrement(ref _subscriberCount); }
        }

        public event Action<ProcessErrorEvent>? ProcessError
        {
            add { _processError += value; Interlocked.Increment(ref _subscriberCount); }
            remove { _processError -= value; Interlocked.Decrement(ref _subscriberCount); }
        }

        public event Action<string>? Disconnected
        {
            add { _disconnected += value; Interlocked.Increment(ref _subscriberCount); }
            remove { _disconnected -= value; Interlocked.Decrement(ref _subscriberCount); }
        }

        public Task<bool> EnsureAttachedAsync(string requestId, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (CustomEnsureAttachedAsync is not null)
            {
                return CustomEnsureAttachedAsync(requestId, timeout, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(AttachResult && IsConnected && !Disposed);
        }

        public Task<bool> SendLoadPreviewAsync(string paneId, string filePath, string clsid, int widthPx, int heightPx, string requestId, CancellationToken cancellationToken = default)
        {
            SentLoadRequestIds.Enqueue(requestId);
            if (CustomSendLoadAsync is not null)
            {
                return CustomSendLoadAsync(paneId, filePath, clsid, widthPx, heightPx, requestId);
            }

            if (!IsConnected || Disposed)
            {
                return Task.FromResult(false);
            }

            var result = LoadBehavior(requestId, filePath, this);
            return Task.FromResult(result != LoadBehaviorResult.SendFailed);
        }

        public Task<bool> SendUnloadPreviewAsync(string paneId, string requestId)
        {
            return Task.FromResult(IsConnected && !Disposed);
        }

        public void EmitLoaded(string requestId, string filePath)
        {
            _previewLoaded?.Invoke(new PreviewLoadedEvent
            {
                RequestId = requestId,
                PaneId = "primary",
                FilePath = filePath,
                ElapsedMs = 12
            });
        }

        public void EmitFailed(string requestId, string stage, int errorCode, string message)
        {
            _previewFailed?.Invoke(new PreviewFailedEvent
            {
                RequestId = requestId,
                PaneId = "primary",
                Stage = stage,
                ErrorCode = errorCode,
                Message = message,
                ElapsedMs = 8
            });
        }

        public void EmitProcessError(string requestId, string message)
        {
            _processError?.Invoke(new ProcessErrorEvent
            {
                RequestId = requestId,
                ErrorMessage = message
            });
        }

        public void SimulateDisconnect(string reason)
        {
            IsConnected = false;
            _disconnected?.Invoke(reason);
        }

        public Task DisposeAsync()
        {
            IsConnected = false;
            Disposed = true;
            return Task.CompletedTask;
        }
    }
}
