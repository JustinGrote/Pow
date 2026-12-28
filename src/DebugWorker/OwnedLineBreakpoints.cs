using System.Management.Automation;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

internal sealed class OwnedLineBreakpoints
{
    internal static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, Dictionary<DebugBreakpoint, int>> files = new(PathComparer);

    internal bool ContainsStoppingBreakpoint(string path, int line) =>
        files.TryGetValue(path, out var points) && points.Keys.Any(point => point.Line == line && point.LogMessage is null);
    internal bool IsLogpoint(int id) =>
        files.Values.Any(points => points.Any(point => point.Value == id && point.Key.LogMessage is not null));
    internal int[] AllIds() => files.Values.SelectMany(static points => points.Values).ToArray();

    internal void InstallLocal(Debugger debugger, string path, DebugBreakpoint[] requested)
    {
        foreach (var point in requested)
        {
            var action = ActionText(point.Condition, point.HitCount, point.LogMessage, logpointPipe: null);
            Record(path, point, debugger.SetLineBreakpoint(path, point.Line, 0,
                action is null ? null : ScriptBlock.Create(action)).Id);
        }
    }

    internal void Install(string path, IEnumerable<DebugBreakpoint> requested,
        Action<PSCommand, PSDataCollection<PSObject>> invoke, bool attach = false, string? logpointPipe = null)
    {
        foreach (var group in requested.GroupBy(static point => (point.Condition, point.HitCount, point.LogMessage)))
        {
            var lines = group.Select(static point => point.Line).ToArray();
            using var output = new PSDataCollection<PSObject>();
            try
            {
                var command = new PSCommand().AddScript("""
                    param($path, $lines, $action, $attach)
                    $options = @{ Script = $path; Line = $lines; ErrorAction = 'Stop' }
                    if ($action) { $options.Action = [scriptblock]::Create($action) }
                    if ($attach) { $options.Runspace = Microsoft.PowerShell.Utility\Get-Runspace -Id 1 -ErrorAction Stop }
                    Microsoft.PowerShell.Utility\Set-PSBreakpoint @options
                    """, useLocalScope: true).AddArgument(WildcardPattern.Escape(path)).AddArgument(lines)
                    .AddArgument(ActionText(group.Key.Condition, group.Key.HitCount, group.Key.LogMessage, logpointPipe)).AddArgument(attach);
                invoke(command, output);
            }
            finally
            {
                foreach (var point in output)
                {
                    if (point.BaseObject is not ErrorRecord &&
                        point.Properties["Id"]?.Value is int id && point.Properties["Line"]?.Value is int line)
                        Record(path, new(line, group.Key.Condition, group.Key.HitCount, group.Key.LogMessage), id);
                }
            }
            if (!files.TryGetValue(path, out var installed) || group.Any(point => !installed.ContainsKey(point)))
                throw new InvalidOperationException("PowerShell did not install all requested line breakpoints.");
        }
    }

    internal static string? ActionText(string? condition, int? hitCount, string? logMessage, string? logpointPipe)
    {
        if (condition is null && hitCount is null && logMessage is null)
            return null;
        var predicate = hitCount is { } count
            ? $"$_.HitCount -eq {count.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : null;
        if (condition is not null)
            predicate = predicate is null ? $"({condition}\n)" : $"({predicate}) -and ({condition}\n)";
        if (logMessage is not null)
        {
            var pipe = logpointPipe is null ? "$null" : $"'{logpointPipe}'";
            return $$"""
                try {
                    if ({{predicate ?? "$true"}}) {
                        [PowerShellLsp.Debugging.DebugSession]::ReportLogpoint($Host, {{pipe}}, ({{LogpointTemplate.Compile(logMessage)}}), $false)
                    }
                } catch {
                    [PowerShellLsp.Debugging.DebugSession]::ReportLogpoint($Host, {{pipe}}, $_.Exception.Message, $true)
                }
                """;
        }
        return $$"""
            try {
                if ({{predicate}}) { break }
            } catch {
                [PowerShellLsp.Debugging.DebugSession]::ReportBreakpointWarning($Host, $_.Exception.Message)
                break
            }
            """;
    }

    private void Record(string path, DebugBreakpoint point, int id)
    {
        if (!files.TryGetValue(path, out var points))
            files.Add(path, points = []);
        points.Add(point, id);
    }

    internal void ReplaceStopped(Debugger debugger, string path, DebugBreakpoint[] requested, string? logpointPipe)
    {
        var live = LiveIds(debugger);
        Replace(path, requested, live.Contains,
            add => Install(path, add, (command, output) => Invoke(debugger, command, output), logpointPipe: logpointPipe),
            ids => RemoveIds(debugger, ids));
    }

    internal void ReplaceLocal(Debugger debugger, string path, DebugBreakpoint[] requested)
    {
        var live = debugger.GetBreakpoints().ToDictionary(static point => point.Id);
        Replace(path, requested, live.ContainsKey,
            add => InstallLocal(debugger, path, add),
            ids =>
            {
                foreach (var id in ids)
                    debugger.RemoveBreakpoint(live[id]);
            });
    }

    private void Replace(string path, DebugBreakpoint[] requested, Func<int, bool> isLive,
        Action<DebugBreakpoint[]> install, Action<int[]> removeIds)
    {
        if (files.TryGetValue(path, out var points))
        {
            foreach (var missing in points.Where(point => !isLive(point.Value)).Select(static point => point.Key).ToArray())
                points.Remove(missing);
        }

        var wanted = requested.ToHashSet();
        install(wanted.Where(point => points is null || !points.ContainsKey(point)).ToArray());

        if (files.TryGetValue(path, out points))
        {
            var remove = points.Keys.Where(point => !wanted.Contains(point)).ToArray();
            removeIds(remove.Select(point => points[point]).ToArray());
            foreach (var point in remove)
                points.Remove(point);
            if (points.Count == 0)
                files.Remove(path);
        }
    }

    internal void RemoveAllStopped(Debugger debugger)
    {
        int[] ids = AllIds();
        if (ids.Length == 0)
            return;
        var live = LiveIds(debugger);
        RemoveIds(debugger, ids.Where(live.Contains).ToArray());
        files.Clear();
    }

    private static HashSet<int> LiveIds(Debugger debugger)
    {
        using var output = new PSDataCollection<PSObject>();
        Invoke(debugger, new PSCommand().AddCommand("Microsoft.PowerShell.Utility\\Get-PSBreakpoint")
            .AddParameter("ErrorAction", ActionPreference.Stop), output);
        return output.Select(static point => point.Properties["Id"]?.Value).OfType<int>().ToHashSet();
    }

    private static void RemoveIds(Debugger debugger, int[] ids)
    {
        if (ids.Length == 0)
            return;
        using var output = new PSDataCollection<PSObject>();
        Invoke(debugger, new PSCommand().AddCommand("Microsoft.PowerShell.Utility\\Remove-PSBreakpoint")
            .AddParameter("Id", ids).AddParameter("ErrorAction", ActionPreference.Stop), output);
    }

    private static void Invoke(Debugger debugger, PSCommand command, PSDataCollection<PSObject> output)
    {
        debugger.ProcessCommand(command, output);
        if (output.Select(static item => item.BaseObject).OfType<ErrorRecord>().FirstOrDefault() is { } error)
            throw new RuntimeException(error.Exception.Message);
    }
}
