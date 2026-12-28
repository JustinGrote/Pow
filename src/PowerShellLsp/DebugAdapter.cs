using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PowerShellLsp.Worker;

internal sealed class DebugAdapter
{
    private readonly Stream input = Console.OpenStandardInput();
    private readonly Stream output = Console.OpenStandardOutput();
    private readonly Dictionary<int, string> pending = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly string? terminalPipe = Environment.GetEnvironmentVariable("POWERSHELL_LSP_DAP_PIPE");
    private Process? worker;
    private Task? stderr;
    private int sequence;
    private bool initialized;
    private bool sharedTerminal;
    private bool supportsVariablePaging;

    internal static Task<int> RunAsync() => new DebugAdapter().ServeAsync();

    private async Task<int> ServeAsync()
    {
        Task<DebugNotification?>? workerMessage = null;
        var clientMessage = ReadRequestAsync(lifetime.Token);
        try
        {
            while (true)
            {
                if (workerMessage is not null && await Task.WhenAny(clientMessage, workerMessage) == workerMessage)
                {
                    if (await workerMessage is not { } notification)
                        throw new IOException("The PowerShell debug worker closed its transport.");

                    await HandleNotificationAsync(notification);
                    if (notification is { Id: > 0, Name: "disconnect" })
                        return 0;
                    workerMessage = ReceiveWorkerAsync();
                    continue;
                }

                using var message = await clientMessage;
                if (message is null)
                    return 0;
                if (!await HandleRequestAsync(message.RootElement))
                    return 0;

                workerMessage ??= worker is null ? null : ReceiveWorkerAsync();
                clientMessage = ReadRequestAsync(lifetime.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            Console.Error.WriteLine($"PowerShell DAP: {ex.Message}");
            return 1;
        }
        finally
        {
            await lifetime.CancelAsync();
            if (worker is not null)
            {
                try
                {
                    if (sharedTerminal && !worker.HasExited)
                    {
                        worker.StandardInput.Close();
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try
                        {
                            await worker.WaitForExitAsync(timeout.Token);
                        }
                        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                        {
                            Console.Error.WriteLine("PowerShell terminal debugger did not detach before its deadline.");
                        }
                    }
                    if (!worker.HasExited)
                        worker.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (worker.HasExited) { }
                await worker.WaitForExitAsync();
                if (stderr is not null)
                    await stderr;
                worker.Dispose();
            }
            lifetime.Dispose();
        }
    }

    private Task<DebugNotification?> ReceiveWorkerAsync() =>
        DebugProtocol.ReceiveAsync(worker!.StandardOutput.BaseStream, lifetime.Token);

    private async Task<bool> HandleRequestAsync(JsonElement request)
    {
        var id = RequiredInt(request, "seq");
        var name = RequiredString(request, "command");
        if (id <= 0 || RequiredString(request, "type") != "request")
            throw new InvalidDataException("Expected a debug request with a positive sequence number.");
        var args = request.TryGetProperty("arguments", out var value) ? value : default;
        string? error = null;
        try
        {
            if (initialized == (name == "initialize"))
                throw new InvalidDataException(initialized ? "The debugger is already initialized." : "Initialize the debugger first.");
            switch (name)
            {
                case "initialize":
                    initialized = true;
                    supportsVariablePaging = args.ValueKind == JsonValueKind.Object &&
                        args.TryGetProperty("supportsVariablePaging", out var paging) && paging.ValueKind == JsonValueKind.True;
                    await RespondAsync(id, name, new(SupportsConfigurationDoneRequest: true, SupportsEvaluateForHovers: true,
                        SupportsConditionalBreakpoints: true, SupportsHitConditionalBreakpoints: true, SupportsLogPoints: true,
                        SupportsFunctionBreakpoints: DebugProtocol.IsTerminalPipeName(terminalPipe) ? null : true,
                        SupportsDelayedStackTraceLoading: true));
                    return true;
                case "threads":
                    await RespondAsync(id, name, new(Threads: [new(1, "PowerShell")]));
                    return true;
                case "scopes":
                    await RespondAsync(id, name, new(Scopes: [new("Locals", RequiredInt(args, "frameId"), false)]));
                    return true;
                case "setExceptionBreakpoints" when args.TryGetProperty("filters", out var filters) &&
                                                     filters.ValueKind == JsonValueKind.Array && filters.GetArrayLength() == 0:
                    await RespondAsync(id, name, new(Breakpoints: []));
                    return true;
                case "disconnect" when worker is null:
                    await RespondAsync(id, name);
                    return false;
                case "launch":
                    var script = RequiredString(args, "script");
                    if (!Path.IsPathFullyQualified(script) || !File.Exists(script))
                        throw new InvalidDataException("Launch requires an existing absolute script path.");
                    var arguments = ScriptArguments(args);
                    var noDebug = args.TryGetProperty("noDebug", out var mode) && mode.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => throw new InvalidDataException("'noDebug' must be a boolean."),
                    };
                    StartWorker();
                    await ForwardAsync(new(id, name, Path: script, Arguments: arguments, NoDebug: noDebug));
                    return true;
                case "attach":
                    if (!DebugProtocol.IsTerminalPipeName(terminalPipe))
                        throw new InvalidDataException("Open a PowerShell LSP shared terminal before attaching.");
                    StartWorker();
                    sharedTerminal = true;
                    await ForwardAsync(new(id, name, TerminalPipe: terminalPipe));
                    return true;
                case "setBreakpoints":
                    if (!args.TryGetProperty("breakpoints", out var requested) || requested.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException("'breakpoints' must be an array.");
                    var breakpoints = requested.EnumerateArray().Select(ParseBreakpoint).ToArray();
                    await ForwardAsync(new(id, name, RequiredString(args.GetProperty("source"), "path"), breakpoints));
                    return true;
                case "setFunctionBreakpoints":
                    if (sharedTerminal)
                        throw new InvalidDataException(DebugProtocol.FunctionBreakpointsStandaloneError);
                    if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("breakpoints", out var functionBreakpoints) ||
                        functionBreakpoints.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException("'breakpoints' must be an array.");
                    if (functionBreakpoints.GetArrayLength() > DebugProtocol.MaximumFunctionBreakpoints)
                        throw new InvalidDataException($"Specify at most {DebugProtocol.MaximumFunctionBreakpoints} function breakpoints.");
                    await ForwardAsync(new(id, name, FunctionBreakpoints: functionBreakpoints.EnumerateArray().Select(ParseFunctionBreakpoint).ToArray()));
                    return true;
                case "variables":
                    int reference = RequiredInt(args, "variablesReference");
                    bool namedOnly = args.TryGetProperty("filter", out _) && RequiredString(args, "filter") switch
                    {
                        "named" => true,
                        "indexed" => false,
                        _ => throw new InvalidDataException("'filter' must be 'named' or 'indexed'."),
                    };
                    await ForwardAsync(new(id, name, Reference: reference, VariableStart: OptionalNonnegativeInt(args, "start"),
                        VariableCount: OptionalNonnegativeInt(args, "count"), NamedVariablesOnly: namedOnly));
                    return true;
                case "evaluate":
                    var expression = RequiredString(args, "expression").Trim();
                    int frame = args.TryGetProperty("frameId", out _) ? RequiredInt(args, "frameId") : 1;
                    if (args.TryGetProperty("context", out var context) && context.ValueKind == JsonValueKind.String &&
                        context.GetString() == "repl")
                    {
                        if (expression.Length is 0 or > DebugProtocol.MaximumExpressionLength || frame != 1)
                            throw new InvalidDataException("Debug Console evaluation requires an expression of up to 4096 characters in the top stack frame.");
                        await ForwardAsync(new(id, name, Reference: frame, Expression: expression));
                        return true;
                    }
                    if (expression.Length < 2 || expression[0] != '$' ||
                        !expression.Skip(1).All(static character => char.IsLetterOrDigit(character) || character is '_' or '?'))
                        throw new InvalidDataException("Evaluation only supports plain PowerShell variables, such as $name.");
                    await ForwardAsync(new(id, name, Reference: frame, Variable: expression[1..]));
                    return true;
                case "pause":
                    if (RequiredInt(args, "threadId") != 1)
                        throw new InvalidDataException("Only the PowerShell thread can be paused.");
                    await ForwardAsync(new(id, name));
                    return true;
                case "stackTrace":
                    if (RequiredInt(args, "threadId") != 1)
                        throw new InvalidDataException("Only the PowerShell thread has a stack trace.");
                    await ForwardAsync(new(id, name, StackStartFrame: OptionalNonnegativeInt(args, "startFrame"),
                        StackLevels: OptionalNonnegativeInt(args, "levels")));
                    return true;
                case "configurationDone" or "next" or "stepIn" or "stepOut" or "continue" or "disconnect":
                    await ForwardAsync(new(id, name));
                    return true;
                default:
                    error = $"Unsupported debug request '{name}'.";
                    break;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or System.ComponentModel.Win32Exception or KeyNotFoundException)
        {
            error = ex.Message;
        }

        await RespondAsync(id, name, error: error);
        return true;
    }

    private void StartWorker()
    {
        if (worker is not null)
            throw new InvalidDataException("A PowerShell debug session already exists.");
        worker = PowerShellWorker.Start("Start-DebugWorker.ps1");
        stderr = worker.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());
    }

    private async Task ForwardAsync(DebugCommand command)
    {
        if (worker is null)
            throw new InvalidDataException("Launch the PowerShell script before sending debug commands.");
        await DebugProtocol.SendAsync(worker.StandardInput.BaseStream, command, lifetime.Token);
        pending.Add(command.Id, command.Name);
    }

    private async Task HandleNotificationAsync(DebugNotification value)
    {
        if (value.Id != 0)
        {
            if (!pending.Remove(value.Id, out var command) || command != value.Name)
                throw new InvalidDataException("Unexpected response from the PowerShell debugger.");

            var body = value.Error is not null ? null : value.Name switch
            {
                "setBreakpoints" => new DapBody(Breakpoints: value.Lines?.Select(line =>
                    value.LastBreakpointSourceLine is { } last && line > last
                        ? new DapBreakpoint(false, line, $"Line {line} is beyond the end of the saved source ({last} lines).")
                        : new DapBreakpoint(!value.BreakpointsIgnored, line)).ToArray()),
                "setFunctionBreakpoints" when value.FunctionBreakpointCount is { } count =>
                    new DapBody(Breakpoints: Enumerable.Repeat(new DapBreakpoint(!value.BreakpointsIgnored), count).ToArray()),
                "stackTrace" => new DapBody(StackFrames: value.Frames?.Select(static frame =>
                    new DapStackFrame(frame.Id, frame.Name, new(frame.Path), frame.Line, 1)).ToArray(), TotalFrames: value.TotalFrames),
                "variables" => new DapBody(Variables: supportsVariablePaging ? value.Variables :
                    value.Variables?.Select(static variable => variable.IndexedVariables is null ? variable :
                        variable with { IndexedVariables = null }).ToArray()),
                "evaluate" => new DapBody(Result: value.Result, VariablesReference: value.VariablesReference,
                    IndexedVariables: supportsVariablePaging ? value.IndexedVariables : null),
                "continue" => new DapBody(AllThreadsContinued: true),
                _ => null,
            };
            await RespondAsync(value.Id, value.Name, body, value.Error);
        }
        else
        {
            await SendAsync(value.Name switch
            {
                "breakpoint" or "function breakpoint" or "step" or "pause" => new(++sequence, "event", Event: "stopped",
                    Body: new(Reason: value.Name, ThreadId: 1, AllThreadsStopped: true)),
                "initialized" or "terminated" => new(++sequence, "event", Event: value.Name),
                "output" => new(++sequence, "event", Event: "output", Body: new(Output: value.Output)),
                _ => throw new InvalidDataException("Unexpected event from the PowerShell debugger."),
            });
        }
    }

    private Task RespondAsync(int id, string command, DapBody? body = null, string? error = null) =>
        SendAsync(new(++sequence, "response", id, command, error is null, Message: error, Body: body));

    private async Task SendAsync(DapMessage message)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, DapJson.Default.DapMessage);
        await output.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n"), lifetime.Token);
        await output.WriteAsync(bytes, lifetime.Token);
        await output.FlushAsync(lifetime.Token);
    }

    private async Task<JsonDocument?> ReadRequestAsync(CancellationToken cancellationToken)
    {
        byte[] header = new byte[4096];
        for (int i = 0; i < header.Length; i++)
        {
            if (await input.ReadAsync(header.AsMemory(i, 1), cancellationToken) == 0)
                return i == 0 ? null : throw new EndOfStreamException("Incomplete debug protocol frame header.");
            if (i < 3 || !header.AsSpan(i - 3, 4).SequenceEqual("\r\n\r\n"u8))
                continue;

            foreach (var line in Encoding.ASCII.GetString(header, 0, i - 3).Split("\r\n"))
            {
                const string prefix = "Content-Length:";
                if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!int.TryParse(line.AsSpan(prefix.Length), out int length) || length is <= 0 or > 1024 * 1024)
                    throw new InvalidDataException("Invalid debug protocol frame size.");
                var body = new byte[length];
                await input.ReadExactlyAsync(body, cancellationToken);
                return JsonDocument.Parse(body);
            }

            throw new InvalidDataException("Missing debug protocol frame length.");
        }

        throw new InvalidDataException("Debug protocol frame header is too large.");
    }

    private static string[]? ScriptArguments(JsonElement launch)
    {
        if (!launch.TryGetProperty("args", out var args))
            return null;
        if (args.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("'args' must be an array of positional strings.");
        return args.EnumerateArray().Select(static arg => arg.ValueKind == JsonValueKind.String
            ? arg.GetString()! : throw new InvalidDataException("'args' must be an array of positional strings.")).ToArray();
    }

    private static DebugBreakpoint ParseBreakpoint(JsonElement breakpoint)
    {
        var line = RequiredInt(breakpoint, "line");
        if (line <= 0)
            throw new InvalidDataException("Breakpoint lines must be positive.");
        string? logMessage = null;
        if (breakpoint.TryGetProperty("logMessage", out var message))
        {
            if (message.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("'logMessage' must be a string.");
            logMessage = message.GetString();
            if (logMessage?.Length > DebugProtocol.MaximumLogMessageLength)
                throw new InvalidDataException($"A logpoint message may contain up to {DebugProtocol.MaximumLogMessageLength} characters.");
        }
        var (condition, hitCount) = ParseBreakpointOptions(breakpoint);
        return new(line, condition, hitCount, logMessage);
    }

    private static DebugFunctionBreakpoint ParseFunctionBreakpoint(JsonElement breakpoint)
    {
        var name = RequiredString(breakpoint, "name");
        if (!DebugProtocol.IsFunctionBreakpointName(name))
            throw new InvalidDataException(DebugProtocol.FunctionBreakpointNameError);
        var (condition, hitCount) = ParseBreakpointOptions(breakpoint);
        return new(name, condition, hitCount);
    }

    private static (string? Condition, int? HitCount) ParseBreakpointOptions(JsonElement breakpoint)
    {
        var condition = breakpoint.TryGetProperty("condition", out _) ? RequiredString(breakpoint, "condition").Trim() : null;
        if (condition?.Length is 0 or > DebugProtocol.MaximumExpressionLength)
            throw new InvalidDataException("A breakpoint condition must be an expression of up to 4096 characters.");
        int? hitCount = null;
        if (breakpoint.TryGetProperty("hitCondition", out _))
        {
            if (!int.TryParse(RequiredString(breakpoint, "hitCondition").Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var count) || count < 1)
                throw new InvalidDataException("A breakpoint hit count must be a positive whole number.");
            hitCount = count;
        }
        return (condition, hitCount);
    }

    private static string RequiredString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.String && prop.GetString() is { Length: > 0 } text
            ? text : throw new InvalidDataException($"'{name}' must be a nonempty string.");

    private static int RequiredInt(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int number)
            ? number : throw new InvalidDataException($"'{name}' must be an integer.");

    private static int OptionalNonnegativeInt(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var prop))
            return 0;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out int number) || number < 0)
            throw new InvalidDataException($"'{name}' must be a nonnegative 32-bit integer.");
        return number;
    }
}

internal sealed record DapMessage(int Seq, string Type, [property: JsonPropertyName("request_seq")] int? RequestSeq = null,
    string? Command = null, bool? Success = null, string? Event = null, string? Message = null, DapBody? Body = null);
internal sealed record DapBody(bool? SupportsConfigurationDoneRequest = null, DapThread[]? Threads = null,
    DapScope[]? Scopes = null, DapBreakpoint[]? Breakpoints = null, DapStackFrame[]? StackFrames = null,
    DebugVariable[]? Variables = null, bool? AllThreadsContinued = null, string? Reason = null, int? ThreadId = null,
    bool? AllThreadsStopped = null, string? Output = null, bool? SupportsEvaluateForHovers = null,
    string? Result = null, int? VariablesReference = null, bool? SupportsConditionalBreakpoints = null,
    bool? SupportsHitConditionalBreakpoints = null, bool? SupportsLogPoints = null, bool? SupportsFunctionBreakpoints = null,
    int? IndexedVariables = null, bool? SupportsDelayedStackTraceLoading = null, int? TotalFrames = null);
internal sealed record DapThread(int Id, string Name);
internal sealed record DapScope(string Name, int VariablesReference, bool Expensive);
internal sealed record DapBreakpoint(bool Verified, int? Line = null, string? Message = null);
internal sealed record DapStackFrame(int Id, string Name, DapSource Source, int Line, int Column);
internal sealed record DapSource(string Path);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DapMessage))]
internal sealed partial class DapJson : JsonSerializerContext;
