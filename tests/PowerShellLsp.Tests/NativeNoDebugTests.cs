using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Fact]
    public async Task StandaloneNoDebugLaunchIgnoresBreakpointsAndRunsOnceWithLiteralArguments()
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"no-debug-{Guid.NewGuid():N}"));
        var script = Path.Combine(directory.FullName, "run.ps1");
        try
        {
            await File.WriteAllTextAsync(script, """
                param($word, $empty)
                $copy = $word
                while (-not [IO.File]::Exists((Join-Path $PSScriptRoot 'release'))) { Start-Sleep -Milliseconds 20 }
                "Ran <$copy> and <$empty>"
                """);
            await using var server = new NativeServer(dap: true);

            async Task<JsonElement> Request(string command, object arguments)
            {
                var response = await server.DebugRequestAsync(command, arguments);
                Assert.True(response.GetProperty("success").GetBoolean(), response.GetRawText());
                return response;
            }

            await Request("initialize", new { });
            foreach (object? noDebug in new object?[] { "true", 1, null })
            {
                var invalid = await server.DebugRequestAsync("launch", new { script, noDebug });
                Assert.False(invalid.GetProperty("success").GetBoolean());
                Assert.Contains("'noDebug' must be a boolean", invalid.GetProperty("message").GetString());
            }
            await Request("launch", new { script, noDebug = true, args = new[] { "-Name; Write-Output unexpected", "" } });
            await server.WaitForDebugEventAsync("initialized");
            var configured = await Request("setBreakpoints", new
            {
                source = new { path = script },
                breakpoints = new object[] { new { line = 2, logMessage = "unexpected logpoint" }, new { line = 4 } },
            });
            var points = configured.GetProperty("body").GetProperty("breakpoints").EnumerateArray().ToArray();
            Assert.Equal(new[] { 2, 4 }, points.Select(point => point.GetProperty("line").GetInt32()));
            Assert.All(points, point => Assert.False(point.GetProperty("verified").GetBoolean()));
            var functions = await Request("setFunctionBreakpoints", FunctionPoints("Join-Path", "Start-Sleep"));
            Assert.All(functions.GetProperty("body").GetProperty("breakpoints").EnumerateArray(),
                point => Assert.False(point.GetProperty("verified").GetBoolean()));

            await Request("configurationDone", new { });
            var pause = await server.DebugRequestAsync("pause", new { threadId = 1 });
            Assert.False(pause.GetProperty("success").GetBoolean());
            Assert.Contains("without debugging", pause.GetProperty("message").GetString());
            var updated = await Request("setBreakpoints", new
            {
                source = new { path = script }, breakpoints = new[] { new { line = 3 } },
            });
            Assert.False(updated.GetProperty("body").GetProperty("breakpoints")[0].GetProperty("verified").GetBoolean());
            var updatedFunctions = await Request("setFunctionBreakpoints", FunctionPoints("Start-Sleep"));
            Assert.False(updatedFunctions.GetProperty("body").GetProperty("breakpoints")[0].GetProperty("verified").GetBoolean());
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "release"), "");

            List<string> output = [];
            await server.WaitForDebugEventAsync("terminated", output);
            Assert.Equal(new[] { "Ran <-Name; Write-Output unexpected> and <>\n" }, output);
            Assert.False((await server.DebugRequestAsync("configurationDone", new { })).GetProperty("success").GetBoolean());
            await Request("disconnect", new { });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
