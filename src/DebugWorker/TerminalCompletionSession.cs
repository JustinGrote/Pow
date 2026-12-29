using System.IO.Pipes;
using Nerdbank.MessagePack;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

public sealed class TerminalCompletionSession : IDisposable
{
    private static TerminalCompletionSession? active;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task listener;
    private readonly Action requestReady;
    private PendingCompletion? pending;

    private TerminalCompletionSession(string pipeName, string secret, Action requestReady)
    {
        if (!CompletionEndpoint.IsValid(pipeName, secret))
            throw new ArgumentException("Expected a PowerShell LSP session endpoint.");

        this.requestReady = requestReady;
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        listener = ListenAsync(pipe, secret, lifetime.Token);
    }

    public static void Start(string pipeName, string secret, Action? requestReady = null)
    {
        if (active is not null)
            throw new InvalidOperationException("A PowerShell terminal session is already running.");

        active = new(pipeName, secret, requestReady ?? (() => { }));
    }

    public static void Stop() => Interlocked.Exchange(ref active, null)?.Dispose();

    public static void CompleteOnIdle() => active?.CompletePending();

    private void CompletePending()
    {
        if (Interlocked.Exchange(ref pending, null) is not { } work || work.Reply.Task.IsCompleted)
            return;
        work.Reply.TrySetResult(PowerShellCompletion.Complete(work.Request, isolated: false));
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

                        var work = new PendingCompletion(request, new(TaskCreationOptions.RunContinuationsAsynchronously));
                        Interlocked.Exchange(ref pending, work);
                        requestReady();
                        CompletionReply reply;
                        try
                        {
                            reply = await work.Reply.Task.WaitAsync(TimeSpan.FromMilliseconds(600), timeout.Token);
                        }
                        catch (TimeoutException)
                        {
                            reply = new(CompletionProtocol.Version, 0, 0, [], CompletionStatus.Busy);
                        }
                        finally
                        {
                            work.Reply.TrySetCanceled();
                            Interlocked.CompareExchange(ref pending, null, work);
                        }
                        await CompletionProtocol.SendAsync(pipe, reply, timeout.Token);
                        // Windows discards unread pipe data on disconnect.
                        if (OperatingSystem.IsWindows())
                            pipe.WaitForPipeDrain();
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
