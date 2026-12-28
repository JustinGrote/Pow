using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    [JsonRpcMethod("textDocument/prepareCallHierarchy", UseSingleObjectParameterDeserialization = true)]
    public Task<HierarchyItem[]> PrepareCallHierarchy(DocumentPositionParams value, CancellationToken cancellationToken) =>
        WithAnalysisAsync<HierarchyItem[]>(new(value.TextDocument), (document, analysis) =>
            HasStaticCallGraph(analysis) && LocalDeclarationAt(analysis, RequestOffset(document, value.Position)) is { } declaration
                ? [FunctionItem(value.TextDocument.Uri, document, analysis, declaration)] : [], cancellationToken);

    [JsonRpcMethod("callHierarchy/incomingCalls", UseSingleObjectParameterDeserialization = true)]
    public Task<IncomingCall[]> IncomingCalls(HierarchyParams value, CancellationToken cancellationToken) =>
        RelatedCalls(value.Item, incoming: true, static (item, ranges) => new IncomingCall(item, ranges), cancellationToken);

    [JsonRpcMethod("callHierarchy/outgoingCalls", UseSingleObjectParameterDeserialization = true)]
    public Task<OutgoingCall[]> OutgoingCalls(HierarchyParams value, CancellationToken cancellationToken) =>
        RelatedCalls(value.Item, incoming: false, static (item, ranges) => new OutgoingCall(item, ranges), cancellationToken);

    private Task<T[]> RelatedCalls<T>(HierarchyItem item, bool incoming, Func<HierarchyItem, LspRange[], T> project,
        CancellationToken cancellationToken) =>
        WithAnalysisAsync<T[]>(new(new(item.Uri)), (document, analysis) =>
        {
            if (item.Data != document.Version || !HasStaticCallGraph(analysis) || analysis.FunctionCalls is not { } calls)
                return [];
            var comparer = StringComparer.OrdinalIgnoreCase;
            var declarations = analysis.Occurrences.Where(static occurrence => occurrence.Declaration)
                .ToDictionary(static occurrence => occurrence.Name, comparer);
            if (!declarations.TryGetValue(item.Name, out var selected) ||
                document.Range(selected.Start, selected.End) != item.SelectionRange)
                return [];

            return calls.Where(call => comparer.Equals(incoming ? call.Callee : call.Caller, selected.Name))
                .GroupBy(call => incoming ? call.Caller : call.Callee, comparer).Take(WorkspaceSymbolIndex.MaxResults)
                .Select(group => project(FunctionItem(item.Uri, document, analysis, declarations[group.Key]),
                    group.Take(WorkspaceSymbolIndex.MaxResults).Select(call => document.Range(call.Start, call.End)).ToArray()))
                .ToArray();
        }, cancellationToken);

    private static HierarchyItem FunctionItem(string uri, TextSnapshot document, AnalysisResponse analysis, FunctionOccurrence declaration)
    {
        var symbol = Array.Find(analysis.Functions, function => function.Start <= declaration.Start &&
            declaration.End <= function.End && StringComparer.OrdinalIgnoreCase.Equals(function.Name, declaration.Name));
        var selection = document.Range(declaration.Start, declaration.End);
        var range = symbol is null ? selection : document.Range(symbol.Start, symbol.End);
        return new(declaration.Name, 12, uri, range, selection, document.Version);
    }

    private static bool HasStaticCallGraph(AnalysisResponse analysis) => analysis is { Diagnostics.Length: 0, HasDynamicInvocation: false };

    private static FunctionOccurrence? LocalDeclarationAt(AnalysisResponse analysis, int offset)
    {
        if (FindLocalFunction(analysis, offset) is { } local)
            return local.Declaration;
        if (!HasStaticCallGraph(analysis) || analysis.FunctionCalls is not { } calls ||
            Array.Find(calls, call => call.Start <= offset && offset < call.End) is not { } nested)
            return null;
        return Array.Find(analysis.Occurrences, occurrence => occurrence.Declaration &&
            StringComparer.OrdinalIgnoreCase.Equals(occurrence.Name, nested.Callee));
    }
}
