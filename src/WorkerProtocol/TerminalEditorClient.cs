using System.IO.Pipes;
using Nerdbank.MessagePack;

namespace PowerShellLsp.Worker;

public sealed class TerminalEditorClient
{
    private readonly string pipeName;
    private readonly byte[] token;

    public TerminalEditorClient(string pipeName, string secret)
    {
        if (!EditorProtocol.IsPipeName(pipeName) || secret is not { Length: 64 })
            throw new ArgumentException("Invalid PowerShell editor session credentials.");
        this.pipeName = pipeName;
        token = Convert.FromHexString(secret);
    }

    public void OpenFile(string path)
    {
        if (path.Length > EditorProtocol.MaximumPathLength)
            throw new ArgumentException("The PowerShell file path is too long.");
        Invoke(EditorRequestKind.OpenFile, "OpenFile", path: path);
    }

    /// <summary>Sends an editor request and converts unsuccessful replies to exceptions.</summary>
    /// <param name="operation">The $psEditor operation name used in error messages.</param>
    public EditorReply Invoke(EditorRequestKind kind, string operation, string? path = null, string? uri = null,
        string? target = null, string? text = null, EditorRange? range = null, int documentVersion = 0,
        EditorMessageLevel level = EditorMessageLevel.Information, int timeout = 0)
    {
        var request = new EditorRequest(EditorProtocol.Version, token, kind, path, uri, target, text, range, documentVersion,
            level, timeout);
        if (text is { Length: > EditorProtocol.MaximumTextLength })
            throw new ArgumentException($"{operation} text exceeds {EditorProtocol.MaximumTextLength} characters.");
        if (!EditorProtocol.IsValid(request))
            throw new ArgumentException($"{operation} received an invalid argument.");

        var reply = SendAsync(request).GetAwaiter().GetResult();
        return reply.Status switch
        {
            EditorStatus.Succeeded => reply,
            EditorStatus.Unauthorized => throw new InvalidOperationException(
                "This PowerShell terminal is no longer authorized to use the editor."),
            EditorStatus.InvalidPath => throw new ArgumentException($"{operation} requires a local filesystem path."),
            EditorStatus.MissingFile => throw new FileNotFoundException($"No local file exists at '{path}'.", path),
            EditorStatus.TimedOut => throw new TimeoutException($"The editor did not complete {operation} in time."),
            EditorStatus.Unsupported => throw new NotSupportedException(
                $"{operation} is unsupported by this editor."),
            EditorStatus.NoActiveEditor => throw new InvalidOperationException("The editor has no active text editor."),
            EditorStatus.DocumentChanged => throw new InvalidOperationException(
                "The document changed after GetEditorContext(); call $psEditor.GetEditorContext() again."),
            EditorStatus.InvalidRange => throw new ArgumentOutOfRangeException(nameof(range),
                $"{operation} received a position outside the document."),
            EditorStatus.NotOpen => throw new InvalidOperationException(
                $"The editor has no open document for '{path ?? uri}'."),
            EditorStatus.AlreadyExists => throw new IOException($"The file '{target}' already exists."),
            EditorStatus.TooLarge => throw new InvalidOperationException(
                $"The document is larger than {EditorProtocol.MaximumTextLength} characters."),
            _ => throw new InvalidOperationException($"The editor could not complete {operation}."),
        };
    }

    private async Task<EditorReply> SendAsync(EditorRequest request)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await pipe.ConnectAsync(1500, timeout.Token).ConfigureAwait(false);
            await EditorProtocol.SendAsync(pipe, request, timeout.Token).ConfigureAwait(false);
            return await EditorProtocol.ReceiveReplyAsync(pipe, timeout.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The editor connection is unavailable. Reopen the PowerShell LSP shared terminal.");
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("The editor connection timed out.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or MessagePackSerializationException)
        {
            throw new InvalidOperationException("The editor connection ended before completing the request.");
        }
    }
}
