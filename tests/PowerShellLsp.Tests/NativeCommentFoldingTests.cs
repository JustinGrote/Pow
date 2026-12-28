public sealed partial class NativeServerTests
{
    [Fact]
    public async Task BlockCommentFoldingUsesCurrentCommentTokens()
    {
        string text = """
            #region Outer
            function Get-Example {
                <#
                .SYNOPSIS
                Returns an example.
                #>
                1
            }
            #endregion
            'string
            <#
            #>
            '
            @'
            <#
            here-string
            #>
            '@
            # <# line comment #>
            <# same line #>
            1; <#
            opens beside code
            #>
            <#
            closes beside code
            #> 2
            <#
            standalone
            #>
            """.ReplaceLineEndings("\r\n");
        await using var server = new NativeServer();
        await server.InitializeAsync(foldingRange: new { rangeLimit = 5, foldingRange = new { collapsedText = true } });
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, text } });

        async Task<(int Start, int End, string? Kind, string? Label)[]> GetFolds()
        {
            var result = await server.RequestAsync("textDocument/foldingRange", new { textDocument = new { uri = Uri } });
            return result.EnumerateArray().Select(fold => (
                fold.GetProperty("startLine").GetInt32(), fold.GetProperty("endLine").GetInt32(),
                fold.TryGetProperty("kind", out var kind) ? kind.GetString() : null,
                fold.TryGetProperty("collapsedText", out var label) ? label.GetString() : null)).ToArray();
        }

        (int, int, string?, string?)[] expected =
            [(0, 8, "region", "Outer"), (1, 7, null, null), (2, 5, "comment", null), (26, 28, "comment", null)];
        Assert.Equal(expected, await GetFolds());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { range = Range(28, 0, 28, 2), text = "" } },
        });
        Assert.Equal(expected[..^1], await GetFolds());
        await server.ShutdownAsync();
    }
}
