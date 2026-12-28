using System.Management.Automation.Language;
using System.Text;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

public static class PowerShellFormatting
{
    public static FormatResponse Format(string text, FormatOptions options)
    {
        if (StaticPowerShellParser.TryParse(text, out _, out var tokens, out var errors) is { } deferred)
            return options.OnType ? new(AnalysisProtocol.Version, []) : Failure(deferred.Message);
        if (errors.Length != 0)
            return new(AnalysisProtocol.Version, []);

        var edits = new List<FormatEdit>();
        int depth = 0, tokenIndex = 0, formattedLength = text.Length;
        Token? previous = null;
        for (int line = 0, start = 0; start < text.Length; line++)
        {
            int newline = text.AsSpan(start).IndexOfAny('\r', '\n');
            int end = newline < 0 ? text.Length : start + newline;
            int next = end == text.Length ? end : end + 1;
            if (next < text.Length && text[end] == '\r' && text[next] == '\n')
                next++;

            int content = SkipIndent(text, start, end);
            int indentDepth = depth;
            for (int i = tokenIndex, cursor = content; i < tokens.Length && cursor < end &&
                tokens[i].Extent.StartOffset == cursor && IsCloser(tokens[i].Kind); i++)
            {
                indentDepth--;
                cursor = SkipIndent(text, tokens[i].Extent.EndOffset, end);
            }

            bool protectedLine = previous is { } preceding &&
                (preceding.Extent.EndOffset > start || preceding.Kind == TokenKind.LineContinuation);
            if (content < end && !protectedLine &&
                (options.Ranges is null || options.Ranges.Any(range => range.First <= line && line <= range.Last)) &&
                (!options.OnType || tokenIndex < tokens.Length &&
                    tokens[tokenIndex] is { Kind: TokenKind.RCurly } brace && brace.Extent.StartOffset == content))
            {
                int count = Math.Max(0, indentDepth) * (options.InsertSpaces ? options.TabSize : 1);
                char whitespace = options.InsertSpaces ? ' ' : '\t';
                if (content - start != count || text.AsSpan(start, count).IndexOfAnyExcept(whitespace) >= 0)
                {
                    formattedLength += count - (content - start);
                    if (formattedLength > AnalysisProtocol.MaximumTextLength || edits.Count == AnalysisProtocol.MaximumFormatEdits)
                        return Failure("The formatted script would exceed the PowerShell formatting size limit.");
                    edits.Add(new(start, content, new string(whitespace, count)));
                }
            }

            while (tokenIndex < tokens.Length && tokens[tokenIndex].Extent.StartOffset < next)
            {
                previous = tokens[tokenIndex++];
                depth += previous.Kind switch
                {
                    TokenKind.LCurly or TokenKind.AtCurly or TokenKind.LParen or TokenKind.AtParen or TokenKind.DollarParen => 1,
                    var closer when IsCloser(closer) => -1,
                    _ => 0,
                };
            }
            start = next;
        }

        if (edits.Count == 0)
            return new(AnalysisProtocol.Version, []);

        // Verify that indentation does not alter a multiline value or other tokens.
        var formatted = new StringBuilder(formattedLength);
        int offset = 0;
        foreach (var edit in edits)
        {
            formatted.Append(text, offset, edit.Start - offset);
            formatted.Append(edit.NewText);
            offset = edit.End;
        }
        formatted.Append(text, offset, text.Length - offset);
        if (StaticPowerShellParser.TryParse(formatted.ToString(), out _, out var result, out var formatErrors) is { } validationDeferred)
            return Failure(validationDeferred.Message);
        if (formatErrors.Length != 0 || tokens.Length != result.Length ||
            !tokens.Zip(result).All(static pair => pair.First.Kind == pair.Second.Kind && pair.First.Text == pair.Second.Text))
            return Failure("Indentation would change PowerShell tokens; the script was not formatted.");

        return new(AnalysisProtocol.Version, edits.ToArray());
    }

    private static int SkipIndent(string text, int start, int end)
    {
        while (start < end && text[start] is ' ' or '\t')
            start++;
        return start;
    }

    private static bool IsCloser(TokenKind kind) => kind is TokenKind.RCurly or TokenKind.RParen;

    private static FormatResponse Failure(string message) => new(AnalysisProtocol.Version, [], message);
}
