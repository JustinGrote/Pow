using System.ComponentModel;
using Nerdbank.MessagePack;
using PowerShellLsp.Worker;

internal sealed class IsolatedCompletionClient : IAsyncDisposable
{
    private readonly PowerShellWorker worker = new("Start-CompletionWorker", TimeSpan.FromMilliseconds(1500),
        coldRequestTimeout: TimeSpan.FromSeconds(15));
    private int completing;

    internal async Task<CompletionReply?> TryCompleteAsync(string uri, string text, int offset, CancellationToken token,
        bool hover = false)
    {
        // A hover never claims the flag, so it cannot make a completion give up.
        if (hover ? Volatile.Read(ref completing) != 0 : Interlocked.Exchange(ref completing, 1) != 0)
            return null;

        try
        {
            var directory = Uri.TryCreate(uri, UriKind.Absolute, out var file) && file.IsFile && !file.IsUnc
                ? Path.GetDirectoryName(file.LocalPath) : null;
            var request = new CompletionRequest(CompletionProtocol.Version, "", text, offset, directory, Hover: hover);
            var reply = await worker.ExchangeAsync(
                (stream, cancellation) => CompletionProtocol.SendAsync(stream, request, cancellation),
                CompletionProtocol.ReceiveReplyAsync, token);
            if (reply.Status == CompletionStatus.Failed)
                Console.Error.WriteLine("Isolated PowerShell completion failed.");
            return reply;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or
                                   Win32Exception or MessagePackSerializationException)
        {
            Console.Error.WriteLine($"Isolated PowerShell completion ended ({ex.GetType().Name}).");
            return null;
        }
        finally
        {
            if (!hover)
                Volatile.Write(ref completing, 0);
        }
    }

    public ValueTask DisposeAsync() => worker.DisposeAsync();
}
