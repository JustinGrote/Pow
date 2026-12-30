using Nerdbank.MessagePack;
using PolyType;

namespace PowerShellLsp.Worker;

public sealed record CompletionEndpoint(string Name, string Secret)
{
    private const string Prefix = "pow-";

    public static bool IsValid(string? name, string? secret) =>
        name is not null && name.Length == Prefix.Length + 32 &&
        name.StartsWith(Prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out _) && Guid.TryParseExact(secret, "N", out _);
}

[GenerateShape]
public sealed partial record CompletionRequest(
    int Version, string Secret, string Text, int Offset, string? Directory = null, int TimeoutMilliseconds = 0,
    CompletionRequestKind Kind = CompletionRequestKind.Complete);

public enum CompletionRequestKind
{
    Complete,
    // The description of the variable or command name at Offset, answered only from the cache in a shared terminal.
    Hover,
    // The help of the innermost command whose call contains Offset, which a shared terminal may have to look up.
    Command,
}

// For a command, Start and Length are the extent of its name.
[GenerateShape]
public sealed partial record CompletionReply(
    int Version, int Start, int Length, CompletionChoice[] Choices, CompletionStatus Status = CompletionStatus.Ok,
    string? Purpose = null, CommandHelp? Command = null);

public sealed record CompletionChoice(string Text, string Label, int Kind, string? Description = null,
    bool IsDocumentVariable = false);

// Synopsis comes only from comment-based or locally installed help. Bound and Active are resolved parameter names
// of the call that was asked about; parameters are in PowerShell's syntax order, without common parameters.
public sealed record CommandHelp(string Name, string CommandType, string? Module, string? HelpUri, string? Synopsis,
    CommandParameterSet[] ParameterSets, bool CommonParameters, string[] Bound, string? Active = null);

public sealed record CommandParameterSet(string Name, bool IsDefault, CommandParameterHelp[] Parameters);

// Position is null for a named-only parameter; Type is "switch" for a switch parameter.
public sealed record CommandParameterHelp(string Name, string Type, bool Mandatory, int? Position, bool ValueFromPipeline);

// Invoking is an interim notice that the session must run the completion for Purpose; the reply follows it.
public enum CompletionStatus { Ok, Busy, Failed, Invoking }

public static class CompletionProtocol
{
    public const int Version = 5;
    public const int MaximumTextLength = 100_000;
    public const int MaximumChoices = 128;
    public const int MaximumDescriptionLength = 1024;
    public const int MaximumSynopsisLength = 4096;
    public const int MaximumParameterSets = 32;
    public const int MaximumParameters = 256;
    private const int MaximumNameLength = 256;
    public const int MaximumTimeoutMilliseconds = 60_000;
    private static readonly MessagePackSerializer Serializer = new();

    public static Task SendAsync(Stream stream, CompletionRequest request, CancellationToken token) =>
        AnalysisProtocol.WriteFrameAsync(stream, Serializer.Serialize(request), token);

    public static Task SendAsync(Stream stream, CompletionReply reply, CancellationToken token) =>
        AnalysisProtocol.WriteFrameAsync(stream, Serializer.Serialize(reply), token);

    public static async Task<CompletionRequest> ReceiveRequestAsync(Stream stream, CancellationToken token)
    {
        var frame = await AnalysisProtocol.ReadFrameAsync(stream, token)
            ?? throw new EndOfStreamException("No PowerShell session request was received.");
        return DecodeRequest(frame);
    }

    public static CompletionRequest? ReadRequest(Stream stream) =>
        AnalysisProtocol.ReadFrameAsync(stream, default).GetAwaiter().GetResult() is { } frame ? DecodeRequest(frame) : null;

    private static CompletionRequest DecodeRequest(byte[] frame)
    {
        var request = Serializer.Deserialize<CompletionRequest>(frame);
        if (request is not { Version: Version, Text.Length: <= MaximumTextLength, Offset: >= 0 } ||
            request.Offset > request.Text.Length || request.Directory is { Length: > 32_767 } ||
            request.TimeoutMilliseconds is < 0 or > MaximumTimeoutMilliseconds ||
            request.Kind is < CompletionRequestKind.Complete or > CompletionRequestKind.Command)
            throw new InvalidDataException("Invalid PowerShell session completion request.");
        return request;
    }

    public static async Task<CompletionReply> ReceiveReplyAsync(Stream stream, CancellationToken token)
    {
        var frame = await AnalysisProtocol.ReadFrameAsync(stream, token)
            ?? throw new EndOfStreamException("No PowerShell session response was received.");
        var reply = Serializer.Deserialize<CompletionReply>(frame);
        if (reply is not { Version: Version, Choices.Length: <= MaximumChoices, Status: >= CompletionStatus.Ok and <= CompletionStatus.Invoking } ||
            reply.Purpose is { Length: > 200 } ||
            reply.Choices.Any(static item =>
            item is not { Text.Length: > 0 and <= 2048, Label.Length: <= 2048, Kind: >= 1 and <= 25 } ||
            item.Description is { Length: > MaximumDescriptionLength } ||
            item.IsDocumentVariable && item.Kind != 6) ||
            reply.Command is { } command && !IsValid(command))
            throw new InvalidDataException("Invalid PowerShell session completion response.");
        return reply;
    }

    private static bool IsValid(CommandHelp help) =>
        help is { Name.Length: > 0 and <= 2048, CommandType.Length: > 0 and <= MaximumNameLength,
            Module: null or { Length: <= MaximumNameLength }, HelpUri: null or { Length: <= 2048 },
            Synopsis: null or { Length: <= MaximumSynopsisLength }, ParameterSets.Length: <= MaximumParameterSets,
            Bound.Length: <= MaximumParameters, Active: null or { Length: > 0 and <= MaximumNameLength } } &&
        help.Bound.All(static name => name is { Length: > 0 and <= MaximumNameLength }) &&
        help.ParameterSets.All(static set => set is { Name.Length: > 0 and <= MaximumNameLength,
                Parameters.Length: <= MaximumParameters } &&
            set.Parameters.All(static parameter => parameter is { Name.Length: > 0 and <= MaximumNameLength,
                Type.Length: > 0 and <= MaximumNameLength, Position: null or >= 0 }));
}
