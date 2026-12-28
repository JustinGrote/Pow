using System.Management.Automation;
using System.Management.Automation.Host;
using System.Management.Automation.Runspaces;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

internal sealed class SharedTerminalDebugger : IDisposable
{
    private readonly Runspace remote;
    private readonly OwnedLineBreakpoints breakpoints;
    private readonly LogpointOutput logpointOutput;
    private PowerShell? monitoring;
    private EventHandler<PSInvocationStateChangedEventArgs>? monitorStateChanged;

    internal string LogpointPipe => logpointOutput.PipeName;

    internal SharedTerminalDebugger(string endpoint, PSHost host, OwnedLineBreakpoints breakpoints, Action<DebugNotification> report)
    {
        if (!DebugProtocol.IsTerminalPipeName(endpoint))
            throw new ArgumentException("Expected an owned PowerShell terminal endpoint.");

        this.breakpoints = breakpoints;
        var connection = new NamedPipeConnectionInfo(endpoint) { OpenTimeout = 2_000 };
        remote = RunspaceFactory.CreateRunspace(connection, host, TypeTable.LoadDefaultTypeFiles());
        try
        {
            remote.Open();
            remote.Debugger.SetDebugMode(DebugModes.LocalScript | DebugModes.RemoteScript);
            logpointOutput = new(report);
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            remote.Dispose();
            throw;
        }
    }

    internal void Start(IEnumerable<KeyValuePair<string, DebugBreakpoint[]>> configured, EventHandler<DebuggerStopEventArgs> stopped,
        Action<bool> ended)
    {
        foreach (var (file, points) in configured)
        {
            breakpoints.Install(file, points, (command, output) =>
            {
                using var setting = PowerShell.Create();
                setting.Runspace = remote;
                setting.Commands = command;
                setting.Invoke<PSObject>(null, output);
            }, attach: true, logpointPipe: LogpointPipe);
        }

        remote.Debugger.DebuggerStop += stopped;
        monitoring = PowerShell.Create();
        monitoring.Runspace = remote;
        monitorStateChanged = (_, args) =>
        {
            if (args.InvocationStateInfo.State is PSInvocationState.Completed or PSInvocationState.Failed or PSInvocationState.Stopped)
                ended(args.InvocationStateInfo.State == PSInvocationState.Failed);
        };
        monitoring.InvocationStateChanged += monitorStateChanged;
        monitoring.AddCommand("Microsoft.PowerShell.Utility\\Debug-Runspace").AddParameter("Id", 1)
            .AddParameter("ErrorAction", ActionPreference.Stop);
        monitoring.BeginInvoke();
    }

    internal void Pause()
    {
        if (monitoring?.InvocationStateInfo.State != PSInvocationState.Running)
            throw new InvalidOperationException("The terminal debugger is not running.");
        remote.Debugger.SetDebuggerStepMode(true);
    }

    internal void RemoveStoppedBreakpoints(Debugger debugger)
    {
        try
        {
            breakpoints.RemoveAllStopped(debugger);
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not remove debug breakpoints while paused; retrying on detach ({ex.GetType().Name}).");
        }
    }

    public void Dispose()
    {
        using (logpointOutput)
        using (remote)
        {
            if (monitoring is not null)
            {
                monitoring.InvocationStateChanged -= monitorStateChanged;
                using (monitoring)
                    monitoring.Stop();
            }
            var ids = breakpoints.AllIds();
            if (ids.Length == 0 || remote.RunspaceStateInfo.State != RunspaceState.Opened)
                return;

            using var cleanup = PowerShell.Create();
            cleanup.Runspace = remote;
            cleanup.AddScript("""
                param($ids)
                $runspace = Microsoft.PowerShell.Utility\Get-Runspace -Id 1 -ErrorAction Stop
                $owned = @(Microsoft.PowerShell.Utility\Get-PSBreakpoint -Runspace $runspace -ErrorAction Stop |
                    Microsoft.PowerShell.Core\Where-Object { $_.Id -in $ids })
                if ($owned.Count -gt 0) {
                    Microsoft.PowerShell.Utility\Remove-PSBreakpoint -Id $owned.Id -Runspace $runspace -ErrorAction Stop
                }
                """).AddArgument(ids).Invoke();
        }
    }
}
