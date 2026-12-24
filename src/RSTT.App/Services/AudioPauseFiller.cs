using System.Diagnostics;
using System.Runtime.CompilerServices;
using RSTT.Core.Models;

namespace RSTT.App.Services;

/// <summary>
/// Continues an audio stream with silence while its source delivers nothing. Loopback
/// capture sends no packets when nothing plays, but a recognizer only releases its
/// newest words, or ends a speech segment, after hearing what follows them.
/// </summary>
public static class AudioPauseFiller
{
    // Longer than any packet delay seen under load: silence must not split a word.
    private static readonly TimeSpan PauseThreshold = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(100);

    /// <param name="readChunks">Opens the captured audio stream.</param>
    /// <param name="maximumSilence">Silence added to one pause. Afterwards the engine idles.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    public static async IAsyncEnumerable<AudioChunk> ReadAsync(
        Func<CancellationToken, IAsyncEnumerable<AudioChunk>> readChunks,
        TimeSpan maximumSilence,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readChunks);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var source = readChunks(stop.Token).GetAsyncEnumerator(stop.Token);
        Task<bool>? next = null;
        try
        {
            AudioChunk? last = null;
            var receivedAt = 0L;
            var filled = TimeSpan.Zero;
            while (true)
            {
                next ??= source.MoveNextAsync().AsTask();
                while (last is not null && filled < maximumSilence && !next.IsCompleted)
                {
                    await Task.WhenAny(next, Task.Delay(CheckInterval, stop.Token)).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    var paused = Stopwatch.GetElapsedTime(receivedAt);
                    if (next.IsCompleted || paused < PauseThreshold)
                    {
                        continue;
                    }

                    // Follow the clock, so the recognizer hears a pause of its real length.
                    var due = (paused < maximumSilence ? paused : maximumSilence) - filled;
                    filled += due;
                    yield return last with
                    {
                        CapturedAt = DateTimeOffset.UtcNow,
                        Samples = new float[(int)(due.TotalSeconds * AudioChunk.SampleRate)],
                    };
                }

                if (!await next.ConfigureAwait(false))
                {
                    yield break;
                }

                next = null;
                last = source.Current;
                receivedAt = Stopwatch.GetTimestamp();
                filled = TimeSpan.Zero;
                yield return last;
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            if (next is not null)
            {
                // An enumerator must not be disposed while a read is still running.
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            await source.DisposeAsync().ConfigureAwait(false);
        }
    }
}
