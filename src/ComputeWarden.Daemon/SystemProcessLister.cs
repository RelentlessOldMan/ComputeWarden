using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ComputeWarden.Core.Providers;

namespace ComputeWarden.Daemon;

/// <summary>
/// Enumerates running processes using only cheap fields (id + name). Deliberately avoids
/// touching per-process modules, memory, or start time so polling stays negligible.
/// </summary>
public sealed class SystemProcessLister : IProcessLister
{
    public IReadOnlyList<RunningProcess> List()
    {
        var processes = Process.GetProcesses();
        var result = new List<RunningProcess>(processes.Length);
        foreach (var p in processes)
        {
            try
            {
                result.Add(new RunningProcess(p.Id, p.ProcessName));
            }
            catch
            {
                // Process exited between enumeration and access; skip it.
            }
            finally
            {
                p.Dispose();
            }
        }
        return result;
    }

    /// <summary>Reads the exe path with limited query rights, which work on any process the user started.</summary>
    public string? GetPath(int pid)
    {
        if (!OperatingSystem.IsWindows())
        {
            try { using var p = Process.GetProcessById(pid); return p.MainModule?.FileName; }
            catch { return null; }
        }
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
