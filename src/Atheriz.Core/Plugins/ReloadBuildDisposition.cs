namespace Atheriz.Core.Plugins;

/// <summary>The outcome of a game code build check.</summary>
public enum ReloadBuildDisposition
{
    UpToDate,
    Busy,
    RestartRequired,
    Failure,
    Reloaded,
    Restarting
}
