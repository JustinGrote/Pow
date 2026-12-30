using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using StreamJsonRpc;

if (args is ["dap"])
    return await DebugAdapter.RunAsync();

if (args is not ([] or ["lsp"]))
{
    Console.Error.WriteLine("Usage: pow [lsp|dap]");
    return 2;
}

return await RunLspAsync();

[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The formatter uses only source-generated protocol types.")]
[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The formatter uses only source-generated protocol types.")]
static async Task<int> RunLspAsync()
{
    var formatter = new SystemTextJsonFormatter
    {
        JsonSerializerOptions =
        {
            TypeInfoResolver = LspJson.Default,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        },
    };
    await using var worker = new PowerShellWorker("Start-StaticWorker", TimeSpan.FromSeconds(15));
    await using var isolatedCompletion = new IsolatedCompletionClient();
    await using var ruleWorker = new PowerShellWorker("Start-RuleWorker", TimeSpan.FromSeconds(15), coldRequestTimeout: TimeSpan.FromSeconds(30));
    using var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(
        Console.OpenStandardOutput(), Console.OpenStandardInput(), formatter));
    Task<ShowDocumentResult> ShowDocumentAsync(
        string uri, LspRange? selection, bool external, CancellationToken cancellationToken, string? editorSession = null)
    {
        var parameters = new Dictionary<string, object?> { ["uri"] = uri, [external ? "external" : "takeFocus"] = true };
        if (selection is not null)
            parameters["selection"] = selection;
        if (editorSession is not null)
            parameters["powershellEditorSession"] = editorSession;
        return rpc.InvokeWithParameterObjectAsync<ShowDocumentResult>("window/showDocument", parameters, null, cancellationToken);
    }

    LanguageServer? server = null;
    using var terminalEditor = new TerminalEditorServer((uri, session, token) => ShowDocumentAsync(uri, null, false, token, session),
        (request, session, token) => server!.HandleTerminalEditorAsync(request, session, token));
    server = new LanguageServer(worker, isolatedCompletion, ruleWorker, diagnostics =>
    {
        var parameters = new Dictionary<string, object?>
        {
            ["uri"] = diagnostics.Uri,
            ["diagnostics"] = diagnostics.Diagnostics,
        };
        if (diagnostics.Version is { } version)
            parameters["version"] = version;
        return rpc.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics", parameters, null);
    }, (token, value) => rpc.NotifyWithParameterObjectAsync("$/progress",
        new Dictionary<string, object?> { ["token"] = token, ["value"] = value }, null),
        (uri, selection, external, token) => ShowDocumentAsync(uri, selection, external, token), terminalEditor,
        new SharedTerminalCompletion((method, parameters, expectsReply) => expectsReply
            ? rpc.InvokeWithParameterObjectAsync(method, parameters, null, CancellationToken.None)
            : rpc.NotifyWithParameterObjectAsync(method, parameters, null)),
        () => rpc.InvokeWithParameterObjectAsync("workspace/semanticTokens/refresh", null, null, CancellationToken.None),
        () => rpc.InvokeWithParameterObjectAsync("workspace/diagnostic/refresh", null, null, CancellationToken.None),
        (method, parameters, token) => rpc.InvokeWithParameterObjectAsync<JsonElement>(method, parameters, null, token),
        (method, parameters) => rpc.NotifyWithParameterObjectAsync(method, parameters, null));
    rpc.AddLocalRpcTarget(RpcTargetMetadata.FromShape<LanguageServer>(), server, null);
    rpc.StartListening();
    var completed = await Task.WhenAny(server.Exited, rpc.Completion);
    await completed;
    return server.Exited.IsCompletedSuccessfully ? server.Exited.Result : 1;
}
