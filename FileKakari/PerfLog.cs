using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace FileKakari;

public static class PerfLog
{
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly string? LogPath = Environment.GetEnvironmentVariable("FILEKAKARI_PERF_LOG");
    private static readonly string? TimingPath = Environment.GetEnvironmentVariable("FILEKAKARI_TIMING_LOG");
    private static readonly TimingLogBuffer? TimingBuffer = string.IsNullOrWhiteSpace(TimingPath) ? null : new();
    private static readonly bool FileEnabled = !string.IsNullOrWhiteSpace(LogPath);
    private static readonly bool VerboseEnabled =
        string.Equals(Environment.GetEnvironmentVariable("FILEKAKARI_WORKSPACE_VERBOSE_LOG"), "1", StringComparison.Ordinal)
        || string.Equals(Environment.GetEnvironmentVariable("FILEKAKARI_DIAG_LOG"), "1", StringComparison.Ordinal);
    private static readonly bool TimingEnabled = TimingBuffer is not null || VerboseEnabled;

    internal static bool IsFileEnabled => FileEnabled;
    internal static bool HasTimingBuffer => TimingBuffer is not null;

#if DEBUG
    public static bool IsWriteEnabled => true;
#else
    public static bool IsWriteEnabled => FileEnabled;
#endif

    public static bool IsVerboseEnabled => VerboseEnabled;
    public static bool IsTimingEnabled => TimingEnabled;
    internal static bool IsVerboseWriteActive => VerboseEnabled && IsWriteEnabled;
    internal static bool IsTimingWriteActive => TimingBuffer is not null || IsVerboseWriteActive;

    public static void WriteTiming(string message)
    {
        if (TimingBuffer is not null) TimingBuffer.Record(message);
        else WriteVerbose(message);
    }

    public static void WriteTiming(ref PerfLogTimingInterpolatedStringHandler message)
    {
        if (!message.IsEnabled)
        {
            return;
        }

        WriteTiming(message.ToStringAndClear());
    }

    public static void FlushTiming()
    {
        if (TimingBuffer is null || string.IsNullOrWhiteSpace(TimingPath)) return;
        try { TimingBuffer.SaveSnapshot(TimingPath); }
        catch (Exception ex) { Debug.WriteLine($"Timing log save failed: {ex.Message}"); }
    }

    public static string? ConfiguredLogPath
    {
        get
        {
            if (string.IsNullOrWhiteSpace(LogPath))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(LogPath);
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (NotSupportedException)
            {
                return null;
            }
        }
    }

    public static void Write(string message)
    {
        if (!IsWriteEnabled)
        {
            return;
        }

        var line = $"[FileKakariPerf] {DateTime.Now:HH:mm:ss.fff} {message}";
        Debug.WriteLine(line);

        if (!FileEnabled)
        {
            return;
        }

        WriteLineToFile(LogPath!, line);
    }

    public static void Write(ref PerfLogWriteInterpolatedStringHandler message)
    {
        if (!message.IsEnabled)
        {
            return;
        }

        Write(message.ToStringAndClear());
    }

    internal static void WriteCategory(string category, string message)
    {
        if (!IsWriteEnabled)
        {
            return;
        }

        var line = $"[FileKakariPerf] {DateTime.Now:HH:mm:ss.fff} [{category}] {message}";
        Debug.WriteLine(line);

        if (!FileEnabled)
        {
            return;
        }

        WriteLineToFile(LogPath!, line);
    }

    public static void WriteVerbose(string message)
    {
        if (!IsVerboseWriteActive)
        {
            return;
        }

        Write(message);
    }

    public static void WriteVerbose(ref PerfLogVerboseInterpolatedStringHandler message)
    {
        if (!message.IsEnabled)
        {
            return;
        }

        Write(message.ToStringAndClear());
    }

    private static void WriteLineToFile(string path, string line)
    {
        lock (Gate)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    using var writer = new StreamWriter(stream, Utf8NoBom);
                    writer.WriteLine(line);
                    break;
                }
                catch (IOException)
                {
                    if (attempt == 9)
                    {
                        break;
                    }
                    System.Threading.Thread.Sleep(5);
                }
                catch
                {
                    break;
                }
            }
        }
    }
}

[InterpolatedStringHandler]
public ref struct PerfLogWriteInterpolatedStringHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal bool IsEnabled { get; }

    public PerfLogWriteInterpolatedStringHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        IsEnabled = PerfLog.IsWriteEnabled;
        shouldAppend = IsEnabled;
        _inner = IsEnabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) => _inner.AppendLiteral(value);
    public void AppendFormatted<T>(T value) => _inner.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _inner.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => _inner.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(ReadOnlySpan<char> value) => _inner.AppendFormatted(value);
    public void AppendFormatted(ReadOnlySpan<char> value, int alignment = 0, string? format = null) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(string? value) => _inner.AppendFormatted(value);
    public void AppendFormatted(string? value, int alignment = 0, string? format = null) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(object? value, int alignment = 0, string? format = null) => _inner.AppendFormatted(value, alignment, format);
    internal string ToStringAndClear() => _inner.ToStringAndClear();
}

[InterpolatedStringHandler]
public ref struct PerfLogVerboseInterpolatedStringHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal bool IsEnabled { get; }

    public PerfLogVerboseInterpolatedStringHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        IsEnabled = PerfLog.IsVerboseWriteActive;
        shouldAppend = IsEnabled;
        _inner = IsEnabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) => _inner.AppendLiteral(value);
    public void AppendFormatted<T>(T value) => _inner.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _inner.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => _inner.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(ReadOnlySpan<char> value) => _inner.AppendFormatted(value);
    public void AppendFormatted(ReadOnlySpan<char> value, int alignment = 0, string? format = null) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(string? value) => _inner.AppendFormatted(value);
    public void AppendFormatted(string? value, int alignment = 0, string? format = null) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(object? value, int alignment = 0, string? format = null) => _inner.AppendFormatted(value, alignment, format);
    internal string ToStringAndClear() => _inner.ToStringAndClear();
}

[InterpolatedStringHandler]
public ref struct PerfLogTimingInterpolatedStringHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal bool IsEnabled { get; }

    public PerfLogTimingInterpolatedStringHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        IsEnabled = PerfLog.IsTimingWriteActive;
        shouldAppend = IsEnabled;
        _inner = IsEnabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) => _inner.AppendLiteral(value);
    public void AppendFormatted<T>(T value) => _inner.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _inner.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment) => _inner.AppendFormatted(value, alignment);
    public void AppendFormatted<T>(T value, int alignment, string? format) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(ReadOnlySpan<char> value) => _inner.AppendFormatted(value);
    public void AppendFormatted(ReadOnlySpan<char> value, int alignment = 0, string? format = null) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(string? value) => _inner.AppendFormatted(value);
    public void AppendFormatted(string? value, int alignment = 0, string? format = null) => _inner.AppendFormatted(value, alignment, format);
    public void AppendFormatted(object? value, int alignment = 0, string? format = null) => _inner.AppendFormatted(value, alignment, format);
    internal string ToStringAndClear() => _inner.ToStringAndClear();
}
