using System.Text.Json;
using Xunit;

public sealed partial class NativeServerTests
{
    // Common constructs on which the tree-sitter pass should agree with the PowerShell parser.
    private const string HighlightSample = """
        # comment
        using namespace System.IO
        class Foo : Bar { hidden [int] $X; static [void] M([string]$a) { $this.X = 1.5kb } }
        enum E { A = 1 }
        function Get-Thing { param([string[]]$Name = 'x') "a $Name $(Get-Date) b" }
        :outer foreach ($i in 1..10) { if ($i -eq -2) { break outer } else { $i++ } }
        switch -Wildcard ($x) { 'a' { 1 } default { 2 } }
        try { throw "😀" } catch [System.Exception] { return } finally { exit 1 }
        do { $i -= 1 } until (-not $i)
        Get-ChildItem -Path . -Recurse:$true @splat | Where-Object { $_.Name -match "a" }
        [math]::Abs($env:N) + @"
        here
        "@
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TreeSitterOnlyHighlightingAgreesWithTheParser(bool refreshSupport)
    {
        var textDocument = new { uri = Uri };
        var expected = await ParserTokensAsync(HighlightSample);
        await using var server = new NativeServer(pwshPath: "pow-test-missing-pwsh");
        await server.InitializeAsync(semanticTokensRefresh: refreshSupport,
            initializationOptions: new { semanticHighlightingParser = false });
        await OpenAsync(server, HighlightSample);

        // There is no PowerShell to start, so only tree-sitter can answer. A refresh request would fail the next response.
        Assert.Equal(expected, TokenData(await server.RequestAsync("textDocument/semanticTokens/full", new { textDocument })));
        Assert.Equal(expected, TokenData(await server.RequestAsync("textDocument/semanticTokens/full", new { textDocument })));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task SemanticTokensRefreshWithParserResultAfterTreeSitterPass()
    {
        // The grammar does not know the null-coalescing operator, so the two passes differ.
        const string text = "$a ?? $b\nWrite-Output 'x'";
        var textDocument = new { uri = Uri };
        var expected = await ParserTokensAsync(text);
        await using var server = new NativeServer();
        await server.InitializeAsync(semanticTokensRefresh: true);
        await OpenAsync(server, text);

        var fast = await server.RequestAsync("textDocument/semanticTokens/full", new { textDocument });
        Assert.NotEmpty(TokenData(fast));
        Assert.NotEqual(expected, TokenData(fast));
        var refresh = await server.ReadAsync();
        Assert.Equal("workspace/semanticTokens/refresh", refresh.GetProperty("method").GetString());
        await server.RespondAsync(refresh.GetProperty("id"));

        var delta = await server.RequestAsync("textDocument/semanticTokens/full/delta",
            new { textDocument, previousResultId = fast.GetProperty("resultId").GetString() });
        var rebuilt = TokenData(fast).ToList();
        foreach (var edit in delta.GetProperty("edits").EnumerateArray())
        {
            rebuilt.RemoveRange(edit.GetProperty("start").GetInt32(), edit.GetProperty("deleteCount").GetInt32());
            rebuilt.InsertRange(edit.GetProperty("start").GetInt32(), TokenData(edit));
        }
        Assert.Equal(expected, rebuilt);
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task ParserPassFollowsConfigurationChanges()
    {
        const string text = "$a ?? $b";
        var textDocument = new { uri = Uri };
        await using var server = new NativeServer();
        await server.InitializeAsync(semanticTokensRefresh: true);
        await OpenAsync(server, text);
        async Task<int[]> TokensAsync() =>
            TokenData(await server.RequestAsync("textDocument/semanticTokens/full", new { textDocument }));
        async Task ExpectRefreshAsync()
        {
            var refresh = await server.ReadAsync();
            Assert.Equal("workspace/semanticTokens/refresh", refresh.GetProperty("method").GetString());
            await server.RespondAsync(refresh.GetProperty("id"));
        }
        async Task ConfigureAsync(bool enabled)
        {
            await server.SendAsync("workspace/didChangeConfiguration", null,
                new { settings = new { semanticHighlightingParser = enabled } });
            await ExpectRefreshAsync();
        }

        var fast = await TokensAsync();
        await ExpectRefreshAsync();
        var parsed = await TokensAsync();
        Assert.NotEqual(fast, parsed);

        await ConfigureAsync(false);
        Assert.Equal(fast, await TokensAsync());
        await ConfigureAsync(true);
        Assert.Equal(parsed, await TokensAsync());
        await server.ShutdownAsync();
    }

    private static async Task OpenAsync(NativeServer server, string text) =>
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, languageId = "powershell", version = 1, text } });

    private static async Task<int[]> ParserTokensAsync(string text)
    {
        await using var server = new NativeServer();
        await server.InitializeAsync();
        await OpenAsync(server, text);
        var tokens = TokenData(await server.RequestAsync("textDocument/semanticTokens/full", new { textDocument = new { uri = Uri } }));
        await server.ShutdownAsync();
        return tokens;
    }
}
