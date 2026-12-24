using RSTT.Core.Models;

namespace RSTT.Core.Abstractions;

public interface IAudioCaptureService : IAsyncDisposable
{
    bool IsCapturing { get; }

    /// <summary>The device being captured now, or null while a session waits for one.</summary>
    AudioDevice? ActiveDevice { get; }

    event EventHandler<AudioLevelEventArgs>? AudioLevelChanged;

    /// <summary>Raised when devices, the Windows default, or the captured device may have changed.</summary>
    event EventHandler? DevicesChanged;

    Task<IReadOnlyList<AudioDevice>> GetOutputDevicesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Selects the device for this and later sessions; null or empty follows the Windows
    /// default. A running session switches without ending.
    /// </summary>
    void SelectDevice(string? deviceId);

    Task StartAsync(string? deviceId, CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);

    IAsyncEnumerable<AudioChunk> ReadChunksAsync(CancellationToken cancellationToken = default);
}
