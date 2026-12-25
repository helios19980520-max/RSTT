using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using RSTT.Core.Abstractions;
using RSTT.Core.Models;
using RSTT.Core.Settings;
using Xunit;

namespace RSTT.Speech.Tests;

internal sealed class FakeCapture : IAudioCaptureService
{
    private readonly ConcurrentQueue<string> _events;
    private Channel<AudioChunk> _chunks = CreateChannel();

    public FakeCapture(ConcurrentQueue<string> events)
    {
        _events = events;
    }

    public bool IsCapturing { get; private set; }

    public event EventHandler<AudioLevelEventArgs>? AudioLevelChanged;

    public IReadOnlyList<AudioDevice> Devices { get; init; } = [];

    public AudioDevice? ActiveDevice => null;

    public event EventHandler? DevicesChanged
    {
        add { }
        remove { }
    }

    public void SelectDevice(string? deviceId)
    {
    }

    public Task<IReadOnlyList<AudioDevice>> GetOutputDevicesAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Devices);

    public Task StartAsync(
        string? deviceId,
        CancellationToken cancellationToken = default)
    {
        _chunks = CreateChannel();
        IsCapturing = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        _events.Enqueue("capture-stop");
        IsCapturing = false;
        _chunks.Writer.TryComplete();
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<AudioChunk> ReadChunksAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var chunk in _chunks.Reader.ReadAllAsync(cancellationToken))
        {
            yield return chunk;
        }
    }

    public void SetLevel(double level) => AudioLevelChanged?.Invoke(this, new AudioLevelEventArgs(level, level));

    public void Fail(Exception exception) => _chunks.Writer.TryComplete(exception);

    public void Write(AudioChunk chunk) => Assert.True(_chunks.Writer.TryWrite(chunk));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static Channel<AudioChunk> CreateChannel() =>
        Channel.CreateUnbounded<AudioChunk>();
}

internal sealed class FakeEngine : ISpeechRecognitionEngine
{
    private readonly ConcurrentQueue<string> _events;
    private SessionGenerationId _generation;

    public FakeEngine(ConcurrentQueue<string> events)
    {
        _events = events;
    }

    public bool IsReady { get; set; } = true;

    public int Initializations { get; private set; }

    public int Reloads { get; private set; }

    public Action? OnInitialize { get; set; }

    public Action? OnAudio { get; set; }

    public Action<AudioChunk>? OnChunk { get; set; }

    public Func<CancellationToken, Task>? OnStop { get; set; }

    public ConcurrentQueue<int> SampleCounts { get; } = new();

    public ModelInformation ModelInformation { get; set; } =
        new("fake", "Fake", "", true);

    public event EventHandler<RecognitionHypothesis>? RecognitionResultAvailable;

    public void EmitText(string text, bool isFinal = true) => RecognitionResultAvailable?.Invoke(this,
        new RecognitionHypothesis(new SessionGenerationId(1), 1, text, isFinal, DateTimeOffset.UtcNow, "en", "fake"));

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Initializations++;
        OnInitialize?.Invoke();
        IsReady = true;
        return Task.CompletedTask;
    }

    public Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        Reloads++;
        return Task.CompletedTask;
    }

    public Task UnloadAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task ProcessAudioAsync(
        AudioChunk chunk,
        CancellationToken cancellationToken = default)
    {
        _generation = chunk.SessionGenerationId;
        _events.Enqueue($"audio:{chunk.SequenceNumber}");
        SampleCounts.Enqueue(chunk.Samples.Length);
        OnAudio?.Invoke();
        OnChunk?.Invoke(chunk);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (OnStop is not null)
        {
            return OnStop(cancellationToken);
        }

        _events.Enqueue("input-finished");
        RecognitionResultAvailable?.Invoke(
            this,
            new RecognitionHypothesis(
                _generation,
                2,
                "terminal tail",
                true,
                DateTimeOffset.UtcNow,
                "en",
                "fake"));
        return Task.CompletedTask;
    }

    public Task ResetAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeInjection : ITextInjectionService
{
    private readonly ConcurrentQueue<string> _events;
    public TaskCompletionSource<TextInjectionResult>? Completion { get; init; }

    public List<string> Texts { get; } = [];

    public FakeInjection(ConcurrentQueue<string> events)
    {
        _events = events;
    }

    public Task<TextInjectionResult> InjectAsync(
        InjectionRequest request,
        CancellationToken cancellationToken = default)
    {
        _events.Enqueue($"inject:{request.Text}");
        Texts.Add(request.Text);
        return Completion?.Task ?? Task.FromResult(new TextInjectionResult(
            TextInjectionStatus.Success));
    }
}

internal sealed class FakeSettings : ISettingsService
{
    public AppSettings Current { get; } = new();

    public Task LoadAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task SaveAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
