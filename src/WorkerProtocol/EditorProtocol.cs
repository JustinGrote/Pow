using Nerdbank.MessagePack;
using PolyType;

namespace PowerShellLsp.Worker;

public enum EditorRequestKind
{
    OpenFile, NewFile, CloseFile, SaveFile, GetEditorContext, InsertText, SetSelection, ShowMessage, SetStatusBarMessage,
    GetWorkspacePaths,
}

public enum EditorStatus
{
    Succeeded, Unauthorized, InvalidPath, MissingFile, EditorRejected, TimedOut, Unsupported, NoActiveEditor,
    DocumentChanged, InvalidRange, NotOpen, AlreadyExists, TooLarge,
}

public enum EditorMessageLevel { Error = 1, Warning = 2, Information = 3 }

/// <summary>A zero-based line and UTF-16 code unit column.</summary>
public sealed record EditorPosition(int Line, int Character);

public sealed record EditorRange(EditorPosition Start, EditorPosition End);

/// <param name="Path">A local file path, or the URI of a document without one.</param>
public sealed record EditorContext(string Uri, string Path, string Language, int DocumentVersion, string Text,
    EditorRange Selection, EditorPosition Cursor);

/// <param name="Path">A local file path for opening, closing, or saving a file.</param>
/// <param name="Uri">The document URI from an editor context.</param>
/// <param name="Target">The local destination path for SaveFile.</param>
/// <param name="Text">The content, inserted text, or message.</param>
[GenerateShape]
public sealed partial record EditorRequest(int Version, byte[] Token, EditorRequestKind Kind, string? Path = null,
    string? Uri = null, string? Target = null, string? Text = null, EditorRange? Range = null, int DocumentVersion = 0,
    EditorMessageLevel Level = EditorMessageLevel.Information, int Timeout = 0);

[GenerateShape]
public sealed partial record EditorReply(int Version, EditorStatus Status, EditorContext? Context = null,
    string[]? Paths = null);

public static class EditorProtocol
{
    public const int Version = 2;
    internal const int MaximumPathLength = 32_767;
    public const int MaximumUriLength = 3 * MaximumPathLength;
    public const int MaximumTextLength = AnalysisProtocol.MaximumTextLength;
    public const int MaximumMessageLength = 4096;
    public const int MaximumWorkspacePaths = 16;
    private const int MaximumFrameLength = 4 * 1024 * 1024;
    private static readonly MessagePackSerializer Serializer = new();

    public static bool IsPipeName(string? name) =>
        DebugProtocol.IsGuidPipeName(name, "pow-e-") || DebugProtocol.IsGuidPipeName(name, "pow-ed-") ||
        DebugProtocol.IsGuidPipeName(name, "pow-lsp-editor-");

    public static Task SendAsync(Stream pipe, EditorRequest request, CancellationToken token) =>
        AnalysisProtocol.WriteFrameAsync(pipe, Serializer.Serialize(request), token, MaximumFrameLength);

    public static Task SendAsync(Stream pipe, EditorReply reply, CancellationToken token) =>
        AnalysisProtocol.WriteFrameAsync(pipe, Serializer.Serialize(reply), token, MaximumFrameLength);

    public static async Task<EditorRequest> ReceiveRequestAsync(Stream pipe, CancellationToken token)
    {
        var frame = await AnalysisProtocol.ReadFrameAsync(pipe, token, MaximumFrameLength)
            ?? throw new EndOfStreamException();
        return Serializer.Deserialize<EditorRequest>(frame) is { Version: Version, Token.Length: 32 } request && IsValid(request)
            ? request : throw new InvalidDataException("Invalid PowerShell editor request.");
    }

    public static async Task<EditorReply> ReceiveReplyAsync(Stream pipe, CancellationToken token)
    {
        var frame = await AnalysisProtocol.ReadFrameAsync(pipe, token, MaximumFrameLength)
            ?? throw new EndOfStreamException();
        return Serializer.Deserialize<EditorReply>(frame) is
            { Version: Version, Status: >= EditorStatus.Succeeded and <= EditorStatus.TooLarge } reply && IsValid(reply)
            ? reply : throw new InvalidDataException("Invalid PowerShell editor response.");
    }

    internal static bool IsValid(EditorRequest request)
    {
        if (request.Path is { Length: 0 or > MaximumPathLength } || request.Target is { Length: 0 or > MaximumPathLength } ||
            request.Uri is { Length: 0 or > MaximumUriLength } || request.Text is { Length: > MaximumTextLength } ||
            (request.Range is { } range && !IsValid(range)))
            return false;

        return request.Kind switch
        {
            EditorRequestKind.OpenFile => request.Path is not null,
            EditorRequestKind.CloseFile => request.Path is not null ^ request.Uri is not null,
            EditorRequestKind.SaveFile => request.Path is not null ^ request.Uri is not null,
            EditorRequestKind.NewFile or EditorRequestKind.GetEditorContext or EditorRequestKind.GetWorkspacePaths => true,
            EditorRequestKind.InsertText => request is { Uri: not null, Text: not null, Range: not null, DocumentVersion: >= 0 },
            EditorRequestKind.SetSelection => request is { Uri: not null, Range: not null, DocumentVersion: >= 0 },
            EditorRequestKind.ShowMessage => request is { Text.Length: > 0 and <= MaximumMessageLength } &&
                request.Level is >= EditorMessageLevel.Error and <= EditorMessageLevel.Information,
            EditorRequestKind.SetStatusBarMessage => request is { Text.Length: <= MaximumMessageLength, Timeout: >= 0 },
            _ => false,
        };
    }

    internal static bool IsValid(EditorReply reply) =>
        (reply.Context is null || IsValid(reply.Context)) &&
        (reply.Paths is null || (reply.Paths.Length <= MaximumWorkspacePaths &&
            reply.Paths.All(static path => path is { Length: > 0 and <= MaximumPathLength })));

    private static bool IsValid(EditorContext context) =>
        context is { Uri.Length: > 0 and <= MaximumUriLength, Path.Length: > 0 and <= MaximumUriLength,
            Language.Length: <= 256, DocumentVersion: >= 0, Text.Length: <= MaximumTextLength } &&
        IsValid(context.Selection) && IsValid(context.Cursor);

    public static bool IsValid(EditorRange? range) =>
        range is { Start: { } start, End: { } end } && IsValid(start) && IsValid(end) &&
        (start.Line < end.Line || (start.Line == end.Line && start.Character <= end.Character));

    private static bool IsValid(EditorPosition? position) => position is { Line: >= 0, Character: >= 0 };
}
