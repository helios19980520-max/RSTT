using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using RSTT.Core.Abstractions;
using RSTT.Core.Models;

namespace RSTT.Audio;

/// <summary>
/// The WASAPI callback only copies the native packet into a pooled buffer and returns.
/// Downmixing, resampling, metering, and managed allocation happen on one input-driven worker.
/// A session outlives its device: when the captured device changes or disappears, the same
/// audio stream continues from the next one.
/// </summary>
public sealed partial class WasapiLoopbackAudioCaptureService : IAudioCaptureService
{
    private const int RawQueueCapacity = 512;
    private static readonly TimeSpan RepeatedWarningInterval = TimeSpan.FromSeconds(5);

    // Windows reports one switch as several notifications within a few milliseconds.
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly ILogger<WasapiLoopbackAudioCaptureService> _logger;
    private readonly IPerformanceMonitor _performance;
    private readonly IAudioEndpoints _endpoints;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _deviceSignal = new(0);
    private readonly CancellationTokenSource _watchCancellation = new();
    private readonly object _watchGate = new();
    private readonly object _connectionGate = new();
    private readonly Pcm16kMonoConverter _converter = new();
    private readonly AudioLevelMeter _meter;
    private Channel<RawAudioPacket> _rawPackets = CreateRawChannel();
    private AudioChunkQueue _chunks = new();
    private Task? _watchWorker;
    private volatile Connection? _connection;
    private volatile bool _sessionActive;
    private volatile string? _preferredDeviceId;
    private bool _outageLogged;
    private CancellationTokenSource? _processingCancellation;
    private Task? _processingWorker;
    private long _sequenceNumber;
    private long _queuedSourceFrames;
    private int _sourceSampleRate = AudioChunk.SampleRate;
    private long _oldestQueuedAtTicks;
    private int _rawQueueDepth;
    private long _lastDropWarningTicks;
    private bool _disposed;

    public WasapiLoopbackAudioCaptureService(
        ILogger<WasapiLoopbackAudioCaptureService> logger,
        IPerformanceMonitor? performance = null)
        : this(logger, performance, new WindowsAudioEndpoints())
    {
    }

    internal WasapiLoopbackAudioCaptureService(
        ILogger<WasapiLoopbackAudioCaptureService> logger,
        IPerformanceMonitor? performance,
        IAudioEndpoints endpoints)
    {
        _logger = logger;
        _endpoints = endpoints;
        _endpoints.Changed += SignalDeviceChange;
        _performance = performance ?? NullPerformanceMonitor.Instance;
        _meter = new AudioLevelMeter(level => AudioLevelChanged?.Invoke(this, level));
    }

    public bool IsCapturing => _sessionActive;

    public AudioDevice? ActiveDevice => _connection is { Failed: false } connection ? connection.Device : null;

    public event EventHandler<AudioLevelEventArgs>? AudioLevelChanged;

    public event EventHandler? DevicesChanged;

    public Task<IReadOnlyList<AudioDevice>> GetOutputDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureWatching();
            return _endpoints.GetActiveDevices();
        }, cancellationToken);

    public void SelectDevice(string? deviceId)
    {
        _preferredDeviceId = deviceId;
        if (_sessionActive)
        {
            SignalDeviceChange();
        }
    }

    public async Task StartAsync(string? deviceId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_sessionActive)
            {
                return;
            }

            _preferredDeviceId = deviceId;
            _rawPackets = CreateRawChannel();
            _chunks = new AudioChunkQueue();
            _sequenceNumber = 0;
            _converter.Reset();
            _rawQueueDepth = 0;
            _queuedSourceFrames = 0;
            _oldestQueuedAtTicks = 0;
            _outageLogged = false;
            _processingCancellation?.Dispose();
            _processingCancellation = new CancellationTokenSource();
            _sessionActive = true;
            _processingWorker = Task.Run(
                () => ProcessRawAudioAsync(_processingCancellation.Token),
                CancellationToken.None);

            // Device objects must not belong to the UI thread: they are released elsewhere.
            await Task.Run(
                () =>
                {
                    EnsureWatching();
                    if (!Reconnect())
                    {
                        throw new InvalidOperationException("No active Windows output device was found.");
                    }
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _sessionActive = false;
            Disconnect();
            _rawPackets.Writer.TryComplete(exception);
            _chunks.Complete(exception);
            _processingCancellation?.Cancel();
            LogCaptureStartFailure(_logger, exception);
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? processingWorker;
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EndSession();
            processingWorker = _processingWorker;
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (processingWorker is not null)
        {
            try
            {
                await processingWorker.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _processingCancellation?.Cancel();
                throw;
            }
        }

        _processingWorker = null;
        _processingCancellation?.Dispose();
        _processingCancellation = null;
    }

    public async IAsyncEnumerable<AudioChunk> ReadChunksAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var chunk in _chunks.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            _chunks.Acknowledge(chunk);
            UpdateQueueMetrics(_sourceSampleRate);
            yield return chunk;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _endpoints.Changed -= SignalDeviceChange;
        await _watchCancellation.CancelAsync().ConfigureAwait(false);
        if (_watchWorker is { } watchWorker)
        {
            await watchWorker.ConfigureAwait(false);
        }

        await StopAsync().ConfigureAwait(false);
        await Task.Run(_endpoints.Dispose).ConfigureAwait(false);
        _watchCancellation.Dispose();
        _processingCancellation?.Cancel();
        _processingCancellation?.Dispose();
        _meter.Dispose();
        _deviceSignal.Dispose();
        _lifecycleLock.Dispose();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs eventArgs)
    {
        if (sender is not IWaveIn capture || eventArgs.BytesRecorded <= 0)
        {
            return;
        }

        var format = capture.WaveFormat;
        var frameCount = eventArgs.BytesRecorded / Math.Max(1, format.BlockAlign);
        _performance.RecordAudioCallback(frameCount, format.SampleRate);
        var buffer = ArrayPool<byte>.Shared.Rent(eventArgs.BytesRecorded);
        Buffer.BlockCopy(eventArgs.Buffer, 0, buffer, 0, eventArgs.BytesRecorded);
        var packet = new RawAudioPacket(
            buffer,
            eventArgs.BytesRecorded,
            frameCount,
            format,
            DateTimeOffset.UtcNow);

        if (!_rawPackets.Writer.TryWrite(packet))
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _performance.RecordDroppedAudio(frameCount * 1000d / format.SampleRate);
            LogDroppedAudioRateLimited();
            _rawPackets.Writer.TryComplete(new InvalidOperationException("Audio capture could not keep up. Capture stopped instead of continuing with gaps."));
            return;
        }

        var depth = Interlocked.Increment(ref _rawQueueDepth);
        Interlocked.Add(ref _queuedSourceFrames, frameCount);
        if (depth == 1)
        {
            Interlocked.Exchange(ref _oldestQueuedAtTicks, packet.CapturedAt.UtcTicks);
        }

        UpdateQueueMetrics(format.SampleRate);
    }

    private async Task ProcessRawAudioAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var packet in _rawPackets.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    Interlocked.Decrement(ref _rawQueueDepth);
                    Interlocked.Add(ref _queuedSourceFrames, -packet.SourceFrames);
                    if (Volatile.Read(ref _rawQueueDepth) == 0)
                    {
                        Interlocked.Exchange(ref _oldestQueuedAtTicks, 0);
                    }

                    UpdateQueueMetrics(packet.Format.SampleRate);
                    var samples = _converter.Process(packet.Buffer, packet.ByteCount, packet.Format);
                    if (samples.Length == 0)
                    {
                        continue;
                    }

                    _meter.Measure(samples);

                    var chunk = new AudioChunk(
                        Interlocked.Increment(ref _sequenceNumber),
                        packet.CapturedAt,
                        samples);
                    _chunks.Write(chunk);
                    UpdateQueueMetrics(packet.Format.SampleRate);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(packet.Buffer);
                }
            }

            _chunks.Complete();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _chunks.Complete();
        }
        catch (Exception exception)
        {
            LogConversionFailure(_logger, exception);
            EndSession();
            _chunks.Complete(exception);
        }
        finally
        {
            while (_rawPackets.Reader.TryRead(out var packet))
            {
                ArrayPool<byte>.Shared.Return(packet.Buffer);
            }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs eventArgs)
    {
        if (_connection is not { } connection || !ReferenceEquals(connection.Capture, sender))
        {
            return;
        }

        // Unplugged, disabled, or its format was changed. The watcher releases the
        // capture, because it must not be disposed from its own thread.
        connection.Failed = true;
        LogDeviceLost(_logger, connection.Device.Name, eventArgs.Exception);
        SignalDeviceChange();
    }

    private void SignalDeviceChange()
    {
        try
        {
            _deviceSignal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void EnsureWatching()
    {
        lock (_watchGate)
        {
            if (_watchWorker is not null || _disposed)
            {
                return;
            }

            try
            {
                _endpoints.Watch();
            }
            catch (Exception exception)
            {
                // A lost device is still noticed; only a changed default is not.
                LogDeviceWatchFailed(_logger, exception);
            }

            _watchWorker = Task.Run(() => WatchDevicesAsync(_watchCancellation.Token), CancellationToken.None);
        }
    }

    private async Task WatchDevicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var waitingForDevice = _sessionActive && ActiveDevice is null;
                var signalled = await _deviceSignal
                    .WaitAsync(waitingForDevice ? RetryDelay : Timeout.InfiniteTimeSpan, cancellationToken)
                    .ConfigureAwait(false);
                if (signalled)
                {
                    await Task.Delay(SettleDelay, cancellationToken).ConfigureAwait(false);
                    while (_deviceSignal.Wait(0, CancellationToken.None))
                    {
                    }
                }

                var previous = ActiveDevice;
                await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    Reconnect();
                }
                catch (Exception exception)
                {
                    if (!_outageLogged)
                    {
                        _outageLogged = true;
                        LogReconnectFailed(_logger, exception);
                    }
                }
                finally
                {
                    _lifecycleLock.Release();
                }

                if (signalled || previous != ActiveDevice)
                {
                    ReportDevicesChanged();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void ReportDevicesChanged()
    {
        try
        {
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            // A failing listener must not end the device watch.
            LogDeviceListenerFailed(_logger, exception);
        }
    }

    /// <summary>
    /// Captures the selected device, or the Windows default while it is not connected or
    /// none is selected. Returns whether the session has a device.
    /// </summary>
    private bool Reconnect()
    {
        if (!_sessionActive)
        {
            return false;
        }

        var devices = _endpoints.GetActiveDevices();
        var target = devices.FirstOrDefault(device => device.Id == _preferredDeviceId)
            ?? devices.FirstOrDefault(device => device.IsDefault);
        if (ActiveDevice is { } active && (target is null || target.Id == active.Id))
        {
            return true;
        }

        Disconnect();
        if (target is null)
        {
            if (!_outageLogged)
            {
                _outageLogged = true;
                LogWaitingForDevice(_logger);
            }

            return false;
        }

        Connect(target);
        _outageLogged = false;
        return true;
    }

    private void Connect(AudioDevice device)
    {
        lock (_connectionGate)
        {
            if (!_sessionActive)
            {
                return;
            }

            var capture = _endpoints.OpenLoopback(device.Id);
            _connection = new Connection(capture, device);
            try
            {
                _sourceSampleRate = capture.WaveFormat.SampleRate;
                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;
                capture.StartRecording();
            }
            catch
            {
                Disconnect();
                throw;
            }

            _performance.SetSessionContext(string.Empty, string.Empty, device.Name);
            LogCaptureStarted(_logger, device.Name, device.Id, capture.WaveFormat.ToString() ?? string.Empty);
        }
    }

    private void Disconnect()
    {
        lock (_connectionGate)
        {
            if (_connection is not { } connection)
            {
                return;
            }

            _connection = null;
            connection.Capture.DataAvailable -= OnDataAvailable;
            connection.Capture.RecordingStopped -= OnRecordingStopped;
            try
            {
                // Waits for the capture thread, so two devices never write at the same time.
                try
                {
                    connection.Capture.StopRecording();
                }
                finally
                {
                    connection.Capture.Dispose();
                }
            }
            catch (Exception exception)
            {
                // A vanished device can fail its own clean-up. The next one must still open.
                LogDeviceReleaseFailed(_logger, connection.Device.Name, exception);
            }

            _meter.Reset();
        }
    }

    private void EndSession()
    {
        var wasActive = _sessionActive;
        _sessionActive = false;
        Disconnect();
        _rawPackets.Writer.TryComplete();
        if (wasActive)
        {
            LogCaptureStopped(_logger);
        }
    }

    private void UpdateQueueMetrics(int sampleRate)
    {
        var queuedFrames = Math.Max(0, Interlocked.Read(ref _queuedSourceFrames));
        var oldestTicks = Interlocked.Read(ref _oldestQueuedAtTicks);
        if (_chunks.Reader.TryPeek(out var oldestNormalized))
            oldestTicks = oldestTicks <= 0 ? oldestNormalized.CapturedAt.UtcTicks :
                Math.Min(oldestTicks, oldestNormalized.CapturedAt.UtcTicks);
        var oldestAge = oldestTicks <= 0
            ? 0
            : Math.Max(0, (DateTimeOffset.UtcNow - new DateTimeOffset(oldestTicks, TimeSpan.Zero)).TotalMilliseconds);
        _performance.SetAudioQueue(
            Math.Max(0, Volatile.Read(ref _rawQueueDepth)) + _chunks.Count,
            queuedFrames * 1000d / Math.Max(1, sampleRate) +
                _chunks.QueuedSamples * 1000d / AudioChunk.SampleRate,
            oldestAge);
    }

    private void LogDroppedAudioRateLimited()
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _lastDropWarningTicks);
        if (previous != 0 &&
            Stopwatch.GetElapsedTime(previous, now) < RepeatedWarningInterval)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastDropWarningTicks, now, previous) == previous)
        {
            LogAudioChunkDropped(_logger);
        }
    }

    private static Channel<RawAudioPacket> CreateRawChannel() =>
        Channel.CreateBounded<RawAudioPacket>(new BoundedChannelOptions(RawQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false,
        });

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed class Connection(IWaveIn capture, AudioDevice device)
    {
        private volatile bool _failed;

        public IWaveIn Capture { get; } = capture;

        public AudioDevice Device { get; } = device;

        public bool Failed { get => _failed; set => _failed = value; }
    }

    private sealed record RawAudioPacket(
        byte[] Buffer,
        int ByteCount,
        int SourceFrames,
        WaveFormat Format,
        DateTimeOffset CapturedAt);

    [LoggerMessage(LogLevel.Information, "Started WASAPI loopback capture from {DeviceName} ({DeviceId}) at {Format}.")]
    private static partial void LogCaptureStarted(
        ILogger logger,
        string deviceName,
        string deviceId,
        string format);

    [LoggerMessage(LogLevel.Error, "Unable to start WASAPI loopback capture.")]
    private static partial void LogCaptureStartFailure(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Warning, "Audio processing is behind; a capture block was dropped to preserve live latency.")]
    private static partial void LogAudioChunkDropped(ILogger logger);

    [LoggerMessage(LogLevel.Error, "Failed to normalize a WASAPI capture block.")]
    private static partial void LogConversionFailure(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Warning, "Audio device {DeviceName} is no longer available. Looking for another one.")]
    private static partial void LogDeviceLost(ILogger logger, string deviceName, Exception? exception);

    [LoggerMessage(LogLevel.Warning, "No output device is connected. Capture resumes when one is.")]
    private static partial void LogWaitingForDevice(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "The next output device could not be opened. Retrying until it can.")]
    private static partial void LogReconnectFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Debug, "Audio device {DeviceName} reported an error while being released.")]
    private static partial void LogDeviceReleaseFailed(ILogger logger, string deviceName, Exception exception);

    [LoggerMessage(LogLevel.Error, "A listener failed to handle an audio device change.")]
    private static partial void LogDeviceListenerFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Warning, "Windows audio device notifications are unavailable.")]
    private static partial void LogDeviceWatchFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Information, "Stopped WASAPI loopback capture.")]
    private static partial void LogCaptureStopped(ILogger logger);
}
