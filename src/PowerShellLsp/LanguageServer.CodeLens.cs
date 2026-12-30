using System.Text.Json;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private const string ShowFirstCall = "pow.showFirstCall";
    private const string ShowReferences = "pow.showReferences";
    private const int DiskVersion = -1;
    private const int MaxCodeLenses = 256;

    [JsonRpcMethod("textDocument/codeLens", UseSingleObjectParameterDeserialization = true)]
    public Task<CodeLens[]> FunctionCallLenses(DocumentParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (!codeLenses)
            return Task.FromResult<CodeLens[]>([]);

        if (referenceLenses)
            return WithAnalysisAsync<CodeLens[]>(value, (document, analysis) =>
                analysis.Occurrences.Where(static occurrence => occurrence.Declaration).Take(MaxCodeLenses)
                    .Select(declaration => new CodeLens(document.Range(declaration.Start, declaration.End), null,
                        new(value.TextDocument.Uri, document.Version, declaration.Name, declaration.Start)))
                    .ToArray(), cancellationToken);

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
                            [LensArgument(new(value.TextDocument.Uri, document.Version, declaration.Name, first.Start))],
                            $"Jump to line {document.LineAt(first.Start) + 1}, where {declaration.Name} is called in this script."));
                }).ToArray();
        }, cancellationToken);
    }

    [JsonRpcMethod("codeLens/resolve", UseSingleObjectParameterDeserialization = true)]
    public async Task<CodeLens> ResolveCodeLens(CodeLens value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (!referenceLenses || value.Data is not { Uri.Length: > 0, Name.Length: > 0 } target)
            throw new LocalRpcException("Invalid PowerShell code lens.") { ErrorCode = -32602 };

        var source = await WithAnalysisAsync(new(new(target.Uri)), (document, analysis) =>
        {
            if (document.Version != target.Version || !analysis.Occurrences.Any(occurrence => occurrence.Declaration &&
                occurrence.Start == target.Start && StringComparer.OrdinalIgnoreCase.Equals(occurrence.Name, target.Name)))
                throw new LocalRpcException("The PowerShell document changed.") { ErrorCode = -32801 };
            return new NavigationDocument(target.Uri, document, analysis);
        }, cancellationToken);
        var files = await GetWorkspaceFilesAsync(default, cancellationToken);
        EnsureCurrent(source);

        var references = FunctionReferences(files, source, target.Name, [source.Uri], includeDeclaration: false);
        string title = references.Count switch
        {
            1 => "1 reference",
            WorkspaceSymbolIndex.MaxResults => $"{WorkspaceSymbolIndex.MaxResults}+ references",
            var count => $"{count} references",
        };
        LspCommand command;
        if (showReferencesCommand)
            command = new(title, ShowReferences, [JsonSerializer.SerializeToElement(
                new ReferencesLensArgument(target.Uri, value.Range.Start, references.Select(static item => item.Location).ToArray()),
                LspJson.Default.ReferencesLensArgument)]);
        else if (references.FirstOrDefault() is { } first)
            command = new(title, ShowFirstCall,
                [LensArgument(new(first.Uri, first.Version ?? DiskVersion, target.Name, first.Start,
                    first.DiskFingerprint?.Length, first.DiskFingerprint?.WriteTimeUtc.Ticks))],
                first.Uri == target.Uri
                    ? $"Jump to line {first.Range.Start.Line + 1}, where {target.Name} is called in this script."
                    : $"Jump to the first call of {target.Name}.");
        else
            command = new(title, "");
        return value with { Command = command };
    }

    private static JsonElement LensArgument(CallLensTarget target) =>
        JsonSerializer.SerializeToElement(target, LspJson.Default.CallLensTarget);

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

        var location = target.Version == DiskVersion ? await DiskCallAsync(target, cancellationToken) :
            await WithAnalysisAsync(new(new(target.Uri)), (document, analysis) =>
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
            if (referenceLenses && Array.Find(analysis.CommandCalls ?? [], call => call.Start == target.Start &&
                StringComparer.OrdinalIgnoreCase.Equals(call.Name, target.Name)) is { } command)
                return new Location(target.Uri, document.Range(command.Start, command.End));
            throw new LocalRpcException("The PowerShell call is no longer available.") { ErrorCode = -32602 };
        }, cancellationToken);
        if (await showDocument(location.Uri, location.Range, false, cancellationToken) is not { Success: true })
            throw new LocalRpcException("The editor could not open the PowerShell call.") { ErrorCode = -32803 };
        return null;
    }

    private async Task<Location> DiskCallAsync(CallLensTarget target, CancellationToken cancellationToken)
    {
        if (!referenceLenses)
            throw new LocalRpcException("Invalid PowerShell command.") { ErrorCode = -32602 };
        var files = await GetWorkspaceFilesAsync(default, cancellationToken);
        if (Array.Find(files, file => file.Uri == target.Uri) is { } disk &&
            (disk.Version is not null || IsCurrentDiskTarget(disk, target)) &&
            Array.Find(disk.Calls, call => call.Start == target.Start &&
                StringComparer.OrdinalIgnoreCase.Equals(call.Name, target.Name)) is { } match)
            return new(disk.Uri, match.Range);
        throw new LocalRpcException("The PowerShell call is no longer available.") { ErrorCode = -32801 };
    }

    private static bool IsCurrentDiskTarget(WorkspaceFile file, CallLensTarget target)
    {
        if (LocalPath(file.Uri) is not { } path || target.DiskLength is not { } length ||
            target.DiskWriteTicks is not { } ticks || file.DiskFingerprint is not { } indexed ||
            indexed.Length != length || indexed.WriteTimeUtc.Ticks != ticks)
            return false;
        return WorkspaceSymbolIndex.IsCurrent(new FileInfo(path), indexed);
    }
}
