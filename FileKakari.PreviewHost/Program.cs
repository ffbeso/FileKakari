using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FileKakari.PreviewHost;

internal readonly record struct StaLoopStats(long WaitWakeupCount);

internal static class Program
{
    internal const int MaxWin32MessagesPerIteration = 64;
    internal const int MaxStaActionsPerIteration = 64;

    [STAThread]
    private static void Main(string[] args)
    {
        // Default only. Each hosted window/COM action matches the actual parent context.
        try
        {
            if (!NativeMethods.SetProcessDpiAwarenessContext(NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                HostPerfLog.Write($"[DPI] Process default unchanged error={Marshal.GetLastWin32Error()}");
        }
        catch
        {
            // Fallback for older OS versions
        }

        string pipeName = "";
        int parentPid = 0;
        string token = "";

        // Parse Arguments: --pipe <PipeName> --parent-pid <PID> --token <Token>
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--pipe" && i + 1 < args.Length)
            {
                pipeName = args[++i];
            }
            else if (args[i] == "--parent-pid" && i + 1 < args.Length && int.TryParse(args[++i], out var pid))
            {
                parentPid = pid;
            }
            else if (args[i] == "--token" && i + 1 < args.Length)
            {
                token = args[++i];
            }
        }

        if (string.IsNullOrEmpty(pipeName) || parentPid <= 0 || string.IsNullOrEmpty(token))
        {
            return;
        }

        // Ensure the STA thread's Win32 message queue exists before exposing its thread ID or starting background IPC.
        NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);

        using var server = new PreviewHostServer(pipeName, parentPid, token);
        server.SetStaThreadId(NativeMethods.GetCurrentThreadId());

        // Run server in background Task; always request STA shutdown when RunAsync exits or faults.
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server.RunAsync().ConfigureAwait(false);
            }
            finally
            {
                server.RequestShutdown();
            }
        });

        RunMessageLoop(server, serverTask);
    }

    internal static StaLoopStats RunMessageLoop(PreviewHostServer server, Task serverTask, Action? onLoopReady = null)
    {
        // Ensure the STA message queue exists even when invoked directly from tests.
        NativeMethods.PeekMessage(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);

        // Immediately wake the STA loop if serverTask completes/faults while idle.
        _ = serverTask.ContinueWith(
            static (_, state) => ((PreviewHostServer)state!).RequestShutdown(),
            server,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        onLoopReady?.Invoke();

        long waitWakeupCount = 0;
        var safeWaitHandle = server.WakeWaitHandle.SafeWaitHandle;
        var handleRefAdded = false;
        try
        {
            safeWaitHandle.DangerousAddRef(ref handleRefAdded);
            var waitHandles = new[] { safeWaitHandle.DangerousGetHandle() };

            while (server.ShutdownState != 2)
            {
                var win32Processed = 0;
                while (win32Processed < MaxWin32MessagesPerIteration
                    && NativeMethods.PeekMessage(out var msg, IntPtr.Zero, 0, 0, NativeMethods.PM_REMOVE))
                {
                    win32Processed++;
                    if (msg.message == NativeMethods.WM_QUIT)
                    {
                        server.RequestShutdown();
                        break;
                    }

                    NativeMethods.TranslateMessage(ref msg);
                    NativeMethods.DispatchMessage(ref msg);
                }

                if (serverTask.IsCompleted && server.ShutdownState == 0)
                {
                    server.RequestShutdown();
                }

                var staBatchLimit = server.ShutdownState == 1 ? int.MaxValue : MaxStaActionsPerIteration;
                server.ProcessPendingStaActions(staBatchLimit);

                if (server.ShutdownState == 2)
                {
                    break;
                }

                // Re-check pending work right before waiting so leftover Win32 messages or STA actions continue immediately.
                if (win32Processed >= MaxWin32MessagesPerIteration
                    || server.HasPendingStaActions
                    || (serverTask.IsCompleted && server.ShutdownState == 0))
                {
                    continue;
                }

                var waitResult = NativeMethods.MsgWaitForMultipleObjectsEx(
                    1,
                    waitHandles,
                    NativeMethods.INFINITE,
                    NativeMethods.QS_ALLINPUT,
                    NativeMethods.MWMO_INPUTAVAILABLE);

                waitWakeupCount++;

                if (waitResult == NativeMethods.WAIT_FAILED)
                {
                    var err = Marshal.GetLastWin32Error();
                    HostPerfLog.Write($"[STA] MsgWaitForMultipleObjectsEx failed Win32Error={err}; requesting shutdown");
                    server.RequestShutdown();
                    server.ProcessPendingStaActions();
                    break;
                }
            }
        }
        finally
        {
            if (handleRefAdded)
            {
                safeWaitHandle.DangerousRelease();
            }
        }

        return new StaLoopStats(waitWakeupCount);
    }
}
