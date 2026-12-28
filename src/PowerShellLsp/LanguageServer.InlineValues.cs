using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    // shortcut: show only the first 32 distinct lookups on the stopped line; revisit if clients need more.
    private const int MaxInlineValues = 32;

    [JsonRpcMethod("textDocument/inlineValue", UseSingleObjectParameterDeserialization = true)]
    public Task<InlineValueVariableLookup[]> InlineValues(InlineValueParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (!inlineValues)
            return Task.FromResult<InlineValueVariableLookup[]>([]);
        if (value is not { TextDocument.Uri.Length: > 0, Range: { Start: { } start, End: { } end },
            Context.StoppedLocation.Start: { Line: >= 0 } stopped })
            throw new LocalRpcException("An inline value request requires a document, viewport, and stopped location.") { ErrorCode = -32602 };

        return WithAnalysisAsync<InlineValueVariableLookup[]>(new(value.TextDocument), (document, result) =>
        {
            int first = RequestOffset(document, start), last = RequestOffset(document, end);
            if (first > last)
                throw new LocalRpcException("The PowerShell inline value range is reversed.") { ErrorCode = -32602 };
            if (result.Diagnostics.Length > 0 || stopped.Line < start.Line || stopped.Line > end.Line)
                return [];
            first = Math.Max(first, document.LineStart(stopped.Line));
            last = Math.Min(last, document.LineEnd(stopped.Line));
            if (first >= last)
                return [];

            var lookups = new List<InlineValueVariableLookup>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var token in result.Highlights)
            {
                if (token.Start >= last)
                    break;
                if (token.Kind != HighlightKind.Variable || token.Start < first || token.End > last || token.End - token.Start < 2)
                    continue;

                var text = document.Text.AsSpan(token.Start, token.End - token.Start);
                if (text[0] != '$' || !(char.IsAsciiLetter(text[1]) || text[1] == '_') ||
                    !IsSimpleVariableTail(text[2..]))
                    continue;

                string name = text[1..].ToString();
                if (names.Add(name))
                {
                    lookups.Add(new(document.Range(token.Start, token.End), name, CaseSensitiveLookup: false));
                    if (lookups.Count == MaxInlineValues)
                        break;
                }
            }
            return lookups.ToArray();
        }, cancellationToken);
    }

    private static bool IsSimpleVariableTail(ReadOnlySpan<char> tail)
    {
        foreach (char character in tail)
            if (!char.IsAsciiLetterOrDigit(character) && character != '_')
                return false;
        return true;
    }
}
