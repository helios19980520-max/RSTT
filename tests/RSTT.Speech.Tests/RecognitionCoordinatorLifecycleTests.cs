using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using RSTT.App.Services;
using RSTT.Core.Abstractions;
using RSTT.Core.Models;
using RSTT.Core.Settings;
using RSTT.Core.State;
using RSTT.Core.Transcription;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class RecognitionCoordinatorLifecycleTests
{
    [Fact]
    public async Task StopDrainsAudioAndKeepsTerminalTextUntilManualPaste()
    {
        var events = new ConcurrentQueue<string>();
        var capture = new FakeCapture(events);
        var engine = new FakeEngine(events);
        var injection = new FakeInjection(events);
        var settings = new FakeSettings();
        settings.Current.TextInjectionEnabled = true; // Legacy setting must not restore automatic typing.
        await using var coordinator = new RecognitionCoordinator(
            capture,
            engine,
            injection,
            settings,
            new ApplicationStateService(),
            new TranscriptStabilizer(
                new TextFormattingPolicy(),
                new FinalOnlyCommitPolicy()),
            new CaptionHistory(),
            NullPerformanceMonitor.Instance,
            NullLogger<RecognitionCoordinator>.Instance);

        await coordinator.StartAsync();
        capture.Write(new AudioChunk(1, DateTimeOffset.UtcNow, new float[160]));
        capture.Write(new AudioChunk(2, DateTimeOffset.UtcNow, new float[160]));

        await coordinator.StopAsync();

        var ordered = events.ToArray();
        AssertBefore(ordered, "capture-stop", "input-finished");
        AssertBefore(ordered, "audio:1", "input-finished");
        AssertBefore(ordered, "audio:2", "input-finished");
        Assert.DoesNotContain("inject:terminal tail", ordered);
        Assert.Equal("terminal tail", coordinator.PendingPaste.Text);
        Assert.True((await coordinator.PastePendingAsync())?.Succeeded);
        Assert.Contains("inject:terminal tail ", events);
        Assert.Empty(coordinator.PendingPaste.Text);
        Assert.Null(await coordinator.PastePendingAsync());
        Assert.False(coordinator.IsListening);
        Assert.Equal(TranscriptionSessionState.Stopped, coordinator.SessionState);
    }

    [Fact]
    public async Task DiagnosticsSelfTestUsesBalancedFramesAndTerminalResult()
    {
        var events = new ConcurrentQueue<string>();
        var engine = new FakeEngine(events);
        await using var coordinator = new RecognitionCoordinator(
            new FakeCapture(events),
            engine,
            new FakeInjection(events),
            new FakeSettings(),
            new ApplicationStateService(),
            new TranscriptStabilizer(
                new TextFormattingPolicy(),
                new FinalOnlyCommitPolicy()),
            new CaptionHistory(),
            NullPerformanceMonitor.Instance,
            NullLogger<RecognitionCoordinator>.Instance);

        var finalResults = await coordinator.RunSpeechSelfTestAsync(
            new float[AudioChunk.SampleRate * 11]);

        Assert.Equal(1, finalResults);
        var sampleCounts = engine.SampleCounts.ToArray();
        Assert.Equal(20, sampleCounts.Length);
        Assert.All(sampleCounts[..^1], count => Assert.Equal(8_960, count));
        Assert.Equal(5_760, sampleCounts[^1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecognitionContinuesDuringPasteAndOnlySuccessfulBatchIsConsumed(bool succeeds)
    {
        var events = new ConcurrentQueue<string>();
        var engine = new FakeEngine(events);
        var injection = new FakeInjection(events)
        {
            Completion = new TaskCompletionSource<TextInjectionResult>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        await using var coordinator = new RecognitionCoordinator(
            new FakeCapture(events), engine, injection, new FakeSettings(), new ApplicationStateService(),
            new TranscriptStabilizer(new TextFormattingPolicy()), new CaptionHistory(),
            NullPerformanceMonitor.Instance, NullLogger<RecognitionCoordinator>.Instance);
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.TranscriptUpdated += (_, _) =>
        {
            var text = coordinator.PendingPaste.Text;
            if (text == "First paragraph.") firstReady.TrySetResult();
            if (text == "First paragraph. Second paragraph.") secondReady.TrySetResult();
        };
        await coordinator.StartAsync();
        engine.EmitText("First paragraph.");
        await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(events, item => item.StartsWith("inject:", StringComparison.Ordinal));
        var paste = coordinator.PastePendingAsync();
        Assert.Null(await coordinator.PastePendingAsync());
        engine.EmitText("Second paragraph.");
        await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        injection.Completion.SetResult(new TextInjectionResult(
            succeeds ? TextInjectionStatus.Success : TextInjectionStatus.Failed));
        Assert.Equal(succeeds, (await paste)!.Succeeded);
        Assert.Equal(succeeds ? "Second paragraph." : "First paragraph. Second paragraph.", coordinator.PendingPaste.Text);
        Assert.Single(events, item => item.StartsWith("inject:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReloadWhileListeningEndsTheSessionAndLoadsTheModel()
    {
        await using var session = new Session();
        await session.Coordinator.StartAsync();

        await session.Coordinator.ReloadModelAsync();

        Assert.Equal(1, session.Engine.Reloads);
        Assert.False(session.Coordinator.IsListening);
        Assert.Equal(TranscriptionSessionState.Stopped, session.Coordinator.SessionState);
        Assert.Equal(ApplicationState.Ready, session.State.Current.State);
        await session.Coordinator.StartAsync();
        Assert.True(session.Coordinator.IsListening);
    }

    [Fact]
    public async Task UnloadWhileListeningStillAllowsLoadingAnotherModel()
    {
        await using var session = new Session();
        await session.Coordinator.StartAsync();

        await session.Coordinator.UnloadModelAsync();
        Assert.Equal(TranscriptionSessionState.Stopped, session.Coordinator.SessionState);
        await session.Coordinator.ReloadModelAsync();

        Assert.Equal(ApplicationState.Ready, session.State.Current.State);
    }

    [Fact]
    public async Task StopThatExceedsItsLimitLeavesTheSessionStartable()
    {
        await using var session = new Session(TimeSpan.FromMilliseconds(100));
        await session.Coordinator.StartAsync();
        await session.EmitPartialAsync("words already on screen");
        session.Engine.OnStop = token => Task.Delay(Timeout.Infinite, token);

        await session.Coordinator.StopAsync();

        Assert.Equal(TranscriptionSessionState.Stopped, session.Coordinator.SessionState);
        Assert.Equal(ApplicationState.Ready, session.State.Current.State);
        Assert.Equal("words already on screen", session.Coordinator.PendingPaste.Text);
        session.Engine.OnStop = null;
        await session.Coordinator.StartAsync();
        Assert.True(session.Coordinator.IsListening);
    }

    [Fact]
    public async Task StopWithADeadEngineLeavesTheSessionStartable()
    {
        await using var session = new Session();
        await session.Coordinator.StartAsync();
        session.Engine.OnStop = _ => throw new IOException("Pipe is broken.");

        await session.Coordinator.StopAsync();

        Assert.Equal(TranscriptionSessionState.Stopped, session.Coordinator.SessionState);
        Assert.Equal(ApplicationState.Ready, session.State.Current.State);
    }

    [Fact]
    public async Task ListeningCanRestartAfterTheAudioDeviceIsLostWithoutLosingText()
    {
        await using var session = new Session();
        await session.Coordinator.StartAsync();
        await session.EmitPartialAsync("words before the headset was unplugged");
        session.Engine.OnStop = _ => throw new IOException("Pipe is broken.");

        session.Capture.Fail(new InvalidOperationException("0x88890004"));
        await session.WaitForStateAsync(ApplicationState.Error);
        Assert.True(session.State.Current.State.CanToggleListening());
        await session.Coordinator.StartAsync();

        Assert.True(session.Coordinator.IsListening);
        Assert.Contains("capture-stop", session.Events);
        Assert.Equal("words before the headset was unplugged", session.Coordinator.PendingPaste.Text);
    }

    [Fact]
    public async Task EngineFailureDuringSpeechRecoversWithoutLosingText()
    {
        await using var session = new Session();
        await session.Coordinator.StartAsync();
        await session.EmitPartialAsync("words before the engine failed");
        var failures = 1;
        session.Engine.OnAudio = () =>
        {
            if (Interlocked.Decrement(ref failures) == 0) throw new IOException("Pipe is broken.");
        };

        session.Capture.Write(new AudioChunk(1, DateTimeOffset.UtcNow, new float[160]));
        session.Capture.Write(new AudioChunk(2, DateTimeOffset.UtcNow, new float[160]));
        await WaitUntilAsync(() => session.Events.Contains("audio:2") &&
            session.Coordinator.PendingPaste.Text.Length > 0);

        Assert.True(session.Coordinator.IsListening);
        Assert.Equal(ApplicationState.Listening, session.State.Current.State);
        Assert.Equal("words before the engine failed", session.Coordinator.PendingPaste.Text);
    }

    [Fact]
    public async Task StartLoadsAnEngineThatIsNoLongerReady()
    {
        await using var session = new Session();
        session.Engine.IsReady = false;

        await session.Coordinator.StartAsync();

        Assert.Equal(1, session.Engine.Initializations);
        Assert.True(session.Coordinator.IsListening);
    }

    [Theory]
    [InlineData(true, ApplicationState.Error)]
    [InlineData(false, ApplicationState.ModelMissing)]
    public async Task LoadFailureOnlyAsksForAModelWhenNoneIsInstalled(bool installed, ApplicationState expected)
    {
        await using var session = new Session();
        session.Engine.ModelInformation = new ModelInformation("fake", "Fake", "", installed);
        session.Engine.OnInitialize = () => throw new InvalidOperationException("No worker could be started.");

        await session.Coordinator.InitializeAsync();

        Assert.Equal(expected, session.State.Current.State);
    }

    [Fact]
    public async Task PastingDuringSpeechNeverSplitsTheWordBeingSpoken()
    {
        await using var session = new Session();
        await session.Coordinator.StartAsync();
        await session.EmitPartialAsync("ask what you can do for your count");

        await session.Coordinator.PastePendingAsync();
        await session.EmitPartialAsync("country and mine", heard: "ask what you can do for your country and mine");
        await session.Coordinator.PastePendingAsync();

        Assert.Equal(["ask what you can do for your ", "country and "], session.Injection.Texts);
    }

    [Fact]
    public async Task TheOnlyVisibleWordIsPastedEvenDuringSpeech()
    {
        await using var session = new Session();
        await session.Coordinator.StartAsync();
        await session.EmitPartialAsync("hello");

        await session.Coordinator.PastePendingAsync();

        Assert.Equal(["hello "], session.Injection.Texts);
    }

    [Fact]
    public async Task ALateFullStopDoesNotStartTheNextPaste()
    {
        await using var session = new Session();
        await session.Coordinator.StartAsync();
        await session.EmitPartialAsync("done");
        await session.Coordinator.PastePendingAsync();

        await session.EmitPartialAsync(".", heard: "done.");
        Assert.Null(await session.Coordinator.PastePendingAsync());
        Assert.Empty(session.Coordinator.PendingPaste.Text);
        await session.EmitPartialAsync("Next one.", heard: "done. Next one.");
        await session.Coordinator.PastePendingAsync();

        Assert.Equal(["done ", "Next one. "], session.Injection.Texts);
    }

    [Fact]
    public async Task HeldBackWordsArriveWhenPlaybackStops()
    {
        await using var session = new Session();
        await session.Coordinator.StartAsync();
        // Like a streaming model: the last word only appears once something follows it.
        session.Engine.OnChunk = chunk =>
        {
            var silent = chunk.Samples.All(sample => sample == 0);
            session.Engine.EmitText(silent ? "my fellow Americans" : "my fellow", isFinal: false);
        };

        session.Capture.Write(new AudioChunk(1, DateTimeOffset.UtcNow, Enumerable.Repeat(0.1f, 160).ToArray()));

        await WaitUntilAsync(() => session.Coordinator.PendingPaste.Partial == "my fellow Americans");
        await WaitUntilAsync(() => session.Captions.Snapshot().StablePartialText == "my fellow Americans");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class Session : IAsyncDisposable
    {
        public Session(TimeSpan? stopTimeout = null)
        {
            Capture = new FakeCapture(Events);
            Engine = new FakeEngine(Events);
            Coordinator = new RecognitionCoordinator(
                Capture, Engine, Injection = new FakeInjection(Events), new FakeSettings(), State,
                new TranscriptStabilizer(new TextFormattingPolicy(), new FinalOnlyCommitPolicy()),
                Captions, NullPerformanceMonitor.Instance,
                NullLogger<RecognitionCoordinator>.Instance)
            {
                StopTimeout = stopTimeout ?? TimeSpan.FromSeconds(10),
            };
        }

        public ConcurrentQueue<string> Events { get; } = new();

        public ApplicationStateService State { get; } = new();

        public CaptionHistory Captions { get; } = new();

        public FakeInjection Injection { get; }

        public FakeCapture Capture { get; }

        public FakeEngine Engine { get; }

        public RecognitionCoordinator Coordinator { get; }

        public async Task EmitPartialAsync(string pending, string? heard = null)
        {
            Engine.EmitText(heard ?? pending, isFinal: false);
            await WaitUntilAsync(() => Coordinator.PendingPaste.Partial == pending);
        }

        public Task WaitForStateAsync(ApplicationState state) =>
            WaitUntilAsync(() => State.Current.State == state);

        public ValueTask DisposeAsync()
        {
            Engine.OnStop = null;
            return Coordinator.DisposeAsync();
        }
    }

    private static void AssertBefore(string[] actual, string first, string second)
    {
        var firstIndex = Array.IndexOf(actual, first);
        var secondIndex = Array.IndexOf(actual, second);
        Assert.True(
            firstIndex >= 0 && secondIndex > firstIndex,
            $"Expected '{first}' before '{second}'. Actual: {string.Join(", ", actual)}");
    }

    private sealed class FakeCapture : IAudioCaptureService
    {
        private readonly ConcurrentQueue<string> _events;
        private Channel<AudioChunk> _chunks = CreateChannel();

        public FakeCapture(ConcurrentQueue<string> events)
        {
            _events = events;
        }

        public bool IsCapturing { get; private set; }

        public event EventHandler<AudioLevelEventArgs>? AudioLevelChanged
        {
            add { }
            remove { }
        }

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
            Task.FromResult<IReadOnlyList<AudioDevice>>([]);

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

        public void Fail(Exception exception) => _chunks.Writer.TryComplete(exception);

        public void Write(AudioChunk chunk) => Assert.True(_chunks.Writer.TryWrite(chunk));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static Channel<AudioChunk> CreateChannel() =>
            Channel.CreateUnbounded<AudioChunk>();
    }

    private sealed class FakeEngine : ISpeechRecognitionEngine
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

    private sealed class FakeInjection : ITextInjectionService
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

    private sealed class FakeSettings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public Task LoadAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SaveAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
