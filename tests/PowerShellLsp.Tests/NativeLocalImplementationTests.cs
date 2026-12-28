using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Fact]
    public async Task ImplementationFindsDirectSubclassesOfUnambiguousClassesInTheCurrentBuffer()
    {
        const string uri = "untitled:LocalImplementation";
        const string text = """
            class ImplBase {}
            class ImplFirst : implbase {}
            class ImplLeaf : ImplFirst {}
            class ImplSecond : IMPLBASE {}
            enum ImplColor { Red }
            class ImplCycleA : ImplCycleB {}
            class ImplCycleB : ImplCycleA {}
            class ImplCycleChild : ImplCycleA {}
            class ImplDuplicate {}
            class iMPLDuplicate {}
            class ImplAmbiguousChild : ImplDuplicate {}
            class ImplNonlocalChild : ImplNonlocal {}
            [IMPLBASE]::new()
            $null = [ImplBase[]]
            [ImplColor]::Red
            [System.DateTime]::Now
            $null = [ImplMissing]
            $null = [ImplDuplicate]
            $null = [ImplNonlocal]
            """;
        var textDocument = new { uri };
        await using var server = new NativeServer();
        var initialize = await server.RequestAsync("initialize", new
        {
            capabilities = new { textDocument = new { diagnostic = new { }, implementation = new { } } },
        });
        Assert.True(initialize.GetProperty("capabilities").GetProperty("implementationProvider").GetBoolean());
        await server.SendAsync("initialized", null, new { });
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = "untitled:OtherImplementation", version = 1, text = "class ImplNonlocal {}\nclass ImplOther : ImplBase {}" } });
        await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });

        async Task<JsonElement[]> At(int line, int character) =>
            (await server.RequestAsync("textDocument/implementation",
                new { textDocument, position = new { line, character } })).EnumerateArray().ToArray();

        void CheckLocation(JsonElement location, int line, int nameLength)
        {
            Assert.Equal(uri, location.GetProperty("uri").GetString());
            Assert.Equal(JsonSerializer.Serialize(Range(line, 6, line, 6 + nameLength)), location.GetProperty("range").GetRawText());
        }

        foreach (var (line, character) in new[] { (0, 6), (1, 18), (12, 1) })
        {
            Assert.Collection(await At(line, character),
                location => CheckLocation(location, 1, "ImplFirst".Length),
                location => CheckLocation(location, 3, "ImplSecond".Length));
        }

        foreach (var (line, character) in new[]
        {
            (2, 6), (4, 5), (5, 6), (6, 6), (7, 6), (8, 6), (9, 6),
            (13, 9), (14, 1), (15, 1), (16, 9), (17, 9), (18, 9),
        })
            Assert.Empty(await At(line, character));

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[] { new { text = text.Replace("ImplSecond : IMPLBASE", "ImplSecond : ImplFirst", StringComparison.Ordinal) } },
        });
        CheckLocation(Assert.Single(await At(12, 1)), 1, "ImplFirst".Length);
        await server.ShutdownAsync();
    }
}
