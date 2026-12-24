using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using RSTT.Core.Models;

namespace RSTT.Audio;

/// <summary>The Windows playback devices, separated so device changes can be tested without hardware.</summary>
internal interface IAudioEndpoints : IDisposable
{
    /// <summary>Raised on a Windows notification thread. Handlers must return at once.</summary>
    event Action? Changed;

    void Watch();

    /// <summary>Returns the connected playback devices; at most one is the default.</summary>
    IReadOnlyList<AudioDevice> GetActiveDevices();

    IWaveIn OpenLoopback(string deviceId);
}

internal sealed class WindowsAudioEndpoints : IAudioEndpoints, IMMNotificationClient
{
    private MMDeviceEnumerator? _watcher;

    public event Action? Changed;

    public void Watch()
    {
        if (_watcher is not null)
        {
            return;
        }

        var watcher = new MMDeviceEnumerator();
        try
        {
            Marshal.ThrowExceptionForHR(watcher.RegisterEndpointNotificationCallback(this));
            _watcher = watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    public IReadOnlyList<AudioDevice> GetActiveDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
        {
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = device.ID;
        }

        var devices = new List<AudioDevice>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                devices.Add(new AudioDevice(device.ID, device.FriendlyName, device.ID == defaultId));
            }
        }

        return devices;
    }

    public IWaveIn OpenLoopback(string deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        return new WasapiLoopbackCapture(enumerator.GetDevice(deviceId));
    }

    public void Dispose()
    {
        if (_watcher is not { } watcher)
        {
            return;
        }

        _watcher = null;
        _ = watcher.UnregisterEndpointNotificationCallback(this);
        watcher.Dispose();
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Changed?.Invoke();

    public void OnDeviceAdded(string pwstrDeviceId) => Changed?.Invoke();

    public void OnDeviceRemoved(string deviceId) => Changed?.Invoke();

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        // Windows reports each role separately; the captured mix follows the multimedia role.
        if (flow == DataFlow.Render && role == Role.Multimedia)
        {
            Changed?.Invoke();
        }
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
    }
}
