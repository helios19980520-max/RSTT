namespace RSTT.App.Services;

/// <summary>
/// Decides whether RSTT keeps running after an error nobody handled. A single
/// failure should not cost the user their unpasted text, but an error that repeats
/// on every layout pass would otherwise loop forever.
/// </summary>
public sealed class UnexpectedErrorPolicy
{
    private const int MaximumRecentErrors = 5;
    private static readonly TimeSpan RecentWindow = TimeSpan.FromSeconds(10);
    private readonly Queue<DateTimeOffset> _recent = new();

    public bool ShouldContinue(Exception exception, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is OutOfMemoryException)
        {
            return false;
        }

        while (_recent.TryPeek(out var oldest) && now - oldest > RecentWindow)
        {
            _recent.Dequeue();
        }

        _recent.Enqueue(now);
        return _recent.Count <= MaximumRecentErrors;
    }
}
