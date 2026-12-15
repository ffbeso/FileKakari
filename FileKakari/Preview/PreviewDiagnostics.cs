using System;
using System.Runtime.CompilerServices;

namespace FileKakari;

public static class PreviewDiagnostics
{
    private static readonly bool VerboseEnabled =
        string.Equals(Environment.GetEnvironmentVariable("FILEKAKARI_PREVIEW_VERBOSE_LOG"), "1", StringComparison.Ordinal);

    public static bool IsEnabled => PerfLog.IsWriteEnabled;
    public static bool IsVerboseEnabled => VerboseEnabled;
    internal static bool IsVerboseWriteActive => VerboseEnabled && IsEnabled;

    public static void Info(string category, string message)
    {
        if (!IsEnabled)
        {
            return;
        }

        PerfLog.WriteCategory(category, message);
    }

    public static void Info(string category, ref PreviewDiagnosticsInterpolatedStringHandler message)
    {
        if (!message.IsEnabled)
        {
            return;
        }

        PerfLog.WriteCategory(category, message.ToStringAndClear());
    }

    public static void Error(string category, string message)
    {
        if (!IsEnabled)
        {
            return;
        }

        PerfLog.WriteCategory(category, message);
    }

    public static void Error(string category, ref PreviewDiagnosticsInterpolatedStringHandler message)
    {
        if (!message.IsEnabled)
        {
            return;
        }

        PerfLog.WriteCategory(category, message.ToStringAndClear());
    }

    public static void Verbose(string category, string message)
    {
        if (!IsVerboseWriteActive)
        {
            return;
        }

        PerfLog.WriteCategory(category, message);
    }

    public static void Verbose(string category, ref PreviewDiagnosticsVerboseInterpolatedStringHandler message)
    {
        if (!message.IsEnabled)
        {
            return;
        }

        PerfLog.WriteCategory(category, message.ToStringAndClear());
    }

    public static void LogTiming(
        string step,
        string requestId,
        int generation,
        string filePath,
        long elapsedMs = -1)
    {
        if (!IsEnabled)
        {
            return;
        }

        var threadId = Environment.CurrentManagedThreadId;
        var isUi = System.Windows.Application.Current?.Dispatcher.CheckAccess() ?? false;
        var fileName = string.IsNullOrEmpty(filePath) ? "" : System.IO.Path.GetFileName(filePath);
        var ext = string.IsNullOrEmpty(filePath) ? "" : System.IO.Path.GetExtension(filePath);
        var slowTag = elapsedMs >= 100 ? " [SLOW >= 100ms]" : "";
        var elapsedText = elapsedMs >= 0 ? $" elapsedMs={elapsedMs}{slowTag}" : "";

        PerfLog.WriteCategory("PreviewTiming", $"step=\"{step}\" requestId=\"{requestId}\" gen={generation} ext=\"{ext}\" fileName=\"{fileName}\" threadId={threadId} isUiThread={isUi}{elapsedText}");
    }
}

[InterpolatedStringHandler]
public ref struct PreviewDiagnosticsInterpolatedStringHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal bool IsEnabled { get; }

    public PreviewDiagnosticsInterpolatedStringHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        IsEnabled = PreviewDiagnostics.IsEnabled;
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
public ref struct PreviewDiagnosticsVerboseInterpolatedStringHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal bool IsEnabled { get; }

    public PreviewDiagnosticsVerboseInterpolatedStringHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        IsEnabled = PreviewDiagnostics.IsVerboseWriteActive;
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
