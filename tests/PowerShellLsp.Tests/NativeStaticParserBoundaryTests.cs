using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData("UsInG MoDuLe './sample.psm1'")]
    [InlineData("using assembly './sample.dll'")]
    [InlineData("configuration Sample {}")]
    public async Task StaticParserDefersResolvingConstructsAcrossAnalysisFormattingAndWorkspaceIndexing(string directive)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"parser-boundary-{Guid.NewGuid():N}"));
        try
        {
            const string clean = "function Get-BoundarySample {\r\nWrite-Output 'harmless'\r\n}\r\n";
            string path = Path.Combine(workspace.FullName, "sample.ps1");
            string uri = new Uri(path).AbsoluteUri;
            string text = $"{directive}\r\n{clean}";
            await File.WriteAllTextAsync(path, text);

            await using var server = new NativeServer();
            await server.InitializeAsync(workspaceUris: [new Uri(workspace.FullName).AbsoluteUri]);
            var search = new { query = "Get-BoundarySample" };
            Assert.Empty((await server.RequestAsync("workspace/symbol", search)).EnumerateArray());

            var document = new { textDocument = new { uri } };
            var formatting = new { document.textDocument, options = new { tabSize = 4, insertSpaces = true } };
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text, languageId = "powershell" } });
            var diagnostic = Assert.Single((await server.RequestAsync("textDocument/diagnostic", document))
                .GetProperty("items").EnumerateArray());
            Assert.Equal("PowerShellLspStaticParseDeferred", diagnostic.GetProperty("code").GetString());
            Assert.Equal(3, diagnostic.GetProperty("severity").GetInt32());
            Assert.Empty((await server.RequestAsync("textDocument/documentSymbol", document)).EnumerateArray());
            Assert.Empty((await server.RequestAsync("workspace/symbol", search)).EnumerateArray());

            var formatted = await server.ExchangeAsync("textDocument/formatting", formatting);
            Assert.Equal(-32803, formatted.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Contains("Static analysis was skipped", formatted.GetProperty("error").GetProperty("message").GetString());

            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri, version = 2 },
                contentChanges = new[] { new { text = clean } },
            });
            Assert.Empty((await server.RequestAsync("textDocument/diagnostic", document)).GetProperty("items").EnumerateArray());
            JsonElement symbol = Assert.Single((await server.RequestAsync("workspace/symbol", search)).EnumerateArray());
            Assert.Equal("Get-BoundarySample", symbol.GetProperty("name").GetString());
            var edit = Assert.Single((await server.RequestAsync("textDocument/formatting", formatting)).EnumerateArray());
            Assert.Equal("    ", edit.GetProperty("newText").GetString());
            await server.ShutdownAsync();
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }
}
