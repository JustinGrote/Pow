using Nerdbank.MessagePack;
using PolyType;

namespace PowerShellLsp.Worker;

[GenerateShape]
public sealed partial record OpenFileRequest(int Version, byte[] Token, string Path);

[GenerateShape]
public sealed partial record OpenFileReply(int Version, OpenFileStatus Status);

public enum OpenFileStatus { Opened, Unauthorized, InvalidPath, MissingFile, EditorRejected, TimedOut }

public static class EditorProtocol
{
    public const int Version = 1;
    internal const int MaximumPathLength = 32_767;
    private const int MaximumFrameLength = 100 * 1024;
    private static readonly MessagePackSerializer Serializer = new();

    public static bool IsPipeName(string? name) =>
        IsGuidPipeName(name, "pow-e-") || IsGuidPipeName(name, "pow-ed-") ||
        IsGuidPipeName(name, "pow-lsp-editor-");

    private static bool IsGuidPipeName(string? name, string prefix) =>
        name?.Length == prefix.Length + 32 && name.StartsWith(prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);

    public static Task SendAsync(Stream pipe, OpenFileRequest request, CancellationToken token) =>
        AnalysisProtocol.WriteFrameAsync(pipe, Serializer.Serialize(request), token, MaximumFrameLength);

    public static Task SendAsync(Stream pipe, OpenFileReply reply, CancellationToken token) =>
        AnalysisProtocol.WriteFrameAsync(pipe, Serializer.Serialize(reply), token, MaximumFrameLength);

    public static async Task<OpenFileRequest> ReceiveRequestAsync(Stream pipe, CancellationToken token)
    {
        var frame = await AnalysisProtocol.ReadFrameAsync(pipe, token, MaximumFrameLength)
            ?? throw new EndOfStreamException();
        return Serializer.Deserialize<OpenFileRequest>(frame) is
            { Version: Version, Token.Length: 32, Path.Length: > 0 and <= MaximumPathLength } request
            ? request : throw new InvalidDataException("Invalid PowerShell editor request.");
    }

    public static async Task<OpenFileReply> ReceiveReplyAsync(Stream pipe, CancellationToken token)
    {
        var frame = await AnalysisProtocol.ReadFrameAsync(pipe, token, MaximumFrameLength)
            ?? throw new EndOfStreamException();
        return Serializer.Deserialize<OpenFileReply>(frame) is
            { Version: Version, Status: >= OpenFileStatus.Opened and <= OpenFileStatus.TimedOut } reply
            ? reply : throw new InvalidDataException("Invalid PowerShell editor response.");
    }
}
