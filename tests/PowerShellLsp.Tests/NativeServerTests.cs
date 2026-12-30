using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PowerShellLsp.Worker;
using Xunit.Abstractions;

public sealed partial class NativeServerTests(ITestOutputHelper output)
{
    private const string Uri = "file:///test.ps1";

    [Fact]
    public async Task WorkspaceReferencesIncludeNestedCallsAndDottedFunctionNames()
    {
        var directory = Directory.CreateTempSubdirectory("pow-workspace-dotted-");
        var library = new Uri(Path.Combine(directory.FullName, "lib.psm1")).AbsoluteUri;
        var caller = new Uri(Path.Combine(directory.FullName, "caller.ps1")).AbsoluteUri;
        const string libraryText = "function Get.Shared {}\n1 | ForEach-Object { Get.Shared }\n";
        const string callerText = "Get.Shared\n";
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "lib.psm1"), libraryText);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "caller.ps1"), callerText);
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri, lensNavigation: true, lensResolve: true);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = library, version = 1, text = libraryText } });
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = caller, version = 1, text = callerText } });

            var definition = await server.RequestAsync("textDocument/definition",
                new { textDocument = new { uri = caller }, position = new { line = 0, character = 2 } });
            Assert.Equal(library, definition.GetProperty("uri").GetString());
            async Task<(string, int)[]> References(string uri, int character) =>
                [.. (await server.RequestAsync("textDocument/references", new
                {
                    textDocument = new { uri }, position = new { line = 0, character },
                    context = new { includeDeclaration = false },
                })).EnumerateArray().Select(location => (location.GetProperty("uri").GetString()!,
                    location.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32())).Order()];
            var expected = new[] { (caller, 0), (library, 1) }.Order().ToArray();
            Assert.Equal(expected, await References(library, 12));
            Assert.Equal(expected, await References(caller, 2));
            var lens = Assert.Single((await server.RequestAsync("textDocument/codeLens",
                new { textDocument = new { uri = library } })).EnumerateArray());
            var resolved = await server.RequestAsync("codeLens/resolve", lens);
            Assert.Equal("2 references", resolved.GetProperty("command").GetProperty("title").GetString());
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("pow-d-d8175f01b2814a0687cfbd2ecaf61181", true)]
    [InlineData("pow-d-d8175f01b2814a0687cfbd2ecaf6118g", false)]
    [InlineData("pow-lsp-dap-d8175f01b2814a0687cfbd2ecaf61181", true)]
    [InlineData("pow-dap-d8175f01b2814a0687cfbd2ecaf61181", true)]
    [InlineData("pow-dap-d8175f01b2814a0687cfbd2ecaf6118g", false)]
    [InlineData("pow-lsp-dap-d8175f01b2814a0687cfbd2ecaf6118g", false)]
    [InlineData("dotnet-diagnostic-2997", false)]
    [InlineData(null, false)]
    public void DebugAttachOnlyAcceptsOwnedEndpointNames(string? name, bool expected) =>
        Assert.Equal(expected, DebugProtocol.IsTerminalPipeName(name));

    [Fact]
    public async Task DebugAdapterRejectsInvalidLaunchArgumentsAndBreakpointOptions()
    {
        string script = Path.GetTempFileName();
        try
        {
            await using var server = new NativeServer(pwshPath: "no-such-powershell-executable", dap: true);
            Assert.True((await server.DebugRequestAsync("initialize", new { })).GetProperty("success").GetBoolean());
            foreach (object args in new object[] { "one argument", new object[] { "literal", 42 } })
            {
                var invalid = await server.DebugRequestAsync("launch", new { script, args });
                Assert.False(invalid.GetProperty("success").GetBoolean());
                Assert.Contains("positional strings", invalid.GetProperty("message").GetString());
            }
            var logpoint = await server.DebugRequestAsync("setBreakpoints", new
            {
                source = new { path = script }, breakpoints = new[] { new { line = 1, logMessage = 42 } },
            });
            Assert.False(logpoint.GetProperty("success").GetBoolean());
            Assert.Contains("'logMessage' must be a string", logpoint.GetProperty("message").GetString());
            var invalidHitCount = await server.DebugRequestAsync("setBreakpoints", new
            {
                source = new { path = script }, breakpoints = new[] { new { line = 1, hitCondition = ">= 2" } },
            });
            Assert.False(invalidHitCount.GetProperty("success").GetBoolean());
            Assert.Contains("positive whole number", invalidHitCount.GetProperty("message").GetString());
            var emptyCondition = await server.DebugRequestAsync("setBreakpoints", new
            {
                source = new { path = script }, breakpoints = new[] { new { line = 1, condition = " " } },
            });
            Assert.False(emptyCondition.GetProperty("success").GetBoolean());
            Assert.Contains("breakpoint condition", emptyCondition.GetProperty("message").GetString());
            var wrongFrame = await server.DebugRequestAsync("evaluate", new { context = "repl", frameId = 2, expression = "1 + 1" });
            Assert.False(wrongFrame.GetProperty("success").GetBoolean());
            Assert.Contains("top stack frame", wrongFrame.GetProperty("message").GetString());
        }
        finally
        {
            File.Delete(script);
        }
    }

    [Fact]
    public async Task ConditionalBreakpointsUseTheRunningFrameAndCanBeReplacedAtTheSameLine()
    {
        var directory = Directory.CreateTempSubdirectory("pow-breakpoint-condition-");
        var script = Path.Combine(directory.FullName, "conditions.ps1");
        try
        {
            await File.WriteAllTextAsync(script, "foreach ($index in 1..5) {\n    $value = $index\n}\n");
            await using var server = new NativeServer(dap: true);

            async Task<JsonElement> Request(string command, object arguments)
            {
                var response = await server.DebugRequestAsync(command, arguments);
                Assert.True(response.GetProperty("success").GetBoolean(), response.GetRawText());
                return response;
            }

            object Breakpoint(string condition, string? hitCount = null)
            {
                var point = new Dictionary<string, object> { ["line"] = 2, ["condition"] = condition };
                if (hitCount is not null)
                    point.Add("hitCondition", hitCount);
                return new { source = new { path = script }, breakpoints = new[] { point } };
            }

            async Task<string?> CurrentIndex()
            {
                await server.WaitForDebugEventAsync("stopped");
                var evaluated = await Request("evaluate", new { context = "watch", expression = "$index" });
                return evaluated.GetProperty("body").GetProperty("result").GetString();
            }

            var initialize = await Request("initialize", new { });
            Assert.True(initialize.GetProperty("body").GetProperty("supportsConditionalBreakpoints").GetBoolean());
            Assert.True(initialize.GetProperty("body").GetProperty("supportsHitConditionalBreakpoints").GetBoolean());
            await Request("launch", new { script });
            await server.WaitForDebugEventAsync("initialized");
            await Request("setBreakpoints", Breakpoint("$index -eq 2 # second iteration"));
            await Request("configurationDone", new { });
            Assert.Equal("2", await CurrentIndex());

            var invalid = await server.DebugRequestAsync("setBreakpoints", Breakpoint("Get-Variable index"));
            Assert.False(invalid.GetProperty("success").GetBoolean());
            Assert.Contains("not commands", invalid.GetProperty("message").GetString());
            await Request("setBreakpoints", Breakpoint("$index -ge 3", "2"));
            await Request("continue", new { threadId = 1 });
            Assert.Equal("4", await CurrentIndex());

            await Request("setBreakpoints", Breakpoint("1 / 0"));
            await Request("continue", new { threadId = 1 });
            List<string> output = [];
            await server.WaitForDebugEventAsync("stopped", output);
            Assert.Contains("PowerShell breakpoint condition failed", string.Join("", output));
            await Request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");
            await Request("disconnect", new { });
        }
        finally
        {
            File.Delete(script);
            directory.Delete();
        }
    }

    [Fact]
    public async Task DebugConsoleReportsExpiredEvaluationAndKeepsTheFrameStopped()
    {
        var directory = Directory.CreateTempSubdirectory("pow-debug-timeout-");
        var script = Path.Combine(directory.FullName, "slow.ps1");
        try
        {
            await File.WriteAllTextAsync(script, """
                Add-Type 'public sealed class SlowDebugOperand { public static int operator +(SlowDebugOperand operand, int addend) { System.Threading.Thread.Sleep(5400); return addend; } }'
                $slow = [SlowDebugOperand]::new()
                $answer = 42
                """);
            await using var server = new NativeServer(dap: true);

            async Task<JsonElement> Request(string command, object arguments)
            {
                var response = await server.DebugRequestAsync(command, arguments);
                Assert.True(response.GetProperty("success").GetBoolean(), response.GetRawText());
                return response;
            }

            await Request("initialize", new { });
            await Request("launch", new { script });
            await server.WaitForDebugEventAsync("initialized");
            await Request("setBreakpoints", new { source = new { path = script }, breakpoints = new[] { new { line = 3 } } });
            await Request("configurationDone", new { });
            await server.WaitForDebugEventAsync("stopped");

            var expired = await server.DebugRequestAsync("evaluate", new { context = "repl", expression = "$slow + 1" });
            Assert.False(expired.GetProperty("success").GetBoolean());
            Assert.Contains("five-second deadline", expired.GetProperty("message").GetString());
            var retry = await Request("evaluate", new { context = "repl", expression = "6 * 7" });
            Assert.Equal("42", retry.GetProperty("body").GetProperty("result").GetString());

            await Request("continue", new { threadId = 1 });
            await server.WaitForDebugEventAsync("terminated");
            await Request("disconnect", new { });
        }
        finally
        {
            File.Delete(script);
            directory.Delete();
        }
    }

    [Fact]
    public async Task InitializeAndShutdownDoNotNeedPowerShell()
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        await server.InitializeAsync(rootUri: new Uri(Path.GetTempPath()).AbsoluteUri);
        Assert.Empty((await server.RequestAsync("workspace/symbol", new { query = "" })).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 10)]
    public async Task RegionFoldingUsesCommentTokensAndNegotiatedLabels(bool labels, int limit)
    {
        const string text = "  #REGION Outer\r\n'#endregion'\r\n#region Inner\r\n1\r\n" +
            "#endregion\r\n1 #endregion\r\n#EndRegion\r\n#regionUnmatched\r\n" +
            "'#region String'\r\n# end\r\n#region Unclosed\r\n";
        await using var server = new NativeServer();
        await server.InitializeAsync(foldingRange: new { rangeLimit = limit, foldingRange = new { collapsedText = labels } });
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text } });
        var folds = (await server.RequestAsync("textDocument/foldingRange", new { textDocument = new { uri = Uri } }))
            .EnumerateArray().ToArray();

        Assert.Equal(labels ? new[] { (0, 6) } : new[] { (0, 6), (2, 4) },
            folds.Select(fold => (fold.GetProperty("startLine").GetInt32(), fold.GetProperty("endLine").GetInt32())));
        Assert.All(folds, fold => Assert.Equal("region", fold.GetProperty("kind").GetString()));
        Assert.Equal(labels, folds[0].TryGetProperty("collapsedText", out var label));
        if (labels)
            Assert.Equal("Outer", label.GetString());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FunctionLensesRequireEditorNavigationAndRejectStaleCommands(bool navigation)
    {
        const string text = "function Get-LensValue {}\nfunction Invoke-Wrapper { GET-LENSVALUE }\nget-lensvalue\n";
        await using var server = new NativeServer();
        await server.InitializeAsync(lensNavigation: navigation);
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text } });
        var lenses = await server.RequestAsync("textDocument/codeLens", new { textDocument = new { uri = Uri } });
        if (navigation)
        {
            var lens = Assert.Single(lenses.EnumerateArray());
            var command = lens.GetProperty("command");
            Assert.Equal("Go to first of 2 local calls", command.GetProperty("title").GetString());
            Assert.Equal("Jump to line 2, where Get-LensValue is called in this script.", command.GetProperty("tooltip").GetString());
            var target = Assert.Single(command.GetProperty("arguments").EnumerateArray());
            Assert.Equal(text.IndexOf("GET-LENSVALUE", StringComparison.Ordinal), target.GetProperty("start").GetInt32());
            var opened = await server.ExchangeAsync("workspace/executeCommand", command, parameters =>
            {
                var expected = JsonSerializer.SerializeToElement(new { uri = Uri, takeFocus = true, selection = Range(1, 26, 1, 39) });
                Assert.True(JsonElement.DeepEquals(expected, parameters), parameters.GetRawText());
                return true;
            });
            Assert.Equal(JsonValueKind.Null, opened.GetProperty("result").ValueKind);
            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri = Uri, version = 2 },
                contentChanges = new[] { new { text = "\n" + text } },
            });
            var stale = await server.ExchangeAsync("workspace/executeCommand", command);
            Assert.Equal(-32801, stale.GetProperty("error").GetProperty("code").GetInt32());
        }
        else
        {
            Assert.Empty(lenses.EnumerateArray());
        }
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task DotSourcedDefinitionsAndReferencesRespectOrderAndUnsavedAmbiguity()
    {
        var directory = Directory.CreateTempSubdirectory("pow-dependency-");
        var library = Path.Combine(directory.FullName, "helper.ps1");
        var other = Path.Combine(directory.FullName, "other.ps1");
        var source = new Uri(Path.Combine(directory.FullName, "main.ps1")).AbsoluteUri;
        var consumer = new Uri(Path.Combine(directory.FullName, "consumer.ps1")).AbsoluteUri;
        var libraryUri = new Uri(library).AbsoluteUri;
        var otherUri = new Uri(other).AbsoluteUri;
        const string helper = "function Get-ImportedValue { throw 'not executed' }\n";
        const string imports = ". \"$PSScriptRoot/helper.ps1\"\n. \"$PSScriptRoot/other.ps1\"\n";
        try
        {
            await File.WriteAllTextAsync(library, helper);
            await File.WriteAllTextAsync(other, "function Get-OtherValue {}\n");
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            Task Open(string uri, string text) => server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text } });
            Task<JsonElement> Definition(int line) => server.RequestAsync("textDocument/definition",
                new { textDocument = new { uri = source }, position = new { line, character = 3 } });
            await Open(source, "Get-ImportedValue\n" + imports + "get-importedvalue\n");
            await Open(consumer, ". \"$PSScriptRoot/helper.ps1\"\nGet-ImportedValue\n");

            // A call before the dot-source falls back to the workspace declaration by name.
            Assert.Equal(libraryUri, (await Definition(0)).GetProperty("uri").GetString());
            var definition = await Definition(3);
            Assert.Equal(libraryUri, definition.GetProperty("uri").GetString());
            Assert.Equal(0, definition.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());

            await Open(libraryUri, "\n" + helper);
            definition = await Definition(3);
            Assert.Equal(1, definition.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
            var references = await server.RequestAsync("textDocument/references",
                new { textDocument = new { uri = libraryUri }, position = new { line = 1, character = 12 }, context = new { includeDeclaration = false } });
            Assert.Equal(new[] { source, source, consumer }, references.EnumerateArray().Select(reference => reference.GetProperty("uri").GetString()));

            await Open(otherUri, "function Get-ImportedValue {}\n");
            Assert.Equal(new[] { libraryUri, otherUri },
                (await Definition(3)).EnumerateArray().Select(location => location.GetProperty("uri").GetString()));
            references = await server.RequestAsync("textDocument/references",
                new { textDocument = new { uri = libraryUri }, position = new { line = 1, character = 12 }, context = new { includeDeclaration = false } });
            Assert.Equal(new[] { source, source, consumer }, references.EnumerateArray().Select(reference => reference.GetProperty("uri").GetString()));
            await server.SendAsync("textDocument/didClose", null, new { textDocument = new { uri = otherUri } });
            Assert.Equal(libraryUri, (await Definition(3)).GetProperty("uri").GetString());
            await server.ShutdownAsync();
        }
        finally
        {
            File.Delete(library);
            File.Delete(other);
            directory.Delete();
        }
    }

    [Fact]
    public async Task WorkspaceFunctionNavigationPrefersOpenBuffersAndFollowsWatchedFiles()
    {
        var directory = Directory.CreateTempSubdirectory("pow-workspace-nav-");
        string PathOf(string name) => Path.Combine(directory.FullName, name);
        string UriOf(string name) => new Uri(PathOf(name)).AbsoluteUri;
        const string library = "function Get-Shared {}\nfunction Get-Twice {}\n";
        const string caller = "Get-Shared\nget-shared -Name x\nGet-Twice\n";
        try
        {
            await File.WriteAllTextAsync(PathOf("lib.psm1"), library);
            await File.WriteAllTextAsync(PathOf("caller.ps1"), caller);
            await File.WriteAllTextAsync(PathOf("other.ps1"), "function Get-Twice {}\nGet-Shared\n");
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri);
            Task Open(string name, string text) => server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = UriOf(name), version = 1, text } });
            Task<JsonElement> At(string method, string name, int line, int character) => server.RequestAsync(method,
                new { textDocument = new { uri = UriOf(name) }, position = new { line, character }, context = new { includeDeclaration = true } });
            static (string, int) Key(JsonElement location) => (location.GetProperty("uri").GetString()!,
                location.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
            async Task<(string, int)[]> References(int line) =>
                [.. (await At("textDocument/references", "lib.psm1", line, 12)).EnumerateArray().Select(Key).Order()];

            await Open("caller.ps1", caller);
            var definition = await At("textDocument/definition", "caller.ps1", 0, 2);
            Assert.Equal((UriOf("lib.psm1"), 0), Key(definition));
            Assert.Equal(9, definition.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
            Assert.Equal(new[] { (UriOf("lib.psm1"), 1), (UriOf("other.ps1"), 0) },
                (await At("textDocument/declaration", "caller.ps1", 2, 2)).EnumerateArray().Select(Key).Order());

            await Open("lib.psm1", "\n" + library + "Get-Shared\n");
            Assert.Equal((UriOf("lib.psm1"), 1), Key(await At("textDocument/definition", "caller.ps1", 1, 2)));
            Assert.Equal(new[] { (UriOf("caller.ps1"), 0), (UriOf("caller.ps1"), 1), (UriOf("lib.psm1"), 1),
                (UriOf("lib.psm1"), 3), (UriOf("other.ps1"), 1) }, await References(1));
            var fromCall = await server.RequestAsync("textDocument/references", new
            {
                textDocument = new { uri = UriOf("caller.ps1") }, position = new { line = 0, character = 2 },
                context = new { includeDeclaration = false },
            });
            Assert.Equal(4, fromCall.GetArrayLength());

            await Open("other.ps1", "function Get-Twice {}\n");
            Assert.Equal(new[] { (UriOf("caller.ps1"), 0), (UriOf("caller.ps1"), 1), (UriOf("lib.psm1"), 1),
                (UriOf("lib.psm1"), 3) }, await References(1));

            await File.WriteAllTextAsync(PathOf("added.ps1"), "\nGet-Shared\n");
            await server.SendAsync("workspace/didChangeWatchedFiles", null,
                new { changes = new[] { new { uri = UriOf("added.ps1"), type = 1 } } });
            Assert.Contains((UriOf("added.ps1"), 1), await References(1));
            Assert.Equal(JsonValueKind.Null, (await At("textDocument/references", "caller.ps1", 1, 17)).ValueKind);
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReferenceLensesResolveWorkspaceCountsAndRejectStaleLenses(bool showReferencesCommand)
    {
        var directory = Directory.CreateTempSubdirectory("pow-reference-lens-");
        var libraryPath = Path.Combine(directory.FullName, "lib.psm1");
        var callerPath = Path.Combine(directory.FullName, "caller.ps1");
        var library = new Uri(libraryPath).AbsoluteUri;
        var caller = new Uri(callerPath).AbsoluteUri;
        const string text = "function Get-Shared {}\nfunction Get-Unused {}\n";
        try
        {
            await File.WriteAllTextAsync(libraryPath, text);
            await File.WriteAllTextAsync(callerPath, "Get-Shared\n\nGet-Shared\n");
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri, lensNavigation: true,
                lensResolve: true, initializationOptions: new { showReferencesCommand });
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = library, version = 1, text } });

            var lenses = (await server.RequestAsync("textDocument/codeLens", new { textDocument = new { uri = library } }))
                .EnumerateArray().ToArray();
            Assert.Equal(2, lenses.Length);
            Assert.All(lenses, lens => Assert.False(lens.TryGetProperty("command", out _)));
            var shared = (await server.RequestAsync("codeLens/resolve", lenses[0])).GetProperty("command");
            Assert.Equal("2 references", shared.GetProperty("title").GetString());
            var unused = (await server.RequestAsync("codeLens/resolve", lenses[1])).GetProperty("command");
            Assert.Equal("0 references", unused.GetProperty("title").GetString());
            if (showReferencesCommand)
            {
                Assert.Equal("pow.showReferences", shared.GetProperty("command").GetString());
                var argument = Assert.Single(shared.GetProperty("arguments").EnumerateArray());
                Assert.Equal(library, argument.GetProperty("uri").GetString());
                Assert.True(JsonElement.DeepEquals(lenses[0].GetProperty("range").GetProperty("start"), argument.GetProperty("position")));
                Assert.Equal(new[] { 0, 2 }, argument.GetProperty("locations").EnumerateArray().Select(location =>
                    location.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32()));
            }
            else
            {
                Assert.Equal("pow.showFirstCall", shared.GetProperty("command").GetString());
                Assert.Equal("", unused.GetProperty("command").GetString());
                var opened = await server.ExchangeAsync("workspace/executeCommand", shared, parameters =>
                {
                    var expected = JsonSerializer.SerializeToElement(new { uri = caller, takeFocus = true, selection = Range(0, 0, 0, 10) });
                    Assert.True(JsonElement.DeepEquals(expected, parameters), parameters.GetRawText());
                    return true;
                });
                Assert.Equal(JsonValueKind.Null, opened.GetProperty("result").ValueKind);

                await File.WriteAllTextAsync(callerPath, "\nGet-Shared\n\nGet-Shared\n");
                var staleCall = await server.ExchangeAsync("workspace/executeCommand", shared);
                Assert.Equal(-32801, staleCall.GetProperty("error").GetProperty("code").GetInt32());

                await server.SendAsync("textDocument/didOpen", null,
                    new { textDocument = new { uri = caller, version = 1, text = "Get-Shared\n\nGet-Shared\n" } });
                var openedBuffer = await server.ExchangeAsync("workspace/executeCommand", shared, parameters =>
                {
                    var expected = JsonSerializer.SerializeToElement(new { uri = caller, takeFocus = true, selection = Range(0, 0, 0, 10) });
                    Assert.True(JsonElement.DeepEquals(expected, parameters), parameters.GetRawText());
                    return true;
                });
                Assert.Equal(JsonValueKind.Null, openedBuffer.GetProperty("result").ValueKind);
            }

            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri = library, version = 2 },
                contentChanges = new[] { new { text = "\n" + text } },
            });
            var stale = await server.ExchangeAsync("codeLens/resolve", lenses[0]);
            Assert.Equal(-32801, stale.GetProperty("error").GetProperty("code").GetInt32());
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WorkspaceReferencesReportProgressOnlyForTheFirstScan()
    {
        var directory = Directory.CreateTempSubdirectory("pow-reference-progress-");
        var callerPath = Path.Combine(directory.FullName, "caller.ps1");
        var caller = new Uri(callerPath).AbsoluteUri;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "lib.psm1"), "function Get-Shared {}\n");
            await File.WriteAllTextAsync(callerPath, "Get-Shared\n");
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri, workDoneProgress: true);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = caller, version = 1, text = "Get-Shared\n" } });

            async Task<string[]> Progress(int id)
            {
                await server.SendAsync("textDocument/references", id, new
                {
                    textDocument = new { uri = caller }, position = new { line = 0, character = 2 },
                    context = new { includeDeclaration = true }, workDoneToken = $"scan-{id}",
                });
                var kinds = new List<string>();
                while (true)
                {
                    var message = await server.ReadAsync();
                    if (message.TryGetProperty("id", out var response))
                    {
                        Assert.Equal(id, response.GetInt32());
                        Assert.Equal(2, message.GetProperty("result").GetArrayLength());
                        return [.. kinds];
                    }
                    Assert.Equal("$/progress", message.GetProperty("method").GetString());
                    var value = message.GetProperty("params").GetProperty("value");
                    kinds.Add(value.GetProperty("kind").GetString()!);
                    if (value.TryGetProperty("title", out var title))
                        Assert.Equal("Indexing PowerShell workspace", title.GetString());
                }
            }
            Assert.Equal(new[] { "begin", "end" }, await Progress(900));
            Assert.Empty(await Progress(901));
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WorkspaceChangesRefreshResolvedReferenceLensesWhenSupported()
    {
        var directory = Directory.CreateTempSubdirectory("pow-lens-refresh-");
        var library = new Uri(Path.Combine(directory.FullName, "lib.psm1")).AbsoluteUri;
        var caller = new Uri(Path.Combine(directory.FullName, "caller.ps1")).AbsoluteUri;
        const string text = "function Get-Shared {}\n";
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "caller.ps1"), "Get-Shared\n");
            await using var server = new NativeServer();
            await server.InitializeAsync(rootUri: new Uri(directory.FullName).AbsoluteUri, lensNavigation: true,
                lensResolve: true, codeLensRefresh: true);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = library, version = 1, text } });
            var lens = Assert.Single((await server.RequestAsync("textDocument/codeLens",
                new { textDocument = new { uri = library } })).EnumerateArray());
            Assert.Equal("1 reference", (await server.RequestAsync("codeLens/resolve", lens))
                .GetProperty("command").GetProperty("title").GetString());

            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = caller, version = 1, text = "" } });
            var refresh = await server.ReadAsync();
            Assert.Equal("workspace/codeLens/refresh", refresh.GetProperty("method").GetString());
            await server.SendFrameAsync(new { jsonrpc = "2.0", id = refresh.GetProperty("id"), result = (object?)null });
            Assert.Equal("0 references", (await server.RequestAsync("codeLens/resolve", lens))
                .GetProperty("command").GetProperty("title").GetString());
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TypeHierarchyUsesLocalClassesAndRejectsCyclesAndStaleItems()
    {
        const string text = "class Base {}\nclass Derived : base {}\nclass Leaf : Derived {}\n" +
            "enum Color { Red }\n[DERIVED]::new()\n[DateTime]::Now\nclass A : B {}\nclass B : A {}\n";
        var textDocument = new { uri = Uri };
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text } });

        Task<JsonElement> At(string method, int line, int character) =>
            server.RequestAsync(method, new { textDocument, position = new { line, character } });
        async Task<JsonElement> Prepare(int line, int character) =>
            Assert.Single((await At("textDocument/prepareTypeHierarchy", line, character)).EnumerateArray());
        Task<JsonElement> Related(string direction, JsonElement item) =>
            server.RequestAsync("typeHierarchy/" + direction, new { item });

        var location = await At("textDocument/typeDefinition", 4, 2);
        var start = location.GetProperty("range").GetProperty("start");
        Assert.Equal(1, start.GetProperty("line").GetInt32());
        Assert.Equal(6, start.GetProperty("character").GetInt32());
        Assert.Equal(JsonValueKind.Null, (await At("textDocument/typeDefinition", 5, 2)).ValueKind);

        var derived = await Prepare(4, 2);
        Assert.Equal("Derived", derived.GetProperty("name").GetString());
        var parent = Assert.Single((await Related("supertypes", derived)).EnumerateArray());
        Assert.Equal("Base", parent.GetProperty("name").GetString());
        var child = Assert.Single((await Related("subtypes", derived)).EnumerateArray());
        Assert.Equal("Leaf", child.GetProperty("name").GetString());
        Assert.Empty((await Related("supertypes", await Prepare(6, 6))).EnumerateArray());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = text.Replace("class Leaf : Derived", "class Leaf : Base", StringComparison.Ordinal) } },
        });
        Assert.Empty((await Related("subtypes", derived)).EnumerateArray());
        var refreshed = await Prepare(4, 2);
        Assert.Empty((await Related("subtypes", refreshed)).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task InlayHintsStayInsideTheRequestedRangeAndDoNotGuessNamedArguments()
    {
        const string text = "function Show-Pair($First, $Second) {}\nShow-Pair 'apple' 42\nShow-Pair -First apple -Second 42\n";
        var textDocument = new { uri = Uri };
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text } });

        var response = await server.RequestAsync("textDocument/inlayHint", new { textDocument, range = Range(1, 17, 3, 0) });
        var hint = Assert.Single(response.EnumerateArray());
        Assert.Equal("-Second:", hint.GetProperty("label").GetString());
        Assert.Equal(18, hint.GetProperty("position").GetProperty("character").GetInt32());
        Assert.Equal(2, hint.GetProperty("kind").GetInt32());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = text + "& $dynamicCommand\n" } },
        });
        response = await server.RequestAsync("textDocument/inlayHint", new { textDocument, range = Range(0, 0, 3, 0) });
        Assert.Empty(response.EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CallHierarchyGroupsCaseInsensitiveCallsAndUsesCurrentDocumentVersion()
    {
        const string text = "function Get-Leaf {}\nfunction Get-Caller {\n  Get-Leaf\n  get-leaf\n  Write-Output { Get-Leaf }\n}\n";
        var textDocument = new { uri = Uri };
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text } });

        var position = new { line = 2, character = 4 };
        async Task<JsonElement> Prepare() => Assert.Single((await server.RequestAsync("textDocument/prepareCallHierarchy",
            new { textDocument, position })).EnumerateArray());
        var callee = await Prepare();
        Assert.Equal("Get-Leaf", callee.GetProperty("name").GetString());
        var incoming = Assert.Single((await server.RequestAsync("callHierarchy/incomingCalls", new { item = callee })).EnumerateArray());
        var caller = incoming.GetProperty("from");
        Assert.Equal("Get-Caller", caller.GetProperty("name").GetString());
        Assert.Equal(new[] { 2, 3 }, incoming.GetProperty("fromRanges").EnumerateArray()
            .Select(range => range.GetProperty("start").GetProperty("line").GetInt32()));
        var outgoing = Assert.Single((await server.RequestAsync("callHierarchy/outgoingCalls", new { item = caller })).EnumerateArray());
        Assert.Equal("Get-Leaf", outgoing.GetProperty("to").GetProperty("name").GetString());
        var declaration = await server.RequestAsync("textDocument/declaration", new { textDocument, position });
        Assert.Equal(0, declaration.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = text.Replace("  get-leaf\n", "", StringComparison.Ordinal) } },
        });
        Assert.Empty((await server.RequestAsync("callHierarchy/incomingCalls", new { item = callee })).EnumerateArray());
        var refreshed = Assert.Single((await server.RequestAsync("callHierarchy/incomingCalls", new { item = await Prepare() })).EnumerateArray());
        Assert.Single(refreshed.GetProperty("fromRanges").EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task WorkspaceSymbolsFollowOpenBuffersWatchedFilesAndWorkspaceFolders()
    {
        var directory = Directory.CreateTempSubdirectory("pow-index-");
        try
        {
            var first = directory.CreateSubdirectory("first");
            var second = directory.CreateSubdirectory("second");
            string path = Path.Combine(first.FullName, "script.ps1");
            string uri = new Uri(path).AbsoluteUri;
            string text = "throw 'Not executed'\nfunction Get-IndexDisk {}";
            await File.WriteAllTextAsync(path, text);
            await File.WriteAllTextAsync(Path.Combine(second.FullName, "module.psm1"), "function Get-IndexNext {}");
            await File.WriteAllTextAsync(Path.Combine(first.FullName, "oversize.psm1"),
                "function Get-IndexLarge {}\n" + new string(' ', 256 * 1024));
            await File.WriteAllTextAsync(Path.Combine(first.CreateSubdirectory("node_modules").FullName, "ignore.ps1"),
                "function Get-IndexIgnored {}");

            var oldFolder = new { uri = new Uri(first.FullName).AbsoluteUri, name = "first" };
            var newFolder = new { uri = new Uri(second.FullName).AbsoluteUri, name = "second" };
            await using var server = new NativeServer();
            await server.InitializeAsync(workspaceUris: [oldFolder.uri]);
            async Task<JsonElement> SearchAsync() => Assert.Single(
                (await server.RequestAsync("workspace/symbol", new { query = "getind" })).EnumerateArray());

            var onDisk = await SearchAsync();
            Assert.Equal("Get-IndexDisk", onDisk.GetProperty("name").GetString());
            Assert.Equal(uri, onDisk.GetProperty("location").GetProperty("uri").GetString());
            Assert.Equal(1, onDisk.GetProperty("location").GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());

            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text = "function Get-IndexOpen {}", languageId = "powershell" } });
            Assert.Equal("Get-IndexOpen", (await SearchAsync()).GetProperty("name").GetString());
            await server.SendAsync("textDocument/didClose", null, new { textDocument = new { uri } });
            Assert.Equal("Get-IndexDisk", (await SearchAsync()).GetProperty("name").GetString());

            var modified = File.GetLastWriteTimeUtc(path);
            await File.WriteAllTextAsync(path, text.Replace("IndexDisk", "IndexSave", StringComparison.Ordinal));
            File.SetLastWriteTimeUtc(path, modified);
            await server.SendAsync("workspace/didChangeWatchedFiles", null, new { changes = new[] { new { uri, type = 2 } } });
            Assert.Equal("Get-IndexSave", (await SearchAsync()).GetProperty("name").GetString());

            await server.SendAsync("workspace/didChangeWorkspaceFolders", null,
                new { @event = new { added = new[] { newFolder }, removed = new[] { oldFolder } } });
            Assert.Equal("Get-IndexNext", (await SearchAsync()).GetProperty("name").GetString());
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WorkspaceFunctionSymbolsRetainNestedFiltersAndExtentsOnMalformedDiskScripts()
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"workspace-functions-{Guid.NewGuid():N}"));
        try
        {
            string path = Path.Combine(directory.FullName, "script.ps1");
            string uri = new Uri(path).AbsoluteUri;
            const string filter = "filter Get-WsFnNested { $_ }";
            await File.WriteAllTextAsync(path, "function Get-WsFnOuter {\r\n" +
                $"    {filter}\r\n}}\r\n# function Get-WsFnComment {{}}\r\nfunction Unrelated {{");

            await using var server = new NativeServer();
            await server.InitializeAsync(workspaceUris: [new Uri(directory.FullName).AbsoluteUri]);
            var matches = (await server.RequestAsync("workspace/symbol", new { query = " wsfn " })).EnumerateArray().ToArray();
            Assert.Equal(new[] { "Get-WsFnOuter", "Get-WsFnNested" },
                matches.Select(symbol => symbol.GetProperty("name").GetString()));
            Assert.Equal(12, matches[1].GetProperty("kind").GetInt32());
            var location = matches[1].GetProperty("location");
            Assert.Equal(uri, location.GetProperty("uri").GetString());
            Assert.Equal(JsonSerializer.Serialize(Range(1, 4, 1, 4 + filter.Length)), location.GetProperty("range").GetRawText());
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DocumentLinksResolveAgainstTheScriptDirectoryAndTrackUnsavedChanges()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        string directory = Path.GetTempPath();
        var uri = new Uri(Path.Combine(directory, "consumer.ps1")).AbsoluteUri;
        var textDocument = new { uri };
        const string text = ". \"$PSScriptRoot/old.ps1\"\r\n";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri, version = 1, text, languageId = "powershell" } });

        var links = (await server.RequestAsync("textDocument/documentLink", new { textDocument })).EnumerateArray().ToArray();
        var link = Assert.Single(links);
        Assert.Equal(new Uri(Path.Combine(directory, "old.ps1")).AbsoluteUri, link.GetProperty("target").GetString());
        Assert.Equal(JsonSerializer.Serialize(Range(0, 2, 0, 25)), link.GetProperty("range").GetRawText());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { text = ". \"${PSScriptRoot}/new.ps1\"" } },
        });
        var edited = Assert.Single((await server.RequestAsync("textDocument/documentLink", new { textDocument })).EnumerateArray());
        Assert.Equal(new Uri(Path.Combine(directory, "new.ps1")).AbsoluteUri, edited.GetProperty("target").GetString());
        Assert.Empty((await server.RequestAsync("textDocument/documentLink",
            new { textDocument = new { uri = "untitled:Untitled-1" } })).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignatureHelpHighlightsExactNamedParametersAndNegotiatesUnmatchedOnes(bool? noActiveParameterSupport)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(signatureHelp: noActiveParameterSupport is { } support
            ? new { signatureInformation = new { noActiveParameterSupport = support } } : null);
        var textDocument = new { uri = Uri };
        const string text = "function Get-Example { param([string] $Name, [switch] $Mode) }\n" +
            "get-example -MODE\nget-example -Mo\nfunction Nested { get-example -Mode }\n& $command\nif (";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });

        var help = await server.RequestAsync("textDocument/signatureHelp", new { textDocument, position = new { line = 1, character = 17 } });
        Assert.Equal(0, help.GetProperty("activeSignature").GetInt32());
        Assert.Equal(1, help.GetProperty("activeParameter").GetInt32());
        CheckSignature(help);

        var unmatched = await server.RequestAsync("textDocument/signatureHelp",
            new { textDocument, position = new { line = 2, character = 15 } });
        if (noActiveParameterSupport == true)
        {
            Assert.Equal(JsonValueKind.Null, unmatched.GetProperty("activeParameter").ValueKind);
            CheckSignature(unmatched);
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, unmatched.ValueKind);
        }

        var nested = await server.RequestAsync("textDocument/signatureHelp",
            new { textDocument, position = new { line = 3, character = 34 } });
        Assert.Equal(JsonValueKind.Null, nested.ValueKind);
        await server.ShutdownAsync();

        static void CheckSignature(JsonElement reply)
        {
            var signature = Assert.Single(reply.GetProperty("signatures").EnumerateArray());
            Assert.Equal("Get-Example -Name -Mode", signature.GetProperty("label").GetString());
            Assert.Equal<string?>(["-Name", "-Mode"], signature.GetProperty("parameters").EnumerateArray()
                .Select(parameter => parameter.GetProperty("label").GetString()));
        }
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    public async Task SignatureHelpUsesExactPositionalLiteralSpans(string encoding)
    {
        await using var server = new NativeServer();
        await InitializePositionEncodingAsync(server, [encoding], encoding);
        var textDocument = new { uri = Uri };
        const string call = "show-pair 'a🦚 b'   42  ";
        const string text = "function Show-Pair($First, $Second) {}\r\n" + call + "\r\n";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text } });

        int firstStart = call.IndexOf('\'');
        int firstEnd = call.LastIndexOf('\'') + 1;
        int secondStart = call.IndexOf("42", StringComparison.Ordinal);
        int secondEnd = secondStart + 2;
        foreach (var (index, active) in new (int, int?)[]
        {
            (firstStart - 1, null), (firstStart, 0), (firstEnd - 2, 0), (firstEnd, 0),
            (firstEnd + 1, null), (secondStart, 1), (secondEnd, 1), (secondEnd + 1, null),
        })
        {
            int character = Column(index);
            var help = await server.RequestAsync("textDocument/signatureHelp",
                new { textDocument, position = new { line = 1, character } });
            if (active is null)
            {
                Assert.Equal(JsonValueKind.Null, help.ValueKind);
                continue;
            }
            Assert.Equal(0, help.GetProperty("activeSignature").GetInt32());
            Assert.Equal(active.Value, help.GetProperty("activeParameter").GetInt32());
            var signature = Assert.Single(help.GetProperty("signatures").EnumerateArray());
            Assert.Equal("Show-Pair -First -Second", signature.GetProperty("label").GetString());
            Assert.Equal<string?>(["-First", "-Second"], signature.GetProperty("parameters").EnumerateArray()
                .Select(parameter => parameter.GetProperty("label").GetString()));
        }

        var inlays = await server.RequestAsync("textDocument/inlayHint",
            new { textDocument, range = Range(1, Column(firstEnd), 1, Column(secondEnd)) });
        var second = Assert.Single(inlays.EnumerateArray());
        Assert.Equal("-Second:", second.GetProperty("label").GetString());
        Assert.Equal(Column(secondStart), second.GetProperty("position").GetProperty("character").GetInt32());
        await server.ShutdownAsync();

        int Column(int index) => encoding == "utf-8" ? Encoding.UTF8.GetByteCount(call.AsSpan(0, index)) : index;
    }

    [Fact]
    public async Task SignatureHelpDoesNotGuessUnsupportedPositionalArguments()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        const string simple = "function Show-Pair($First, $Second) {}";
        var cases = new (string Declaration, string Usage, string Suffix)[]
        {
            (simple, "Show-Pair 'apple' $(Get-Date)", ""),
            (simple, "Show-Pair 'apple' @options", ""),
            (simple, "Show-Pair 'apple' -Second 42", ""),
            (simple, "Show-Pair 'apple' 42 43", ""),
            (simple, "Show-Pair 'apple' -42", ""),
            (simple, "Show-Pair 'apple' | Write-Output", ""),
            (simple, "Show-Pair 'apple' > out.txt", ""),
            (simple, "function Nested { Show-Pair 'apple' }", ""),
            (simple + "; " + simple, "Show-Pair 'apple'", ""),
            ("function Show-Pair { [CmdletBinding()] param($First, $Second) }", "Show-Pair 'apple'", ""),
            ("function Show-Pair { param($First) dynamicparam {} }", "Show-Pair 'apple'", ""),
            (simple, "Show-Pair 'apple'", "\n& $command"),
            (simple, "Show-Pair 'apple'", "\nif ("),
        };
        for (int i = 0; i < cases.Length; i++)
        {
            var (declaration, usage, suffix) = cases[i];
            var textDocument = new { uri = $"untitled:PositionalSignature{i}" };
            await server.SendAsync("textDocument/didOpen", null, new
            {
                textDocument = new { textDocument.uri, version = 1, text = $"{declaration}\n{usage}{suffix}" },
            });
            var reply = await server.RequestAsync("textDocument/signatureHelp", new
            {
                textDocument, position = new { line = 1, character = usage.IndexOf("'apple'", StringComparison.Ordinal) + 2 },
            });
            Assert.Equal(JsonValueKind.Null, reply.ValueKind);
        }
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task DefinitionUsesTheDeclaredParameterRangeAfterUnsavedUtf8Edits()
    {
        await using var server = new NativeServer();
        await server.RequestAsync("initialize", new
        {
            capabilities = new
            {
                general = new { positionEncodings = new[] { "utf-8" } },
                textDocument = new { diagnostic = new { } },
            },
        });
        await server.SendAsync("initialized", null, new { });
        var textDocument = new { uri = Uri };
        const string call = "show-options -nAME:'value'";
        const string initial = "function Show-Options($Label = '🦚', $Name) {}";
        const string edited = "function Show-Options { param($Label = '🦚', [string] $Name) }";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = $"{initial}\r\n{call}" } });
        await CheckTargetAsync(initial);
        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = $"{edited}\r\n{call}" } },
        });
        await CheckTargetAsync(edited);

        int colon = call.IndexOf(':');
        foreach (int character in new[] { colon, colon + 1 })
            Assert.Equal(JsonValueKind.Null, (await NavigateAsync("textDocument/definition", character)).ValueKind);
        Assert.Equal(JsonValueKind.Null, (await NavigateAsync("textDocument/declaration", colon - 1)).ValueKind);
        await server.ShutdownAsync();

        async Task CheckTargetAsync(string declaration)
        {
            var definition = await NavigateAsync("textDocument/definition", call.IndexOf("-nAME", StringComparison.Ordinal) + 1);
            Assert.Equal(Uri, definition.GetProperty("uri").GetString());
            int column = Encoding.UTF8.GetByteCount(declaration.AsSpan(0, declaration.IndexOf("$Name", StringComparison.Ordinal)));
            Assert.Equal(JsonSerializer.Serialize(Range(0, column, 0, column + "$Name".Length)),
                definition.GetProperty("range").GetRawText());
        }

        Task<JsonElement> NavigateAsync(string method, int character) =>
            server.RequestAsync(method, new { textDocument, position = new { line = 1, character } });
    }

    [Fact]
    public async Task DefinitionDoesNotGuessParameterBindings()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var cases = new (string Declaration, string Usage, string Argument)[]
        {
            ("function Show-Options { param([Alias('Other')] $Name) }", "Show-Options -Other", "-Other"),
            ("function Show-Options($Name) {}", "Show-Options -Na", "-Na"),
            ("function Show-Options($Name) {}", "Show-Options @options -Name", "-Name"),
            ("function Show-Options($Name) {}", "function Nested { Show-Options -Name }", "-Name"),
            ("function Show-Options($Name) {}; function Show-Options($Name) {}", "Show-Options -Name", "-Name"),
            ("function Show-Options { param($Name) dynamicparam {} }", "Show-Options -Name", "-Name"),
            ("function Show-Options($Name) {}; & $command", "Show-Options -Name", "-Name"),
            ("function Show-Options($Name) {}; if (", "Show-Options -Name", "-Name"),
        };
        for (int i = 0; i < cases.Length; i++)
        {
            var (declaration, usage, argument) = cases[i];
            var textDocument = new { uri = $"untitled:ParameterDefinition{i}" };
            await server.SendAsync("textDocument/didOpen", null, new
            {
                textDocument = new { textDocument.uri, version = 1, text = $"{declaration}\n{usage}" },
            });
            var reply = await server.RequestAsync("textDocument/definition", new
            {
                textDocument, position = new { line = 1, character = usage.IndexOf(argument, StringComparison.Ordinal) + 1 },
            });
            Assert.Equal(JsonValueKind.Null, reply.ValueKind);
        }
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task LocalRenameIsVersionedAndDeclinesNameConflictsAndUnresolvedCalls()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        var position = new { line = 1, character = 5 };
        await server.SendAsync("textDocument/didOpen", null, new
        {
            textDocument = new
            {
                uri = Uri, version = 1, languageId = "powershell",
                text = "function Get-Before {}\nGET-BEFORE\nfunction Get-Taken {}\n",
            },
        });

        var prepare = await server.RequestAsync("textDocument/prepareRename", new { textDocument, position });
        Assert.Equal("GET-BEFORE", prepare.GetProperty("placeholder").GetString());
        Assert.Equal(JsonSerializer.Serialize(Range(1, 0, 1, 10)), prepare.GetProperty("range").GetRawText());
        var rename = await server.RequestAsync("textDocument/rename", new { textDocument, position, newName = "Get-After" });
        var change = Assert.Single(rename.GetProperty("documentChanges").EnumerateArray());
        Assert.Equal(1, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        var edits = change.GetProperty("edits").EnumerateArray().ToArray();
        Assert.Equal(2, edits.Length);
        Assert.All(edits, edit => Assert.Equal("Get-After", edit.GetProperty("newText").GetString()));
        Assert.Equal(JsonSerializer.Serialize(Range(0, 9, 0, 19)), edits[0].GetProperty("range").GetRawText());
        Assert.Equal(JsonSerializer.Serialize(Range(1, 0, 1, 10)), edits[1].GetProperty("range").GetRawText());

        var conflict = await server.ExchangeAsync("textDocument/rename", new { textDocument, position, newName = "Get-Taken" });
        Assert.Equal(-32803, conflict.GetProperty("error").GetProperty("code").GetInt32());
        var invalid = await server.ExchangeAsync("textDocument/rename", new { textDocument, position, newName = "if ($true)" });
        Assert.Equal(-32602, invalid.GetProperty("error").GetProperty("code").GetInt32());

        foreach (var (version, unsupported) in new[] { (2, "function Nested { Get-Before }"), (3, "& ('Get-' + 'Before')") })
        {
            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri = Uri, version },
                contentChanges = new[] { new { text = $"function Get-Before {{}}\nGet-Before\n{unsupported}" } },
            });
            Assert.Equal(JsonValueKind.Null,
                (await server.RequestAsync("textDocument/prepareRename", new { textDocument, position })).ValueKind);
        }
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task FormattingSupportsDocumentsAndDisjointRangesWithoutTouchingMultilineTokens()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        var options = new { tabSize = 2, insertSpaces = true };
        await server.SendAsync("textDocument/didOpen", null, new
        {
            textDocument = new
            {
                uri = Uri, version = 1, languageId = "powershell",
                text = "if ($true) {\r\n$word = @'\r\n  😀\r\n'@\r\nWrite-Output $word\r\n}\r\n",
            },
        });

        var document = await server.RequestAsync("textDocument/formatting", new { textDocument, options });
        var edits = document.EnumerateArray().ToArray();
        Assert.Equal(2, edits.Length);
        Assert.Equal(JsonSerializer.Serialize(Range(1, 0, 1, 0)), edits[0].GetProperty("range").GetRawText());
        Assert.Equal(JsonSerializer.Serialize(Range(4, 0, 4, 0)), edits[1].GetProperty("range").GetRawText());
        Assert.All(edits, edit => Assert.Equal("  ", edit.GetProperty("newText").GetString()));

        var range = Range(1, 0, 3, 0);
        var single = await server.RequestAsync("textDocument/rangeFormatting", new { textDocument, options, range });
        Assert.Equal(edits[0].GetRawText(), Assert.Single(single.EnumerateArray()).GetRawText());
        var multiple = await server.RequestAsync("textDocument/rangesFormatting",
            new { textDocument, options, ranges = new[] { Range(4, 0, 5, 0), range, Range(1, 0, 2, 0) } });
        Assert.Equal(document.GetRawText(), multiple.GetRawText());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task FormattingReturnsSpecterWhitespaceCorrections()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        const string text = "$value=1\n";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, languageId = "powershell", text } });

        var edits = (await server.RequestAsync("textDocument/formatting", new
        {
            textDocument = new { uri = Uri },
            options = new { tabSize = 4, insertSpaces = true },
        })).EnumerateArray().Select(static edit => new
        {
            Start = edit.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32(),
            End = edit.GetProperty("range").GetProperty("end").GetProperty("character").GetInt32(),
            NewText = edit.GetProperty("newText").GetString()!,
        }).ToArray();

        string formatted = text;
        foreach (var edit in edits.Reverse())
            formatted = formatted.Remove(edit.Start, edit.End - edit.Start).Insert(edit.Start, edit.NewText);
        Assert.Equal("$value = 1\n", formatted);
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("foreach($x in 1,2){\n$x|%{$_}\n}\n", "foreach ($x in 1, 2) {\n    $x | % { $_ }\n}\n")]
    [InlineData("if($true){# comment\n$x=1\n}\n", "if ($true) {\n    # comment\n    $x = 1\n}\n")]
    [InlineData("if($true){# comment\r\n$x=1\r\n}\r\n", "if ($true) {\r\n    # comment\r\n    $x = 1\r\n}\r\n")]
    public async Task FormattingPowerShellFilesResolvesOverlappingCorrections(string text, string expected)
    {
        var directory = Directory.CreateTempSubdirectory("pow-format-");
        try
        {
            string path = Path.Combine(directory.FullName, "example.ps1");
            await File.WriteAllTextAsync(path, text);
            string uri = new Uri(path).AbsoluteUri;
            await using var server = new NativeServer();
            await server.InitializeAsync();
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, languageId = "powershell", text } });

            var edits = (await server.RequestAsync("textDocument/formatting", new
            {
                textDocument = new { uri },
                options = new { tabSize = 4, insertSpaces = true },
            })).EnumerateArray().ToArray();
            var snapshot = new TextSnapshot(1, text);
            foreach (var edit in edits.Reverse())
            {
                var range = edit.GetProperty("range");
                var start = range.GetProperty("start");
                var end = range.GetProperty("end");
                int first = snapshot.OffsetAt(new(start.GetProperty("line").GetInt32(), start.GetProperty("character").GetInt32()));
                int last = snapshot.OffsetAt(new(end.GetProperty("line").GetInt32(), end.GetProperty("character").GetInt32()));
                text = text.Remove(first, last - first).Insert(first, edit.GetProperty("newText").GetString()!);
            }
            Assert.Equal(expected, text);
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task EditorsWithoutPullDiagnosticsReceiveOnlyCurrentVersionAndClearOnClose()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(pullDiagnostics: false);
        var textDocument = new { uri = Uri };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = "using module './sample.psm1'", languageId = "powershell" } });
        var opened = await server.ReadPublishedDiagnosticsAsync();
        Assert.Equal(Uri, opened.GetProperty("uri").GetString());
        Assert.Equal(1, opened.GetProperty("version").GetInt32());
        var deferred = Assert.Single(opened.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("PowerShellLspStaticParseDeferred", deferred.GetProperty("code").GetString());
        AssertDeferredDiagnosticMessage(deferred, markup: false);

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = "function BrokenAgain {" } },
        });
        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 3 },
            contentChanges = new[] { new { text = "function Fixed {}" } },
        });
        var edited = await server.ReadPublishedDiagnosticsAsync();
        Assert.Equal(3, edited.GetProperty("version").GetInt32());
        Assert.Empty(edited.GetProperty("diagnostics").EnumerateArray());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 4 },
            contentChanges = new[] { new { text = "function Broken {" } },
        });
        Assert.NotEmpty((await server.ReadPublishedDiagnosticsAsync()).GetProperty("diagnostics").EnumerateArray());
        await server.SendAsync("textDocument/didClose", null, new { textDocument });
        var closed = await server.ReadPublishedDiagnosticsAsync();
        Assert.Equal(Uri, closed.GetProperty("uri").GetString());
        Assert.Empty(closed.GetProperty("diagnostics").EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task ClosingBraceQuickFixIsVersionedAndDoesNotGuessWhenMultipleErrorsExist()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = "function Missing {\r\n", languageId = "powershell" } });
        var request = new { textDocument, range = Range(0, 17, 0, 18), context = new { only = new[] { "quickfix" } } };
        var actions = await server.RequestAsync("textDocument/codeAction", request);
        var action = Assert.Single(actions.EnumerateArray());
        var change = Assert.Single(action.GetProperty("edit").GetProperty("documentChanges").EnumerateArray());
        Assert.Equal(Uri, change.GetProperty("textDocument").GetProperty("uri").GetString());
        Assert.Equal(1, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        var edit = Assert.Single(change.GetProperty("edits").EnumerateArray());
        Assert.Equal(JsonSerializer.Serialize(Range(1, 0, 1, 0)), edit.GetProperty("range").GetRawText());
        Assert.Equal("}\r\n", edit.GetProperty("newText").GetString());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = "function Missing { if ($true) {" } },
        });
        Assert.Empty((await server.RequestAsync("textDocument/codeAction", request)).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("$value = (1 + 2 # preserve this comment", "\n)")]
    [InlineData("$value = @(1, 2\r\n", ")\r\n")]
    public async Task ClosingParenthesisQuickFixPreservesTheLineAndClearsTheDiagnostic(string text, string expected)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text } });
        var diagnostic = Assert.Single(ParserDiagnostics(await server.RequestAsync("textDocument/diagnostic", new { textDocument })));
        var actions = await server.RequestAsync("textDocument/codeAction",
            new { textDocument, range = diagnostic.GetProperty("range"), context = new { only = new[] { "quickfix" } } });
        var action = Assert.Single(actions.EnumerateArray());
        var change = Assert.Single(action.GetProperty("edit").GetProperty("documentChanges").EnumerateArray());
        var edit = Assert.Single(change.GetProperty("edits").EnumerateArray());
        Assert.Equal(expected, edit.GetProperty("newText").GetString());
        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { range = edit.GetProperty("range"), text = expected } },
        });
        Assert.Empty(ParserDiagnostics(await server.RequestAsync("textDocument/diagnostic", new { textDocument })));
        await server.ShutdownAsync();
    }

    private static IEnumerable<JsonElement> ParserDiagnostics(JsonElement report) =>
        report.GetProperty("items").EnumerateArray().Where(static item => item.GetProperty("source").GetString() != "Specter");

    [Fact]
    public async Task ClosingBracketQuickFixIsVersionedAndRequiresSuccessfulReparse()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(markupMessageSupport: true);
        var textDocument = new { uri = Uri };
        const string text = "$items[0";

        async Task<JsonElement[]> DiagnosticsAsync() =>
            [.. ParserDiagnostics(await server.RequestAsync("textDocument/diagnostic", new { textDocument }))];
        Task<JsonElement> QuickFixesAsync(JsonElement diagnostic) =>
            server.RequestAsync("textDocument/codeAction",
                new { textDocument, range = diagnostic.GetProperty("range"), context = new { only = new[] { "quickfix" } } });

        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 7, text, languageId = "powershell" } });
        var diagnostic = Assert.Single(await DiagnosticsAsync());
        Assert.Equal("MissingEndSquareBracket", diagnostic.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.String, diagnostic.GetProperty("message").ValueKind);
        var action = Assert.Single((await QuickFixesAsync(diagnostic)).EnumerateArray());
        Assert.Equal("Insert closing bracket at end of file", action.GetProperty("title").GetString());
        Assert.Equal("quickfix", action.GetProperty("kind").GetString());
        Assert.Equal(diagnostic.GetRawText(), Assert.Single(action.GetProperty("diagnostics").EnumerateArray()).GetRawText());

        var change = Assert.Single(action.GetProperty("edit").GetProperty("documentChanges").EnumerateArray());
        Assert.Equal(Uri, change.GetProperty("textDocument").GetProperty("uri").GetString());
        Assert.Equal(7, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        var edit = Assert.Single(change.GetProperty("edits").EnumerateArray());
        var range = edit.GetProperty("range");
        var newText = edit.GetProperty("newText").GetString();
        Assert.Equal(JsonSerializer.Serialize(Range(0, text.Length, 0, text.Length)), range.GetRawText());
        Assert.Equal("\n]", newText);

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 8 },
            contentChanges = new[] { new { range, text = newText } },
        });
        Assert.Empty(await DiagnosticsAsync());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 9 },
            contentChanges = new[] { new { text = "$items[0; Write-Output 1" } },
        });
        var notAtEof = Assert.Single(await DiagnosticsAsync());
        Assert.Equal("MissingEndSquareBracket", notAtEof.GetProperty("code").GetString());
        Assert.Empty((await QuickFixesAsync(notAtEof)).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task SemanticTokensUseUtf16AndDeltasMatchAFullResult()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        await server.SendAsync("textDocument/didOpen", null, new
        {
            textDocument = new { uri = Uri, version = 1, text = "$word = @'\r\n😀\r\n'@\r\n", languageId = "powershell" },
        });
        var full = await server.RequestAsync("textDocument/semanticTokens/full", new { textDocument });
        var range = await server.RequestAsync("textDocument/semanticTokens/range", new { textDocument, range = Range(1, 0, 1, 2) });
        Assert.Equal([1, 0, 2, 2, 0], TokenData(range));

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = "$word = 42\r\n" } },
        });
        var delta = await server.RequestAsync("textDocument/semanticTokens/full/delta",
            new { textDocument, previousResultId = full.GetProperty("resultId").GetString() });
        var rebuilt = TokenData(full).ToList();
        foreach (var edit in delta.GetProperty("edits").EnumerateArray())
        {
            int start = edit.GetProperty("start").GetInt32();
            rebuilt.RemoveRange(start, edit.GetProperty("deleteCount").GetInt32());
            rebuilt.InsertRange(start, TokenData(edit));
        }

        Assert.Equal([0, 0, 5, 5, 0, 0, 6, 1, 4, 0, 0, 2, 2, 3, 0], rebuilt);
        Assert.Equal(rebuilt, TokenData(await server.RequestAsync("textDocument/semanticTokens/full", new { textDocument })));
        await server.ShutdownAsync();
    }

    private static int[] TokenData(JsonElement result) =>
        result.GetProperty("data").EnumerateArray().Select(static item => item.GetInt32()).ToArray();

    [Fact]
    public async Task FunctionNavigationUsesTheCurrentDocumentAndIgnoresAmbiguousCalls()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        const string script = "function Get-Thing {}\r\n'😀'; get-thing\r\n& 'get-thing'\r\nfunction Other { Get-Thing }\r\n";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = script, languageId = "powershell" } });

        var position = new { line = 1, character = 7 };
        var definition = await server.RequestAsync("textDocument/definition", new { textDocument, position });
        Assert.Equal(Uri, definition.GetProperty("uri").GetString());
        Assert.Equal(JsonSerializer.Serialize(Range(0, 9, 0, 18)), definition.GetProperty("range").GetRawText());
        var hover = await server.RequestAsync("textDocument/hover", new { textDocument, position });
        Assert.Equal(JsonSerializer.Serialize(Range(1, 6, 1, 15)), hover.GetProperty("range").GetRawText());
        Assert.Contains("Get-Thing", hover.GetProperty("contents").GetProperty("value").GetString());

        var references = await server.RequestAsync("textDocument/references",
            new { textDocument, position, context = new { includeDeclaration = false } });
        Assert.Equal(hover.GetProperty("range").GetRawText(),
            Assert.Single(references.EnumerateArray()).GetProperty("range").GetRawText());
        var highlights = await server.RequestAsync("textDocument/documentHighlight", new { textDocument, position });
        Assert.Equal([2, 3], highlights.EnumerateArray().Select(item => item.GetProperty("kind").GetInt32()).Order());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = script + "function script:Get-Thing {}\r\n" } },
        });
        Assert.Equal(JsonValueKind.Null,
            (await server.RequestAsync("textDocument/definition", new { textDocument, position })).ValueKind);
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task SelectionRangesReturnNestedAstSpansForEachCursor()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        const string script = "function Get-Thing {\r\n  if ($true) {\r\n    '😀text'\r\n  }\r\n}\r\n";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = script, languageId = "powershell" } });

        var selections = (await server.RequestAsync("textDocument/selectionRange", new
        {
            textDocument,
            positions = new[] { new { line = 2, character = 7 }, new { line = 5, character = 0 } },
        })).EnumerateArray().ToArray();
        Assert.Equal(2, selections.Length);
        var cursor = selections[0];
        foreach (var range in new[] { Range(2, 4, 2, 12), Range(1, 13, 3, 3), Range(0, 0, 4, 1), Range(0, 0, 5, 0) })
        {
            Assert.Equal(JsonSerializer.Serialize(range), cursor.GetProperty("range").GetRawText());
            if (cursor.TryGetProperty("parent", out var parent))
                cursor = parent;
        }
        Assert.False(cursor.TryGetProperty("parent", out _));
        Assert.Equal(cursor.GetRawText(), selections[1].GetRawText());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CompletionReplacesOnlyTheCommandHeadWithAScriptLocalFunction()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(completionItemDefaults: ["editRange"]);
        var textDocument = new { uri = Uri };
        const string script = "function Get-Thing {}\nget-ThOld\nWrite-Output get-Th\nfunction Other { function Get-Third {} }\n";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = script, languageId = "powershell" } });

        var matches = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 1, character = 6 } });
        var completion = Assert.Single(matches.EnumerateArray());
        Assert.Equal("Get-Thing", completion.GetProperty("label").GetString());
        var edit = completion.GetProperty("textEdit");
        Assert.Equal("Get-Thing", edit.GetProperty("newText").GetString());
        Assert.Equal(JsonSerializer.Serialize(Range(1, 0, 1, 9)), edit.GetProperty("range").GetRawText());

        var argument = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 2, character = 19 } });
        Assert.Empty(argument.EnumerateArray());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionOffersStaticNamedParametersWithNegotiatedEdits(bool compact)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(completionItemDefaults: compact ? ["editRange", "data"] : null,
            completionResolveProperties: ["documentation"], completionApplyKindSupport: true);
        var textDocument = new { uri = Uri };
        const string text = "function Show-Selection($Namespace, $Count, $Name) {}\nshow-selection -nA 'unchanged'";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });

        var range = Range(1, 15, 1, 18);
        string[] labels = ["-Name", "-Namespace"];
        const string detail = "Parameter of Show-Selection";
        var expected = compact ? JsonSerializer.SerializeToElement(new
        {
            isIncomplete = false,
            itemDefaults = new { editRange = range },
            items = labels.Select(label => new { label, kind = 5, detail }),
        }) : JsonSerializer.SerializeToElement(labels.Select(label =>
            new { label, kind = 5, detail, textEdit = new { range, newText = label } }));
        var result = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 1, character = 18 } });
        Assert.True(JsonElement.DeepEquals(expected, result), result.GetRawText());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CompletionReplacesOnlyTheStaticParameterNameAndOmitsAlreadySuppliedNames()
    {
        await using var server = new NativeServer();
        await InitializePositionEncodingAsync(server, ["utf-8"], "utf-8");
        var textDocument = new { uri = Uri };
        const string text = "function Show-Selection { param($Name, $Namespace, $Count) }\r\n" +
            "'é😀'; Show-Selection -naOld:'keep' -nAMESPACE 'other' -Count 1; 'after'";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });

        var result = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 1, character = 28 } });
        var item = Assert.Single(result.EnumerateArray());
        Assert.Equal("-Name", item.GetProperty("label").GetString());
        var edit = item.GetProperty("textEdit");
        Assert.Equal(JsonSerializer.Serialize(Range(1, 25, 1, 31)), edit.GetProperty("range").GetRawText());
        Assert.Equal("-Name", edit.GetProperty("newText").GetString());

        var value = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 1, character = 35 } });
        Assert.Empty(value.EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CompletionAndSignatureHelpShareTheScriptScopeInsideParentheses()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        const string prefix = "Write-Output (Show-Selection -Na";
        const string text = "function Show-Selection($Name) {}\n" + prefix + "me 'unchanged')";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });

        var signature = await server.RequestAsync("textDocument/signatureHelp",
            new { textDocument, position = new { line = 1, character = prefix.Length + 2 } });
        Assert.Equal("Show-Selection -Name",
            Assert.Single(signature.GetProperty("signatures").EnumerateArray()).GetProperty("label").GetString());
        var completions = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 1, character = prefix.Length } });
        var edit = Assert.Single(completions.EnumerateArray()).GetProperty("textEdit");
        Assert.Equal("-Name", edit.GetProperty("newText").GetString());
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(Range(1, prefix.Length - 3, 1, prefix.Length + 2)),
            edit.GetProperty("range")));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CompletionDeclinesStaticParameterSuggestionsOutsideBareLocalCalls()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        string[] calls =
        [
            "Show-Selection '-na|'",
            "Show-Selection -Unsafe|",
            "Unknown-Command -na|",
            @"OtherModule\Show-Selection -na|",
            "Show-Duplicate -na|",
            "function Nested { Show-Selection -na| }",
        ];
        string text = "function Show-Selection($Name, ${Unsafe-name}) {}\n" +
            "function Show-Duplicate($Name) {}\nfunction show-duplicate($Name) {}\n" +
            string.Join('\n', calls.Select(call => call.Replace("|", "")));
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });

        for (int i = 0; i < calls.Length; i++)
        {
            var result = await server.RequestAsync("textDocument/completion",
                new { textDocument, position = new { line = i + 3, character = calls[i].IndexOf('|') } });
            Assert.Empty(result.EnumerateArray());
        }
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("& $command")]
    [InlineData("function Incomplete {")]
    [InlineData("using module './helper.psm1'")]
    public async Task CompletionDeclinesStaticParametersWhenAnalysisIsUnreliable(string unsupported)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        string text = $"function Show-Selection($Name) {{}}\nShow-Selection -na\n{unsupported}";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });

        var result = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 1, character = 18 } });
        Assert.Empty(result.EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task NegotiatedCompletionEditRangeShrinksTheNativePayload()
    {
        const int count = 100;
        const string detail = "Function in this document";
        var names = Enumerable.Range(0, count).Select(i => $"Get-Compact{i:D3}").ToArray();
        var script = string.Concat(names.Select(name => $"function {name} {{}}\n")) + "Get-ComOld -Name unchanged\n";
        var range = Range(count, 0, count, 10);
        var legacy = JsonSerializer.SerializeToElement(names.Select(label =>
            new { label, kind = 3, detail, textEdit = new { range, newText = label } }));
        var compact = JsonSerializer.SerializeToElement(new
        {
            isIncomplete = false,
            itemDefaults = new { editRange = range },
            items = names.Select(label => new { label, kind = 3, detail }),
        });

        var noDefaults = await CompleteAsync(null);
        var otherDefaults = await CompleteAsync(["commitCharacters", "data"]);
        var withEditRange = await CompleteAsync(["commitCharacters", "editRange", "data"]);
        Assert.True(JsonElement.DeepEquals(legacy, noDefaults), noDefaults.GetRawText());
        Assert.True(JsonElement.DeepEquals(legacy, otherDefaults), otherDefaults.GetRawText());
        Assert.True(JsonElement.DeepEquals(compact, withEditRange), withEditRange.GetRawText());

        int legacyBytes = Encoding.UTF8.GetByteCount(noDefaults.GetRawText());
        int compactBytes = Encoding.UTF8.GetByteCount(withEditRange.GetRawText());
        output.WriteLine($"{count} local completions: {legacyBytes} legacy result bytes, {compactBytes} negotiated result bytes.");
        Assert.True(compactBytes <= legacyBytes / 2);

        async Task<JsonElement> CompleteAsync(string[]? defaults)
        {
            await using var server = new NativeServer();
            await server.InitializeAsync(completionItemDefaults: defaults);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = Uri, version = 1, text = script, languageId = "powershell" } });
            var matches = await server.RequestAsync("textDocument/completion",
                new { textDocument = new { uri = Uri }, position = new { line = count, character = 7 } });
            await server.ShutdownAsync();
            return matches;
        }
    }

    [Theory]
    [InlineData(new[] { "editRange", "data" }, false, true)]
    [InlineData(new[] { "editRange" }, true, true)]
    [InlineData(new[] { "data" }, true, true)]
    [InlineData(new[] { "editRange", "data" }, true, false)]
    public async Task CompletionDataMergeRequiresBothDefaultsAndApplyKindSupport(string[] defaults, bool applyKind, bool resolves)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(completionItemDefaults: defaults,
            completionResolveProperties: resolves ? ["documentation"] : ["detail"], completionApplyKindSupport: applyKind);
        var textDocument = new { uri = Uri };
        const string text = "function Get-MergeFirst($First) {}\nfunction Get-MergeSecond($Second) {}\nGet-MerOld";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });

        var result = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 2, character = 7 } });
        bool compact = defaults.Contains("editRange");
        if (compact)
        {
            Assert.False(result.TryGetProperty("applyKind", out _));
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new { editRange = Range(2, 0, 2, 10) }),
                result.GetProperty("itemDefaults")));
        }
        var items = (compact ? result.GetProperty("items") : result).EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        foreach (var item in items)
        {
            Assert.Equal(!compact, item.TryGetProperty("textEdit", out _));
            Assert.Equal(resolves, item.TryGetProperty("data", out var data));
            if (resolves)
            {
                Assert.NotEqual(Guid.Empty, data.GetProperty("powSnapshot").GetGuid());
                Assert.True(data.GetProperty("start").GetInt32() >= 0);
            }
        }
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task NegotiatedCompletionDataMergeShrinksNativePayloadAndPreservesResolvedItems()
    {
        const int count = 100, selectedIndex = 37;
        const string snapshotProperty = "powSnapshot";
        var textDocument = new { uri = Uri };
        var text = string.Concat(Enumerable.Range(0, count).Select(i => $"function Get-Merge{i:D3}($Name{i:D3}) {{}}\n")) +
            "Get-MerOld -Name unchanged\n";

        await using var legacyServer = new NativeServer();
        var legacy = await CompleteAsync(legacyServer, null);
        await legacyServer.ShutdownAsync();
        await using var server = new NativeServer();
        var merged = await CompleteAsync(server, true);

        Assert.False(legacy.TryGetProperty("applyKind", out _));
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new { data = 2 }), merged.GetProperty("applyKind")));
        var range = merged.GetProperty("itemDefaults").GetProperty("editRange");
        var legacyDefaults = legacy.GetProperty("itemDefaults");
        Assert.False(legacyDefaults.TryGetProperty("data", out _));
        Assert.True(JsonElement.DeepEquals(legacyDefaults.GetProperty("editRange"), range));
        var sharedData = merged.GetProperty("itemDefaults").GetProperty("data");
        var sharedIdentity = Assert.Single(sharedData.EnumerateObject());
        Assert.Equal(snapshotProperty, sharedIdentity.Name);
        Assert.NotEqual(Guid.Empty, sharedIdentity.Value.GetGuid());
        var legacyItems = legacy.GetProperty("items").EnumerateArray().ToArray();
        var mergedItems = merged.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(count, legacyItems.Length);
        Assert.Equal(count, mergedItems.Length);
        var legacyIdentity = legacyItems[0].GetProperty("data").GetProperty(snapshotProperty).GetGuid();
        for (int i = 0; i < count; i++)
        {
            var item = mergedItems[i];
            var start = Assert.Single(item.GetProperty("data").EnumerateObject());
            Assert.Equal("start", start.Name);
            var data = new Dictionary<string, object> { [sharedIdentity.Name] = sharedIdentity.Value, [start.Name] = start.Value };
            var reconstructed = item.EnumerateObject().ToDictionary(property => property.Name, property => (object)property.Value);
            reconstructed["data"] = data;
            if (i == selectedIndex)
            {
                var request = new Dictionary<string, object>(reconstructed)
                {
                    ["textEdit"] = new { range, newText = item.GetProperty("label").GetString() },
                    ["labelDetails"] = new { detail = "($Name037)", description = "test.ps1" },
                    ["sortText"] = "037",
                    ["filterText"] = "Get-Merge",
                    ["insertText"] = "Get-Merge037",
                };
                var resolved = await server.RequestAsync("completionItem/resolve", request);
                request["documentation"] = "Parameters: -Name037";
                Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(request), resolved), resolved.GetRawText());
            }

            data[snapshotProperty] = legacyIdentity;
            Assert.True(JsonElement.DeepEquals(legacyItems[i], JsonSerializer.SerializeToElement(reconstructed)));
        }

        int legacyBytes = Encoding.UTF8.GetByteCount(legacy.GetRawText());
        int mergedBytes = Encoding.UTF8.GetByteCount(merged.GetRawText());
        output.WriteLine($"{count} resolvable local completions: {legacyBytes} unmerged compact result bytes, " +
            $"{mergedBytes} merged result bytes ({1.0 - (double)mergedBytes / legacyBytes:P1} smaller).");
        Assert.True(mergedBytes * 10 <= legacyBytes * 7);
        await server.ShutdownAsync();

        async Task<JsonElement> CompleteAsync(NativeServer session, bool? applyKind)
        {
            await session.InitializeAsync(completionItemDefaults: ["data", "editRange"],
                completionResolveProperties: ["documentation"], completionApplyKindSupport: applyKind);
            await session.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });
            return await session.RequestAsync("textDocument/completion",
                new { textDocument, position = new { line = count, character = 7 } });
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task CompletionResolvesNegotiatedLocalDocumentationWithoutChangingEdits(bool compact, bool resolves)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(completionItemDefaults: compact ? ["editRange", "data"] : null,
            completionResolveProperties: resolves ? ["documentation", "detail"] : ["detail"],
            completionApplyKindSupport: compact ? true : null);
        var textDocument = new { uri = Uri };
        const string text = "function Get-ResolveWithoutParameters {}\nfunction Get-ResolveSample { param([string] $Name, [int] $Count) }\nGet-ResOld -Count 2";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });

        var matches = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 2, character = 7 } });
        var range = Range(2, 0, 2, 10);
        if (compact)
        {
            Assert.False(matches.TryGetProperty("applyKind", out _));
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new { editRange = range }),
                matches.GetProperty("itemDefaults")));
        }
        var items = (compact ? matches.GetProperty("items") : matches).EnumerateArray().ToArray();
        Assert.Equal(new[] { "Get-ResolveSample", "Get-ResolveWithoutParameters" }, items.Select(item => item.GetProperty("label").GetString()));
        foreach (var item in items)
        {
            Assert.Equal("Function in this document", item.GetProperty("detail").GetString());
            Assert.False(item.TryGetProperty("documentation", out _));
            Assert.False(item.TryGetProperty("textEditText", out _));
            Assert.Equal(!compact, item.TryGetProperty("textEdit", out var edit));
            if (!compact)
                Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(new
                    { range, newText = item.GetProperty("label").GetString() }), edit));
        }
        Assert.Equal(resolves, items[0].TryGetProperty("data", out _));
        Assert.False(items[1].TryGetProperty("data", out _));

        var request = items[0].EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value);
        request["sortText"] = "01";
        request["filterText"] = "Get-Resolve";
        request["insertText"] = "Get-ResolveSample";
        var resolved = await server.RequestAsync("completionItem/resolve", request);
        if (resolves)
            request["documentation"] = "Parameters: -Name -Count";
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(request), resolved), resolved.GetRawText());
        Assert.True(JsonElement.DeepEquals(items[1], await server.RequestAsync("completionItem/resolve", items[1])));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CompletionResolveRejectsInvalidAndStaleItems()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(completionItemDefaults: ["editRange", "data"],
            completionResolveProperties: ["documentation"], completionApplyKindSupport: true);
        var textDocument = new { uri = Uri };
        const string text = "function Get-Query($Name) {}\nGet-Qu";
        await Open(1, text);

        var item = await Complete();
        var data = item.GetProperty("data");
        await Reject(new { label = "Get-Mismatch", data }, -32602);
        var malformed = data.EnumerateObject().ToDictionary(property => property.Name, property => (object)property.Value);
        malformed["start"] = "invalid";
        await Reject(new { label = "Get-Query", data = malformed }, -32602);
        var unowned = JsonSerializer.SerializeToElement(new { label = "Get-Query", data = new { owner = "elsewhere" } });
        Assert.True(JsonElement.DeepEquals(unowned, await server.RequestAsync("completionItem/resolve", unowned)));

        const string updated = "function Get-Query($Other) {}\nGet-Qu";
        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = updated } },
        });
        await Reject(item, -32801);
        var editedItem = await Complete();

        await server.SendAsync("textDocument/didClose", null, new { textDocument });
        await Reject(editedItem, -32801);
        await Open(2, updated);
        var reopenedItem = await Complete();
        await Reject(editedItem, -32801);
        var reopened = await server.RequestAsync("completionItem/resolve", reopenedItem);
        Assert.Equal("Parameters: -Other", reopened.GetProperty("documentation").GetString());
        await server.ShutdownAsync();

        Task Open(int version, string script) => server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version, text = script, languageId = "powershell" } });

        async Task<JsonElement> Complete() => Assert.Single((await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 1, character = 6 } })).EnumerateArray());

        async Task Reject(object value, int errorCode)
        {
            var response = await server.ExchangeAsync("completionItem/resolve", value);
            Assert.Equal(errorCode, response.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    [Fact]
    public async Task InlineCompletionOnlyExtendsAnUnambiguousLocalCommandPrefix()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(inlineCompletion: true);
        var textDocument = new { uri = Uri };
        const string script = "function Get-InlineOne {}\nfunction Get-Intro {}\nget-Inl\nGet-In\nWrite-Output Get-Inl\n";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = script, languageId = "powershell" } });

        Task<JsonElement> Suggest(int line, int character, object? selected = null) =>
            server.RequestAsync("textDocument/inlineCompletion", new
            {
                textDocument, position = new { line, character },
                context = new { triggerKind = 1, selectedCompletionInfo = selected },
            });

        var completion = Assert.Single((await Suggest(2, 7)).EnumerateArray());
        Assert.Equal("get-InlineOne", completion.GetProperty("insertText").GetString());
        Assert.Equal(JsonSerializer.Serialize(Range(2, 0, 2, 7)), completion.GetProperty("range").GetRawText());
        Assert.Empty((await Suggest(2, 6)).EnumerateArray());
        Assert.Empty((await Suggest(3, 6)).EnumerateArray());
        Assert.Empty((await Suggest(4, 20)).EnumerateArray());
        Assert.Empty((await Suggest(2, 7, new { text = "Get-Other", range = Range(2, 0, 2, 7) })).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task IsolatedCompletionIsOptInAndUsesTheCurrentFileDirectory()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"parser-sentinel-{Guid.NewGuid():N}"));
        var fixture = Path.Combine(directory.FullName, "completion-fixture.txt");
        try
        {
            await File.WriteAllTextAsync(fixture, "");
            var uri = new System.Uri(Path.Combine(directory.FullName, "script.ps1")).AbsoluteUri;
            var textDocument = new { uri };
            const string text = "Get-Item -Li\nGet-Item ./completion-fi";
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text, languageId = "powershell" } });
            var parameterRequest = new { textDocument, position = new { line = 0, character = 12 } };
            Assert.Empty((await server.RequestAsync("textDocument/completion", parameterRequest)).EnumerateArray());

            await server.RequestAsync("powershell/setCompletionSession", new { isolated = true });
            var parameters = await server.RequestAsync("textDocument/completion", parameterRequest);
            Assert.Contains(parameters.EnumerateArray(), item =>
                item.GetProperty("label").GetString() == "LiteralPath" &&
                item.GetProperty("detail").GetString() == "Isolated PowerShell" &&
                item.GetProperty("filterText").GetString() == "-LiteralPath" &&
                item.GetProperty("textEdit").GetProperty("newText").GetString() == "-LiteralPath");
            var paths = await server.RequestAsync("textDocument/completion",
                new { textDocument, position = new { line = 1, character = 24 } });
            Assert.Contains(paths.EnumerateArray(), item => item.GetProperty("label").GetString() == "completion-fixture.txt");

            await server.RequestAsync("powershell/setCompletionSession", new { isolated = false });
            Assert.Empty((await server.RequestAsync("textDocument/completion", parameterRequest)).EnumerateArray());
            await server.ShutdownAsync();
        }
        finally
        {
            File.Delete(fixture);
            directory.Delete();
        }
    }

    [Fact]
    public async Task SessionDescriptionsAppearInHoverAndCompletion()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = "untitled:Descriptions" };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { textDocument.uri, version = 1, text = "function Other { $PSHOME = 2 }\n$PSHOM\n$PSHOME", languageId = "powershell" } });
        var hoverRequest = new { textDocument, position = new { line = 2, character = 3 } };
        Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("textDocument/hover", hoverRequest)).ValueKind);

        await server.RequestAsync("powershell/setCompletionSession", new { isolated = true });
        var completions = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 1, character = 6 } });
        var item = Assert.Single(completions.EnumerateArray(), item => item.GetProperty("label").GetString() == "PSHOME");
        Assert.Equal("Isolated PowerShell", item.GetProperty("detail").GetString());
        var documentation = item.GetProperty("documentation").GetString();
        Assert.False(string.IsNullOrWhiteSpace(documentation));

        var hover = await server.RequestAsync("textDocument/hover", hoverRequest);
        Assert.Equal($"PowerShell variable $PSHOME\n\n{documentation}", hover.GetProperty("contents").GetProperty("value").GetString());
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(Range(2, 0, 2, 7)), hover.GetProperty("range")));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task IsolatedHoverShowsCmdletSyntaxAndHelpLink()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.RequestAsync("powershell/setCompletionSession", new { isolated = true });
        var textDocument = new { uri = "untitled:CmdletHover" };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { textDocument.uri, version = 1, text = "Get-ChildItem -Path .", languageId = "powershell" } });

        var hover = await server.RequestAsync("textDocument/hover", new { textDocument, position = new { line = 0, character = 4 } });
        var contents = hover.GetProperty("contents");
        Assert.Equal("plaintext", contents.GetProperty("kind").GetString());
        var value = contents.GetProperty("value").GetString()!;
        Assert.Contains("Get-ChildItem [[-Path] <string[]>]", value);
        Assert.Contains("-LiteralPath <string[]>", value);
        Assert.Contains("[<CommonParameters>]", value);
        Assert.Contains("Cmdlet from module Microsoft.PowerShell.Management", value);
        Assert.Contains("Online help: https://go.microsoft.com/fwlink/", value);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(Range(0, 0, 0, 13)), hover.GetProperty("range")));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task IsolatedSessionDescribesModuleCommands()
    {
        var directory = Directory.CreateTempSubdirectory("pow-command-help-");
        try
        {
            var module = Directory.CreateDirectory(Path.Combine(directory.FullName, "PowHelpSample"));
            await File.WriteAllTextAsync(Path.Combine(module.FullName, "PowHelpSample.psm1"), """
                function Get-PowHelpSample {
                    <#
                    .SYNOPSIS
                    Gets a *sample* for help tests.
                    #>
                    [CmdletBinding(DefaultParameterSetName = 'ByName', HelpUri = 'https://example.com/pow-help')]
                    param(
                        [Parameter(Mandatory, Position = 0, ParameterSetName = 'ByName')][string]$Name,
                        [Parameter(Mandatory, ParameterSetName = 'ById')][int]$Id,
                        [switch]$Force
                    )
                }
                Export-ModuleMember -Function Get-PowHelpSample
                """);
            await File.WriteAllTextAsync(Path.Combine(module.FullName, "PowHelpSample.psd1"),
                "@{ RootModule = 'PowHelpSample.psm1'; ModuleVersion = '1.0.0'; FunctionsToExport = 'Get-PowHelpSample' }");

            await using var server = new NativeServer(modulePath: directory.FullName);
            await server.InitializeAsync(completionResolveProperties: ["documentation"], hoverContentFormat: ["markdown", "plaintext"],
                signatureHelp: new { signatureInformation = new { noActiveParameterSupport = true } });
            var textDocument = new { uri = "untitled:ModuleHelp" };
            const string text = "Get-PowHelpSample -Id 1 -Force\nfunction Get-PowLocal { param($Value) }\nGet-PowLocal -Value 1\nGet-PowHelpSamp";
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { textDocument.uri, version = 1, text, languageId = "powershell" } });
            var signatureRequest = new { textDocument, position = new { line = 0, character = 20 } };
            Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("textDocument/signatureHelp", signatureRequest)).ValueKind);
            await server.RequestAsync("powershell/setCompletionSession", new { isolated = true });

            var hover = await server.RequestAsync("textDocument/hover", new { textDocument, position = new { line = 0, character = 3 } });
            var contents = hover.GetProperty("contents");
            Assert.Equal("markdown", contents.GetProperty("kind").GetString());
            var markdown = contents.GetProperty("value").GetString()!;
            Assert.StartsWith("```powershell\n", markdown);
            Assert.Contains("Get-PowHelpSample [-Name] <string> [-Force] [<CommonParameters>]\n", markdown);
            Assert.Contains("Get-PowHelpSample -Id <int> [-Force] [<CommonParameters>]\n", markdown);
            Assert.Contains("Gets a \\*sample\\* for help tests.", markdown);
            Assert.Contains("[Online help](https://example.com/pow-help)", markdown);

            var signatures = await server.RequestAsync("textDocument/signatureHelp", signatureRequest);
            var labels = signatures.GetProperty("signatures").EnumerateArray().Select(item => item.GetProperty("label").GetString()).ToArray();
            Assert.Equal(2, labels.Length);
            int byId = Array.IndexOf(labels, "Get-PowHelpSample -Id <int> [-Force] [<CommonParameters>]");
            Assert.True(byId >= 0, string.Join('\n', labels));
            Assert.Equal(byId, signatures.GetProperty("activeSignature").GetInt32());
            Assert.Equal(0, signatures.GetProperty("activeParameter").GetInt32());
            var parameters = signatures.GetProperty("signatures")[byId].GetProperty("parameters");
            Assert.Equal(["-Id <int>", "[-Force]"], parameters.EnumerateArray().Select(item => item.GetProperty("label").GetString()));

            var local = await server.RequestAsync("textDocument/signatureHelp", new { textDocument, position = new { line = 2, character = 16 } });
            Assert.Equal("Get-PowLocal -Value", Assert.Single(local.GetProperty("signatures").EnumerateArray()).GetProperty("label").GetString());

            var uri = await server.RequestAsync("powershell/commandHelpUri", new { textDocument, position = new { line = 0, character = 25 } });
            Assert.Equal("https://example.com/pow-help", uri.GetProperty("uri").GetString());
            Assert.Equal("Get-PowHelpSample", uri.GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("powershell/commandHelpUri",
                new { textDocument, position = new { line = 2, character = 3 } })).ValueKind);

            var completions = await server.RequestAsync("textDocument/completion",
                new { textDocument, position = new { line = 3, character = 15 } });
            var item = Assert.Single(completions.EnumerateArray(), item => item.GetProperty("label").GetString() == "Get-PowHelpSample");
            Assert.Equal("Get-PowHelpSample", item.GetProperty("data").GetProperty("command").GetString());
            var resolved = await server.RequestAsync("completionItem/resolve", item);
            var documentation = resolved.GetProperty("documentation").GetString()!;
            Assert.StartsWith("Gets a *sample* for help tests.\n\n", documentation);
            Assert.Contains("Get-PowHelpSample -Id <int> [-Force] [<CommonParameters>]", documentation);
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("$PowDocumentVariable = 42\n$PowDocumentV", "$PowDocumentV", "PowDocumentVariable", "$PowDocumentVariable", 6)]
    [InlineData("$script:PowScoped = 1\n$script:PowSco", "$script:PowSco", "PowScoped", "$script:PowScoped", 6, "script:PowScoped")]
    [InlineData("[string]$name = ''\n$name.", "", "Length", "Length", 10)]
    [InlineData("Get-Process | Select-Object -Property ProcessN", "ProcessN", "ProcessName", "ProcessName", 10)]
    [InlineData("Get-Process | Sort-Obj", "Sort-Obj", "Sort-Object", "Sort-Object", 3)]
    public async Task IsolatedCompletionUsesTheWholeUnsavedDocument(string text, string prefix, string label, string insertion, int kind,
        string? alternateLabel = null)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.RequestAsync("powershell/setCompletionSession", new { isolated = true });
        var textDocument = new { uri = "untitled:Completion" };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { textDocument.uri, version = 1, text, languageId = "powershell" } });

        var line = text.Count(c => c == '\n');
        var end = text.Length - text.LastIndexOf('\n') - 1;
        var result = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line, character = end } });
        // PowerShell 7.4 includes the scope in the display label; newer versions omit it.
        var item = Assert.Single(result.EnumerateArray(), item =>
            item.GetProperty("label").GetString() is { } actual && (actual == label || actual == alternateLabel));
        Assert.Equal(kind, item.GetProperty("kind").GetInt32());
        Assert.Equal(kind == 6 ? "Variable in this document" : "Isolated PowerShell", item.GetProperty("detail").GetString());
        var edit = item.GetProperty("textEdit");
        Assert.Equal(insertion, edit.GetProperty("newText").GetString());
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(Range(line, end - prefix.Length, line, end)),
            edit.GetProperty("range")), edit.GetRawText());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CappedPowerShellCompletionsAskTheClientToRequery(bool compact)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(completionItemDefaults: compact ? ["editRange"] : null);
        await server.RequestAsync("powershell/setCompletionSession", new { isolated = true });
        var textDocument = new { uri = Uri };
        var declarations = string.Join('\n', Enumerable.Range(0, 140).Select(i => $"$PowCandidate{i:D3} = 0"));
        var text = declarations + "\n$PowCandidate\n$PowCandidate139";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { textDocument.uri, version = 1, text, languageId = "powershell" } });
        var result = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 140, character = "$PowCandidate".Length } });
        Assert.True(result.GetProperty("isIncomplete").GetBoolean());
        Assert.Equal(compact, result.TryGetProperty("itemDefaults", out _));
        var items = result.GetProperty("items");
        Assert.Equal(128, items.GetArrayLength());
        var first = items[0];
        Assert.Equal("$" + first.GetProperty("label").GetString(), first.GetProperty("filterText").GetString());
        Assert.Equal(!compact, first.TryGetProperty("textEdit", out _));

        var narrowed = await server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 141, character = "$PowCandidate139".Length } });
        Assert.Equal("PowCandidate139", Assert.Single(narrowed.EnumerateArray()).GetProperty("label").GetString());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(4, true, true, false)]
    [InlineData(1, true, false, false)]
    [InlineData(100, false, false, false)]
    [InlineData(1, true, false, true)]
    public async Task CompletionUsesLiveItemsOnlyForAValidReplacementRange(int replacementLength, bool useLive, bool sharedRange, bool delayed)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(completionItemDefaults: ["editRange"], completionResolveProperties: ["documentation"]);
        var textDocument = new { uri = Uri };
        const string text = "function Get-Static {}\nGOld -Name value";
        int start = text.IndexOf('\n') + 1;
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text, languageId = "powershell" } });

        var pipeName = $"pow-{Guid.NewGuid():N}";
        var secret = Guid.NewGuid().ToString("N");
        using var pipe = FakeTerminalSession(pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await server.RequestAsync("powershell/setCompletionSession", new { pipeName, secret });
        var completion = new { textDocument, position = new { line = 1, character = 1 } };
        var response = server.RequestAsync("textDocument/completion", completion);
        await pipe.WaitForConnectionAsync(deadline.Token);
        var request = await CompletionProtocol.ReceiveRequestAsync(pipe, deadline.Token);
        Assert.Equal(secret, request.Secret);
        Assert.Equal(text, request.Text);
        Assert.Equal(start + 1, request.Offset);
        if (delayed)
            Assert.True((await response).GetProperty("isIncomplete").GetBoolean());
        await CompletionProtocol.SendAsync(pipe, new CompletionReply(CompletionProtocol.Version,
            start, replacementLength, [new("Get-Live", "GET-LIVE", 3)]), deadline.Token);

        var localRange = Range(1, 0, 1, 4);
        var result = await response;
        if (result.ValueKind == JsonValueKind.Object && result.GetProperty("isIncomplete").GetBoolean())
        {
            Assert.Equal(0, await pipe.ReadAsync(new byte[1], deadline.Token));
            result = await server.RequestAsync("textDocument/completion", completion);
        }
        if (sharedRange)
        {
            var expected = JsonSerializer.SerializeToElement(new
            {
                isIncomplete = false,
                itemDefaults = new { editRange = localRange },
                items = new object[]
                {
                    new { label = "GET-LIVE", kind = 3, detail = "PowerShell session", textEditText = "Get-Live",
                        data = new { start, command = "Get-Live" } },
                    new { label = "Get-Static", kind = 3, detail = "Function in this document" },
                },
            });
            Assert.True(JsonElement.DeepEquals(expected, result), result.GetRawText());
        }
        else
        {
            var local = new { label = "Get-Static", kind = 3, detail = "Function in this document",
                textEdit = new { range = localRange, newText = "Get-Static" } };
            var live = new { label = "GET-LIVE", kind = 3, detail = "PowerShell session",
                textEdit = new { range = Range(1, 0, 1, replacementLength), newText = "Get-Live" },
                data = new { start, command = "Get-Live" } };
            var expected = JsonSerializer.SerializeToElement(useLive ? new object[] { live, local } : new object[] { local });
            Assert.True(JsonElement.DeepEquals(expected, result), result.GetRawText());
        }
        if (useLive)
        {
            var live = sharedRange ? result.GetProperty("items")[0] : result[0];
            Assert.True(JsonElement.DeepEquals(live, await server.RequestAsync("completionItem/resolve", live)));
        }
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusySharedTerminalShowsProgressAndReportsTheTimeout(bool progressSupported)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(workDoneProgress: progressSupported,
            initializationOptions: new { runspaceTimeoutNotification = progressSupported });
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = "Get-Ch", languageId = "powershell" } });

        var pipeName = $"pow-{Guid.NewGuid():N}";
        var secret = Guid.NewGuid().ToString("N");
        using var pipe = FakeTerminalSession(pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await server.RequestAsync("powershell/setCompletionSession", new { pipeName, secret, timeoutSeconds = 2 });
        await server.SendAsync("textDocument/completion", 100,
            new { textDocument = new { uri = Uri }, position = new { line = 0, character = 6 } });
        await pipe.WaitForConnectionAsync(deadline.Token);
        var request = await CompletionProtocol.ReceiveRequestAsync(pipe, deadline.Token);
        Assert.InRange(request.TimeoutMilliseconds, 1, 2000);

        await CompletionProtocol.SendAsync(pipe, new CompletionReply(CompletionProtocol.Version, 0, 0, [],
            CompletionStatus.Invoking, "parameter completion"), deadline.Token);
        var invoking = await server.ReadAsync();
        Assert.Equal("window/logMessage", invoking.GetProperty("method").GetString());
        Assert.Equal("Invoking a command in the PowerShell session for parameter completion.",
            invoking.GetProperty("params").GetProperty("message").GetString());

        if (progressSupported)
        {
            var create = await server.ReadAsync();
            Assert.Equal("window/workDoneProgress/create", create.GetProperty("method").GetString());
            var token = create.GetProperty("params").GetProperty("token").GetString();
            await server.RespondAsync(create.GetProperty("id"));
            var begin = (await server.ReadAsync()).GetProperty("params");
            Assert.Equal(token, begin.GetProperty("token").GetString());
            Assert.Equal("begin", begin.GetProperty("value").GetProperty("kind").GetString());
        }

        var response = await server.ReadAsync();
        Assert.Equal(100, response.GetProperty("id").GetInt32());
        Assert.True(response.GetProperty("result").GetProperty("isIncomplete").GetBoolean());

        await CompletionProtocol.SendAsync(pipe,
            new CompletionReply(CompletionProtocol.Version, 0, 0, [], CompletionStatus.Busy), deadline.Token);
        if (progressSupported)
        {
            var end = (await server.ReadAsync()).GetProperty("params");
            Assert.Equal("end", end.GetProperty("value").GetProperty("kind").GetString());
        }
        var timedOut = await server.ReadAsync();
        Assert.Equal(progressSupported ? "powershell/runspaceTimeout" : "window/logMessage",
            timedOut.GetProperty("method").GetString());
        Assert.Contains("terminal is busy", timedOut.GetProperty("params").GetProperty("message").GetString());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("Get-Liv", true)]
    [InlineData("Get-Li", true)]
    [InlineData("Get-Xi", false)]
    public async Task LateSharedTerminalResultServesOnlyMatchingBuffers(string nextText, bool reuse)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = "Get-Li", languageId = "powershell" } });

        var pipeName = $"pow-{Guid.NewGuid():N}";
        var secret = Guid.NewGuid().ToString("N");
        using var pipe = FakeTerminalSession(pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await server.RequestAsync("powershell/setCompletionSession", new { pipeName, secret });
        var response = server.RequestAsync("textDocument/completion", new { textDocument, position = new { line = 0, character = 6 } });
        await pipe.WaitForConnectionAsync(deadline.Token);
        await CompletionProtocol.ReceiveRequestAsync(pipe, deadline.Token);
        Assert.True((await response).GetProperty("isIncomplete").GetBoolean());

        await CompletionProtocol.SendAsync(pipe,
            new CompletionReply(CompletionProtocol.Version, 0, 6, [new("Get-Live", "Get-Live", 3)]), deadline.Token);
        Assert.Equal(0, await pipe.ReadAsync(new byte[1], deadline.Token));
        pipe.Disconnect();
        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = nextText } },
        });
        var next = server.RequestAsync("textDocument/completion",
            new { textDocument, position = new { line = 0, character = nextText.Length } });
        if (!reuse)
        {
            await pipe.WaitForConnectionAsync(deadline.Token);
            Assert.Equal(nextText, (await CompletionProtocol.ReceiveRequestAsync(pipe, deadline.Token)).Text);
            await CompletionProtocol.SendAsync(pipe,
                new CompletionReply(CompletionProtocol.Version, 0, nextText.Length, [new("Get-Xitem", "Get-Xitem", 3)]),
                deadline.Token);
        }
        var item = Assert.Single((await next).EnumerateArray());
        Assert.Equal(reuse ? "Get-Live" : "Get-Xitem", item.GetProperty("label").GetString());
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(Range(0, 0, 0, nextText.Length)),
                item.GetProperty("textEdit").GetProperty("range")),
            item.GetRawText());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task LocalDeclarationHoverDoesNotConsultTheSession()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = "function Get-Example {}\nGet-Example", languageId = "powershell" } });
        var pipeName = $"pow-{Guid.NewGuid():N}";
        using var pipe = FakeTerminalSession(pipeName);
        var connection = pipe.WaitForConnectionAsync();
        await server.RequestAsync("powershell/setCompletionSession", new { pipeName, secret = Guid.NewGuid().ToString("N") });

        var hover = await server.RequestAsync("textDocument/hover", new { textDocument, position = new { line = 1, character = 2 } });

        Assert.Equal("PowerShell function Get-Example (this document)", hover.GetProperty("contents").GetProperty("value").GetString());
        Assert.False(connection.IsCompleted);
        await server.ShutdownAsync();
    }

    // Buffered so a slow test reader cannot stall the client's request write past its completion deadline on Windows.
    private static NamedPipeServerStream FakeTerminalSession(string pipeName) =>
        new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 64 * 1024, 64 * 1024);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditingTheDocumentCancelsPendingLiveCompletion(bool waitForIncomplete)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = "Get-Ch", languageId = "powershell" } });

        var pipeName = $"pow-{Guid.NewGuid():N}";
        var secret = Guid.NewGuid().ToString("N");
        using var pipe = FakeTerminalSession(pipeName);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await server.RequestAsync("powershell/setCompletionSession", new { pipeName, secret });
        var response = server.ExchangeAsync("textDocument/completion", new { textDocument, position = new { line = 0, character = 6 } });
        await pipe.WaitForConnectionAsync(deadline.Token);
        await CompletionProtocol.ReceiveRequestAsync(pipe, deadline.Token);
        if (waitForIncomplete)
            Assert.True((await response).GetProperty("result").GetProperty("isIncomplete").GetBoolean());
        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = "Set-Location" } },
        });
        var first = await response;
        // The response may already have timed out before the edit was processed.
        if (first.TryGetProperty("error", out var error))
            Assert.Equal(-32801, error.GetProperty("code").GetInt32());
        else
            Assert.True(first.GetProperty("result").GetProperty("isIncomplete").GetBoolean(), first.GetRawText());

        var completion = new { textDocument, position = new { line = 0, character = 12 } };
        var next = server.RequestAsync("textDocument/completion", completion);
        Assert.Equal(0, await pipe.ReadAsync(new byte[1], deadline.Token));
        pipe.Disconnect();
        await pipe.WaitForConnectionAsync(deadline.Token);
        Assert.Equal("Set-Location", (await CompletionProtocol.ReceiveRequestAsync(pipe, deadline.Token)).Text);
        await CompletionProtocol.SendAsync(pipe,
            new CompletionReply(CompletionProtocol.Version, 0, 12, [new("Set-New", "Set-New", 3)]), deadline.Token);
        var result = await next;
        if (result.ValueKind == JsonValueKind.Object && result.GetProperty("isIncomplete").GetBoolean())
        {
            Assert.Equal(0, await pipe.ReadAsync(new byte[1], deadline.Token));
            result = await server.RequestAsync("textDocument/completion", completion);
        }
        Assert.Equal("Set-New", Assert.Single(result.EnumerateArray()).GetProperty("label").GetString());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task AnalysisFollowsVersionedEditsAndDoesNotExecuteTheBuffer(bool? markupMessageSupport)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(markupMessageSupport: markupMessageSupport);
        var directory = Directory.CreateTempSubdirectory("pow-");
        var modulePath = Path.Combine(directory.FullName, "Sentinel.psm1");
        var marker = Path.Combine(directory.FullName, "executed.txt");
        try
        {
            static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
            await File.WriteAllTextAsync(modulePath, $"[IO.File]::WriteAllText({Quote(marker)}, 'executed')");
            var script = $"using module {Quote(modulePath)}\r\n'😀'\r\nfunction Old {{\r\n";
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = Uri, version = 1, text = script, languageId = "powershell" } });
            JsonElement invalid = await server.RequestAsync("textDocument/diagnostic", new { textDocument = new { uri = Uri } });
            var deferred = Assert.Single(invalid.GetProperty("items").EnumerateArray());
            Assert.Equal("PowerShellLspStaticParseDeferred", deferred.GetProperty("code").GetString());
            Assert.Equal(3, deferred.GetProperty("severity").GetInt32());
            AssertDeferredDiagnosticMessage(deferred, markupMessageSupport == true);
            Assert.Equal("full", invalid.GetProperty("kind").GetString());
            string? previousResultId = invalid.GetProperty("resultId").GetString();
            Assert.False(string.IsNullOrEmpty(previousResultId));
            var diagnosticRequest = new { textDocument = new { uri = Uri }, previousResultId };
            JsonElement unchanged = await server.RequestAsync("textDocument/diagnostic", diagnosticRequest);
            Assert.Equal("unchanged", unchanged.GetProperty("kind").GetString());
            Assert.Equal(previousResultId, unchanged.GetProperty("resultId").GetString());
            Assert.False(unchanged.TryGetProperty("items", out _));
            Assert.False(File.Exists(marker));

            var edit = new
            {
                textDocument = new { uri = Uri, version = 2 },
                contentChanges = new object[]
                {
                    new { range = Range(1, 1, 1, 3), text = "a\nb" },
                    new { range = Range(3, 9, 3, 12), text = "New" },
                    new { range = Range(4, 0, 4, 0), text = "}\r\n" },
                    new { range = Range(0, 0, 1, 0), text = "# analysis can resume\r\n" },
                },
            };
            await server.SendAsync("textDocument/didChange", null, edit);
            JsonElement valid = await server.RequestAsync("textDocument/diagnostic", diagnosticRequest);
            Assert.Equal("full", valid.GetProperty("kind").GetString());
            Assert.NotEqual(previousResultId, valid.GetProperty("resultId").GetString());
            Assert.Empty(valid.GetProperty("items").EnumerateArray());
            JsonElement symbols = await server.RequestAsync("textDocument/documentSymbol", new { textDocument = new { uri = Uri } });
            Assert.Equal("New", Assert.Single(symbols.EnumerateArray()).GetProperty("name").GetString());
            JsonElement folds = await server.RequestAsync("textDocument/foldingRange", new { textDocument = new { uri = Uri } });
            Assert.Equal(3, Assert.Single(folds.EnumerateArray()).GetProperty("startLine").GetInt32());
            Assert.False(File.Exists(marker));

            await server.SendAsync("textDocument/didClose", null, new { textDocument = new { uri = Uri } });
            JsonElement closed = await server.ExchangeAsync("textDocument/diagnostic", new { textDocument = new { uri = Uri } });
            Assert.Equal(-32602, closed.GetProperty("error").GetProperty("code").GetInt32());
            await server.ShutdownAsync();
        }
        finally
        {
            File.Delete(modulePath);
            File.Delete(marker);
            directory.Delete();
        }
    }

    private static void AssertDeferredDiagnosticMessage(JsonElement diagnostic, bool markup)
    {
        var message = diagnostic.GetProperty("message");
        if (markup)
        {
            Assert.Equal("markdown", message.GetProperty("kind").GetString());
            Assert.Equal("**Static analysis was skipped.** This buffer may contain `using module`, `using assembly`, or a DSC `configuration` directive that PowerShell resolves during parsing.",
                message.GetProperty("value").GetString());
        }
        else
        {
            Assert.Equal("Static analysis was skipped: this buffer may contain a module, assembly, or DSC configuration directive that PowerShell resolves during parsing.",
                message.GetString());
        }
    }

    private static object Range(int startLine, int startCharacter, int endLine, int endCharacter) =>
        new { start = new { line = startLine, character = startCharacter }, end = new { line = endLine, character = endCharacter } };

    [GeneratedRegex(@"(?im)^Content-Length: (\d+)\r$")]
    private static partial Regex ContentLength();

    private sealed class NativeServer : IAsyncDisposable
    {
        private readonly Process process;
        private readonly Task<string> stderr;
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        private int sequence;

        internal NativeServer(string? pwshPath = null, bool dap = false, string? modulePath = null)
        {
            var path = Environment.GetEnvironmentVariable("POW_TEST_SERVER");
            Assert.False(string.IsNullOrEmpty(path), "Set POW_TEST_SERVER to the published native executable.");
            var startInfo = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (pwshPath is not null)
                startInfo.Environment["POW_PWSH"] = pwshPath;
            if (modulePath is not null)
                startInfo.Environment["PSModulePath"] = modulePath + Path.PathSeparator + Environment.GetEnvironmentVariable("PSModulePath");
            if (dap)
                startInfo.ArgumentList.Add("dap");
            process = Process.Start(startInfo)!;
            stderr = process.StandardError.ReadToEndAsync();
        }

        internal async Task InitializeAsync(bool pullDiagnostics = true, string? rootUri = null,
            string[]? workspaceUris = null, object? foldingRange = null, bool? lensNavigation = null, bool inlineCompletion = false,
            string[]? completionItemDefaults = null, string[]? completionResolveProperties = null,
            bool? completionApplyKindSupport = null, bool? markupMessageSupport = null, object? signatureHelp = null,
            bool workDoneProgress = false, object? initializationOptions = null, bool semanticTokensRefresh = false,
            bool diagnosticsRefresh = false, string[]? positionEncodings = null, bool snippetEdits = false,
            bool editorRequests = false, bool applyEdit = false, string[]? hoverContentFormat = null, bool lensResolve = false,
            bool codeLensRefresh = false)
        {
            object? completionList = completionApplyKindSupport is { } support
                ? new { itemDefaults = completionItemDefaults, applyKindSupport = support }
                : completionItemDefaults is null ? null : new { itemDefaults = completionItemDefaults };
            var completion = completionList is null && completionResolveProperties is null ? null : new
            {
                completionList,
                completionItem = completionResolveProperties is null ? null : new { resolveSupport = new { properties = completionResolveProperties } },
            };
            object diagnostic = markupMessageSupport is { } markup ? new { markupMessageSupport = markup } : new { };
            object textDocument = pullDiagnostics ? new
            {
                diagnostic, codeAction = new { codeActionLiteralSupport = new { } }, rename = new { prepareSupport = true },
                rangeFormatting = new { rangesSupport = true }, foldingRange, codeLens = lensNavigation.HasValue
                    ? new { resolveSupport = lensResolve ? new { properties = new[] { "command" } } : null } : null,
                inlineCompletion = inlineCompletion ? new { } : null,
                completion, signatureHelp, hover = hoverContentFormat is null ? null : new { contentFormat = hoverContentFormat },
            } :
                new { publishDiagnostics = new { versionSupport = true } };
            var initialized = await RequestAsync("initialize", new
            {
                capabilities = new
                {
                    general = positionEncodings is null ? null : new { positionEncodings },
                    experimental = editorRequests ? new { powershellEditorRequests = true } : null,
                    textDocument, workspace = new
                    {
                        workspaceFolders = true, workspaceEdit = new { documentChanges = true, snippetEditSupport = snippetEdits }, applyEdit,
                        semanticTokens = semanticTokensRefresh ? new { refreshSupport = true } : null,
                        diagnostics = diagnosticsRefresh ? new { refreshSupport = true } : null,
                        codeLens = codeLensRefresh ? new { refreshSupport = true } : null,
                    },
                    window = lensNavigation.HasValue || workDoneProgress ? new
                    {
                        showDocument = lensNavigation is { } support2 ? new { support = support2 } : null,
                        workDoneProgress,
                    } : null,
                },
                initializationOptions,
                rootUri,
                workspaceFolders = workspaceUris?.Select(uri => new { uri, name = "test" }),
            });
            var capabilities = initialized.GetProperty("capabilities");
            Assert.Equal(2, capabilities.GetProperty("textDocumentSync").GetInt32());
            Assert.Equal(pullDiagnostics, capabilities.TryGetProperty("diagnosticProvider", out _));
            Assert.Equal(pullDiagnostics, capabilities.TryGetProperty("codeActionProvider", out _));
            Assert.Equal(pullDiagnostics, capabilities.TryGetProperty("renameProvider", out _));
            Assert.True(capabilities.GetProperty("documentFormattingProvider").GetBoolean());
            Assert.Equal(pullDiagnostics, capabilities.GetProperty("documentRangeFormattingProvider").GetProperty("rangesSupport").GetBoolean());
            Assert.Equal(workDoneProgress ? JsonValueKind.Object : JsonValueKind.True,
                capabilities.GetProperty("workspaceSymbolProvider").ValueKind);
            Assert.True(capabilities.GetProperty("workspace").GetProperty("workspaceFolders").GetProperty("changeNotifications").GetBoolean());
            Assert.Equal(lensNavigation == true, capabilities.TryGetProperty("codeLensProvider", out var codeLens));
            if (lensNavigation == true)
                Assert.Equal(lensResolve, codeLens.GetProperty("resolveProvider").GetBoolean());
            Assert.Equal(workDoneProgress ? JsonValueKind.Object : JsonValueKind.True,
                capabilities.GetProperty("referencesProvider").ValueKind);
            Assert.Equal(lensNavigation == true, capabilities.TryGetProperty("executeCommandProvider", out _));
            Assert.Equal(inlineCompletion, capabilities.TryGetProperty("inlineCompletionProvider", out _));
            Assert.Equal(completionResolveProperties?.Contains("documentation") == true,
                capabilities.GetProperty("completionProvider").GetProperty("resolveProvider").GetBoolean());
            await SendAsync("initialized", null, new { });
        }

        internal async Task<JsonElement> ReadPublishedDiagnosticsAsync()
        {
            var message = await ReadAsync();
            Assert.Equal("textDocument/publishDiagnostics", message.GetProperty("method").GetString());
            return message.GetProperty("params");
        }

        internal async Task ShutdownAsync()
        {
            Assert.Equal(JsonValueKind.Null, (await RequestAsync("shutdown")).ValueKind);
            await SendAsync("exit", null, null);
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, await stderr);
        }

        internal async Task<JsonElement> RequestAsync(string method, object? parameters = null)
        {
            var response = await ExchangeAsync(method, parameters);
            Assert.True(response.TryGetProperty("result", out JsonElement result), response.GetRawText());
            return result;
        }

        internal async Task<JsonElement> ExchangeAsync(string method, object? parameters, Func<JsonElement, bool>? showDocument = null)
        {
            int id = ++sequence;
            await SendAsync(method, id, parameters);
            if (showDocument is not null)
            {
                var request = await ReadAsync();
                Assert.Equal("window/showDocument", request.GetProperty("method").GetString());
                await SendFrameAsync(new
                {
                    jsonrpc = "2.0",
                    id = request.GetProperty("id"),
                    result = new { success = showDocument(request.GetProperty("params")) },
                });
            }
            JsonElement response = await ReadAsync();
            Assert.Equal(id, response.GetProperty("id").GetInt32());
            return response;
        }

        internal Task RespondAsync(JsonElement id) =>
            SendFrameAsync(new { jsonrpc = "2.0", id, result = (object?)null });

        internal Task SendAsync(string method, int? id, object? parameters)
        {
            var message = new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["method"] = method };
            if (id is not null)
                message["id"] = id.Value;
            if (parameters is not null)
                message["params"] = parameters;
            return SendFrameAsync(message);
        }

        internal async Task<JsonElement> DebugRequestAsync(string command, object arguments)
        {
            int seq = ++sequence;
            await SendFrameAsync(new { type = "request", seq, command, arguments });
            var response = await ReadAsync();
            Assert.Equal(seq, response.GetProperty("request_seq").GetInt32());
            return response;
        }

        internal async Task<JsonElement> WaitForDebugEventAsync(string eventName, List<string>? output = null)
        {
            while (true)
            {
                var message = await ReadAsync();
                Assert.Equal("event", message.GetProperty("type").GetString());
                var actual = message.GetProperty("event").GetString();
                if (actual == eventName)
                    return message;
                Assert.Equal("output", actual);
                if (output is not null)
                    output.Add(message.GetProperty("body").GetProperty("output").GetString()!);
            }
        }

        internal async Task SendFrameAsync<T>(T message)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(message);
            var stream = process.StandardInput.BaseStream;
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"), timeout.Token);
            await stream.WriteAsync(body, timeout.Token);
            await stream.FlushAsync(timeout.Token);
        }

        internal async Task<JsonElement> ReadAsync()
        {
            var stream = process.StandardOutput.BaseStream;
            var header = new StringBuilder();
            byte[] one = new byte[1];
            try
            {
                do
                {
                    Assert.True(header.Length < 8192, "Overlong LSP header.");
                    await stream.ReadExactlyAsync(one, timeout.Token);
                    header.Append((char)one[0]);
                }
                while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal));

                int length = int.Parse(ContentLength().Match(header.ToString()).Groups[1].Value);
                byte[] body = new byte[length];
                await stream.ReadExactlyAsync(body, timeout.Token);
                using var message = JsonDocument.Parse(body);
                return message.RootElement.Clone();
            }
            catch (EndOfStreamException ex)
            {
                throw new IOException("Native server closed stdout: " + await stderr.WaitAsync(timeout.Token), ex);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await stderr;
            process.Dispose();
            timeout.Dispose();
        }
    }
}
