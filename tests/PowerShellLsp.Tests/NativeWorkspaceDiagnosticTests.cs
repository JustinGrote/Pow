using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData(true, true, null, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, true)]
    public async Task WorkspaceDiagnosticsNegotiateForPullClientsUnlessOptedOut(
        bool document, bool workspace, bool? optIn, bool enabled)
    {
        await using var server = new NativeServer(pwshPath: "no-such-powershell-executable");
        await InitializeWorkspaceDiagnosticsAsync(server, [], document, workspace, optIn, enabled);
        const string uri = "file:///never-indexed.ps1";
        if (document)
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text = "function Broken {", languageId = "powershell" } });

        var response = await server.ExchangeAsync("workspace/diagnostic", new { previousResultIds = Array.Empty<object>() });
        if (enabled)
            Assert.Empty(response.GetProperty("result").GetProperty("items").EnumerateArray());
        else
            Assert.Equal(-32601, response.GetProperty("error").GetProperty("code").GetInt32());
        await server.ShutdownAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceDiagnosticsReportOpenOverlaysAndClosedFilesAndClearObsoleteItems(bool markupMessageSupport)
    {
        var workspace = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"workspace-diagnostics-{Guid.NewGuid():N}"));
        try
        {
            var root = workspace.CreateSubdirectory("root");
            var removedRoot = workspace.CreateSubdirectory("removed");
            string path = Path.Combine(root.FullName, "closed # error.ps1");
            string uri = new Uri(path).AbsoluteUri;
            string openPath = Path.Combine(root.FullName, "overlay.psm1");
            string openUri = new Uri(openPath).AbsoluteUri;
            string deferredPath = Path.Combine(removedRoot.FullName, "deferred.ps1");
            string deferredUri = new Uri(deferredPath).AbsoluteUri;
            string marker = Path.Combine(workspace.FullName, "executed.txt");
            string module = Path.Combine(workspace.FullName, "side-effect.psm1");
            string sideEffect = $"[IO.File]::WriteAllText('{marker.Replace("'", "''")}', 'executed')";
            await File.WriteAllTextAsync(module, sideEffect);
            await File.WriteAllTextAsync(deferredPath, "using module '../side-effect.psm1'\n");
            string broken = $"{sideEffect}\nfunction Broken {{\n";
            await File.WriteAllTextAsync(path, broken);
            await File.WriteAllTextAsync(openPath, "function Unsaved {\n");

            await using var server = new NativeServer();
            await InitializeWorkspaceDiagnosticsAsync(server, [root, removedRoot], markupMessageSupport: markupMessageSupport);
            await server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri = openUri, version = 7, text = "function Unsaved {}\n", languageId = "powershell" } });

            var reports = await Pull();
            Assert.Equal(new[] { openUri, uri, deferredUri }, reports.Select(item => item.GetProperty("uri").GetString()));
            string openId = AssertReport(reports[0], "full", 7);
            string closedId = AssertReport(reports[1], "full", null, "MissingEndCurlyBrace");
            Assert.Equal(JsonValueKind.String, reports[1].GetProperty("items")[0].GetProperty("message").ValueKind);
            string deferredId = AssertReport(reports[2], "full", null, "PowerShellLspStaticParseDeferred");
            var deferred = reports[2].GetProperty("items")[0];
            Assert.Equal(3, deferred.GetProperty("severity").GetInt32());
            AssertDeferredDiagnosticMessage(deferred, markupMessageSupport);
            Assert.False(File.Exists(marker));
            Assert.Equal(openId, (await server.RequestAsync("textDocument/diagnostic",
                new { textDocument = new { uri = openUri } })).GetProperty("resultId").GetString());

            var previous = new[] { (openUri, openId), (uri, closedId), (deferredUri, deferredId) };
            reports = await Pull(previous);
            Assert.Equal(openId, AssertReport(reports[0], "unchanged", 7));
            Assert.Equal(closedId, AssertReport(reports[1], "unchanged", null));
            Assert.Equal(deferredId, AssertReport(reports[2], "unchanged", null));

            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri = openUri, version = 8 },
                contentChanges = new[] { new { text = "function Changed {\n" } },
            });
            var lastWrite = File.GetLastWriteTimeUtc(path);
            await File.WriteAllTextAsync(path, broken.Replace("{\n", "{\u007d", StringComparison.Ordinal));
            File.SetLastWriteTimeUtc(path, lastWrite);
            await server.SendAsync("workspace/didChangeWatchedFiles", null, new { changes = new[] { new { uri, type = 2 } } });
            reports = await Pull(previous);
            openId = AssertReport(reports[0], "full", 8, "MissingEndCurlyBrace");
            string fixedId = AssertReport(reports[1], "full", null);
            Assert.NotEqual(closedId, fixedId);
            Assert.Equal(deferredId, AssertReport(reports[2], "unchanged", null));

            File.Delete(path);
            await server.SendAsync("textDocument/didClose", null, new { textDocument = new { uri = openUri } });
            await server.SendAsync("workspace/didChangeWorkspaceFolders", null, new
            {
                @event = new { added = Array.Empty<object>(), removed = new[] { new { uri = new Uri(removedRoot.FullName).AbsoluteUri } } },
            });
            reports = await Pull((openUri, openId), (uri, fixedId), (deferredUri, deferredId), (new Uri(module).AbsoluteUri, "unrelated"));
            Assert.Equal(3, reports.Length);
            AssertReport(reports[0], "full", null, "MissingEndCurlyBrace");
            foreach (string cleared in new[] { uri, deferredUri })
            {
                var report = Assert.Single(reports, report => report.GetProperty("uri").GetString() == cleared);
                Assert.Equal("full", report.GetProperty("kind").GetString());
                Assert.Equal(JsonValueKind.Null, report.GetProperty("version").ValueKind);
                Assert.Empty(report.GetProperty("items").EnumerateArray());
                Assert.False(report.TryGetProperty("resultId", out _));
            }
            Assert.False(File.Exists(marker));
            await server.ShutdownAsync();

            async Task<JsonElement[]> Pull(params (string Uri, string Id)[] ids) =>
                (await server.RequestAsync("workspace/diagnostic", new
                {
                    previousResultIds = ids.Select(id => new { uri = id.Uri, value = id.Id }),
                })).GetProperty("items").EnumerateArray().ToArray();
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static string AssertReport(JsonElement report, string kind, int? version, string? code = null)
    {
        Assert.Equal(kind, report.GetProperty("kind").GetString());
        var reportedVersion = report.GetProperty("version");
        if (version is { } number)
            Assert.Equal(number, reportedVersion.GetInt32());
        else
            Assert.Equal(JsonValueKind.Null, reportedVersion.ValueKind);
        if (kind == "unchanged")
            Assert.False(report.TryGetProperty("items", out _));
        else if (code is not null)
            Assert.Equal(code, Assert.Single(report.GetProperty("items").EnumerateArray()).GetProperty("code").GetString());
        else
            Assert.Empty(report.GetProperty("items").EnumerateArray());
        return Assert.IsType<string>(report.GetProperty("resultId").GetString());
    }

    private static async Task InitializeWorkspaceDiagnosticsAsync(NativeServer server, DirectoryInfo[] roots,
        bool document = true, bool workspace = true, bool? optIn = true, bool enabled = true, bool markupMessageSupport = false)
    {
        object? initializationOptions = optIn is null ? null : new { workspaceDiagnostics = optIn };
        var initialized = await server.RequestAsync("initialize", new
        {
            capabilities = new
            {
                textDocument = new { diagnostic = document ? new { markupMessageSupport } : null },
                workspace = new { diagnostics = workspace ? new { } : null },
            },
            workspaceFolders = roots.Select(root => new { uri = new Uri(root.FullName).AbsoluteUri, name = root.Name }),
            initializationOptions,
        });
        var capabilities = initialized.GetProperty("capabilities");
        Assert.Equal(document, capabilities.TryGetProperty("diagnosticProvider", out var provider));
        if (document)
        {
            Assert.Equal(enabled, provider.GetProperty("workspaceDiagnostics").GetBoolean());
            Assert.False(provider.GetProperty("interFileDependencies").GetBoolean());
            Assert.False(provider.TryGetProperty("workDoneProgress", out _));
        }
        await server.SendAsync("initialized", null, new { });
    }
}
