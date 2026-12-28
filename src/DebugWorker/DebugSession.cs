using System.Management.Automation;
using System.Management.Automation.Host;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

public sealed class DebugSession
{
    private const int BreakpointCheckpointTimeoutMilliseconds = 1500;
    private const int MaximumArrayChildren = 256;
    private const int MaximumArrayReferences = 256;
    private static DebugSession? workerSession;
    private readonly Stream output;
    private readonly PSHost host;
    private readonly object state = new();
    private readonly object writeLock = new();
    private readonly Dictionary<string, DebugBreakpoint[]> configured = new(OwnedLineBreakpoints.PathComparer);
    private readonly OwnedLineBreakpoints breakpoints = new();
    private readonly OwnedCommandBreakpoints functionBreakpoints = new();
    private DebugFunctionBreakpoint[] configuredFunctions = [];
    private string? script;
    private string[]? scriptArguments;
    private bool noDebug;
    private Runspace? launchRunspace;
    private PowerShell? launchPipeline;
    private bool launchEnded;
    private readonly string breakpointCheckpointEvent = $"PowerShellLsp.Debugger.{Guid.NewGuid():N}";
    private bool breakpointCheckpointQueued;
    private PendingBreakpointUpdate? pendingBreakpointUpdate;
    private SharedTerminalDebugger? terminal;
    private bool running;
    private bool disconnecting;
    private bool pauseRequested;
    private DebuggerResumeAction? resume;
    private StoppedFrame[]? stopped;
    private readonly Dictionary<Array, int> arrayReferences = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, Array> referencedArrays = [];
    // Keep array handles apart from frame IDs and never recycle them between stops.
    private int lastArrayReference = 1 << 30;
    private (DebugCommand Request, DebugNotification? BreakpointResponse)? pendingStoppedCommand;
    private bool stoppedCommandRunning;
    private Timer? evaluationDeadline;
    private bool evaluationTimedOut;

    private DebugSession(Stream output, PSHost host)
    {
        this.output = output;
        this.host = host;
    }

    public static void Run(Stream input, Stream output, PSHost host)
    {
        var session = new DebugSession(output, host);
        Volatile.Write(ref workerSession, session);
        try
        {
            while (DebugProtocol.ReadCommand(input) is { } command)
            {
                if (!session.Handle(command))
                {
                    session.Reply(command, session.DetachTerminal());
                    return;
                }
            }
        }
        finally
        {
            Volatile.Write(ref workerSession, null);
            if (session.DetachTerminal() is { } error)
                Console.Error.WriteLine(error);
        }
    }

    public static void ReportBreakpointWarning(PSHost host, string error)
    {
        var warning = $"PowerShell breakpoint condition failed: {error[..Math.Min(error.Length, 1024)]}";
        // Breakpoint actions can discard pipeline streams; report directly to the owning host.
        if (Volatile.Read(ref workerSession) is { } session)
            session.Write(new(0, "output", Output: $"{warning}\n"));
        else
            host.UI.WriteWarningLine(warning);
    }

    public static string FormatLogpointValue(object? value) => Display(value);

    public static void ReportLogpoint(PSHost host, string? pipe, string message, bool failed)
    {
        if (failed)
            message = $"PowerShell logpoint evaluation failed: {message[..Math.Min(message.Length, 1024)]}";
        var notice = new DebugNotification(0, "output", Output: $"{message}\n");
        if (!string.IsNullOrEmpty(pipe))
        {
            if (!LogpointOutput.TrySend(pipe, notice))
                host.UI.WriteWarningLine($"Could not send PowerShell logpoint output to the debugger: {message}");
        }
        else if (Volatile.Read(ref workerSession) is { } session)
            session.Write(notice);
    }

    private string? DetachTerminal()
    {
        SharedTerminalDebugger? attached;
        lock (state)
        {
            attached = terminal;
            terminal = null;
            if (attached is null)
                return null;

            disconnecting = true;
            resume = DebuggerResumeAction.Continue;
            AbortStoppedCommand();
            Monitor.PulseAll(state);
            while (stopped is not null)
                Monitor.Wait(state);
        }

        try
        {
            attached.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException)
        {
            return $"Could not cleanly detach from the PowerShell terminal ({ex.GetType().Name}).";
        }
    }

    private bool Handle(DebugCommand request)
    {
        lock (state)
        {
            switch (request.Name)
            {
                case "launch" when script is null && terminal is null &&
                    request.Path is { } path && Path.IsPathFullyQualified(path) && File.Exists(path):
                    script = path;
                    scriptArguments = request.Arguments;
                    noDebug = request.NoDebug;
                    Reply(request);
                    Write(new(0, "initialized"));
                    break;
                case "launch":
                    Reply(request, "Launch requires an existing absolute script path and a new debug session.");
                    break;
                case "attach" when script is null && terminal is null && request.TerminalPipe is { } name:
                    try
                    {
                        terminal = new(name, host, breakpoints, Write);
                        Reply(request);
                        Write(new(0, "initialized"));
                    }
                    catch (Exception ex) when (ex is RuntimeException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
                    {
                        Reply(request, $"Could not attach to the PowerShell shared terminal ({ex.GetType().Name}).");
                    }
                    break;
                case "setBreakpoints" when script is not null || terminal is not null:
                    SetBreakpoints(request);
                    break;
                case "setFunctionBreakpoints" when terminal is not null:
                    Reply(request, DebugProtocol.FunctionBreakpointsStandaloneError);
                    break;
                case "setFunctionBreakpoints" when script is not null:
                    SetFunctionBreakpoints(request);
                    break;
                case "configurationDone" when script is not null && !running:
                    running = true;
                    _ = Task.Run(() => Execute(request, script, scriptArguments));
                    break;
                case "configurationDone" when terminal is not null && !running:
                    try
                    {
                        var attached = terminal;
                        attached.Start(configured,
                            (sender, args) => OnStop((Debugger)sender!, args, attached),
                            EndSharedDebugging);
                        running = true;
                        Reply(request);
                    }
                    catch (Exception ex) when (ex is RuntimeException or InvalidOperationException)
                    {
                        Reply(request, $"Could not configure shared PowerShell debugging ({ex.GetType().Name}).");
                    }
                    break;
                case "stackTrace" when stopped is not null && resume is null:
                    int stackStart = Math.Min(request.StackStartFrame, stopped.Length);
                    int remainingFrames = stopped.Length - stackStart;
                    int frameCount = request.StackLevels == 0 ? remainingFrames : Math.Min(request.StackLevels, remainingFrames);
                    var stackFrames = new DebugFrame[frameCount];
                    for (int i = 0; i < stackFrames.Length; i++)
                        stackFrames[i] = stopped[stackStart + i].Frame;
                    Write(new(request.Id, request.Name, Frames: stackFrames, TotalFrames: stopped.Length));
                    break;
                case "variables" when stopped is not null && resume is null && request.Reference > 0 && request.Reference <= stopped.Length:
                    Write(new(request.Id, request.Name, Variables: stopped[request.Reference - 1].Variables));
                    break;
                case "variables" when stopped is not null && resume is null && referencedArrays.TryGetValue(request.Reference, out var array):
                    int start = Math.Min(request.VariableStart, array.Length);
                    int limit = request.VariableCount == 0 ? MaximumArrayChildren : Math.Min(request.VariableCount, MaximumArrayChildren);
                    DebugVariable[] children = request.NamedVariablesOnly ? [] : new DebugVariable[Math.Min(array.Length - start, limit)];
                    for (int i = 0; i < children.Length; i++)
                    {
                        int index = start + i;
                        children[i] = DescribeVariable($"[{index}]", array.GetValue(index));
                    }
                    Write(new(request.Id, request.Name, Variables: children));
                    break;
                case "evaluate" when request.Expression is not null:
                    if (stopped is not { Length: > 0 } || resume is not null || request.Reference != 1)
                        Reply(request, "Stop in the top PowerShell stack frame before using the Debug Console.");
                    else
                        QueueStoppedCommand(request);
                    break;
                case "evaluate" when stopped is not null && resume is null && request.Reference > 0 && request.Reference <= stopped.Length:
                    var variable = Array.Find(stopped[request.Reference - 1].Variables,
                        value => StringComparer.OrdinalIgnoreCase.Equals(value.Name, request.Variable));
                    if (variable is not null)
                        Write(new(request.Id, request.Name, Result: variable.Value, VariablesReference: variable.VariablesReference,
                            IndexedVariables: variable.IndexedVariables));
                    else
                        Reply(request, "The variable is not available in this stack frame.");
                    break;
                case "pause" when noDebug:
                    Reply(request, "Pause is unavailable when running without debugging.");
                    break;
                case "pause" when stopped is null && !disconnecting:
                    try
                    {
                        if (launchRunspace is not null)
                            launchRunspace.Debugger.SetDebuggerStepMode(true);
                        else if (terminal is not null && running)
                            terminal.Pause();
                        else
                        {
                            Reply(request, "No PowerShell script is running.");
                            break;
                        }
                        pauseRequested = true;
                        Reply(request);
                    }
                    catch (Exception ex) when (ex is RuntimeException or InvalidOperationException)
                    {
                        Reply(request, $"Could not pause PowerShell ({ex.GetType().Name}).");
                    }
                    break;
                case "continue" or "next" or "stepIn" or "stepOut" when stopped is not null && resume is null:
                    if (pendingStoppedCommand is not null || stoppedCommandRunning)
                    {
                        Reply(request, "Wait for the current PowerShell debugger operation before resuming.");
                        break;
                    }
                    resume = request.Name switch
                    {
                        "next" => DebuggerResumeAction.StepOver,
                        "stepIn" => DebuggerResumeAction.StepInto,
                        "stepOut" => DebuggerResumeAction.StepOut,
                        _ => DebuggerResumeAction.Continue,
                    };
                    Reply(request);
                    Monitor.PulseAll(state);
                    break;
                case "disconnect":
                    disconnecting = true;
                    resume = terminal is null ? DebuggerResumeAction.Stop : DebuggerResumeAction.Continue;
                    CancelBreakpointUpdate("PowerShell debugging is disconnecting.");
                    AbortStoppedCommand();
                    Monitor.PulseAll(state);
                    return false;
                default:
                    Reply(request, $"'{request.Name}' is not available in the current debug state.");
                    break;
            }
        }

        return true;
    }

    private void SetBreakpoints(DebugCommand request)
    {
        bool checkSource = terminal is null && !noDebug;
        if (request.Path is not { } path || !Path.IsPathFullyQualified(path) || path.Contains('\0') ||
            request.Breakpoints is not { } requested || requested.Any(static point => point.Line <= 0) ||
            (requested.Length != 0 && (!IsScriptFile(path) || (!checkSource && !File.Exists(path)))))
        {
            Reply(request, "Line breakpoints require an absolute path to a saved PowerShell script or module and positive line numbers.");
            return;
        }

        try
        {
            path = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            Reply(request, $"Invalid PowerShell breakpoint path: {ex.Message}");
            return;
        }
        int? lastSourceLine = null;
        if (checkSource && requested.Length != 0)
        {
            try
            {
                lastSourceLine = FindSourceEnd(path, requested.Max(static point => point.Line));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Reply(request, $"Could not read the saved PowerShell breakpoint source: {ex.Message}");
                return;
            }
        }

        var valid = lastSourceLine is { } last ? requested.Where(point => point.Line <= last).ToArray() : requested;
        foreach (var condition in valid.Select(static point => point.Condition).OfType<string>().Distinct())
        {
            if (ExpressionError(condition, "A breakpoint condition", out _) is { } error)
            {
                Reply(request, error);
                return;
            }
        }
        try
        {
            foreach (var message in valid.Select(static point => point.LogMessage).OfType<string>().Distinct())
                LogpointTemplate.Compile(message);
        }
        catch (InvalidDataException ex)
        {
            Reply(request, ex.Message);
            return;
        }
        var response = new DebugNotification(request.Id, request.Name, Lines: requested.Select(static point => point.Line).ToArray(),
            BreakpointsIgnored: noDebug, LastBreakpointSourceLine: lastSourceLine);
        request = request with { Path = path, Breakpoints = valid };
        if (noDebug)
            Write(response);
        else if (!running)
        {
            if (valid.Length == 0)
                configured.Remove(path);
            else
                configured[path] = valid.Distinct().ToArray();
            Write(response);
        }
        else if (stopped is null || resume is not null)
        {
            if (terminal is not null)
                Reply(request, "Running breakpoint updates are unavailable for PowerShell terminal attach. Pause the script first.");
            else if (launchEnded || disconnecting)
                Reply(request, "No PowerShell script is running.");
            else
                QueueBreakpointUpdate(request, response);
        }
        else
        {
            QueueStoppedCommand(request, response);
        }
    }

    private static int? FindSourceEnd(string path, int highestRequestedLine)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(source);
        int lines = 0;
        // A trailing newline does not create another saved line. Read at most the first character of the highest line.
        for (int character; (character = reader.Read()) != -1;)
        {
            if (++lines == highestRequestedLine)
                return null;
            while (character is not ('\r' or '\n' or -1))
                character = reader.Read();
            if (character == '\r' && reader.Peek() == '\n')
                reader.Read();
        }
        return lines;
    }

    private void SetFunctionBreakpoints(DebugCommand request)
    {
        if (request.FunctionBreakpoints is not { Length: <= DebugProtocol.MaximumFunctionBreakpoints } requested)
        {
            Reply(request, $"Specify an array of at most {DebugProtocol.MaximumFunctionBreakpoints} function breakpoints.");
            return;
        }
        if (requested.Any(static point => point is null || !DebugProtocol.IsFunctionBreakpointName(point.Name)))
        {
            Reply(request, DebugProtocol.FunctionBreakpointNameError);
            return;
        }
        if (requested.Any(static point => point.HitCount is <= 0))
        {
            Reply(request, "A breakpoint hit count must be a positive whole number.");
            return;
        }
        foreach (var condition in requested.Select(static point => point.Condition).OfType<string>().Distinct())
        {
            if (ExpressionError(condition, "A breakpoint condition", out _) is { } error)
            {
                Reply(request, error);
                return;
            }
        }

        if (noDebug)
            Write(FunctionBreakpointResponse(request) with { BreakpointsIgnored = true });
        else if (!running)
        {
            configuredFunctions = requested;
            Write(FunctionBreakpointResponse(request));
        }
        else if (launchEnded || disconnecting)
            Reply(request, "No PowerShell script is running.");
        else if (stopped is null || resume is not null)
            Reply(request, "Pause the PowerShell script before changing function breakpoints.");
        else
            QueueStoppedCommand(request);
    }

    private static DebugNotification FunctionBreakpointResponse(DebugCommand request) =>
        new(request.Id, request.Name, FunctionBreakpointCount: request.FunctionBreakpoints!.Length);

    private static bool IsScriptFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".psm1", StringComparison.OrdinalIgnoreCase);
    }

    private void QueueStoppedCommand(DebugCommand request, DebugNotification? breakpointResponse = null)
    {
        if (pendingStoppedCommand is not null || stoppedCommandRunning)
        {
            Reply(request, "Another PowerShell debugger operation is already in progress.");
            return;
        }
        pendingStoppedCommand = (request, breakpointResponse);
        Monitor.PulseAll(state);
    }

    private void QueueBreakpointUpdate(DebugCommand request, DebugNotification response)
    {
        if (pendingBreakpointUpdate is { } pending)
        {
            if (!OwnedLineBreakpoints.PathComparer.Equals(pending.Request.Path, request.Path))
            {
                Reply(request, "Another running PowerShell breakpoint update is already pending.");
                return;
            }
            CancelBreakpointUpdate("A newer breakpoint update superseded this request.");
        }

        var update = new PendingBreakpointUpdate(request, response);
        pendingBreakpointUpdate = update;
        update.Deadline = new(_ =>
        {
            lock (state)
            {
                if (ReferenceEquals(pendingBreakpointUpdate, update))
                    CancelBreakpointUpdate("PowerShell did not reach a breakpoint-update checkpoint in time. No breakpoints were changed.");
            }
        }, null, BreakpointCheckpointTimeoutMilliseconds, Timeout.Infinite);
        ScheduleBreakpointCheckpoint();
    }

    private void ScheduleBreakpointCheckpoint()
    {
        if (launchRunspace is null || launchPipeline?.InvocationStateInfo.State != PSInvocationState.Running ||
            breakpointCheckpointQueued || pendingBreakpointUpdate is null)
            return;

        // A public event with a script action is queued for processing by the local engine.
        // A debugger step would instead skip all breakpoint actions at the resulting stop.
        breakpointCheckpointQueued = true;
        launchRunspace.Events.GenerateEvent(breakpointCheckpointEvent, null, [new Action(ApplyBreakpointCheckpoint)], null);
    }

    private PendingBreakpointUpdate? TakeBreakpointUpdate()
    {
        var update = pendingBreakpointUpdate;
        pendingBreakpointUpdate = null;
        update?.Deadline?.Dispose();
        return update;
    }

    private void CancelBreakpointUpdate(string error)
    {
        if (TakeBreakpointUpdate() is { } update)
            Reply(update.Request, error);
    }

    private void ApplyBreakpointCheckpoint()
    {
        lock (state)
        {
            breakpointCheckpointQueued = false;
            if (launchRunspace is { } runspace && !disconnecting &&
                launchPipeline?.InvocationStateInfo.State == PSInvocationState.Running &&
                TakeBreakpointUpdate() is { } update)
            {
                try
                {
                    breakpoints.ReplaceLocal(runspace.Debugger, update.Request.Path!, update.Request.Breakpoints!);
                    Write(update.Response);
                }
                catch (Exception ex) when (ex is RuntimeException or InvalidOperationException)
                {
                    Reply(update.Request, $"Could not update PowerShell breakpoints: {ex.Message}");
                }
            }
        }
    }

    private void Execute(DebugCommand configuration, string path, string[]? arguments)
    {
        bool configuredLaunch = false;
        try
        {
            using var runspace = RunspaceFactory.CreateRunspace();
            runspace.Open();
            runspace.SessionStateProxy.Path.SetLocation(Path.GetDirectoryName(path)!);

            using var pipeline = PowerShell.Create();
            pipeline.Runspace = runspace;
            if (noDebug)
                runspace.Debugger.SetDebugMode(DebugModes.None);
            else
                ConfigureLaunchDebugger(runspace, pipeline);
            pipeline.AddCommand(path);
            foreach (var argument in arguments ?? [])
                pipeline.AddArgument(argument);
            lock (state)
            {
                launchRunspace = runspace;
                launchPipeline = pipeline;
                ScheduleBreakpointCheckpoint();
                Reply(configuration);
                configuredLaunch = true;
            }
            try
            {
                foreach (var result in pipeline.Invoke())
                    Write(new(0, "output", Output: $"{result}\n"));
            }
            finally
            {
                lock (state)
                {
                    launchRunspace = null;
                    launchPipeline = null;
                    launchEnded = true;
                    CancelBreakpointUpdate("The PowerShell script finished before reaching a breakpoint-update checkpoint.");
                }
            }
            foreach (var error in pipeline.Streams.Error)
                Write(new(0, "output", Output: $"{error}\n"));
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException or ArgumentException)
        {
            if (configuredLaunch)
                Write(new(0, "output", Output: $"{ex.Message}\n"));
            else
                Reply(configuration, $"Could not configure PowerShell debugging: {ex.Message}");
        }
        finally
        {
            lock (state)
            {
                launchEnded = true;
                CancelBreakpointUpdate("The PowerShell script finished before reaching a breakpoint-update checkpoint.");
                if (!disconnecting)
                    Write(new(0, "terminated"));
            }
        }
    }

    private void ConfigureLaunchDebugger(Runspace runspace, PowerShell pipeline)
    {
        var debugger = runspace.Debugger;
        debugger.SetDebugMode(DebugModes.LocalScript);
        debugger.DebuggerStop += (_, args) => OnStop(debugger, args);
        // Keep this to one hidden statement so it adds no step or breakpoint location.
        var checkpoint = ScriptBlock.Create("param($callback) $callback.Invoke()");
        checkpoint.DebuggerHidden = true;
        runspace.Events.SubscribeEvent(null, null, breakpointCheckpointEvent, null, checkpoint, true, false);
        foreach (var (file, points) in configured)
            breakpoints.InstallLocal(debugger, file, points);
        if (configuredFunctions.Length > 0)
            functionBreakpoints.ReplaceLocal(debugger, configuredFunctions);
        pipeline.InvocationStateChanged += (_, args) =>
        {
            if (args.InvocationStateInfo.State == PSInvocationState.Running)
            {
                lock (state)
                    ScheduleBreakpointCheckpoint();
            }
        };
    }

    private void OnStop(Debugger debugger, DebuggerStopEventArgs args, SharedTerminalDebugger? attached = null)
    {
        lock (state)
        {
            if (disconnecting)
            {
                args.ResumeAction = attached is null ? DebuggerResumeAction.Stop : DebuggerResumeAction.Continue;
                return;
            }

            bool commandStop = attached is null && args.Breakpoints.Any(static point => point is CommandBreakpoint);
            using var visibleVariables = new PSDataCollection<PSObject>();
            debugger.ProcessCommand(new PSCommand().AddCommand("Microsoft.PowerShell.Utility\\Get-Variable"), visibleVariables);
            var frames = attached is not null ? GetSharedFrames(debugger, visibleVariables) :
                debugger.GetCallStack().Select((frame, i) =>
                {
                    // PowerShell has entered the function frame but not its body. Show the invocation site without changing its scope.
                    var caller = commandStop && i == 0 && args.InvocationInfo.MyCommand is FunctionInfo function &&
                        frame.InvocationInfo is { ScriptName.Length: > 0, ScriptLineNumber: > 0 } invocation &&
                        ReferenceEquals(invocation.MyCommand, function) ? invocation : null;
                    return new StoppedFrame(new(i + 1, frame.FunctionName ?? "<script>", caller?.ScriptName ?? frame.ScriptName ?? "",
                        caller?.ScriptLineNumber ?? Math.Max(1, frame.ScriptLineNumber)),
                        (i == 0 ? visibleVariables.Select(static item => item.BaseObject).OfType<PSVariable>() : frame.GetFrameVariables().Values)
                            .OrderBy(static variable => variable.Name, StringComparer.OrdinalIgnoreCase)
                            .Take(256)
                            .Select(variable => DescribeVariable(variable.Name, variable.Value))
                            .ToArray());
                }).ToArray();

            // PowerShell remoting can omit the breakpoint list.
            bool sharedUnclassified = attached is not null && !pauseRequested && resume is null or DebuggerResumeAction.Continue;
            bool hitBreakpoint = args.Breakpoints.Any(point => !breakpoints.IsLogpoint(point.Id)) ||
                (sharedUnclassified && frames.FirstOrDefault()?.Frame is { } frame &&
                    breakpoints.ContainsStoppingBreakpoint(frame.Path, frame.Line));
            var reason = commandStop ? "function breakpoint" : hitBreakpoint ? "breakpoint" : pauseRequested || sharedUnclassified ? "pause" : "step";
            pauseRequested = false;
            resume = null;
            if (attached is null && TakeBreakpointUpdate() is { } update)
                Write(ReplaceBreakpoints(update.Request, update.Response, debugger, logpointPipe: null));
            Write(new(0, reason));
            stopped = frames;
        }

        try
        {
            ProcessStoppedCommands(debugger, attached?.LogpointPipe);
        }
        finally
        {
            lock (state)
            {
                try
                {
                    if (disconnecting)
                        attached?.RemoveStoppedBreakpoints(debugger);
                }
                finally
                {
                    args.ResumeAction = resume ?? DebuggerResumeAction.Continue;
                    stopped = null;
                    arrayReferences.Clear();
                    referencedArrays.Clear();
                    Monitor.PulseAll(state);
                }
            }
        }
    }

    private void AbortStoppedCommand()
    {
        if (pendingStoppedCommand is { } queued)
        {
            pendingStoppedCommand = null;
            Reply(queued.Request, "PowerShell debugging is disconnecting.");
        }
        evaluationDeadline?.Change(0, 100);
    }

    private void ProcessStoppedCommands(Debugger debugger, string? logpointPipe)
    {
        while (true)
        {
            DebugCommand request;
            DebugNotification? breakpointResponse;
            Timer? deadline = null;
            lock (state)
            {
                while (resume is null && pendingStoppedCommand is null)
                    Monitor.Wait(state);
                if (resume is not null)
                    return;
                (request, breakpointResponse) = pendingStoppedCommand!.Value;
                pendingStoppedCommand = null;
                stoppedCommandRunning = true;
                evaluationTimedOut = false;
                if (request.Name == "evaluate")
                {
                    // Retry a stop that races with creation of the nested PowerShell pipeline.
                    deadline = evaluationDeadline = new(_ => InterruptEvaluation(debugger), null, 5000, 100);
                }
            }

            DebugNotification? response = null;
            try
            {
                response = request.Name switch
                {
                    "setBreakpoints" => ReplaceBreakpoints(request, breakpointResponse!, debugger, logpointPipe),
                    "setFunctionBreakpoints" => ReplaceFunctionBreakpoints(request, debugger),
                    _ => EvaluateExpression(request, debugger),
                };
            }
            finally
            {
                if (deadline is not null)
                    deadline.DisposeAsync().AsTask().GetAwaiter().GetResult();
                lock (state)
                {
                    evaluationDeadline = null;
                    stoppedCommandRunning = false;
                    if (disconnecting)
                        Reply(request, "PowerShell debugging is disconnecting.");
                    else if (evaluationTimedOut)
                        Reply(request, "PowerShell evaluation exceeded its five-second deadline.");
                    else if (response is not null)
                        Write(response);
                }
            }
        }
    }

    private DebugNotification ReplaceBreakpoints(DebugCommand request, DebugNotification response, Debugger debugger, string? logpointPipe)
    {
        try
        {
            breakpoints.ReplaceStopped(debugger, request.Path!, request.Breakpoints!, logpointPipe);
            return response;
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException)
        {
            return new(request.Id, request.Name, Error: $"Could not update PowerShell breakpoints: {ex.Message}");
        }
    }

    private DebugNotification ReplaceFunctionBreakpoints(DebugCommand request, Debugger debugger)
    {
        try
        {
            functionBreakpoints.ReplaceLocal(debugger, request.FunctionBreakpoints!);
            return FunctionBreakpointResponse(request);
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException or ArgumentException)
        {
            return new(request.Id, request.Name, Error: $"Could not update PowerShell function breakpoints: {ex.Message}");
        }
    }

    private void InterruptEvaluation(Debugger debugger)
    {
        lock (state)
        {
            if (!disconnecting)
                evaluationTimedOut = true;
        }
        try
        {
            debugger.StopProcessCommand();
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not interrupt PowerShell evaluation ({ex.GetType().Name}).");
        }
    }

    private static DebugNotification EvaluateExpression(DebugCommand request, Debugger debugger)
    {
        DebugNotification Failure(string message) => new(request.Id, request.Name, Error: message);
        if (ExpressionError(request.Expression, "The Debug Console", out _) is { } invalid)
            return Failure(invalid);

        try
        {
            using var output = new PSDataCollection<PSObject>();
            debugger.ProcessCommand(new PSCommand().AddScript($",({request.Expression}\n)"), output);
            var failure = output.Select(static item => item.BaseObject).OfType<ErrorRecord>().FirstOrDefault();
            return failure is not null ? Failure(failure.Exception.Message) :
                new(request.Id, request.Name, Result: Display(output.FirstOrDefault()));
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException)
        {
            return Failure(ex.Message);
        }
    }

    internal static string? ExpressionError(string? expression, string feature, out string expressionText)
    {
        expressionText = "";
        if (expression is not { Length: > 0 and <= DebugProtocol.MaximumExpressionLength })
            return $"{feature} requires a nonempty expression of up to 4096 characters.";

        var ast = Parser.ParseInput(expression, out _, out var errors);
        if (errors.Length != 0)
            return errors[0].Message;
        if (ast.ParamBlock is not null || ast.UsingStatements.Count > 0 || ast.ScriptRequirements is not null || ast.BeginBlock is not null ||
            ast.ProcessBlock is not null || ast.DynamicParamBlock is not null || ast.CleanBlock is not null ||
            ast.EndBlock is not { Unnamed: true, Statements: [PipelineAst { Background: false, PipelineElements: [CommandExpressionAst command] }] } ||
            ast.EndBlock.Traps is { Count: > 0 } ||
            command.Find(static node => !SupportedExpressionNode(node), searchNestedScriptBlocks: true) is not null)
            return $"{feature} supports expressions, not commands, assignments, or method calls.";
        expressionText = command.Extent.Text;
        return null;
    }

    private static bool SupportedExpressionNode(Ast node) => node switch
    {
        CommandExpressionAst { Redirections.Count: 0 } or PipelineAst { Background: false, PipelineElements.Count: 1 } or
            ConstantExpressionAst or ExpandableStringExpressionAst or VariableExpressionAst { Splatted: false } or
            ParenExpressionAst or IndexExpressionAst or ArrayLiteralAst => true,
        UnaryExpressionAst unary => unary.TokenKind is TokenKind.Plus or TokenKind.Minus or TokenKind.Not or TokenKind.Exclaim or TokenKind.Bnot,
        BinaryExpressionAst binary => binary.Operator is TokenKind.Plus or TokenKind.Minus or TokenKind.Multiply or TokenKind.Divide or TokenKind.Rem
            or TokenKind.And or TokenKind.Or or TokenKind.Xor or TokenKind.Ieq or TokenKind.Ine or TokenKind.Ilt or TokenKind.Ile or TokenKind.Igt or TokenKind.Ige
            or TokenKind.Ceq or TokenKind.Cne or TokenKind.Clt or TokenKind.Cle or TokenKind.Cgt or TokenKind.Cge,
        _ => false,
    };

    private void EndSharedDebugging(bool failed)
    {
        lock (state)
        {
            if (disconnecting)
                return;
            if (failed)
                Write(new(0, "output", Output: "The PowerShell shared-terminal debug connection closed unexpectedly.\n"));
            Write(new(0, "terminated"));
        }
    }

    private static StoppedFrame[] GetSharedFrames(Debugger debugger, PSDataCollection<PSObject> visibleVariables)
    {
        using var stack = new PSDataCollection<PSObject>();
        debugger.ProcessCommand(new PSCommand().AddCommand("Microsoft.PowerShell.Utility\\Get-PSCallStack"), stack);
        var variables = visibleVariables.Where(static item => item.Properties["Name"]?.Value is string)
            .Select(static item => new DebugVariable((string)item.Properties["Name"].Value,
                Display(item.Properties["Value"]?.Value)))
            .OrderBy(static variable => variable.Name, StringComparer.OrdinalIgnoreCase)
            .Take(256)
            .ToArray();
        return stack.Select((frame, index) => new StoppedFrame(new(index + 1,
            frame.Properties["FunctionName"]?.Value as string ?? "<script>",
            frame.Properties["ScriptName"]?.Value as string ?? "",
            Math.Max(1, frame.Properties["ScriptLineNumber"]?.Value as int? ?? 1)),
            index == 0 ? variables : [])).ToArray();
    }

    private DebugVariable DescribeVariable(string name, object? value)
    {
        var item = Unwrap(value);
        if (item is Array { Rank: 1 } array && array.GetLowerBound(0) == 0)
        {
            int reference = GetArrayReference(array);
            return new(name, DisplayUnwrapped(item), reference, reference > 0 ? array.Length : null);
        }
        return new(name, DisplayUnwrapped(item));
    }

    private int GetArrayReference(Array array)
    {
        if (arrayReferences.TryGetValue(array, out int reference))
            return reference;
        if (arrayReferences.Count >= MaximumArrayReferences || lastArrayReference == int.MaxValue)
            return 0;
        arrayReferences.Add(array, reference = ++lastArrayReference);
        referencedArrays.Add(reference, array);
        return reference;
    }

    private static object? Unwrap(object? value) => value is PSObject ps ? ps.BaseObject : value;

    private static string Display(object? value) => DisplayUnwrapped(Unwrap(value));

    private static string DisplayUnwrapped(object? value) => value switch
    {
        null => "$null",
        string text => text.Length <= 1024 ? text : text[..1024] + "...",
        bool boolean => boolean ? "$true" : "$false",
        (int or long or double or decimal) and var number => Convert.ToString(number, System.Globalization.CultureInfo.InvariantCulture)!,
        object item => $"[{item.GetType().Name}]",
    };

    private void Reply(DebugCommand request, string? error = null) => Write(new(request.Id, request.Name, error));

    private void Write(DebugNotification notification)
    {
        lock (writeLock)
            DebugProtocol.WriteNotification(output, notification);
    }

    private sealed record StoppedFrame(DebugFrame Frame, DebugVariable[] Variables);

    private sealed record PendingBreakpointUpdate(DebugCommand Request, DebugNotification Response)
    {
        internal Timer? Deadline { get; set; }
    }
}
