using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Fact]
    public async Task WorkspaceTypeSymbolsIncludeStaticDeclarationsAndFollowUnsavedAndWatchedChanges()
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"workspace-types-{Guid.NewGuid():N}"));
        try
        {
            string path = Path.Combine(directory.FullName, "script.psm1");
            string uri = new Uri(path).AbsoluteUri;
            const string type = "class WsIndexClass {}";
            const string state = "enum WsIndexState { Ready }";
            string text = $"throw 'Not executed'\r\n{type}\r\n{state}\r\nfunction Get-WsIndexCommand {{}}\r\n" +
                "$null = [datetime]::Now\r\n' class WsIndexString {} '\r\n";
            await File.WriteAllTextAsync(path, text);

            await using var server = new NativeServer();
            await server.InitializeAsync(workspaceUris: [new Uri(directory.FullName).AbsoluteUri]);
            async Task<JsonElement[]> SearchAsync(string query = " wsIND ") =>
                (await server.RequestAsync("workspace/symbol", new { query })).EnumerateArray().ToArray();

            Assert.Empty(await SearchAsync(""));
            var disk = await SearchAsync();
            Assert.Equal(3, disk.Length);
            Assert.Equal(12, Assert.Single(disk, symbol => NameOf(symbol) == "Get-WsIndexCommand").GetProperty("kind").GetInt32());
            CheckType(Assert.Single(disk, symbol => NameOf(symbol) == "WsIndexClass"), 5, Range(1, 0, 1, type.Length));
            CheckType(Assert.Single(disk, symbol => NameOf(symbol) == "WsIndexState"), 10, Range(2, 0, 2, state.Length));
            Assert.Equal("WsIndexState", NameOf(Assert.Single(await SearchAsync("wsstate"))));
            Assert.Empty(await SearchAsync("datetime"));

            var textDocument = new { uri };
            const string open = "enum WsIndexOpen { Ready }";
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text = open, languageId = "powershell" } });
            var overlay = Assert.Single(await SearchAsync());
            Assert.Equal("WsIndexOpen", NameOf(overlay));
            CheckType(overlay, 10, Range(0, 0, 0, open.Length));
            var documentSymbol = Assert.Single((await server.RequestAsync("textDocument/documentSymbol",
                new { textDocument })).EnumerateArray());
            CheckType(documentSymbol, 10, Range(0, 0, 0, open.Length));

            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri, version = 2 },
                contentChanges = new[] { new { text = "class BufferOnly {}" } },
            });
            Assert.Empty(await SearchAsync());
            Assert.Equal("BufferOnly", NameOf(Assert.Single(await SearchAsync(""))));
            await server.SendAsync("textDocument/didClose", null, new { textDocument });
            Assert.Equal("WsIndexClass", NameOf(Assert.Single(await SearchAsync("wsindexclass"))));

            var modified = File.GetLastWriteTimeUtc(path);
            await File.WriteAllTextAsync(path, text.Replace("WsIndexClass", "WsIndexSaved", StringComparison.Ordinal));
            File.SetLastWriteTimeUtc(path, modified);
            await server.SendAsync("workspace/didChangeWatchedFiles", null, new { changes = new[] { new { uri, type = 2 } } });
            Assert.Empty(await SearchAsync("wsindexclass"));
            CheckType(Assert.Single(await SearchAsync("wsindexsaved")), 5, Range(1, 0, 1, type.Length));
            await server.ShutdownAsync();

            static string? NameOf(JsonElement symbol) => symbol.GetProperty("name").GetString();
            void CheckType(JsonElement symbol, int kind, object range)
            {
                Assert.Equal(kind, symbol.GetProperty("kind").GetInt32());
                var location = symbol.GetProperty("location");
                Assert.Equal(uri, location.GetProperty("uri").GetString());
                Assert.Equal(JsonSerializer.Serialize(range), location.GetProperty("range").GetRawText());
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WorkspaceTypeSymbolsShareTheDiskAndResultCapsWithFunctions()
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"workspace-types-{Guid.NewGuid():N}"));
        try
        {
            var functions = Enumerable.Range(0, 255).Select(i => $"function Get-WsCap{i} {{}}");
            await File.WriteAllLinesAsync(Path.Combine(directory.FullName, "script.ps1"),
                functions.Concat(["class WsCapIndexed {}", "enum WsCapOverflow { Ready }"]));

            await using var server = new NativeServer();
            await server.InitializeAsync(workspaceUris: [new Uri(directory.FullName).AbsoluteUri]);
            async Task<JsonElement[]> SearchAsync(string query) =>
                (await server.RequestAsync("workspace/symbol", new { query })).EnumerateArray().ToArray();

            Assert.Single(await SearchAsync("wscapindexed"));
            Assert.Empty(await SearchAsync("wscapoverflow"));
            Assert.Equal(256, (await SearchAsync("wscap")).Length);

            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = "untitled:WorkspaceCaps", version = 1, text = "class WsCapOpen {}" } });
            var matches = await SearchAsync("wscap");
            Assert.Equal(256, matches.Length);
            Assert.Contains(matches, symbol => symbol.GetProperty("name").GetString() == "WsCapOpen");
            Assert.DoesNotContain(matches, symbol => symbol.GetProperty("name").GetString() == "WsCapIndexed");
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
