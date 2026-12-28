using System.Diagnostics;
using Nerdbank.MessagePack;

internal sealed class PowerShellWorker(string entryPoint, TimeSpan requestTimeout, TimeSpan? coldRequestTimeout = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private Process? process;
    private Task? stderr;

    internal async Task<T> ExchangeAsync<T>(Func<Stream, CancellationToken, Task> send,
        Func<Stream, CancellationToken, Task<T>> receive, CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await gate.WaitAsync(waiting.Token);
        try
        {
            waiting.Token.ThrowIfCancellationRequested();
            var deadline = requestTimeout;
            if (process is null || process.HasExited)
            {
                await StopAsync();
                process = Start(entryPoint);
                stderr = process.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());
                deadline = coldRequestTimeout ?? requestTimeout;
            }

            // Finish reading an in-flight reply to keep the stream synchronized after request cancellation.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(deadline);
            try
            {
                await send(process.StandardInput.BaseStream, timeout.Token);
                var response = await receive(process.StandardOutput.BaseStream, timeout.Token);
                waiting.Token.ThrowIfCancellationRequested();
                return response;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                await StopAsync();
                lifetime.Token.ThrowIfCancellationRequested();
                throw new TimeoutException($"PowerShell worker {entryPoint} timed out.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or MessagePackSerializationException)
            {
                await StopAsync();
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        await gate.WaitAsync();
        try
        {
            await StopAsync();
        }
        finally
        {
            gate.Dispose();
            lifetime.Dispose();
        }
    }

    internal static Process Start(string entryPoint)
    {
        var executable = Environment.GetEnvironmentVariable("POWERSHELL_LSP_PWSH");
        var script = Path.Combine(AppContext.BaseDirectory, "module", entryPoint);
        if (!File.Exists(script))
            throw new FileNotFoundException("The PowerShell module entry point is not installed.", script);

        var startInfo = new ProcessStartInfo(string.IsNullOrEmpty(executable) ? "pwsh" : executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", script })
            startInfo.ArgumentList.Add(argument);

        return Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start the PowerShell worker.");
    }

    private async Task StopAsync()
    {
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
            }

            await process.WaitForExitAsync();
            if (stderr is not null)
                await stderr;
        }
        finally
        {
            process.Dispose();
            process = null;
            stderr = null;
        }
    }
}
