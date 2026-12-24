namespace RSTT.Input;

/// <summary>Copies text, waiting for other programs that hold the clipboard for a moment.</summary>
public static class ClipboardText
{
    private const int Attempts = 20;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Returns false if the clipboard stayed in use. Does not block between attempts.</summary>
    public static Task<bool> TryCopyAsync(string text) =>
        TryCopyAsync(text, new ClipboardPasteApi().TrySetClipboardText, RetryDelay);

    internal static async Task<bool> TryCopyAsync(string text, Func<string, bool> trySet, TimeSpan retryDelay)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (var attempt = 1; !trySet(text); attempt++)
        {
            if (attempt == Attempts)
            {
                return false;
            }

            await Task.Delay(retryDelay).ConfigureAwait(false);
        }

        return true;
    }
}
