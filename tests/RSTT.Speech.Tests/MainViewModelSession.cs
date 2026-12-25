using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using RSTT.App.Services;
using RSTT.App.ViewModels;
using RSTT.Core.Abstractions;
using RSTT.Core.Models;
using RSTT.Core.State;
using RSTT.Core.Transcription;
using RSTT.Speech;

namespace RSTT.Speech.Tests;

/// <summary>The real view model and coordinator over fake audio, engine and models. Create it on the WPF thread.</summary>
internal sealed class MainViewModelSession : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"rstt-tests-{Guid.NewGuid():N}");
    private readonly ConcurrentQueue<string> _events = new();

    public MainViewModelSession(bool modelsInstalled = true)
    {
        var paths = new Paths(_root);
        paths.EnsureDirectoriesExist();
        Models = new FakeModels(new LocalModelManager(paths, NullLogger<LocalModelManager>.Instance), modelsInstalled);
        Capture = new FakeCapture(_events) { Devices = [new AudioDevice("a", "Headset", true), new AudioDevice("b", "Speakers", false)] };
        Engine = new FakeEngine(_events) { IsReady = modelsInstalled };
        Injection = new FakeInjection(_events);
        var settings = new FakeSettings();
        var state = new ApplicationStateService();
        var captions = new CaptionHistory();
        Coordinator = new RecognitionCoordinator(
            Capture, Engine, Injection, settings, state,
            new TranscriptStabilizer(new TextFormattingPolicy(), new FinalOnlyCommitPolicy()),
            captions, NullPerformanceMonitor.Instance, NullLogger<RecognitionCoordinator>.Instance);
        ViewModel = new MainViewModel(
            Coordinator, Capture, Models, settings, paths, state, captions,
            NullPerformanceMonitor.Instance, new FakeCompute(), NullLogger<MainViewModel>.Instance);
    }

    public FakeModels Models { get; }

    public FakeCapture Capture { get; }

    public FakeEngine Engine { get; }

    public FakeInjection Injection { get; }

    public RecognitionCoordinator Coordinator { get; }

    public MainViewModel ViewModel { get; }

    public async Task HearAsync(string text)
    {
        Engine.EmitText(text, isFinal: false);
        await WaitUntilAsync(() => ViewModel.TranscriptText == text && ViewModel.CurrentCaptionText.Length > 0);
    }

    public static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Coordinator.DisposeAsync();
        Directory.Delete(_root, true);
    }

    internal sealed class FakeModels(IModelManager catalog, bool installed) : IModelManager
    {
        private string _active = catalog.GetSelectedModel().Id;

        public TaskCompletionSource Download { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<ModelInformation>? ModelChanged
        {
            add { }
            remove { }
        }

        // The first two models of the catalogue are installed.
        public IReadOnlyList<ModelInformation> GetAvailableModels() => catalog.GetAvailableModels()
            .Select((model, index) => installed && index < 2
                ? model with
                {
                    IsInstalled = true,
                    Availability = ModelAvailability.Ready,
                    InstalledSizeBytes = model.DownloadSizeBytes,
                    IsActive = model.Id == _active,
                }
                : model with { IsActive = false })
            .ToArray();

        public ModelInformation GetSelectedModel() => GetAvailableModels().Single(model => model.Id == _active);

        public bool TryValidateModel(out ModelInformation model)
        {
            model = GetSelectedModel();
            return model.IsInstalled;
        }

        public ModelInstallation GetSelectedInstallation() => catalog.GetSelectedInstallation();

        public Task SelectAsync(string modelId, CancellationToken cancellationToken = default)
        {
            _active = modelId;
            return Task.CompletedTask;
        }

        public Task SetDefaultAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DownloadAsync(
            string modelId,
            IProgress<ModelDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default) => Download.Task.WaitAsync(cancellationToken);

        public Task DeleteAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeCompute : IComputeDeviceService
    {
        public Task<IReadOnlyList<ComputeBackendProbe>> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ComputeBackendProbe>>([]);

        public Task<ComputeSelectionResult> SelectAsync(
            ComputeBackend requested, ModelDescriptor model, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ComputeDiagnosticsReport> GetDiagnosticsAsync(
            ComputeBackend requested, ModelDescriptor? model = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ComputeDiagnosticsReport(
                [new ComputeLayerStatus(ComputeReadinessLayer.Driver, true, "Driver found", "1", ComputeLayerState.Ready)],
                requested, ComputeBackend.Cpu, "CPU"));

        public void ReportRuntimeEvidence(ComputeRuntimeEvidence evidence)
        {
        }

        public void ResetRuntimeEvidence()
        {
        }
    }

    private sealed class Paths(string root) : IAppPaths
    {
        public string RootDirectory => root;

        public string ModelsDirectory => Path.Combine(root, "Models");

        public string LogsDirectory => Path.Combine(root, "Logs");

        public string SettingsFilePath => Path.Combine(root, "settings.json");

        public void EnsureDirectoriesExist()
        {
            Directory.CreateDirectory(ModelsDirectory);
            Directory.CreateDirectory(LogsDirectory);
        }
    }
}
