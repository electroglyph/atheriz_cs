namespace Atheriz.Core.Objects;

/// <summary>The locations and exit used by a successful MoveTo call.</summary>
public readonly record struct MoveDetails(GameObject? Origin, GameObject? Destination, string? Exit, bool Forced);
