using System;
using System.Threading.Tasks;

namespace FileKakari.Preview;

internal static class PreviewAsyncClearRunner
{
    public static async Task<bool> ExecuteAsync(
        int clearGeneration,
        Func<int> getCurrentGeneration,
        Func<Task>? ensureHostUnloadedAsync,
        Func<Task> clearWebViewAsync,
        Action clearDisplayState)
    {
        if (ensureHostUnloadedAsync is not null)
        {
            await ensureHostUnloadedAsync().ConfigureAwait(true);
            if (getCurrentGeneration() != clearGeneration)
            {
                return false;
            }
        }

        if (getCurrentGeneration() != clearGeneration)
        {
            return false;
        }

        await clearWebViewAsync().ConfigureAwait(true);
        if (getCurrentGeneration() != clearGeneration)
        {
            return false;
        }

        clearDisplayState();
        return true;
    }
}
