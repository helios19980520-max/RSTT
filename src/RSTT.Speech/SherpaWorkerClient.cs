using System.Diagnostics;
using System.IO.Pipes;
using RSTT.Core.Models;
using RSTT.Core.Workers;
using RSTT.Core.Compute;

namespace RSTT.Speech;

internal sealed class SherpaWorkerClient : ISherpaWorkerClient
{
    private readonly Process _process;
    private readonly NamedPipeClientStream _pipe;
    private long _correlationId;
    private bool _disposed;
    private volatile bool _abandoned;
    private readonly SherpaProviderEvidence _providerEvidence;
    private readonly Task _stderrReader;

    private SherpaWorkerClient(
        Process process,
        NamedPipeClientStream pipe,
        ComputeBackend backend,
        WorkerHandshakeResponse handshake,
        SherpaProviderEvidence providerEvidence,
        Task stderrReader)
    {
        _process = process;
        _pipe = pipe;
        Backend = backend;
        Handshake = handshake;
        _providerEvidence = providerEvidence;
        _stderrReader = stderrReader;
    }

    public ComputeBackend Backend { get; }
    public int ProcessId => _process.Id;

    /// <summary>False once the process has exited or an exchange was cut short.</summary>
    public bool IsUsable => !_disposed && !_abandoned && !_process.HasExited;

    public WorkerHandshakeResponse Handshake { get; }

    public static async Task<SherpaWorkerClient> StartAsync(
        ComputeBackend backend,
        CancellationToken cancellationToken,
        string? workerRoot = null)
    {
        if (backend is not ComputeBackend.Cpu and not ComputeBackend.Cuda)
        {
            throw new ArgumentOutOfRangeException(nameof(backend));
        }

        var executable = ResolveExecutable(backend, workerRoot);
        if (!File.Exists(executable))
        {
            throw new FileNotFoundException(
                $"{backend} sherpa worker is not installed at {executable}.",
                executable);
        }

        var pipeName = $"rstt-sherpa-{Environment.ProcessId}-{Guid.NewGuid():N}";
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(executable)
                ?? AppContext.BaseDirectory,
        };
        startInfo.ArgumentList.Add("--pipe");
        startInfo.ArgumentList.Add(pipeName);
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {executable}.");
        var evidence = new SherpaProviderEvidence();
        var stderrReader = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                evidence.Observe(line);
        });
        var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            const long correlation = 1;
            await SpeechWorkerProtocol.WriteAsync(
                pipe,
                SpeechWorkerProtocol.Json(
                    SpeechWorkerMessageType.Handshake,
                    correlation,
                    new WorkerHandshakeRequest(
                        typeof(SherpaWorkerClient).Assembly.GetName().Version?.ToString() ?? "unknown",
                        "sherpa-onnx")),
                timeout.Token).ConfigureAwait(false);
            var response = await ReadSingleAsync(
                pipe,
                correlation,
                SpeechWorkerMessageType.Ready,
                timeout.Token).ConfigureAwait(false);
            var handshake = SpeechWorkerProtocol.DeserializeJson<WorkerHandshakeResponse>(response);
            if (handshake.ProtocolVersion != SpeechWorkerProtocol.Version ||
                !handshake.Engine.Equals("sherpa-onnx", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Worker handshake returned protocol {handshake.ProtocolVersion}, engine '{handshake.Engine}'.");
            }

            var expectedBackend = backend == ComputeBackend.Cuda ? "cuda" : "cpu";
            if (!handshake.Backend.Equals(expectedBackend, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Worker backend '{handshake.Backend}' does not match requested backend '{expectedBackend}'.");
            }

            return new SherpaWorkerClient(process, pipe, backend, handshake, evidence, stderrReader)
            {
                _correlationId = correlation,
            };
        }
        catch
        {
            pipe.Dispose();
            Terminate(process);
            await stderrReader.ConfigureAwait(false);
            process.Dispose();
            throw;
        }
    }

    public async Task<WorkerBatchResult> LoadAsync(
        ModelInstallation installation,
        string language,
        CancellationToken cancellationToken,
        RecognitionMode mode = RecognitionMode.Balanced,
        WorkerStreamingPolicy? streamingPolicy = null)
    {
        var correlation = NextCorrelation();
        var policy = installation.Descriptor?.VadPolicy;
        var request = new WorkerLoadRequest(
            string.Empty,
            language,
            installation.NumThreads,
            false,
            installation.Engine,
            installation.FeatureDimension,
            installation.Files,
            RecognitionSchedulingPolicy.Vad(mode, policy is null
                ? new WorkerVadPolicy()
                : new WorkerVadPolicy(
                    policy.PreRollMs,
                    policy.PostRollMs,
                    policy.MaximumSegmentMs,
                    policy.Threshold)),
            streamingPolicy ?? RecognitionSchedulingPolicy.Streaming(mode));
        return await ExchangeAsync(
            SpeechWorkerProtocol.Json(SpeechWorkerMessageType.Load, correlation, request),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkerBatchResult> WarmupAsync(CancellationToken cancellationToken)
    {
        var correlation = NextCorrelation();
        var result = await ExchangeAsync(
            new SpeechWorkerFrame(
                SpeechWorkerMessageType.Warmup,
                correlation,
                ReadOnlyMemory<byte>.Empty),
            cancellationToken).ConfigureAwait(false);
        if (Backend == ComputeBackend.Cuda)
        {
            await _providerEvidence.WarmupCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            var evidence = _providerEvidence.Verify();
            if (result.Performance is not { InferenceCount: > 0 })
                throw new InvalidOperationException("CUDA warmup did not execute inference.");
            correlation = NextCorrelation();
            result = await ExchangeAsync(
                new SpeechWorkerFrame(SpeechWorkerMessageType.Activate, correlation, ReadOnlyMemory<byte>.Empty),
                cancellationToken).ConfigureAwait(false);
            if (result.Performance is not { InferenceCount: > 0, ExecutionProvider: "cuda" })
                throw new InvalidOperationException("CUDA activation did not execute inference.");
            result = result with { Performance = result.Performance with { DeviceEvidence = evidence } };
        }
        return result;
    }

    public async Task StartSessionAsync(
        SessionGenerationId generation,
        long sequence,
        CancellationToken cancellationToken)
    {
        var correlation = NextCorrelation();
        _ = await ExchangeAsync(
            SpeechWorkerProtocol.Json(
                SpeechWorkerMessageType.Start,
                correlation,
                new WorkerStartRequest(generation.Value, sequence)),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkerBatchResult> ProcessAudioAsync(
        AudioChunk chunk,
        CancellationToken cancellationToken)
    {
        return await ExchangeAsync(
            SpeechWorkerProtocol.Audio(chunk.SequenceNumber, chunk.Samples),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkerBatchResult> FinishAsync(CancellationToken cancellationToken)
    {
        var correlation = NextCorrelation();
        return await ExchangeAsync(
            new SpeechWorkerFrame(
                SpeechWorkerMessageType.Finish,
                correlation,
                ReadOnlyMemory<byte>.Empty),
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (!_abandoned && _pipe.IsConnected)
            {
                var correlation = NextCorrelation();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await SpeechWorkerProtocol.WriteAsync(
                    _pipe,
                    new SpeechWorkerFrame(
                        SpeechWorkerMessageType.Shutdown,
                        correlation,
                        ReadOnlyMemory<byte>.Empty),
                    timeout.Token).ConfigureAwait(false);
                _ = await ReadBatchAsync(correlation, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (
            exception is IOException or InvalidDataException or OperationCanceledException or
                ObjectDisposedException or SpeechWorkerException)
        {
            _abandoned = true;
        }
        finally
        {
            _pipe.Dispose();
            if (_abandoned || !_process.WaitForExit(3_000))
            {
                Terminate(_process);
            }

            await _stderrReader.ConfigureAwait(false);

            _process.Dispose();
        }
    }

    /// <summary>
    /// Sends one request and reads its complete response. Requests and responses
    /// alternate strictly on an unbuffered pipe, so an exchange that is cancelled or
    /// breaks halfway leaves both sides out of step (or both waiting forever). Such a
    /// worker is never written to again; the engine replaces it.
    /// </summary>
    private async Task<WorkerBatchResult> ExchangeAsync(
        SpeechWorkerFrame request,
        CancellationToken cancellationToken)
    {
        if (_abandoned)
        {
            throw new IOException("The speech worker connection is no longer usable.");
        }

        try
        {
            await SpeechWorkerProtocol
                .WriteAsync(_pipe, request, cancellationToken)
                .ConfigureAwait(false);
            return await ReadBatchAsync(request.CorrelationId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not SpeechWorkerException)
        {
            // A SpeechWorkerException is a complete, in-order fault response.
            _abandoned = true;
            throw;
        }
    }

    private async Task<WorkerBatchResult> ReadBatchAsync(
        long correlation,
        CancellationToken cancellationToken)
    {
        var hypotheses = new List<WorkerHypothesisResponse>();
        WorkerPerformanceResponse? performance = null;
        WorkerReadyResponse? ready = null;
        while (ready is null)
        {
            var frame = await SpeechWorkerProtocol
                .ReadAsync(_pipe, cancellationToken)
                .ConfigureAwait(false);
            if (frame is null)
            {
                try { await _stderrReader.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false); }
                catch (TimeoutException) { }
                throw new EndOfStreamException($"The sherpa worker disconnected. {_providerEvidence.FailureDetail}");
            }
            if (frame.CorrelationId != correlation)
            {
                throw new InvalidDataException(
                    $"Worker correlation mismatch: expected {correlation}, received {frame.CorrelationId}.");
            }

            switch (frame.Type)
            {
                case SpeechWorkerMessageType.Hypothesis:
                    hypotheses.Add(
                        SpeechWorkerProtocol.DeserializeJson<WorkerHypothesisResponse>(frame));
                    break;
                case SpeechWorkerMessageType.Performance:
                    performance =
                        SpeechWorkerProtocol.DeserializeJson<WorkerPerformanceResponse>(frame);
                    break;
                case SpeechWorkerMessageType.Ready:
                    ready = SpeechWorkerProtocol.DeserializeJson<WorkerReadyResponse>(frame);
                    break;
                case SpeechWorkerMessageType.Fault:
                {
                    var fault = SpeechWorkerProtocol.DeserializeJson<WorkerFaultResponse>(frame);
                    throw new SpeechWorkerException(
                        fault.Stage,
                        fault.Code,
                        fault.Message,
                        fault.IsRecoverable);
                }
                default:
                    throw new InvalidDataException(
                        $"Unexpected worker response {frame.Type}.");
            }
        }

        return new WorkerBatchResult(hypotheses, performance, ready);
    }

    private static async Task<SpeechWorkerFrame> ReadSingleAsync(
        Stream stream,
        long correlation,
        SpeechWorkerMessageType expected,
        CancellationToken cancellationToken)
    {
        var frame = await SpeechWorkerProtocol.ReadAsync(stream, cancellationToken).ConfigureAwait(false)
            ?? throw new EndOfStreamException("The sherpa worker disconnected.");
        if (frame.CorrelationId != correlation || frame.Type != expected)
        {
            throw new InvalidDataException(
                $"Expected {expected}/{correlation}, received {frame.Type}/{frame.CorrelationId}.");
        }

        return frame;
    }

    private static string ResolveExecutable(
        ComputeBackend backend,
        string? workerRoot)
    {
        var folder = backend == ComputeBackend.Cuda
            ? Path.Combine("workers", "sherpa-cuda12", "1.13.8")
            : Path.Combine("workers", "sherpa-cpu", "1.13.8");
        if (!string.IsNullOrWhiteSpace(workerRoot))
        {
            return Path.Combine(
                Path.GetFullPath(workerRoot),
                folder,
                "RSTT.Speech.Worker.exe");
        }

#if DEBUG
        const bool allowDevelopmentFallback = true;
#else
        const bool allowDevelopmentFallback = false;
#endif
        var project = backend == ComputeBackend.Cuda
            ? "RSTT.Sherpa.Cuda12.Worker"
            : "RSTT.Sherpa.Worker";
        return WorkerExecutableResolver.Resolve(
            AppContext.BaseDirectory,
            folder,
            "RSTT.Speech.Worker.exe",
            project,
            allowDevelopmentFallback && backend == ComputeBackend.Cpu);
    }

    private long NextCorrelation() => Interlocked.Increment(ref _correlationId);

    private static void Terminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                process.WaitForExit(3_000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}

internal sealed record WorkerBatchResult(
    IReadOnlyList<WorkerHypothesisResponse> Hypotheses,
    WorkerPerformanceResponse? Performance,
    WorkerReadyResponse Ready);

internal sealed class SpeechWorkerException : Exception
{
    public SpeechWorkerException(
        string stage,
        string code,
        string message,
        bool isRecoverable)
        : base($"Speech worker failed during {stage} ({code}): {message}")
    {
        Stage = stage;
        Code = code;
        IsRecoverable = isRecoverable;
    }

    public string Stage { get; }

    public string Code { get; }

    public bool IsRecoverable { get; }
}
