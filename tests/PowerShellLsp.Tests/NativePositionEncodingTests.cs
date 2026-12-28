using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unsupported,UTF-8")]
    [InlineData("utf-16,utf-8,utf-32")]
    public async Task PositionEncodingDefaultsToUtf16OrHonorsItsPriority(string? preferences)
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        await InitializePositionEncodingAsync(server, preferences?.Split(',', StringSplitOptions.RemoveEmptyEntries), "utf-16");
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData("utf-8", "utf-32", 7, 11, 10)]
    [InlineData("utf-32", "utf-8", 3, 5, 6)]
    public async Task PositionEncodingAppliesToEditsTokensAndDiskLocations(string encoding, string later,
        int originalContentEnd, int stringWidth, int diskFunctionStart)
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"position-encoding-{Guid.NewGuid():N}"));
        try
        {
            string uri = new Uri(Path.Combine(directory.FullName, "source.ps1")).AbsoluteUri;
            string target = Path.Combine(directory.FullName, "target.ps1");
            string targetUri = new Uri(target).AbsoluteUri;
            const string declaration = "function Invoke-New {}";
            await File.WriteAllTextAsync(target, $"'é😀'; {declaration}\r\n");
            await using var server = new NativeServer();
            await InitializePositionEncodingAsync(server, ["unsupported", encoding, later, "utf-16"], encoding,
                new Uri(directory.FullName).AbsoluteUri);
            var textDocument = new { uri };
            const string text = ". \"$PSScriptRoot/target.ps1\"\r\n'é😀'; Invoke-Old\r\n";
            await server.SendAsync("textDocument/didOpen", null, new { textDocument = new { uri, version = 1, text } });
            int callStart = stringWidth + 2;
            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri, version = 2 },
                contentChanges = new[]
                {
                    new { range = Range(1, 1, 1, originalContentEnd), text = "€é😀" },
                    new { range = Range(1, callStart, 1, callStart + "Invoke-Old".Length), text = "Invoke-New" },
                },
            });

            var full = await server.RequestAsync("textDocument/semanticTokens/full", new { textDocument });
            var tokens = DecodeTokenPositions(full);
            Assert.Contains((1, 0, stringWidth), tokens);
            Assert.Contains((1, callStart, "Invoke-New".Length), tokens);
            var clipped = await server.RequestAsync("textDocument/semanticTokens/range",
                new { textDocument, range = Range(1, 1, 1, stringWidth - 1) });
            Assert.Equal([(1, 1, stringWidth - 2)], DecodeTokenPositions(clipped));
            if (encoding == "utf-8")
            {
                var invalid = await server.ExchangeAsync("textDocument/semanticTokens/range",
                    new { textDocument, range = Range(1, 2, 1, stringWidth - 1) });
                Assert.Equal(-32602, invalid.GetProperty("error").GetProperty("code").GetInt32());
            }

            var position = new { line = 1, character = callStart + 1 };
            var definition = await server.RequestAsync("textDocument/definition", new { textDocument, position });
            CheckLocation(definition, targetUri,
                Range(0, diskFunctionStart + "function ".Length, 0, diskFunctionStart + "function Invoke-New".Length));
            var symbols = await server.RequestAsync("workspace/symbol", new { query = "Invoke-New" });
            var symbol = Assert.Single(symbols.EnumerateArray());
            CheckLocation(symbol.GetProperty("location"), targetUri,
                Range(0, diskFunctionStart, 0, diskFunctionStart + declaration.Length));
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task InitializePositionEncodingAsync(NativeServer server, string[]? preferences, string expected,
        string? rootUri = null)
    {
        var initialize = await server.RequestAsync("initialize", new
        {
            capabilities = new
            {
                general = preferences is null ? null : new { positionEncodings = preferences },
                textDocument = new { diagnostic = new { } },
            },
            rootUri,
        });
        Assert.Equal(expected, initialize.GetProperty("capabilities").GetProperty("positionEncoding").GetString());
        await server.SendAsync("initialized", null, new { });
    }

    private static void CheckLocation(JsonElement location, string uri, object expected)
    {
        Assert.Equal(uri, location.GetProperty("uri").GetString());
        Assert.Equal(JsonSerializer.Serialize(expected), location.GetProperty("range").GetRawText());
    }

    private static (int Line, int Column, int Width)[] DecodeTokenPositions(JsonElement result)
    {
        int[] data = result.GetProperty("data").EnumerateArray().Select(static item => item.GetInt32()).ToArray();
        int line = 0, column = 0;
        var tokens = new List<(int, int, int)>();
        for (int i = 0; i < data.Length; i += 5)
        {
            line += data[i];
            column = data[i] == 0 ? column + data[i + 1] : data[i + 1];
            tokens.Add((line, column, data[i + 2]));
        }
        return [.. tokens];
    }
}
