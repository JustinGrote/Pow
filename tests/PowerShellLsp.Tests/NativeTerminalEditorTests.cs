using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using PowerShellLsp.Worker;

public sealed partial class NativeServerTests
{
    [Fact]
    public async Task TerminalEditorMapsMessagesVersionedEditsAndEditorContext()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(lensNavigation: true, positionEncodings: ["utf-8"], editorRequests: true, applyEdit: true);
        var (pipeName, token) = await StartEditorSessionAsync(server);
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, languageId = "powershell", version = 1, text = "a😀b\nline" } });

        // UTF-16 column 3 follows the surrogate pair, which is four UTF-8 code units.
        var inserting = SendEditorAsync(pipeName, Request(token, EditorRequestKind.InsertText, uri: Uri, text: "x",
            range: EditorRange(0, 3, 0, 3), documentVersion: 1));
        var applyEdit = await ReadServerRequestAsync(server, "workspace/applyEdit");
        var change = applyEdit.GetProperty("params").GetProperty("edit").GetProperty("documentChanges")[0];
        Assert.Equal(Uri, change.GetProperty("textDocument").GetProperty("uri").GetString());
        Assert.Equal(1, change.GetProperty("textDocument").GetProperty("version").GetInt32());
        var edit = change.GetProperty("edits")[0];
        Assert.Equal("x", edit.GetProperty("newText").GetString());
        Assert.Equal(5, edit.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        await server.SendFrameAsync(new { jsonrpc = "2.0", id = applyEdit.GetProperty("id"), result = new { applied = true } });
        Assert.Equal(EditorStatus.Succeeded, (await inserting).Status);

        var showing = SendEditorAsync(pipeName, Request(token, EditorRequestKind.ShowMessage, text: "careful",
            level: EditorMessageLevel.Warning));
        var message = await ReadServerRequestAsync(server, "window/showMessage");
        Assert.False(message.TryGetProperty("id", out _));
        Assert.Equal(2, message.GetProperty("params").GetProperty("type").GetInt32());
        Assert.Equal("careful", message.GetProperty("params").GetProperty("message").GetString());
        Assert.Equal(EditorStatus.Succeeded, (await showing).Status);

        await server.SendAsync("textDocument/didChange", null, new
        {
            textDocument = new { uri = Uri, version = 2 },
            contentChanges = new[] { new { text = "a😀xb\nline" } },
        });
        // The editor pipe is a separate channel, so wait until the server has handled the change.
        await server.RequestAsync("textDocument/foldingRange", new { textDocument = new { uri = Uri } });
        Assert.Equal(EditorStatus.DocumentChanged, (await SendEditorAsync(pipeName, Request(token, EditorRequestKind.InsertText,
            uri: Uri, text: "y", range: EditorRange(0, 0, 0, 0), documentVersion: 1))).Status);
        Assert.Equal(EditorStatus.InvalidRange, (await SendEditorAsync(pipeName, Request(token, EditorRequestKind.InsertText,
            uri: Uri, text: "y", range: EditorRange(0, 6, 0, 6), documentVersion: 2))).Status);
        Assert.Equal(EditorStatus.Unauthorized, (await SendEditorAsync(pipeName,
            Request(new byte[32], EditorRequestKind.ShowMessage, text: "forged"))).Status);

        var editorPath = Path.Combine(Path.GetTempPath(), "test.ps1");
        var editorUri = new System.Uri(editorPath).AbsoluteUri;
        var reading = SendEditorAsync(pipeName, Request(token, EditorRequestKind.GetEditorContext));
        var contextRequest = await ReadServerRequestAsync(server, "powershell/editorRequest");
        Assert.Equal("getEditorContext", contextRequest.GetProperty("params").GetProperty("kind").GetString());
        Assert.Equal(pipeName, contextRequest.GetProperty("params").GetProperty("session").GetString());
        await server.SendFrameAsync(new
        {
            jsonrpc = "2.0",
            id = contextRequest.GetProperty("id"),
            result = new
            {
                status = "ok",
                context = new
                {
                    uri = editorUri, languageId = "powershell", version = 2, text = "a😀xb\nline",
                    selection = Range(0, 5, 0, 6), cursor = new { line = 0, character = 6 },
                },
            },
        });
        var context = (await reading).Context;
        Assert.NotNull(context);
        Assert.Equal(editorPath, context.Path);
        Assert.Equal(2, context.DocumentVersion);
        Assert.Equal(new EditorPosition(0, 3), context.Selection.Start);
        Assert.Equal(new EditorPosition(0, 4), context.Cursor);

        var selecting = SendEditorAsync(pipeName, Request(token, EditorRequestKind.SetSelection, uri: Uri,
            range: EditorRange(0, 3, 1, 2), documentVersion: 2));
        var selection = await ReadServerRequestAsync(server, "powershell/editorRequest");
        Assert.Equal("setSelection", selection.GetProperty("params").GetProperty("kind").GetString());
        Assert.Equal(5, selection.GetProperty("params").GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        await server.SendFrameAsync(new { jsonrpc = "2.0", id = selection.GetProperty("id"), result = new { status = "notOpen" } });
        Assert.Equal(EditorStatus.NotOpen, (await selecting).Status);
        await server.ShutdownAsync();
    }

    [Fact]
    public async Task TerminalEditorReportsOperationsUnsupportedByTheClient()
    {
        await using var server = new NativeServer();
        await server.InitializeAsync(lensNavigation: true);
        var (pipeName, token) = await StartEditorSessionAsync(server);
        await server.SendAsync("textDocument/didOpen", null,
            new { textDocument = new { uri = Uri, languageId = "powershell", version = 1, text = "" } });

        Assert.Equal(EditorStatus.Unsupported, (await SendEditorAsync(pipeName, Request(token, EditorRequestKind.InsertText,
            uri: Uri, text: "x", range: EditorRange(0, 0, 0, 0), documentVersion: 1))).Status);
        foreach (var kind in new[] { EditorRequestKind.GetEditorContext, EditorRequestKind.NewFile, EditorRequestKind.SetStatusBarMessage })
            Assert.Equal(EditorStatus.Unsupported, (await SendEditorAsync(pipeName, Request(token, kind, text: ""))).Status);

        var showing = SendEditorAsync(pipeName, Request(token, EditorRequestKind.ShowMessage, text: "still shown"));
        Assert.Equal("still shown",
            (await ReadServerRequestAsync(server, "window/showMessage")).GetProperty("params").GetProperty("message").GetString());
        Assert.Equal(EditorStatus.Succeeded, (await showing).Status);
        await server.ShutdownAsync();
    }

    private static async Task<(string PipeName, byte[] Token)> StartEditorSessionAsync(NativeServer server)
    {
        byte[] token = RandomNumberGenerator.GetBytes(32);
        string pipeName = $"pow-e-{Guid.NewGuid():N}";
        await server.SendAsync("powershell/setEditorSession", null,
            new { pipeName, tokenHash = Convert.ToHexString(SHA256.HashData(token)) });
        return (pipeName, token);
    }

    private static EditorRequest Request(byte[] token, EditorRequestKind kind, string? uri = null, string? text = null,
        EditorRange? range = null, int documentVersion = 0, EditorMessageLevel level = EditorMessageLevel.Information) =>
        new(EditorProtocol.Version, token, kind, Uri: uri, Text: text, Range: range, DocumentVersion: documentVersion, Level: level);

    private static EditorRange EditorRange(int startLine, int startCharacter, int endLine, int endCharacter) =>
        new(new(startLine, startCharacter), new(endLine, endCharacter));

    private static async Task<EditorReply> SendEditorAsync(string pipeName, EditorRequest request)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // The listener starts asynchronously after setEditorSession.
        while (true)
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(200, deadline.Token);
            }
            catch (TimeoutException)
            {
                continue;
            }
            await EditorProtocol.SendAsync(pipe, request, deadline.Token);
            return await EditorProtocol.ReceiveReplyAsync(pipe, deadline.Token);
        }
    }

    private static async Task<JsonElement> ReadServerRequestAsync(NativeServer server, string method)
    {
        while (true)
        {
            var message = await server.ReadAsync();
            if (message.TryGetProperty("method", out var actual) && actual.GetString() == method)
                return message;
        }
    }
}
