namespace ComputeWarden.Core.Providers;

/// <summary>A running process, reduced to the cheap-to-obtain fields we need.</summary>
public readonly record struct RunningProcess(int Pid, string Name);

/// <summary>
/// OS seam for enumerating processes. Kept as an interface so the core stays OS-agnostic
/// (a future Linux implementation slots in here) and tests can supply a fake. Implementations
/// should read only what is cheap (executable name), avoiding expensive per-process inspection.
/// May throw; callers treat a throw as a confidence failure.
/// </summary>
public interface IProcessLister
{
    IReadOnlyList<RunningProcess> List();

    /// <summary>
    /// The full path of a process's executable, or null if it can't be read (gone, access
    /// denied). Asked only for processes a folder-limited rule might match.
    /// </summary>
    string? GetPath(int pid) => null;
}
