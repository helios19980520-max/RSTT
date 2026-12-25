using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using RSTT.App.Infrastructure;
using RSTT.App.Services;
using RSTT.Core.Abstractions;
using RSTT.Core.Models;
using RSTT.Core.Settings;
using RSTT.Core.State;
using RSTT.Core.Transcription;
using RSTT.Input;

namespace RSTT.App.ViewModels;

public enum AppPage
{
    Dashboard,
    Models,
    Shortcuts,
    Performance,
    Captions,
    History,
    Settings,
}

/// <summary>
/// The state behind the main window and the caption overlay. This file holds the session,
/// the navigation and the settings; the other parts each cover one page.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly RecognitionCoordinator _coordinator;
    private readonly IAudioCaptureService _audioCapture;
    private readonly IModelManager _modelManager;
    private readonly ISettingsService _settings;
    private readonly IAppPaths _paths;
    private readonly IApplicationStateService _applicationState;
    private readonly CaptionHistory _captionHistory;
    private readonly IPerformanceMonitor _performance;
    private readonly IComputeDeviceService _computeDevices;
    private readonly ILogger<MainViewModel> _logger;
    private readonly DispatcherTimer _telemetryTimer;
    private CancellationTokenSource? _settingsSaveDebounce;
    private string _statusText = "Starting…";
    private string _actionMessage = "Everything runs on this PC.";
    private bool _isActionError;
    private ApplicationState _currentState = ApplicationState.Initializing;
    private long _listeningSince;
    private AppPage _page;
    private bool _isCaptionOverlayEnabled = true;
    private bool _minimizeToTray = true;
    private bool _startMinimized;
    private bool _autoStartListening;
    private bool _captionAlwaysOnTop = true;
    private bool _captionShowStableTextOnly;
    private bool _captionPositionLocked = true;
    private bool _captionShowStatusIndicator = true;
    private bool _isInitializing = true;
    private double _captionFontSize = 28;
    private double _captionOpacity = 0.9;
    private double _captionWidth = 900;
    private double _captionHeight = 210;
    private double? _captionLeft;
    private double? _captionTop;
    private int _captionMaximumLines = 4;
    private double _captionLineSpacing = 1.2;
    private bool _disposed;

    public MainViewModel(
        RecognitionCoordinator coordinator,
        IAudioCaptureService audioCapture,
        IModelManager modelManager,
        ISettingsService settings,
        IAppPaths paths,
        IApplicationStateService applicationState,
        CaptionHistory captionHistory,
        IPerformanceMonitor performance,
        IComputeDeviceService computeDevices,
        ILogger<MainViewModel> logger)
    {
        _coordinator = coordinator;
        _audioCapture = audioCapture;
        _modelManager = modelManager;
        _settings = settings;
        _paths = paths;
        _applicationState = applicationState;
        _captionHistory = captionHistory;
        _performance = performance;
        _computeDevices = computeDevices;
        _logger = logger;
        _telemetryTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(1),
            DispatcherPriority.Background,
            OnTelemetryTick,
            System.Windows.Application.Current.Dispatcher);
        _telemetryTimer.Stop();

        StartStopCommand = new AsyncRelayCommand(ToggleListeningAsync, CanToggleListening, ReportCommandFailure);
        NavigateCommand = new ParameterRelayCommand(page => Page = (AppPage)page!);
        ResetSettingsCommand = new AsyncRelayCommand(ResetSettingsAsync, null, ReportCommandFailure);
        OpenLogsFolderCommand = new RelayCommand(() => OpenFolder(_paths.LogsDirectory));
        OpenLinkCommand = new ParameterRelayCommand(OpenLink, parameter => IsWebLink(parameter, out _));
        InitializeAudio();
        InitializeModels();
        InitializeTranscript();
        InitializeShortcuts();
        InitializePerformance();

        _coordinator.StateChanged += OnStateChanged;
        _coordinator.TranscriptUpdated += OnTranscriptUpdated;
        _coordinator.TextPasted += OnTextPasted;
        _audioCapture.AudioLevelChanged += OnAudioLevelChanged;
        _audioCapture.DevicesChanged += OnAudioDevicesChanged;
        _modelManager.ModelChanged += OnModelChanged;
    }

    public AsyncRelayCommand StartStopCommand { get; }

    public ParameterRelayCommand NavigateCommand { get; }

    public AsyncRelayCommand ResetSettingsCommand { get; }

    public RelayCommand OpenLogsFolderCommand { get; }

    public ParameterRelayCommand OpenLinkCommand { get; }

    public static string VersionText { get; } =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? string.Empty;

    /// <summary>The page shown in the main window.</summary>
    public AppPage Page
    {
        get => _page;
        set => SetProperty(ref _page, value);
    }

    public ApplicationState CurrentState
    {
        get => _currentState;
        private set
        {
            if (SetProperty(ref _currentState, value))
            {
                if (IsListening)
                {
                    _listeningSince = Stopwatch.GetTimestamp();
                }

                RaiseSessionProperties();
            }
        }
    }

    public bool IsListening => CurrentState == ApplicationState.Listening;

    public string StatusLabel => CurrentPresentation.Label;

    public string LiveHeadline => CurrentPresentation.Headline;

    public string LiveDescription => CurrentPresentation.Description;

    public string StartStopText => CurrentPresentation.ButtonLabel;

    public string StartStopGlyph => CurrentPresentation.ButtonGlyph;

    /// <summary>How long RSTT has been listening, or empty.</summary>
    public string SessionTimeText => IsListening
        ? Stopwatch.GetElapsedTime(_listeningSince).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
        : string.Empty;

    /// <summary>What happened last, shown at the bottom of the window.</summary>
    public string ActionMessage
    {
        get => _actionMessage;
        private set
        {
            SetProperty(ref _actionMessage, value);
            IsActionError = false;
        }
    }

    public bool IsActionError
    {
        get => _isActionError;
        private set => SetProperty(ref _isActionError, value);
    }

    public bool IsCaptionOverlayEnabled
    {
        get => _isCaptionOverlayEnabled;
        set
        {
            if (SetProperty(ref _isCaptionOverlayEnabled, value))
            {
                _settings.Current.CaptionOverlayEnabled = value;
                PersistSettings();
            }
        }
    }

    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        set
        {
            if (SetProperty(ref _minimizeToTray, value))
            {
                _settings.Current.MinimizeToTray = value;
                PersistSettings();
            }
        }
    }

    public bool StartMinimized
    {
        get => _startMinimized;
        set
        {
            if (SetProperty(ref _startMinimized, value))
            {
                _settings.Current.StartMinimized = value;
                PersistSettings();
            }
        }
    }

    public bool AutoStartListening
    {
        get => _autoStartListening;
        set
        {
            if (SetProperty(ref _autoStartListening, value))
            {
                _settings.Current.AutoStartListening = value;
                PersistSettings();
            }
        }
    }

    public double CaptionFontSize
    {
        get => _captionFontSize;
        set
        {
            if (SetProperty(ref _captionFontSize, Math.Clamp(value, 18, 48)))
            {
                _settings.Current.CaptionFontSize = _captionFontSize;
                OnPropertyChanged(nameof(CaptionLineHeight));
                PersistSettings();
            }
        }
    }

    public double CaptionOpacity
    {
        get => _captionOpacity;
        set
        {
            if (SetProperty(ref _captionOpacity, Math.Clamp(value, 0.45, 1)))
            {
                _settings.Current.CaptionOpacity = _captionOpacity;
                PersistSettings();
            }
        }
    }

    public double CaptionWidth
    {
        get => _captionWidth;
        set
        {
            if (SetProperty(ref _captionWidth, Math.Clamp(value, 520, 1_400)))
            {
                _settings.Current.CaptionWidth = _captionWidth;
                PersistSettings();
            }
        }
    }

    public double CaptionHeight
    {
        get => _captionHeight;
        set
        {
            if (SetProperty(ref _captionHeight, Math.Clamp(value, 120, 720)))
            {
                _settings.Current.CaptionHeight = _captionHeight;
                PersistSettings();
            }
        }
    }

    public double? CaptionLeft
    {
        get => _captionLeft;
        private set
        {
            if (SetProperty(ref _captionLeft, value))
            {
                _settings.Current.CaptionLeft = value;
                PersistSettings();
            }
        }
    }

    public double? CaptionTop
    {
        get => _captionTop;
        private set
        {
            if (SetProperty(ref _captionTop, value))
            {
                _settings.Current.CaptionTop = value;
                PersistSettings();
            }
        }
    }

    public bool CaptionAlwaysOnTop
    {
        get => _captionAlwaysOnTop;
        set
        {
            if (SetProperty(ref _captionAlwaysOnTop, value))
            {
                _settings.Current.CaptionAlwaysOnTop = value;
                PersistSettings();
            }
        }
    }

    public bool CaptionPositionLocked
    {
        get => _captionPositionLocked;
        set
        {
            if (SetProperty(ref _captionPositionLocked, value))
            {
                _settings.Current.CaptionPositionLocked = value;
                PersistSettings();
            }
        }
    }

    public int CaptionMaximumLines
    {
        get => _captionMaximumLines;
        set
        {
            if (SetProperty(ref _captionMaximumLines, Math.Clamp(value, 2, 8)))
            {
                _settings.Current.CaptionMaximumLines = _captionMaximumLines;
                RefreshCaptionCollection();
                PersistSettings();
            }
        }
    }

    public double CaptionLineSpacing
    {
        get => _captionLineSpacing;
        set
        {
            if (SetProperty(ref _captionLineSpacing, Math.Clamp(value, 1, 1.8)))
            {
                _settings.Current.CaptionLineSpacing = _captionLineSpacing;
                OnPropertyChanged(nameof(CaptionLineHeight));
                PersistSettings();
            }
        }
    }

    public double CaptionLineHeight => CaptionFontSize * CaptionLineSpacing;

    public bool CaptionShowStatusIndicator
    {
        get => _captionShowStatusIndicator;
        set
        {
            if (SetProperty(ref _captionShowStatusIndicator, value))
            {
                _settings.Current.CaptionShowStatusIndicator = value;
                PersistSettings();
            }
        }
    }

    public bool CaptionShowStableTextOnly
    {
        get => _captionShowStableTextOnly;
        set
        {
            if (SetProperty(ref _captionShowStableTextOnly, value))
            {
                _settings.Current.CaptionShowStableTextOnly = value;
                RaiseCaptionText();
                PersistSettings();
            }
        }
    }

    public void UpdateCaptionBounds(double left, double top, double width, double height)
    {
        CaptionLeft = left;
        CaptionTop = top;
        CaptionWidth = width;
        CaptionHeight = height;
    }

    public async Task InitializeAsync()
    {
        await _settings.LoadAsync().ConfigureAwait(true);
        ApplySettings(_settings.Current);
        RefreshModels();
        await RefreshAudioDevicesAsync().ConfigureAwait(true);
        await RefreshComputeStatusAsync().ConfigureAwait(true);
        _isInitializing = false;
        _telemetryTimer.Start();

        await _coordinator.InitializeAsync().ConfigureAwait(true);
        if (ActiveModel is null)
        {
            ActionMessage = "Install a speech model to get started.";
        }
        else if (_settings.Current.AutoStartListening && _applicationState.Current.State == ApplicationState.Ready)
        {
            await _coordinator.StartAsync().ConfigureAwait(true);
        }
    }

    public void ToggleCaptionOverlay() => IsCaptionOverlayEnabled = !IsCaptionOverlayEnabled;

    public async Task FlushSettingsAsync()
    {
        _settingsSaveDebounce?.Cancel();
        if (!_isInitializing)
        {
            await _settings.SaveAsync().ConfigureAwait(false);
        }
    }

    private async Task ToggleListeningAsync()
    {
        if (_coordinator.IsListening)
        {
            await _coordinator.StopAsync().ConfigureAwait(true);
            ActionMessage = "Stopped listening.";
        }
        else
        {
            await _coordinator.StartAsync().ConfigureAwait(true);
        }

        RaiseSessionProperties();
    }

    private bool CanToggleListening() =>
        _applicationState.Current.State.CanToggleListening();

    private async Task CopyAsync(string text, string copiedMessage)
    {
        if (await ClipboardText.TryCopyAsync(text).ConfigureAwait(true))
        {
            ActionMessage = copiedMessage;
        }
        else
        {
            ReportProblem("Nothing was copied: another program is using the clipboard. Try again.");
        }
    }

    private async Task ResetSettingsAsync()
    {
        if (!ConfirmationWindow.Ask(
                "Restore the default settings?",
                "This resets your shortcuts, captions, audio source and recognition choices. Your speech models stay installed.",
                "Restore defaults",
                isDestructive: true))
        {
            return;
        }

        var defaults = new AppSettings { HasCompletedOnboarding = _settings.Current.HasCompletedOnboarding };
        _isInitializing = true;
        CopySettings(defaults, _settings.Current);
        ApplySettings(_settings.Current);
        _isInitializing = false;
        await _settings.SaveAsync().ConfigureAwait(true);
        _audioCapture.SelectDevice(null);
        await LoadAudioDevicesAsync().ConfigureAwait(true);
        RefreshModels();
        ScheduleRecognitionReload();
    }

    private void ApplySettings(AppSettings settings)
    {
        _isCaptionOverlayEnabled = settings.CaptionOverlayEnabled;
        _minimizeToTray = settings.MinimizeToTray;
        _startMinimized = settings.StartMinimized;
        _autoStartListening = settings.AutoStartListening;
        _captionFontSize = Math.Clamp(settings.CaptionFontSize, 18, 48);
        _captionOpacity = Math.Clamp(settings.CaptionOpacity, 0.45, 1);
        _captionWidth = Math.Clamp(settings.CaptionWidth, 520, 1_400);
        _captionHeight = Math.Clamp(settings.CaptionHeight, 120, 720);
        _captionLeft = settings.CaptionLeft;
        _captionTop = settings.CaptionTop;
        _captionAlwaysOnTop = settings.CaptionAlwaysOnTop;
        _captionPositionLocked = settings.CaptionPositionLocked;
        _captionMaximumLines = Math.Clamp(settings.CaptionMaximumLines, 2, 8);
        _captionLineSpacing = Math.Clamp(settings.CaptionLineSpacing, 1, 1.8);
        _captionShowStatusIndicator = settings.CaptionShowStatusIndicator;
        _captionShowStableTextOnly = settings.CaptionShowStableTextOnly;
        _computeBackend = settings.DefaultBackend;
        _recognitionMode = settings.RecognitionMode;
        OnPropertyChanged(string.Empty);
    }

    private static void CopySettings(AppSettings source, AppSettings destination)
    {
        destination.AudioDeviceId = source.AudioDeviceId;
        destination.AudioDeviceName = source.AudioDeviceName;
        destination.SpeechEngine = source.SpeechEngine;
        destination.SpeechModel = source.SpeechModel;
        destination.Language = source.Language;
        destination.ComputeBackend = source.ComputeBackend;
        destination.DefaultModelId = source.DefaultModelId;
        destination.DefaultProfileId = source.DefaultProfileId;
        destination.DefaultLanguage = source.DefaultLanguage;
        destination.DefaultBackend = source.DefaultBackend;
        destination.RecognitionMode = source.RecognitionMode;
        destination.CpuThreadLimit = source.CpuThreadLimit;
        destination.TextInjectionEnabled = source.TextInjectionEnabled;
        destination.TextInjectionDeliveryMode = source.TextInjectionDeliveryMode;
        destination.CaptionOverlayEnabled = source.CaptionOverlayEnabled;
        destination.StartMinimized = source.StartMinimized;
        destination.MinimizeToTray = source.MinimizeToTray;
        destination.AutoStartListening = source.AutoStartListening;
        destination.CaptionFontSize = source.CaptionFontSize;
        destination.CaptionOpacity = source.CaptionOpacity;
        destination.CaptionWidth = source.CaptionWidth;
        destination.CaptionHeight = source.CaptionHeight;
        destination.CaptionLeft = source.CaptionLeft;
        destination.CaptionTop = source.CaptionTop;
        destination.CaptionAlwaysOnTop = source.CaptionAlwaysOnTop;
        destination.CaptionPositionLocked = source.CaptionPositionLocked;
        destination.CaptionMaximumLines = source.CaptionMaximumLines;
        destination.CaptionLineSpacing = source.CaptionLineSpacing;
        destination.CaptionShowStatusIndicator = source.CaptionShowStatusIndicator;
        destination.CaptionShowStableTextOnly = source.CaptionShowStableTextOnly;
        destination.ToggleListeningHotkey = source.ToggleListeningHotkey;
        destination.PasteRecognizedSentencesHotkey = source.PasteRecognizedSentencesHotkey;
        destination.ToggleCaptionsHotkey = source.ToggleCaptionsHotkey;
    }

    private void OnStateChanged(object? sender, ApplicationStateSnapshot state) =>
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            _statusText = state.StatusMessage;
            CurrentState = state.State;
            if (state.State == ApplicationState.Listening)
            {
                ReportCapturedDevice();
            }
            else
            {
                _capturedDevice = null;
                OnPropertyChanged(nameof(AudioSourceText));
            }

            if (state.Error is not null)
            {
                ReportProblem(state.Error.Message);
            }

            RefreshPendingPaste();
            RaiseSessionProperties();
        });

    private void RaiseSessionProperties()
    {
        OnPropertyChanged(nameof(IsListening));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(LiveHeadline));
        OnPropertyChanged(nameof(LiveDescription));
        OnPropertyChanged(nameof(StartStopText));
        OnPropertyChanged(nameof(StartStopGlyph));
        OnPropertyChanged(nameof(SessionTimeText));
        OnPropertyChanged(nameof(ActiveRuntimeLabel));
        OnPropertyChanged(nameof(RuntimeBadge));
        OnPropertyChanged(nameof(EngineSummary));
        StartStopCommand.RaiseCanExecuteChanged();
        TestAudioCommand.RaiseCanExecuteChanged();
    }

    private void PersistSettings()
    {
        if (_isInitializing || _disposed)
        {
            return;
        }

        _settingsSaveDebounce?.Cancel();
        _settingsSaveDebounce?.Dispose();
        _settingsSaveDebounce = new CancellationTokenSource();
        _ = PersistSettingsAsync(_settingsSaveDebounce.Token);
    }

    private void OnTelemetryTick(object? sender, EventArgs eventArgs)
    {
        OnPropertyChanged(nameof(SessionTimeText));
        try
        {
            var provider = PerformanceSnapshot?.Provider;
            PerformanceSnapshot = _performance.GetSnapshot();
            if (provider != PerformanceSnapshot?.Provider)
            {
                _ = RefreshComputeStatusAsync();
            }
        }
        catch (ObjectDisposedException)
        {
            _telemetryTimer.Stop();
        }
    }

    private StatePresentation CurrentPresentation =>
        CurrentState switch
        {
            ApplicationState.Listening => new(
                "Listening",
                "Listening…",
                "Play a video, a call or anything else with speech. The text appears here.",
                "Stop",
                "\uE71A"),
            ApplicationState.Ready => new(
                "Ready",
                "Ready to listen",
                "Press Start listening, then play a video, a call or anything else with speech.",
                "Start listening",
                "\uE768"),
            ApplicationState.ModelLoading => new(
                "Loading model",
                "Loading the speech model",
                "This usually takes a few seconds.",
                "Start listening",
                "\uE768"),
            ApplicationState.ModelDownloading => new(
                "Downloading",
                "Downloading a speech model",
                "You can follow the download on the Models page.",
                "Start listening",
                "\uE768"),
            ApplicationState.ModelMissing => new(
                "Setup needed",
                "Your text will appear here",
                "Install a speech model, then press Start listening.",
                "Start listening",
                "\uE768"),
            ApplicationState.Stopping => new(
                "Stopping",
                "Finishing the last words",
                "This takes a moment.",
                "Stopping…",
                "\uE71A"),
            ApplicationState.Error => new(
                "Needs attention",
                "Something went wrong",
                _statusText,
                "Try again",
                "\uE72C"),
            _ => new(
                "Starting",
                "Starting RSTT",
                "Checking your audio, speech model and graphics card.",
                "Start listening",
                "\uE768"),
        };

    private static string FormatDuration(TimeSpan duration) =>
        duration.TotalHours >= 1
            ? $"{duration.TotalHours:N1} h"
            : duration.TotalMinutes >= 1
                ? $"{duration.TotalMinutes:N0} min"
                : $"{Math.Max(1, duration.TotalSeconds):N0} s";

    private sealed record StatePresentation(
        string Label,
        string Headline,
        string Description,
        string ButtonLabel,
        string ButtonGlyph);

    private async Task PersistSettingsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            await _settings.SaveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            LogSettingsSaveFailed(_logger, exception);
        }
    }

    private void ReportCommandFailure(Exception exception)
    {
        LogCommandFailed(_logger, exception);
        ReportProblem(exception.Message);
    }

    private void ReportProblem(string message)
    {
        ActionMessage = message;
        IsActionError = true;
    }

    private static void OpenFolder(string path)
    {
        System.IO.Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private static bool IsWebLink(object? parameter, out Uri? uri) =>
        Uri.TryCreate(parameter as string, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static void OpenLink(object? parameter)
    {
        if (IsWebLink(parameter, out var uri))
        {
            Process.Start(new ProcessStartInfo(uri!.AbsoluteUri) { UseShellExecute = true });
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _telemetryTimer.Stop();
        _settingsSaveDebounce?.Cancel();
        _settingsSaveDebounce?.Dispose();
        _modelDownloadCancellation?.Cancel();
        _modelDownloadCancellation?.Dispose();
        _coordinator.StateChanged -= OnStateChanged;
        _coordinator.TranscriptUpdated -= OnTranscriptUpdated;
        _coordinator.TextPasted -= OnTextPasted;
        _audioCapture.AudioLevelChanged -= OnAudioLevelChanged;
        _audioCapture.DevicesChanged -= OnAudioDevicesChanged;
        _modelManager.ModelChanged -= OnModelChanged;
        GC.SuppressFinalize(this);
    }

    [LoggerMessage(LogLevel.Warning, "Output device enumeration failed.")]
    private static partial void LogAudioDeviceEnumerationFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        LogLevel.Information,
        "Diagnostics completed: runtime={Runtime}, provider={Provider}, self-test ready={SelfTestReady}, transcript excluded={TranscriptExcluded}.")]
    private static partial void LogDiagnosticsCompleted(
        ILogger logger,
        string runtime,
        string provider,
        bool selfTestReady,
        bool transcriptExcluded);

    [LoggerMessage(LogLevel.Warning, "Settings could not be saved.")]
    private static partial void LogSettingsSaveFailed(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Error, "A UI command failed.")]
    private static partial void LogCommandFailed(ILogger logger, Exception exception);
}
