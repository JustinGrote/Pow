using System.Management.Automation;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

internal sealed class OwnedCommandBreakpoints
{
    private readonly Dictionary<DebugFunctionBreakpoint, int> points = [];

    internal void ReplaceLocal(Debugger debugger, DebugFunctionBreakpoint[] requested)
    {
        var live = debugger.GetBreakpoints().OfType<CommandBreakpoint>().ToDictionary(static point => point.Id);
        foreach (var missing in points.Where(point => !live.ContainsKey(point.Value)).Select(static point => point.Key).ToArray())
            points.Remove(missing);

        var wanted = requested.Select(static point => point with { Name = point.Name.ToUpperInvariant() }).ToHashSet();
        foreach (var point in wanted.Where(point => !points.ContainsKey(point)))
        {
            var action = OwnedLineBreakpoints.ActionText(point.Condition, point.HitCount, logMessage: null, logpointPipe: null);
            points.Add(point, debugger.SetCommandBreakpoint(point.Name, action is null ? null : ScriptBlock.Create(action), null).Id);
        }

        foreach (var point in points.Where(point => !wanted.Contains(point.Key)).ToArray())
        {
            if (!debugger.RemoveBreakpoint(live[point.Value]))
                throw new InvalidOperationException("PowerShell did not remove a function breakpoint.");
            points.Remove(point.Key);
        }
    }
}
