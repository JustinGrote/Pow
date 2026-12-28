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

        switch (OpenFileAsync(path).GetAwaiter().GetResult())
        {
            case OpenFileStatus.Opened:
                return;
            case OpenFileStatus.Unauthorized:
                throw new InvalidOperationException("This PowerShell terminal is no longer authorized to open files.");
            case OpenFileStatus.InvalidPath:
                throw new ArgumentException("OpenFile requires a local filesystem path.");
            case OpenFileStatus.MissingFile:
                throw new FileNotFoundException($"No local file exists at '{path}'.", path);
            case OpenFileStatus.TimedOut:
                throw new TimeoutException("VS Code did not open the file in time.");
            default:
                throw new InvalidOperationException("VS Code could not open the file.");
        }
    }

    private async Task<OpenFileStatus> OpenFileAsync(string path)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await pipe.ConnectAsync(1500, timeout.Token).ConfigureAwait(false);
            await EditorProtocol.SendAsync(pipe, new OpenFileRequest(EditorProtocol.Version, token, path), timeout.Token)
                .ConfigureAwait(false);
            return (await EditorProtocol.ReceiveReplyAsync(pipe, timeout.Token).ConfigureAwait(false)).Status;
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The VS Code editor connection is unavailable. Reopen the PowerShell LSP shared terminal.");
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("The VS Code editor connection timed out.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or MessagePackSerializationException)
        {
            throw new InvalidOperationException("The VS Code editor connection ended before opening the file.");
        }
    }
}
