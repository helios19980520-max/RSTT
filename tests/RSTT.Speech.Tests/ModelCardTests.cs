using RSTT.App.ViewModels;
using RSTT.Core.Models;
using Xunit;

namespace RSTT.Speech.Tests;

public sealed class ModelCardTests
{
    private static readonly ModelInformation NotInstalled = new("m", "Some Model", "", false, DownloadSizeBytes: 700L * 1024 * 1024);
    private static readonly ModelInformation Installed = NotInstalled with { IsInstalled = true, Availability = ModelAvailability.Ready };

    [Fact]
    public void InstallingAModelMovesItsCardAndOffersToUseIt()
    {
        var card = new ModelCard(NotInstalled);
        Assert.False(card.IsInstalled);
        Assert.False(card.CanUse);
        Assert.Equal("700 MB", card.Size);

        Assert.True(card.Update(Installed, isDefault: false));
        Assert.Equal(ModelCard.InstalledGroup, card.Group);
        Assert.True(card.CanUse);
        Assert.True(card.CanBeDefault);

        Assert.False(card.Update(Installed with { IsActive = true }, isDefault: true));
        Assert.True(card.IsActive);
        Assert.True(card.IsDefault);
        Assert.False(card.CanUse);
        Assert.False(card.CanBeDefault);
    }

    [Fact]
    public void AModelThatIsMissingIsNotShownAsTheDefault()
    {
        var card = new ModelCard(NotInstalled);
        card.Update(NotInstalled with { IsActive = true }, isDefault: true);
        Assert.False(card.IsDefault);
        Assert.False(card.IsActive);
    }

    [Theory]
    [InlineData(5L * 1024 * 1024, "5 MB")]
    [InlineData(1536L * 1024 * 1024, "1.5 GB")]
    [InlineData(2048L * 1024 * 1024, "2 GB")]
    public void SizesUseTheLargestReadableUnit(long bytes, string text) => Assert.Equal(text, ByteSize.Format(bytes));
}
