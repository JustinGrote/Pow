using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private const string ShowFirstCall = "powershellLsp.showFirstCall";
    private const int MaxCodeLenses = 256;

    [JsonRpcMethod("textDocument/codeLens", UseSingleObjectParameterDeserialization = true)]
    public Task<CodeLens[]> FunctionCallLenses(DocumentParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (!codeLenses)
            return Task.FromResult<CodeLens[]>([]);

        return WithAnalysisAsync<CodeLens[]>(value, (document, analysis) =>
        {
            if (!HasStaticCallGraph(analysis))
                return [];
            var calls = KnownLocalOccurrences(analysis).Where(static occurrence => !occurrence.Declaration)
                .ToLookup(static occurrence => occurrence.Name, StringComparer.OrdinalIgnoreCase);
            return analysis.Occurrences.Where(occurrence => occurrence.Declaration && calls.Contains(occurrence.Name))
                .Take(MaxCodeLenses).Select(declaration =>
                {
                    var occurrences = calls[declaration.Name];
                    var first = occurrences.MinBy(static call => call.Start);
                    int count = occurrences.Count();
                    return new CodeLens(document.Range(declaration.Start, declaration.End),
                        new(count == 1 ? "Go to local call" : $"Go to first of {count} local calls", ShowFirstCall,
                            [new(value.TextDocument.Uri, document.Version, declaration.Name, first.Start)],
                            $"Jump to line {document.LineAt(first.Start) + 1}, where {declaration.Name} is called in this script."));
                }).ToArray();
        }, cancellationToken);
    }

    [JsonRpcMethod("workspace/executeCommand", UseSingleObjectParameterDeserialization = true)]
    public async Task<object?> ExecuteCommand(ExecuteCommandParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (value.Command == ShowCommentHelpDocumentation && commentHelpDocumentation && value.Arguments is null or [])
        {
            await ShowCommentHelpDocumentationAsync(cancellationToken);
            return null;
        }
        if (!codeLenses || value.Command != ShowFirstCall ||
            value.Arguments is not [{ Uri.Length: > 0, Name.Length: > 0 } target])
            throw new LocalRpcException("Invalid PowerShell command.") { ErrorCode = -32602 };

        var location = await WithAnalysisAsync(new(new(target.Uri)), (document, analysis) =>
        {
            if (document.Version != target.Version)
                throw new LocalRpcException("The PowerShell document changed.") { ErrorCode = -32801 };
            if (HasStaticCallGraph(analysis))
            {
                foreach (var call in KnownLocalOccurrences(analysis))
                    if (!call.Declaration && call.Start == target.Start &&
                        StringComparer.OrdinalIgnoreCase.Equals(call.Name, target.Name))
                        return new Location(target.Uri, document.Range(call.Start, call.End));
            }
            throw new LocalRpcException("The PowerShell call is no longer available.") { ErrorCode = -32602 };
        }, cancellationToken);
        if (await showDocument(location.Uri, location.Range, false, cancellationToken) is not { Success: true })
            throw new LocalRpcException("The editor could not open the PowerShell call.") { ErrorCode = -32803 };
        return null;
    }
}
