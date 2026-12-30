using System.IO.Pipes;
using System.Security.Cryptography;
using Nerdbank.MessagePack;
using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed class TerminalEditorServer(Func<string, string, CancellationToken, Task<ShowDocumentResult>> showDocument,
    Func<EditorRequest, string, CancellationToken, Task<EditorReply>>? handle = null) : IDisposable
{
    private static readonly TimeSpan EditorDeadline = TimeSpan.FromSeconds(6);

    private readonly Lock gate = new();
    private Listener? active;
    private bool disposed;

    internal void SetSession(EditorSessionParams session)
    {
        byte[]? tokenHash = null;
        if (session is not { PipeName: null, TokenHash: null })
        {
            if (!EditorProtocol.IsPipeName(session.PipeName) || session.TokenHash is not { Length: 64 })
                throw new ArgumentException("Invalid PowerShell editor session endpoint.");
            tokenHash = Convert.FromHexString(session.TokenHash);
        }

        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (active?.Session == session)
                return;

            active?.Dispose();
            active = null;
            if (tokenHash is not null)
                active = new(session, tokenHash, showDocument, handle);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            active?.Dispose();
            active = null;
        }
    }

    private sealed class Listener : IDisposable
    {
        private readonly CancellationTokenSource lifetime = new();
        private readonly NamedPipeServerStream pipe;
        private readonly Task listening;

        internal Listener(EditorSessionParams session, byte[] tokenHash,
            Func<string, string, CancellationToken, Task<ShowDocumentResult>> showDocument,
            Func<EditorRequest, string, CancellationToken, Task<EditorReply>>? handle)
        {
            Session = session;
            pipe = new NamedPipeServerStream(session.PipeName!, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            listening = ListenAsync(tokenHash, showDocument, handle, lifetime.Token);
        }

        internal EditorSessionParams Session { get; }

        private async Task ListenAsync(byte[] tokenHash,
            Func<string, string, CancellationToken, Task<ShowDocumentResult>> showDocument,
            Func<EditorRequest, string, CancellationToken, Task<EditorReply>>? handle, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    try
                    {
                        var request = await EditorProtocol.ReceiveRequestAsync(pipe, timeout.Token);
                        var reply = !CryptographicOperations.FixedTimeEquals(tokenHash, SHA256.HashData(request.Token))
                            ? new EditorReply(EditorProtocol.Version, EditorStatus.Unauthorized)
                            : request.Kind == EditorRequestKind.OpenFile
                            ? new(EditorProtocol.Version, await OpenAsync(request.Path!, Session.PipeName!, showDocument, timeout.Token))
                            : await HandleAsync(request, Session.PipeName!, handle, timeout.Token);
                        await EditorProtocol.SendAsync(pipe, reply, timeout.Token);
                    }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                        Console.Error.WriteLine("PowerShell editor connection timed out.");
                    }
                    catch (EndOfStreamException) { }
                    catch (IOException) when (token.IsCancellationRequested || !pipe.IsConnected) { }
                    catch (Exception ex) when (ex is InvalidDataException or MessagePackSerializationException)
                    {
                        if (!token.IsCancellationRequested)
                            Console.Error.WriteLine("PowerShell editor connection received an invalid frame.");
                    }
                    catch (IOException) when (!token.IsCancellationRequested)
                    {
                        Console.Error.WriteLine("PowerShell editor connection failed unexpectedly.");
                    }
                    finally
                    {
                        if (!token.IsCancellationRequested)
                            pipe.Disconnect();
                    }
                }
            }
            catch (Exception ex) when (token.IsCancellationRequested &&
                ex is OperationCanceledException or ObjectDisposedException or IOException) { }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine("PowerShell editor listener failed unexpectedly.");
            }
            finally
            {
                pipe.Dispose();
            }
        }

        public void Dispose()
        {
            lifetime.Cancel();
            pipe.Dispose();
            _ = listening.ContinueWith(_ => lifetime.Dispose(), TaskScheduler.Default);
        }
    }

    private static async Task<EditorReply> HandleAsync(EditorRequest request, string session,
        Func<EditorRequest, string, CancellationToken, Task<EditorReply>>? handle, CancellationToken token)
    {
        if (handle is null)
            return new(EditorProtocol.Version, EditorStatus.Unsupported);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(EditorDeadline);
        try
        {
            return await handle(request, session, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            Console.Error.WriteLine("PowerShell editor did not respond before the deadline.");
            return new(EditorProtocol.Version, EditorStatus.TimedOut);
        }
        catch (Exception ex) when (ex is RemoteRpcException or ConnectionLostException or InvalidOperationException or
            System.Text.Json.JsonException)
        {
            if (!token.IsCancellationRequested)
                Console.Error.WriteLine("PowerShell editor connection failed unexpectedly.");
            return new(EditorProtocol.Version, EditorStatus.EditorRejected);
        }
    }

    /// <summary>Converts a fully qualified local path to a file URI, rejecting network and device paths.</summary>
    internal static string? FileUri(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) ||
                (OperatingSystem.IsWindows() && (!char.IsAsciiLetter(path[0]) || path[1] != ':' ||
                    path.AsSpan(2).Contains(':'))))
                return null;

            path = Path.GetFullPath(path);
            // Uri's implicit file-path parsing can treat literal percent escapes as already encoded.
            return new UriBuilder(Uri.UriSchemeFile, string.Empty)
            {
                Path = path.Replace(Path.DirectorySeparatorChar, '/').Replace("%", "%25").Replace("\\", "%5C"),
            }.Uri.AbsoluteUri;
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or IOException)
        {
            return null;
        }
    }

    private static async Task<EditorStatus> OpenAsync(string path, string session,
        Func<string, string, CancellationToken, Task<ShowDocumentResult>> showDocument, CancellationToken token)
    {
        if (FileUri(path) is not { } uri)
            return EditorStatus.InvalidPath;
        if (!File.Exists(Path.GetFullPath(path)))
            return EditorStatus.MissingFile;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        timeout.Token.ThrowIfCancellationRequested();
        try
        {
            return (await showDocument(uri, session, timeout.Token).WaitAsync(timeout.Token)).Success
                ? EditorStatus.Succeeded : EditorStatus.EditorRejected;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
        {
            Console.Error.WriteLine("PowerShell editor did not respond before the deadline.");
            return EditorStatus.TimedOut;
        }
        catch (Exception ex) when (ex is RemoteRpcException or ConnectionLostException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested)
                Console.Error.WriteLine("PowerShell editor connection failed unexpectedly.");
            return EditorStatus.EditorRejected;
        }
    }
}
