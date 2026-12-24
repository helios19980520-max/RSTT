namespace RSTT.Core.State;

public enum ApplicationState
{
    Initializing,
    ModelMissing,
    ModelDownloading,
    ModelLoading,
    Ready,
    Listening,
    Stopping,
    Error,
}

public static class ApplicationStateRules
{
    /// <summary>
    /// Error is included on purpose: starting again is how the user recovers after
    /// an audio device disappears or the speech engine stops working.
    /// </summary>
    public static bool CanToggleListening(this ApplicationState state) =>
        state is ApplicationState.Ready or ApplicationState.Listening or ApplicationState.Error;
}
