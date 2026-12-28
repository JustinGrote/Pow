using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData("\n", false)]
    [InlineData("\r\n", true)]
    public async Task BreakpointSourceBoundsPreserveMixedRequestOrderAndStop(string newline, bool trailingNewline)
    {
        var source = $"# {new string('x', 64 * 1024)}{newline}$value = 42{(trailingNewline ? newline : "")}";
        await WithStandaloneBreakpointScript(source, async (server, _, request, setBreakpoints, _) =>
        {
            var response = await request("setBreakpoints", setBreakpoints([
                new { line = 3 }, new { line = 2 }, new { line = int.MaxValue }, new { line = 2 },
            ]));
            AssertBreakpointSourceBounds(response, lastLine: 2, 3, 2, int.MaxValue, 2);

            await request("configurationDone", new { });
            await AssertBreakpointSourceStopAsync(server, request, 2);
            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");
        });
    }

    [Fact]
    public async Task BreakpointSourceBoundsRecheckSavedEditsForRunningAndPausedReplacements()
    {
        await WithStandaloneBreakpointScript("""
            [IO.File]::WriteAllText("$PSScriptRoot/ready", "")
            while (![IO.File]::Exists("$PSScriptRoot/release")) { Start-Sleep -Milliseconds 25 }
            $removed = 1
            foreach ($index in 1..2) {
                $next = $index
                $beyondEnd = $index
            }
            """, async (server, directory, request, setBreakpoints, token) =>
        {
            var setup = await request("setBreakpoints", setBreakpoints([new { line = 3 }, new { line = 6 }]));
            AssertBreakpointSourceBounds(setup, lastLine: 7, 3, 6);
            await request("configurationDone", new { });
            await WaitForRunningBreakpointScriptAsync(directory, token);

            var path = Path.Combine(directory, "running.ps1");
            var source = await File.ReadAllLinesAsync(path, token);
            await File.WriteAllLinesAsync(path, source.Take(5), token);
            var running = await request("setBreakpoints", setBreakpoints([new { line = 6 }, new { line = 5 }]));
            AssertBreakpointSourceBounds(running, lastLine: 5, 6, 5);
            await File.WriteAllTextAsync(Path.Combine(directory, "release"), "", token);
            await AssertBreakpointSourceStopAsync(server, request, 5);

            await File.WriteAllLinesAsync(path, source.Take(4), token);
            var paused = await request("setBreakpoints", setBreakpoints([new { line = 5 }, new { line = 6 }]));
            AssertBreakpointSourceBounds(paused, lastLine: 4, 5, 6);
            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");
        });
    }

    [Fact]
    public async Task BreakpointSourceBoundsReportSourceReadFailureWithoutReplacingOwnedLines()
    {
        await WithStandaloneBreakpointScript("$value = 42", async (server, directory, request, setBreakpoints, token) =>
        {
            await request("setBreakpoints", setBreakpoints([new { line = 1 }]));
            var path = Path.Combine(directory, "running.ps1");
            File.Delete(path);
            var failed = await server.DebugRequestAsync("setBreakpoints", setBreakpoints([new { line = 2 }]));
            Assert.False(failed.GetProperty("success").GetBoolean());
            Assert.Contains("Could not read the saved PowerShell breakpoint source", failed.GetProperty("message").GetString());
            await File.WriteAllTextAsync(path, "$value = 42", token);

            await request("configurationDone", new { });
            await AssertBreakpointSourceStopAsync(server, request, 1);
            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");
        });
    }

    private static void AssertBreakpointSourceBounds(JsonElement response, int lastLine, params int[] expected)
    {
        var points = response.GetProperty("body").GetProperty("breakpoints").EnumerateArray().ToArray();
        Assert.Equal(expected, points.Select(point => point.GetProperty("line").GetInt32()));
        for (int i = 0; i < expected.Length; i++)
        {
            bool verified = expected[i] <= lastLine;
            Assert.Equal(verified, points[i].GetProperty("verified").GetBoolean());
            Assert.Equal(!verified, points[i].TryGetProperty("message", out var message));
            if (!verified)
                Assert.Contains("beyond the end of the saved source", message.GetString());
        }
    }

    private static async Task AssertBreakpointSourceStopAsync(NativeServer server,
        Func<string, object, Task<JsonElement>> request, int line)
    {
        var stop = await server.WaitForDebugEventAsync("stopped");
        Assert.Equal("breakpoint", stop.GetProperty("body").GetProperty("reason").GetString());
        var stack = await request("stackTrace", new { threadId = 1 });
        Assert.Equal(line, stack.GetProperty("body").GetProperty("stackFrames")[0].GetProperty("line").GetInt32());
    }
}
