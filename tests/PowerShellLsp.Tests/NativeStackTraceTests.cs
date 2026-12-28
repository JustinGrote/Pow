using System.Diagnostics;
using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StackTracePagesStoppedFramesWithoutChangingFrameIds(bool attach)
    {
        var directory = Directory.CreateTempSubdirectory("powershell-lsp-stack-trace-");
        var script = Path.Combine(directory.FullName, "nested.ps1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Process? terminal = null;
        try
        {
            await File.WriteAllTextAsync(script, """
                function Get-PaginationLeaf {
                    $leaf = 'leaf'
                    $stop = $leaf
                }
                function Invoke-PaginationCaller {
                    Get-PaginationLeaf
                }
                Invoke-PaginationCaller 'caller'
                Write-Output 'stack-script-finished'
                """, timeout.Token);

            string? endpoint = null;
            if (attach)
            {
                terminal = StartSharedDebugTerminal(out endpoint);
                await terminal.StandardInput.WriteLineAsync("'terminal-' + 'ready'");
                await WaitForTerminalOutputAsync(terminal, "terminal-ready", timeout.Token);
            }

            await using var server = StartDebugAdapter(endpoint);
            var initialize = await RequestAsync("initialize", new { });
            Assert.True(initialize.GetProperty("body").GetProperty("supportsDelayedStackTraceLoading").GetBoolean());
            await RequestAsync(attach ? "attach" : "launch", new { script });
            await server.WaitForDebugEventAsync("initialized");
            await RejectAsync(new { threadId = 1, levels = 1 }, "current debug state");

            var points = await RequestAsync("setBreakpoints", new { source = new { path = script }, breakpoints = new[] { new { line = 3 } } });
            Assert.True(points.GetProperty("body").GetProperty("breakpoints")[0].GetProperty("verified").GetBoolean());
            await RequestAsync("configurationDone", new { });
            if (terminal is not null)
            {
                var quotedScript = "'" + script.Replace("'", "''") + "'";
                // The terminal debugger starts its Debug-Runspace pipeline asynchronously.
                await terminal.StandardInput.WriteLineAsync("Start-Sleep -Milliseconds 500; & " + quotedScript);
            }
            await server.WaitForDebugEventAsync("stopped");

            List<(string Name, string Path, int Line)> expectedFrames =
                [("Get-PaginationLeaf", script, 3), ("Invoke-PaginationCaller", script, 6), ("<ScriptBlock>", script, 8)];
            if (attach)
                expectedFrames.Add(("<ScriptBlock>", "", 1));
            int total = expectedFrames.Count;
            int[] allIds = Enumerable.Range(1, total).ToArray();

            await PageAsync(new { threadId = 1, levels = 1 }, 1);
            var caller = (await PageAsync(new { threadId = 1, startFrame = 1, levels = 1 }, 2))[0];
            await PageAsync(new { threadId = 1, startFrame = 1, levels = 2 }, 2, 3);
            await PageAsync(new { threadId = 1, startFrame = 1, levels = 0 }, allIds[1..]);
            await PageAsync(new { threadId = 1, startFrame = 1 }, allIds[1..]);
            await PageAsync(new { threadId = 1 }, allIds);
            await PageAsync(new { threadId = 1, startFrame = total - 1, levels = int.MaxValue }, total);
            await PageAsync(new { threadId = 1, startFrame = total, levels = 1 });
            await PageAsync(new { threadId = 1, startFrame = int.MaxValue, levels = int.MaxValue });

            if (!attach)
            {
                int frameId = caller.GetProperty("id").GetInt32();
                var scopes = (await RequestAsync("scopes", new { frameId })).GetProperty("body").GetProperty("scopes");
                int localsReference = VariableReference(Assert.Single(scopes.EnumerateArray()));
                Assert.Equal(frameId, localsReference);
                var args = Assert.Single(await ArrayVariablesAsync(RequestAsync, localsReference),
                    item => item.GetProperty("name").GetString() == "args");
                var evaluation = (await RequestAsync("evaluate", new { frameId, expression = "$args", context = "watch" })).GetProperty("body");
                Assert.Equal(VariableReference(args), VariableReference(evaluation));
                AssertVariable(Assert.Single(await ArrayVariablesAsync(RequestAsync, VariableReference(evaluation))), "[0]", "caller", 0);
                var top = (await RequestAsync("evaluate", new { expression = "$leaf" })).GetProperty("body");
                Assert.Equal("leaf", top.GetProperty("result").GetString());
            }

            foreach (var member in new[] { "startFrame", "levels" })
            foreach (var invalid in new object?[] { -1, 2147483648L, 1.5, "1", null, true })
                await RejectAsync(new Dictionary<string, object?> { ["threadId"] = 1, [member] = invalid }, $"'{member}'");
            await RejectAsync(new { threadId = 2 }, "PowerShell thread");
            await RejectAsync(new { threadId = "1" }, "'threadId'");
            await RejectAsync(new { }, "'threadId'");

            await RequestAsync("continue", new { threadId = 1 });
            if (terminal is null)
                await server.WaitForDebugEventAsync("terminated");
            else
                await WaitForTerminalOutputAsync(terminal, "stack-script-finished", timeout.Token);
            await RejectAsync(new { threadId = 1 }, "current debug state");
            await RequestAsync("disconnect", new { });
            if (terminal is not null)
            {
                await terminal.StandardInput.WriteLineAsync("exit");
                await terminal.WaitForExitAsync(timeout.Token);
            }

            async Task<JsonElement> RequestAsync(string command, object arguments)
            {
                var response = await server.DebugRequestAsync(command, arguments);
                Assert.True(response.GetProperty("success").GetBoolean(), response.GetRawText());
                return response;
            }

            async Task<JsonElement[]> PageAsync(object arguments, params int[] ids)
            {
                var body = (await RequestAsync("stackTrace", arguments)).GetProperty("body");
                Assert.Equal(total, body.GetProperty("totalFrames").GetInt32());
                var frames = body.GetProperty("stackFrames").EnumerateArray().ToArray();
                Assert.Equal(ids.Length, frames.Length);
                for (int i = 0; i < ids.Length; i++)
                {
                    int id = ids[i];
                    var (name, path, line) = expectedFrames[id - 1];
                    var expected = JsonSerializer.SerializeToElement(new { id, name, source = new { path }, line, column = 1 });
                    Assert.True(JsonElement.DeepEquals(expected, frames[i]), frames[i].GetRawText());
                }
                return frames;
            }

            async Task RejectAsync(object arguments, string error)
            {
                var response = await server.DebugRequestAsync("stackTrace", arguments);
                Assert.False(response.GetProperty("success").GetBoolean(), response.GetRawText());
                Assert.False(response.TryGetProperty("body", out _), response.GetRawText());
                Assert.Contains(error, response.GetProperty("message").GetString());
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
}
