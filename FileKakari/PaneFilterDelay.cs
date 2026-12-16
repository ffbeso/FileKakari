namespace FileKakari;

// One per view, used on its dispatcher. A different pane taking focus is not a cancellation.
internal sealed class PaneFilterDelay
{
    private CancellationTokenSource? _pending;

    internal static int GetDelayMilliseconds(string filter, GroupMode grouping, int itemCount)
    {
        // Coalesce rapid edits before rebuilding a large grouped view.
        if (string.IsNullOrWhiteSpace(filter)) return 50;
        return grouping != GroupMode.None && itemCount >= 500 ? 250 : 120;
    }

    internal void Cancel() => _pending?.Cancel();

    internal async Task ScheduleAsync(int milliseconds, Action apply)
    {
        Cancel();
        using var pending = new CancellationTokenSource();
        _pending = pending;
        try
        {
            await Task.Delay(milliseconds, pending.Token);
            if (!pending.IsCancellationRequested) apply();
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_pending, pending)) _pending = null;
        }
    }
}
