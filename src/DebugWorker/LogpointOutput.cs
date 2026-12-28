using System.IO.Pipes;
using Nerdbank.MessagePack;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

// An attached breakpoint action runs in the terminal process, not in the DAP worker.
internal sealed class LogpointOutput : IDisposable
{
    private const int TimeoutMilliseconds = 2000;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task listener;
    internal string PipeName { get; } = $"pow-log-{Guid.NewGuid():N}";

    internal LogpointOutput(Action<DebugNotification> report)
    {
        var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        listener = ListenAsync(pipe, report, lifetime.Token);
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, Action<DebugNotification> report, CancellationToken token)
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
                        timeout.CancelAfter(TimeoutMilliseconds);
                        if (await DebugProtocol.ReceiveAsync(pipe, timeout.Token) is { Id: 0, Name: "output", Output: not null } output)
                        {
                            report(output);
                            // Deliver output before the terminal continues and can report another stop.
                            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or MessagePackSerializationException)
                    {
                        Console.Error.WriteLine($"PowerShell logpoint output connection ended ({ex.GetType().Name}).");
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

    internal static bool TrySend(string name, DebugNotification output)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeoutMilliseconds);
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            pipe.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
            DebugProtocol.WriteNotification(pipe, output, timeout.Token);
            var received = new byte[1];
            return pipe.ReadAsync(received, timeout.Token).AsTask().GetAwaiter().GetResult() == 1 && received[0] == 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException)
        {
            return false;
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
}
