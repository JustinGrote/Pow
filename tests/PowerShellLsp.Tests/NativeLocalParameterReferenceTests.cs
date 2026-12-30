using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData("untitled:LocalParameterReferences")]
    [InlineData("file:///local-parameter-references.ps1")]
    public async Task LocalParameterReferencesAndHighlightsUseExactNamesAndTheCurrentBuffer(string uri)
    {
        const string text = """
            function Show-Example { param([Alias('Other')][string] $Name, $Unused) $Name }
            '😀'; show-example -nAME:'value'
            SHOW-EXAMPLE -Name 'second'
            Show-Example -Na 'abbreviation'
            Show-Example -Other 'alias'
            Show-Example @options -Name 'splat'
            function Nested { Show-Example -Name 'nested' }
            function Show-Separate($Name) {}
            Show-Separate -Name 'separate'
            """;
        var textDocument = new { uri };
        var lines = text.Split('\n');
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });

        Task<JsonElement> References(int line, int character, bool includeDeclaration) =>
            server.RequestAsync("textDocument/references",
                new { textDocument, position = new { line, character }, context = new { includeDeclaration } });

        Task<JsonElement> Highlights(int line, int character) =>
            server.RequestAsync("textDocument/documentHighlight", new { textDocument, position = new { line, character } });

        string ExpectedRange(int line, int start, int length) =>
            JsonSerializer.Serialize(Range(line, start, line, start + length));

        IEnumerable<string> LocationRanges(JsonElement result) =>
            result.EnumerateArray().Select(location =>
            {
                Assert.Equal(uri, location.GetProperty("uri").GetString());
                return location.GetProperty("range").GetRawText();
            });

        IEnumerable<(string Range, int Kind)> HighlightRanges(JsonElement result) =>
            result.EnumerateArray().Select(item => (item.GetProperty("range").GetRawText(), item.GetProperty("kind").GetInt32()));

        int declaration = lines[0].IndexOf("$Name", StringComparison.Ordinal);
        int body = lines[0].LastIndexOf("$Name", StringComparison.Ordinal);
        int first = lines[1].IndexOf("-nAME", StringComparison.Ordinal);
        int second = lines[2].IndexOf("-Name", StringComparison.Ordinal);
        int splat = lines[5].IndexOf("-Name", StringComparison.Ordinal);
        int nested = lines[6].IndexOf("-Name", StringComparison.Ordinal);
        string declarationRange = ExpectedRange(0, declaration, "$Name".Length);
        string bodyRange = ExpectedRange(0, body, "$Name".Length);
        string firstRange = ExpectedRange(1, first, "-nAME".Length);
        string secondRange = ExpectedRange(2, second, "-Name".Length);
        string splatRange = ExpectedRange(5, splat, "-Name".Length);
        string nestedRange = ExpectedRange(6, nested, "-Name".Length);
        // Body uses and exact named arguments at every call site, including nested and splatted calls, are one binding.
        Assert.Equal([declarationRange, bodyRange, firstRange, secondRange, splatRange, nestedRange],
            LocationRanges(await References(1, first, true)));
        Assert.Equal([bodyRange, firstRange, secondRange, splatRange, nestedRange],
            LocationRanges(await References(0, declaration + 1, false)));
        Assert.Equal([(declarationRange, 3), (bodyRange, 2), (firstRange, 2), (secondRange, 2), (splatRange, 2), (nestedRange, 2)],
            HighlightRanges(await Highlights(0, declaration)));
        Assert.Equal([(declarationRange, 3), (bodyRange, 2), (firstRange, 2), (secondRange, 2), (splatRange, 2), (nestedRange, 2)],
            HighlightRanges(await Highlights(2, second + 4)));
        Assert.Empty(LocationRanges(await References(0, lines[0].IndexOf("$Unused", StringComparison.Ordinal), false)));

        foreach (var (line, character) in new[]
        {
            (1, first + "-nAME".Length), (1, lines[1].IndexOf("value", StringComparison.Ordinal)),
            (3, lines[3].IndexOf("-Na", StringComparison.Ordinal)), (4, lines[4].IndexOf("-Other", StringComparison.Ordinal)),
        })
        {
            Assert.Equal(JsonValueKind.Null, (await References(line, character, true)).ValueKind);
            Assert.Equal(JsonValueKind.Null, (await Highlights(line, character)).ValueKind);
        }

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { text = text.Replace("-nAME:", "-Na:", StringComparison.Ordinal) } },
        });
        Assert.Equal(JsonValueKind.Null, (await References(1, first, true)).ValueKind);
        Assert.Equal([declarationRange, bodyRange, secondRange, splatRange, nestedRange],
            LocationRanges(await References(0, declaration, true)));
        Assert.Equal([(declarationRange, 3), (bodyRange, 2), (secondRange, 2), (splatRange, 2), (nestedRange, 2)],
            HighlightRanges(await Highlights(0, declaration)));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task LocalParameterReferencesAndHighlightsDeclineUnsafeOrAmbiguousBindings()
    {
        const string declaration = "function Show-Example($Name) {}";
        const string call = "Show-Example -Name 'value'";
        var scripts = new[]
        {
            ($"{declaration}; function script:Show-Example($Name) {{}}", call),
            ($"{declaration}; function Wrapper {{ {declaration} }}", call),
            ($"{declaration}; & $command", call),
            ($"{declaration}; . \"$PSScriptRoot/other.ps1\"", call),
            ("function Show-Example { param($Name) dynamicparam {} }", call),
            (declaration, $"{call}\nif ("),
        };
        await using var server = new NativeServer();
        await server.InitializeAsync();
        for (int i = 0; i < scripts.Length; i++)
        {
            var (firstLine, usage) = scripts[i];
            var textDocument = new { uri = $"file:///unsafe-local-parameter-references-{i}.ps1" };
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { textDocument.uri, version = 1, text = $"{firstLine}\n{usage}" } });

            var declarationPosition = new { line = 0, character = firstLine.IndexOf("$Name", StringComparison.Ordinal) };
            var argumentPosition = new { line = 1, character = call.LastIndexOf('-') };
            Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("textDocument/references",
                new { textDocument, position = argumentPosition, context = new { includeDeclaration = true } })).ValueKind);
            Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("textDocument/documentHighlight",
                new { textDocument, position = argumentPosition })).ValueKind);

            // The parameter variable may still highlight within its function, but never at unresolved call sites.
            foreach (var result in new[]
            {
                await server.RequestAsync("textDocument/references",
                    new { textDocument, position = declarationPosition, context = new { includeDeclaration = true } }),
                await server.RequestAsync("textDocument/documentHighlight", new { textDocument, position = declarationPosition }),
            })
            {
                if (result.ValueKind == JsonValueKind.Array)
                    Assert.All(result.EnumerateArray(), item =>
                        Assert.Equal(0, item.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32()));
            }
        }
        await server.ShutdownAsync();
    }
}
