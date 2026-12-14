using ComputeWarden.Core.Model;

namespace ComputeWarden.Core.Config;

/// <summary>A rule identifying a process whose presence should block intensive work.</summary>
public sealed class ProcessRule
{
    public string Name { get; init; } = string.Empty;
    public string Executable { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public string? Description { get; init; }

    /// <summary>
    /// Only count the executable when it runs from this folder or below it (e.g. the user's
    /// games, not an agent's copy of the same exe elsewhere). Null: any folder.
    /// </summary>
    public string? Folder { get; init; }

    /// <summary>Resources the process occupies while running. Defaults to all (blocks everything).</summary>
    public ResourceSet Resources { get; init; } = ResourceSet.All;
}
