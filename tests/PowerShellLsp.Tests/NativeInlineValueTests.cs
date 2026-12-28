using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Fact]
    public async Task InlineValuesRequireTheClientCapability()
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        await InitializeInlineValuesAsync(server, supported: false);
        await OpenInlineValueScriptAsync(server, "$word");

        Assert.Empty((await RequestInlineValuesAsync(server, Range(0, 0, 0, 5), stoppedLine: 0)).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("utf-16", 7, 21)]
    [InlineData("utf-8", 10, 24)]
    public async Task InlineValuesReturnOnlySimpleDistinctVariableLookupsOnTheStoppedLine(
        string encoding, int wordStart, int fooStart)
    {
        await using var server = new NativeServer();
        await InitializeInlineValuesAsync(server, encoding: encoding);
        const string line = """
            'é😀'; $word; $Word; $foo_1; $script:scoped; $env:PATH; ${braced}; $ä; $?; Write-Output @splat "$expanded" '$literal' # $comment
            """;
        await OpenInlineValueScriptAsync(server, "$before\r\n" + line + "\r\n$after\r\n");

        var expected = JsonSerializer.SerializeToElement(new[]
        {
            new { range = Range(1, wordStart, 1, wordStart + 5), variableName = "word", caseSensitiveLookup = false },
            new { range = Range(1, fooStart, 1, fooStart + 6), variableName = "foo_1", caseSensitiveLookup = false },
        });
        foreach (var viewport in new[] { Range(0, 0, 3, 0), Range(1, wordStart, 2, 6) })
        {
            var result = await RequestInlineValuesAsync(server, viewport, stoppedLine: 1, stoppedCharacter: 16);
            Assert.True(JsonElement.DeepEquals(expected, result), result.GetRawText());
        }
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task InlineValuesClipToTheViewportAndUseTheChangedSnapshot()
    {
        await using var server = new NativeServer();
        await InitializeInlineValuesAsync(server);
        await OpenInlineValueScriptAsync(server, "$before\r\n$left; $hit; $right\r\n$after");

        var viewport = Range(1, 1, 1, 16);
        var lookup = Assert.Single((await RequestInlineValuesAsync(server, viewport, stoppedLine: 1)).EnumerateArray());
        Assert.Equal("hit", lookup.GetProperty("variableName").GetString());
        Assert.Empty((await RequestInlineValuesAsync(server, Range(0, 0, 1, 0), stoppedLine: 1)).EnumerateArray());
        Assert.Empty((await RequestInlineValuesAsync(server, Range(2, 0, 2, 6), stoppedLine: 1)).EnumerateArray());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { range = Range(1, 7, 1, 11), text = "  $new" } },
        });
        lookup = Assert.Single((await RequestInlineValuesAsync(server, viewport, stoppedLine: 1)).EnumerateArray());
        Assert.Equal("new", lookup.GetProperty("variableName").GetString());
        Assert.Equal(JsonSerializer.Serialize(Range(1, 9, 1, 13)), lookup.GetProperty("range").GetRawText());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("if ($true) {\n$candidate")]
    [InlineData("using module './missing.psm1'\n$candidate")]
    public async Task InlineValuesSkipInvalidOrDeferredParses(string text)
    {
        await using var server = new NativeServer();
        await InitializeInlineValuesAsync(server);
        await OpenInlineValueScriptAsync(server, text);

        Assert.Empty((await RequestInlineValuesAsync(server, Range(0, 0, 1, 10), stoppedLine: 1)).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task InlineValuesCapDistinctNamesInSourceOrder()
    {
        await using var server = new NativeServer();
        await InitializeInlineValuesAsync(server);
        var text = "$v0; $V0; " + string.Join("; ", Enumerable.Range(1, 33).Select(i => $"$v{i}"));
        await OpenInlineValueScriptAsync(server, text);

        var lookups = await RequestInlineValuesAsync(server, Range(0, 0, 0, text.Length), stoppedLine: 0);
        Assert.Equal(Enumerable.Range(0, 32).Select(i => $"v{i}"),
            lookups.EnumerateArray().Select(static lookup => lookup.GetProperty("variableName").GetString()));
        await server.ShutdownAsync();
    }

    private static async Task InitializeInlineValuesAsync(NativeServer server, bool supported = true, string encoding = "utf-16")
    {
        object textDocument = supported
            ? new { diagnostic = new { }, inlineValue = new { } }
            : new { diagnostic = new { }, inlineCompletion = new { } };
        var initialized = await server.RequestAsync("initialize", new
        {
            capabilities = new { general = new { positionEncodings = new[] { encoding } }, textDocument },
        });
        var capabilities = initialized.GetProperty("capabilities");
        Assert.Equal(encoding, capabilities.GetProperty("positionEncoding").GetString());
        Assert.Equal(supported, capabilities.TryGetProperty("inlineValueProvider", out var provider));
        if (supported)
            Assert.True(provider.GetBoolean());
        await server.SendAsync("initialized", null, new { });
    }

    private static Task OpenInlineValueScriptAsync(NativeServer server, string text) =>
        server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri = Uri, version = 1, text } });

    private static Task<JsonElement> RequestInlineValuesAsync(NativeServer server, object range, int stoppedLine, int stoppedCharacter = 0) =>
        server.RequestAsync("textDocument/inlineValue", new
        {
            textDocument = new { uri = Uri },
            range,
            context = new { frameId = 1, stoppedLocation = Range(stoppedLine, stoppedCharacter, stoppedLine, stoppedCharacter + 1) },
        });
}
