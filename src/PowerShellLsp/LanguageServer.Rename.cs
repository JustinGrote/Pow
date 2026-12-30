using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    [JsonRpcMethod("textDocument/prepareRename", UseSingleObjectParameterDeserialization = true)]
    public Task<PrepareRenameResult?> PrepareRename(DocumentPositionParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        return renameOptions?.PrepareProvider == true && AllowsLocalRename(value.TextDocument.Uri)
            ? WithAnalysisAsync<PrepareRenameResult?>(new(value.TextDocument), (document, result) =>
            {
                if (RenameTarget(document, result, value.Position) is { } target)
                    return new(document.Range(target.Occurrence.Start, target.Occurrence.End), target.Occurrence.Name);
                if (VariableRenameTarget(document, result, RequestOffset(document, value.Position)) is { Occurrence: var variable })
                    return new(document.Range(variable.NameStart, variable.NameEnd),
                        document.Text[variable.NameStart..variable.NameEnd]);
                return null;
            }, cancellationToken)
            : Task.FromResult<PrepareRenameResult?>(null);
    }

    [JsonRpcMethod("textDocument/rename", UseSingleObjectParameterDeserialization = true)]
    public Task<WorkspaceEdit> Rename(RenameParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (renameOptions is null || !AllowsLocalRename(value.TextDocument.Uri))
            throw new LocalRpcException("PowerShell rename requires versioned edits in a script, module, or untitled buffer.") { ErrorCode = -32803 };

        return WithAnalysisAsync(new(value.TextDocument), (document, result) =>
        {
            if (RenameTarget(document, result, value.Position) is not { } target)
            {
                if (VariableRenameTarget(document, result, RequestOffset(document, value.Position)) is { } variable)
                    return RenameVariable(document, value.TextDocument.Uri, variable, value.NewName ?? "");
                throw new LocalRpcException("Rename is only available for local functions and unambiguous variables.") { ErrorCode = -32803 };
            }
            if (!IsBareFunctionName(value.NewName))
                throw new LocalRpcException("Choose a verb-noun function name using letters, digits, hyphens, or underscores.") { ErrorCode = -32602 };
            if (!StringComparer.OrdinalIgnoreCase.Equals(target.Occurrence.Name, value.NewName) &&
                document.Text.Contains(value.NewName, StringComparison.OrdinalIgnoreCase))
                throw new LocalRpcException("The new name already appears in this script.") { ErrorCode = -32803 };

            var edits = target.Matches.OrderBy(static match => match.Start)
                .Select(match => new TextEdit(document.Range(match.Start, match.End), value.NewName)).ToArray();
            return new WorkspaceEdit([new(new(value.TextDocument.Uri, document.Version), edits)]);
        }, cancellationToken);
    }

    private static (FunctionOccurrence Occurrence, FunctionOccurrence[] Matches)? RenameTarget(
        TextSnapshot document, AnalysisResponse result, Position position)
    {
        if (result.Diagnostics.Length > 0 || result.HasDynamicInvocation ||
            FindLocalFunction(result, RequestOffset(document, position)) is not { } found)
            return null;

        var matches = found.Matches.ToArray();
        var starts = matches.Select(static match => match.Start).ToHashSet();
        var name = found.Declaration.Name;
        // A mention outside the known spans could be a reference in another scope or a string.
        int offset = document.Text.IndexOf(name, StringComparison.OrdinalIgnoreCase);
        while (offset >= 0)
        {
            if (!starts.Contains(offset))
                return null;
            offset = document.Text.IndexOf(name, offset + name.Length, StringComparison.OrdinalIgnoreCase);
        }

        return (found.Occurrence, matches);
    }

    private static bool AllowsLocalRename(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var document) &&
        (document.Scheme == "untitled" ||
         (document.IsFile && !document.IsUnc && Path.GetExtension(document.LocalPath).ToLowerInvariant() is ".ps1" or ".psm1"));

    private static bool IsBareFunctionName(string? name)
    {
        if (name is not { Length: >= 3 and <= 128 } || !char.IsAsciiLetter(name[0]))
            return false;
        int separator = name.IndexOf('-');
        return separator > 0 && name[^1] != '-' &&
            name.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    }
}
