using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using NAudio.Wave;
using RSTT.App.Infrastructure;
using RSTT.Core.Models;
using RSTT.Core.State;

namespace RSTT.App.ViewModels;

/// <summary>How speech is recognized, how fast that is, and the self-test.</summary>
public sealed partial class MainViewModel
{
    private static readonly Choice<string>[] KnownLanguages =
    [
        new("auto", "Detect automatically"), new("ar", "Arabic"), new("yue", "Cantonese"), new("zh", "Chinese"),
        new("nl", "Dutch"), new("en", "English"), new("fr", "French"), new("de", "German"), new("hi", "Hindi"),
        new("it", "Italian"), new("ja", "Japanese"), new("ko", "Korean"), new("pl", "Polish"), new("pt", "Portuguese"),
        new("ru", "Russian"), new("es", "Spanish"), new("th", "Thai"), new("tr", "Turkish"), new("uk", "Ukrainian"),
        new("vi", "Vietnamese"),
    ];

    private string _computeStatus = "Checking what this PC can use…";
    private string _diagnosticsText = string.Empty;
    private PerformanceSnapshot? _performanceSnapshot;
    private ComputeBackend _computeBackend = ComputeBackend.Auto;
    private RecognitionMode _recognitionMode = RecognitionMode.Balanced;
    private bool _isRunningDiagnostics;

    public ObservableCollection<ComputeDiagnosticItem> ComputeDiagnostics { get; } = [];

    public AsyncRelayCommand RunDiagnosticsCommand { get; private set; } = null!;

    public AsyncRelayCommand CopyDiagnosticsCommand { get; private set; } = null!;

    public IReadOnlyList<Choice<ComputeBackend>> ComputeBackends { get; } =
    [
        new(ComputeBackend.Auto, "Auto"),
        new(ComputeBackend.Cpu, "CPU"),
        new(ComputeBackend.Cuda, "CUDA"),
    ];

    public IReadOnlyList<Choice<RecognitionMode>> RecognitionModes { get; } =
    [
        new(RecognitionMode.LowPower, "Low power"),
        new(RecognitionMode.Balanced, "Balanced"),
        new(RecognitionMode.LowLatency, "Fastest text"),
        new(RecognitionMode.Accuracy, "Best accuracy"),
    ];

    /// <summary>Includes a language that was set by editing the settings file.</summary>
    public IReadOnlyList<Choice<string>> RecognitionLanguages =>
        KnownLanguages.Any(language => language.Value == DefaultLanguage)
            ? KnownLanguages
            : [.. KnownLanguages, new(DefaultLanguage, DefaultLanguage)];

    public ComputeBackend ComputeBackend
    {
        get => _computeBackend;
        set
        {
            if (SetProperty(ref _computeBackend, value))
            {
                _settings.Current.ComputeBackend = value;
                _settings.Current.DefaultBackend = value;
                ScheduleRecognitionReload();
                PersistSettings();
                _ = RefreshComputeStatusAsync();
            }
        }
    }

    public RecognitionMode RecognitionMode
    {
        get => _recognitionMode;
        set
        {
            if (SetProperty(ref _recognitionMode, value))
            {
                _settings.Current.RecognitionMode = value;
                ScheduleRecognitionReload();
                PersistSettings();
            }
        }
    }

    public string DefaultLanguage
    {
        get => _settings.Current.DefaultLanguage;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value)
                ? "auto"
                : value.Trim().ToLowerInvariant();
            if (string.Equals(
                    _settings.Current.DefaultLanguage,
                    normalized,
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _settings.Current.DefaultLanguage = normalized;
            _settings.Current.Language = normalized;
            OnPropertyChanged();
            ScheduleRecognitionReload();
            PersistSettings();
        }
    }

    public string ComputeStatus
    {
        get => _computeStatus;
        private set => SetProperty(ref _computeStatus, value);
    }

    public string DiagnosticsText
    {
        get => _diagnosticsText;
        private set
        {
            if (SetProperty(ref _diagnosticsText, value))
            {
                CopyDiagnosticsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsRunningDiagnostics
    {
        get => _isRunningDiagnostics;
        private set
        {
            if (SetProperty(ref _isRunningDiagnostics, value))
            {
                OnPropertyChanged(nameof(RunDiagnosticsText));
                RunDiagnosticsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string RunDiagnosticsText => IsRunningDiagnostics ? "Testing…" : "Run self-test";

    public PerformanceSnapshot? PerformanceSnapshot
    {
        get => _performanceSnapshot;
        private set
        {
            if (SetProperty(ref _performanceSnapshot, value))
            {
                OnPropertyChanged(nameof(ActiveRuntimeLabel));
                OnPropertyChanged(nameof(RuntimeBadge));
                OnPropertyChanged(nameof(SpeedText));
                OnPropertyChanged(nameof(EngineSummary));
                OnPropertyChanged(nameof(CpuText));
                OnPropertyChanged(nameof(MemoryText));
                OnPropertyChanged(nameof(AudioWaitingText));
                OnPropertyChanged(nameof(DecodeTimeText));
                OnPropertyChanged(nameof(DecodeTimeDetail));
                OnPropertyChanged(nameof(MissedAudioText));
            }
        }
    }

    private bool RunsOnCuda => PerformanceSnapshot?.Provider?.StartsWith("cuda", StringComparison.Ordinal) == true;

    /// <summary>What recognizes the speech, in a word.</summary>
    public string RuntimeBadge => PerformanceSnapshot?.Provider switch
    {
        _ when CurrentState is not (ApplicationState.Ready or ApplicationState.Listening or ApplicationState.Stopping) => string.Empty,
        _ when RunsOnCuda => "CUDA",
        "cpu" => "CPU",
        _ => string.Empty,
    };

    public string ActiveRuntimeLabel => CurrentState switch
    {
        ApplicationState.Initializing or ApplicationState.ModelLoading => "Checking the processor…",
        ApplicationState.ModelMissing or ApplicationState.ModelDownloading => "No model loaded",
        _ when RunsOnCuda => "NVIDIA GPU (CUDA)",
        _ => PerformanceSnapshot?.Provider switch
        {
            "cpu" => "CPU",
            { Length: > 0 } provider => provider,
            _ => "Not started",
        },
    };

    /// <summary>How many seconds of speech are recognized in one second.</summary>
    public string SpeedText => PerformanceSnapshot is { RealtimeFactor: > 0 } snapshot
        ? Invariant($"{1 / snapshot.RealtimeFactor:0.#}×")
        : "–";

    public string EngineSummary => (RuntimeBadge, SpeedText) switch
    {
        ("", _) => ActiveRuntimeLabel,
        (var runtime, "–") => $"Runs on {runtime}",
        var (runtime, speed) => $"{speed} real time on {runtime}",
    };

    public string CpuText => PerformanceSnapshot is { } snapshot ? Invariant($"{snapshot.ProcessCpuPercent:0.#}%") : "–";

    public string MemoryText => PerformanceSnapshot is { } snapshot ? ByteSize.Format(snapshot.WorkingSetBytes) : "–";

    public string AudioWaitingText => PerformanceSnapshot is { } snapshot
        ? Invariant($"{snapshot.AudioQueueDurationMs:0} ms")
        : "–";

    public string DecodeTimeText => PerformanceSnapshot is { DecodeP50Ms: > 0 } snapshot
        ? Invariant($"{snapshot.DecodeP50Ms:0} ms")
        : "–";

    public string DecodeTimeDetail => PerformanceSnapshot is { DecodeP95Ms: > 0 } snapshot
        ? Invariant($"95% within {snapshot.DecodeP95Ms:0} ms")
        : "While listening";

    /// <summary>Tells the user when this PC cannot keep up, otherwise empty.</summary>
    public string MissedAudioText => PerformanceSnapshot is { DroppedAudioMilliseconds: > 0 } snapshot
        ? Invariant($"This PC could not keep up and missed {snapshot.DroppedAudioMilliseconds / 1000d:0.#} s of audio. A smaller model or CUDA helps.")
        : string.Empty;

    private void InitializePerformance()
    {
        RunDiagnosticsCommand = new AsyncRelayCommand(
            RunDiagnosticsAsync, () => !IsRunningDiagnostics, ReportCommandFailure);
        CopyDiagnosticsCommand = new AsyncRelayCommand(
            CopyDiagnosticsAsync, () => DiagnosticsText.Length > 0, ReportCommandFailure);
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    private bool _reloadRunning;
    private int _reloadVersion;
    private void ScheduleRecognitionReload()
    {
        if (_isInitializing || _disposed) return;
        _reloadVersion++;
        if (!_reloadRunning) _ = ReloadRecognitionSettingsAsync();
    }

    private async Task ReloadRecognitionSettingsAsync()
    {
        _reloadRunning = true;
        var resume = IsListening;
        try
        {
            int version;
            do
            {
                version = _reloadVersion;
                ActionMessage = "Applying the new recognition settings…";
                await _coordinator.ReloadModelAsync().ConfigureAwait(true);
            } while (version != _reloadVersion);
            if (resume) await _coordinator.StartAsync().ConfigureAwait(true);
            PerformanceSnapshot = _performance.GetSnapshot();
            await RefreshComputeStatusAsync().ConfigureAwait(true);
            ActionMessage = "The new recognition settings are in use.";
        }
        catch (Exception exception) { ReportCommandFailure(exception); }
        finally { _reloadRunning = false; }
    }

    private async Task RefreshComputeStatusAsync()
    {
        try
        {
            var report = await _computeDevices.GetDiagnosticsAsync(
                ComputeBackend, ActiveModel?.Information.Descriptor).ConfigureAwait(true);
            var runtimeFailure = report.Layers.FirstOrDefault(layer =>
                layer.Layer == ComputeReadinessLayer.ProviderLoad && layer.State == ComputeLayerState.Failed);
            ComputeStatus = runtimeFailure?.Status ?? report.ActiveBackendLabel;
        }
        catch (Exception exception)
        {
            ComputeStatus = $"The graphics card check failed, so RSTT uses the CPU. {exception.Message}";
        }
    }

    private async Task RunDiagnosticsAsync()
    {
        IsRunningDiagnostics = true;
        try
        {
            var model = ActiveModel?.Information;
            var devices = await _audioCapture.GetOutputDevicesAsync().ConfigureAwait(true);
            var modelValid = _modelManager.TryValidateModel(out var validatedModel);
            var selfTest = await RunSpeechSelfTestAsync(
                    model?.Descriptor,
                    modelValid)
                .ConfigureAwait(true);
            // Fetch the report after the isolated decode so provider, recognizer,
            // warmup, fallback, and active-inference evidence is visible immediately.
            var compute = await _computeDevices
                .GetDiagnosticsAsync(
                    ComputeBackend,
                    model?.Descriptor)
                .ConfigureAwait(true);
            var performance = _performance.GetSnapshot();
            var builder = new StringBuilder();
            ComputeDiagnostics.Clear();
            foreach (var layer in compute.Layers)
            {
                ComputeDiagnostics.Add(ComputeDiagnosticItem.FromLayer(layer));
            }
            void AppendInvariant(FormattableString line) =>
                builder.AppendLine(line.ToString(CultureInfo.InvariantCulture));
            builder.AppendLine("RSTT Diagnostics");
            AppendInvariant($"Generated: {DateTimeOffset.Now:O}");
            builder.AppendLine();
            builder.AppendLine("[System]");
            AppendInvariant($"App: {Assembly.GetExecutingAssembly().GetName().Version}");
            AppendInvariant($"OS: {Environment.OSVersion.VersionString}");
            AppendInvariant($"Runtime: {Environment.Version}");
            AppendInvariant($"Process: {(Environment.Is64BitProcess ? "x64" : "x86")}");
            AppendInvariant($"Logical processors: {Environment.ProcessorCount}");
            builder.AppendLine();
            builder.AppendLine("[Graphics and CUDA]");
            foreach (var layer in compute.Layers)
            {
                AppendInvariant(
                    $"{layer.Layer}: {(layer.IsReady ? "Ready" : "Unavailable")} - {layer.Status}");
            }

            AppendInvariant($"Selected backend: {compute.SelectedBackend}");
            AppendInvariant($"Active label: {ActiveRuntimeLabel}");
            builder.AppendLine();
            builder.AppendLine("[ASR]");
            AppendInvariant($"Model: {model?.DisplayName ?? "None"}");
            AppendInvariant($"Model ID: {model?.Id ?? "None"}");
            AppendInvariant($"Revision: {model?.Descriptor?.Revision ?? "Unknown"}");
            AppendInvariant($"Mode: {model?.Descriptor?.StreamingMode.ToString() ?? "Unknown"}");
            AppendInvariant($"Language: {DefaultLanguage}");
            AppendInvariant($"Installation valid: {modelValid}");
            AppendInvariant($"Validation status: {validatedModel.StatusMessage ?? "None"}");
            AppendInvariant($"Self-test: {selfTest}");
            builder.AppendLine();
            builder.AppendLine("[Audio]");
            AppendInvariant($"Selected: {SelectedAudioDeviceName}");
            AppendInvariant($"Detected output devices: {devices.Count}");
            AppendInvariant($"Capture active: {_audioCapture.IsCapturing}");
            builder.AppendLine();
            builder.AppendLine("[Performance]");
            AppendInvariant($"Provider: {performance.Provider}");
            AppendInvariant($"CPU: {performance.ProcessCpuPercent:N2}%");
            AppendInvariant($"RTF: {performance.RealtimeFactor:N3}");
            AppendInvariant($"Decode P50/P95/max: {performance.DecodeP50Ms:N1}/{performance.DecodeP95Ms:N1}/{performance.DecodeMaxMs:N1} ms");
            AppendInvariant($"Audio queue: {performance.AudioQueueDurationMs:N1} ms");
            AppendInvariant($"Paste rate: {performance.InjectionHz:N2}/s");
            AppendInvariant($"Average paste length: {performance.AverageInjectionUtf16Length:N1} UTF-16 units");
            AppendInvariant($"SendInput calls: {performance.SendInputCallsPerSecond:N2}/s");
            AppendInvariant($"Paste failures: {performance.InjectionFailures}");
            AppendInvariant($"Working set: {performance.WorkingSetBytes / 1024d / 1024d:N1} MiB");
            builder.AppendLine();
            builder.AppendLine("Transcript content: excluded");
            DiagnosticsText = builder.ToString();
            LogDiagnosticsCompleted(
                _logger,
                ActiveRuntimeLabel,
                performance.Provider,
                selfTest.StartsWith("Ready.", StringComparison.Ordinal),
                transcriptExcluded: true);
            ActionMessage = "The self-test is finished. The report contains no recognized text.";
        }
        finally
        {
            IsRunningDiagnostics = false;
        }
    }

    private async Task<string> RunSpeechSelfTestAsync(
        ModelDescriptor? descriptor,
        bool modelValid)
    {
        if (IsListening)
        {
            return "Not tested while a live session is active.";
        }

        if (!modelValid || descriptor is null)
        {
            return "Not tested because the selected model installation is not valid.";
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var samples = ReadSelfTestAudio();
            var finalResults = await _coordinator
                .RunSpeechSelfTestAsync(samples, timeout.Token)
                .ConfigureAwait(true);
            return finalResults > 0
                ? $"Ready. Isolated worker handshake, model load, warmup, and licensed-audio decode completed; {finalResults} final result(s)."
                : "Failed: the worker completed without a final transcription result.";
        }
        catch (OperationCanceledException)
        {
            return "Failed: the isolated self-test exceeded two minutes.";
        }
        catch (Exception exception)
        {
            return $"Failed: {exception.Message}";
        }
    }

    private static float[] ReadSelfTestAudio()
    {
        var path = Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            "Audio",
            "jfk.wav");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                "The licensed diagnostics audio asset is missing.",
                path);
        }

        using var reader = new WaveFileReader(path);
        if (reader.WaveFormat.SampleRate != AudioChunk.SampleRate ||
            reader.WaveFormat.Channels != 1)
        {
            throw new InvalidDataException(
                $"Diagnostics audio must be 16 kHz mono; detected {reader.WaveFormat}.");
        }

        var provider = reader.ToSampleProvider();
        var samples = new List<float>(
            checked((int)(reader.Length / Math.Max(1, reader.BlockAlign))));
        var buffer = new float[AudioChunk.SampleRate];
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            samples.AddRange(buffer.AsSpan(0, read).ToArray());
        }

        return samples.ToArray();
    }

    private Task CopyDiagnosticsAsync() =>
        CopyAsync(DiagnosticsText, "The report was copied. It contains no recognized text.");
}
