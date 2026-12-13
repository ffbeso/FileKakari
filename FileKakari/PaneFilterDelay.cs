namespace FileKakari;

// One per view, used on its dispatcher. A different pane taking focus is not a cancellation.
internal sealed class PaneFilterDelay
{
    private CancellationTokenSource? _pending;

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
