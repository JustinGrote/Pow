using System.Text.Json;
using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private const string EditorRequestMethod = "powershell/editorRequest";
    private const string EditorRequestCapability = "powershellEditorRequests";
    private bool editorRequests;
    private bool terminalEdits;

    private void InitializeTerminalEditor(ClientCapabilities capabilities)
    {
        editorRequests = capabilities.Experimental.ValueKind == JsonValueKind.Object &&
            capabilities.Experimental.TryGetProperty(EditorRequestCapability, out var supported) &&
            supported.ValueKind == JsonValueKind.True;
        terminalEdits = capabilities.Workspace is { ApplyEdit: true, WorkspaceEdit.DocumentChanges: true };
    }

    [JsonRpcMethod("powershell/setEditorSession", UseSingleObjectParameterDeserialization = true)]
    public void SetEditorSession(EditorSessionParams value)
    {
        EnsureRunning();
        if (!canShowDocuments)
            throw new LocalRpcException("The client cannot open documents.") { ErrorCode = -32600 };

        try
        {
            terminalEditor.SetSession(value);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            throw new LocalRpcException("Invalid PowerShell editor session endpoint.") { ErrorCode = -32602 };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalRpcException("Could not start the PowerShell editor session.") { ErrorCode = -32803 };
        }
    }

    /// <summary>Maps an authenticated shared-terminal <c>$psEditor</c> request to LSP requests.</summary>
    internal async Task<EditorReply> HandleTerminalEditorAsync(EditorRequest request, string session, CancellationToken token)
    {
        switch (request.Kind)
        {
            case EditorRequestKind.ShowMessage:
                await clientNotify("window/showMessage", new() { ["type"] = (int)request.Level, ["message"] = request.Text });
                return Reply(EditorStatus.Succeeded);
            case EditorRequestKind.GetWorkspacePaths:
                string[] paths;
                lock (documents)
                    paths = [.. workspaceFolders.Take(EditorProtocol.MaximumWorkspacePaths)];
                return new(EditorProtocol.Version, EditorStatus.Succeeded, Paths: paths);
            case EditorRequestKind.InsertText:
                return terminalEdits ? await InsertTextAsync(request, token) : Reply(EditorStatus.Unsupported);
        }

        if (!editorRequests)
            return Reply(EditorStatus.Unsupported);

        var parameters = new Dictionary<string, object?> { ["session"] = session };
        switch (request.Kind)
        {
            case EditorRequestKind.GetEditorContext:
                parameters["kind"] = "getEditorContext";
                var result = await SendEditorRequestAsync(parameters, token);
                if (result.Status != "ok")
                    return Reply(EditorStatusOf(result.Status));
                return result.Context is { } context ? ToEditorContext(context) : Reply(EditorStatus.EditorRejected);
            case EditorRequestKind.NewFile:
                parameters["kind"] = "newFile";
                parameters["text"] = request.Text ?? "";
                break;
            case EditorRequestKind.CloseFile:
            case EditorRequestKind.SaveFile:
                parameters["kind"] = request.Kind == EditorRequestKind.CloseFile ? "closeFile" : "saveFile";
                if ((request.Uri ?? TerminalEditorServer.FileUri(request.Path!)) is not { } uri)
                    return Reply(EditorStatus.InvalidPath);
                parameters["uri"] = uri;
                if (request.Target is { } target)
                {
                    if (TerminalEditorServer.FileUri(target) is not { } targetUri)
                        return Reply(EditorStatus.InvalidPath);
                    parameters["targetUri"] = targetUri;
                }
                break;
            case EditorRequestKind.SetSelection:
                if (ToLspRange(request, out var rangeStatus) is not { } selection)
                    return Reply(rangeStatus);
                parameters["kind"] = "setSelection";
                parameters["uri"] = request.Uri;
                parameters["range"] = selection;
                break;
            case EditorRequestKind.SetStatusBarMessage:
                parameters["kind"] = "setStatusBarMessage";
                parameters["text"] = request.Text ?? "";
                if (request.Timeout > 0)
                    parameters["timeout"] = request.Timeout;
                break;
            default:
                return Reply(EditorStatus.Unsupported);
        }

        return Reply(EditorStatusOf((await SendEditorRequestAsync(parameters, token)).Status));
    }

    private async Task<EditorReply> InsertTextAsync(EditorRequest request, CancellationToken token)
    {
        if (ToLspRange(request, out var status) is not { } target)
            return Reply(status);

        var edit = new WorkspaceEdit([new(new(request.Uri!, request.DocumentVersion), [new TextEdit(target, request.Text!)])]);
        var result = await clientRequest("workspace/applyEdit",
            new() { ["label"] = "PowerShell $psEditor", ["edit"] = edit }, token);
        if (result.Deserialize(LspJson.Default.ApplyWorkspaceEditResult) is { Applied: true })
            return Reply(EditorStatus.Succeeded);
        lock (documents)
        {
            return Reply(documents.TryGetValue(request.Uri!, out var document) && document.Version != request.DocumentVersion
                ? EditorStatus.DocumentChanged : EditorStatus.EditorRejected);
        }
    }

    private async Task<EditorRequestResult> SendEditorRequestAsync(Dictionary<string, object?> parameters, CancellationToken token) =>
        (await clientRequest(EditorRequestMethod, parameters, token)).Deserialize(LspJson.Default.EditorRequestResult)
            ?? new(null, null);

    /// <summary>Converts a request's UTF-16 range to the negotiated encoding of the server's current snapshot.</summary>
    private LspRange? ToLspRange(EditorRequest request, out EditorStatus status)
    {
        status = EditorStatus.Succeeded;
        var range = request.Range!;
        TextSnapshot? document;
        lock (documents)
            documents.TryGetValue(request.Uri!, out document);
        if (document is null)
        {
            // Without the text, only identical UTF-16 positions can be sent; the client checks the version.
            if (positionEncoding == PositionEncoding.Utf16)
                return new(new(range.Start.Line, range.Start.Character), new(range.End.Line, range.End.Character));
            status = EditorStatus.Unsupported;
            return null;
        }
        if (document.Version != request.DocumentVersion)
        {
            status = EditorStatus.DocumentChanged;
            return null;
        }
        if (Utf16Offset(document, range.Start) is not { } start || Utf16Offset(document, range.End) is not { } end)
        {
            status = EditorStatus.InvalidRange;
            return null;
        }
        return document.Range(start, end);
    }

    private static int? Utf16Offset(TextSnapshot document, EditorPosition position)
    {
        if (position.Line >= document.LineCount)
            return null;
        int offset = document.LineStart(position.Line) + position.Character;
        return position.Character <= document.LineEnd(position.Line) - document.LineStart(position.Line) ? offset : null;
    }

    private EditorReply ToEditorContext(EditorContextResult context)
    {
        if (context.Text.Length > EditorProtocol.MaximumTextLength)
            return Reply(EditorStatus.TooLarge);
        if (context.Uri is not { Length: > 0 and <= EditorProtocol.MaximumUriLength } || context.Version < 0)
            return Reply(EditorStatus.EditorRejected);

        var snapshot = new TextSnapshot(context.Version, context.Text, positionEncoding);
        EditorPosition ToUtf16(Position position)
        {
            int offset = snapshot.OffsetAt(position);
            int line = snapshot.LineAt(offset);
            return new(line, offset - snapshot.LineStart(line));
        }

        var start = ToUtf16(context.Selection.Start);
        var end = ToUtf16(context.Selection.End);
        if (start.Line > end.Line || (start.Line == end.Line && start.Character > end.Character))
            (start, end) = (end, start);
        string language = context.LanguageId is { Length: <= 256 } id ? id : "";
        return new(EditorProtocol.Version, EditorStatus.Succeeded, new(context.Uri, LocalPath(context.Uri) ?? context.Uri,
            language, context.Version, context.Text, new(start, end), ToUtf16(context.Cursor)));
    }

    private static EditorStatus EditorStatusOf(string? status) => status switch
    {
        "ok" => EditorStatus.Succeeded,
        "noActiveEditor" => EditorStatus.NoActiveEditor,
        "notOpen" => EditorStatus.NotOpen,
        "alreadyExists" => EditorStatus.AlreadyExists,
        "invalidRange" => EditorStatus.InvalidRange,
        "unsupported" => EditorStatus.Unsupported,
        _ => EditorStatus.EditorRejected,
    };

    private static EditorReply Reply(EditorStatus status) => new(EditorProtocol.Version, status);
}
