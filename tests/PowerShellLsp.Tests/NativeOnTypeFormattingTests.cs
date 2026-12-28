using System.Text.Json;

public sealed partial class NativeServerTests
{
    private const string OnTypeFormattingMethod = "textDocument/onTypeFormatting";
    private const string OnTypeFormattingScript = "function Wrap {\n  if ($true) {\nWrite-Output 'preserve surrounding lines 😀'\n      }\n}\n";

    [Fact]
    public async Task OnTypeFormattingIsNotAdvertisedOrRunWithoutClientCapability()
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        await InitializeOnTypeFormattingAsync(server, supported: false);
        await OpenOnTypeFormattingScriptAsync(server);

        Assert.Empty((await server.RequestAsync(OnTypeFormattingMethod, OnTypeFormattingRequest())).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("utf-16")]
    [InlineData("utf-8")]
    [InlineData("utf-32")]
    public async Task OnTypeFormattingOnlyEditsIndentationOnTheClosingBraceLine(string encoding)
    {
        await using var server = new NativeServer();
        await InitializeOnTypeFormattingAsync(server, encoding: encoding);
        await OpenOnTypeFormattingScriptAsync(server);

        var result = await server.RequestAsync(OnTypeFormattingMethod, OnTypeFormattingRequest());
        var edit = Assert.Single(result.EnumerateArray());
        Assert.Equal(JsonSerializer.Serialize(Range(3, 0, 3, 6)), edit.GetProperty("range").GetRawText());
        Assert.Equal("  ", edit.GetProperty("newText").GetString());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task OnTypeFormattingSkipsMismatchedTriggersAndLargeBuffersWithoutStartingWorker()
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        await InitializeOnTypeFormattingAsync(server);
        const string inline = "if ($true) {}";
        await OpenOnTypeFormattingScriptAsync(server, inline + "\n" + OnTypeFormattingScript);

        foreach (var request in new[]
        {
            OnTypeFormattingRequest(line: 0, character: inline.Length),
            OnTypeFormattingRequest(line: 4, character: 6),
            OnTypeFormattingRequest(line: 4, character: 8),
            OnTypeFormattingRequest(line: 4, ch: ";"),
        })
            Assert.Empty((await server.RequestAsync(OnTypeFormattingMethod, request)).EnumerateArray());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { range = Range(4, 6, 4, 7), text = " " } },
        });
        Assert.Empty((await server.RequestAsync(OnTypeFormattingMethod, OnTypeFormattingRequest(line: 4))).EnumerateArray());

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 3 },
            contentChanges = new[] { new { text = OnTypeFormattingScript + "#" + new string('a', 64 * 1024) } },
        });
        Assert.Empty((await server.RequestAsync(OnTypeFormattingMethod, OnTypeFormattingRequest())).EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task OnTypeFormattingRejectsInvalidProtocolPositionsAndTabSizes()
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        await InitializeOnTypeFormattingAsync(server);
        await OpenOnTypeFormattingScriptAsync(server);

        foreach (var request in new[]
        {
            OnTypeFormattingRequest(line: 20),
            OnTypeFormattingRequest(character: -1),
            OnTypeFormattingRequest(tabSize: 0),
            OnTypeFormattingRequest(tabSize: 17),
        })
        {
            var response = await server.ExchangeAsync(OnTypeFormattingMethod, request);
            Assert.Equal(-32602, response.GetProperty("error").GetProperty("code").GetInt32());
        }
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("if ($true) {\n@'\n      }\n'@\n}\n", 2)]
    [InlineData("if ($true) {\n<#\n      }\n#>\n}\n", 2)]
    [InlineData("function Wrap {\n  if ($true) {\nWrite-Output 'keep'; `\n      }\n}\n", 3)]
    [InlineData("function Wrap {\n  if ($true) {\n      }\n", 2)]
    [InlineData("using module './missing.psm1'\nfunction Wrap {\n  if ($true) {\n      }\n}\n", 3)]
    public async Task OnTypeFormattingSkipsProtectedLinesAndInvalidOrDeferredScripts(string text, int line)
    {
        await using var server = new NativeServer();
        await InitializeOnTypeFormattingAsync(server);
        await OpenOnTypeFormattingScriptAsync(server, text);

        var result = await server.RequestAsync(OnTypeFormattingMethod, OnTypeFormattingRequest(line));
        Assert.Empty(result.EnumerateArray());
        await server.ShutdownAsync();
    }

    private static async Task InitializeOnTypeFormattingAsync(NativeServer server, bool supported = true, string encoding = "utf-16")
    {
        object textDocument = supported ? new { diagnostic = new { }, onTypeFormatting = new { } } : new { diagnostic = new { } };
        var initialized = await server.RequestAsync("initialize", new
        {
            capabilities = new { general = new { positionEncodings = new[] { encoding } }, textDocument },
        });
        var capabilities = initialized.GetProperty("capabilities");
        Assert.Equal(encoding, capabilities.GetProperty("positionEncoding").GetString());
        Assert.Equal(supported, capabilities.TryGetProperty("documentOnTypeFormattingProvider", out var provider));
        if (supported)
        {
            var trigger = Assert.Single(provider.EnumerateObject());
            Assert.Equal("firstTriggerCharacter", trigger.Name);
            Assert.Equal("}", trigger.Value.GetString());
        }
        await server.SendAsync("initialized", null, new { });
    }

    private static Task OpenOnTypeFormattingScriptAsync(NativeServer server, string text = OnTypeFormattingScript) =>
        server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, version = 1, languageId = "powershell", text } });

    private static object OnTypeFormattingRequest(int line = 3, int character = 7, string ch = "}", int tabSize = 2) =>
        new { textDocument = new { uri = Uri }, position = new { line, character }, ch, options = new { tabSize, insertSpaces = true } };
}
