using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Fact]
    public async Task FunctionBreakpointsMatchExactlyAtTheCallerAndReplaceOnlyOwnedCommands()
    {
        await WithStandaloneBreakpointScript("""
            $null = Set-PSBreakpoint -Command Get-Unrelated
            function Get-DebugExample { 'called' }
            function Get-DebugExampleSuffix {}
            function Get-DebugOther {}
            function Get-Unrelated {}
            Get-DebugExampleSuffix
            $marker = 'before call'
            gEt-dEbUgExAmPlE
            Get-DebugExample
            Get-DebugOther
            Get-DebugOther
            Get-Unrelated
            $finish = 42
            """, async (server, directory, request, setLineBreakpoints, _) =>
        {
            await request("setBreakpoints", setLineBreakpoints([new { line = 13 }]));
            AssertFunctionPoints(await request("setFunctionBreakpoints", FunctionPoints("Get-DebugExample", "Get-DebugExample")), 2);
            await request("configurationDone", new { });
            await AssertStopAsync("function breakpoint", 8);
            var marker = await request("evaluate", new { context = "watch", frameId = 1, expression = "$marker" });
            Assert.Equal("before call", marker.GetProperty("body").GetProperty("result").GetString());

            AssertFunctionPoints(await request("setFunctionBreakpoints", FunctionPoints("Get-DebugOther", "Get-NeverInvoked")), 2);
            await request("continue", new { threadId = 1 });
            await AssertStopAsync("function breakpoint", 10);

            AssertFunctionPoints(await request("setFunctionBreakpoints", FunctionPoints()), 0);
            await request("continue", new { threadId = 1 });
            await AssertStopAsync("function breakpoint", 12);
            await request("continue", new { threadId = 1 });
            await AssertStopAsync("breakpoint", 13);
            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");

            async Task AssertStopAsync(string reason, int line)
            {
                var stop = await server.WaitForDebugEventAsync("stopped");
                Assert.Equal(reason, stop.GetProperty("body").GetProperty("reason").GetString());
                var stack = await request("stackTrace", new { threadId = 1 });
                var caller = stack.GetProperty("body").GetProperty("stackFrames")[0];
                Assert.Equal(line, caller.GetProperty("line").GetInt32());
                Assert.Equal(Path.Combine(directory, "running.ps1"), caller.GetProperty("source").GetProperty("path").GetString());
            }
        });
    }

    [Fact]
    public async Task FunctionBreakpointUpdatesRetainHitsAndUseValidatedConditions()
    {
        await WithStandaloneBreakpointScript("""
            function Get-DebugExample {}
            foreach ($index in 1..5) {
                $ready = $index
                Get-DebugExample
            }
            """, async (server, _, request, setLineBreakpoints, _) =>
        {
            const string condition = "$index -eq 3 # evaluated in the caller";
            await request("setBreakpoints", setLineBreakpoints([new { line = 3, condition = "$index -eq 2" }]));
            await request("setFunctionBreakpoints", new { breakpoints = new[] { new { name = "Get-DebugExample", condition, hitCondition = "3" } } });
            await request("configurationDone", new { });
            Assert.Equal("breakpoint", (await server.WaitForDebugEventAsync("stopped")).GetProperty("body").GetProperty("reason").GetString());

            foreach (var name in new[] { "Get-Debug*", "Get-Debug[Example]", "Get-Debug Example", "Module\\Get-DebugExample",
                "./Get-DebugExample", "global:Get-DebugExample", "Get-DébugExample", new string('a', 129) })
                await AssertRejectedAsync(FunctionPoints(name), "unqualified");
            await AssertRejectedAsync(FunctionPoints(Enumerable.Repeat("Get-DebugExample", 129).ToArray()), "at most 128");
            await AssertRejectedAsync(new { breakpoints = new[] { new { name = "Get-DebugExample", condition = "Get-Variable index" } } }, "not commands");
            await AssertRejectedAsync(new { breakpoints = new[] { new { name = "Get-DebugExample", hitCondition = ">= 2" } } }, "positive whole number");

            var same = new { name = "get-debugexample", condition, hitCondition = "3" };
            AssertFunctionPoints(await request("setFunctionBreakpoints", new { breakpoints = new[] { same, same } }), 2);
            await request("continue", new { threadId = 1 });
            Assert.Equal("function breakpoint", (await server.WaitForDebugEventAsync("stopped")).GetProperty("body").GetProperty("reason").GetString());
            var index = await request("evaluate", new { context = "watch", expression = "$index" });
            Assert.Equal("3", index.GetProperty("body").GetProperty("result").GetString());

            await request("setFunctionBreakpoints", new { breakpoints = new[] { new { name = "Get-DebugExample", condition = "1 / 0", hitCondition = "1" } } });
            await request("continue", new { threadId = 1 });
            List<string> output = [];
            Assert.Equal("function breakpoint", (await server.WaitForDebugEventAsync("stopped", output)).GetProperty("body").GetProperty("reason").GetString());
            Assert.StartsWith("PowerShell breakpoint condition failed:", Assert.Single(output));
            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");

            async Task AssertRejectedAsync(object args, string error)
            {
                var invalid = await server.DebugRequestAsync("setFunctionBreakpoints", args);
                Assert.False(invalid.GetProperty("success").GetBoolean());
                Assert.Contains(error, invalid.GetProperty("message").GetString());
            }
        });
    }

    [Fact]
    public async Task FunctionBreakpointUpdatesRequirePausingTheRunningScript()
    {
        await WithStandaloneBreakpointScript("""
            function Get-DebugExample {}
            [IO.File]::WriteAllText("$PSScriptRoot/ready", "")
            while (![IO.File]::Exists("$PSScriptRoot/release")) { Start-Sleep -Milliseconds 25 }
            Get-DebugExample
            """, async (server, directory, request, _, token) =>
        {
            await request("setFunctionBreakpoints", FunctionPoints("Get-DebugExample"));
            await request("configurationDone", new { });
            await WaitForRunningBreakpointScriptAsync(directory, token);
            var rejected = await server.DebugRequestAsync("setFunctionBreakpoints", FunctionPoints());
            Assert.False(rejected.GetProperty("success").GetBoolean());
            Assert.Contains("Pause the PowerShell script", rejected.GetProperty("message").GetString());
            await File.WriteAllTextAsync(Path.Combine(directory, "release"), "", token);
            Assert.Equal("function breakpoint", (await server.WaitForDebugEventAsync("stopped")).GetProperty("body").GetProperty("reason").GetString());
            await request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");
        });
    }

    private static object FunctionPoints(params string[] names) => new { breakpoints = names.Select(static name => new { name }).ToArray() };

    private static void AssertFunctionPoints(JsonElement response, int count)
    {
        var points = response.GetProperty("body").GetProperty("breakpoints");
        Assert.Equal(count, points.GetArrayLength());
        Assert.All(points.EnumerateArray(), point =>
        {
            Assert.True(point.GetProperty("verified").GetBoolean());
            Assert.False(point.TryGetProperty("line", out _));
        });
    }
}
