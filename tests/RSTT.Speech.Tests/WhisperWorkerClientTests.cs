using RSTT.Core.Models;
using RSTT.Speech;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class WhisperWorkerClientTests
{
    [Fact]
    public async Task CpuWorkerStartsAndCompletesVersionedHandshake()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var worker = await WhisperWorkerClient.StartAsync(
            ComputeBackend.Cpu,
            timeout.Token,
            TestRepository.AppWorkerRoot);

        Assert.Equal(ComputeBackend.Cpu, worker.Backend);
        Assert.Equal("whisper.cpp", worker.Handshake.Engine);
        Assert.Equal("cpu", worker.Handshake.Backend);
        Assert.Equal(RSTT.Core.Workers.SpeechWorkerProtocol.Version, worker.Handshake.ProtocolVersion);
        Assert.Contains("Whisper.net", worker.Handshake.RuntimeVersion, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelledRequestAbandonsTheWorkerAndDisposesItPromptly()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var worker = await WhisperWorkerClient.StartAsync(
            ComputeBackend.Cpu,
            timeout.Token,
            TestRepository.AppWorkerRoot);
        Assert.True(worker.IsUsable);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.FinishAsync(cancelled.Token));

        Assert.False(worker.IsUsable);
        // Writing to it again could wait forever, so it has to fail at once instead.
        await Assert.ThrowsAsync<IOException>(() => worker.FinishAsync(timeout.Token));
        await worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
    }

    [Fact]
    public async Task AFaultResponseKeepsTheWorkerUsable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var worker = await WhisperWorkerClient.StartAsync(
            ComputeBackend.Cpu,
            timeout.Token,
            TestRepository.AppWorkerRoot);

        await Assert.ThrowsAsync<SpeechWorkerException>(() => worker.WarmupAsync(timeout.Token));

        Assert.True(worker.IsUsable);
    }
}
