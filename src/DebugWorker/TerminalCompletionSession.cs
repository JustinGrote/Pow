using System.IO.Pipes;
using System.Management.Automation.Runspaces;
using Nerdbank.MessagePack;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

public sealed class TerminalCompletionSession : IDisposable
{
    private static TerminalCompletionSession? active;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task listener;
    private readonly Action requestReady;
    private readonly Runspace? runspace;
    private volatile SessionCompletionCache? cache;
    private PendingCompletion? pending;
    private bool completing;

    private TerminalCompletionSession(string pipeName, string secret, Action requestReady, Runspace? runspace)
    {
        if (!CompletionEndpoint.IsValid(pipeName, secret))
            throw new ArgumentException("Expected a PowerShell LSP session endpoint.");

        this.requestReady = requestReady;
        this.runspace = runspace;
        Refresh();
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        listener = ListenAsync(pipe, secret, lifetime.Token);
    }

    public static void Start(string pipeName, string secret, Action? requestReady = null, Runspace? runspace = null)
    {
        if (active is not null)
            throw new InvalidOperationException("A PowerShell terminal session is already running.");

        active = new(pipeName, secret, requestReady ?? (() => { }), runspace);
    }

    public static void Stop() => Interlocked.Exchange(ref active, null)?.Dispose();

    public static void CompleteOnIdle() => active?.CompletePending();

    public static void RefreshOnIdle()
    {
        active?.Refresh();
        CompleteOnIdle();
    }

    private void Refresh()
    {
        if (runspace is not null)
            cache = SessionCompletionCache.Capture(runspace);
    }

    private void CompletePending()
    {
        // Engine events can also fire inside a running completer; don't nest completions.
        if (completing)
            return;
        completing = true;
        try
        {
            while (Interlocked.Exchange(ref pending, null) is { } work)
            {
                if (!work.Reply.Task.IsCompleted)
                {
                    if (work.Request.Kind != CompletionRequestKind.Complete)
                    {
                        var help = PowerShellCompletion.Describe(cache, work.Request);
                        // Looking a command up can load its module, which should be cached from now on.
                        Refresh();
                        work.Reply.TrySetResult(help);
                        continue;
                    }
                    var reply = PowerShellCompletion.Complete(work.Request, isolated: false);
                    // Completion can load modules, and whatever it found should be cached from now on.
                    Refresh();
                    work.Reply.TrySetResult(SessionCompletionCache.Annotate(cache, work.Request, reply));
                }
            }
        }
        finally
        {
            completing = false;
        }
    }

    private async Task ListenAsync(NamedPipeServerStream pipe, string secret, CancellationToken token)
    {
        using (pipe)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(token);
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(2));
                        var request = await CompletionProtocol.ReceiveRequestAsync(pipe, timeout.Token);
                        if (!StringComparer.Ordinal.Equals(request.Secret, secret))
                        {
                            await CompletionProtocol.SendAsync(pipe, new CompletionReply(
                                CompletionProtocol.Version, 0, 0, [], CompletionStatus.Failed), timeout.Token);
                            continue;
                        }

                        var wait = TimeSpan.FromMilliseconds(request.TimeoutMilliseconds);
                        timeout.CancelAfter(wait + TimeSpan.FromSeconds(2));
                        var (cached, purpose) = request.Kind switch
                        {
                            CompletionRequestKind.Complete => SessionCompletionCache.Complete(cache, request),
                            _ => (SessionCompletionCache.Describe(cache, request), "command help"),
                        };
                        if (cached is not null)
                        {
                            await CompletionProtocol.SendAsync(pipe, cached, timeout.Token);
                            await pipe.ReadAsync(new byte[1], timeout.Token);
                            continue;
                        }
                        // Sent first so the editor hears about it even if the session never answers.
                        await CompletionProtocol.SendAsync(pipe, new CompletionReply(
                            CompletionProtocol.Version, 0, 0, [], CompletionStatus.Invoking, purpose), timeout.Token);
                        var work = new PendingCompletion(request, new(TaskCreationOptions.RunContinuationsAsynchronously));
                        Interlocked.Exchange(ref pending, work);
                        requestReady();
                        // Nothing else is sent, so this read ends only when the client closes its end.
                        var closed = pipe.ReadAsync(new byte[1], timeout.Token).AsTask();
                        CompletionReply reply;
                        try
                        {
                            var completed = await Task.WhenAny(work.Reply.Task, closed, Task.Delay(wait, timeout.Token));
                            if (completed == closed)
                            {
                                await closed;
                                continue;
                            }
                            reply = work.Reply.Task.IsCompletedSuccessfully ? work.Reply.Task.Result :
                                new(CompletionProtocol.Version, 0, 0, [], CompletionStatus.Busy);
                        }
                        finally
                        {
                            work.Reply.TrySetCanceled();
                            Interlocked.CompareExchange(ref pending, null, work);
                        }
                        await CompletionProtocol.SendAsync(pipe, reply, timeout.Token);
                        // Disconnecting first can discard the unread reply.
                        await closed;
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        Console.Error.WriteLine("PowerShell session request timed out.");
                    }
                    // The editor routinely abandons completion requests when typing continues or its deadline passes.
                    catch (EndOfStreamException) { }
                    catch (IOException) when (token.IsCancellationRequested || !pipe.IsConnected) { }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or MessagePackSerializationException)
                    {
                        Console.Error.WriteLine($"PowerShell session connection failed ({ex.GetType().Name}).");
                    }
                    finally
                    {
                        pipe.Disconnect();
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        try
        {
            listener.GetAwaiter().GetResult();
        }
        finally
        {
            lifetime.Dispose();
        }
    }

    private sealed record PendingCompletion(CompletionRequest Request, TaskCompletionSource<CompletionReply> Reply);
}
