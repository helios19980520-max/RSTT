using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RSTT.App.Services;
using RSTT.App.ViewModels;
using RSTT.Audio;
using RSTT.Core.Abstractions;
using RSTT.Core.State;
using RSTT.Core.Transcription;
using RSTT.Infrastructure;
using RSTT.Input;
using RSTT.Speech;

namespace RSTT.App;

public partial class App : System.Windows.Application
{
    private static readonly TimeSpan SaveSettingsLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ExitStepLimit = TimeSpan.FromSeconds(5);
    private readonly UnexpectedErrorPolicy _errorPolicy = new();
    private ServiceProvider? _serviceProvider;
    private SingleInstanceCoordinator? _singleInstance;
    private bool _unexpectedErrorShown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _singleInstance = SingleInstanceCoordinator.Acquire();
        if (!_singleInstance.IsPrimary)
        {
            Shutdown();
            return;
        }

        _serviceProvider = ConfigureServices();
        HandleUnexpectedErrors(_serviceProvider.GetRequiredService<ILogger<App>>());
        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;
        mainWindow.Show();
        _singleInstance.Listen(() =>
            Dispatcher.BeginInvoke(() => ActivateMainWindow(mainWindow)));
        _ = InitializeAsync(_serviceProvider.GetRequiredService<MainViewModel>(), mainWindow);
    }

    // Deliberately not async: the process ends when this method returns.
    protected override void OnExit(ExitEventArgs e)
    {
        if (_serviceProvider is { } services)
        {
            var logger = services.GetRequiredService<ILogger<App>>();
            ShutdownSequence.Run(
                () => services.GetRequiredService<MainViewModel>().FlushSettingsAsync(),
                SaveSettingsLimit,
                exception => LogExitStepFailed(logger, "save settings", exception));

            // Settings are on disk, so RSTT may be launched again while the audio and
            // speech processes below are still being released.
            _singleInstance?.Dispose();
            ShutdownSequence.Run(
                () => services.GetRequiredService<RecognitionCoordinator>().StopAsync(),
                ExitStepLimit,
                exception => LogExitStepFailed(logger, "stop listening", exception));
            ShutdownSequence.Run(
                () => services.DisposeAsync().AsTask(),
                ExitStepLimit,
                exception => LogExitStepFailed(logger, "release services", exception));
        }

        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private void HandleUnexpectedErrors(ILogger logger)
    {
        DispatcherUnhandledException += (_, eventArgs) =>
        {
            TryLog(() => LogUnexpectedError(logger, eventArgs.Exception));
            if (!_errorPolicy.ShouldContinue(eventArgs.Exception, DateTimeOffset.UtcNow))
            {
                return;
            }

            eventArgs.Handled = true;
            if (_unexpectedErrorShown)
            {
                return;
            }

            _unexpectedErrorShown = true;
            var message = eventArgs.Exception.Message;
            Dispatcher.BeginInvoke(() => System.Windows.MessageBox.Show(
                $"Something in RSTT failed unexpectedly, but it is still running.\n\n{message}\n\n" +
                "See the local log folder for details. Restart RSTT if anything looks wrong.",
                "RSTT",
                MessageBoxButton.OK,
                MessageBoxImage.Warning));
        };
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            TryLog(() => LogFatalError(logger, eventArgs.ExceptionObject as Exception));
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            TryLog(() => LogBackgroundError(logger, eventArgs.Exception));
            eventArgs.SetObserved();
        };
    }

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
            // An unwritable log file must not turn a handled error into a crash.
        }
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths, AppPaths>();
        services.AddSingleton<ILoggerProvider, LocalFileLoggerProvider>();
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddDebug();
        });
        services.AddSingleton<ISettingsService, JsonSettingsService>();
        services.AddSingleton<IApplicationStateService, ApplicationStateService>();
        services.AddSingleton<IModelCatalog, JsonModelCatalog>();
        services.AddSingleton<IPerformanceMonitor, PerformanceMonitor>();
        services.AddSingleton<IHardwareDetectionService, WindowsHardwareDetectionService>();
        services.AddSingleton<IComputeDeviceService, WindowsComputeDeviceService>();
        services.AddSingleton<IComputeBackendService>(
            provider => provider.GetRequiredService<IComputeDeviceService>());
        services.AddSingleton<TextFormattingPolicy>();
        // Until the user pastes, the latest hypothesis may replace every word.
        services.AddSingleton<ITranscriptCommitPolicy, FinalOnlyCommitPolicy>();
        services.AddSingleton<TranscriptStabilizer>();
        services.AddSingleton<CaptionHistory>();
        services.AddSingleton<IAudioCaptureService, WasapiLoopbackAudioCaptureService>();
        services.AddSingleton<IModelManager, LocalModelManager>();
        services.AddSingleton<ISpeechEngineFactory, SpeechEngineFactory>();
        services.AddSingleton<ISpeechRecognitionEngine, SpeechEngineRouter>();
        services.AddSingleton<ITextInjectionService, Win32ClipboardPasteService>();
        services.AddSingleton<RecognitionCoordinator>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task InitializeAsync(MainViewModel viewModel, MainWindow mainWindow)
    {
        try
        {
            await viewModel.InitializeAsync();
            if (viewModel.StartMinimized)
            {
                mainWindow.Hide();
            }
        }
        catch (Exception exception)
        {
            System.Windows.MessageBox.Show($"RSTT could not initialize.\n\n{exception.Message}\n\nSee the local log folder for details.", "RSTT", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void ActivateMainWindow(MainWindow mainWindow)
    {
        if (!mainWindow.IsVisible)
        {
            mainWindow.Show();
        }

        if (mainWindow.WindowState == WindowState.Minimized)
        {
            mainWindow.WindowState = WindowState.Normal;
        }

        mainWindow.Activate();
        mainWindow.Topmost = true;
        mainWindow.Topmost = false;
        mainWindow.Focus();
    }

    [LoggerMessage(LogLevel.Warning, "Exit step '{Step}' did not complete.")]
    private static partial void LogExitStepFailed(ILogger logger, string step, Exception exception);

    [LoggerMessage(LogLevel.Error, "An unexpected UI error was not handled by RSTT.")]
    private static partial void LogUnexpectedError(ILogger logger, Exception exception);

    [LoggerMessage(LogLevel.Critical, "RSTT is ending because of an unhandled error.")]
    private static partial void LogFatalError(ILogger logger, Exception? exception);

    [LoggerMessage(LogLevel.Error, "A background operation failed without being observed.")]
    private static partial void LogBackgroundError(ILogger logger, Exception exception);
}
