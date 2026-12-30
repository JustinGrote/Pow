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
    // Asks for the description of the variable or command at Offset instead of completions.
    bool Hover = false);

[GenerateShape]
public sealed partial record CompletionReply(
    int Version, int Start, int Length, CompletionChoice[] Choices, CompletionStatus Status = CompletionStatus.Ok,
    string? Purpose = null);

public sealed record CompletionChoice(string Text, string Label, int Kind, string? Description = null,
    bool IsDocumentVariable = false);

// Invoking is an interim notice that the session must run the completion for Purpose; the reply follows it.
public enum CompletionStatus { Ok, Busy, Failed, Invoking }

public static class CompletionProtocol
{
    public const int Version = 4;
    public const int MaximumTextLength = 100_000;
    public const int MaximumChoices = 128;
    public const int MaximumDescriptionLength = 1024;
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
            request.TimeoutMilliseconds is < 0 or > MaximumTimeoutMilliseconds)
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
            item.IsDocumentVariable && item.Kind != 6))
            throw new InvalidDataException("Invalid PowerShell session completion response.");
        return reply;
    }
}
