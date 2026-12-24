using RSTT.App.ViewModels;
using Xunit;

namespace RSTT.Speech.Tests;

[Collection(NativeInputTestGroup.Name)]
public sealed class MainViewModelTests
{
    private const string Speech = "One is here. Two is here. Three is here. Four is here. Five is here. Six is";

    [Fact]
    public Task TranscriptShowsOneLinePerSentenceAndMarksTheUnfinishedOne() => TestApplication.RunAsync(async () =>
    {
        await using var session = await StartListeningAsync();
        await session.HearAsync(Speech);

        var lines = session.ViewModel.Transcript.Lines;
        Assert.Equal(["One is here.", "Two is here.", "Three is here.", "Four is here.", "Five is here.", "Six is"],
            lines.Select(line => line.Text));
        Assert.Equal([false, false, false, false, false, true], lines.Select(line => line.IsUnfinished));
        Assert.Equal("17 words", session.ViewModel.WordCountText);
    });

    [Fact]
    public Task CaptionsKeepOnlyTheLastSentences() => TestApplication.RunAsync(async () =>
    {
        await using var session = await StartListeningAsync();
        session.ViewModel.CaptionMaximumLines = 3;

        // The second identical result settles its words; the third adds two that may still change.
        await session.HearAsync(Speech);
        session.Engine.EmitText(Speech, isFinal: false);
        await session.HearAsync(Speech + " over there");

        Assert.Equal("Four is here. Five is here. Six is over there", session.ViewModel.CurrentCaptionText);
        Assert.StartsWith("Four is here. Five is here.", session.ViewModel.CaptionStableText, StringComparison.Ordinal);
        Assert.EndsWith("over there", session.ViewModel.CaptionLiveText, StringComparison.Ordinal);
    });

    [Fact]
    public Task PastedTextMovesFromTheTranscriptToTheHistory() => TestApplication.RunAsync(async () =>
    {
        await using var session = await StartListeningAsync();
        Assert.False(session.ViewModel.HasTextToPaste);
        await session.HearAsync("Ask what you can do.");
        Assert.True(session.ViewModel.HasTextToPaste);

        session.ViewModel.PasteRecognizedSentencesCommand.Execute(null);
        await MainViewModelSession.WaitUntilAsync(() => session.ViewModel.PastedTexts.Count > 0);

        Assert.Equal(Assert.Single(session.Injection.Texts).Trim(), Assert.Single(session.ViewModel.PastedTexts).Text);
        Assert.DoesNotContain("what you can", session.ViewModel.TranscriptText, StringComparison.Ordinal);
        session.ViewModel.ClearHistoryCommand.Execute(null);
        Assert.Empty(session.ViewModel.PastedTexts);
    });

    [Fact]
    public Task WelcomeIsShownOnlyWhileThereIsNoModelToUse() => TestApplication.RunAsync(async () =>
    {
        await using var session = new MainViewModelSession(modelsInstalled: false);
        await session.ViewModel.InitializeAsync();
        Assert.True(session.ViewModel.ShowOnboarding);
        Assert.Empty(session.ViewModel.InstalledModels);

        var model = session.ViewModel.Models[0];
        session.ViewModel.DownloadModelCommand.Execute(model);
        Assert.True(model.IsDownloading);
        Assert.False(session.ViewModel.ShowOnboarding);

        session.ViewModel.PauseDownloadCommand.Execute(null);
        await MainViewModelSession.WaitUntilAsync(() => !model.IsDownloading);
        Assert.True(model.CanDownload);
        Assert.True(session.ViewModel.ShowOnboarding);
        Assert.Contains("paused", session.ViewModel.ActionMessage, StringComparison.Ordinal);
    });

    [Fact]
    public Task ModelsCanBeSearchedAndFiltered() => TestApplication.RunAsync(async () =>
    {
        await using var session = new MainViewModelSession();
        await session.ViewModel.InitializeAsync();
        var viewModel = session.ViewModel;
        Assert.Equal(2, viewModel.InstalledModels.Count);
        Assert.Equal(viewModel.Models.Count, Shown().Length);

        viewModel.SelectedModelFilter = "Installed";
        Assert.All(Shown(), model => Assert.True(model.IsInstalled));
        Assert.Equal(2, Shown().Length);

        viewModel.SelectedModelFilter = "All";
        viewModel.ModelSearchText = "whisper";
        Assert.NotEmpty(Shown());
        Assert.All(Shown(), model => Assert.Contains("whisper", model.FullName, StringComparison.OrdinalIgnoreCase));

        ModelCard[] Shown() => viewModel.ModelsView.Cast<ModelCard>().ToArray();
    });

    private static async Task<MainViewModelSession> StartListeningAsync()
    {
        var session = new MainViewModelSession();
        await session.ViewModel.InitializeAsync();
        session.ViewModel.StartStopCommand.Execute(null);
        await MainViewModelSession.WaitUntilAsync(() => session.ViewModel.IsListening);
        return session;
    }
}
