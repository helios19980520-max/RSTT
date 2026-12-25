using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RSTT.Core.Abstractions;
using RSTT.Core.Models;
using RSTT.Core.State;
using RSTT.Core.Transcription;

namespace RSTT.App.Services;

/// <summary>
/// Owns one recognition session. Audio, transcript stabilization, and UI delivery
/// remain independent of user-requested clipboard pastes.
/// </summary>
public sealed partial class RecognitionCoordinator : IAsyncDisposable
{
    private const int ResultQueueCapacity = 128;
    private static readonly TimeSpan UiInterval = TimeSpan.FromMilliseconds(50);
    // The slowest streaming model decodes in 1.12 s steps; text that has not changed for
    // longer than that is complete.
    private static readonly TimeSpan TextSettleTime = TimeSpan.FromSeconds(1.5);
    // More than the look-ahead of any streaming model and the end-of-segment silence of any other.
    private static readonly TimeSpan MaximumPauseSilence = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RepeatedWarningInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RecognitionStallThreshold = TimeSpan.FromSeconds(5);
    private const double SpeechLevelThreshold = 0.012;

    private readonly IAudioCaptureService _audioCapture;
    private readonly ISpeechRecognitionEngine _speechEngine;
    private readonly ITextInjectionService _textInjection;
    private readonly ISettingsService _settings;
    private readonly IApplicationStateService _applicationState;
    private readonly TranscriptStabilizer _stabilizer;
    private readonly CaptionHistory _captionHistory;
    private readonly IPerformanceMonitor _performance;
    private readonly ILogger<RecognitionCoordinator> _logger;
    private readonly object _transcriptGate = new();
    private readonly PendingPasteBuffer _pendingPaste = new();
    private readonly SemaphoreSlim _pasteGate = new(1, 1);
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _sessionStateGate = new();
    private readonly object _uiGate = new();
    private readonly object _terminalWriteGate = new();
    private readonly List<Task> _pendingTerminalWrites = [];
    private readonly TranscriptionSessionStateMachine _sessionState = new();
    private CancellationTokenSource? _audioCancellation;
    private CancellationTokenSource? _uiCancellation;
    private ChannelWriter<ResultEnvelope>? _resultWriter;
    private Task? _audioWorker;
    private Task? _resultWorker;
    private Task? _uiWorker;
    private TranscriptUpdate? _pendingUiUpdate;
    private int _pendingUiCoalesced;
    private long _generation;
    private long _lastResultQueueWarning;
    private long _lastAudioTimestamp;
    private long _lastSpeechTimestamp;
    private long _lastRecognitionTimestamp;
    private long _lastHealthCheckTimestamp;
    private long _lastStallWarning;
    private int _recognizerRecoveryAttempted;
    private bool _isListening;

    public RecognitionCoordinator(
        IAudioCaptureService audioCapture,
        ISpeechRecognitionEngine speechEngine,
        ITextInjectionService textInjection,
        ISettingsService settings,
        IApplicationStateService applicationState,
        TranscriptStabilizer stabilizer,
        CaptionHistory captionHistory,
        IPerformanceMonitor performance,
        ILogger<RecognitionCoordinator> logger)
    {
        _audioCapture = audioCapture;
        _speechEngine = speechEngine;
        _textInjection = textInjection;
        _settings = settings;
        _applicationState = applicationState;
        _stabilizer = stabilizer;
        _captionHistory = captionHistory;
        _performance = performance;
        _logger = logger;
        _speechEngine.RecognitionResultAvailable += OnRecognitionResultAvailable;
        _audioCapture.AudioLevelChanged += OnAudioLevelChanged;
    }

    public bool IsListening => Volatile.Read(ref _isListening);

    /// <summary>How long a stop may drain queued audio before it is cut off.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TranscriptionSessionState SessionState
    {
        get
        {
            lock (_sessionStateGate)
            {
                return _sessionState.Current;
            }
        }
    }

    public event EventHandler<TranscriptUpdate>? TranscriptUpdated;

    /// <summary>Raised with the text that was pasted into another program.</summary>
    public event EventHandler<string>? TextPasted;

    public PendingPasteSnapshot PendingPaste => _pendingPaste.Snapshot();

    public async Task<TextInjectionResult?> PastePendingAsync(CancellationToken cancellationToken = default)
    {
        if (!await _pasteGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return null;
        try
        {
            PendingPasteSnapshot batch;
            lock (_transcriptGate)
            {
                var stillSpeaking = IsListening && Stopwatch.GetElapsedTime(
                    Interlocked.Read(ref _lastRecognitionTimestamp)) < TextSettleTime;
                if (_stabilizer.CommitPending(stillSpeaking) is { } committed) _pendingPaste.Apply(committed);
                batch = _pendingPaste.Snapshot();
                if (stillSpeaking && batch.Text.Length == 0 && _stabilizer.CommitPending() is { } onlyWord)
                {
                    // Nothing else is waiting, so paste what is on screen.
                    _pendingPaste.Apply(onlyWord);
                    batch = _pendingPaste.Snapshot();
                }
            }

            var text = PasteFormatting.ForPaste(batch.Text);
            if (text.Length == 0)
            {
                if (batch.Text.Length > 0)
                {
                    // Only the punctuation of text that is already pasted was left.
                    _pendingPaste.Consume(batch.ThroughId);
                    PublishPendingPaste();
                }

                return null;
            }

            LogCommitBoundary(_logger, Volatile.Read(ref _generation), batch.ThroughId, 0,
                text.Length, ComputeTextHash(text));
            var result = await _textInjection.InjectAsync(new InjectionRequest(
                new SessionGenerationId(Volatile.Read(ref _generation)), batch.ThroughId, 0,
                text, DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false);
            _performance.RecordInjectionAttempt(text.Length, result.SendInputCallCount, result.Succeeded);
            if (result.Succeeded)
            {
                _pendingPaste.Consume(batch.ThroughId);
                _performance.RecordInjection();
                TextPasted?.Invoke(this, text.Trim());
            }
            else if (result.Status == TextInjectionStatus.SelfFocused)
            {
                LogSelfFocusedInjectionSuppressed(_logger);
            }
            else
            {
                LogInjectionNotCompleted(_logger, result.Status, result.DiagnosticMessage ?? "Paste was not completed.");
            }
            PublishPendingPaste();
            return result;
        }
        finally { _pasteGate.Release(); }
    }

    public void ClearPendingPaste()
    {
        lock (_transcriptGate)
        {
            _ = _stabilizer.CommitPending();
            _pendingPaste.Clear();
        }
        PublishPendingPaste();
    }

    private void PublishPendingPaste() => QueueUiUpdate(new TranscriptUpdate(
        new TranscriptSnapshot(string.Empty, string.Empty, string.Empty), [], true));


    public event EventHandler<ApplicationStateSnapshot>? StateChanged
    {
        add => _applicationState.Changed += value;
        remove => _applicationState.Changed -= value;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TransitionSessionTo(TranscriptionSessionState.LoadingModel);
            _applicationState.TransitionTo(ApplicationState.ModelLoading, "Loading local speech model…");
            await _speechEngine.InitializeAsync(cancellationToken).ConfigureAwait(false);
            TransitionSessionTo(TranscriptionSessionState.Stopped);
            _applicationState.TransitionTo(ApplicationState.Ready, "Model ready");
        }
        catch (Exception exception)
        {
            TransitionSessionTo(TranscriptionSessionState.Faulted);
            ReportModelFailure(exception);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var failureMessage = "The speech engine could not be started.";
        try
        {
            if (IsListening)
            {
                return;
            }

            if (_audioWorker is not null || _resultWorker is not null)
            {
                // The previous session failed on its own (audio device lost, engine
                // error), so nobody has released its workers and capture yet.
                await StopUnsafeAsync().ConfigureAwait(false);
            }

            TransitionSessionTo(TranscriptionSessionState.Starting);
            if (!_speechEngine.IsReady)
            {
                TransitionSessionTo(TranscriptionSessionState.LoadingModel);
                _applicationState.TransitionTo(
                    ApplicationState.ModelLoading,
                    "Loading local speech model…");
                try
                {
                    await _speechEngine.InitializeAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    TransitionSessionTo(TranscriptionSessionState.Faulted);
                    ReportModelFailure(exception);
                    return;
                }
            }

            lock (_transcriptGate) { _stabilizer.Reset(); }
            _captionHistory.Reset();
            var sessionStarted = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref _lastAudioTimestamp, sessionStarted);
            Interlocked.Exchange(ref _lastSpeechTimestamp, 0);
            Interlocked.Exchange(ref _lastRecognitionTimestamp, sessionStarted);
            Interlocked.Exchange(ref _lastHealthCheckTimestamp, sessionStarted);
            Interlocked.Exchange(ref _lastStallWarning, 0);
            Interlocked.Exchange(ref _recognizerRecoveryAttempted, 0);
            await _speechEngine.ResetAsync(cancellationToken).ConfigureAwait(false);
            await _speechEngine.StartAsync(cancellationToken).ConfigureAwait(false);

            var generation = new SessionGenerationId(Interlocked.Increment(ref _generation));
            _audioCancellation = new CancellationTokenSource();
            CreateSessionWorkers(generation);

            failureMessage = "Audio capture could not be started.";
            TransitionSessionTo(TranscriptionSessionState.StartingAudio);
            await _audioCapture
                .StartAsync(_settings.Current.AudioDeviceId, cancellationToken)
                .ConfigureAwait(false);

            Volatile.Write(ref _isListening, true);
            _audioWorker = Task.Run(
                () => ProcessAudioAsync(generation, _audioCancellation.Token),
                CancellationToken.None);
            TransitionSessionTo(TranscriptionSessionState.Listening);
            _applicationState.TransitionTo(
                ApplicationState.Listening,
                "Listening to system audio");
        }
        catch (Exception exception)
        {
            TransitionSessionTo(TranscriptionSessionState.Faulted);
            _applicationState.TransitionTo(
                ApplicationState.Error,
                failureMessage,
                exception);
            LogPipelineStartFailed(_logger, exception);
            await StopUnsafeAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task ReloadModelAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsListening || _audioWorker is not null)
            {
                await StopUnsafeAsync().ConfigureAwait(false);
            }

            if (SessionState == TranscriptionSessionState.Faulted)
            {
                TransitionSessionTo(TranscriptionSessionState.Stopped);
            }

            TransitionSessionTo(TranscriptionSessionState.LoadingModel);
            _applicationState.TransitionTo(
                ApplicationState.ModelLoading,
                "Loading local speech model…");
            await _speechEngine.ReloadAsync(cancellationToken).ConfigureAwait(false);
            TransitionSessionTo(TranscriptionSessionState.Stopped);
            _applicationState.TransitionTo(ApplicationState.Ready, "Ready");
        }
        catch (Exception exception)
        {
            TransitionSessionTo(TranscriptionSessionState.Faulted);
            ReportModelFailure(exception);
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task UnloadModelAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsListening || _audioWorker is not null)
            {
                await StopUnsafeAsync().ConfigureAwait(false);
            }

            await _speechEngine.UnloadAsync(cancellationToken).ConfigureAwait(false);
            if (SessionState == TranscriptionSessionState.Faulted)
            {
                TransitionSessionTo(TranscriptionSessionState.Stopped);
            }

            _applicationState.TransitionTo(
                ApplicationState.ModelMissing,
                "Install a speech model to begin");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<int> RunSpeechSelfTestAsync(
        ReadOnlyMemory<float> samples,
        CancellationToken cancellationToken = default)
    {
        if (samples.IsEmpty)
        {
            throw new ArgumentException(
                "Self-test audio cannot be empty.",
                nameof(samples));
        }

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        EventHandler<RecognitionHypothesis>? handler = null;
        var started = false;
        var finalResults = 0;
        try
        {
            if (IsListening || _audioWorker is not null)
            {
                throw new InvalidOperationException(
                    "Diagnostics cannot run while a live session is active.");
            }

            if (!_speechEngine.IsReady)
            {
                throw new InvalidOperationException(
                    "The selected speech engine is not ready.");
            }

            var generation = new SessionGenerationId(
                Interlocked.Increment(ref _generation));
            handler = (_, hypothesis) =>
            {
                if (hypothesis.SessionGenerationId == generation &&
                    hypothesis.IsFinal &&
                    !string.IsNullOrWhiteSpace(hypothesis.Text))
                {
                    Interlocked.Increment(ref finalResults);
                }
            };
            _speechEngine.RecognitionResultAvailable += handler;
            LogSelfTestStage(_logger, "reset");
            await _speechEngine.ResetAsync(cancellationToken).ConfigureAwait(false);
            LogSelfTestStage(_logger, "start");
            await _speechEngine.StartAsync(cancellationToken).ConfigureAwait(false);
            started = true;

            // Use the balanced native-streaming frame size for diagnostics.
            // A 100 ms request cadence forces needless decode/control
            // round-trips and can make the bundled 11-second sample exceed
            // the self-test timeout on otherwise healthy workers.
            const int frameSamples = AudioChunk.SampleRate * 560 / 1_000;
            var frameCount = (samples.Length + frameSamples - 1) / frameSamples;
            long sequence = 0;
            for (var offset = 0; offset < samples.Length; offset += frameSamples)
            {
                var count = Math.Min(frameSamples, samples.Length - offset);
                LogSelfTestStage(
                    _logger,
                    $"audio frame {sequence + 1}/{frameCount}");
                await _speechEngine.ProcessAudioAsync(
                        new AudioChunk(
                            ++sequence,
                            DateTimeOffset.UtcNow,
                            samples.Slice(offset, count).ToArray(),
                            generation),
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            LogSelfTestStage(_logger, "finish");
            await _speechEngine.StopAsync(cancellationToken).ConfigureAwait(false);
            started = false;
            LogSelfTestStage(_logger, "complete");
            return Volatile.Read(ref finalResults);
        }
        finally
        {
            if (handler is not null)
            {
                _speechEngine.RecognitionResultAvailable -= handler;
            }

            if (started)
            {
                try
                {
                    using var cleanupTimeout =
                        new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await _speechEngine.StopAsync(cleanupTimeout.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogSelfTestCleanupFailed(_logger, exception);
                }
            }

            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsListening &&
                _audioWorker is null &&
                _resultWorker is null)
            {
                return;
            }

            if (SessionState != TranscriptionSessionState.Faulted)
            {
                TransitionSessionTo(TranscriptionSessionState.Completing);
            }

            _applicationState.TransitionTo(ApplicationState.Stopping, "Finishing final words…");
            await StopUnsafeAsync().ConfigureAwait(false);
            _applicationState.TransitionTo(
                ApplicationState.Ready,
                _speechEngine.IsReady
                    ? "Model ready"
                    : "The speech engine will restart when you start listening.");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void CreateSessionWorkers(SessionGenerationId generation)
    {
        var results = Channel.CreateBounded<ResultEnvelope>(
            new BoundedChannelOptions(ResultQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
        _resultWriter = results.Writer;
        lock (_terminalWriteGate)
        {
            _pendingTerminalWrites.Clear();
        }
        _pendingUiUpdate = null;
        _pendingUiCoalesced = 0;
        _uiCancellation = new CancellationTokenSource();
        _resultWorker = Task.Run(
            () => ProcessResultsAsync(results.Reader, generation),
            CancellationToken.None);
        _uiWorker = Task.Run(
            () => PublishUiUpdatesAsync(_uiCancellation.Token),
            CancellationToken.None);
    }

    private async Task ProcessAudioAsync(
        SessionGenerationId generation,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var chunk in AudioPauseFiller
                               .ReadAsync(_audioCapture.ReadChunksAsync, MaximumPauseSilence, cancellationToken)
                               .ConfigureAwait(false))
            {
                Interlocked.Exchange(ref _lastAudioTimestamp, Stopwatch.GetTimestamp());
                try
                {
                    await _speechEngine
                        .ProcessAudioAsync(
                            chunk with { SessionGenerationId = generation },
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    !cancellationToken.IsCancellationRequested &&
                    Interlocked.CompareExchange(
                        ref _recognizerRecoveryAttempted,
                        1,
                        0) == 0)
                {
                    LogRecognizerRecoveryAttempt(_logger, exception);
                    try
                    {
                        await _speechEngine
                            .ResetAsync(cancellationToken)
                            .ConfigureAwait(false);
                        var writer = Volatile.Read(ref _resultWriter);
                        writer?.TryWrite(ResultEnvelope.CreateReset(
                            generation));
                        _applicationState.TransitionTo(
                            ApplicationState.Listening,
                            "Recovered from a recognition engine error");
                        LogRecognizerRecoverySucceeded(_logger);
                    }
                    catch (Exception recoveryException) when (
                        !cancellationToken.IsCancellationRequested)
                    {
                        throw new AggregateException(
                            "Recognition failed and the single controlled recovery attempt also failed.",
                            exception,
                            recoveryException);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogWorkerFailed(_logger, exception);
            if (cancellationToken.IsCancellationRequested)
            {
                // Stop already gave up on this worker. Its late failure must not
                // change the state of whatever session is active now.
                return;
            }

            Volatile.Write(ref _isListening, false);
            TransitionSessionTo(TranscriptionSessionState.Faulted);
            _applicationState.TransitionTo(
                ApplicationState.Error,
                "The audio pipeline stopped unexpectedly.",
                exception);
        }
    }

    private async Task ProcessResultsAsync(
        ChannelReader<ResultEnvelope> reader,
        SessionGenerationId generation)
    {
        try
        {
            await foreach (var envelope in reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (envelope.Generation != generation ||
                    generation.Value != Volatile.Read(ref _generation))
                {
                    continue;
                }

                if (envelope.ResetCurrentSegment)
                {
                    KeepUnfinishedText();
                    lock (_transcriptGate)
                    {
                        _stabilizer.ResetCurrentSegment();
                        _pendingPaste.ClearPartial();
                    }
                    _captionHistory.ClearPartial();
                    PublishPendingPaste();
                    continue;
                }

                if (envelope.Result is not { } result)
                {
                    continue;
                }

                TranscriptUpdate update;
                lock (_transcriptGate)
                {
                    update = _stabilizer.Process(result);
                    _pendingPaste.Apply(update);
                }
                _captionHistory.Apply(update);
                QueueUiUpdate(update);
            }
        }
        catch (Exception exception)
        {
            LogResultProcessingFailed(_logger, exception);
        }
    }

    private async Task PublishUiUpdatesAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(UiInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                lock (_uiGate)
                {
                    PublishPendingUiUpdateUnsafe();
                }

                if (_captionHistory.SettlePartial(TextSettleTime))
                {
                    PublishPendingPaste();
                }

                CheckSessionHealth();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void QueueUiUpdate(TranscriptUpdate update)
    {
        lock (_uiGate)
        {
            if (update.IsFinal)
            {
                _pendingUiUpdate = null;
                var coalesced = _pendingUiCoalesced;
                _pendingUiCoalesced = 0;
                PublishUiUpdateUnsafe(update, coalesced);
                return;
            }

            if (_pendingUiUpdate is not null)
            {
                _pendingUiCoalesced++;
            }

            _pendingUiUpdate = update;
        }
    }

    private void PublishPendingUiUpdateUnsafe()
    {
        if (_pendingUiUpdate is not { } update)
        {
            return;
        }

        _pendingUiUpdate = null;
        var coalesced = _pendingUiCoalesced;
        _pendingUiCoalesced = 0;
        PublishUiUpdateUnsafe(update, coalesced);
    }

    private void PublishUiUpdateUnsafe(
        TranscriptUpdate update,
        int coalescedEvents = 0)
    {
        _performance.RecordUiUpdate(coalescedEvents);
        TranscriptUpdated?.Invoke(this, update);
    }

    /// <summary>
    /// Ends the current session from any state and always leaves it Stopped, so a
    /// failed or slow stop can never block the next start or reload.
    /// </summary>
    private async Task StopUnsafeAsync()
    {
        if (SessionState is TranscriptionSessionState.Listening or
            TranscriptionSessionState.Recovering)
        {
            TransitionSessionTo(TranscriptionSessionState.Completing);
        }

        var incompleteStage = "stop WASAPI capture and complete raw audio";
        using var timeout = new CancellationTokenSource(StopTimeout);
        try
        {
            // IsListening intentionally remains true throughout completion so UI
            // reflects an active generation and terminal commits stay admissible.
            await _audioCapture.StopAsync(timeout.Token).ConfigureAwait(false);

            incompleteStage = "drain normalized audio into the recognizer";
            await AwaitWorkerAsync(_audioWorker, timeout.Token).ConfigureAwait(false);
            _audioWorker = null;

            incompleteStage = "finish the sherpa stream and emit its terminal hypothesis";
            await _speechEngine.StopAsync(timeout.Token).ConfigureAwait(false);
            if (SessionState == TranscriptionSessionState.Completing)
            {
                TransitionSessionTo(TranscriptionSessionState.Stopping);
            }

            incompleteStage = "drain recognition results and transcript commits";
            await AwaitPendingTerminalWritesAsync(timeout.Token).ConfigureAwait(false);
            var resultWriter = Interlocked.Exchange(ref _resultWriter, null);
            resultWriter?.TryComplete();
            await AwaitWorkerAsync(_resultWorker, timeout.Token).ConfigureAwait(false);
            _resultWorker = null;

            incompleteStage = "publish the final UI snapshot";
            lock (_uiGate)
            {
                PublishPendingUiUpdateUnsafe();
            }
        }
        catch (Exception exception)
        {
            if (exception is OperationCanceledException && timeout.IsCancellationRequested)
            {
                LogStopTimedOut(_logger, incompleteStage, StopTimeout.TotalSeconds);
            }
            else
            {
                LogStopFailed(_logger, incompleteStage, exception);
            }

            _audioCancellation?.Cancel();
            Interlocked.Exchange(ref _resultWriter, null)?.TryComplete();
            await AwaitPendingTerminalWritesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            // Only now does this generation become stopped. Cancellation is a
            // hard-stop fallback, never the normal queue-draining mechanism.
            Volatile.Write(ref _isListening, false);
            _audioCancellation?.Cancel();
            _uiCancellation?.Cancel();
            await AwaitWorkersBestEffortAsync(
                    _audioWorker,
                    _resultWorker,
                    _uiWorker)
                .ConfigureAwait(false);
            _audioWorker = null;
            _resultWorker = null;
            _uiWorker = null;
            _uiCancellation?.Dispose();
            _uiCancellation = null;
            _audioCancellation?.Dispose();
            _audioCancellation = null;
        }

        // Without a final result (engine died or was cut off) the words already on
        // screen would vanish with the next session.
        KeepUnfinishedText();

        var snapshot = _performance.GetSnapshot();
        LogSessionPerformance(
            _logger,
            snapshot.Provider,
            snapshot.ModelId,
            snapshot.ProcessCpuPercent,
            snapshot.RealtimeFactor,
            snapshot.DecodeP50Ms,
            snapshot.DecodeP95Ms,
            snapshot.DecodeMaxMs,
            snapshot.AudioQueueDurationMs,
            snapshot.OldestAudioAgeMs,
            snapshot.DroppedAudioMilliseconds,
            snapshot.CoalescedUiEvents);

        if (SessionState == TranscriptionSessionState.Completing)
        {
            TransitionSessionTo(TranscriptionSessionState.Stopping);
        }

        if (SessionState is TranscriptionSessionState.Stopping or
            TranscriptionSessionState.Faulted)
        {
            TransitionSessionTo(TranscriptionSessionState.Stopped);
        }
    }

    private void KeepUnfinishedText()
    {
        lock (_transcriptGate)
        {
            if (_stabilizer.CommitPending() is not { } unfinished)
            {
                return;
            }

            _pendingPaste.Apply(unfinished);
        }

        PublishPendingPaste();
    }

    private void ReportModelFailure(Exception exception)
    {
        if (!_speechEngine.ModelInformation.IsInstalled)
        {
            _applicationState.TransitionTo(
                ApplicationState.ModelMissing,
                "Install a speech model to begin",
                exception);
            LogModelNotReady(_logger, exception.Message);
            return;
        }

        _applicationState.TransitionTo(
            ApplicationState.Error,
            "Speech model could not be loaded.",
            exception);
        LogEngineInitializationFailed(_logger, exception);
    }

    private void OnRecognitionResultAvailable(object? sender, RecognitionHypothesis result)
    {
        Interlocked.Exchange(ref _lastRecognitionTimestamp, Stopwatch.GetTimestamp());
        var generation = new SessionGenerationId(Volatile.Read(ref _generation));
        if (result.SessionGenerationId != generation)
        {
            LogStaleHypothesisDropped(
                _logger,
                result.SessionGenerationId.Value,
                generation.Value,
                result.SequenceId);
            return;
        }

        var writer = Volatile.Read(ref _resultWriter);
        var envelope = new ResultEnvelope(generation, result);
        if (writer is null || writer.TryWrite(envelope))
        {
            return;
        }

        // Partial UI hypotheses may be dropped under sustained overload. A
        // terminal hypothesis instead waits asynchronously for bounded channel
        // capacity and Stop awaits that write before completing the channel.
        if (result.IsFinal)
        {
            var pendingWrite = writer.WriteAsync(envelope).AsTask();
            lock (_terminalWriteGate)
            {
                _pendingTerminalWrites.RemoveAll(static task => task.IsCompleted);
                _pendingTerminalWrites.Add(pendingWrite);
            }

            return;
        }

        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _lastResultQueueWarning);
        if (previous == 0 ||
            Stopwatch.GetElapsedTime(previous, now) >= RepeatedWarningInterval)
        {
            if (Interlocked.CompareExchange(
                    ref _lastResultQueueWarning,
                    now,
                    previous) == previous)
            {
                LogResultQueueFull(_logger);
            }
        }
    }

    private void OnAudioLevelChanged(object? sender, AudioLevelEventArgs eventArgs)
    {
        if (IsListening && eventArgs.Peak >= SpeechLevelThreshold)
        {
            Interlocked.Exchange(ref _lastSpeechTimestamp, Stopwatch.GetTimestamp());
        }
    }

    private void CheckSessionHealth()
    {
        if (!IsListening)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var lastCheck = Interlocked.Read(ref _lastHealthCheckTimestamp);
        if (Stopwatch.GetElapsedTime(lastCheck, now) < HealthCheckInterval)
        {
            return;
        }

        Interlocked.Exchange(ref _lastHealthCheckTimestamp, now);
        var lastAudio = Interlocked.Read(ref _lastAudioTimestamp);
        var lastSpeech = Interlocked.Read(ref _lastSpeechTimestamp);
        var lastResult = Interlocked.Read(ref _lastRecognitionTimestamp);
        if (lastSpeech == 0 ||
            Stopwatch.GetElapsedTime(lastAudio, now) > HealthCheckInterval ||
            Stopwatch.GetElapsedTime(lastSpeech, now) > HealthCheckInterval ||
            Stopwatch.GetElapsedTime(lastResult, now) < RecognitionStallThreshold)
        {
            return;
        }

        var previous = Interlocked.Read(ref _lastStallWarning);
        if (previous != 0 &&
            Stopwatch.GetElapsedTime(previous, now) < RepeatedWarningInterval)
        {
            return;
        }

        Interlocked.Exchange(ref _lastStallWarning, now);
        var snapshot = _performance.GetSnapshot();
        LogRecognitionStall(
            _logger,
            Stopwatch.GetElapsedTime(lastResult, now).TotalSeconds,
            snapshot.AudioQueueDurationMs,
            snapshot.OldestAudioAgeMs,
            snapshot.DecodeP95Ms,
            snapshot.ProcessCpuPercent,
            snapshot.Provider,
            snapshot.ModelId);
    }

    private void TransitionSessionTo(TranscriptionSessionState next)
    {
        lock (_sessionStateGate)
        {
            if (_sessionState.Current == next)
            {
                return;
            }

            _sessionState.TransitionTo(next);
        }
    }

    private static async Task AwaitWorkerAsync(
        Task? worker,
        CancellationToken cancellationToken = default)
    {
        if (worker is null)
        {
            return;
        }

        try
        {
            await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task AwaitPendingTerminalWritesAsync(CancellationToken cancellationToken)
    {
        Task[] pending;
        lock (_terminalWriteGate)
        {
            pending = _pendingTerminalWrites.ToArray();
        }

        if (pending.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
        }
        finally
        {
            lock (_terminalWriteGate)
            {
                _pendingTerminalWrites.RemoveAll(static task => task.IsCompleted);
            }
        }
    }

    private static async Task AwaitWorkersBestEffortAsync(params Task?[] workers)
    {
        var remaining = workers.Where(static worker => worker is not null).Cast<Task>().ToArray();
        if (remaining.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The five-second stop timeout already records the precise incomplete
            // stage. This short wait only lets cooperative cancellation settle.
        }
    }

    private static string ComputeTextHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];

    public async ValueTask DisposeAsync()
    {
        _speechEngine.RecognitionResultAvailable -= OnRecognitionResultAvailable;
        _audioCapture.AudioLevelChanged -= OnAudioLevelChanged;
        await StopAsync().ConfigureAwait(false);
        _audioCancellation?.Dispose();
        _uiCancellation?.Dispose();
        _lifecycleLock.Dispose();
        await _pasteGate.WaitAsync().ConfigureAwait(false);
        _pasteGate.Dispose();
    }

    private sealed record ResultEnvelope(
        SessionGenerationId Generation,
        RecognitionHypothesis? Result,
        bool ResetCurrentSegment = false)
    {
        public static ResultEnvelope CreateReset(SessionGenerationId generation) =>
            new(generation, null, true);
    }

    [LoggerMessage(LogLevel.Information, "Local speech model is not ready: {Message}")]
    private static partial void LogModelNotReady(ILogger logger, string message);

    [LoggerMessage(LogLevel.Error, "Failed to initialize local speech engine.")]
    private static partial void LogEngineInitializationFailed(
        ILogger logger,
        Exception exception);

    [LoggerMessage(LogLevel.Warning, "Speech self-test cleanup failed.")]
    private static partial void LogSelfTestCleanupFailed(
        ILogger logger,
        Exception exception);

    [LoggerMessage(LogLevel.Information, "Speech self-test entered stage {Stage}.")]
    private static partial void LogSelfTestStage(ILogger logger, string stage);

    [LoggerMessage(LogLevel.Error, "Failed to start the audio recognition pipeline.")]
    private static partial void LogPipelineStartFailed(
        ILogger logger,
        Exception exception);

    [LoggerMessage(LogLevel.Error, "Audio recognition worker terminated unexpectedly.")]
    private static partial void LogWorkerFailed(
        ILogger logger,
        Exception exception);

    [LoggerMessage(
        LogLevel.Warning,
        "Paste was not completed ({Status}): {Message}")]
    private static partial void LogInjectionNotCompleted(
        ILogger logger,
        TextInjectionStatus status,
        string message);

    [LoggerMessage(
        LogLevel.Debug,
        "Paste was skipped while an RSTT window had focus.")]
    private static partial void LogSelfFocusedInjectionSuppressed(ILogger logger);

    [LoggerMessage(
        LogLevel.Warning,
        "The recognition-result queue is full; an intermediate hypothesis was dropped.")]
    private static partial void LogResultQueueFull(ILogger logger);

    [LoggerMessage(
        LogLevel.Error,
        "Recognition result processing failed; captions will continue on later results.")]
    private static partial void LogResultProcessingFailed(
        ILogger logger,
        Exception exception);

    [LoggerMessage(
        LogLevel.Warning,
        "Recognition engine call failed; attempting the one controlled stream reset allowed for this session.")]
    private static partial void LogRecognizerRecoveryAttempt(
        ILogger logger,
        Exception exception);

    [LoggerMessage(
        LogLevel.Information,
        "Recognition engine stream recovered successfully.")]
    private static partial void LogRecognizerRecoverySucceeded(ILogger logger);

    [LoggerMessage(
        LogLevel.Warning,
        "Recognition stall detected: no result for {SecondsWithoutResult:F1}s while speech/audio are active; " +
        "queue={AudioQueue:F1} ms, oldest={OldestAudio:F1} ms, decode P95={DecodeP95:F1} ms, " +
        "CPU={CpuPercent:F1}%, provider={Provider}, model={ModelId}.")]
    private static partial void LogRecognitionStall(
        ILogger logger,
        double secondsWithoutResult,
        double audioQueue,
        double oldestAudio,
        double decodeP95,
        double cpuPercent,
        string provider,
        string modelId);

    [LoggerMessage(
        LogLevel.Information,
        "Session performance: provider={Provider}, model={ModelId}, CPU={CpuPercent:F2}%, " +
        "RTF={RealtimeFactor:F3}, decode P50/P95/max={DecodeP50:F1}/{DecodeP95:F1}/{DecodeMax:F1} ms, " +
        "audio queue={AudioQueue:F1} ms, oldest={OldestAudio:F1} ms, dropped={DroppedAudio} ms, " +
        "UI coalesced={CoalescedUiEvents}.")]
    private static partial void LogSessionPerformance(
        ILogger logger,
        string provider,
        string modelId,
        double cpuPercent,
        double realtimeFactor,
        double decodeP50,
        double decodeP95,
        double decodeMax,
        double audioQueue,
        double oldestAudio,
        long droppedAudio,
        long coalescedUiEvents);

    [LoggerMessage(
        LogLevel.Debug,
        "Transcript commit generation={Generation} commit={CommitId} sourceSequence={SourceSequenceId} utf16={Utf16Length} hash={TextHash}.")]
    private static partial void LogCommitBoundary(
        ILogger logger,
        long generation,
        long commitId,
        long sourceSequenceId,
        int utf16Length,
        string textHash);

    [LoggerMessage(
        LogLevel.Warning,
        "Recognition stop exceeded {TimeoutSeconds:F1}s while attempting to {IncompleteStage}; remaining work was hard-cancelled.")]
    private static partial void LogStopTimedOut(
        ILogger logger,
        string incompleteStage,
        double timeoutSeconds);

    [LoggerMessage(
        LogLevel.Warning,
        "Recognition stop failed while attempting to {Stage}; the session was ended anyway.")]
    private static partial void LogStopFailed(
        ILogger logger,
        string stage,
        Exception exception);

    [LoggerMessage(
        LogLevel.Debug,
        "Dropped stale recognition hypothesis generation={ResultGeneration}; active={ActiveGeneration}; sequence={SequenceId}.")]
    private static partial void LogStaleHypothesisDropped(
        ILogger logger,
        long resultGeneration,
        long activeGeneration,
        long sequenceId);
}
