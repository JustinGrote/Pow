using System.Text.Json;
using System.Text.Json.Serialization;

public sealed partial class NativeServerTests
{
    private static async Task<(NativeServer Server, object TextDocument)> OpenVariableDocumentAsync(string uri, string text)
    {
        var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri, version = 1, languageId = "powershell", text } });
        return (server, new { uri });
    }

    private static TextPosition At(string text, string marker, int occurrence = 0, int shift = 0)
    {
        int offset = -1;
        for (int i = 0; i <= occurrence; i++)
            offset = text.IndexOf(marker, offset + 1, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Missing marker {marker}");
        offset += shift;
        int line = text[..offset].Count(static character => character == '\n');
        int lineStart = offset == 0 ? 0 : text.LastIndexOf('\n', offset - 1) + 1;
        return new(line, offset - lineStart);
    }

    private static string RangeOf(string text, string marker, int occurrence = 0, int shift = 0, int? length = null)
    {
        var start = At(text, marker, occurrence, shift);
        return JsonSerializer.Serialize(Range(start.Line, start.Character, start.Line,
            start.Character + (length ?? marker.Length - shift)));
    }

    private static string ApplyEdits(string text, JsonElement workspaceEdit, string uri, int version)
    {
        var change = Assert.Single(workspaceEdit.GetProperty("documentChanges").EnumerateArray());
        Assert.Equal(uri, change.GetProperty("textDocument").GetProperty("uri").GetString());
        Assert.Equal(version, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        var lines = text.Split('\n');
        var edits = change.GetProperty("edits").EnumerateArray().Select(edit =>
        {
            var range = edit.GetProperty("range");
            int line = range.GetProperty("start").GetProperty("line").GetInt32();
            Assert.Equal(line, range.GetProperty("end").GetProperty("line").GetInt32());
            return (Line: line, Start: range.GetProperty("start").GetProperty("character").GetInt32(),
                End: range.GetProperty("end").GetProperty("character").GetInt32(), Text: edit.GetProperty("newText").GetString()!);
        }).OrderByDescending(static edit => edit.Line).ThenByDescending(static edit => edit.Start);
        foreach (var edit in edits)
            lines[edit.Line] = lines[edit.Line][..edit.Start] + edit.Text + lines[edit.Line][edit.End..];
        return string.Join('\n', lines);
    }

    private readonly record struct TextPosition([property: JsonPropertyName("line")] int Line,
        [property: JsonPropertyName("character")] int Character);

    [Fact]
    public async Task VariableHighlightsAndReferencesFollowScopesQualifiersSplatsAndStrings()
    {
        const string text = """
            $count = 1
            function Show-Count {
                $count = 2
                "😀 $count ${count}"
            }
            function Read-Count { $script:count; $count; Write-Output @count; $_; $true }
            $count++
            """;
        var (server, textDocument) = await OpenVariableDocumentAsync("file:///variable-highlights.ps1", text);
        await using var _ = server;

        IEnumerable<(string Range, int Kind)> Highlights(JsonElement result) =>
            result.EnumerateArray().Select(item => (item.GetProperty("range").GetRawText(), item.GetProperty("kind").GetInt32()));

        var script = await server.RequestAsync("textDocument/documentHighlight",
            new { textDocument, position = At(text, "$count", 0, 1) });
        Assert.Equal([
            (RangeOf(text, "$count"), 3), (RangeOf(text, "$script:count"), 2), (RangeOf(text, "$count", 3), 2),
            (RangeOf(text, "@count"), 2), (RangeOf(text, "$count", 4), 3),
        ], Highlights(script));

        var local = await server.RequestAsync("textDocument/documentHighlight",
            new { textDocument, position = At(text, "${count}", 0, 3) });
        Assert.Equal([(RangeOf(text, "$count", 1), 3), (RangeOf(text, "$count", 2), 2), (RangeOf(text, "${count}"), 2)],
            Highlights(local));

        var references = await server.RequestAsync("textDocument/references",
            new { textDocument, position = At(text, "$count", 1), context = new { includeDeclaration = false } });
        Assert.Equal([RangeOf(text, "$count", 2), RangeOf(text, "${count}")],
            references.EnumerateArray().Select(static item => item.GetProperty("range").GetRawText()));

        foreach (var automatic in new[] { "$_", "$true" })
            Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("textDocument/documentHighlight",
                new { textDocument, position = At(text, automatic, 0, 1) })).ValueKind);
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task VariableRenameUpdatesQualifiedSplattedAndInterpolatedUses()
    {
        const string uri = "file:///variable-rename.ps1";
        const string text = """
            $items = @{ A = 1 }
            Write-Output @items "$items ${items} $($items.Count)" $script:items
            foreach ($item in $items.Keys) { $item }
            """;
        var (server, textDocument) = await OpenVariableDocumentAsync(uri, text);
        await using var _ = server;
        var position = At(text, "$items", 0, 2);

        var prepare = await server.RequestAsync("textDocument/prepareRename", new { textDocument, position });
        Assert.Equal("items", prepare.GetProperty("placeholder").GetString());
        Assert.Equal(RangeOf(text, "$items", 0, 1), prepare.GetProperty("range").GetRawText());

        var rename = await server.RequestAsync("textDocument/rename", new { textDocument, position, newName = "$things" });
        Assert.Equal(text.Replace("items", "things", StringComparison.Ordinal), ApplyEdits(text, rename, uri, 1));
        var bare = await server.RequestAsync("textDocument/rename",
            new { textDocument, position = At(text, "$item ", 0, 1), newName = "entry" });
        Assert.Equal(text.Replace("$item ", "$entry ", StringComparison.Ordinal).Replace("$item }", "$entry }", StringComparison.Ordinal),
            ApplyEdits(text, bare, uri, 1));

        foreach (var (newName, code) in new[]
        {
            ("item", -32803), ("PSItem", -32803), ("true", -32803), ("9lives", -32602), ("${two words}", -32602), ("a-b", -32602),
        })
        {
            var reply = await server.ExchangeAsync("textDocument/rename", new { textDocument, position, newName });
            Assert.Equal(code, reply.GetProperty("error").GetProperty("code").GetInt32());
        }
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("$value = 1; Set-Variable -Name value -Value 2; $value")]
    [InlineData("$value = 1; Get-Variable value; $value")]
    [InlineData("$value = 1; $ExecutionContext.SessionState.PSVariable.Get('x'); $value")]
    [InlineData("$value = 1; Invoke-Expression $command; $value")]
    [InlineData("$value = 1; function Inner { $value = 2 }; $value")]
    [InlineData("$value = 1; function Inner { $global:value }; $value")]
    [InlineData("$value = 1; if (")]
    [InlineData("param($value) $value")]
    [InlineData("$value = 1; & { param($value) $value }")]
    public async Task VariableRenameDeclinesDynamicShadowedOrBrokenScripts(string text)
    {
        var (server, textDocument) = await OpenVariableDocumentAsync("file:///variable-decline.ps1", text);
        await using var _ = server;
        var position = At(text, "$value", 0, 1);
        Assert.Equal(JsonValueKind.Null,
            (await server.RequestAsync("textDocument/prepareRename", new { textDocument, position })).ValueKind);
        var reply = await server.ExchangeAsync("textDocument/rename", new { textDocument, position, newName = "other" });
        Assert.Equal(-32803, reply.GetProperty("error").GetProperty("code").GetInt32());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task ParameterRenameUpdatesExactNamedArgumentsAtEveryLocalCallSite()
    {
        const string uri = "file:///parameter-rename.ps1";
        const string text = """
            function Show-Greeting { param([string] $Name, $Count) "Hello $Name"; Show-Greeting -Count 1 -Name:$Name }
            Show-Greeting -Name 'World'
            function Invoke-Greeting { Show-Greeting -name 'Nested' }
            """;
        var (server, textDocument) = await OpenVariableDocumentAsync(uri, text);
        await using var _ = server;

        var argument = At(text, "-Name 'World'", 0, 2);
        var prepare = await server.RequestAsync("textDocument/prepareRename", new { textDocument, position = argument });
        Assert.Equal("Name", prepare.GetProperty("placeholder").GetString());
        Assert.Equal(RangeOf(text, "-Name 'World'", 0, 1, 4), prepare.GetProperty("range").GetRawText());

        var rename = await server.RequestAsync("textDocument/rename", new { textDocument, position = argument, newName = "Person" });
        Assert.Equal("""
            function Show-Greeting { param([string] $Person, $Count) "Hello $Person"; Show-Greeting -Count 1 -Person:$Person }
            Show-Greeting -Person 'World'
            function Invoke-Greeting { Show-Greeting -Person 'Nested' }
            """, ApplyEdits(text, rename, uri, 1));
        foreach (var common in new[] { "Verbose", "Count" })
        {
            var reply = await server.ExchangeAsync("textDocument/rename", new { textDocument, position = argument, newName = common });
            Assert.Equal(-32803, reply.GetProperty("error").GetProperty("code").GetInt32());
        }

        foreach (var (version, unsafeText) in new[]
        {
            (2, text + "\nShow-Greeting -Na 'abbreviated'"),
            (3, text + "\nShow-Greeting @arguments"),
            (4, text.Replace("\"Hello $Name\"", "$PSBoundParameters['Name']", StringComparison.Ordinal)),
        })
        {
            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri, version },
                contentChanges = new[] { new { text = unsafeText } },
            });
            Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("textDocument/prepareRename",
                new { textDocument, position = At(unsafeText, "$Name", 0, 1) })).ValueKind);
        }
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task ModuleFilesAllowFunctionAndVariableRenameButDataFilesDoNot()
    {
        const string text = "$state = 1\nfunction Get-State { $script:state }\nGet-State";
        const string uri = "file:///variable-module.psm1";
        var (server, textDocument) = await OpenVariableDocumentAsync(uri, text);
        await using var _ = server;

        var variable = await server.RequestAsync("textDocument/rename",
            new { textDocument, position = At(text, "$state", 0, 1), newName = "status" });
        Assert.Equal(text.Replace("state =", "status =", StringComparison.Ordinal).Replace("script:state", "script:status", StringComparison.Ordinal),
            ApplyEdits(text, variable, uri, 1));
        var function = await server.RequestAsync("textDocument/rename",
            new { textDocument, position = At(text, "Get-State", 1), newName = "Get-Status" });
        Assert.Equal(text.Replace("Get-State", "Get-Status", StringComparison.Ordinal), ApplyEdits(text, function, uri, 1));

        var data = new { uri = "file:///variable-data.psd1" };
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { data.uri, version = 1, languageId = "powershell", text } });
        Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("textDocument/prepareRename",
            new { textDocument = data, position = At(text, "$state", 0, 1) })).ValueKind);
        await server.ShutdownAsync();
    }
}
