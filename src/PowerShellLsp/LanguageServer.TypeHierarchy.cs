using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    [JsonRpcMethod("textDocument/typeDefinition", UseSingleObjectParameterDeserialization = true)]
    public Task<Location?> TypeDefinition(DocumentPositionParams value, CancellationToken cancellationToken) =>
        WithAnalysisAsync(new(value.TextDocument), (document, result) =>
            TypeLocation(value.TextDocument.Uri, document, result, RequestOffset(document, value.Position)), cancellationToken);

    [JsonRpcMethod("textDocument/implementation", UseSingleObjectParameterDeserialization = true)]
    public Task<Location[]> Implementation(DocumentPositionParams value, CancellationToken cancellationToken) =>
        WithAnalysisAsync<Location[]>(new(value.TextDocument), (document, result) =>
        {
            int offset = RequestOffset(document, value.Position);
            if (result.TypeInfo is not { } info || FindLocalType(info, offset) is not { IsEnum: false } selected)
                return [];
            var types = LocalClasses(info);
            return TryGetAcyclicParent(selected, types, out _)
                ? DirectSubtypes(selected, types).Select(type => TypeLocation(value.TextDocument.Uri, document, type)).ToArray()
                : [];
        }, cancellationToken);

    [JsonRpcMethod("textDocument/prepareTypeHierarchy", UseSingleObjectParameterDeserialization = true)]
    public Task<HierarchyItem[]> PrepareTypeHierarchy(DocumentPositionParams value, CancellationToken cancellationToken) =>
        WithAnalysisAsync<HierarchyItem[]>(new(value.TextDocument), (document, result) =>
            FindLocalType(result.TypeInfo, RequestOffset(document, value.Position)) is { } type
                ? [TypeItem(value.TextDocument.Uri, document, type)] : [], cancellationToken);

    [JsonRpcMethod("typeHierarchy/supertypes", UseSingleObjectParameterDeserialization = true)]
    public Task<HierarchyItem[]> Supertypes(HierarchyParams value, CancellationToken cancellationToken) =>
        RelatedTypes(value.Item, parents: true, cancellationToken);

    [JsonRpcMethod("typeHierarchy/subtypes", UseSingleObjectParameterDeserialization = true)]
    public Task<HierarchyItem[]> Subtypes(HierarchyParams value, CancellationToken cancellationToken) =>
        RelatedTypes(value.Item, parents: false, cancellationToken);

    private Task<HierarchyItem[]> RelatedTypes(HierarchyItem item, bool parents, CancellationToken cancellationToken) =>
        WithAnalysisAsync<HierarchyItem[]>(new(new(item.Uri)), (document, result) =>
        {
            if (item.Data != document.Version || result.TypeInfo is not { } info)
                return [];
            var types = LocalClasses(info);
            if (!types.TryGetValue(item.Name, out var selected) ||
                document.Range(selected.NameStart, selected.NameEnd) != item.SelectionRange ||
                !TryGetAcyclicParent(selected, types, out var parent))
                return [];

            if (parents)
                return parent is null ? [] : [TypeItem(item.Uri, document, parent)];
            return DirectSubtypes(selected, types)
                .Select(type => TypeItem(item.Uri, document, type)).ToArray();
        }, cancellationToken);

    private static Dictionary<string, TypeSymbol> LocalClasses(TypeAnalysis info) =>
        info.Definitions.Where(static type => !type.IsEnum)
            .ToDictionary(static type => type.Name, StringComparer.OrdinalIgnoreCase);

    private static bool TryGetAcyclicParent(TypeSymbol selected, Dictionary<string, TypeSymbol> types, out TypeSymbol? parent)
    {
        parent = ParentOf(selected);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { selected.Name };
        for (var ancestor = parent; ancestor is not null; ancestor = ParentOf(ancestor))
        {
            if (!seen.Add(ancestor.Name))
                return false;
        }
        return true;

        TypeSymbol? ParentOf(TypeSymbol type) =>
            type.BaseName is { } name && types.TryGetValue(name, out var found) ? found : null;
    }

    private static IEnumerable<TypeSymbol> DirectSubtypes(TypeSymbol selected, Dictionary<string, TypeSymbol> types) =>
        types.Values.Where(type => StringComparer.OrdinalIgnoreCase.Equals(type.BaseName, selected.Name));

    private static Location? TypeLocation(string uri, TextSnapshot document, AnalysisResponse result, int offset) =>
        FindLocalType(result.TypeInfo, offset) is { } type ? TypeLocation(uri, document, type) : null;

    private static Location TypeLocation(string uri, TextSnapshot document, TypeSymbol type) =>
        new(uri, document.Range(type.NameStart, type.NameEnd));

    private static TypeSymbol? FindLocalType(TypeAnalysis? info, int offset)
    {
        if (info is null)
            return null;
        var declaration = Array.Find(info.Definitions, type => type.NameStart <= offset && offset < type.NameEnd);
        if (declaration is not null)
            return declaration;
        var use = Array.Find(info.References, reference => reference.Start <= offset && offset < reference.End);
        return use is null ? null : Array.Find(info.Definitions, type => StringComparer.OrdinalIgnoreCase.Equals(type.Name, use.Name));
    }

    private static IEnumerable<(int Start, int End, bool Declaration)> LocalTypeOccurrences(
        TypeAnalysis info, TypeSymbol type, bool includeDeclaration)
    {
        if (includeDeclaration)
            yield return (type.NameStart, type.NameEnd, true);
        foreach (var reference in info.References)
            if (StringComparer.OrdinalIgnoreCase.Equals(reference.Name, type.Name))
                yield return (reference.Start, reference.End, false);
    }

    private static HierarchyItem TypeItem(string uri, TextSnapshot document, TypeSymbol type) =>
        new(type.Name, WorkspaceSymbolIndex.TypeKind(type), uri, document.Range(type.Start, type.End),
            document.Range(type.NameStart, type.NameEnd), document.Version);
}
