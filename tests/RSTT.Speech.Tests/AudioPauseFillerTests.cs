using System.Diagnostics;
using System.Threading.Channels;
using RSTT.App.Services;
using RSTT.Core.Models;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class AudioPauseFillerTests
{
    private readonly Channel<AudioChunk> _source = Channel.CreateUnbounded<AudioChunk>();

    [Fact]
    public async Task APauseIsFilledWithSilenceOfItsRealLengthUpToTheLimit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _source.Writer.TryWrite(Audio(1));
        var elapsed = Stopwatch.StartNew();
        var silence = 0;
        await foreach (var chunk in Read(timeout.Token))
        {
            if (chunk.Samples[0] != 0)
            {
                continue;
            }

            Assert.All(chunk.Samples, sample => Assert.Equal(0, sample));
            silence += chunk.Samples.Length;
            Assert.InRange(silence / 16_000d, 0.4, elapsed.Elapsed.TotalSeconds + 0.01);
            if (silence >= 15_950)
            {
                // Nothing more may follow until real audio returns.
                _ = Task.Delay(400).ContinueWith(_ => _source.Writer.Complete(), TaskScheduler.Default);
            }
        }

        Assert.InRange(silence, 15_950, 16_000);
    }

    [Fact]
    public async Task ShortGapsBetweenPacketsStayUntouched()
    {
        var producer = Task.Run(async () =>
        {
            for (var sequence = 1; sequence <= 5; sequence++)
            {
                _source.Writer.TryWrite(Audio(sequence));
                await Task.Delay(120);
            }

            _source.Writer.Complete();
        });

        var received = new List<long>();
        await foreach (var chunk in Read(CancellationToken.None))
        {
            Assert.NotEqual(0, chunk.Samples[0]);
            received.Add(chunk.SequenceNumber);
        }

        await producer;
        Assert.Equal([1, 2, 3, 4, 5], received);
    }

    [Fact]
    public async Task NothingIsInventedBeforeTheFirstAudio()
    {
        _ = Task.Delay(800).ContinueWith(_ => _source.Writer.Complete(), TaskScheduler.Default);

        await foreach (var _ in Read(CancellationToken.None))
        {
            Assert.Fail("Silence was sent although nothing was captured yet.");
        }
    }

    [Fact]
    public async Task ALostDeviceIsStillReportedDuringAPause()
    {
        _source.Writer.TryWrite(Audio(1));
        _ = Task.Delay(700).ContinueWith(
            _ => _source.Writer.Complete(new InvalidOperationException("device lost")), TaskScheduler.Default);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in Read(CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    public async Task AFailingConsumerCanLeaveDuringAPause()
    {
        _source.Writer.TryWrite(Audio(1));

        await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var chunk in Read(CancellationToken.None))
            {
                if (chunk.Samples[0] == 0)
                {
                    throw new IOException("Pipe is broken.");
                }
            }
        }).WaitAsync(TimeSpan.FromSeconds(5));
    }

    private IAsyncEnumerable<AudioChunk> Read(CancellationToken cancellationToken) =>
        AudioPauseFiller.ReadAsync(token => _source.Reader.ReadAllAsync(token), TimeSpan.FromSeconds(1), cancellationToken);

    private static AudioChunk Audio(long sequence) =>
        new(sequence, DateTimeOffset.UtcNow, Enumerable.Repeat(0.5f, 160).ToArray());
}
