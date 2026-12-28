using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData("untitled:LocalTypeReferences")]
    [InlineData("file:///local-type-references.ps1")]
    public async Task ReferencesAndHighlightsResolveOnlyExplicitLocalTypeNamesInTheCurrentBuffer(string uri)
    {
        const string text = """
            class RefWidget {}
            class RefChild : refwidget { [REFSHADE] $Shade }
            enum RefShade { Red }
            class RefUnused {}
            "🚀"; [REFWIDGET]::new()
            [RefWidget] $widget = $null
            [refshade]::Red
            $null = [RefWidget[]]
            $null = [List[RefWidget]]
            $null = [Other.RefWidget]
            $null = [RefNonlocal]
            $null = '[RefWidget]' # RefWidget
            class RefDuplicate {}
            enum refduplicate { Red }
            $null = [RefDuplicate]
            """;
        var textDocument = new { uri };
        var lines = text.Split('\n');
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = "untitled:OtherTypeReferences", version = 1, text = "class RefNonlocal {}\n[RefWidget]::new()" } });
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });

        Task<JsonElement> References((int Line, string Name) at, bool includeDeclaration) =>
            server.RequestAsync("textDocument/references",
                new { textDocument, position = PositionAt(at), context = new { includeDeclaration } });

        Task<JsonElement> Highlights((int Line, string Name) at) =>
            server.RequestAsync("textDocument/documentHighlight", new { textDocument, position = PositionAt(at) });

        object PositionAt((int Line, string Name) at) =>
            new { line = at.Line, character = Start(at) };

        int Start((int Line, string Name) at) => lines[at.Line].IndexOf(at.Name, StringComparison.Ordinal);

        string ExpectedRange((int Line, string Name) at) =>
            JsonSerializer.Serialize(Range(at.Line, Start(at), at.Line, Start(at) + at.Name.Length));

        void CheckLocations(JsonElement result, params (int Line, string Name)[] expected)
        {
            Assert.Equal(expected.Select(ExpectedRange), result.EnumerateArray().Select(location =>
            {
                Assert.Equal(uri, location.GetProperty("uri").GetString());
                return location.GetProperty("range").GetRawText();
            }));
        }

        void CheckHighlights(JsonElement result, params (int Line, string Name)[] expected) =>
            Assert.Equal(expected.Select((at, index) => (ExpectedRange(at), index == 0 ? 3 : 2)),
                result.EnumerateArray().Select(item => (item.GetProperty("range").GetRawText(), item.GetProperty("kind").GetInt32())));

        (int Line, string Name)[] widget = [(0, "RefWidget"), (1, "refwidget"), (4, "REFWIDGET"), (5, "RefWidget")];
        CheckLocations(await References(widget[0], true), widget);
        CheckLocations(await References(widget[2], false), widget[1..]);
        CheckHighlights(await Highlights(widget[1]), widget);
        (int Line, string Name)[] shade = [(2, "RefShade"), (1, "REFSHADE"), (6, "refshade")];
        CheckLocations(await References(shade[2], true), shade);
        CheckHighlights(await Highlights(shade[0]), shade);
        CheckLocations(await References((3, "RefUnused"), false));
        CheckHighlights(await Highlights((3, "RefUnused")), (3, "RefUnused"));

        foreach (var at in new[]
        {
            (4, "new"), (6, "Red"), (7, "RefWidget"), (8, "RefWidget"), (9, "RefWidget"),
            (10, "RefNonlocal"), (11, "RefWidget"), (12, "RefDuplicate"), (13, "refduplicate"), (14, "RefDuplicate"),
        })
        {
            Assert.Equal(JsonValueKind.Null, (await References(at, true)).ValueKind);
            Assert.Equal(JsonValueKind.Null, (await Highlights(at)).ValueKind);
        }

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { text = text.Replace("[REFWIDGET]", "[RefMissing]", StringComparison.Ordinal) } },
        });
        CheckLocations(await References(widget[0], true), widget[0], widget[1], widget[3]);
        CheckHighlights(await Highlights(widget[0]), widget[0], widget[1], widget[3]);
        await server.ShutdownAsync();
    }
}
