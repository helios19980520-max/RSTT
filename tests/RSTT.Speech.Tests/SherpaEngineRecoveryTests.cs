using Microsoft.Extensions.Logging.Abstractions;
using RSTT.Core.Abstractions;
using RSTT.Core.Models;
using RSTT.Core.Settings;
using RSTT.Core.Workers;
using RSTT.Speech;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class SherpaEngineRecoveryTests
{
    [Fact]
    public async Task ResetReplacesAWorkerThatDiedMidSessionAndKeepsListening()
    {
        await using var fixture = new Fixture();
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.StartAsync();
        await fixture.Engine.ProcessAudioAsync(Chunk(1));
        fixture.Workers[0].Die();
        await Assert.ThrowsAsync<IOException>(() => fixture.Engine.ProcessAudioAsync(Chunk(2)));
        Assert.False(fixture.Engine.IsReady);

        await fixture.Engine.ResetAsync();
        await fixture.Engine.ProcessAudioAsync(Chunk(3));

        Assert.True(fixture.Engine.IsReady);
        Assert.Equal(2, fixture.Workers.Count);
        Assert.True(fixture.Workers[0].Disposed);
        Assert.Equal(["load", "warmup", "start", "audio:3"], fixture.Workers[1].Requests);
    }

    [Fact]
    public async Task ACancelledRequestIsNeverFollowedByAnotherOnTheSameWorker()
    {
        await using var fixture = new Fixture();
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.StartAsync();
        await fixture.Engine.ProcessAudioAsync(Chunk(1));
        fixture.Workers[0].Hang = true;
        using var cancellation = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Engine.ProcessAudioAsync(Chunk(2), cancellation.Token));
        var requests = fixture.Workers[0].Requests.Count;

        await fixture.Engine.ResetAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(requests, fixture.Workers[0].Requests.Count);
        Assert.Equal(2, fixture.Workers.Count);
    }

    [Fact]
    public async Task InitializeReplacesAWorkerThatDiedWhileIdle()
    {
        await using var fixture = new Fixture();
        await fixture.Engine.InitializeAsync();
        fixture.Workers[0].Die();

        await fixture.Engine.InitializeAsync();

        Assert.True(fixture.Engine.IsReady);
        Assert.Equal(2, fixture.Workers.Count);
    }

    [Fact]
    public async Task ResetKeepsAHealthyWorker()
    {
        await using var fixture = new Fixture();
        await fixture.Engine.InitializeAsync();
        await fixture.Engine.StartAsync();
        await fixture.Engine.ProcessAudioAsync(Chunk(1));

        await fixture.Engine.ResetAsync();

        Assert.Equal("finish", Assert.Single(fixture.Workers).Requests[^1]);
    }

    private static AudioChunk Chunk(long sequence) =>
        new(sequence, DateTimeOffset.UtcNow, new float[160], new SessionGenerationId(1));

    private sealed class Fixture : IAsyncDisposable
    {
        public Fixture()
        {
            Engine = new SherpaOnlineEngine(
                new FakeModels(), new FakeSettings(), new FakeCompute(), NullPerformanceMonitor.Instance,
                NullLogger<SherpaOnlineEngine>.Instance)
            {
                StartWorkerAsync = (_, _) =>
                {
                    Workers.Add(new FakeWorker());
                    return Task.FromResult<ISherpaWorkerClient>(Workers[^1]);
                },
            };
        }

        public SherpaOnlineEngine Engine { get; }

        public List<FakeWorker> Workers { get; } = [];

        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    private sealed class FakeWorker : ISherpaWorkerClient
    {
        public List<string> Requests { get; } = [];

        public bool Hang { get; set; }

        public bool Disposed { get; private set; }

        public ComputeBackend Backend => ComputeBackend.Cpu;

        public int ProcessId => Environment.ProcessId;

        public bool IsUsable { get; private set; } = true;

        public WorkerHandshakeResponse Handshake { get; } = new(2, "test", "sherpa-onnx", "test", "cpu");

        public void Die() => IsUsable = false;

        public Task<WorkerBatchResult> LoadAsync(
            ModelInstallation installation, string language, CancellationToken cancellationToken,
            RecognitionMode mode, WorkerStreamingPolicy? streamingPolicy) => AnswerAsync("load", cancellationToken);

        public Task<WorkerBatchResult> WarmupAsync(CancellationToken cancellationToken) =>
            AnswerAsync("warmup", cancellationToken);

        public Task StartSessionAsync(
            SessionGenerationId generation, long sequence, CancellationToken cancellationToken) =>
            AnswerAsync("start", cancellationToken);

        public Task<WorkerBatchResult> ProcessAudioAsync(AudioChunk chunk, CancellationToken cancellationToken) =>
            AnswerAsync($"audio:{chunk.SequenceNumber}", cancellationToken);

        public Task<WorkerBatchResult> FinishAsync(CancellationToken cancellationToken) =>
            AnswerAsync("finish", cancellationToken);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsUsable = false;
            return ValueTask.CompletedTask;
        }

        private async Task<WorkerBatchResult> AnswerAsync(string request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (!IsUsable) throw new IOException("Pipe is broken.");
            if (Hang)
            {
                IsUsable = false;
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return new WorkerBatchResult([], null, new WorkerReadyResponse(request, string.Empty));
        }
    }

    private sealed class FakeModels : IModelManager
    {
        private static readonly ModelDescriptor Descriptor = new()
        {
            Id = "test", DisplayName = "Test", Engine = "online-transducer", Languages = ["en"],
        };

        public event EventHandler<ModelInformation>? ModelChanged { add { } remove { } }

        public ModelInformation GetSelectedModel() => new("test", "Test", "", true, Descriptor: Descriptor);

        public ModelInstallation GetSelectedInstallation() =>
            new(GetSelectedModel(), Descriptor.Engine, new Dictionary<string, string>(), Descriptor: Descriptor);

        public IReadOnlyList<ModelInformation> GetAvailableModels() => [GetSelectedModel()];

        public bool TryValidateModel(out ModelInformation model) { model = GetSelectedModel(); return true; }

        public Task SelectAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetDefaultAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DownloadAsync(
            string modelId, IProgress<ModelDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeSettings : ISettingsService
    {
        public AppSettings Current { get; } = new() { DefaultBackend = ComputeBackend.Cpu };

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SaveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeCompute : IComputeDeviceService
    {
        public Task<IReadOnlyList<ComputeBackendProbe>> ProbeAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ComputeSelectionResult> SelectAsync(
            ComputeBackend requested, ModelDescriptor model, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ComputeDiagnosticsReport> GetDiagnosticsAsync(
            ComputeBackend requested, ModelDescriptor? model = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void ReportRuntimeEvidence(ComputeRuntimeEvidence evidence) { }

        public void ResetRuntimeEvidence() { }
    }
}
