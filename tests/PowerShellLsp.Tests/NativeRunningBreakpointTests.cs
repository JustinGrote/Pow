using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunningBreakpointReplacementUsesTheScriptThreadWithoutStopping(bool replaceBoundBreakpoint)
    {
        await WithStandaloneBreakpointScript("""
            [IO.File]::WriteAllText("$PSScriptRoot/ready", "")
            while (![IO.File]::Exists("$PSScriptRoot/release")) { Start-Sleep -Milliseconds 25 }
            $removed = 1
            $value = 42
            $log = $value
            $stop = $value
            """, async (server, directory, request, setBreakpoints, token) =>
        {
            if (replaceBoundBreakpoint)
                await request("setBreakpoints", setBreakpoints([new { line = 3 }]));
            await request("configurationDone", new { });
            await WaitForRunningBreakpointScriptAsync(directory, token);

            var changed = await request("setBreakpoints", setBreakpoints([
                new { line = 5, condition = "$value -eq 42", hitCondition = "1", logMessage = "running {$value}" },
                new { line = 6 },
            ]));
            Assert.All(changed.GetProperty("body").GetProperty("breakpoints").EnumerateArray(),
                point => Assert.True(point.GetProperty("verified").GetBoolean()));
            await File.WriteAllTextAsync(Path.Combine(directory, "release"), "", token);

            List<string> output = [];
            await server.WaitForDebugEventAsync("stopped", output);
            Assert.Equal(["running 42\n"], output);
            var frames = await request("stackTrace", new { threadId = 1 });
            Assert.Equal(6, frames.GetProperty("body").GetProperty("stackFrames")[0].GetProperty("line").GetInt32());
            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");
        });
    }

    [Fact]
    public async Task RunningBreakpointUpdateExpiresWithoutApplyingAfterTheScriptUnblocks()
    {
        await WithStandaloneBreakpointScript("""
            [IO.File]::WriteAllText("$PSScriptRoot/ready", "")
            [Threading.Thread]::Sleep(3500)
            for ($i = 0; $i -lt 3; $i++) { Start-Sleep -Milliseconds 10 }
            $unwantedStop = 1
            """, async (server, directory, request, setBreakpoints, token) =>
        {
            await request("configurationDone", new { });
            await WaitForRunningBreakpointScriptAsync(directory, token);

            var expired = await server.DebugRequestAsync("setBreakpoints", setBreakpoints([new { line = 4 }]));
            Assert.False(expired.GetProperty("success").GetBoolean());
            Assert.Contains("No breakpoints were changed", expired.GetProperty("message").GetString());
            await server.WaitForDebugEventAsync("terminated");
        });
    }

    private static async Task WithStandaloneBreakpointScript(string contents,
        Func<NativeServer, string, Func<string, object, Task<JsonElement>>, Func<object[], object>, CancellationToken, Task> test,
        object? initializeArguments = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"running-breakpoints-{Guid.NewGuid():N}"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var script = Path.Combine(directory.FullName, "running.ps1");
            await File.WriteAllTextAsync(script, contents, timeout.Token);
            await using var server = new NativeServer(dap: true);

            async Task<JsonElement> Request(string command, object arguments)
            {
                var response = await server.DebugRequestAsync(command, arguments);
                Assert.True(response.GetProperty("success").GetBoolean(), response.GetRawText());
                return response;
            }

            await Request("initialize", initializeArguments ?? new { });
            await Request("launch", new { script });
            await server.WaitForDebugEventAsync("initialized");
            await test(server, directory.FullName, Request, points => new { source = new { path = script }, breakpoints = points }, timeout.Token);
            await Request("disconnect", new { });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task WaitForRunningBreakpointScriptAsync(string directory, CancellationToken token)
    {
        while (!File.Exists(Path.Combine(directory, "ready")))
            await Task.Delay(25, token);
    }
}
