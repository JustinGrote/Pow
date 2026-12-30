using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private const string FormattingTriggerCharacter = "}";
    private const int MaxOnTypeFormattingLength = 64 * 1024;

    [JsonRpcMethod("textDocument/formatting", UseSingleObjectParameterDeserialization = true)]
    public Task<TextEdit[]> FormatDocument(DocumentFormattingParams value, CancellationToken cancellationToken) =>
        FormatAsync(value.TextDocument, value.Options, null, cancellationToken);

    [JsonRpcMethod("textDocument/rangeFormatting", UseSingleObjectParameterDeserialization = true)]
    public Task<TextEdit[]> FormatRange(RangeFormattingParams value, CancellationToken cancellationToken) =>
        FormatAsync(value.TextDocument, value.Options, [value.Range], cancellationToken);

    [JsonRpcMethod("textDocument/rangesFormatting", UseSingleObjectParameterDeserialization = true)]
    public Task<TextEdit[]> FormatRanges(RangesFormattingParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (!multiRangeFormatting)
            throw new LocalRpcException("Multi-range formatting was not negotiated.") { ErrorCode = -32600 };
        if (value.Ranges is not { Length: > 0 and <= 64 })
            throw new LocalRpcException("Formatting requires between 1 and 64 ranges.") { ErrorCode = -32602 };
        return FormatAsync(value.TextDocument, value.Options, value.Ranges, cancellationToken);
    }

    [JsonRpcMethod("textDocument/onTypeFormatting", UseSingleObjectParameterDeserialization = true)]
    public Task<TextEdit[]> FormatOnType(OnTypeFormattingParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (!onTypeFormatting)
            return Task.FromResult<TextEdit[]>([]);
        if (value is not { Position: { } position, Ch.Length: > 0 })
            throw new LocalRpcException("On-type formatting requires a position and trigger character.") { ErrorCode = -32602 };

        var (snapshot, obsolete) = CaptureFormattingSnapshot(value.TextDocument, value.Options);
        int offset = RequestOffset(snapshot, position);
        if (value.Ch != FormattingTriggerCharacter || snapshot.Text.Length > MaxOnTypeFormattingLength)
            return Task.FromResult<TextEdit[]>([]);

        int start = snapshot.LineStart(position.Line);
        // A leading brace and its indentation must occupy one unit per character in every supported encoding.
        if (offset <= start || offset - start != position.Character || snapshot.Text[offset - 1] != '}' ||
            snapshot.Text.AsSpan(start, offset - start - 1).IndexOfAnyExcept(' ', '\t') >= 0)
            return Task.FromResult<TextEdit[]>([]);

        return FormatSnapshotAsync(snapshot, obsolete,
            new(value.Options.TabSize, value.Options.InsertSpaces, [new(position.Line, position.Line)], OnType: true),
            cancellationToken);
    }

    private (TextSnapshot Snapshot, CancellationToken Obsolete) CaptureFormattingSnapshot(
        TextDocumentIdentifier document, FormattingOptions options)
    {
        if (options is not { TabSize: >= 1 and <= 16 })
            throw new LocalRpcException("Formatting requires a tab size between 1 and 16.") { ErrorCode = -32602 };

        lock (documents)
        {
            if (document?.Uri is not { Length: > 0 } uri || !documents.TryGetValue(uri, out var snapshot))
                throw new LocalRpcException("The PowerShell buffer is not open.") { ErrorCode = -32602 };
            return (snapshot, snapshot.Obsolete.Token);
        }
    }

    private Task<TextEdit[]> FormatAsync(TextDocumentIdentifier document, FormattingOptions options,
        LspRange[]? ranges, CancellationToken cancellationToken)
    {
        EnsureRunning();
        var (snapshot, obsolete) = CaptureFormattingSnapshot(document, options);

        FormatLineRange[]? lines = null;
        if (ranges is not null)
        {
            var selected = new List<FormatLineRange>();
            foreach (var range in ranges)
            {
                int start = RequestOffset(snapshot, range.Start);
                int end = RequestOffset(snapshot, range.End);
                if (end < start)
                    throw new LocalRpcException("The formatting range ends before it starts.") { ErrorCode = -32602 };
                if (start != end)
                    selected.Add(new(range.Start.Line, range.End.Line - (range.End.Character == 0 ? 1 : 0)));
            }
            if (selected.Count == 0)
                return Task.FromResult<TextEdit[]>([]);
            lines = selected.ToArray();
        }

        return FormatSnapshotAsync(snapshot, obsolete, new(options.TabSize, options.InsertSpaces, lines), cancellationToken);
    }

    private async Task<TextEdit[]> FormatSnapshotAsync(TextSnapshot snapshot, CancellationToken obsolete,
        FormatOptions arguments, CancellationToken cancellationToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, obsolete);
        try
        {
            string? path;
            string? preset;
            lock (documents)
            {
                path = documents.FirstOrDefault(item => ReferenceEquals(item.Value, snapshot)).Key is { } uri ? LocalPath(uri) : null;
                preset = formattingPreset;
            }
            arguments = arguments with { Path = path, Configuration = CaptureSpecterConfiguration().ForFile(path), Preset = preset };
            var response = await worker.ExchangeAsync(
                (stream, token) => AnalysisProtocol.SendFormattingRequestAsync(stream, snapshot.Text, arguments, token),
                AnalysisProtocol.ReceiveFormattingResponseAsync, waiting.Token);
            lock (documents)
            {
                waiting.Token.ThrowIfCancellationRequested();
                if (response.Error is { } error)
                    throw new LocalRpcException(error) { ErrorCode = -32803 };

                int previousEnd = 0;
                var edits = new List<TextEdit>(response.Edits.Length);
                foreach (var edit in response.Edits)
                {
                    if (edit.Start < previousEnd || edit.End < edit.Start || edit.End > snapshot.Text.Length ||
                        edit.NewText is null)
                        throw new InvalidDataException("PowerShell returned an invalid formatting edit.");
                    previousEnd = edit.End;
                    edits.Add(new(snapshot.Range(edit.Start, edit.End), edit.NewText));
                }
                return edits.ToArray();
            }
        }
        catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
        {
            throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
        }
    }
}
