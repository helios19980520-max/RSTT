using RSTT.Core.Models;

namespace RSTT.App.Services;

/// <summary>
/// The entries of the output device list. The first one, with an empty id, follows the
/// Windows default. A picked device stays in the list while it is not connected.
/// </summary>
public sealed record AudioDeviceChoices(
    IReadOnlyList<AudioDevice> Items,
    AudioDevice Selected,
    string? DeviceId,
    string? DeviceName)
{
    private const string NotConnected = " (not connected)";

    /// <summary>Returns the name to save for a picked entry; the default entry has none.</summary>
    public static string? NameToSave(AudioDevice picked)
    {
        ArgumentNullException.ThrowIfNull(picked);
        if (picked.Id.Length == 0)
        {
            return null;
        }

        return picked.Name.EndsWith(NotConnected, StringComparison.Ordinal)
            ? picked.Name[..^NotConnected.Length]
            : picked.Name;
    }

    public static AudioDeviceChoices Build(
        IReadOnlyList<AudioDevice> devices,
        string? savedId,
        string? savedName)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var defaultDevice = devices.FirstOrDefault(device => device.IsDefault);
        var items = new List<AudioDevice>
        {
            new(string.Empty, $"Windows default: {defaultDevice?.Name ?? "none connected"}", false),
        };
        items.AddRange(devices);

        // Earlier versions saved whichever device was the default at first start, without
        // being asked and without its name. Keeping it would capture a device that the
        // user may have stopped using, so only a named device counts as picked.
        if (string.IsNullOrEmpty(savedId) || savedName is null)
        {
            return new(items, items[0], null, null);
        }

        if (devices.FirstOrDefault(device => device.Id == savedId) is not { } picked)
        {
            var missing = new AudioDevice(savedId, $"{savedName}{NotConnected}", false);
            items.Add(missing);
            return new(items, missing, savedId, savedName);
        }

        return new(items, picked, picked.Id, picked.Name);
    }
}
