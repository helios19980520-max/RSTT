using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using NAudio.Wave;
using RSTT.Audio;
using RSTT.Core.Models;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class AudioDeviceSwitchingTests
{
    [Fact]
    public async Task ChangingTheWindowsDefaultMovesARunningSession()
    {
        await using var fixture = new Fixture("speakers", "headset");
        await fixture.Service.StartAsync(null);
        await fixture.HearAsync("speakers");

        fixture.Endpoints.SetDefault("headset");
        await fixture.WaitForDeviceAsync("headset");
        await fixture.HearAsync("headset");

        Assert.True(fixture.Endpoints.Opened[0].Disposed);
        Assert.Equal(1, fixture.Endpoints.Opened.Count(capture => !capture.Disposed));
        Assert.False(fixture.Reader.IsCompleted);
    }

    [Fact]
    public async Task ALostDeviceIsReplacedWithoutEndingTheSession()
    {
        await using var fixture = new Fixture("headset", "speakers");
        await fixture.Service.StartAsync(null);
        await fixture.HearAsync("headset");

        fixture.Endpoints.Unplug("headset", newDefault: "speakers");
        await fixture.WaitForDeviceAsync("speakers");
        await fixture.HearAsync("speakers");

        Assert.False(fixture.Reader.IsCompleted);
    }

    [Fact]
    public async Task APickedDeviceIsUsedAgainWhenItReturns()
    {
        await using var fixture = new Fixture("speakers", "headset");
        await fixture.Service.StartAsync("headset");
        Assert.Equal("headset", fixture.Service.ActiveDevice?.Id);

        // Changing the Windows default must not move a session off a picked device.
        fixture.Endpoints.AddDevice("monitor");
        fixture.Endpoints.SetDefault("monitor");
        await Task.Delay(500);
        Assert.Single(fixture.Endpoints.Opened);

        fixture.Endpoints.Unplug("headset", newDefault: "speakers");
        await fixture.WaitForDeviceAsync("speakers");
        fixture.Endpoints.AddDevice("headset");
        await fixture.WaitForDeviceAsync("headset");
        await fixture.HearAsync("headset");
    }

    [Fact]
    public async Task ASessionWaitsWhenNoDeviceIsLeft()
    {
        await using var fixture = new Fixture("speakers");
        await fixture.Service.StartAsync(null);

        fixture.Endpoints.Unplug("speakers", newDefault: null);
        await Fixture.WaitUntilAsync(() => fixture.Changes > 0);
        Assert.Null(fixture.Service.ActiveDevice);
        Assert.True(fixture.Service.IsCapturing);

        fixture.Endpoints.AddDevice("headset");
        fixture.Endpoints.SetDefault("headset");
        await fixture.WaitForDeviceAsync("headset");
        await fixture.HearAsync("headset");
    }

    [Fact]
    public async Task ADeviceThatIsNotReadyYetIsTriedAgain()
    {
        await using var fixture = new Fixture("speakers", "headset");
        await fixture.Service.StartAsync(null);
        fixture.Endpoints.FailuresBeforeOpening = 1;

        fixture.Endpoints.SetDefault("headset");
        await fixture.WaitForDeviceAsync("headset");

        await fixture.HearAsync("headset");
    }

    [Fact]
    public async Task PickingADeviceWhileListeningSwitchesToIt()
    {
        await using var fixture = new Fixture("speakers", "headset");
        await fixture.Service.StartAsync(null);

        fixture.Service.SelectDevice("headset");
        await fixture.WaitForDeviceAsync("headset");

        fixture.Service.SelectDevice(null);
        await fixture.WaitForDeviceAsync("speakers");
    }

    [Fact]
    public async Task ADeviceThatFailsItsOwnCleanUpDoesNotBlockTheNextOne()
    {
        await using var fixture = new Fixture("headset", "speakers");
        await fixture.Service.StartAsync(null);
        fixture.Endpoints.Opened[0].FailOnStop = true;

        fixture.Endpoints.Unplug("headset", newDefault: "speakers");

        await fixture.WaitForDeviceAsync("speakers");
    }

    [Fact]
    public async Task StoppingDuringAnOutageEndsTheSessionForGood()
    {
        await using var fixture = new Fixture("speakers");
        await fixture.Service.StartAsync(null);
        fixture.Endpoints.Unplug("speakers", newDefault: null);
        await Fixture.WaitUntilAsync(() => fixture.Changes > 0);

        await fixture.Service.StopAsync();
        await fixture.Reader.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Endpoints.AddDevice("headset");
        fixture.Endpoints.SetDefault("headset");
        await Fixture.WaitUntilAsync(() => fixture.Changes > 1);

        Assert.False(fixture.Service.IsCapturing);
        Assert.Single(fixture.Endpoints.Opened);
    }

    [Fact]
    public async Task StartingWithoutAnyDeviceFailsClearlyAndCanBeRepeated()
    {
        await using var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.StartAsync(null));
        Assert.False(fixture.Service.IsCapturing);

        fixture.Endpoints.AddDevice("speakers");
        fixture.Endpoints.SetDefault("speakers");
        await fixture.Service.StartAsync(null);

        Assert.Equal("speakers", fixture.Service.ActiveDevice?.Id);
    }

    private static Exception DeviceError(uint result) => Marshal.GetExceptionForHR(unchecked((int)result))!;

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ConcurrentQueue<AudioChunk> _chunks = new();
        private Task? _reader;
        private int _changes;

        public Fixture(params string[] devices)
        {
            foreach (var device in devices)
            {
                Endpoints.AddDevice(device);
            }

            if (devices.Length > 0)
            {
                Endpoints.SetDefault(devices[0]);
            }

            Service = new WasapiLoopbackAudioCaptureService(
                NullLogger<WasapiLoopbackAudioCaptureService>.Instance, null, Endpoints);
            Service.DevicesChanged += (_, _) => Interlocked.Increment(ref _changes);
        }

        public FakeEndpoints Endpoints { get; } = new();

        public WasapiLoopbackAudioCaptureService Service { get; }

        public int Changes => Volatile.Read(ref _changes);

        public Task Reader => _reader ??= Task.Run(async () =>
        {
            await foreach (var chunk in Service.ReadChunksAsync())
            {
                _chunks.Enqueue(chunk);
            }
        });

        public Task WaitForDeviceAsync(string id) => WaitUntilAsync(() => Service.ActiveDevice?.Id == id);

        /// <summary>Plays a sound on the open device and waits until the session delivers it.</summary>
        public async Task HearAsync(string id)
        {
            _ = Reader;
            var capture = Endpoints.Opened[^1];
            Assert.Equal(id, capture.DeviceId);
            var before = _chunks.Count;
            await WaitUntilAsync(() =>
            {
                capture.Play();
                return _chunks.Count > before;
            });
            Assert.Contains(_chunks.Skip(before).SelectMany(chunk => chunk.Samples), sample => sample > 0.1f);
        }

        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (!condition())
            {
                await Task.Delay(20, timeout.Token);
            }
        }

        public ValueTask DisposeAsync() => Service.DisposeAsync();
    }

    private sealed class FakeEndpoints : IAudioEndpoints
    {
        private readonly object _gate = new();
        private readonly List<string> _devices = [];
        private string? _default;

        public event Action? Changed;

        public List<FakeCapture> Opened { get; } = [];

        public int FailuresBeforeOpening { get; set; }

        public void AddDevice(string id)
        {
            lock (_gate) { _devices.Add(id); }
            Changed?.Invoke();
        }

        public void SetDefault(string id)
        {
            lock (_gate) { _default = id; }
            Changed?.Invoke();
        }

        public void Unplug(string id, string? newDefault)
        {
            lock (_gate)
            {
                _devices.Remove(id);
                _default = newDefault;
            }

            Opened.Last(capture => capture.DeviceId == id).Fail();
            Changed?.Invoke();
        }

        public void Watch()
        {
        }

        public IReadOnlyList<AudioDevice> GetActiveDevices()
        {
            lock (_gate)
            {
                return _devices.Select(id => new AudioDevice(id, id, id == _default)).ToArray();
            }
        }

        public IWaveIn OpenLoopback(string deviceId)
        {
            Assert.DoesNotContain(Opened, capture => !capture.Disposed);
            if (FailuresBeforeOpening-- > 0)
            {
                throw DeviceError(0x8889000F);
            }

            Opened.Add(new FakeCapture(deviceId));
            return Opened[^1];
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeCapture(string deviceId) : IWaveIn
    {
        // A different format per device: headsets often run at another rate than speakers.
        public WaveFormat WaveFormat { get; set; } =
            WaveFormat.CreateIeeeFloatWaveFormat(deviceId == "headset" ? 44_100 : 48_000, 2);

        public string DeviceId { get; } = deviceId;

        public bool Disposed { get; private set; }

        public bool FailOnStop { get; set; }

        public event EventHandler<WaveInEventArgs>? DataAvailable;

        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        public void StartRecording()
        {
        }

        public void StopRecording()
        {
            if (FailOnStop)
            {
                throw DeviceError(0x88890004);
            }
        }

        public void Play()
        {
            var bytes = MemoryMarshal.AsBytes(Enumerable.Repeat(0.5f, 9_600).ToArray().AsSpan()).ToArray();
            DataAvailable?.Invoke(this, new WaveInEventArgs(bytes, bytes.Length));
        }

        public void Fail() => RecordingStopped?.Invoke(
            this, new StoppedEventArgs(DeviceError(0x88890004)));

        public void Dispose() => Disposed = true;
    }
}
