using System.IO.Pipes;
using Nerdbank.MessagePack;
using PowerShellLsp.Worker;

internal static class TerminalCompletionClient
{
    internal static async Task<CompletionReply?> TryCompleteAsync(
        CompletionEndpoint endpoint, string text, int offset, TimeSpan sessionTimeout, Func<string, Task> invoking,
        CancellationToken cancellationToken, CompletionRequestKind kind = CompletionRequestKind.Complete)
    {
        using var pipe = new NamedPipeClientStream(".", endpoint.Name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // The session reports Busy itself; the margin only covers a listener that stops responding.
        timeout.CancelAfter(sessionTimeout + TimeSpan.FromSeconds(1));
        bool connected = false;
        try
        {
            await pipe.ConnectAsync(400, timeout.Token);
            connected = true;
            await CompletionProtocol.SendAsync(pipe, new CompletionRequest(CompletionProtocol.Version, endpoint.Secret, text,
                offset, TimeoutMilliseconds: (int)Math.Ceiling(sessionTimeout.TotalMilliseconds), Kind: kind), timeout.Token);
            var reply = await CompletionProtocol.ReceiveReplyAsync(pipe, timeout.Token);
            if (reply.Status == CompletionStatus.Invoking)
            {
                await invoking(reply.Purpose ?? "completion");
                reply = await CompletionProtocol.ReceiveReplyAsync(pipe, timeout.Token);
            }
            if (reply.Status == CompletionStatus.Failed)
                Console.Error.WriteLine("PowerShell session completion failed.");
            return reply;
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return connected ? new(CompletionProtocol.Version, 0, 0, [], CompletionStatus.Busy) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or MessagePackSerializationException)
        {
            Console.Error.WriteLine($"PowerShell session completion transport ended ({ex.GetType().Name}).");
            return null;
        }
    }
}
