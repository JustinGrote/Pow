using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClientWorkDoneProgressUsesOriginalTokensAndEndsBeforeResults(bool windowProgress)
    {
        await using var server = new NativeServer();
        await InitializeProgressAsync(server, windowProgress);
        const string uri = "file:///progress.ps1";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri, version = 1, text = "function Get-ProgressFixture {}", languageId = "powershell" } });

        await server.SendAsync("workspace/symbol", 100, new { query = "ProgressFixture", workDoneToken = -12 });
        await AssertWorkDoneProgressAsync(server, -12, "begin");
        await AssertWorkDoneProgressAsync(server, -12, "end");
        Assert.Equal("Get-ProgressFixture", Assert.Single((await ReadResponseAsync(server, 100))
            .GetProperty("result").EnumerateArray()).GetProperty("name").GetString());

        const string documentToken = "diagnostic \"token\"";
        await server.SendAsync("textDocument/diagnostic", 101, new { textDocument = new { uri }, workDoneToken = documentToken });
        await AssertWorkDoneProgressAsync(server, documentToken, "begin");
        await AssertWorkDoneProgressAsync(server, documentToken, "end");
        Assert.Equal("full", (await ReadResponseAsync(server, 101)).GetProperty("result").GetProperty("kind").GetString());

        await server.SendAsync("workspace/diagnostic", 102, new { previousResultIds = Array.Empty<object>(), workDoneToken = 0 });
        await AssertWorkDoneProgressAsync(server, 0, "begin");
        await AssertWorkDoneProgressAsync(server, 0, "end");
        Assert.Empty((await ReadResponseAsync(server, 102)).GetProperty("result").GetProperty("items").EnumerateArray());
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task ClientWorkDoneProgressRejectsInvalidTokensAndEndsOnFailure()
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        await InitializeProgressAsync(server, windowProgress: true);

        Assert.Empty((await server.RequestAsync("workspace/symbol", new { query = "" })).EnumerateArray());
        foreach (object? token in new object?[] { null, false, 1.5, (long)int.MaxValue + 1, new { invalid = true } })
        {
            await server.SendAsync("workspace/symbol", 99, new { query = "", workDoneToken = token });
            Assert.Equal(-32602, (await ReadResponseAsync(server, 99)).GetProperty("error").GetProperty("code").GetInt32());
        }

        const string uri = "file:///failed-progress.ps1";
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri, version = 1, text = "", languageId = "powershell" } });
        await server.SendAsync("textDocument/diagnostic", 100, new { textDocument = new { uri }, workDoneToken = "failed" });
        await AssertWorkDoneProgressAsync(server, "failed", "begin");
        await AssertWorkDoneProgressAsync(server, "failed", "end");
        Assert.True((await ReadResponseAsync(server, 100)).TryGetProperty("error", out _));
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task ClientWorkDoneProgressEndsOnCancellationAndObsoleteWorkspace()
    {
        if (!OperatingSystem.IsLinux())
            return; // Hold a static worker reply using a shell script.

        var directory = Directory.CreateTempSubdirectory("powershell-lsp-progress-worker-");
        try
        {
            string worker = Path.Combine(directory.FullName, "worker");
            await File.WriteAllTextAsync(worker, "#!/bin/sh\nwhile IFS= read -r line; do :; done\n");
            File.SetUnixFileMode(worker, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await using var server = new NativeServer(pwshPath: worker);
            await InitializeProgressAsync(server, windowProgress: true, directory);
            string uri = new Uri(Path.Combine(directory.FullName, "cancel.ps1")).AbsoluteUri;
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text = "", languageId = "powershell" } });

            await server.SendAsync("workspace/symbol", 100, new { query = "", workDoneToken = "cancel" });
            await AssertWorkDoneProgressAsync(server, "cancel", "begin");
            await server.SendAsync("$/cancelRequest", null, new { id = 100 });
            await AssertWorkDoneProgressAsync(server, "cancel", "end");
            Assert.Equal(-32800, (await ReadResponseAsync(server, 100)).GetProperty("error").GetProperty("code").GetInt32());

            await server.SendAsync("workspace/diagnostic", 101, new { previousResultIds = Array.Empty<object>(), workDoneToken = 21 });
            await AssertWorkDoneProgressAsync(server, 21, "begin");
            await server.SendAsync("workspace/didChangeWatchedFiles", null, new { changes = new[] { new { uri, type = 2 } } });
            await AssertWorkDoneProgressAsync(server, 21, "end");
            var error = (await ReadResponseAsync(server, 101)).GetProperty("error");
            Assert.Equal(-32802, error.GetProperty("code").GetInt32());
            Assert.True(error.GetProperty("data").GetProperty("retriggerRequest").GetBoolean());
            await server.ShutdownAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task InitializeProgressAsync(NativeServer server, bool windowProgress, DirectoryInfo? root = null)
    {
        var result = await server.RequestAsync("initialize", new
        {
            capabilities = new
            {
                textDocument = new { diagnostic = new { } },
                workspace = new { diagnostics = new { } },
                window = windowProgress ? new { workDoneProgress = true } : null,
            },
            rootUri = root is null ? null : new Uri(root.FullName).AbsoluteUri,
            initializationOptions = new { workspaceDiagnostics = true },
        });
        var capabilities = result.GetProperty("capabilities");
        var workspaceSymbols = capabilities.GetProperty("workspaceSymbolProvider");
        Assert.True(windowProgress ? workspaceSymbols.GetProperty("workDoneProgress").GetBoolean() : workspaceSymbols.GetBoolean());
        var diagnostics = capabilities.GetProperty("diagnosticProvider");
        Assert.True(diagnostics.GetProperty("workspaceDiagnostics").GetBoolean());
        Assert.Equal(windowProgress, diagnostics.TryGetProperty("workDoneProgress", out var enabled));
        if (windowProgress)
            Assert.True(enabled.GetBoolean());
        await server.SendAsync("initialized", null, new { });
    }

    private static async Task AssertWorkDoneProgressAsync(NativeServer server, object token, string kind)
    {
        var message = await server.ReadAsync();
        Assert.Equal("$/progress", message.GetProperty("method").GetString());
        Assert.False(message.TryGetProperty("id", out _));
        var parameters = message.GetProperty("params");
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(token), parameters.GetProperty("token")));
        var value = parameters.GetProperty("value");
        Assert.Equal(kind, value.GetProperty("kind").GetString());
        Assert.Equal(kind == "begin", value.TryGetProperty("title", out var title));
        if (kind == "begin")
            Assert.False(string.IsNullOrWhiteSpace(title.GetString()));
        Assert.Equal(kind == "begin" ? 2 : 1, value.GetPropertyCount());
    }

    private static async Task<JsonElement> ReadResponseAsync(NativeServer server, int id)
    {
        var response = await server.ReadAsync();
        Assert.Equal(id, response.GetProperty("id").GetInt32());
        return response;
    }
}
