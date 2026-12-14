using ComputeWarden.Core.Config;
using ComputeWarden.Core.Model;
using ComputeWarden.Core.Time;

namespace ComputeWarden.Core.Providers;

/// <summary>
/// Detects configured intensive processes and exposes them as blockers. Enumeration happens
/// only on <see cref="Refresh"/> (called by the daemon's poll loop); <see cref="GetBlockers"/>
/// returns the last computed snapshot so acquire never triggers a fresh scan.
/// <para>Debounce: a matched process continues to count as a blocker for
/// <see cref="ProcessDetectionOptions.AvailableAfterMs"/> after it disappears, and only
/// becomes a blocker once <see cref="ProcessDetectionOptions.BusyAfterMs"/> has elapsed since
/// it first appeared.</para>
/// </summary>
public sealed class ProcessBlockerProvider : IBlockerProvider
{
    private readonly IProcessLister _lister;
    private readonly IClock _clock;
    private ProcessDetectionOptions _options;
    private Dictionary<string, List<RuleEntry>> _rulesByExe;

    private readonly object _gate = new();
    private readonly Dictionary<string, MatchState> _state = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<Blocker> _snapshot = Array.Empty<Blocker>();
    private bool _confident = true;

    public string Name => "ProcessBlockerProvider";

    public ProcessBlockerProvider(
        IProcessLister lister,
        IEnumerable<ProcessRule> rules,
        ProcessDetectionOptions options,
        IClock clock)
    {
        _lister = lister;
        _clock = clock;
        _options = options;
        _rulesByExe = BuildRuleMap(rules);
    }

    /// <summary>
    /// Swaps in a new rule set and detection options at runtime (config hot-reload). The next
    /// <see cref="Refresh"/> uses them; debounce state for exes no longer configured is dropped
    /// so a removed rule stops blocking promptly. Note: the poll interval lives in the monitor,
    /// not here — changing it still requires a restart.
    /// </summary>
    public void UpdateRules(IEnumerable<ProcessRule> rules, ProcessDetectionOptions options)
    {
        var map = BuildRuleMap(rules);
        lock (_gate)
        {
            _rulesByExe = map;
            _options = options;

            List<string>? stale = null;
            var keys = map.Values.SelectMany(l => l).Select(r => r.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in _state.Keys)
                if (!keys.Contains(key))
                    (stale ??= new()).Add(key);
            if (stale is not null)
                foreach (var key in stale)
                    _state.Remove(key);
        }
    }

    /// <summary>Rules by normalized executable name; several may share an exe if their folders differ.</summary>
    private static Dictionary<string, List<RuleEntry>> BuildRuleMap(IEnumerable<ProcessRule> rules)
    {
        var map = new Dictionary<string, List<RuleEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
        {
            if (!rule.Enabled) continue;
            var exe = Normalize(rule.Executable);
            if (exe.Length == 0) continue;
            var folder = NormalizeFolder(rule.Folder);
            var entry = new RuleEntry(folder is null ? exe : $"{exe}|{folder}", rule.Name, rule.Executable, folder, rule.Resources);
            if (!map.TryGetValue(exe, out var list)) map[exe] = list = new List<RuleEntry>();
            list.RemoveAll(r => string.Equals(r.Key, entry.Key, StringComparison.OrdinalIgnoreCase)); // a repeated rule: last wins
            list.Add(entry);
        }
        return map;
    }

    public ProviderResult GetBlockers()
    {
        lock (_gate)
            return new ProviderResult(_snapshot, _confident);
    }

    /// <summary>
    /// Re-enumerates processes and recomputes the snapshot. Called on the poll interval.
    /// On enumeration failure the provider becomes non-confident (drives Unknown) and reports
    /// no blockers.
    /// </summary>
    public void Refresh()
    {
        IReadOnlyList<RunningProcess> running;
        try
        {
            running = _lister.List();
        }
        catch
        {
            lock (_gate)
            {
                _confident = false;
                _snapshot = Array.Empty<Blocker>();
            }
            return;
        }

        var now = _clock.UtcNow;

        // Snapshot the (immutable, reference-swapped) rule map once so a concurrent hot-reload
        // can't tear a single poll.
        var ruleMap = _rulesByExe;

        // Group matched processes by rule. A folder-limited rule needs the exe's path, read only
        // for processes whose name already matches.
        var matched = new Dictionary<string, (RuleEntry Rule, List<int> Pids)>(StringComparer.OrdinalIgnoreCase);
        foreach (var proc in running)
        {
            if (!ruleMap.TryGetValue(Normalize(proc.Name), out var candidates)) continue;
            string? path = null;
            var pathRead = false;
            foreach (var rule in candidates)
            {
                if (rule.Folder is not null)
                {
                    if (!pathRead) { path = SafeGetPath(proc.Pid); pathRead = true; }
                    if (path is null || !path.StartsWith(rule.Folder, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (!matched.TryGetValue(rule.Key, out var m)) matched[rule.Key] = m = (rule, new List<int>());
                m.Pids.Add(proc.Pid);
            }
        }

        lock (_gate)
        {
            _confident = true;
            var opts = _options;

            // Refresh / create state for currently-present matches.
            foreach (var (key, (rule, pids)) in matched)
            {
                if (_state.TryGetValue(key, out var state))
                {
                    state.LastSeen = now;
                    state.Pids = pids;
                    // Pick up a hot-reloaded resource change for an already-running process.
                    state.Resources = rule.Resources;
                }
                else
                {
                    _state[key] = new MatchState(key, rule.RuleName, rule.Executable, now, now, pids) { Resources = rule.Resources };
                }
            }

            // Drop entries whose linger window (available_after) has elapsed.
            List<string>? stale = null;
            foreach (var (key, state) in _state)
            {
                if (matched.ContainsKey(key)) continue;
                if ((now - state.LastSeen).TotalMilliseconds >= opts.AvailableAfterMs)
                    (stale ??= new()).Add(key);
            }
            if (stale is not null)
                foreach (var key in stale)
                    _state.Remove(key);

            // Build snapshot: an entry blocks once busy_after has elapsed since it first appeared.
            var blockers = new List<Blocker>(_state.Count);
            foreach (var (key, state) in _state)
            {
                if ((now - state.FirstSeen).TotalMilliseconds < opts.BusyAfterMs) continue;
                blockers.Add(BuildBlocker(state, present: matched.ContainsKey(key)));
            }

            _snapshot = blockers;
        }
    }

    private Blocker BuildBlocker(MatchState state, bool present) => new(
        Id: $"process:{state.Key}",
        Type: BlockerType.Process,
        Source: Name,
        Description: $"{state.RuleName} ({state.Executable}) is running",
        Owner: null,
        CreatedAt: state.FirstSeen,
        ExpiresAt: null,
        Metadata: new Dictionary<string, string>
        {
            ["executable"] = state.Executable,
            ["pids"] = string.Join(",", state.Pids),
            ["present"] = present ? "true" : "false",
        },
        Resources: state.Resources);

    private static readonly char[] PathSeparators = { '\\', '/' };

    private string? SafeGetPath(int pid)
    {
        try { return _lister.GetPath(pid); }
        catch { return null; }
    }

    /// <summary>A rule's folder as a full path ending in a separator, so D:\Mame doesn't match D:\Mame2.</summary>
    private static string? NormalizeFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        var full = Path.GetFullPath(folder.Trim());
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    private static string Normalize(string? executable)
    {
        // Process names carry no directory, so a rule written as a full path would otherwise
        // never match. Both separators are handled regardless of OS.
        var value = executable?.Trim() ?? string.Empty;
        var slash = value.LastIndexOfAny(PathSeparators);
        if (slash >= 0) value = value[(slash + 1)..];
        if (value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            value = value[..^4];
        return value;
    }

    /// <summary>Key: the exe name, plus "|folder" for a folder-limited rule.</summary>
    private readonly record struct RuleEntry(string Key, string RuleName, string Executable, string? Folder, ResourceSet Resources);

    private sealed class MatchState
    {
        public MatchState(string key, string ruleName, string executable, DateTimeOffset firstSeen, DateTimeOffset lastSeen, IReadOnlyList<int> pids)
        {
            Key = key;
            RuleName = ruleName;
            Executable = executable;
            FirstSeen = firstSeen;
            LastSeen = lastSeen;
            Pids = pids;
        }

        public string Key { get; }
        public string RuleName { get; }
        public string Executable { get; }
        public DateTimeOffset FirstSeen { get; }
        public DateTimeOffset LastSeen { get; set; }
        public IReadOnlyList<int> Pids { get; set; }
        public ResourceSet Resources { get; set; } = ResourceSet.All;
    }
}
