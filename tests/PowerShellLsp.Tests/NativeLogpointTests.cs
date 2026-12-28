using System.Diagnostics;
using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LogpointsUseTheRunningFrameWithoutStoppingAndCanBeReplaced(bool attach)
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"logpoints-{Guid.NewGuid():N}"));
        var script = Path.Combine(directory.FullName, "logpoints.ps1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Process? terminal = null;
        try
        {
            string? endpoint = null;
            if (attach)
                terminal = StartSharedDebugTerminal(out endpoint);
            await File.WriteAllTextAsync(script, """
                foreach ($index in 1..5) {
                    $value = $index
                    $square = $value * $value
                    $copy = $square
                }
                Write-Output 'script-finished'
                """, timeout.Token);

            var quotedScript = "'" + script.Replace("'", "''") + "'";
            if (terminal is not null)
            {
                await terminal.StandardInput.WriteLineAsync($"$null = Set-PSBreakpoint -Script {quotedScript} -Line 4 -Action {{ }}; 'terminal-' + 'ready'");
                await WaitForTerminalOutputAsync(terminal, "terminal-ready", timeout.Token);
            }

            await using var server = StartDebugAdapter(endpoint);
            async Task<JsonElement> Request(string command, object arguments)
            {
                var response = await server.DebugRequestAsync(command, arguments);
                Assert.True(response.GetProperty("success").GetBoolean(), response.GetRawText());
                return response;
            }
            object Breakpoints(params object[] points) => new { source = new { path = script }, breakpoints = points };
            static int[] Lines(JsonElement response) => response.GetProperty("body").GetProperty("breakpoints").EnumerateArray()
                .Select(point =>
                {
                    Assert.True(point.GetProperty("verified").GetBoolean());
                    return point.GetProperty("line").GetInt32();
                }).ToArray();

            var initialize = await Request("initialize", new { });
            Assert.True(initialize.GetProperty("body").GetProperty("supportsLogPoints").GetBoolean());
            Assert.Equal(!attach, initialize.GetProperty("body").TryGetProperty("supportsFunctionBreakpoints", out var functionSupport) &&
                functionSupport.GetBoolean());
            await Request(attach ? "attach" : "launch", new { script });
            await server.WaitForDebugEventAsync("initialized");
            if (attach)
            {
                var invalid = await server.DebugRequestAsync("setFunctionBreakpoints", FunctionPoints("Get-DebugExample"));
                Assert.False(invalid.GetProperty("success").GetBoolean());
                Assert.Contains("not shared terminal attach", invalid.GetProperty("message").GetString());
            }

            var finish = new { line = 6 };
            var literal = new { line = 2, logMessage = "literal '$index'; $($unchanged)  " };
            var blank = new { line = 1, logMessage = "" };
            var initial = await Request("setBreakpoints", Breakpoints(finish, literal, new { line = 3 }, literal, blank));
            Assert.Equal(new[] { 6, 2, 3, 2, 1 }, Lines(initial));
            await Request("configurationDone", new { });
            if (terminal is not null)
            {
                // The terminal debugger starts its Debug-Runspace pipeline asynchronously.
                await terminal.StandardInput.WriteLineAsync("Start-Sleep -Milliseconds 500; & " + quotedScript);
            }

            List<string> output = [];
            await server.WaitForDebugEventAsync("stopped", output);
            Assert.Equal(new[] { "\n", "literal '$index'; $($unchanged)  \n" }, output);

            foreach (var (message, error) in new[] { ("{Get-Variable index}", "not commands"),
                ("{1 &}", "not commands"), ("{${index}}", "non-nested"), (new string('x', 4097), "up to 4096 characters") })
            {
                var invalid = await server.DebugRequestAsync("setBreakpoints", Breakpoints(new { line = 2, logMessage = message }));
                Assert.False(invalid.GetProperty("success").GetBoolean());
                Assert.Contains(error, invalid.GetProperty("message").GetString());
            }

            var gated = new { line = 2, logMessage = "iteration {$index}: '{{literal}}' {$index * 2 # comment}", condition = "$index -ge 3", hitCondition = "2" };
            var changed = await Request("setBreakpoints", Breakpoints(gated, new { line = 4, logMessage = "failed {1 / 0}", hitCondition = "1" }, finish, gated));
            Assert.Equal(new[] { 2, 4, 6, 2 }, Lines(changed));

            await Request("continue", new { threadId = 1 });
            output.Clear();
            await server.WaitForDebugEventAsync("stopped", output);
            Assert.Collection(output,
                error => Assert.StartsWith("PowerShell logpoint evaluation failed:", error),
                message => Assert.Equal("iteration 3: '{literal}' 6\n", message));
            var stack = await Request("stackTrace", new { threadId = 1 });
            Assert.Equal(6, stack.GetProperty("body").GetProperty("stackFrames")[0].GetProperty("line").GetInt32());

            if (terminal is null)
            {
                await Request("continue", new { threadId = 1 });
                await server.WaitForDebugEventAsync("terminated");
            }
            await Request("disconnect", new { });
            if (terminal is not null)
            {
                await WaitForTerminalOutputAsync(terminal, "script-finished", timeout.Token);
                await terminal.StandardInput.WriteLineAsync($"'remaining-' + ((Get-PSBreakpoint -Script {quotedScript}).Line -join ',') + '-done'");
                await WaitForTerminalOutputAsync(terminal, "remaining-4-done", timeout.Token);
                await terminal.StandardInput.WriteLineAsync("exit");
                await terminal.WaitForExitAsync(timeout.Token);
            }
        }
        finally
        {
            if (terminal is not null && !terminal.HasExited)
            {
                terminal.Kill(entireProcessTree: true);
                await terminal.WaitForExitAsync();
            }
            terminal?.Dispose();
            directory.Delete(recursive: true);
        }
    }

    private static Process StartSharedDebugTerminal(out string endpoint)
    {
        endpoint = $"pow-lsp-dap-{Guid.NewGuid():N}";
        var executable = Environment.GetEnvironmentVariable("POW_TEST_SERVER");
        Assert.False(string.IsNullOrEmpty(executable), "Set POW_TEST_SERVER to the published native executable.");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("POW_PWSH") ?? "pwsh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        var manifest = Path.Combine(Path.GetDirectoryName(executable)!, "module", "Pow.psd1").Replace("'", "''");
        var command = $"$ErrorActionPreference = 'Stop'; Import-Module -Name '{manifest}'; Start-TerminalSession";
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NoExit", "-CustomPipeName", endpoint,
            "-Command", command })
            start.ArgumentList.Add(argument);
        start.Environment["POW_SESSION_PIPE"] = $"pow-lsp-{Guid.NewGuid():N}";
        start.Environment["POW_SESSION_SECRET"] = Guid.NewGuid().ToString("N");
        var process = Process.Start(start)!;
        process.BeginErrorReadLine();
        return process;
    }

    private static NativeServer StartDebugAdapter(string? endpoint)
    {
        if (endpoint is null)
            return new NativeServer(dap: true);
        const string variable = "POW_DAP_PIPE";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, endpoint);
            return new NativeServer(dap: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    private static async Task WaitForTerminalOutputAsync(Process terminal, string expected, CancellationToken token)
    {
        while (await terminal.StandardOutput.ReadLineAsync(token) is { } line)
        {
            if (line.Contains(expected, StringComparison.Ordinal))
                return;
        }
        Assert.Fail($"The PowerShell terminal exited before writing '{expected}'.");
    }
}
