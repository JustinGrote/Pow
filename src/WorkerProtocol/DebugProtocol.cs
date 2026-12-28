using Nerdbank.MessagePack;
using PolyType;

namespace PowerShellLsp.Worker;

[GenerateShape]
public sealed partial record DebugCommand(int Id, string Name, string? Path = null, DebugBreakpoint[]? Breakpoints = null, int Reference = 0,
    string? Variable = null, string? TerminalPipe = null, string[]? Arguments = null, string? Expression = null, bool NoDebug = false,
    DebugFunctionBreakpoint[]? FunctionBreakpoints = null, int VariableStart = 0, int VariableCount = 0, bool NamedVariablesOnly = false,
    int StackStartFrame = 0, int StackLevels = 0);

[GenerateShape]
public sealed partial record DebugNotification(
    int Id, string Name, string? Error = null, int[]? Lines = null,
    DebugFrame[]? Frames = null, DebugVariable[]? Variables = null, string? Output = null, string? Result = null,
    bool BreakpointsIgnored = false, int? FunctionBreakpointCount = null, int VariablesReference = 0, int? LastBreakpointSourceLine = null,
    int? IndexedVariables = null, int? TotalFrames = null);

public sealed record DebugFrame(int Id, string Name, string Path, int Line);
public sealed record DebugBreakpoint(int Line, string? Condition, int? HitCount, string? LogMessage = null);
public sealed record DebugFunctionBreakpoint(string Name, string? Condition, int? HitCount);
public sealed record DebugVariable(string Name, string Value, int VariablesReference = 0, int? IndexedVariables = null);

public static class DebugProtocol
{
    public const int MaximumExpressionLength = 4096;
    public const int MaximumLogMessageLength = 4096;
    public const int MaximumFunctionBreakpoints = 128;
    public const int MaximumFunctionBreakpointNameLength = 128;
    public const string FunctionBreakpointNameError =
        "Function breakpoint names must be unqualified and contain only ASCII letters, digits, underscores, or hyphens (up to 128 characters, with no leading hyphen).";
    public const string FunctionBreakpointsStandaloneError = "Function breakpoints are only available for standalone PowerShell launches, not shared terminal attach.";
    private static readonly MessagePackSerializer Serializer = new();

    public static bool IsFunctionBreakpointName(string? name) =>
        name is { Length: > 0 and <= MaximumFunctionBreakpointNameLength } && name[0] != '-' &&
        name.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    public static bool IsTerminalPipeName(string? name) =>
        IsGuidPipeName(name, "pow-d-") || IsGuidPipeName(name, "pow-dap-") || IsGuidPipeName(name, "pow-lsp-dap-");

    internal static bool IsGuidPipeName(string? name, string prefix) =>
        name?.Length == prefix.Length + 32 && name.StartsWith(prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);

    public static Task SendAsync(Stream stream, DebugCommand command, CancellationToken cancellationToken) =>
        AnalysisProtocol.WriteFrameAsync(stream, Serializer.Serialize(command), cancellationToken);

    public static async Task<DebugNotification?> ReceiveAsync(Stream stream, CancellationToken cancellationToken) =>
        await AnalysisProtocol.ReadFrameAsync(stream, cancellationToken) is { } frame
            ? Serializer.Deserialize<DebugNotification>(frame) ?? throw new InvalidDataException("Invalid debug response.")
            : null;

    public static DebugCommand? ReadCommand(Stream stream) =>
        AnalysisProtocol.ReadFrameAsync(stream, default).GetAwaiter().GetResult() is { } frame
            ? Serializer.Deserialize<DebugCommand>(frame) ?? throw new InvalidDataException("Invalid debug command.")
            : null;

    public static void WriteNotification(Stream stream, DebugNotification notification, CancellationToken cancellationToken = default) =>
        AnalysisProtocol.WriteFrameAsync(stream, Serializer.Serialize(notification), cancellationToken).GetAwaiter().GetResult();
}
