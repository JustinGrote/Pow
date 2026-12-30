using System.Buffers;
using System.Text.Json;
using PolyType;
using PowerShellLsp.Worker;
using StreamJsonRpc;

[GenerateShape(IncludeMethods = MethodShapeFlags.PublicInstance)]
internal sealed partial class LanguageServer(PowerShellWorker worker, IsolatedCompletionClient isolatedCompletion, PowerShellWorker ruleWorker,
    Func<PublishDiagnosticsParams, Task> publishDiagnostics, Func<JsonElement, WorkDoneProgressValue, Task> sendProgress,
    Func<string, LspRange?, bool, CancellationToken, Task<ShowDocumentResult>> showDocument, TerminalEditorServer terminalEditor,
    SharedTerminalCompletion sharedTerminal, Func<Task> refreshSemanticTokens, Func<Task> refreshDiagnostics,
    Func<string, Dictionary<string, object?>, CancellationToken, Task<JsonElement>> clientRequest,
    Func<string, Dictionary<string, object?>, Task> clientNotify)
{
    private const int DefaultTerminalTimeoutSeconds = 5;
    private const int MaxOpenDocuments = 128;
    private const int MaxWorkspaceFolders = 16;
    private static readonly DiagnosticMessage.Markup StaticParseDeferredMarkup = new(new("markdown",
        "**Static analysis was skipped.** This buffer may contain `using module`, `using assembly`, or a DSC `configuration` directive that PowerShell resolves during parsing."));
    private readonly TaskCompletionSource<int> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, TextSnapshot> documents = new(StringComparer.Ordinal);
    private readonly HashSet<string> workspaceFolders = new(WorkspaceSymbolIndex.PathComparer);
    private WorkspaceSymbolIndex? workspaceIndex;
    private CancellationTokenSource? obsoleteWorkspace;
    private PositionEncoding positionEncoding;
    private CompletionMode? completionMode;
    private bool pushDiagnostics;
    private bool includeDiagnosticVersion;
    private bool markupDiagnosticMessages;
    private RenameOptions? renameOptions;
    private bool multiRangeFormatting;
    private bool onTypeFormatting;
    private bool noActiveSignatureParameter;
    private bool hierarchicalDocumentSymbols;
    private bool semanticLabels;
    private bool semanticTokenRefresh;
    private bool diagnosticRefresh;
    private bool semanticParser = true;
    private bool collapsedFoldingText;
    private int foldingRangeLimit = int.MaxValue;
    private bool canShowDocuments;
    private bool codeLenses;
    private bool referenceLenses;
    private bool showReferencesCommand;
    private bool inlineCompletions;
    private bool inlineValues;
    private bool completionEditRangeDefault;
    private bool completionDataMerge;
    private bool completionDocumentationResolve;
    private int state;

    internal Task<int> Exited => exit.Task;

    [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
    public InitializeResult Initialize(InitializeParams value)
    {
        ArgumentNullException.ThrowIfNull(value.Capabilities);
        if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
            throw new LocalRpcException("Server has already initialized.") { ErrorCode = -32600 };

        positionEncoding = PositionEncodings.Select(value.Capabilities.General?.PositionEncodings);
        var diagnostic = value.Capabilities.TextDocument?.Diagnostic;
        pushDiagnostics = diagnostic is null;
        markupDiagnosticMessages = diagnostic?.MarkupMessageSupport == true;
        // Workspace diagnostics are on unless the client opts out to analyze only open files.
        if (!pushDiagnostics && value.Capabilities.Workspace?.Diagnostics is not null &&
            !(value.InitializationOptions.ValueKind == JsonValueKind.Object &&
              value.InitializationOptions.TryGetProperty("workspaceDiagnostics", out var optIn) &&
              optIn.ValueKind == JsonValueKind.False))
            workspaceDiagnosticState = new();
        includeDiagnosticVersion = value.Capabilities.TextDocument?.PublishDiagnostics?.VersionSupport == true;
        canShowDocuments = value.Capabilities.Window?.ShowDocument?.Support == true;
        codeLenses = value.Capabilities.TextDocument?.CodeLens is not null && canShowDocuments;
        InitializeTerminalEditor(value.Capabilities);
        referenceLenses = codeLenses &&
            value.Capabilities.TextDocument?.CodeLens?.ResolveSupport?.Properties?.Contains("command", StringComparer.Ordinal) == true;
        showReferencesCommand = referenceLenses && value.InitializationOptions.ValueKind == JsonValueKind.Object &&
            value.InitializationOptions.TryGetProperty("showReferencesCommand", out var references) &&
            references.ValueKind == JsonValueKind.True;
        bool versionedEdits = value.Capabilities.Workspace?.WorkspaceEdit?.DocumentChanges == true;
        var codeActionOptions = InitializeCodeActions(value.Capabilities, versionedEdits);
        string[] commands = (codeLenses, commentHelpDocumentation) switch
        {
            (true, true) => [ShowFirstCall, ShowCommentHelpDocumentation],
            (true, false) => [ShowFirstCall],
            (false, true) => [ShowCommentHelpDocumentation],
            _ => [],
        };
        renameOptions = value.Capabilities.TextDocument?.Rename is { } rename && versionedEdits
            ? new(rename.PrepareSupport) : null;
        multiRangeFormatting = value.Capabilities.TextDocument?.RangeFormatting?.RangesSupport == true;
        onTypeFormatting = value.Capabilities.TextDocument?.OnTypeFormatting is not null;
        markdownHover = value.Capabilities.TextDocument?.Hover?.ContentFormat?.Contains("markdown", StringComparer.Ordinal) == true;
        noActiveSignatureParameter =
            value.Capabilities.TextDocument?.SignatureHelp?.SignatureInformation?.NoActiveParameterSupport == true;
        hierarchicalDocumentSymbols = value.Capabilities.TextDocument?.DocumentSymbol?.HierarchicalDocumentSymbolSupport == true;
        semanticLabels = value.Capabilities.TextDocument?.SemanticTokens?.TokenTypes?.Contains("label", StringComparer.Ordinal) == true;
        semanticTokenRefresh = value.Capabilities.Workspace?.SemanticTokens?.RefreshSupport == true;
        semanticParser = SemanticParserSetting(value.InitializationOptions) ?? true;
        ApplySpecterSetting(value.InitializationOptions);
        // Set after the initial settings, which must not send a request during initialize.
        diagnosticRefresh = !pushDiagnostics && value.Capabilities.Workspace?.Diagnostics?.RefreshSupport == true;
        var folding = value.Capabilities.TextDocument?.FoldingRange;
        collapsedFoldingText = folding?.FoldingRange?.CollapsedText == true;
        if (folding?.RangeLimit is { } limit)
            foldingRangeLimit = (int)Math.Min(limit, (uint)int.MaxValue);
        inlineCompletions = value.Capabilities.TextDocument?.InlineCompletion is not null;
        inlineValues = value.Capabilities.TextDocument?.InlineValue is not null;
        var completion = value.Capabilities.TextDocument?.Completion;
        var completionList = completion?.CompletionList;
        completionEditRangeDefault = completionList?.ItemDefaults?.Contains("editRange", StringComparer.Ordinal) == true;
        completionDataMerge = completionEditRangeDefault && completionList?.ApplyKindSupport == true &&
            completionList.ItemDefaults?.Contains("data", StringComparer.Ordinal) == true;
        var completionResolveProperties = completion?.CompletionItem?.ResolveSupport?.Properties;
        completionDocumentationResolve = completionResolveProperties?.Contains("documentation", StringComparer.Ordinal) == true;
        fileRename = versionedEdits && value.Capabilities.Workspace?.FileOperations?.WillRename == true;
        // Keep the legacy advertisement shape; a supplied token doesn't require the window capability.
        bool advertiseProgress = value.Capabilities.Window?.WorkDoneProgress == true;
        sharedTerminal.ProgressSupported = advertiseProgress;
        sharedTerminal.TimeoutNotificationSupported = value.InitializationOptions.ValueKind == JsonValueKind.Object &&
            value.InitializationOptions.TryGetProperty("runspaceTimeoutNotification", out var notifies) &&
            notifies.ValueKind == JsonValueKind.True;
        lock (documents)
        {
            foreach (var folder in value.WorkspaceFolders ?? (value.RootUri is { } root ? [new(root)] : []))
                AddWorkspaceFolder(folder.Uri);
        }
        return new(new(PositionEncodings.Name(positionEncoding), 2, true, true,
            pushDiagnostics ? null : new(false, workspaceDiagnosticState is not null, advertiseProgress ? true : null),
            new(new(Enum.GetValues<HighlightKind>().Where(kind => semanticLabels || kind != HighlightKind.Label)
                    .Select(static kind => kind.ToString().ToLowerInvariant()).ToArray(), []),
                Range: true, Full: new(Delta: true)),
            DefinitionProvider: NavigationOptions(advertiseProgress), ReferencesProvider: NavigationOptions(advertiseProgress), DocumentHighlightProvider: true, HoverProvider: true,
            SelectionRangeProvider: true, CompletionProvider: new(completionDocumentationResolve, [".", "$", ":", "-", "[", "/", "\\"]),
            CodeActionProvider: codeActionOptions, DocumentLinkProvider: new(),
            SignatureHelpProvider: new(), WorkspaceSymbolProvider: advertiseProgress
                ? JsonSerializer.SerializeToElement(new WorkspaceSymbolOptions(true), LspJson.Default.WorkspaceSymbolOptions)
                : JsonSerializer.SerializeToElement(true, LspJson.Default.Boolean), RenameProvider: renameOptions,
            Workspace: new(new(), fileRename ? new(new([new("file", new("**/*.ps1", "file", new(true)))])) : null),
            DocumentFormattingProvider: true, DocumentRangeFormattingProvider: new(multiRangeFormatting),
            DocumentOnTypeFormattingProvider: onTypeFormatting ? new(FormattingTriggerCharacter) : null,
            TypeDefinitionProvider: true, ImplementationProvider: true, TypeHierarchyProvider: true, InlayHintProvider: true,
            DeclarationProvider: true, CallHierarchyProvider: true,
            CodeLensProvider: codeLenses ? new(referenceLenses) : null,
            ExecuteCommandProvider: commands.Length > 0 ? new(commands) : null,
            InlineCompletionProvider: inlineCompletions ? true : null,
            InlineValueProvider: inlineValues ? true : null),
            new("Pow"));
    }

    private static JsonElement NavigationOptions(bool workDoneProgress) => workDoneProgress
        ? JsonSerializer.SerializeToElement(new WorkDoneProgressOptions(true), LspJson.Default.WorkDoneProgressOptions)
        : JsonSerializer.SerializeToElement(true, LspJson.Default.Boolean);

    [JsonRpcMethod("initialized", UseSingleObjectParameterDeserialization = true)]
    public void Initialized(InitializedParams _) { }

    [JsonRpcMethod("shutdown")]
    public object? Shutdown()
    {
        if (Interlocked.CompareExchange(ref state, 2, 1) != 1)
            throw new LocalRpcException("Server is not running.") { ErrorCode = -32600 };

        terminalEditor.Dispose();
        sharedTerminal.Reset();
        lock (documents)
        {
            foreach (var document in documents.Values)
                Invalidate(document);
            documents.Clear();
            InvalidateWorkspace();
        }

        return null;
    }

    [JsonRpcMethod("exit")]
    public void Exit() => exit.TrySetResult(Volatile.Read(ref state) == 2 ? 0 : 1);

    [JsonRpcMethod("textDocument/didOpen", UseSingleObjectParameterDeserialization = true)]
    public void DidOpen(DidOpenParams value)
    {
        EnsureRunning();
        var item = value.TextDocument;
        lock (documents)
        {
            if (item.Text.Length > AnalysisProtocol.MaximumTextLength || documents.Count >= MaxOpenDocuments ||
                documents.ContainsKey(item.Uri))
            {
                Console.Error.WriteLine("Did not open PowerShell buffer: size/count limit reached or the buffer is already open.");
                return;
            }

            var snapshot = new TextSnapshot(item.Version, item.Text, positionEncoding);
            documents.Add(item.Uri, snapshot);
            InvalidateWorkspace();
            if (pushDiagnostics)
                _ = PublishSnapshotDiagnosticsAsync(item.Uri, snapshot);
        }
    }

    [JsonRpcMethod("textDocument/didChange", UseSingleObjectParameterDeserialization = true)]
    public void DidChange(DidChangeParams value)
    {
        EnsureRunning();
        lock (documents)
        {
            var (uri, version) = value.TextDocument;
            if (!documents.TryGetValue(uri, out var document) || version <= document.Version)
            {
                Console.Error.WriteLine("Ignored change for a closed buffer or stale document version.");
                return;
            }

            try
            {
                var snapshot = TextSnapshot.Apply(document, version, value.ContentChanges);
                documents[uri] = snapshot;
                if (pushDiagnostics)
                    _ = PublishSnapshotDiagnosticsAsync(uri, snapshot);
            }
            catch (ArgumentException ex)
            {
                documents.Remove(uri);
                Console.Error.WriteLine($"Dropped invalid buffer snapshot: {ex.Message}");
                if (pushDiagnostics)
                    _ = PublishDiagnosticsAsync(new(uri, []));
            }
            finally
            {
                Invalidate(document);
                InvalidateWorkspace();
            }
        }
    }

    [JsonRpcMethod("textDocument/didClose", UseSingleObjectParameterDeserialization = true)]
    public void DidClose(DidCloseParams value)
    {
        EnsureRunning();
        sharedTerminal.Reset(value.TextDocument.Uri);
        lock (documents)
        {
            if (documents.Remove(value.TextDocument.Uri, out var document))
            {
                Invalidate(document);
                InvalidateWorkspace();
                if (pushDiagnostics)
                    _ = PublishDiagnosticsAsync(new(value.TextDocument.Uri, []));
            }
        }
    }

    [JsonRpcMethod("textDocument/diagnostic", UseSingleObjectParameterDeserialization = true)]
    public async Task<DiagnosticReport> Diagnostics(DocumentDiagnosticParams value, CancellationToken cancellationToken)
    {
        var path = LocalPath(value.TextDocument.Uri);
        var (document, result, rules, obsolete) = await WithAnalysisAsync(new(value.TextDocument), (document, result) =>
            (document, result, AnalyzeRules(document, path, document.Obsolete.Token), document.Obsolete.Token),
            cancellationToken, value.WorkDoneToken);
        try
        {
            var findings = await rules.WaitAsync(cancellationToken);
            lock (documents)
            {
                if (obsolete.IsCancellationRequested)
                    throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
                // A runspace-rule setting change replaced the rule results this request waited for.
                if (document.Rules != rules)
                    throw new LocalRpcException("PowerShell rule settings changed.")
                    {
                        ErrorCode = -32802,
                        ErrorData = new DiagnosticCancellationData(true),
                    };
                var report = GetDocumentDiagnosticReport(document, result, findings);
                return report.ResultId == value.PreviousResultId ? new("unchanged", report.ResultId, null) : report;
            }
        }
        catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
        {
            throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
        }
    }

    private DiagnosticReport GetDocumentDiagnosticReport(TextSnapshot document, AnalysisResponse result, RuleFinding[] rules) =>
        document.Diagnostics ??= new("full", Guid.NewGuid().ToString("N"), GetDiagnostics(document, result, rules, markupDiagnosticMessages));

    private static Diagnostic[] GetDiagnostics(TextSnapshot document, AnalysisResponse result, RuleFinding[] rules, bool markupMessages) =>
        result.Diagnostics.Select(d => d.Code == AnalysisProtocol.StaticParseDeferredCode
            ? new Diagnostic(document.Range(d.Start, d.End), d.Code, markupMessages ? StaticParseDeferredMarkup : d.Message,
                Severity: 3, Source: "Pow")
            : new Diagnostic(document.Range(d.Start, d.End), d.Code, d.Message))
        .Concat(rules.Select(f => GetRuleDiagnostic(document, f)))
        .ToArray();

    private static Diagnostic GetRuleDiagnostic(TextSnapshot document, RuleFinding finding)
    {
        var node = finding.AstNode is { } ast && ast.End <= document.Text.Length
            ? new DiagnosticAstReference(ast.Kind, document.Range(ast.Start, ast.End)) : null;
        var corrections = finding.Corrections.Where(edit => edit.End <= document.Text.Length)
            .Select(edit => new DiagnosticCorrection(edit.Title, document.Range(edit.Start, edit.End), edit.NewText, edit.SnippetText))
            .ToArray();
        return new(document.Range(finding.Start, finding.End), finding.Code, finding.Message, finding.Severity, "Specter",
            new(document.DiagnosticSnapshotId, node, corrections));
    }

    private async ValueTask<WorkDoneProgress> BeginWorkDoneProgressAsync(JsonElement token, string title)
    {
        if (token.ValueKind == JsonValueKind.Undefined)
            return default;
        if (token.ValueKind != JsonValueKind.String &&
            !(token.ValueKind == JsonValueKind.Number && token.TryGetInt32(out _)))
            throw new LocalRpcException("A work-done progress token must be a string or integer.") { ErrorCode = -32602 };

        return await TrySendProgressAsync(token, new("begin", title)) ? new(this, token) : default;
    }

    private async ValueTask<bool> TrySendProgressAsync(JsonElement token, WorkDoneProgressValue value)
    {
        try
        {
            await sendProgress(token, value);
            return true;
        }
        catch (Exception ex) when (ex is ConnectionLostException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Could not send PowerShell progress ({ex.GetType().Name}).");
            return false;
        }
    }

    private readonly record struct WorkDoneProgress(LanguageServer? Server, JsonElement Token)
    {
        public async ValueTask DisposeAsync()
        {
            // End uses the connection lifetime, not the cancelled request's token.
            if (Server is not null)
                await Server.TrySendProgressAsync(Token, new("end"));
        }
    }

    private async Task PublishSnapshotDiagnosticsAsync(string uri, TextSnapshot snapshot)
    {
        var obsolete = snapshot.Obsolete.Token;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), obsolete);
            Task<AnalysisResponse> analysis;
            lock (documents)
            {
                if (obsolete.IsCancellationRequested)
                    return;
                analysis = Analyze(snapshot, obsolete);
            }

            var result = await analysis.WaitAsync(obsolete);
            Task<RuleFinding[]> rules;
            lock (documents)
            {
                if (obsolete.IsCancellationRequested)
                    return;
                rules = AnalyzeRules(snapshot, LocalPath(uri), obsolete);
            }
            var diagnostics = GetDiagnostics(snapshot, result, await rules.WaitAsync(obsolete), markupMessages: false);
            Task sending;
            lock (documents)
            {
                // A runspace-rule setting change already started a newer publish.
                if (obsolete.IsCancellationRequested || snapshot.Rules != rules)
                    return;
                sending = PublishDiagnosticsAsync(new(uri, diagnostics, includeDiagnosticVersion ? snapshot.Version : null));
            }
            await sending;
        }
        catch (OperationCanceledException) when (obsolete.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or
                                   System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.Error.WriteLine($"PowerShell diagnostics failed ({ex.GetType().Name}).");
        }
    }

    private async Task PublishDiagnosticsAsync(PublishDiagnosticsParams value)
    {
        try
        {
            await publishDiagnostics(value);
        }
        catch (Exception ex) when (ex is ConnectionLostException or IOException or ObjectDisposedException)
        {
            Console.Error.WriteLine($"Could not publish PowerShell diagnostics ({ex.GetType().Name}).");
        }
    }

    [JsonRpcMethod("textDocument/documentSymbol", UseSingleObjectParameterDeserialization = true)]
    public Task<object> Symbols(DocumentParams value, CancellationToken cancellationToken) =>
        WithAnalysisAsync<object>(value, (document, result) => hierarchicalDocumentSymbols
            ? GetDocumentSymbols(document, result)
            : WorkspaceSymbolIndex.GetSymbols(value.TextDocument.Uri, document, result).ToArray(), cancellationToken);

    private static DocumentSymbol[] GetDocumentSymbols(TextSnapshot document, AnalysisResponse result)
    {
        var symbols = new List<OutlineEntry>();
        foreach (var function in result.Functions)
        {
            if (function.IsMember)
                continue;
            var range = document.Range(function.Start, function.End);
            var selection = function.NameStart is { } start && function.NameEnd is { } end ? document.Range(start, end) : range;
            symbols.Add(new(function.Start, function.End, new(function.Name, 12, range, selection)));
        }

        if (result.TypeInfo is { } types)
            foreach (var type in types.Definitions)
            {
                symbols.Add(new(type.Start, type.End,
                    new(type.Name, WorkspaceSymbolIndex.TypeKind(type), document.Range(type.Start, type.End),
                        document.Range(type.NameStart, type.NameEnd))));
                foreach (var member in type.Members ?? [])
                {
                    int kind = member.Kind switch
                    {
                        TypeMemberKind.Method => 6,
                        TypeMemberKind.Property => 7,
                        TypeMemberKind.Constructor => 9,
                        TypeMemberKind.EnumMember => 22,
                        _ => throw new InvalidDataException("Invalid PowerShell type member kind."),
                    };
                    symbols.Add(new(member.Start, member.End, new(member.Name, kind,
                        document.Range(member.Start, member.End), document.Range(member.NameStart, member.NameEnd))));
                }
            }

        foreach (var symbol in result.Outline ?? [])
            symbols.Add(new(symbol.Start, symbol.End, new(symbol.Name, symbol.Kind switch
            {
                OutlineSymbolKind.Variable => 13,
                OutlineSymbolKind.DataKey => 20,
                _ => throw new InvalidDataException("Invalid PowerShell outline symbol kind."),
            }, document.Range(symbol.Start, symbol.End), document.Range(symbol.NameStart, symbol.NameEnd))));

        var crossings = new DeclarationCrossings(symbols);
        foreach (var region in CommentRegions(document, result.Highlights))
        {
            // Unnamed regions only fold; a region crossing a declaration boundary cannot nest cleanly.
            if (region.Label is null || crossings.Crosses(region.Start, region.End))
                continue;
            symbols.Add(new(region.Start, region.End, new(region.Label, 3,
                document.Range(region.Start, region.End), document.Range(region.Start, region.MarkerEnd))));
        }

        return NestDocumentSymbols(symbols);
    }

    private static DocumentSymbol[] NestDocumentSymbols(List<OutlineEntry> entries)
    {
        // Each nested symbol adds an object and an array to the RPC formatter's JSON depth.
        const int maxOutlineDepth = 24;
        // A start-offset sweep sees enclosing declarations first, including those sharing a start.
        var sourceOrder = Enumerable.Range(0, entries.Count)
            .OrderBy(i => entries[i].Start).ThenByDescending(i => entries[i].End).ToArray();
        var parents = new int[entries.Count];
        var depths = new byte[entries.Count];
        var ancestors = new Stack<int>();
        foreach (int i in sourceOrder)
        {
            while (ancestors.TryPeek(out int enclosing) && !entries[enclosing].Contains(entries[i]))
                ancestors.Pop();
            int parent = ancestors.TryPeek(out int nearest) ? nearest : -1;
            if (parent >= 0 && depths[parent] == maxOutlineDepth)
                parent = parents[parent];
            parents[i] = parent;
            depths[i] = parent < 0 ? (byte)1 : (byte)(depths[parent] + 1);
            ancestors.Push(i);
        }

        var roots = new List<int>();
        var children = new List<int>?[entries.Count];
        for (int i = 0; i < entries.Count; i++)
            if (parents[i] is int parent and >= 0)
                (children[parent] ??= []).Add(i);
            else
                roots.Add(i);

        var symbols = new DocumentSymbol[entries.Count];
        for (int i = sourceOrder.Length - 1; i >= 0; i--)
        {
            int index = sourceOrder[i];
            var symbol = entries[index].Symbol;
            symbols[index] = children[index] is { } nested
                ? symbol with { Children = nested.Select(child => symbols[child]).ToArray() }
                : symbol;
        }
        return roots.Select(root => symbols[root]).ToArray();
    }

    private readonly record struct OutlineEntry(int Start, int End, DocumentSymbol Symbol)
    {
        public bool Contains(OutlineEntry other) =>
            Start <= other.Start && other.End <= End && (Start < other.Start || other.End < End);
    }

    /// <summary>
    /// Answers whether a range partially overlaps any declaration in logarithmic time, using declarations sorted
    /// by start and by end with sparse tables for the extreme opposite boundary in each sorted span.
    /// </summary>
    private sealed class DeclarationCrossings
    {
        private readonly int[] starts, ends;
        private readonly int[][] maxEndByStart, minStartByEnd;

        public DeclarationCrossings(List<OutlineEntry> declarations)
        {
            var byStart = declarations.OrderBy(static entry => entry.Start).ToArray();
            var byEnd = declarations.OrderBy(static entry => entry.End).ToArray();
            starts = byStart.Select(static entry => entry.Start).ToArray();
            ends = byEnd.Select(static entry => entry.End).ToArray();
            maxEndByStart = SparseTable(byStart.Select(static entry => entry.End).ToArray(), Math.Max);
            minStartByEnd = SparseTable(byEnd.Select(static entry => entry.Start).ToArray(), Math.Min);
        }

        public bool Crosses(int start, int end)
        {
            // A declaration starting inside the range but ending after it.
            int first = UpperBound(starts, start), last = LowerBound(starts, end);
            if (first < last && Query(maxEndByStart, first, last, Math.Max) > end)
                return true;
            // A declaration ending inside the range but starting before it.
            first = UpperBound(ends, start);
            last = LowerBound(ends, end);
            return first < last && Query(minStartByEnd, first, last, Math.Min) < start;
        }

        private static int[][] SparseTable(int[] values, Func<int, int, int> combine)
        {
            var levels = new List<int[]> { values };
            for (int width = 1; width * 2 <= values.Length; width *= 2)
            {
                var previous = levels[^1];
                var level = new int[values.Length - width * 2 + 1];
                for (int i = 0; i < level.Length; i++)
                    level[i] = combine(previous[i], previous[i + width]);
                levels.Add(level);
            }
            return [.. levels];
        }

        private static int Query(int[][] table, int first, int last, Func<int, int, int> combine)
        {
            int level = System.Numerics.BitOperations.Log2((uint)(last - first));
            return combine(table[level][first], table[level][last - (1 << level)]);
        }

        private static int LowerBound(int[] sorted, int target) => Bound(sorted, value => value < target);

        private static int UpperBound(int[] sorted, int target) => Bound(sorted, value => value <= target);

        // First index whose value fails the predicate, which must hold for a prefix of the sorted values.
        private static int Bound(int[] sorted, Func<int, bool> before)
        {
            int low = 0, high = sorted.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (before(sorted[middle]))
                    low = middle + 1;
                else
                    high = middle;
            }
            return low;
        }
    }

    [JsonRpcMethod("workspace/didChangeWorkspaceFolders", UseSingleObjectParameterDeserialization = true)]
    public void DidChangeWorkspaceFolders(WorkspaceFoldersParams value)
    {
        EnsureRunning();
        lock (documents)
        {
            foreach (var removed in value.Event.Removed)
                if (LocalPath(removed.Uri) is { } path)
                    workspaceFolders.Remove(Path.TrimEndingDirectorySeparator(path));
            foreach (var added in value.Event.Added)
                AddWorkspaceFolder(added.Uri);
            InvalidateWorkspace();
            workspaceDiagnosticState?.Discard();
        }
    }

    [JsonRpcMethod("workspace/didChangeConfiguration", UseSingleObjectParameterDeserialization = true)]
    public void DidChangeConfiguration(ConfigurationParams value)
    {
        EnsureRunning();
        ApplySpecterSetting(value.Settings);
        if (SemanticParserSetting(value.Settings) is not { } enabled || enabled == semanticParser)
            return;

        semanticParser = enabled;
        if (semanticTokenRefresh)
            _ = RefreshAfterConfigurationAsync();
    }

    private async Task RefreshDiagnosticsAsync()
    {
        try
        {
            await refreshDiagnostics();
        }
        catch (Exception ex) when (ex is IOException or ConnectionLostException or ObjectDisposedException or RemoteInvocationException)
        {
            Console.Error.WriteLine($"PowerShell diagnostic refresh failed ({ex.GetType().Name}).");
        }
    }

    private static bool? SemanticParserSetting(JsonElement settings) =>
        settings.ValueKind == JsonValueKind.Object &&
        settings.TryGetProperty("semanticHighlightingParser", out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private async Task RefreshAfterConfigurationAsync()
    {
        try
        {
            await refreshSemanticTokens();
        }
        catch (Exception ex) when (ex is IOException or ConnectionLostException or ObjectDisposedException or RemoteInvocationException)
        {
            Console.Error.WriteLine($"PowerShell semantic highlighting refresh failed ({ex.GetType().Name}).");
        }
    }

    [JsonRpcMethod("workspace/didChangeWatchedFiles", UseSingleObjectParameterDeserialization = true)]
    public void DidChangeWatchedFiles(WatchedFilesParams value)
    {
        EnsureRunning();
        var changed = value.Changes.Select(static change => LocalPath(change.Uri)).OfType<string>().ToArray();
        if (changed.Length == 0)
            return;

        lock (documents)
        {
            InvalidateWorkspace();
            workspaceIndex?.Invalidate(changed);
            bool configurationChanged = changed.Any(path => Path.GetFileName(path) is "specter.json" or "specter.psd1" or ".editorconfig" ||
                specterConfigurationPath is { Length: > 0 } configured && Path.GetFileName(configured) == Path.GetFileName(path));
            workspaceDiagnosticState?.Discard(configurationChanged ? null : changed);
            if (configurationChanged)
            {
                foreach (var document in documents.Values)
                {
                    document.Rules = null;
                    document.Diagnostics = null;
                }
                if (pushDiagnostics)
                    foreach (var (uri, document) in documents)
                        _ = PublishSnapshotDiagnosticsAsync(uri, document);
                if (diagnosticRefresh)
                    _ = RefreshDiagnosticsAsync();
            }
        }
    }

    [JsonRpcMethod("workspace/symbol", UseSingleObjectParameterDeserialization = true)]
    public async Task<SymbolInformation[]> WorkspaceSymbols(WorkspaceSymbolParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (value.Query is not { Length: <= 256 })
            throw new LocalRpcException("A workspace symbol query must have at most 256 characters.") { ErrorCode = -32602 };

        var query = value.Query.Trim();
        KeyValuePair<string, TextSnapshot>[] open;
        string[] roots;
        WorkspaceSymbolIndex? index;
        CancellationToken obsolete;
        CancellationTokenSource pending;
        lock (documents)
        {
            open = [.. documents];
            roots = [.. workspaceFolders];
            index = query.Length > 0 && roots.Length > 0 ? workspaceIndex ??= new(worker, positionEncoding) : null;
            obsolete = (obsoleteWorkspace ??= new()).Token;
            pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, obsolete);
        }

        using (pending)
        {
            var token = pending.Token;
            await using var progress = await BeginWorkDoneProgressAsync(value.WorkDoneToken, "Searching PowerShell workspace symbols");
            try
            {
                var matches = new List<SymbolInformation>();
                foreach (var (uri, snapshot) in open)
                {
                    Task<AnalysisResponse> analysis;
                    lock (documents)
                    {
                        token.ThrowIfCancellationRequested();
                        analysis = Analyze(snapshot, snapshot.Obsolete.Token);
                    }
                    var result = await analysis.WaitAsync(token);
                    matches.AddRange(WorkspaceSymbolIndex.GetSymbols(uri, snapshot, result, query)
                        .Take(WorkspaceSymbolIndex.MaxResults - matches.Count));
                    if (matches.Count == WorkspaceSymbolIndex.MaxResults)
                        break;
                }

                if (index is not null && matches.Count < WorkspaceSymbolIndex.MaxResults)
                {
                    var excluded = open.Select(static item => LocalPath(item.Key)).OfType<string>()
                        .ToHashSet(WorkspaceSymbolIndex.PathComparer);
                    matches.AddRange(await index.SearchAsync(roots, excluded, query,
                        WorkspaceSymbolIndex.MaxResults - matches.Count, token));
                }
                token.ThrowIfCancellationRequested();
                return matches.ToArray();
            }
            catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
            {
                throw new LocalRpcException("The PowerShell workspace changed.") { ErrorCode = -32801 };
            }
        }
    }

    private void AddWorkspaceFolder(string uri)
    {
        if (LocalPath(uri) is not { } path)
            return;
        if (workspaceFolders.Count < MaxWorkspaceFolders)
            workspaceFolders.Add(Path.TrimEndingDirectorySeparator(path));
        else
            Console.Error.WriteLine("Did not add a workspace folder: the PowerShell workspace folder limit was reached.");
    }

    private void InvalidateWorkspace()
    {
        workspaceModel = null;
        if (obsoleteWorkspace is not { } obsolete)
            return;
        obsoleteWorkspace = null;
        obsolete.Cancel();
        obsolete.Dispose();
    }

    private static string? LocalPath(string? uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var file) || !file.IsFile || file.IsUnc)
            return null;
        var path = file.LocalPath;
        // VS Code can percent-encode the drive colon, which Uri decodes as a path instead of recognizing a drive.
        if (OperatingSystem.IsWindows() && path.Length >= 4 && path[0] is '/' or '\\' &&
            char.IsAsciiLetter(path[1]) && path[2] == ':' && path[3] is '/' or '\\')
            path = path[1..];
        if (!Path.IsPathFullyQualified(path))
            return null;
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            Console.Error.WriteLine("Ignored a PowerShell URI with an invalid file path.");
            return null;
        }
    }

    [JsonRpcMethod("textDocument/documentLink", UseSingleObjectParameterDeserialization = true)]
    public Task<DocumentLink[]> DocumentLinks(DocumentParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (LocalPath(value.TextDocument.Uri) is not { } path || Path.GetDirectoryName(path) is not { } directory)
            return Task.FromResult<DocumentLink[]>([]);

        return WithAnalysisAsync(value, (document, result) =>
        {
            var links = new List<DocumentLink>(result.Links.Length);
            foreach (var link in result.Links)
            {
                if (DependencyPath(directory, link.RelativePath) is { } targetPath &&
                    Uri.TryCreate(targetPath, UriKind.Absolute, out var target) && target.IsFile)
                    links.Add(new(document.Range(link.Start, link.End), target.AbsoluteUri));
            }
            return links.ToArray();
        }, cancellationToken);
    }

    private static string? DependencyPath(string directory, string relative)
    {
        try
        {
            return Path.GetFullPath(relative.Replace('\\', Path.DirectorySeparatorChar), directory);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            Console.Error.WriteLine("Ignored a PowerShell link with an invalid file path.");
            return null;
        }
    }

    [JsonRpcMethod("textDocument/documentHighlight", UseSingleObjectParameterDeserialization = true)]
    public Task<DocumentHighlight[]?> DocumentHighlights(DocumentPositionParams value, CancellationToken cancellationToken) =>
        WithAnalysisAsync<DocumentHighlight[]?>(new(value.TextDocument), (document, result) =>
        {
            int offset = RequestOffset(document, value.Position);
            if (FindLocalFunction(result, offset) is { } function)
                return function.Matches.Select(item => Highlight(item.Start, item.End, item.Declaration)).ToArray();
            if (result.TypeInfo is { } types && FindLocalType(types, offset) is { } type)
                return LocalTypeOccurrences(types, type, includeDeclaration: true)
                    .Select(item => Highlight(item.Start, item.End, item.Declaration)).ToArray();
            if (FindLocalVariable(document, result, offset) is { } variable)
                return LocalVariableOccurrences(variable, includeDeclaration: true)
                    .Select(item => Highlight(item.Start, item.End, item.Declaration)).ToArray();
            if (FindLocalParameter(document, result, offset, matchDeclaration: true) is { } parameter)
                return LocalParameterOccurrences(document, result, parameter, includeDeclaration: true)
                    .Select(item => Highlight(item.Start, item.End, item.Declaration)).ToArray();
            return null;

            DocumentHighlight Highlight(int start, int end, bool declaration) =>
                new(document.Range(start, end), declaration ? 3 : 2);
        }, cancellationToken);

    [JsonRpcMethod("textDocument/hover", UseSingleObjectParameterDeserialization = true)]
    public async Task<Hover?> Hover(DocumentPositionParams value, CancellationToken cancellationToken)
    {
        var (document, offset, local, obsolete, deferred, analysis) = await WithAnalysisAsync(new(value.TextDocument), (snapshot, result) =>
        {
            int position = RequestOffset(snapshot, value.Position);
            return (snapshot, position, LocalHover(snapshot, result, position), snapshot.Obsolete.Token, HasDeferredParse(result), result);
        }, cancellationToken);
        // A local declaration may differ from the session's command of the same name, so its hover stays as it is.
        if (local is not null || deferred || Volatile.Read(ref completionMode) is not { } mode ||
            offset >= document.Text.Length || char.IsWhiteSpace(document.Text[offset]))
            return local;

        var reply = await LiveCommandAsync(mode, value.TextDocument.Uri, document, offset, CompletionRequestKind.Hover,
            HoverTimeout, obsolete, cancellationToken);
        if (reply is null)
            return null;
        var range = document.Range(reply.Start, reply.Start + reply.Length);
        if (reply.Command is { } help)
            return IsLiveCommand(document, analysis, reply) ? CommandHover(reply, help, range) : null;
        if (reply.Choices is not [{ Description: { } description } choice])
            return null;

        var kind = choice.Kind == 6 ? "variable" : "command";
        return new(new("plaintext", $"PowerShell {kind} {choice.Label}\n\n{description}"), range);
    }

    private static Hover? LocalHover(TextSnapshot document, AnalysisResponse result, int offset)
    {
        if (FindLocalFunction(result, offset) is { } function)
            return new(new("plaintext", $"PowerShell function {function.Declaration.Name} (this document)"),
                document.Range(function.Occurrence.Start, function.Occurrence.End));
        if (FindLocalParameter(document, result, offset) is { Argument: { } argument } parameter)
            return new(new("plaintext", $"PowerShell parameter -{parameter.ParameterName} of {parameter.FunctionName} (this document)"),
                document.Range(argument.Start, argument.End));
        return null;
    }

    [JsonRpcMethod("textDocument/signatureHelp", UseSingleObjectParameterDeserialization = true)]
    public async Task<SignatureHelp?> GetSignatureHelp(DocumentPositionParams value, CancellationToken cancellationToken)
    {
        var (document, offset, local, obsolete, deferred, analysis) = await WithAnalysisAsync(new(value.TextDocument), (snapshot, result) =>
        {
            int position = RequestOffset(snapshot, value.Position);
            return (snapshot, position, LocalSignatureHelp(snapshot, result, position), snapshot.Obsolete.Token, HasDeferredParse(result),
                result);
        }, cancellationToken);
        if (local is not null || deferred || Volatile.Read(ref completionMode) is not { } mode)
            return local;
        var reply = await LiveCommandAsync(mode, value.TextDocument.Uri, document, offset, CompletionRequestKind.Command,
            SignatureTimeout, obsolete, cancellationToken);
        return reply?.Command is { } help && IsLiveCommand(document, analysis, reply) ? CommandSignatures(help) : null;
    }

    private SignatureHelp? LocalSignatureHelp(TextSnapshot document, AnalysisResponse result, int offset)
    {
        bool includePositional = result.Diagnostics.Length == 0 && !result.HasDynamicInvocation;
        foreach (var call in result.Occurrences)
        {
            var named = call.NamedArguments is { Length: > 0 } arguments
                ? Array.Find(arguments, argument => argument.Start < offset && (offset <= argument.End ||
                    (offset == argument.End + 1 && document.Text[argument.End] == ' ')))
                : null;
            var positional = named is null && includePositional && call.PositionalHints is { Length: > 0 } hints
                ? Array.Find(hints, hint => hint.Start <= offset && offset <= hint.End)
                : null;
            if (named is null && positional is null)
                continue;

            var declaration = FindFunctionDeclaration(result, call.Name);
            if (declaration?.Parameters is not { } parameters)
                return null;
            int active = positional?.ParameterIndex ??
                Array.FindIndex(parameters, name => StringComparer.OrdinalIgnoreCase.Equals(name, named?.Name));
            bool hasActiveParameter = (uint)active < (uint)parameters.Length;
            if (!hasActiveParameter && (named is null || !noActiveSignatureParameter))
                return null;

            var labels = parameters.Select(static name => new SignatureParameter($"-{name}")).ToArray();
            return new([new(string.Join(' ', labels.Select(static p => p.Label).Prepend(declaration.Name)), labels)],
                hasActiveParameter ? active : null);
        }
        return null;
    }

    [JsonRpcMethod("textDocument/inlayHint", UseSingleObjectParameterDeserialization = true)]
    public Task<InlayHint[]> InlayHints(InlayHintParams value, CancellationToken cancellationToken) =>
        WithAnalysisAsync<InlayHint[]>(new(value.TextDocument), (document, result) =>
        {
            int start = RequestOffset(document, value.Range.Start), end = RequestOffset(document, value.Range.End);
            if (start > end)
                throw new LocalRpcException("The PowerShell inlay hint range is reversed.") { ErrorCode = -32602 };
            if (result.Diagnostics.Length > 0 || result.HasDynamicInvocation)
                return [];
            return result.Occurrences.SelectMany(static item => item.PositionalHints ?? [])
                .Where(hint => start <= hint.Start && hint.Start < end)
                .Select(hint => new InlayHint(document.Range(hint.Start, hint.Start).Start, $"-{hint.Name}:")).ToArray();
        }, cancellationToken);

    [JsonRpcMethod("textDocument/completion", UseSingleObjectParameterDeserialization = true)]
    public async Task<object> Complete(DocumentPositionParams value, CancellationToken cancellationToken)
    {
        var (document, offset, local, obsolete, deferred) = await WithAnalysisAsync(new(value.TextDocument), (snapshot, result) =>
        {
            int position = RequestOffset(snapshot, value.Position);
            return (snapshot, position, LocalCompletions(snapshot, result, position), snapshot.Obsolete.Token,
                result.Diagnostics.Any(static diagnostic => diagnostic.Code == AnalysisProtocol.StaticParseDeferredCode));
        }, cancellationToken);
        if (deferred || Volatile.Read(ref completionMode) is not { } mode || document.Text.Length > CompletionProtocol.MaximumTextLength)
            return CompletionResult(local);

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, obsolete);
        CompletionReply? reply;
        bool pending = false;
        try
        {
            if (mode.Endpoint is { } endpoint)
                (reply, pending) = await sharedTerminal.CompleteAsync(endpoint, value.TextDocument.Uri, document.Text, offset,
                    mode.Timeout, waiting.Token);
            else
                reply = await isolatedCompletion.TryCompleteAsync(value.TextDocument.Uri, document.Text, offset, waiting.Token);
        }
        catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
        {
            throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
        }
        if (obsolete.IsCancellationRequested)
            throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
        cancellationToken.ThrowIfCancellationRequested();
        if (reply is not { Status: CompletionStatus.Ok, Choices.Length: > 0 } ||
            !ReferenceEquals(mode, Volatile.Read(ref completionMode)))
            return CompletionResult(local, pending);

        if (reply.Start < 0 || reply.Start > offset || reply.Length < offset - reply.Start ||
            reply.Length > document.Text.Length - reply.Start)
        {
            Console.Error.WriteLine("PowerShell returned an invalid completion range.");
            return CompletionResult(local);
        }
        var range = document.Range(reply.Start, reply.Start + reply.Length);
        if (range.Start.Line != range.End.Line)
            return CompletionResult(local);

        var source = mode.Endpoint is null ? "Isolated PowerShell" : "PowerShell session";
        var matches = reply.Choices.Select(item => new CompletionItem(item.Label, item.Kind,
                item.IsDocumentVariable ? "Variable in this document" : source, new(range, item.Text),
                completionDocumentationResolve && item.Kind == 3 && item.Text.Length <= 1024 ? new(null, reply.Start, item.Text) : null,
                FilterText: string.Equals(item.Label, item.Text, StringComparison.OrdinalIgnoreCase) ? null : item.Text,
                Documentation: item.Description))
            .Concat(local).DistinctBy(static item => item.TextEdit.NewText, StringComparer.OrdinalIgnoreCase).ToArray();
        return CompletionResult(matches, reply.Choices.Length == CompletionProtocol.MaximumChoices);
    }

    private object CompletionResult(CompletionItem[] items, bool incomplete = false)
    {
        object Uncompacted() => incomplete ? new CompletionList<CompletionItem>(true, null, items) : items;
        if (!completionEditRangeDefault || items.Length < 2)
            return Uncompacted();

        var range = items[0].TextEdit.Range;
        var snapshotId = completionDataMerge ? items[0].Data?.SnapshotId : null;
        for (int i = 1; i < items.Length; i++)
        {
            if (items[i].TextEdit.Range != range)
                return Uncompacted();
            if (snapshotId is not null && items[i].Data?.SnapshotId != snapshotId)
                snapshotId = null;
        }

        var compact = new CompletionListItem[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            compact[i] = new(item.Label, item.Kind, item.Detail,
                item.TextEdit.NewText == item.Label ? null : item.TextEdit.NewText,
                snapshotId is null ? item.Data : item.Data! with { SnapshotId = null }, item.FilterText, item.Documentation);
        }
        return new CompletionList<CompletionListItem>(incomplete,
            new(range, snapshotId is { } id ? new(id) : null), compact,
            snapshotId is null ? null : new(ApplyKind.Merge));
    }

    [JsonRpcMethod("completionItem/resolve", UseSingleObjectParameterDeserialization = true)]
    public async Task<JsonElement> ResolveCompletion(JsonElement item, CancellationToken cancellationToken)
    {
        EnsureRunning();
        cancellationToken.ThrowIfCancellationRequested();
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("label", out var label) ||
            label.ValueKind != JsonValueKind.String || label.GetString() is not { Length: > 0 } name)
            throw new LocalRpcException("Invalid PowerShell completion item.") { ErrorCode = -32602 };

        if (!completionDocumentationResolve || !item.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return item;
        if (data.TryGetProperty("command", out var command))
            return await ResolveCommandAsync(item, command, cancellationToken);
        if (!data.TryGetProperty(CompletionResolveData.SnapshotProperty, out var identity))
            return item;

        if (identity.ValueKind != JsonValueKind.String || !identity.TryGetGuid(out var snapshotId) || snapshotId == Guid.Empty ||
            !data.TryGetProperty("start", out var start) || start.ValueKind != JsonValueKind.Number ||
            !start.TryGetInt32(out int offset) || offset < 0)
            throw new LocalRpcException("Invalid PowerShell completion data.") { ErrorCode = -32602 };

        lock (documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Only open snapshots participate; completion never needs a separate item cache.
            var snapshot = documents.Values.FirstOrDefault(document => document.CompletionId == snapshotId);
            if (snapshot is null)
                throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
            if (snapshot.Analysis is not { IsCompletedSuccessfully: true } analysis ||
                Array.Find(analysis.Result.Occurrences, occurrence =>
                    occurrence.Declaration && occurrence.Start == offset && occurrence.Name == name)
                    is not { Parameters: { Length: > 0 } parameters })
                throw new LocalRpcException("The PowerShell completion is not available.") { ErrorCode = -32602 };

            if (item.TryGetProperty("documentation", out var documentation) && documentation.ValueKind != JsonValueKind.Null)
                return item;

            return WithDocumentation(item, $"Parameters: -{string.Join(" -", parameters)}");
        }
    }

    private async Task<JsonElement> ResolveCommandAsync(JsonElement item, JsonElement command, CancellationToken cancellationToken)
    {
        if (command.ValueKind != JsonValueKind.String || command.GetString() is not { Length: > 0 and <= 1024 } name ||
            name.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character)))
            throw new LocalRpcException("Invalid PowerShell completion data.") { ErrorCode = -32602 };
        string? existing = item.TryGetProperty("documentation", out var documentation) &&
            documentation.ValueKind == JsonValueKind.String ? documentation.GetString() : null;
        if (documentation.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String) ||
            Volatile.Read(ref completionMode) is not { } mode)
            return item;

        // Only the command name is sent, so the request never depends on a snapshot that may have changed since.
        var reply = await LiveCommandAsync(mode, "", new TextSnapshot(0, name), 0, CompletionRequestKind.Hover,
            HoverTimeout, CancellationToken.None, cancellationToken);
        return reply?.Command is { } help ? WithDocumentation(item, CommandDocumentation(existing, help)) : item;
    }

    private static JsonElement WithDocumentation(JsonElement item, string documentation)
    {
        var response = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(response))
        {
            writer.WriteStartObject();
            foreach (var property in item.EnumerateObject())
                if (!property.NameEquals("documentation"))
                    property.WriteTo(writer);
            writer.WriteString("documentation", documentation);
            writer.WriteEndObject();
        }
        return JsonElement.Parse(response.WrittenSpan);
    }

    [JsonRpcMethod("textDocument/inlineCompletion", UseSingleObjectParameterDeserialization = true)]
    public Task<InlineCompletionItem[]> InlineComplete(InlineCompletionParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (value.Context is null)
            throw new LocalRpcException("An inline completion request requires context.") { ErrorCode = -32602 };
        if (!inlineCompletions || value.Context.SelectedCompletionInfo is not null)
            return Task.FromResult<InlineCompletionItem[]>([]);

        return WithAnalysisAsync<InlineCompletionItem[]>(new(value.TextDocument), (document, result) =>
        {
            int offset = RequestOffset(document, value.Position);
            if (result.Diagnostics.Length > 0 || result.HasDynamicInvocation ||
                FindCommandHead(result, offset) is not { } token || token.End != offset)
                return [];

            var prefix = document.Text.AsSpan(token.Start, offset - token.Start);
            string? name = null;
            foreach (var declaration in result.Occurrences)
            {
                if (!declaration.Declaration || !declaration.Name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (name is not null || declaration.Name.Length == prefix.Length)
                    return [];
                name = declaration.Name;
            }
            return name is null ? [] : [new(string.Concat(prefix, name.AsSpan(prefix.Length)), document.Range(token.Start, offset))];
        }, cancellationToken);
    }

    [JsonRpcMethod("powershell/setCompletionSession", UseSingleObjectParameterDeserialization = true)]
    public void SetCompletionSession(CompletionSessionParams value)
    {
        EnsureRunning();
        double seconds = value.TimeoutSeconds ?? DefaultTerminalTimeoutSeconds;
        if (!double.IsFinite(seconds) || seconds is < 1 or > 60)
            throw new LocalRpcException("The PowerShell session timeout must be from 1 to 60 seconds.") { ErrorCode = -32602 };
        var timeout = TimeSpan.FromSeconds(seconds);
        var mode = value switch
        {
            { PipeName: null, Secret: null, Isolated: true } => new CompletionMode(null, timeout),
            { PipeName: null, Secret: null } => null,
            { PipeName: { } name, Secret: { } secret } when CompletionEndpoint.IsValid(name, secret) =>
                new(new(name, secret), timeout),
            _ => throw new LocalRpcException("Invalid PowerShell session endpoint.") { ErrorCode = -32602 },
        };
        var previous = Volatile.Read(ref completionMode);
        if (previous == mode)
            return;
        Volatile.Write(ref completionMode, mode);
        sharedTerminal.Reset();
    }

    private sealed record CompletionMode(CompletionEndpoint? Endpoint, TimeSpan Timeout);

    private CompletionItem[] LocalCompletions(TextSnapshot document, AnalysisResponse result, int offset)
    {
        var token = FindCommandHead(result, offset);
        if (token is null)
            return LocalParameterCompletions(document, result, offset);

        var prefix = document.Text[token.Start..offset];
        var range = document.Range(token.Start, token.End);
        return result.Occurrences.Where(item => item.Declaration &&
            item.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => new CompletionItem(item.Name, 3, "Function in this document", new(range, item.Name),
                completionDocumentationResolve && item.Parameters is { Length: > 0 }
                    ? new(document.CompletionId ??= Guid.NewGuid(), item.Start) : null))
            .ToArray();
    }

    private static CompletionItem[] LocalParameterCompletions(TextSnapshot document, AnalysisResponse result, int offset)
    {
        if (result.Diagnostics.Length > 0 || result.HasDynamicInvocation)
            return [];

        foreach (var call in result.Occurrences)
        {
            if (call.NamedArguments is not { Length: > 0 } arguments ||
                Array.Find(arguments, argument => argument.Start + 1 < offset && offset <= argument.End) is not { } selected)
                continue;

            var declaration = FindFunctionDeclaration(result, call.Name);
            int nameStart = selected.Start + 1;
            if (declaration?.Parameters is not { Length: > 0 } parameters ||
                selected.End > document.Text.Length ||
                !document.Text.AsSpan(nameStart, selected.End - nameStart).SequenceEqual(selected.Name))
                return [];

            var prefix = document.Text[nameStart..offset];
            var supplied = arguments.Where(argument => argument.Start != selected.Start)
                .Select(static argument => argument.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var range = document.Range(selected.Start, selected.End);
            var detail = $"Parameter of {declaration.Name}";
            return parameters.Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    IsBareParameterName(name) && !supplied.Contains(name))
                .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
                .Select(name => $"-{name}")
                .Select(label => new CompletionItem(label, 5, detail, new(range, label)))
                .ToArray();
        }
        return [];
    }

    private static bool IsBareParameterName(string name) =>
        name.Length > 0 && char.IsAsciiLetter(name[0]) &&
        name.All(static character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private static FunctionOccurrence? FindFunctionDeclaration(AnalysisResponse result, string name) =>
        Array.Find(result.Occurrences, item => item.Declaration && StringComparer.OrdinalIgnoreCase.Equals(item.Name, name));

    private static Highlight? FindCommandHead(AnalysisResponse result, int offset) =>
        Array.Find(result.Highlights, item => item.Kind == HighlightKind.Function && item.Start < offset && offset <= item.End);

    private static (FunctionOccurrence Declaration, FunctionOccurrence Occurrence, IEnumerable<FunctionOccurrence> Matches)?
        FindLocalFunction(AnalysisResponse result, int offset)
    {
        var occurrence = Array.Find(result.Occurrences, item => item.Start <= offset && offset < item.End);
        if (occurrence is null)
            return null;
        var matches = result.Occurrences.Where(item => StringComparer.OrdinalIgnoreCase.Equals(item.Name, occurrence.Name));
        return (matches.First(static item => item.Declaration), occurrence, matches);
    }

    [JsonRpcMethod("textDocument/selectionRange", UseSingleObjectParameterDeserialization = true)]
    public Task<SelectionRange[]> SelectionRanges(SelectionRangeParams value, CancellationToken cancellationToken) =>
        WithAnalysisAsync(new(value.TextDocument), (document, result) =>
        {
            var spans = result.Highlights.Select(static token => (token.Start, token.End))
                .Concat(result.Functions.Select(static function => (function.Start, function.End)))
                .Concat(result.Folds.Select(static fold => (fold.Start, fold.End)));
            return value.Positions.Select(position =>
            {
                int offset = RequestOffset(document, position);
                var enclosing = (Start: 0, End: document.Text.Length);
                var selection = new SelectionRange(document.Range(enclosing.Start, enclosing.End), null);
                foreach (var span in spans.Where(span => span.Start <= offset && offset < span.End)
                             .OrderByDescending(static span => span.End - span.Start))
                {
                    if (span == enclosing || span.Start < enclosing.Start || span.End > enclosing.End)
                        continue;
                    selection = new(document.Range(span.Start, span.End), selection);
                    enclosing = span;
                }
                return selection;
            }).ToArray();
        }, cancellationToken);

    private static int RequestOffset(TextSnapshot document, Position position)
    {
        try
        {
            return document.OffsetAt(position);
        }
        catch (ArgumentException ex)
        {
            throw new LocalRpcException(ex.Message) { ErrorCode = -32602 };
        }
    }

    [JsonRpcMethod("textDocument/foldingRange", UseSingleObjectParameterDeserialization = true)]
    public Task<FoldingRange[]> FoldingRanges(DocumentParams value, CancellationToken cancellationToken) =>
        WithAnalysisAsync(value, (document, result) =>
            CommentFolds(document, result.Highlights, collapsedFoldingText)
                .Concat(result.Folds.Select(f => new FoldingRange(document.LineAt(f.Start), document.LineAt(f.End))))
                .OrderBy(static fold => fold.StartLine).ThenByDescending(static fold => fold.EndLine)
                .DistinctBy(static fold => (fold.StartLine, fold.EndLine))
                .Take(foldingRangeLimit).ToArray(), cancellationToken);

    private static IEnumerable<FoldingRange> CommentFolds(TextSnapshot document, Highlight[] highlights, bool includeLabel)
    {
        foreach (var comment in CommentRegions(document, highlights))
        {
            int line = document.LineAt(comment.Start), endLine = document.LineAt(comment.End);
            if (!comment.Block)
                yield return new(line, endLine, "region", includeLabel ? comment.Label : null);
            else if (line < endLine && document.Text.AsSpan(comment.End, document.LineEnd(endLine) - comment.End).Trim().IsEmpty)
                yield return new(line, endLine, "comment");
        }
    }

    /// <summary>
    /// Finds standalone block comments and matched <c>#region</c>/<c>#endregion</c> line comments. A region spans from
    /// its opening marker to the end of its closing marker; unclosed regions and stray end markers are ignored.
    /// </summary>
    private static IEnumerable<CommentRegion> CommentRegions(TextSnapshot document, Highlight[] highlights)
    {
        const string start = "#region";
        const string end = "#endregion";
        var regions = new Stack<(int Start, int MarkerEnd, string? Label)>();
        foreach (var token in highlights)
        {
            if (token.Kind != HighlightKind.Comment)
                continue;
            var comment = document.Text.AsSpan(token.Start, token.End - token.Start);
            bool block = comment.StartsWith("<#", StringComparison.Ordinal) && comment.EndsWith("#>", StringComparison.Ordinal);
            bool opens = IsRegionMarker(comment, start);
            if (!block && !opens && !IsRegionMarker(comment, end))
                continue;

            int lineStart = document.LineStart(document.LineAt(token.Start));
            if (!document.Text.AsSpan(lineStart, token.Start - lineStart).Trim().IsEmpty)
                continue;

            if (block)
                yield return new(token.Start, token.End, token.End, null, Block: true);
            else if (opens)
            {
                var label = comment[start.Length..].Trim();
                regions.Push((token.Start, token.End, label.IsEmpty ? null : label.ToString()));
            }
            else if (regions.TryPop(out var region))
                yield return new(region.Start, token.End, region.MarkerEnd, region.Label, Block: false);
        }
    }

    private readonly record struct CommentRegion(int Start, int End, int MarkerEnd, string? Label, bool Block);

    private static bool IsRegionMarker(ReadOnlySpan<char> comment, string marker) =>
        comment.StartsWith(marker, StringComparison.OrdinalIgnoreCase) &&
        (comment.Length == marker.Length || char.IsWhiteSpace(comment[marker.Length]));

    [JsonRpcMethod("textDocument/semanticTokens/full", UseSingleObjectParameterDeserialization = true)]
    public Task<SemanticTokenResult> FullTokens(DocumentParams value, CancellationToken cancellationToken) =>
        WithHighlightsAsync(value, static (document, highlights) => document.GetTokens(highlights), cancellationToken);

    [JsonRpcMethod("textDocument/semanticTokens/range", UseSingleObjectParameterDeserialization = true)]
    public Task<SemanticTokenResult> RangeTokens(SemanticTokenParams value, CancellationToken cancellationToken) =>
        WithHighlightsAsync(new(value.TextDocument), (document, highlights) =>
        {
            var range = value.Range ?? throw new LocalRpcException("A semantic-token range is required.") { ErrorCode = -32602 };
            return new SemanticTokenResult(document.EncodeHighlights(highlights,
                RequestOffset(document, range.Start), RequestOffset(document, range.End)), null);
        }, cancellationToken);

    [JsonRpcMethod("textDocument/semanticTokens/full/delta", UseSingleObjectParameterDeserialization = true)]
    public Task<object> DeltaTokens(SemanticTokenParams value, CancellationToken cancellationToken) =>
        WithHighlightsAsync<object>(new(value.TextDocument), (document, highlights) =>
        {
            var current = document.GetTokens(highlights);
            if (value.PreviousResultId == current.ResultId)
                return new SemanticTokenDelta(current.ResultId!, []);
            if (document.PreviousTokens is not { } previous || value.PreviousResultId != previous.ResultId)
                return current;

            int prefix = 0;
            int commonLength = Math.Min(previous.Data.Length, current.Data.Length);
            while (prefix < commonLength && previous.Data[prefix] == current.Data[prefix])
                prefix++;
            int suffix = 0;
            while (suffix < commonLength - prefix && previous.Data[^(suffix + 1)] == current.Data[^(suffix + 1)])
                suffix++;
            return new SemanticTokenDelta(current.ResultId!, prefix == previous.Data.Length && prefix == current.Data.Length
                ? [] : [new(prefix, previous.Data.Length - prefix - suffix, current.Data[prefix..(current.Data.Length - suffix)])]);
        }, cancellationToken);

    // With refresh support, answer from tree-sitter while the worker analyzes, then ask the client to request again.
    // With the parser pass turned off, tree-sitter is the only source and no analysis starts.
    private async Task<T> WithHighlightsAsync<T>(
        DocumentParams value, Func<TextSnapshot, Highlight[], T> project, CancellationToken cancellationToken)
    {
        // Read once; a configuration change can arrive during a request.
        bool useParser = semanticParser;
        if (useParser && !semanticTokenRefresh)
            return await WithAnalysisAsync(value, (document, result) => project(document, result.Highlights), cancellationToken);

        EnsureRunning();
        cancellationToken.ThrowIfCancellationRequested();
        TextSnapshot snapshot;
        Task<AnalysisResponse>? analysis = null;
        lock (documents)
        {
            if (!documents.TryGetValue(value.TextDocument.Uri, out var open))
                throw new LocalRpcException("The PowerShell buffer is not open.") { ErrorCode = -32602 };

            snapshot = open;
            if (useParser)
            {
                analysis = Analyze(snapshot, snapshot.Obsolete.Token);
                if (analysis.IsCompletedSuccessfully && !IsDeferred(analysis.Result))
                    return project(snapshot, analysis.Result.Highlights);
            }
        }

        var fast = snapshot.FastHighlights ?? FastHighlighter.Highlight(snapshot.Text, semanticLabels);
        lock (documents)
        {
            if (!documents.TryGetValue(value.TextDocument.Uri, out var open) || open != snapshot)
                throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };

            fast = snapshot.FastHighlights ??= fast;
            var result = project(snapshot, fast);
            if (analysis is not null && snapshot.TokenRefresh != analysis)
            {
                snapshot.TokenRefresh = analysis;
                _ = RefreshTokensAsync(analysis, fast, snapshot.Obsolete.Token);
            }
            return result;
        }
    }

    // A deferred parse has no tokens, so the tree-sitter result stays.
    private static bool IsDeferred(AnalysisResponse result) =>
        result.Diagnostics is [{ Code: AnalysisProtocol.StaticParseDeferredCode }];

    private async Task RefreshTokensAsync(Task<AnalysisResponse> analysis, Highlight[] fast, CancellationToken obsolete)
    {
        // Let the provisional response be written before asking for another request.
        await Task.Yield();
        try
        {
            var result = await analysis.WaitAsync(obsolete);
            if (!obsolete.IsCancellationRequested && !IsDeferred(result) && !result.Highlights.AsSpan().SequenceEqual(fast))
                await refreshSemanticTokens();
        }
        catch (OperationCanceledException) when (obsolete.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or
                                   System.ComponentModel.Win32Exception or InvalidOperationException or
                                   ConnectionLostException or ObjectDisposedException or RemoteInvocationException)
        {
            Console.Error.WriteLine($"PowerShell semantic highlighting refresh failed ({ex.GetType().Name}).");
        }
    }

    private async Task<T> WithAnalysisAsync<T>(
        DocumentParams value, Func<TextSnapshot, AnalysisResponse, T> project, CancellationToken cancellationToken,
        JsonElement workDoneToken = default)
    {
        EnsureRunning();
        TextSnapshot snapshot;
        Task<AnalysisResponse> analysis;
        CancellationToken obsolete;
        var uri = value.TextDocument.Uri;
        lock (documents)
        {
            if (!documents.TryGetValue(uri, out var open))
                throw new LocalRpcException("The PowerShell buffer is not open.") { ErrorCode = -32602 };

            snapshot = open;
            obsolete = snapshot.Obsolete.Token;
            analysis = Analyze(snapshot, obsolete);
        }

        await using var progress = await BeginWorkDoneProgressAsync(workDoneToken, "Analyzing PowerShell diagnostics");
        try
        {
            var result = await analysis.WaitAsync(cancellationToken);
            lock (documents)
            {
                if (obsolete.IsCancellationRequested)
                    throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
                return project(snapshot, result);
            }
        }
        catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
        {
            throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
        }
    }

    private Task<AnalysisResponse> Analyze(TextSnapshot snapshot, CancellationToken obsolete)
    {
        if (snapshot.Analysis is null or { IsFaulted: true } or { IsCanceled: true })
            snapshot.Analysis = worker.ExchangeAsync(
                (stream, token) => AnalysisProtocol.SendRequestAsync(stream, snapshot.Text, token,
                    includeOutline: hierarchicalDocumentSymbols, includeLabels: semanticLabels),
                AnalysisProtocol.ReceiveResponseAsync, obsolete);
        return snapshot.Analysis;
    }

    private void EnsureRunning()
    {
        int current = Volatile.Read(ref state);
        if (current != 1)
            throw new LocalRpcException("The language server is not running.") { ErrorCode = current == 0 ? -32002 : -32600 };
    }

    private static void Invalidate(TextSnapshot snapshot)
    {
        snapshot.Obsolete.Cancel();
        Task[] pending = [.. new Task?[] { snapshot.Analysis, snapshot.Rules }.OfType<Task>()];
        // Keep the token source alive while work that observes it is still running.
        _ = Task.WhenAll(pending).ContinueWith(all =>
        {
            _ = all.Exception;
            snapshot.Obsolete.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
