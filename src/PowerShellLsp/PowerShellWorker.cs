using System.Diagnostics;
using Nerdbank.MessagePack;

internal sealed class PowerShellWorker(string command, TimeSpan requestTimeout, TimeSpan? coldRequestTimeout = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private Process? process;
    private Task? stderr;
    private volatile bool resetPending;
    // Canceled by Reset, which discards the process, so an in-flight reply need not be read.
    private CancellationTokenSource abandon = new();

    internal async Task<T> ExchangeAsync<T>(Func<Stream, CancellationToken, Task> send,
        Func<Stream, CancellationToken, Task<T>> receive, CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await gate.WaitAsync(waiting.Token);
        try
        {
            waiting.Token.ThrowIfCancellationRequested();
            var abandoned = Volatile.Read(ref abandon).Token;
            await StopIfResetPendingAsync();
            var deadline = requestTimeout;
            if (process is null || process.HasExited)
            {
                await StopAsync();
                process = Start(command);
                stderr = process.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());
                deadline = coldRequestTimeout ?? requestTimeout;
            }

            // Finish reading an in-flight reply to keep the stream synchronized after request cancellation.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, abandoned);
            timeout.CancelAfter(deadline);
            try
            {
                await send(process.StandardInput.BaseStream, timeout.Token);
                var response = await receive(process.StandardOutput.BaseStream, timeout.Token);
                waiting.Token.ThrowIfCancellationRequested();
                return response;
            }
            catch (OperationCanceledException) when (abandoned.IsCancellationRequested && !lifetime.IsCancellationRequested)
            {
                await StopAsync();
                throw new OperationCanceledException(abandoned);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                await StopAsync();
                lifetime.Token.ThrowIfCancellationRequested();
                throw new TimeoutException($"PowerShell worker {command} timed out.");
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

    /// <summary>Abandons any in-flight request and stops the process; the next request starts a fresh one.</summary>
    internal void Reset()
    {
        resetPending = true;
        Interlocked.Exchange(ref abandon, new()).Cancel();
        _ = Task.Run(async () =>
        {
            try
            {
                await gate.WaitAsync(lifetime.Token);
                try
                {
                    await StopIfResetPendingAsync();
                }
                finally
                {
                    gate.Release();
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
        });
    }

    private async Task StopIfResetPendingAsync()
    {
        if (!resetPending)
            return;
        resetPending = false;
        await StopAsync();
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

    internal static Process Start(string command)
    {
        var executable = Environment.GetEnvironmentVariable("POW_PWSH");
        var manifest = Path.Combine(AppContext.BaseDirectory, "module", "Pow.psd1");
        if (!File.Exists(manifest))
            throw new FileNotFoundException("The Pow PowerShell module is not installed.", manifest);

        var startInfo = new ProcessStartInfo(string.IsNullOrEmpty(executable) ? "pwsh" : executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        string quotedManifest = manifest.Replace("'", "''");
        string invocation = $"$ErrorActionPreference = 'Stop'; Import-Module -Name '{quotedManifest}'; {command}";
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", invocation })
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
