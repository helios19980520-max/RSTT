using RSTT.Core.Models;
using RSTT.Core.Workers;

namespace RSTT.Speech;

/// <summary>One isolated sherpa-onnx process as seen by the recognition engine.</summary>
internal interface ISherpaWorkerClient : IAsyncDisposable
{
    ComputeBackend Backend { get; }

    int ProcessId { get; }

    bool IsUsable { get; }

    WorkerHandshakeResponse Handshake { get; }

    Task<WorkerBatchResult> LoadAsync(
        ModelInstallation installation,
        string language,
        CancellationToken cancellationToken,
        RecognitionMode mode = RecognitionMode.Balanced,
        WorkerStreamingPolicy? streamingPolicy = null);

    Task<WorkerBatchResult> WarmupAsync(CancellationToken cancellationToken);

    Task StartSessionAsync(
        SessionGenerationId generation,
        long sequence,
        CancellationToken cancellationToken);

    Task<WorkerBatchResult> ProcessAudioAsync(
        AudioChunk chunk,
        CancellationToken cancellationToken);

    Task<WorkerBatchResult> FinishAsync(CancellationToken cancellationToken);
}
