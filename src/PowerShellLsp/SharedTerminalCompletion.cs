using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed class SharedTerminalCompletion(Func<string, Dictionary<string, object?>, bool, Task> sendToClient)
{
    private static readonly TimeSpan ResponseWait = TimeSpan.FromMilliseconds(850);
    private static readonly TimeSpan ProgressDelay = TimeSpan.FromMilliseconds(500);
    private const string TimeoutMessage = "PowerShell completion timed out. Check whether your terminal is busy.";
    private readonly Lock gate = new();
    private Request? latest;
    private long deadline;
    private long lastRequest;
    private bool reported;
    private bool monitoring;

    internal bool ProgressSupported { get; set; }
    internal bool TimeoutNotificationSupported { get; set; }

    internal async Task<(CompletionReply? Reply, bool Pending)> CompleteAsync(CompletionEndpoint endpoint, string uri,
        string text, int offset, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Request request;
        lock (gate)
        {
            long now = Environment.TickCount64;
            // A pause longer than the timeout starts a new busy period that is worth reporting again.
            if (now - lastRequest > timeout.TotalMilliseconds)
                reported = false;
            lastRequest = now;
            if (latest?.CanAnswer(endpoint, uri, text, offset, timeout) != true)
            {
                var previous = latest;
                if (reported || previous is not { Reply.IsCompleted: false })
                    deadline = now + (long)timeout.TotalMilliseconds;
                latest = Start(endpoint, uri, text, offset, TimeSpan.FromMilliseconds(Math.Max(deadline - now, 1)));
                previous?.Cancellation.Cancel();
                if (!monitoring && !reported)
                {
                    monitoring = true;
                    _ = MonitorAsync();
                }
            }
            request = latest;
        }

        CompletionReply? reply;
        try
        {
            reply = await request.Reply.WaitAsync(ResponseWait, cancellationToken);
        }
        catch (TimeoutException)
        {
            return (null, true);
        }

        lock (gate)
            request.Consumed = true;
        if (reply is { Status: CompletionStatus.Ok })
            reply = reply with { Length = reply.Length + offset - request.Offset };
        return (reply, false);
    }

    internal void Reset(string? uri = null)
    {
        Request? previous;
        lock (gate)
        {
            if (uri is not null && latest?.Uri != uri)
                return;
            previous = latest;
            latest = null;
            reported = false;
        }
        previous?.Cancellation.Cancel();
    }

    private Request Start(CompletionEndpoint endpoint, string uri, string text, int offset, TimeSpan timeout)
    {
        var request = new Request(endpoint, uri, text, offset);
        request.Reply = RunAsync();
        return request;

        async Task<CompletionReply?> RunAsync()
        {
            await Task.Yield();
            try
            {
                var reply = await TerminalCompletionClient.TryCompleteAsync(endpoint, text, offset, timeout,
                    purpose => SendAsync("window/logMessage", new()
                    {
                        ["type"] = 3,
                        ["message"] = $"Invoking a command in the PowerShell session for {purpose}.",
                    }), request.Cancellation.Token);
                if (reply is { Status: CompletionStatus.Ok })
                {
                    lock (gate)
                    {
                        if (latest == request)
                            reported = false;
                    }
                }
                return reply;
            }
            catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested)
            {
                return null;
            }
            finally
            {
                request.CompletedAt = Environment.TickCount64;
            }
        }
    }

    private async Task MonitorAsync()
    {
        string? token = null;
        bool timedOut = false;
        try
        {
            await Task.Delay(ProgressDelay);
            while (true)
            {
                Request current;
                lock (gate)
                {
                    // A newer request replaces this one without ending the busy period.
                    if (latest is null || latest.Reply.IsCompleted)
                    {
                        timedOut = latest?.Reply.Result?.Status == CompletionStatus.Busy;
                        reported |= timedOut;
                        monitoring = false;
                        break;
                    }
                    current = latest;
                }
                if (token is null && ProgressSupported)
                {
                    try
                    {
                        token = await BeginProgressAsync();
                    }
                    catch (Exception ex) when (ex is ConnectionLostException or RemoteRpcException or IOException or
                        ObjectDisposedException or OperationCanceledException or TimeoutException)
                    {
                        ProgressSupported = false;
                        Console.Error.WriteLine($"Could not show PowerShell session progress ({ex.GetType().Name}).");
                    }
                }
                await current.Reply;
            }
        }
        catch (Exception ex) when (ex is ConnectionLostException or RemoteRpcException or IOException or
            ObjectDisposedException or OperationCanceledException)
        {
            lock (gate)
                monitoring = false;
            Console.Error.WriteLine($"Could not show PowerShell session progress ({ex.GetType().Name}).");
        }

        if (token is not null)
            await SendAsync("$/progress", new() { ["token"] = token, ["value"] = new WorkDoneProgressValue("end") });
        lock (gate)
            timedOut &= reported;
        if (timedOut)
        {
            await (TimeoutNotificationSupported
                ? SendAsync("powershell/runspaceTimeout", new() { ["message"] = TimeoutMessage })
                : SendAsync("window/logMessage", new() { ["type"] = 2, ["message"] = TimeoutMessage }));
        }
    }

    private async Task<string> BeginProgressAsync()
    {
        var token = $"pow-runspace-{Guid.NewGuid():N}";
        await sendToClient("window/workDoneProgress/create", new() { ["token"] = token }, true)
            .WaitAsync(TimeSpan.FromSeconds(1));
        await SendAsync("$/progress", new()
        {
            ["token"] = token,
            ["value"] = new WorkDoneProgressValue("begin", "Waiting for PowerShell session"),
        });
        return token;
    }

    private async Task SendAsync(string method, Dictionary<string, object?> parameters)
    {
        try
        {
            await sendToClient(method, parameters, false);
        }
        catch (Exception ex) when (ex is ConnectionLostException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Could not send PowerShell session status ({ex.GetType().Name}).");
        }
    }

    private sealed class Request(CompletionEndpoint endpoint, string uri, string text, int offset)
    {
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task<CompletionReply?> Reply { get; set; } = null!;
        internal int Offset => offset;
        internal string Uri => uri;
        internal bool Consumed { get; set; }
        internal long CompletedAt { get; set; }

        // The same request, possibly with more of the same word typed since it was sent.
        internal bool CanAnswer(CompletionEndpoint nextEndpoint, string nextUri, string nextText, int nextOffset, TimeSpan lifetime)
        {
            int added = nextOffset - offset;
            if (Consumed || endpoint != nextEndpoint || uri != nextUri || added < 0 || nextText.Length != text.Length + added ||
                Reply.IsCompleted && (Reply.Result?.Status != CompletionStatus.Ok ||
                    Environment.TickCount64 - CompletedAt > lifetime.TotalMilliseconds))
                return false;

            if (!nextText.AsSpan(0, offset).SequenceEqual(text.AsSpan(0, offset)) ||
                !nextText.AsSpan(nextOffset).SequenceEqual(text.AsSpan(offset)))
                return false;

            foreach (char character in nextText.AsSpan(offset, added))
            {
                if (!char.IsLetterOrDigit(character) && character is not ('_' or '-'))
                    return false;
            }
            return true;
        }
    }
}
