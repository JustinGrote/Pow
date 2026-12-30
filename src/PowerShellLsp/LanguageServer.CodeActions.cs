using System.Text.Json;
using PowerShellLsp.Worker;
using StreamJsonRpc;
using System.Text;

internal sealed partial class LanguageServer
{
    private const string QuickFixKind = "quickfix";
    private const string AddHelpKind = "refactor.rewrite";
    private const string ShowCommentHelpDocumentation = "pow.showCommentBasedHelpDocumentation";
    private bool codeActions;
    private bool commentHelpDocumentation;
    private bool snippetEdits;

    private CodeActionOptions? InitializeCodeActions(ClientCapabilities capabilities, bool versionedEdits)
    {
        var actions = capabilities.TextDocument?.CodeAction;
        codeActions = actions?.CodeActionLiteralSupport is not null && versionedEdits;
        commentHelpDocumentation = codeActions && actions?.DocumentationSupport == true && canShowDocuments;
        snippetEdits = codeActions && capabilities.Workspace?.WorkspaceEdit?.SnippetEditSupport == true;
        return codeActions ? new([QuickFixKind, AddHelpKind], commentHelpDocumentation
            ? [new(AddHelpKind, new("Learn about comment-based help", ShowCommentHelpDocumentation))] : null) : null;
    }

    private async Task ShowCommentHelpDocumentationAsync(CancellationToken cancellationToken)
    {
        const string uri = "https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.core/about/about_comment_based_help";
        try
        {
            if (await showDocument(uri, null, true, cancellationToken) is { Success: true })
                return;
        }
        catch (RemoteRpcException)
        {
            // Report a rejected request the same way as an unsuccessful result.
        }
        throw new LocalRpcException("The editor could not open the PowerShell comment-based help documentation.") { ErrorCode = -32803 };
    }

    [JsonRpcMethod("textDocument/codeAction", UseSingleObjectParameterDeserialization = true)]
    public async Task<CodeAction[]> CodeActions(CodeActionParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (!codeActions)
            return [];
        bool wantFix = IncludesActionKind(value.Context.Only, QuickFixKind);
        bool wantHelp = IncludesActionKind(value.Context.Only, AddHelpKind);
        if (!wantFix && !wantHelp)
            return [];

        var (document, obsolete, help, fix, rules) = await WithAnalysisAsync(new(value.TextDocument), (document, result) =>
            (document, document.Obsolete.Token,
             wantHelp && result.Diagnostics.Length == 0 ? AddCommentHelp(value, document, result) : null,
             wantFix ? GetClosingDelimiterFix(value, document, result) : null,
             wantFix ? AnalyzeRules(document, LocalPath(value.TextDocument.Uri), document.Obsolete.Token) : null), cancellationToken);
        CodeAction[] actions = help is null ? [] : [help];
        if (rules is not null)
        {
            try
            {
                var findings = await rules.WaitAsync(cancellationToken);
                lock (documents)
                {
                    if (obsolete.IsCancellationRequested)
                        throw new LocalRpcException("The PowerShell document changed.") { ErrorCode = -32801 };
                    if (document.Rules == rules)
                        actions = [.. actions, .. GetRuleFixes(value, document, findings)];
                }
            }
            catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
            {
                throw new LocalRpcException("The PowerShell document changed.") { ErrorCode = -32801 };
            }
        }
        if (fix is null)
            return actions;

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, fix.Obsolete);
        try
        {
            var reparsed = await worker.ExchangeAsync(
                (stream, token) => AnalysisProtocol.SendRequestAsync(stream, fix.Candidate, token),
                AnalysisProtocol.ReceiveResponseAsync, waiting.Token);
            waiting.Token.ThrowIfCancellationRequested();
            return reparsed.Diagnostics.Length == 0 ? [.. actions, fix.Action] : actions;
        }
        catch (OperationCanceledException) when (fix.Obsolete.IsCancellationRequested)
        {
            throw new LocalRpcException("The PowerShell document changed.") { ErrorCode = -32801 };
        }
    }

    private static bool IncludesActionKind(string[]? only, string kind) =>
        only is null || Array.Exists(only, prefix => prefix.Length == 0 || kind == prefix ||
            kind.StartsWith(prefix + ".", StringComparison.Ordinal));

    private IEnumerable<CodeAction> GetRuleFixes(CodeActionParams request, TextSnapshot document, RuleFinding[] findings)
    {
        int start = RequestOffset(document, request.Range.Start);
        int end = RequestOffset(document, request.Range.End);
        if (end < start)
            yield break;
        foreach (var finding in findings)
        {
            if (finding.Corrections.Length == 0 || finding.End < start || finding.Start > end)
                continue;
            var diagnostic = GetRuleDiagnostic(document, finding);
            if (request.Context.Diagnostics is { Length: > 0 } context &&
                !Array.Exists(context, item => item.Source == diagnostic.Source && item.Range == diagnostic.Range &&
                    item.Code.ValueKind == JsonValueKind.String && item.Code.GetString() == diagnostic.Code &&
                    (item.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
                     item.Data.ValueKind == JsonValueKind.Object && item.Data.TryGetProperty("snapshotId", out var id) &&
                     id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var snapshot) && snapshot == document.DiagnosticSnapshotId)))
                continue;

            foreach (var correction in diagnostic.Data!.Corrections)
            {
                DocumentEdit edit = snippetEdits && correction.SnippetText is { } snippet
                    ? new SnippetTextEdit(correction.Range, new(snippet))
                    : new TextEdit(correction.Range, correction.NewText);
                yield return new(correction.Title, QuickFixKind, [diagnostic],
                    new([new(new(request.TextDocument.Uri, document.Version), [edit])]));
            }
        }
    }

    private CodeAction? AddCommentHelp(CodeActionParams request, TextSnapshot document, AnalysisResponse result)
    {
        int start = RequestOffset(document, request.Range.Start);
        int end = RequestOffset(document, request.Range.End);
        // The worker projects declaration names only for unique, unscoped functions directly in a root named block.
        if (end < start || Array.Find(result.Occurrences,
                item => item.Declaration && item.Start <= start && start < item.End && end <= item.End) is not { } declaration ||
            Array.Find(result.Functions, item => item.Start < declaration.Start && declaration.End <= item.End &&
                StringComparer.OrdinalIgnoreCase.Equals(item.Name, declaration.Name)) is not { } function)
            return null;

        int line = document.LineAt(function.Start);
        int insertion = document.LineStart(line);
        var text = document.Text.AsSpan();
        var indent = text[insertion..function.Start];
        var prefix = text[function.Start..declaration.Start];
        const string keyword = "function";
        if (!OnlyIndentation(indent) || prefix.Length <= keyword.Length ||
            !prefix.StartsWith(keyword, StringComparison.OrdinalIgnoreCase) || !OnlyIndentation(prefix[keyword.Length..]))
            return null;
        if (line > 0 && text[document.LineStart(line - 1)..insertion].TrimEnd().EndsWith("`", StringComparison.Ordinal))
            return null;
        if (HasNearbyComments(result, document, function))
            return null;

        string[] parameters = declaration.Parameters ?? [];
        if (!SafeInHelpComment(function.Name) || !Array.TrueForAll(parameters, SafeInHelpComment))
            return null;

        var whitespace = indent.ToString();
        int nextBreak = text[insertion..].IndexOfAny('\r', '\n');
        int newlineOffset = nextBreak >= 0 ? insertion + nextBreak : insertion - 1;
        if (nextBreak < 0 && newlineOffset > 0 && text[newlineOffset] == '\n' && text[newlineOffset - 1] == '\r')
            newlineOffset--;
        var newline = newlineOffset < 0 || text[newlineOffset] == '\n' ? "\n" :
            newlineOffset + 1 < text.Length && text[newlineOffset + 1] == '\n' ? "\r\n" : "\r";
        int tabStop = 0;
        string Field(string value) => snippetEdits ? $"${{{++tabStop}:{EscapeSnippet(value)}}}" : value;
        string Literal(string value) => snippetEdits ? EscapeSnippet(value) : value;
        var help = new StringBuilder();
        void Section(string heading, string content) => help.Append(help.Length == 0 ? "" : newline)
            .Append(whitespace).Append(heading).Append(newline).Append(whitespace).Append(content).Append(newline);
        Section(".SYNOPSIS", Field("Briefly describe what this function does."));
        Section(".DESCRIPTION", Field("Describe how to use this function."));
        foreach (var parameter in parameters)
            Section(".PARAMETER " + Literal(parameter), Field($"Describe the {parameter} parameter."));
        Section(".EXAMPLE", Field(function.Name));
        Section(".NOTES", Field("Add any additional notes."));
        var newText = $"{whitespace}<#{newline}{help}{whitespace}#>{newline}";
        if (text.Length + newText.Length > AnalysisProtocol.MaximumTextLength)
            return null;

        var range = document.Range(insertion, insertion);
        DocumentEdit edit = snippetEdits ? new SnippetTextEdit(range, new(newText + "$0")) : new TextEdit(range, newText);
        return new("Add comment-based help", AddHelpKind, [],
            new([new(new(request.TextDocument.Uri, document.Version), [edit])]));
    }

    // Keep generated names from ending the comment or spilling onto unindented lines.
    private static bool SafeInHelpComment(string name) =>
        name.AsSpan().IndexOfAny('\r', '\n') < 0 && !name.Contains("#>", StringComparison.Ordinal);

    private static string EscapeSnippet(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("}", "\\}", StringComparison.Ordinal);

    private static bool OnlyIndentation(ReadOnlySpan<char> text) => text.IndexOfAnyExcept(' ', '\t') < 0;

    private static bool HasNearbyComments(AnalysisResponse result, TextSnapshot document, FunctionSymbol function)
    {
        var text = document.Text.AsSpan();
        int first = document.LineAt(function.Start);
        int last = document.LineAt(function.End);
        foreach (var comment in result.Highlights)
        {
            if (comment.Kind != HighlightKind.Comment)
                continue;
            // Don't guess which comments PowerShell treats as help, including comments just outside the declaration.
            if (comment.End <= function.Start)
            {
                if (first - document.LineAt(comment.End) <= 2 && text[comment.End..function.Start].Trim().IsEmpty)
                    return true;
            }
            else if (comment.Start >= function.End)
            {
                if (document.LineAt(comment.Start) - last <= 2 && text[function.End..comment.Start].Trim().IsEmpty)
                    return true;
            }
            else
                return true;
        }
        return false;
    }

    private static ClosingDelimiterFix? GetClosingDelimiterFix(CodeActionParams value, TextSnapshot document, AnalysisResponse result)
    {
        if (result.Diagnostics is not [{ } diagnostic])
            return null;
        var displayedRange = document.Range(diagnostic.Start, diagnostic.End);
        if (RequestOffset(document, value.Range.End) < document.OffsetAt(displayedRange.Start) ||
            RequestOffset(document, value.Range.Start) > document.OffsetAt(displayedRange.End))
            return null;

        var (delimiter, title) = diagnostic.Code switch
        {
            "MissingEndCurlyBrace" => ("}", "Insert closing brace at end of file"),
            "MissingEndParenthesisInExpression" or "MissingEndParenthesisInSubexpression" =>
                (")", "Insert closing parenthesis at end of file"),
            "MissingEndSquareBracket" => ("]", "Insert closing bracket at end of file"),
            _ => ("", ""),
        };
        if (delimiter.Length == 0)
            return null;

        var text = document.Text;
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" :
            !text.Contains('\n') && text.Contains('\r') ? "\r" : "\n";
        var newText = text.EndsWith('\n') || text.EndsWith('\r') ? delimiter + newline : newline + delimiter;
        if (text.Length + newText.Length > AnalysisProtocol.MaximumTextLength)
            return null;
        var eof = document.Range(text.Length, text.Length);
        var diagnosed = new Diagnostic(displayedRange, diagnostic.Code, diagnostic.Message);
        var action = new CodeAction(title, QuickFixKind, [diagnosed],
            new([new(new(value.TextDocument.Uri, document.Version), [new TextEdit(eof, newText)])]));
        return new(action, text + newText, document.Obsolete.Token);
    }

    private sealed record ClosingDelimiterFix(CodeAction Action, string Candidate, CancellationToken Obsolete);
}
