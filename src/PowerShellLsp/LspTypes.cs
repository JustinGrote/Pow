using System.Text.Json.Serialization;
using System.Text.Json;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

internal sealed record InitializeParams(ClientCapabilities Capabilities, string? RootUri, WorkspaceFolder[]? WorkspaceFolders,
    JsonElement InitializationOptions);
internal sealed record ClientCapabilities(GeneralClientCapabilities? General, DocumentClientCapabilities? TextDocument,
    WorkspaceClientCapabilities? Workspace, WindowClientCapabilities? Window, JsonElement Experimental = default);
internal sealed record GeneralClientCapabilities(string[]? PositionEncodings);
internal sealed record DocumentClientCapabilities(DiagnosticClientCapabilities? Diagnostic,
    PublishDiagnosticClientCapabilities? PublishDiagnostics, CodeActionClientCapabilities? CodeAction,
    RenameClientCapabilities? Rename, RangeFormattingOptions? RangeFormatting, FoldingRangeClientCapabilities? FoldingRange,
    CodeLensClientCapabilities? CodeLens, InlineCompletionClientCapabilities? InlineCompletion,
    CompletionClientCapabilities? Completion, OnTypeFormattingClientCapabilities? OnTypeFormatting,
    DocumentSymbolClientCapabilities? DocumentSymbol, InlineValueClientCapabilities? InlineValue,
    SemanticTokenClientCapabilities? SemanticTokens, SignatureHelpClientCapabilities? SignatureHelp,
    HoverClientCapabilities? Hover = null);
internal sealed record HoverClientCapabilities(string[]? ContentFormat);
internal sealed record SemanticTokenClientCapabilities(string[]? TokenTypes);
internal sealed record SignatureHelpClientCapabilities(ClientSignatureInformationOptions? SignatureInformation);
internal sealed record ClientSignatureInformationOptions(bool NoActiveParameterSupport);
internal sealed record DocumentSymbolClientCapabilities(bool HierarchicalDocumentSymbolSupport);
internal sealed record DiagnosticClientCapabilities(bool MarkupMessageSupport);
internal sealed record PublishDiagnosticClientCapabilities(bool VersionSupport);
internal sealed record CodeActionClientCapabilities(CodeActionLiteralSupport? CodeActionLiteralSupport, bool DocumentationSupport);
internal sealed record CodeActionLiteralSupport;
internal sealed record RenameClientCapabilities(bool PrepareSupport);
internal sealed record FoldingRangeClientCapabilities(uint? RangeLimit, FoldingRangeProperties? FoldingRange);
internal sealed record FoldingRangeProperties(bool CollapsedText);
internal sealed record CodeLensClientCapabilities(CompletionResolveSupport? ResolveSupport);
internal sealed record InlineCompletionClientCapabilities;
internal sealed record InlineValueClientCapabilities;
internal sealed record OnTypeFormattingClientCapabilities;
internal sealed record CompletionClientCapabilities(CompletionListClientCapabilities? CompletionList, CompletionItemClientCapabilities? CompletionItem);
internal sealed record CompletionListClientCapabilities(string[]? ItemDefaults, bool? ApplyKindSupport);
internal sealed record CompletionItemClientCapabilities(CompletionResolveSupport? ResolveSupport);
internal sealed record CompletionResolveSupport(string[]? Properties);
internal sealed record WindowClientCapabilities(ShowDocumentClientCapabilities? ShowDocument, bool WorkDoneProgress);
internal sealed record ShowDocumentClientCapabilities(bool Support);
internal sealed record WorkspaceClientCapabilities(WorkspaceEditClientCapabilities? WorkspaceEdit,
    FileOperationsClientCapabilities? FileOperations, WorkspaceDiagnosticClientCapabilities? Diagnostics,
    SemanticTokensWorkspaceClientCapabilities? SemanticTokens, bool ApplyEdit = false,
    CodeLensWorkspaceClientCapabilities? CodeLens = null);
internal sealed record CodeLensWorkspaceClientCapabilities(bool RefreshSupport);
internal sealed record SemanticTokensWorkspaceClientCapabilities(bool RefreshSupport);
internal sealed record WorkspaceDiagnosticClientCapabilities(bool RefreshSupport);
internal sealed record FileOperationsClientCapabilities(bool WillRename);
internal sealed record WorkspaceEditClientCapabilities(bool DocumentChanges, bool SnippetEditSupport = false);
internal sealed record InitializedParams;
internal sealed record InitializeResult(ServerCapabilities Capabilities, ServerInfo ServerInfo);
internal sealed record ServerCapabilities(
    string PositionEncoding, int TextDocumentSync, bool FoldingRangeProvider, bool DocumentSymbolProvider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DiagnosticOptions? DiagnosticProvider,
    SemanticTokenOptions SemanticTokensProvider,
    JsonElement DefinitionProvider, JsonElement ReferencesProvider, bool DocumentHighlightProvider, bool HoverProvider,
    bool SelectionRangeProvider, CompletionOptions CompletionProvider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CodeActionOptions? CodeActionProvider,
    DocumentLinkOptions DocumentLinkProvider, SignatureHelpOptions SignatureHelpProvider,
    JsonElement WorkspaceSymbolProvider, WorkspaceOptions Workspace,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RenameOptions? RenameProvider,
    bool DocumentFormattingProvider, RangeFormattingOptions DocumentRangeFormattingProvider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OnTypeFormattingOptions? DocumentOnTypeFormattingProvider,
    bool TypeDefinitionProvider, bool ImplementationProvider, bool TypeHierarchyProvider, bool InlayHintProvider,
    bool DeclarationProvider, bool CallHierarchyProvider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CodeLensOptions? CodeLensProvider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExecuteCommandOptions? ExecuteCommandProvider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? InlineCompletionProvider,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? InlineValueProvider);
internal sealed record WorkspaceOptions(WorkspaceFolderOptions WorkspaceFolders,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileOperationsOptions? FileOperations);
internal sealed record WorkspaceFolderOptions(bool Supported = true, bool ChangeNotifications = true);
internal sealed record FileOperationsOptions(FileRenameOptions WillRename);
internal sealed record FileRenameOptions(FileOperationFilter[] Filters);
internal sealed record FileOperationFilter(string Scheme, FileOperationPattern Pattern);
internal sealed record FileOperationPattern(string Glob, string Matches, FileOperationPatternOptions Options);
internal sealed record FileOperationPatternOptions(bool IgnoreCase);
internal sealed record FileRenameParams(FileRename[] Files);
internal sealed record FileRename(string OldUri, string NewUri);
internal sealed record WorkspaceFolder(string Uri);
internal sealed record WorkspaceFoldersParams(WorkspaceFoldersChange Event);
internal sealed record WorkspaceFoldersChange(WorkspaceFolder[] Added, WorkspaceFolder[] Removed);
internal sealed record WatchedFilesParams(FileEvent[] Changes);
internal sealed record ConfigurationParams(JsonElement Settings);
internal sealed record FileEvent(string Uri);
internal sealed record WorkspaceSymbolParams(string Query, JsonElement WorkDoneToken);
internal sealed record WorkspaceSymbolOptions(bool WorkDoneProgress);
internal sealed record WorkDoneProgressOptions(bool WorkDoneProgress);
internal sealed record WorkDoneProgressValue(string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null);
internal sealed record ServerInfo(string Name);
internal sealed record DiagnosticOptions(bool InterFileDependencies, bool WorkspaceDiagnostics,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? WorkDoneProgress);
internal sealed record TextDocumentIdentifier(string Uri);
internal sealed record VersionedTextDocument(string Uri, int Version);
internal sealed record TextDocumentItem(string Uri, int Version, string Text);
internal sealed record DidOpenParams(TextDocumentItem TextDocument);
internal sealed record DidCloseParams(TextDocumentIdentifier TextDocument);
internal sealed record DidChangeParams(VersionedTextDocument TextDocument, TextDocumentChange[] ContentChanges);
internal sealed record DocumentParams(TextDocumentIdentifier TextDocument);
internal sealed record DocumentPositionParams(TextDocumentIdentifier TextDocument, Position Position, JsonElement WorkDoneToken = default);
internal sealed record ReferenceParams(TextDocumentIdentifier TextDocument, Position Position, ReferenceContext Context,
    JsonElement WorkDoneToken = default);
internal sealed record ReferenceContext(bool IncludeDeclaration);
internal sealed record RenameOptions(bool PrepareProvider);
internal sealed record PrepareRenameResult(LspRange Range, string Placeholder);
internal sealed record RenameParams(TextDocumentIdentifier TextDocument, Position Position, string NewName);
internal sealed record RangeFormattingOptions(bool RangesSupport);
internal sealed record OnTypeFormattingOptions(string FirstTriggerCharacter);
internal sealed record FormattingOptions(int TabSize, bool InsertSpaces);
internal sealed record DocumentFormattingParams(TextDocumentIdentifier TextDocument, FormattingOptions Options);
internal sealed record RangeFormattingParams(TextDocumentIdentifier TextDocument, LspRange Range, FormattingOptions Options);
internal sealed record RangesFormattingParams(TextDocumentIdentifier TextDocument, LspRange[] Ranges, FormattingOptions Options);
internal sealed record OnTypeFormattingParams(TextDocumentIdentifier TextDocument, Position Position, string Ch, FormattingOptions Options);
internal sealed record TextDocumentChange(LspRange? Range, string Text);
internal sealed record Position(int Line, int Character);
internal sealed record LspRange(Position Start, Position End);
internal sealed record Diagnostic(LspRange Range, string Code, DiagnosticMessage Message, int Severity = 1, string Source = "PowerShell",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RuleDiagnosticData? Data = null);
internal sealed record RuleDiagnosticData(Guid SnapshotId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DiagnosticAstReference? AstNode,
    DiagnosticCorrection[] Corrections);
internal sealed record DiagnosticAstReference(string Kind, LspRange Range);
internal sealed record DiagnosticCorrection(string Title, LspRange Range, string NewText,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SnippetText);
[JsonConverter(typeof(DiagnosticMessageConverter))]
internal abstract record DiagnosticMessage
{
    internal sealed record Plain(string Text) : DiagnosticMessage;
    internal sealed record Markup(MarkupContent Content) : DiagnosticMessage;

    public static implicit operator DiagnosticMessage(string text) => new Plain(text);
}

internal sealed class DiagnosticMessageConverter : JsonConverter<DiagnosticMessage>
{
    public override DiagnosticMessage Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString()!,
            JsonTokenType.StartObject => new DiagnosticMessage.Markup(
                JsonSerializer.Deserialize(ref reader, LspJson.Default.MarkupContent)!),
            _ => throw new JsonException("Expected a diagnostic message string or markup content."),
        };

    public override void Write(Utf8JsonWriter writer, DiagnosticMessage value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case DiagnosticMessage.Plain plain:
                writer.WriteStringValue(plain.Text);
                break;
            case DiagnosticMessage.Markup markup:
                JsonSerializer.Serialize(writer, markup.Content, LspJson.Default.MarkupContent);
                break;
            default:
                throw new JsonException("Unsupported diagnostic message.");
        }
    }
}

internal sealed record DocumentDiagnosticParams(TextDocumentIdentifier TextDocument, string? PreviousResultId, JsonElement WorkDoneToken);
internal sealed record DiagnosticReport(string Kind, string ResultId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Diagnostic[]? Items);
internal sealed record PreviousDiagnosticResult(string Uri, string Value);
internal sealed record WorkspaceDiagnosticParams(PreviousDiagnosticResult[] PreviousResultIds, JsonElement WorkDoneToken);
internal sealed record WorkspaceDiagnosticReport(WorkspaceDocumentDiagnosticReport[] Items);
internal sealed record WorkspaceDocumentDiagnosticReport(string Uri, int? Version, string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResultId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Diagnostic[]? Items);
internal sealed record DiagnosticCancellationData(bool RetriggerRequest);
internal sealed record PublishDiagnosticsParams(string Uri, Diagnostic[] Diagnostics, int? Version = null);
internal sealed record FoldingRange(int StartLine, int EndLine,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CollapsedText = null);
internal sealed record SymbolInformation(string Name, int Kind, Location Location);
internal sealed record DocumentSymbol(string Name, int Kind, LspRange Range, LspRange SelectionRange,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DocumentSymbol[]? Children = null);
internal sealed record DocumentLinkOptions(bool ResolveProvider = false);
internal sealed record DocumentLink(LspRange Range, string Target);
internal sealed record Location(string Uri, LspRange Range);
internal sealed record HierarchyParams(HierarchyItem Item);
internal sealed record HierarchyItem(string Name, int Kind, string Uri, LspRange Range, LspRange SelectionRange, int Data);
internal sealed record IncomingCall(HierarchyItem From, LspRange[] FromRanges);
internal sealed record OutgoingCall(HierarchyItem To, LspRange[] FromRanges);
internal sealed record CodeLensOptions(bool ResolveProvider = false);
internal sealed record ExecuteCommandOptions(string[] Commands);
internal sealed record CodeLens(LspRange Range,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LspCommand? Command,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CallLensTarget? Data = null);
internal sealed record LspCommand(string Title, string Command,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement[]? Arguments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Tooltip = null);
internal sealed record CallLensTarget(string Uri, int Version, string Name, int Start,
    long? DiskLength = null, long? DiskWriteTicks = null);
/// <summary>The argument of the client-side <c>pow.showReferences</c> lens command.</summary>
internal sealed record ReferencesLensArgument(string Uri, Position Position, Location[] Locations);
internal sealed record ExecuteCommandParams(string Command, CallLensTarget[]? Arguments);
internal sealed record ShowDocumentResult(bool Success);
internal sealed record InlayHintParams(TextDocumentIdentifier TextDocument, LspRange Range);
internal sealed record InlayHint(Position Position, string Label, int Kind = 2, bool PaddingRight = true);
internal sealed record InlineValueParams(TextDocumentIdentifier TextDocument, LspRange Range, InlineValueContext Context);
internal sealed record InlineValueContext(LspRange StoppedLocation);
internal sealed record InlineValueVariableLookup(LspRange Range, string VariableName, bool CaseSensitiveLookup);
internal sealed record DocumentHighlight(LspRange Range, int Kind);
internal sealed record Hover(MarkupContent Contents, LspRange Range);
internal sealed record SignatureHelpOptions;
internal sealed record SignatureHelp(SignatureInformation[] Signatures, int? ActiveParameter, int ActiveSignature = 0);
internal sealed record SignatureInformation(string Label, SignatureParameter[] Parameters,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Documentation = null);
internal sealed record SignatureParameter(string Label);
internal sealed record MarkupContent(string Kind, string Value);
internal sealed record SemanticTokenOptions(SemanticTokenLegend Legend, bool Range, SemanticTokenFull Full);
internal sealed record SemanticTokenLegend(string[] TokenTypes, string[] TokenModifiers);
internal sealed record SemanticTokenFull(bool Delta);
internal sealed record SemanticTokenParams(TextDocumentIdentifier TextDocument, LspRange? Range = null, string? PreviousResultId = null);
internal sealed record SemanticTokenResult(int[] Data,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResultId);
internal sealed record SemanticTokenDelta(string ResultId, SemanticTokenEdit[] Edits);
internal sealed record SemanticTokenEdit(int Start, int DeleteCount, int[] Data);
internal sealed record SelectionRangeParams(TextDocumentIdentifier TextDocument, Position[] Positions);
internal sealed record SelectionRange(LspRange Range,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SelectionRange? Parent);
internal sealed record CompletionOptions(bool ResolveProvider, string[] TriggerCharacters);
internal sealed record CompletionItem(string Label, int Kind, string Detail, TextEdit TextEdit,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CompletionResolveData? Data = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FilterText = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Documentation = null);
internal sealed record CompletionList<T>(bool IsIncomplete,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CompletionItemDefaults? ItemDefaults, T[] Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CompletionListApplyKinds? ApplyKind = null);
internal sealed record CompletionItemDefaults(LspRange EditRange,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CompletionDefaultData? Data);
internal sealed record CompletionListApplyKinds(ApplyKind Data);
internal enum ApplyKind { Merge = 2 }
internal sealed record CompletionDefaultData([property: JsonPropertyName(CompletionResolveData.SnapshotProperty)] Guid SnapshotId);
internal sealed record CompletionListItem(string Label, int Kind, string Detail,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TextEditText,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CompletionResolveData? Data,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FilterText,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Documentation);
internal sealed record CompletionResolveData(
    [property: JsonPropertyName(CompletionResolveData.SnapshotProperty), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? SnapshotId,
    int Start,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Command = null)
{
    internal const string SnapshotProperty = "powSnapshot";
}
internal sealed record InlineCompletionParams(TextDocumentIdentifier TextDocument, Position Position, InlineCompletionContext Context);
internal sealed record InlineCompletionContext(JsonElement? SelectedCompletionInfo);
internal sealed record InlineCompletionItem(string InsertText, LspRange Range);
internal sealed record TextEdit(LspRange Range, string NewText) : DocumentEdit(Range);
internal sealed record CommandHelpUriResult(string Name, string Uri);
internal sealed record CompletionSessionParams(string? PipeName, string? Secret, bool Isolated, double? TimeoutSeconds = null);
internal sealed record RunspaceRulesParams(bool Enabled, string[]? RulePaths);
internal sealed record EditorSessionParams(string? PipeName, string? TokenHash);
/// <summary>The parameters of the server-to-client <c>powershell/editorRequest</c> request.</summary>
internal sealed record EditorRequestParams(string Kind, string Session,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Uri = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetUri = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LspRange? Range = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Timeout = null);
internal sealed record EditorRequestResult(string? Status, EditorContextResult? Context);
internal sealed record EditorContextResult(string Uri, string? LanguageId, int Version, string Text, LspRange Selection,
    Position Cursor);
internal sealed record ShowMessageParams(int Type, string Message);
internal sealed record ApplyWorkspaceEditResult(bool Applied);
internal sealed record CodeActionOptions(string[] CodeActionKinds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CodeActionKindDocumentation[]? Documentation);
internal sealed record CodeActionKindDocumentation(string Kind, LspCommand Command);
internal sealed record CodeActionParams(TextDocumentIdentifier TextDocument, LspRange Range, CodeActionContext Context);
internal sealed record CodeActionContext(string[]? Only, CodeActionDiagnostic[]? Diagnostics);
internal sealed record CodeActionDiagnostic(LspRange Range, JsonElement Code, string? Source, JsonElement Data);
internal sealed record CodeAction(string Title, string Kind, Diagnostic[] Diagnostics, WorkspaceEdit Edit);
internal sealed record WorkspaceEdit(TextDocumentEdit[] DocumentChanges);
internal sealed record TextDocumentEdit(VersionedTextDocument TextDocument, DocumentEdit[] Edits);
[JsonDerivedType(typeof(TextEdit))]
[JsonDerivedType(typeof(SnippetTextEdit))]
internal abstract record DocumentEdit(LspRange Range);
internal sealed record SnippetTextEdit(LspRange Range, SnippetString Snippet) : DocumentEdit(Range);
internal sealed record SnippetString(string Value)
{
    public string Kind => "snippet";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(InitializeParams))]
[JsonSerializable(typeof(InitializedParams))]
[JsonSerializable(typeof(InitializeResult))]
[JsonSerializable(typeof(WorkspaceFoldersParams))]
[JsonSerializable(typeof(FileRenameParams))]
[JsonSerializable(typeof(WatchedFilesParams))]
[JsonSerializable(typeof(ConfigurationParams))]
[JsonSerializable(typeof(WorkspaceSymbolParams))]
[JsonSerializable(typeof(WorkspaceSymbolOptions))]
[JsonSerializable(typeof(WorkDoneProgressValue))]
[JsonSerializable(typeof(DidOpenParams))]
[JsonSerializable(typeof(DidChangeParams))]
[JsonSerializable(typeof(DidCloseParams))]
[JsonSerializable(typeof(DocumentParams))]
[JsonSerializable(typeof(DocumentPositionParams))]
[JsonSerializable(typeof(ReferenceParams))]
[JsonSerializable(typeof(PrepareRenameResult))]
[JsonSerializable(typeof(RenameParams))]
[JsonSerializable(typeof(WorkspaceEdit))]
[JsonSerializable(typeof(DocumentFormattingParams))]
[JsonSerializable(typeof(RangeFormattingParams))]
[JsonSerializable(typeof(RangesFormattingParams))]
[JsonSerializable(typeof(OnTypeFormattingParams))]
[JsonSerializable(typeof(TextEdit[]))]
[JsonSerializable(typeof(Location))]
[JsonSerializable(typeof(Location[]))]
[JsonSerializable(typeof(HierarchyParams))]
[JsonSerializable(typeof(HierarchyItem[]))]
[JsonSerializable(typeof(IncomingCall[]))]
[JsonSerializable(typeof(OutgoingCall[]))]
[JsonSerializable(typeof(CodeLens))]
[JsonSerializable(typeof(CodeLens[]))]
[JsonSerializable(typeof(CallLensTarget))]
[JsonSerializable(typeof(ReferencesLensArgument))]
[JsonSerializable(typeof(WorkDoneProgressOptions))]
[JsonSerializable(typeof(ExecuteCommandParams))]
[JsonSerializable(typeof(ShowDocumentResult))]
[JsonSerializable(typeof(InlayHintParams))]
[JsonSerializable(typeof(InlayHint[]))]
[JsonSerializable(typeof(InlineValueParams))]
[JsonSerializable(typeof(InlineValueVariableLookup[]))]
[JsonSerializable(typeof(DocumentHighlight[]))]
[JsonSerializable(typeof(Hover))]
[JsonSerializable(typeof(MarkupContent))]
[JsonSerializable(typeof(SignatureHelp))]
[JsonSerializable(typeof(DocumentDiagnosticParams))]
[JsonSerializable(typeof(DiagnosticReport))]
[JsonSerializable(typeof(RuleDiagnosticData))]
[JsonSerializable(typeof(WorkspaceDiagnosticParams))]
[JsonSerializable(typeof(WorkspaceDiagnosticReport))]
[JsonSerializable(typeof(DiagnosticCancellationData))]
[JsonSerializable(typeof(FoldingRange[]))]
[JsonSerializable(typeof(SymbolInformation[]))]
[JsonSerializable(typeof(DocumentSymbol[]))]
[JsonSerializable(typeof(DocumentLink[]))]
[JsonSerializable(typeof(SemanticTokenParams))]
[JsonSerializable(typeof(SemanticTokenResult))]
[JsonSerializable(typeof(SemanticTokenDelta))]
[JsonSerializable(typeof(SelectionRangeParams))]
[JsonSerializable(typeof(SelectionRange[]))]
[JsonSerializable(typeof(CompletionItem[]))]
[JsonSerializable(typeof(CompletionList<CompletionItem>))]
[JsonSerializable(typeof(CompletionList<CompletionListItem>))]
[JsonSerializable(typeof(InlineCompletionParams))]
[JsonSerializable(typeof(InlineCompletionItem[]))]
[JsonSerializable(typeof(CompletionSessionParams))]
[JsonSerializable(typeof(CommandHelpUriResult))]
[JsonSerializable(typeof(RunspaceRulesParams))]
[JsonSerializable(typeof(EditorSessionParams))]
[JsonSerializable(typeof(EditorRequestParams))]
[JsonSerializable(typeof(EditorRequestResult))]
[JsonSerializable(typeof(ShowMessageParams))]
[JsonSerializable(typeof(ApplyWorkspaceEditResult))]
[JsonSerializable(typeof(CodeActionParams))]
[JsonSerializable(typeof(CodeAction[]))]
[JsonSerializable(typeof(CommonErrorData))]
[JsonSerializable(typeof(RequestId))] // Named id parameter of StreamJsonRpc's built-in $/cancelRequest.
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(object))]
internal sealed partial class LspJson : JsonSerializerContext;
