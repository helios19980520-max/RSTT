using System.Collections.Concurrent;
using RSTT.Audio;
using RSTT.Core.Models;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class AudioLevelMeterTests
{
    [Fact]
    public async Task TheMeterFallsToZeroWhenNoMoreAudioArrives()
    {
        var reports = new ConcurrentQueue<AudioLevelEventArgs>();
        using var meter = new AudioLevelMeter(reports.Enqueue);

        meter.Measure(Enumerable.Repeat(0.5f, 160).ToArray());

        var first = Assert.Single(reports);
        Assert.True(first.Level > 0);
        Assert.Equal(0.5, first.Peak, 3);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (reports.Count < 2)
        {
            await Task.Delay(20, timeout.Token);
        }

        Assert.Equal(0, reports.Last().Level);
        Assert.Equal(0, reports.Last().Peak);
    }

    [Fact]
    public void ReportsAreLimitedAndLouderAudioReadsHigher()
    {
        var reports = new List<AudioLevelEventArgs>();
        using var meter = new AudioLevelMeter(reports.Add);
        for (var index = 0; index < 50; index++)
        {
            meter.Measure(new float[] { 0.01f, -0.01f });
        }

        var quiet = reports[^1].Level;
        Assert.True(reports.Count < 50);
        meter.Reset();
        meter.Measure(new float[] { 0.5f, -0.5f });

        Assert.True(reports[^1].Level > quiet);
    }
}
