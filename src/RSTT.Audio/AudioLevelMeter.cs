using System.Diagnostics;
using RSTT.Core.Models;

namespace RSTT.Audio;

/// <summary>
/// Smooths and rate-limits level reports. Loopback capture delivers no packets while
/// nothing plays, so the meter falls back to zero by itself when measurements stop.
/// </summary>
internal sealed class AudioLevelMeter : IDisposable
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan SilenceDelay = TimeSpan.FromMilliseconds(300);
    private readonly object _gate = new();
    private readonly Action<AudioLevelEventArgs> _report;
    private readonly Timer _silence;
    private long _lastReport;
    private double _level;

    public AudioLevelMeter(Action<AudioLevelEventArgs> report)
    {
        _report = report;
        _silence = new Timer(_ => Reset(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Measure(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        double sum = 0;
        double peak = 0;
        foreach (var sample in samples)
        {
            peak = Math.Max(peak, Math.Abs(sample));
            sum += sample * sample;
        }

        var rms = Math.Sqrt(sum / samples.Length);
        var level = Math.Clamp((20 * Math.Log10(Math.Max(rms, 0.000_001)) + 60) / 60, 0, 1);
        lock (_gate)
        {
            _level = (_level * 0.72) + (level * 0.28);
            _silence.Change(SilenceDelay, Timeout.InfiniteTimeSpan);
            if (_lastReport != 0 && Stopwatch.GetElapsedTime(_lastReport) < ReportInterval)
            {
                return;
            }

            _lastReport = Stopwatch.GetTimestamp();
            _report(new AudioLevelEventArgs(_level, peak));
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _level = 0;
            _lastReport = 0;
            _report(new AudioLevelEventArgs(0, 0));
        }
    }

    public void Dispose() => _silence.Dispose();
}
