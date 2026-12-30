using PowerShellLsp.Worker;

internal sealed class TextSnapshot(int version, string text, PositionEncoding encoding = PositionEncoding.Utf16)
{
    private readonly int[] lines = GetLineStarts(text);
    private readonly PositionMap? positionMap = PositionMap.Create(text, encoding);
    private PositionEncoding Encoding => encoding;
    internal int Version => version;
    internal Guid DiagnosticSnapshotId { get; } = Guid.NewGuid();
    internal string Text => text;
    internal CancellationTokenSource Obsolete { get; } = new();
    internal Task<AnalysisResponse>? Analysis { get; set; }
    internal Task<RuleFinding[]>? Rules { get; set; }
    internal string? RuleConfigurationKey { get; set; }
    internal DiagnosticReport? Diagnostics { get; set; }
    internal SemanticTokenResult? Tokens { get; private set; }
    internal SemanticTokenResult? PreviousTokens { get; private set; }
    private Highlight[]? tokenSource;
    internal Highlight[]? FastHighlights { get; set; }
    internal Task? TokenRefresh { get; set; }
    internal Guid? CompletionId { get; set; }

    internal static TextSnapshot Apply(TextSnapshot document, int version, TextDocumentChange[] changes)
    {
        if (version <= document.Version)
            throw new ArgumentException("Expected a newer document version.");

        var text = document.Text;
        int[]? starts = document.lines;
        var map = document.positionMap;
        foreach (var change in changes)
        {
            if (change.Range is null)
            {
                text = change.Text;
            }
            else
            {
                if (starts is null)
                {
                    starts = GetLineStarts(text);
                    map = PositionMap.Create(text, document.Encoding);
                }
                int start = GetOffset(text, starts, map, change.Range.Start);
                int end = GetOffset(text, starts, map, change.Range.End);
                if (end < start)
                    throw new ArgumentException("Change range ends before it starts.");

                text = string.Concat(text.AsSpan(0, start), change.Text, text.AsSpan(end));
            }

            if (text.Length > AnalysisProtocol.MaximumTextLength)
                throw new ArgumentException("Document exceeds the analysis size limit.");
            starts = null;
        }

        return new(version, text, document.Encoding) { PreviousTokens = document.Tokens ?? document.PreviousTokens };
    }

    internal LspRange Range(int start, int end) => new(PositionAt(start), PositionAt(end));
    internal int OffsetAt(Position position) => GetOffset(text, lines, positionMap, position);
    internal int LineStart(int line) => lines[line];
    internal int LineCount => lines.Length;
    internal int LineEnd(int line) => GetLineEnd(text, lines, line);

    internal int LineAt(int offset)
    {
        var line = Array.BinarySearch(lines, offset);
        return line < 0 ? Math.Max(0, ~line - 1) : line;
    }

    /// <summary>Gets the full-document tokens, keeping the result ID while the encoded data is unchanged.</summary>
    internal SemanticTokenResult GetTokens(Highlight[] highlights)
    {
        if (highlights != tokenSource)
        {
            var data = EncodeHighlights(highlights);
            if (Tokens is null || !data.AsSpan().SequenceEqual(Tokens.Data))
            {
                PreviousTokens = Tokens ?? PreviousTokens;
                Tokens = new(data, Guid.NewGuid().ToString("N"));
            }
            tokenSource = highlights;
        }
        return Tokens!;
    }

    internal int[] EncodeHighlights(Highlight[] highlights, int from = 0, int to = int.MaxValue)
    {
        to = Math.Min(to, text.Length);
        var data = new List<int>();
        int previousLine = 0;
        int previousColumn = 0;
        foreach (var token in highlights)
        {
            int start = Math.Max(from, token.Start);
            int end = Math.Min(to, token.End);
            if (start >= end)
                continue;

            for (int line = LineAt(start); line < lines.Length && lines[line] < end; line++)
            {
                int first = Math.Max(start, lines[line]);
                int last = Math.Min(GetLineEnd(text, lines, line), end);
                if (first >= last)
                    continue;

                int column = GetColumn(line, first);
                int length = positionMap is null ? last - first : GetColumn(line, last) - column;
                if (length <= 0)
                    continue;

                data.AddRange([line - previousLine, line == previousLine ? column - previousColumn : column, length, (int)token.Kind, 0]);
                previousLine = line;
                previousColumn = column;
            }
        }

        return [.. data];
    }

    private Position PositionAt(int offset)
    {
        offset = Math.Clamp(offset, 0, text.Length);
        int line = LineAt(offset);
        return new(line, GetColumn(line, Math.Min(offset, GetLineEnd(text, lines, line))));
    }

    private int GetColumn(int line, int offset) => positionMap is null
        ? offset - lines[line]
        : positionMap.ToEncoded(offset) - positionMap.ToEncoded(lines[line]);

    private static int GetOffset(string text, int[] starts, PositionMap? map, Position position)
    {
        if ((uint)position.Line >= (uint)starts.Length || position.Character < 0)
            throw new ArgumentException("Position is outside the document.");

        int start = starts[position.Line];
        int end = GetLineEnd(text, starts, position.Line);
        if (map is null)
            return start + Math.Min(end - start, position.Character);

        int encodedStart = map.ToEncoded(start);
        int encodedEnd = map.ToEncoded(end);
        return map.ToUtf16(encodedStart + Math.Min(encodedEnd - encodedStart, position.Character));
    }

    private static int GetLineEnd(string text, int[] starts, int line)
    {
        if (line == starts.Length - 1)
            return text.Length;

        int end = starts[line + 1] - 1;
        return end > starts[line] && text[end] == '\n' && text[end - 1] == '\r' ? end - 1 : end;
    }

    private static int[] GetLineStarts(string value)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] is not ('\r' or '\n'))
                continue;

            if (value[i] == '\r' && i + 1 < value.Length && value[i + 1] == '\n')
                i++;
            starts.Add(i + 1);
        }

        return [.. starts];
    }
}
