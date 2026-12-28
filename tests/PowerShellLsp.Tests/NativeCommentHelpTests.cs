using System.Text.Json;

public sealed partial class NativeServerTests
{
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
                                        "  .DESCRIPTION\r\n  ${2:Describe how to use this function.}\r\n  #>\r\n$0",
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
                ".DESCRIPTION\nDescribe how to use this function.\n#>\n",
        });
        Assert.True(JsonElement.DeepEquals(expected, edit), edit.GetRawText());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { range = edit.GetProperty("range"), text = edit.GetProperty("newText").GetString() } },
        });
        Assert.Empty((await RequestHelpActionsAsync(server, Range(7, 10, 7, 10), "refactor.rewrite")).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CommentHelpRequiresLiteralActionsAndVersionedEdits(bool literalSupport, bool documentChanges)
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        var capabilities = await InitializeHelpActionsAsync(server, literalSupport, documentChanges);
        Assert.False(capabilities.TryGetProperty("codeActionProvider", out _));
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

    private static async Task<JsonElement> InitializeHelpActionsAsync(NativeServer server, bool literalSupport, bool documentChanges)
    {
        var initialized = await server.RequestAsync("initialize", new
        {
            capabilities = new
            {
                textDocument = new
                {
                    diagnostic = new { },
                    codeAction = literalSupport ? new { codeActionLiteralSupport = new { } } : null,
                },
                workspace = new { workspaceEdit = new { documentChanges, snippetEditSupport = true } },
            },
        });
        await server.SendAsync("initialized", null, new { });
        return initialized.GetProperty("capabilities");
    }

    private static Task<JsonElement> RequestHelpActionsAsync(NativeServer server, object range, params string[] only) =>
        server.RequestAsync("textDocument/codeAction", new { textDocument = new { uri = Uri }, range, context = new { only } });
}
