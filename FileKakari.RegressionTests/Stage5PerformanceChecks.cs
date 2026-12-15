using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using FileKakari;

internal static class Stage5PerformanceChecks
{
    public static async Task RunAllAsync(Func<string, Func<Task>, Task> checkAsync, string fixturesDirectory)
    {
        await checkAsync("stage5-logging-behavior-and-metrics", () => VerifyLoggingBehaviorAndMetricsAsync(fixturesDirectory));
        await checkAsync("stage5-image-extension-and-allocation-check", VerifyImageExtensionCheckAsync);
    }

    private static Task VerifyLoggingBehaviorAndMetricsAsync(string fixturesDirectory)
    {
        // Warmup JIT
        for (var i = 0; i < 100; i++)
        {
            _ = PerfLog.IsVerboseEnabled;
            _ = PerfLog.IsTimingEnabled;
            _ = PreviewDiagnostics.IsVerboseEnabled;
            PerfLog.Write($"warmup={i}");
            PerfLog.WriteVerbose($"warmup={i}");
            PreviewDiagnostics.Info("Bench", $"warmup={i}");
            PreviewDiagnostics.Verbose("Bench", $"warmup={i}");
            PreviewDiagnostics.LogTiming("warmup", "req-0", i, @"C:\dummy\sample.xlsx");
        }

        if (Environment.GetEnvironmentVariable("FILEKAKARI_STAGE5_BENCH") == "1")
        {
            const int iterations = 100_000;
            const string samplePath = @"C:\dummy\folder\report.xlsx";

            // 1. Env check properties
            var swEnv = Stopwatch.StartNew();
            var allocEnvBefore = GC.GetAllocatedBytesForCurrentThread();
            var acc = false;
            for (var i = 0; i < iterations; i++)
            {
                acc ^= PerfLog.IsVerboseEnabled;
                acc ^= PerfLog.IsTimingEnabled;
                acc ^= PreviewDiagnostics.IsVerboseEnabled;
            }
            var allocEnv = GC.GetAllocatedBytesForCurrentThread() - allocEnvBefore;
            swEnv.Stop();

            // 2. Disabled path: PerfLog.Write + WriteVerbose + PreviewDiagnostics.Info/Verbose/LogTiming
            if (!PerfLog.IsFileEnabled)
            {
                var swLog = Stopwatch.StartNew();
                var allocLogBefore = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < iterations; i++)
                {
                    PerfLog.Write($"step={i} file={Path.GetFileName(samplePath)}");
                    PerfLog.WriteVerbose($"verbose={i} file={Path.GetFileName(samplePath)}");
                    PreviewDiagnostics.Info("Preview", $"info={i} gen={i}");
                    PreviewDiagnostics.Verbose("Preview", $"verb={i} gen={i}");
                    PreviewDiagnostics.LogTiming("bench", "req-1", i, samplePath);
                }
                var allocLog = GC.GetAllocatedBytesForCurrentThread() - allocLogBefore;
                swLog.Stop();

                Console.WriteLine($"[Stage5Bench.LogDisabled] iterations={iterations} envMs={swEnv.Elapsed.TotalMilliseconds:F2} envAlloc={allocEnv} logMs={swLog.Elapsed.TotalMilliseconds:F2} logAlloc={allocLog} acc={acc}");
            }
            else
            {
                // 3. Enabled real-file write sample (500 writes) when FILEKAKARI_PERF_LOG is active
                const int enabledIterations = 500;
                var swEnabled = Stopwatch.StartNew();
                var allocEnabledBefore = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < enabledIterations; i++)
                {
                    PerfLog.Write($"enabled-bench={i}");
                    PreviewDiagnostics.Info("Preview", $"enabled-info={i}");
                }
                var allocEnabled = GC.GetAllocatedBytesForCurrentThread() - allocEnabledBefore;
                swEnabled.Stop();
                Console.WriteLine($"[Stage5Bench.LogEnabled] iterations={enabledIterations} envMs={swEnv.Elapsed.TotalMilliseconds:F2} envAlloc={allocEnv} writeMs={swEnabled.Elapsed.TotalMilliseconds:F2} writeAlloc={allocEnabled} acc={acc}");
            }
        }

        // Verify interpolated string handlers skip formatting & side effects when disabled (Release, no FILEKAKARI_PERF_LOG)
        if (!PerfLog.IsWriteEnabled)
        {
            var evalCount = 0;
            string SideEffect()
            {
                evalCount++;
                return "evaluated";
            }

            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            PerfLog.Write($"disabled={SideEffect()}");
            PerfLog.WriteVerbose($"disabled-v={SideEffect()}");
            PreviewDiagnostics.Info("Preview", $"disabled-info={SideEffect()}");
            PreviewDiagnostics.Error("Preview", $"disabled-err={SideEffect()}");
            PreviewDiagnostics.Verbose("Preview", $"disabled-verb={SideEffect()}");
            PreviewDiagnostics.LogTiming("disabled-step", "req-0", 1, @"C:\dummy\report.xlsx");
            var allocAfter = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

            Require(evalCount == 0, $"Interpolated arguments were evaluated when logging is disabled (evalCount={evalCount}).");
            Require(allocAfter == 0, $"Disabled diagnostic logging allocated {allocAfter} bytes.");
        }
        else if (PerfLog.IsFileEnabled && PerfLog.ConfiguredLogPath is { } logPath)
        {
            var marker = $"stage5-enabled-marker-{Guid.NewGuid():N}";
            PerfLog.Write($"write-{marker}");
            PreviewDiagnostics.Info("Stage5", $"info-{marker}");
            var text = File.ReadAllText(logPath);
            Require(text.Contains($"write-{marker}", StringComparison.Ordinal)
                && text.Contains($"[Stage5] info-{marker}", StringComparison.Ordinal),
                "Enabled PerfLog/PreviewDiagnostics did not write expected formatted lines.");
        }

        // Functional invariant: TimingLogBuffer still records & flushes properly
        var timingOut = Path.Combine(fixturesDirectory, "stage5-timing.log");
        var buf = new TimingLogBuffer(4);
        buf.Record("stage5-a");
        buf.Record("stage5-b");
        buf.SaveSnapshot(timingOut);
        var lines = File.ReadAllLines(timingOut);
        Require(lines.Length == 3 && lines[1].EndsWith("stage5-a") && lines[2].EndsWith("stage5-b"),
            "TimingLogBuffer snapshot regression.");

        return Task.CompletedTask;
    }

    private static Task VerifyImageExtensionCheckAsync()
    {
        string[] supported = [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".PNG", ".JPG", ".JPEG", ".GIF", ".BMP", ".WEBP"];
        string[] unsupported = [".txt", ".xlsx", ".pdf", ".mp4", ".svg", ""];

        foreach (var ext in supported)
        {
            var path = $@"C:\dummy\image{ext}";
            Require(BuiltInImagePreviewProvider.IsSupportedExtension(ext), $"Expected supported extension: {ext}");
            Require(BuiltInImagePreviewProvider.CanPreviewPath(path), $"Expected supported image path: {path}");
            Require(BuiltInImagePreviewProvider.Shared.CanPreview(path), $"Expected Shared.CanPreview true: {path}");
        }
        foreach (var ext in unsupported)
        {
            var path = $@"C:\dummy\file{ext}";
            Require(!BuiltInImagePreviewProvider.IsSupportedExtension(ext), $"Expected unsupported extension: {ext}");
            Require(!BuiltInImagePreviewProvider.CanPreviewPath(path), $"Expected unsupported image path: {path}");
            Require(!BuiltInImagePreviewProvider.Shared.CanPreview(path), $"Expected Shared.CanPreview false: {path}");
        }
        Require(!BuiltInImagePreviewProvider.CanPreviewPath(null), "Expected null path to return false.");
        Require(!BuiltInImagePreviewProvider.CanPreviewPath(""), "Expected empty path to return false.");
        Require(!BuiltInImagePreviewProvider.IsSupportedExtension((string?)null), "Expected null extension to return false.");

        // Verify zero-allocation extension check across repeated selection changes
        string[] paths =
        [
            @"C:\dummy\photos\img001.png",
            @"C:\dummy\photos\img002.JPG",
            @"C:\dummy\docs\sheet.xlsx",
            @"C:\dummy\docs\readme.md"
        ];
        for (var i = 0; i < 100; i++)
        {
            _ = BuiltInImagePreviewProvider.CanPreviewPath(paths[i & 3]);
        }

        const int iterations = 200_000;
        var sw = Stopwatch.StartNew();
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var hits = 0;
        for (var i = 0; i < iterations; i++)
        {
            if (BuiltInImagePreviewProvider.CanPreviewPath(paths[i & 3]))
            {
                hits++;
            }
        }
        var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        sw.Stop();

        Require(hits == 100_000, $"Unexpected image extension hit count: {hits}.");
        Require(alloc == 0, $"BuiltInImagePreviewProvider.CanPreviewPath allocated {alloc} bytes across {iterations} calls.");

        if (Environment.GetEnvironmentVariable("FILEKAKARI_STAGE5_BENCH") == "1")
        {
            Console.WriteLine($"[Stage5Bench.ImageCanPreview] mode=after iterations={iterations} hits={hits} ms={sw.Elapsed.TotalMilliseconds:F2} alloc={alloc}");
        }

        return Task.CompletedTask;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
