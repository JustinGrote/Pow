using System.IO.Pipes;
using System.Security.Cryptography;
using PowerShellLsp.Worker;

[CollectionDefinition("Terminal editor stderr", DisableParallelization = true)]
public sealed class TerminalEditorStderrCollection;

[Collection("Terminal editor stderr")]
public sealed class TerminalEditorTests
{
    [Fact]
    public async Task OnlyAuthenticatedLocalFilesReachShowDocument()
    {
        var shown = new List<string>();
        using var server = new TerminalEditorServer((uri, _, _) =>
        {
            shown.Add(uri);
            return Task.FromResult(new ShowDocumentResult(true));
        });
        var (session, token) = Session();
        server.SetSession(session);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"editor-{Guid.NewGuid():N}"));
        try
        {
            string path = Path.Combine(directory.FullName, "[literal] #%20.ps1");
            File.WriteAllText(path, "");
            async Task<OpenFileStatus> Open(string input, byte[]? credential = null)
            {
                using var pipe = Client(session);
                await pipe.ConnectAsync(deadline.Token);
                await EditorProtocol.SendAsync(pipe, new OpenFileRequest(EditorProtocol.Version, credential ?? token, input),
                    deadline.Token);
                return (await EditorProtocol.ReceiveReplyAsync(pipe, deadline.Token)).Status;
            }

            Assert.Equal(OpenFileStatus.Unauthorized, await Open(path, new byte[32]));
            Assert.Equal(OpenFileStatus.InvalidPath, await Open("https://example.com/file.ps1"));
            Assert.Equal(OpenFileStatus.InvalidPath, await Open(new Uri(path).AbsoluteUri));
            Assert.Equal(OpenFileStatus.InvalidPath, await Open("relative.ps1"));
            Assert.Equal(OpenFileStatus.MissingFile, await Open(path + ".missing"));
            Assert.Equal(OpenFileStatus.MissingFile, await Open(directory.FullName));
            Assert.Empty(shown);

            Assert.Equal(OpenFileStatus.Opened, await Open(path));
            var uri = new Uri(Assert.Single(shown));
            Assert.Equal(path, uri.LocalPath);
            Assert.Empty(uri.Query);
            Assert.Empty(uri.Fragment);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DetachingCancelsAnInFlightOpenAndClosesItsEndpoint()
    {
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new TerminalEditorServer(async (_, _, token) =>
        {
            using var registration = token.Register(() => canceled.TrySetResult());
            opening.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new(false);
        });
        var (session, token) = Session();
        server.SetSession(session);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var pipe = Client(session);
        await pipe.ConnectAsync(deadline.Token);
        string path = typeof(TerminalEditorTests).Assembly.Location;
        await EditorProtocol.SendAsync(pipe, new OpenFileRequest(EditorProtocol.Version, token, path), deadline.Token);
        await opening.Task.WaitAsync(deadline.Token);
        server.SetSession(new(null, null));
        await canceled.Task.WaitAsync(deadline.Token);
        using var retried = Client(session);
        await Assert.ThrowsAsync<TimeoutException>(() => retried.ConnectAsync(100, deadline.Token));
    }

    [Fact]
    public async Task ReportsUnexpectedFailuresAndDeadlinesWithoutLeakingDetails()
    {
        const string privateDetail = "sensitive exception detail";
        int calls = 0;
        using var server = new TerminalEditorServer(async (_, _, cancellation) =>
        {
            switch (++calls)
            {
                case 1:
                    throw new InvalidOperationException(privateDetail);
                case 2:
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
                    return new(false);
                default:
                    return new(true);
            }
        });
        var (session, token) = Session();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string path = typeof(TerminalEditorTests).Assembly.Location;
        async Task<OpenFileStatus> Open()
        {
            using var pipe = Client(session);
            await pipe.ConnectAsync(deadline.Token);
            await EditorProtocol.SendAsync(pipe, new OpenFileRequest(EditorProtocol.Version, token, path), deadline.Token);
            return (await EditorProtocol.ReceiveReplyAsync(pipe, deadline.Token)).Status;
        }

        using var stderr = new StringWriter();
        var originalStderr = Console.Error;
        Console.SetError(stderr);
        try
        {
            server.SetSession(session);
            Assert.Equal(OpenFileStatus.EditorRejected, await Open());
            Assert.Equal(OpenFileStatus.TimedOut, await Open());
            Assert.Equal(OpenFileStatus.Opened, await Open());

            var diagnostics = stderr.ToString();
            Assert.Contains("failed unexpectedly", diagnostics);
            Assert.Contains("deadline", diagnostics);
            Assert.DoesNotContain(privateDetail, diagnostics);
            Assert.DoesNotContain(path, diagnostics);
        }
        finally
        {
            Console.SetError(originalStderr);
        }
    }

    private static (EditorSessionParams, byte[]) Session()
    {
        byte[] token = RandomNumberGenerator.GetBytes(32);
        return (new($"pow-lsp-editor-{Guid.NewGuid():N}", Convert.ToHexString(SHA256.HashData(token))), token);
    }

    private static NamedPipeClientStream Client(EditorSessionParams session) =>
        new(".", session.PipeName!, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
}
