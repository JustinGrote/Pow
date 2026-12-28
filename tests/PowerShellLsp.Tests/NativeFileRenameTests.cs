using System.Text;
using System.Text.Json;

public sealed partial class NativeServerTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task FileRenameNegotiatesStaticFileOperations(bool willRename, bool documentChanges)
    {
        await using var server = new NativeServer();
        await InitializeFileRenameAsync(server, null, willRename, documentChanges);
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task FileRenameEditsOnlyExactOpenCallerPathsAtTheirCurrentVersions()
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"file rename {Guid.NewGuid():N}"));
        try
        {
            string callerPath = Path.Combine(root.CreateSubdirectory("callers").FullName, "consumer #1.psm1");
            string oldPath = Path.Combine(root.CreateSubdirectory("lib files").FullName, "old script.ps1");
            string newPath = Path.Combine(root.CreateSubdirectory("moved files").FullName, "new script.PS1");
            const string dot = ". \"$PSScriptRoot/../lib files/old script.ps1\"";
            const string call = "Write-Output '🦚'; & \"${pSscRiPtRoOt}\\..\\lib files\\old script.ps1\"";
            const string dynamic = "& \"$PSScriptRoot/../lib files/$scriptName.ps1\"";
            const string escaped = ". \"$PSScriptRoot/../lib files/old` script.ps1\"";
            const string self = ". \"$PSScriptRoot/old script.ps1\"";
            string text = string.Join("\r\n", dot, call, dynamic, escaped);
            await File.WriteAllTextAsync(callerPath, text);
            await File.WriteAllTextAsync(oldPath, self);
            await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(callerPath)!, "closed.ps1"), dot);

            var file = new { oldUri = EditorFileUri(oldPath), newUri = EditorFileUri(newPath) };
            string callerUri = EditorFileUri(callerPath);
            await using var server = new NativeServer();
            await InitializeFileRenameAsync(server, [EditorFileUri(root.FullName)]);
            await OpenAsync(callerUri, 5, text);
            await OpenAsync(file.oldUri, 9, self);
            await OpenAsync("untitled:Untitled-1", 1, dot);

            var response = await RenameAsync();
            var change = Assert.Single(response.GetProperty("documentChanges").EnumerateArray());
            Assert.Equal(callerUri, change.GetProperty("textDocument").GetProperty("uri").GetString());
            Assert.Equal(5, change.GetProperty("textDocument").GetProperty("version").GetInt32());
            var edits = change.GetProperty("edits").EnumerateArray().ToArray();
            Assert.Equal(2, edits.Length);
            AssertEdit(edits[0], "../moved files/new script.PS1", 0, dot, "../lib");
            AssertEdit(edits[1], "..\\moved files\\new script.PS1", 1, call, "..\\lib");

            await server.SendAsync("textDocument/didChange", null, new
            {
                textDocument = new { uri = callerUri, version = 6 },
                contentChanges = new[] { new { text = "# unsaved change\r\n" + dot } },
            });
            change = Assert.Single((await RenameAsync()).GetProperty("documentChanges").EnumerateArray());
            Assert.Equal(6, change.GetProperty("textDocument").GetProperty("version").GetInt32());
            AssertEdit(Assert.Single(change.GetProperty("edits").EnumerateArray()), "../moved files/new script.PS1", 1, dot, "../lib");
            Assert.Equal(text, await File.ReadAllTextAsync(callerPath));

            await server.SendAsync("textDocument/didClose", null, new { textDocument = new { uri = callerUri } });
            Assert.Equal(JsonValueKind.Null, (await RenameAsync()).ValueKind);
            await server.ShutdownAsync();

            Task OpenAsync(string uri, int version, string text) => server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version, text, languageId = "powershell" } });
            Task<JsonElement> RenameAsync() => server.RequestAsync("workspace/willRenameFiles", new { files = new[] { file } });
        }
        finally
        {
            root.Delete(recursive: true);
        }

        static void AssertEdit(JsonElement edit, string expected, int line, string text, string suffix)
        {
            int start = Encoding.UTF8.GetByteCount(text.AsSpan(0, text.IndexOf(suffix, StringComparison.Ordinal)));
            int end = Encoding.UTF8.GetByteCount(text.AsSpan(0, text.Length - 1));
            Assert.Equal(expected, edit.GetProperty("newText").GetString());
            Assert.Equal(JsonSerializer.Serialize(Range(line, start, line, end)), edit.GetProperty("range").GetRawText());
        }
    }

    [Fact]
    public async Task FileRenameDeclinesUnsupportedPathsBatchesAndSymlinks()
    {
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"file rename {Guid.NewGuid():N}"));
        try
        {
            var workspace = root.CreateSubdirectory("workspace");
            var outside = root.CreateSubdirectory("outside");
            string oldPath = Path.Combine(workspace.FullName, "old.ps1");
            string newPath = Path.Combine(workspace.FullName, "new.ps1");
            string callerPath = Path.Combine(workspace.FullName, "caller.ps1");
            string directoryPath = workspace.CreateSubdirectory("directory.ps1").FullName;
            const string text = ". \"$PSScriptRoot/old.ps1\"";
            await File.WriteAllTextAsync(oldPath, "");
            await File.WriteAllTextAsync(callerPath, text);
            string oldUri = new Uri(oldPath).AbsoluteUri;
            string newUri = new Uri(newPath).AbsoluteUri;
            string callerUri = new Uri(callerPath).AbsoluteUri;

            await using var server = new NativeServer();
            await InitializeFileRenameAsync(server, [new Uri(workspace.FullName).AbsoluteUri, new Uri(outside.FullName).AbsoluteUri]);
            await OpenAsync(callerUri);
            foreach (var (source, target) in new[]
            {
                (oldUri, oldUri),
                (oldUri, new Uri(Path.Combine(outside.FullName, "new.ps1")).AbsoluteUri),
                (oldUri, new Uri(Path.Combine(workspace.FullName, "new$script.ps1")).AbsoluteUri),
                (oldUri, new Uri(Path.Combine(workspace.FullName, "new.psm1")).AbsoluteUri),
                (oldUri, new Uri(Path.Combine(workspace.FullName, "missing", "new.ps1")).AbsoluteUri),
                (oldUri, newUri + "#unexpected"),
                (newUri, oldUri),
                (oldUri, callerUri),
                (new Uri(directoryPath).AbsoluteUri, newUri),
                ("untitled:old.ps1", newUri),
            })
                await DeclinesAsync((source, target));
            await DeclinesAsync((oldUri, newUri), (callerUri, newUri));

            if (!OperatingSystem.IsWindows())
            {
                string pathThroughLink = Path.Combine(workspace.FullName, "via-link");
                Directory.CreateSymbolicLink(pathThroughLink, outside.FullName);
                await DeclinesAsync((oldUri, new Uri(Path.Combine(pathThroughLink, "new.ps1")).AbsoluteUri));

                File.CreateSymbolicLink(newPath, Path.Combine(outside.FullName, "missing.ps1"));
                await DeclinesAsync((oldUri, newUri));
                File.Delete(newPath);

                await server.SendAsync("textDocument/didClose", null, new { textDocument = new { uri = callerUri } });
                string callerLink = Path.Combine(workspace.FullName, "caller-link.ps1");
                File.CreateSymbolicLink(callerLink, callerPath);
                await OpenAsync(new Uri(callerLink).AbsoluteUri);
                await DeclinesAsync((oldUri, newUri));

                await OpenAsync(callerUri);
                File.Delete(oldPath);
                File.CreateSymbolicLink(oldPath, callerPath);
                await DeclinesAsync((oldUri, newUri));
            }
            await server.ShutdownAsync();

            Task OpenAsync(string uri) => server.SendAsync("textDocument/didOpen", null,
                new { textDocument = new { uri, version = 1, text, languageId = "powershell" } });
            async Task DeclinesAsync(params (string OldUri, string NewUri)[] files) =>
                Assert.Equal(JsonValueKind.Null, (await server.RequestAsync("workspace/willRenameFiles",
                    new { files = files.Select(file => new { oldUri = file.OldUri, newUri = file.NewUri }) })).ValueKind);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static string EditorFileUri(string path)
    {
        string uri = new Uri(path).AbsoluteUri;
        return OperatingSystem.IsWindows() && uri.StartsWith("file:///", StringComparison.Ordinal) && uri[9] == ':'
            ? string.Concat(uri.AsSpan(0, 9), "%3A", uri.AsSpan(10)) : uri;
    }

    private static async Task InitializeFileRenameAsync(NativeServer server, string[]? roots,
        bool willRename = true, bool documentChanges = true)
    {
        var initialized = await server.RequestAsync("initialize", new
        {
            capabilities = new
            {
                general = new { positionEncodings = new[] { "utf-8" } },
                textDocument = new { diagnostic = new { } },
                workspace = new { workspaceEdit = new { documentChanges }, fileOperations = new { willRename } },
            },
            workspaceFolders = roots?.Select(uri => new { uri, name = "test" }),
        });
        var workspace = initialized.GetProperty("capabilities").GetProperty("workspace");
        Assert.Equal(willRename && documentChanges, workspace.TryGetProperty("fileOperations", out var operations));
        if (willRename && documentChanges)
        {
            Assert.Equal("willRename", Assert.Single(operations.EnumerateObject()).Name);
            var filter = Assert.Single(operations.GetProperty("willRename").GetProperty("filters").EnumerateArray());
            Assert.Equal("file", filter.GetProperty("scheme").GetString());
            var pattern = filter.GetProperty("pattern");
            Assert.Equal("**/*.ps1", pattern.GetProperty("glob").GetString());
            Assert.Equal("file", pattern.GetProperty("matches").GetString());
            Assert.True(pattern.GetProperty("options").GetProperty("ignoreCase").GetBoolean());
        }
        await server.SendAsync("initialized", null, new { });
    }
}
