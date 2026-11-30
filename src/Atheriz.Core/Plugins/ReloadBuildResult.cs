namespace Atheriz.Core.Plugins;

/// <summary>A game code build decision and its message for the requester.</summary>
public readonly record struct ReloadBuildResult(ReloadBuildDisposition Disposition, string Message);
