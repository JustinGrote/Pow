using System.Text.Json;

public sealed partial class NativeServerTests
{
    private const string CommentHelpDocumentationCommand = "pow.showCommentBasedHelpDocumentation";

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, null, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task CommentHelpDocumentationRequiresClientSupportAndEditorNavigation(
        bool? documentationSupport, bool? showDocument, bool codeLens)
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        var capabilities = await InitializeHelpActionsAsync(server, literalSupport: true, documentChanges: true,
            documentationSupport, showDocument, codeLens);
        bool hasDocumentation = documentationSupport == true && showDocument == true;
        Assert.Equal(hasDocumentation, capabilities.GetProperty("codeActionProvider").TryGetProperty("documentation", out _));
        List<string> expectedCommands = [];
        if (codeLens && showDocument == true)
            expectedCommands.Add("pow.showFirstCall");
        if (hasDocumentation)
            expectedCommands.Add(CommentHelpDocumentationCommand);
        Assert.Equal(expectedCommands.Count > 0, capabilities.TryGetProperty("executeCommandProvider", out var commands));
        if (expectedCommands.Count > 0)
            Assert.Equal(expectedCommands, commands.GetProperty("commands").EnumerateArray().Select(static command => command.GetString()));
        if (!hasDocumentation)
        {
            var disabled = await server.ExchangeAsync("workspace/executeCommand", new { command = CommentHelpDocumentationCommand });
            Assert.Equal(-32602, disabled.GetProperty("error").GetProperty("code").GetInt32());
        }
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CommentHelpDocumentationCommandOpensOnlyTheFixedMicrosoftLearnPage()
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        var capabilities = await InitializeHelpActionsAsync(server, literalSupport: true, documentChanges: true,
            documentationSupport: true, showDocument: true);
        var provider = capabilities.GetProperty("codeActionProvider");
        var documentation = Assert.Single(provider.GetProperty("documentation").EnumerateArray());
        Assert.Equal("refactor.rewrite", documentation.GetProperty("kind").GetString());
        var command = documentation.GetProperty("command");
        Assert.Equal("Learn about comment-based help", command.GetProperty("title").GetString());
        Assert.Equal(CommentHelpDocumentationCommand, command.GetProperty("command").GetString());
        Assert.False(command.TryGetProperty("arguments", out _));
        Assert.False(capabilities.TryGetProperty("codeLensProvider", out _));
        Assert.Equal(CommentHelpDocumentationCommand, Assert.Single(capabilities.GetProperty("executeCommandProvider")
            .GetProperty("commands").EnumerateArray()).GetString());

        var invalid = await server.ExchangeAsync("workspace/executeCommand", new
        {
            command = CommentHelpDocumentationCommand,
            arguments = new[] { new { uri = "https://example.invalid", version = 1, name = "Get-Target", start = 10 } },
        });
        Assert.Equal(-32602, invalid.GetProperty("error").GetProperty("code").GetInt32());

        bool CheckDocument(JsonElement parameters, bool success)
        {
            var expected = JsonSerializer.SerializeToElement(new
            {
                uri = "https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.core/about/about_comment_based_help",
                external = true,
            });
            Assert.True(JsonElement.DeepEquals(expected, parameters), parameters.GetRawText());
            return success;
        }

        var opened = await server.ExchangeAsync("workspace/executeCommand", command, parameters => CheckDocument(parameters, true));
        Assert.Equal(JsonValueKind.Null, opened.GetProperty("result").ValueKind);
        var declined = await server.ExchangeAsync("workspace/executeCommand",
            new { command = CommentHelpDocumentationCommand, arguments = Array.Empty<object>() },
            parameters => CheckDocument(parameters, false));
        Assert.Equal(-32803, declined.GetProperty("error").GetProperty("code").GetInt32());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CommentHelpIsAnExactVersionedSnippetForTheSelectedDeclaration()
    {
        await using var server = new NativeServer();
        var capabilities = await InitializeHelpActionsAsync(server, literalSupport: true, documentChanges: true);
        Assert.Equal(new[] { "quickfix", "refactor.rewrite" }, capabilities.GetProperty("codeActionProvider")
            .GetProperty("codeActionKinds").EnumerateArray().Select(static kind => kind.GetString()));
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 36, text = "function Get-Old {}" } });
        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 37 },
            contentChanges = new[] { new { text = "$null = 0\r\n  function Get-Target { 'not a # comment' }\r\n" } },
        });

        var range = Range(1, 11, 1, 21);
        var action = Assert.Single((await RequestHelpActionsAsync(server, range, "refactor")).EnumerateArray());
        var expected = JsonSerializer.SerializeToElement(new
        {
            title = "Add comment-based help",
            kind = "refactor.rewrite",
            diagnostics = Array.Empty<object>(),
            edit = new
            {
                documentChanges = new[]
                {
                    new
                    {
                        textDocument = new { uri = Uri, version = 37 },
                        edits = new[]
                        {
                            new
                            {
                                range = Range(1, 0, 1, 0),
                                snippet = new
                                {
                                    kind = "snippet",
                                    value = "  <#\r\n  .SYNOPSIS\r\n  ${1:Briefly describe what this function does.}\r\n\r\n" +
                                        "  .DESCRIPTION\r\n  ${2:Describe how to use this function.}\r\n\r\n" +
                                        "  .EXAMPLE\r\n  ${3:Get-Target}\r\n\r\n" +
                                        "  .NOTES\r\n  ${4:Add any additional notes.}\r\n  #>\r\n$0",
                                },
                            },
                        },
                    },
                },
            },
        });
        Assert.True(JsonElement.DeepEquals(expected, action), action.GetRawText());
        Assert.Empty((await RequestHelpActionsAsync(server, range, "quickfix")).EnumerateArray());
        Assert.Empty((await RequestHelpActionsAsync(server, range, "refactor.rewrite.other")).EnumerateArray());
        Assert.Empty((await RequestHelpActionsAsync(server, range, "refactor.rew")).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CommentHelpFallsBackToPlainTextWithoutSnippetSupport()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = "function Get-Target {}" } });

        var action = Assert.Single((await RequestHelpActionsAsync(server, Range(0, 10, 0, 10), "")).EnumerateArray());
        var change = Assert.Single(action.GetProperty("edit").GetProperty("documentChanges").EnumerateArray());
        Assert.Equal(1, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        var edit = Assert.Single(change.GetProperty("edits").EnumerateArray());
        var expected = JsonSerializer.SerializeToElement(new
        {
            range = Range(0, 0, 0, 0),
            newText = "<#\n.SYNOPSIS\nBriefly describe what this function does.\n\n" +
                ".DESCRIPTION\nDescribe how to use this function.\n\n" +
                ".EXAMPLE\nGet-Target\n\n.NOTES\nAdd any additional notes.\n#>\n",
        });
        Assert.True(JsonElement.DeepEquals(expected, edit), edit.GetRawText());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { range = edit.GetProperty("range"), text = edit.GetProperty("newText").GetString() } },
        });
        Assert.Empty((await RequestHelpActionsAsync(server, Range(13, 10, 13, 10), "refactor.rewrite")).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CommentHelpSnippetDocumentsParamBlockParametersInOrderWithEscapedNames()
    {
        await using var server = new NativeServer();
        await InitializeHelpActionsAsync(server, literalSupport: true, documentChanges: true);
        const string source = "function Get-A$b {\n  param(\n    [Parameter(Mandatory)][string]$Name,\n" +
            "    [int]${a$b},\n    ${x`}y},\n    ${p\\q}\n  )\n}\n";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = source } });

        var action = Assert.Single((await RequestHelpActionsAsync(server, Range(0, 10, 0, 10), "refactor")).EnumerateArray());
        var edit = Assert.Single(Assert.Single(action.GetProperty("edit").GetProperty("documentChanges").EnumerateArray())
            .GetProperty("edits").EnumerateArray());
        Assert.Equal("<#\n.SYNOPSIS\n${1:Briefly describe what this function does.}\n\n" +
            ".DESCRIPTION\n${2:Describe how to use this function.}\n\n" +
            ".PARAMETER Name\n${3:Describe the Name parameter.}\n\n" +
            ".PARAMETER a\\$b\n${4:Describe the a\\$b parameter.}\n\n" +
            ".PARAMETER x\\}y\n${5:Describe the x\\}y parameter.}\n\n" +
            ".PARAMETER p\\\\q\n${6:Describe the p\\\\q parameter.}\n\n" +
            ".EXAMPLE\n${7:Get-A\\$b}\n\n" +
            ".NOTES\n${8:Add any additional notes.}\n#>\n$0",
            edit.GetProperty("snippet").GetProperty("value").GetString());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CommentHelpPlainTextDocumentsInlineParameters()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null, new
        {
            textDocument = new { uri = Uri, version = 1, text = "\tfunction Get-Thing([string]$Name, $Count = 1) {}\r\n" },
        });

        var action = Assert.Single((await RequestHelpActionsAsync(server, Range(0, 11, 0, 11), "refactor")).EnumerateArray());
        var edit = Assert.Single(Assert.Single(action.GetProperty("edit").GetProperty("documentChanges").EnumerateArray())
            .GetProperty("edits").EnumerateArray());
        Assert.Equal("\t<#\r\n\t.SYNOPSIS\r\n\tBriefly describe what this function does.\r\n\r\n" +
            "\t.DESCRIPTION\r\n\tDescribe how to use this function.\r\n\r\n" +
            "\t.PARAMETER Name\r\n\tDescribe the Name parameter.\r\n\r\n" +
            "\t.PARAMETER Count\r\n\tDescribe the Count parameter.\r\n\r\n" +
            "\t.EXAMPLE\r\n\tGet-Thing\r\n\r\n\t.NOTES\r\n\tAdd any additional notes.\r\n\t#>\r\n",
            edit.GetProperty("newText").GetString());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CommentHelpRequiresLiteralActionsAndVersionedEdits(bool literalSupport, bool documentChanges)
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        var capabilities = await InitializeHelpActionsAsync(server, literalSupport, documentChanges,
            documentationSupport: true, showDocument: true);
        Assert.False(capabilities.TryGetProperty("codeActionProvider", out _));
        Assert.False(capabilities.TryGetProperty("executeCommandProvider", out _));
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text = "function Get-Target {}" } });
        Assert.Empty((await RequestHelpActionsAsync(server, Range(0, 10, 0, 10), "refactor")).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task CommentHelpDeclinesAmbiguousSelectionsScopesAndComments()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        var textDocument = new { uri = Uri };
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri = Uri, version = 1, text = "" } });
        (string Text, int Line, int Start, int End)[] cases =
        [
            ("function Get-Target {}", 0, 1, 1),
            ("function Get-Target {}", 0, 9, 20),
            ("function Get-Target {}\nGet-Target", 1, 1, 1),
            ("function Get-Target {}\nfunction get-target {}", 0, 10, 10),
            ("function Get-Target {}\nfunction script:Get-Target {}", 0, 10, 10),
            ("function script:Get-Target {}", 0, 17, 17),
            ("function Outer {\n  function Get-Target {}\n}", 1, 12, 12),
            ("if ($true) {\n  function Get-Target {}\n}", 1, 12, 12),
            ("filter Get-Target {}", 0, 8, 8),
            ("$null = 0; function Get-Target {}", 0, 21, 21),
            ("`\nfunction Get-Target {}", 1, 10, 10),
            ("<#\n.SYNOPSIS\nAlready documented.\n#>\nfunction Get-Target {}", 4, 10, 10),
            ("# Ambiguous heading.\r\n\r\nfunction Get-Target {}", 2, 10, 10),
            ("function Get-Target {\n    Get-Date\n    # Ambiguous footer.\n}", 0, 10, 10),
            ("function Get-Target {} # Ambiguous trailing comment.", 0, 10, 10),
            ("function Get-Target {}\n\n# Ambiguous following comment.", 0, 10, 10),
            ("function Get-Target {\n", 0, 10, 10),
            ("# using module example\nfunction Get-Target {}", 1, 10, 10),
            ("function Get-Target(${a#>b}) {}", 0, 10, 10),
        ];
        int version = 1;
        foreach (var (text, line, start, end) in cases)
        {
            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri = Uri, version = ++version },
                contentChanges = new[] { new { text } },
            });
            var actions = await RequestHelpActionsAsync(server, Range(line, start, line, end), "refactor");
            Assert.True(actions.GetArrayLength() == 0, $"Unexpected action: {actions.GetRawText()} for {text}");
        }

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = ++version },
            contentChanges = new[] { new { text = "function Get-Target {\n" } },
        });
        var diagnostic = Assert.Single((await server.RequestAsync("textDocument/diagnostic", new { textDocument }))
            .GetProperty("items").EnumerateArray());
        var diagnosticRange = diagnostic.GetProperty("range");
        Assert.Empty((await RequestHelpActionsAsync(server, diagnosticRange, "refactor", "quickfix.child")).EnumerateArray());
        var fix = Assert.Single((await RequestHelpActionsAsync(server, diagnosticRange, "")).EnumerateArray());
        Assert.Equal("quickfix", fix.GetProperty("kind").GetString());
        await server.ShutdownAsync();
    }

    private static async Task<JsonElement> InitializeHelpActionsAsync(NativeServer server, bool literalSupport,
        bool documentChanges, bool? documentationSupport = null, bool? showDocument = null, bool codeLens = false)
    {
        var codeAction = new Dictionary<string, object>();
        if (literalSupport)
            codeAction["codeActionLiteralSupport"] = new { };
        if (documentationSupport.HasValue)
            codeAction["documentationSupport"] = documentationSupport.Value;
        var initialized = await server.RequestAsync("initialize", new
        {
            capabilities = new
            {
                textDocument = new
                {
                    diagnostic = new { },
                    codeAction,
                    codeLens = codeLens ? new { } : null,
                },
                workspace = new { workspaceEdit = new { documentChanges, snippetEditSupport = true } },
                window = showDocument.HasValue ? new { showDocument = new { support = showDocument.Value } } : null,
            },
        });
        await server.SendAsync("initialized", null, new { });
        return initialized.GetProperty("capabilities");
    }

    private static Task<JsonElement> RequestHelpActionsAsync(NativeServer server, object range, params string[] only) =>
        server.RequestAsync("textDocument/codeAction", new { textDocument = new { uri = Uri }, range, context = new { only } });
}
