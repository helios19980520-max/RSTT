using RSTT.Core.State;
using Xunit;

namespace RSTT.Core.Tests;

public sealed class ApplicationStateRulesTests
{
    [Theory]
    [InlineData(ApplicationState.Ready, true)]
    [InlineData(ApplicationState.Listening, true)]
    [InlineData(ApplicationState.Error, true)]
    [InlineData(ApplicationState.Initializing, false)]
    [InlineData(ApplicationState.ModelMissing, false)]
    [InlineData(ApplicationState.ModelDownloading, false)]
    [InlineData(ApplicationState.ModelLoading, false)]
    [InlineData(ApplicationState.Stopping, false)]
    public void ListeningCanBeToggledWhenIdleRunningOrAfterAnError(ApplicationState state, bool expected) =>
        Assert.Equal(expected, state.CanToggleListening());
}
