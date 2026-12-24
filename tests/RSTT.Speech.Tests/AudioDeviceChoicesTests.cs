using RSTT.App.Services;
using RSTT.Core.Models;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class AudioDeviceChoicesTests
{
    private static readonly AudioDevice Speakers = new("speakers", "Speakers", true);
    private static readonly AudioDevice Headset = new("headset", "Headset", false);

    [Fact]
    public void ANewInstallationFollowsTheWindowsDefault()
    {
        var choices = AudioDeviceChoices.Build([Speakers, Headset], null, null);

        Assert.Equal("Windows default: Speakers", choices.Selected.Name);
        Assert.Null(choices.DeviceId);
        Assert.Equal(3, choices.Items.Count);
    }

    [Theory]
    [InlineData("speakers")]
    [InlineData("headset")]
    [InlineData("a device that no longer exists")]
    public void ADeviceThatAnOlderVersionSavedUnaskedIsNotTreatedAsAChoice(string savedId)
    {
        var choices = AudioDeviceChoices.Build([Speakers, Headset], savedId, null);

        Assert.Empty(choices.Selected.Id);
        Assert.Null(choices.DeviceId);
    }

    [Fact]
    public void APickedDeviceIsRememberedWhileItIsNotConnected()
    {
        var unplugged = AudioDeviceChoices.Build([Speakers], "headset", "Headset");

        Assert.Equal("Headset (not connected)", unplugged.Selected.Name);
        Assert.Equal("headset", unplugged.DeviceId);
        Assert.Equal("Headset", unplugged.DeviceName);
        Assert.Equal("Headset", AudioDeviceChoices.NameToSave(unplugged.Selected));

        var back = AudioDeviceChoices.Build([Speakers, Headset], unplugged.DeviceId, unplugged.DeviceName);
        Assert.Equal(Headset, back.Selected);
    }

    [Fact]
    public void PickingTheCurrentDefaultByNameStaysPinned()
    {
        var choices = AudioDeviceChoices.Build([Speakers, Headset], "speakers", "Speakers");

        Assert.Equal(Speakers, choices.Selected);
    }

    [Fact]
    public void NoDeviceAtAllStillOffersTheDefault()
    {
        var choices = AudioDeviceChoices.Build([], null, null);

        Assert.Equal("Windows default: none connected", Assert.Single(choices.Items).Name);
    }
}
