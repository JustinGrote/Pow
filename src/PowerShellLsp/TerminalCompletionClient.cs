using System.IO.Pipes;
using Nerdbank.MessagePack;
using PowerShellLsp.Worker;

internal static class TerminalCompletionClient
{
    internal static async Task<CompletionReply?> TryCompleteAsync(
        CompletionEndpoint endpoint, string text, int offset, CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", endpoint.Name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(850));
        try
        {
            await pipe.ConnectAsync(100, timeout.Token);
            await CompletionProtocol.SendAsync(pipe,
                new CompletionRequest(CompletionProtocol.Version, endpoint.Secret, text, offset), timeout.Token);
            var reply = await CompletionProtocol.ReceiveReplyAsync(pipe, timeout.Token);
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
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or MessagePackSerializationException)
        {
            Console.Error.WriteLine($"PowerShell session completion transport ended ({ex.GetType().Name}).");
            return null;
        }
    }
}
