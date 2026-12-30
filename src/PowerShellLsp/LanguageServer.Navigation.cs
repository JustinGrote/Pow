using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private const int MaxDotSources = 8;
    private const int MaxDependencyReads = 32;

    [JsonRpcMethod("textDocument/definition", UseSingleObjectParameterDeserialization = true)]
    public Task<Location?> Definition(DocumentPositionParams value, CancellationToken cancellationToken) =>
        FindDefinitionAsync(value, includeParameters: true, cancellationToken);

    [JsonRpcMethod("textDocument/declaration", UseSingleObjectParameterDeserialization = true)]
    public Task<Location?> Declaration(DocumentPositionParams value, CancellationToken cancellationToken) =>
        FindDefinitionAsync(value, includeParameters: false, cancellationToken);

    private async Task<Location?> FindDefinitionAsync(DocumentPositionParams value, bool includeParameters,
        CancellationToken cancellationToken)
    {
        var (source, immediate, call) = await WithAnalysisAsync(new(value.TextDocument), (document, analysis) =>
        {
            var source = new NavigationDocument(value.TextDocument.Uri, document, analysis);
            int offset = RequestOffset(document, value.Position);
            var location = LocalDeclarationAt(analysis, offset) is { } function
                ? source.Location(function.Start, function.End)
                : TypeLocation(source.Uri, document, analysis, offset) ??
                    (includeParameters ? LocalParameterDefinitionAt(source, offset) : null);
            return (source, location, location is null ? ExternalCallAt(source, offset) : null);
        }, cancellationToken);
        if (immediate is not null || call is null)
            return immediate;

        return await WithDependenciesAsync(source, async (scope, token) =>
        {
            var target = await ResolveImportedFunctionAsync(scope, source, call, token);
            return target is { } found ? found.Document.Location(found.Declaration.Start, found.Declaration.End) : null;
        }, cancellationToken);
    }

    private static Location? LocalParameterDefinitionAt(NavigationDocument source, int offset)
    {
        if (FindLocalParameter(source.Snapshot, source.Analysis, offset) is { } parameter)
            return source.Location(parameter.Extent.Start, parameter.Extent.End);

        if (HasStaticCallGraph(source.Analysis) && source.Analysis.ParameterVariableUses is { } uses)
            foreach (var use in uses)
                if (use.Start <= offset && offset < use.End)
                    return source.Location(use.Declaration.Start, use.Declaration.End);
        return null;
    }

    private static LocalParameter? FindLocalParameter(TextSnapshot document, AnalysisResponse analysis, int offset,
        bool matchDeclaration = false)
    {
        if (!HasStaticCallGraph(analysis))
            return null;

        foreach (var occurrence in analysis.Occurrences)
        {
            if (matchDeclaration && occurrence is
                { Declaration: true, Parameters: { } names, ParameterExtents: { } declarationExtents })
            {
                for (int i = 0; i < names.Length && i < declarationExtents.Length; i++)
                {
                    var extent = declarationExtents[i];
                    if (extent.Start <= offset && offset < extent.End)
                        return new(occurrence.Name, names[i], extent, null);
                }
            }

            if (occurrence.HasSplat || occurrence.NamedArguments is not { Length: > 0 } arguments ||
                Array.Find(arguments, argument => argument.Start <= offset && offset < argument.End) is not { } selected)
                continue;

            if (FindFunctionDeclaration(analysis, occurrence.Name) is not
                { Parameters: { } parameters, ParameterExtents: { } extents } declaration ||
                !IsExplicitNamedArgument(document, selected))
                return null;

            int index = Array.FindIndex(parameters, name => StringComparer.OrdinalIgnoreCase.Equals(name, selected.Name));
            return index >= 0 && index < extents.Length ? new(declaration.Name, parameters[index], extents[index], selected) : null;
        }
        return null;
    }

    private static bool IsExplicitNamedArgument(TextSnapshot document, NamedArgument argument) =>
        argument.End <= document.Text.Length &&
        document.Text.AsSpan(argument.Start + 1, argument.Name.Length).SequenceEqual(argument.Name);

    private static IEnumerable<(int Start, int End, bool Declaration)> LocalParameterOccurrences(
        TextSnapshot document, AnalysisResponse analysis, LocalParameter parameter, bool includeDeclaration)
    {
        if (includeDeclaration)
            yield return (parameter.Extent.Start, parameter.Extent.End, true);

        foreach (var call in analysis.Occurrences)
        {
            if (call.HasSplat || call.NamedArguments is not { } arguments ||
                !StringComparer.OrdinalIgnoreCase.Equals(call.Name, parameter.FunctionName))
                continue;

            foreach (var argument in arguments)
                if (StringComparer.OrdinalIgnoreCase.Equals(argument.Name, parameter.ParameterName) &&
                    IsExplicitNamedArgument(document, argument))
                    yield return (argument.Start, argument.End, false);
        }
    }

    private readonly record struct LocalParameter(string FunctionName, string ParameterName, ParameterExtent Extent, NamedArgument? Argument);

    [JsonRpcMethod("textDocument/references", UseSingleObjectParameterDeserialization = true)]
    public async Task<Location[]?> References(ReferenceParams value, CancellationToken cancellationToken)
    {
        var (source, local, external, immediate) =
            await WithAnalysisAsync<(NavigationDocument, FunctionOccurrence?, CommandReference?, Location[]?)>(
            new(value.TextDocument), (document, analysis) =>
        {
            var source = new NavigationDocument(value.TextDocument.Uri, document, analysis);
            int offset = RequestOffset(document, value.Position);
            var function = LocalDeclarationAt(analysis, offset);
            if (function is null && analysis.TypeInfo is { } types && FindLocalType(types, offset) is { } type)
                return (source, null, null, LocalTypeOccurrences(types, type, value.Context.IncludeDeclaration)
                    .Select(item => source.Location(item.Start, item.End)).ToArray());
            if (function is null && FindLocalVariable(document, analysis, offset) is { } variable)
                return (source, null, null, LocalVariableOccurrences(variable, value.Context.IncludeDeclaration)
                    .Select(item => source.Location(item.Start, item.End)).ToArray());
            if (function is null && FindLocalParameter(document, analysis, offset, matchDeclaration: true) is { } parameter)
                return (source, null, null, LocalParameterOccurrences(document, analysis, parameter, value.Context.IncludeDeclaration)
                    .Select(item => source.Location(item.Start, item.End)).ToArray());

            bool savedScript = IsScriptPath(LocalPath(source.Uri));
            return savedScript ? (source, function, function is null ? ExternalCallAt(source, offset) : null, null) :
                (source, null, null, function is { } known
                    ? LocalReferences(source, known.Name, value.Context.IncludeDeclaration).ToArray() : null);
        }, cancellationToken);
        if (immediate is not null || (local is null && external is null))
            return immediate;

        return await WithDependenciesAsync<Location[]?>(source, async (scope, token) =>
        {
            var target = local is { } declaration
                ? (Document: source, Declaration: declaration)
                : await ResolveImportedFunctionAsync(scope, source, external!, token);
            if (target is not { } resolved || LocalPath(resolved.Document.Uri) is not { } targetPath)
                return null;

            var name = resolved.Declaration.Name;
            var locations = LocalReferences(resolved.Document, name, value.Context.IncludeDeclaration).ToList();
            foreach (var (uri, snapshot) in scope.Open)
            {
                if (locations.Count >= WorkspaceSymbolIndex.MaxResults)
                    break;
                if (uri == resolved.Document.Uri || !IsScriptPath(LocalPath(uri)) ||
                    !snapshot.Text.Contains("PSScriptRoot", StringComparison.OrdinalIgnoreCase) ||
                    !snapshot.Text.Contains(name, StringComparison.OrdinalIgnoreCase))
                    continue;

                var consumer = uri == source.Uri ? source : await AnalyzeNavigationDocumentAsync(uri, snapshot, token);
                if (consumer.Analysis is not { Diagnostics.Length: 0, ExternalCalls: { } calls })
                    continue;
                foreach (var call in calls)
                {
                    if (!StringComparer.OrdinalIgnoreCase.Equals(call.Name, name) ||
                        !Imports(scope, consumer, call).Any(import => import is { } file &&
                            WorkspaceSymbolIndex.PathComparer.Equals(file.Path, targetPath)))
                        continue;
                    if (await ResolveImportedFunctionAsync(scope, consumer, call, token) is { } match &&
                        WorkspaceSymbolIndex.PathComparer.Equals(LocalPath(match.Document.Uri), targetPath))
                        locations.Add(consumer.Location(call.Start, call.End));
                    if (locations.Count >= WorkspaceSymbolIndex.MaxResults)
                        break;
                }
            }
            return locations.ToArray();
        }, cancellationToken);
    }

    private async Task<NavigationDocument> AnalyzeNavigationDocumentAsync(string uri, TextSnapshot snapshot, CancellationToken token)
    {
        Task<AnalysisResponse> pending;
        lock (documents)
        {
            token.ThrowIfCancellationRequested();
            pending = Analyze(snapshot, snapshot.Obsolete.Token);
        }
        return new(uri, snapshot, await pending.WaitAsync(token));
    }

    private async Task<T> WithDependenciesAsync<T>(NavigationDocument source,
        Func<DependencyScope, CancellationToken, Task<T>> resolve, CancellationToken cancellationToken)
    {
        KeyValuePair<string, TextSnapshot>[] open;
        string[] roots;
        CancellationToken obsolete;
        CancellationTokenSource pending;
        lock (documents)
        {
            if (!documents.TryGetValue(source.Uri, out var current) || !ReferenceEquals(current, source.Snapshot))
                throw new LocalRpcException("The PowerShell document changed.") { ErrorCode = -32801 };
            open = [.. documents];
            roots = [.. workspaceFolders];
            obsolete = (obsoleteWorkspace ??= new()).Token;
            pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, obsolete);
        }
        using (pending)
        {
            try
            {
                var scope = new DependencyScope(open, roots);
                var result = await resolve(scope, pending.Token);
                foreach (var disk in scope.Disk.Values)
                {
                    if (disk is not null && !WorkspaceSymbolIndex.IsCurrent(disk.File, disk.Fingerprint))
                        throw new LocalRpcException("A PowerShell dependency changed.") { ErrorCode = -32801 };
                }
                pending.Token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
            {
                throw new LocalRpcException("The PowerShell workspace changed.") { ErrorCode = -32801 };
            }
        }
    }

    private async Task<(NavigationDocument Document, FunctionOccurrence Declaration)?> ResolveImportedFunctionAsync(
        DependencyScope scope, NavigationDocument source, CommandReference call, CancellationToken token)
    {
        var imports = Imports(scope, source, call).Take(MaxDotSources + 1).ToArray();
        if (imports.Length is 0 or > MaxDotSources)
            return null;

        (NavigationDocument, FunctionOccurrence)? match = null;
        var visited = new HashSet<string>(WorkspaceSymbolIndex.PathComparer);
        foreach (var import in imports)
        {
            token.ThrowIfCancellationRequested();
            if (import is not { } dependency || WorkspaceSymbolIndex.PathComparer.Equals(dependency.Path, LocalPath(source.Uri)))
                return null;
            if (!visited.Add(dependency.Path))
                continue;
            var target = await ReadDependencyAsync(scope, dependency, token);
            if (target?.Analysis is not { Diagnostics.Length: 0, HasDynamicInvocation: false } analysis ||
                !analysis.Occurrences.Any(static occurrence => occurrence.Declaration))
                return null;
            var declaration = Array.Find(analysis.Occurrences, item => item.Declaration &&
                StringComparer.OrdinalIgnoreCase.Equals(item.Name, call.Name));
            if (declaration is null)
            {
                if (analysis.Functions.Any(function => StringComparer.OrdinalIgnoreCase.Equals(function.Name, call.Name) ||
                    function.Name.EndsWith(":" + call.Name, StringComparison.OrdinalIgnoreCase)))
                    return null;
                continue;
            }
            if (match is not null)
                return null;
            match = (target, declaration);
        }
        return match;
    }

    private async Task<NavigationDocument?> ReadDependencyAsync(DependencyScope scope, DependencyPathInfo dependency, CancellationToken token)
    {
        if (scope.ByPath.TryGetValue(dependency.Path, out var open))
            return await AnalyzeNavigationDocumentAsync(open.Key, open.Value, token);
        if (scope.Disk.TryGetValue(dependency.Path, out var cached))
            return cached?.Document;
        if (scope.Disk.Count >= MaxDependencyReads)
            return null;

        var file = new FileInfo(dependency.Path);
        scope.Disk.Add(dependency.Path, null);
        if (!IsDirectFile(dependency) || !WorkspaceSymbolIndex.TryFingerprint(file, out var fingerprint) ||
            await WorkspaceSymbolIndex.ReadScriptAsync(file, fingerprint, token) is not { } text)
            return null;
        var analysis = await worker.ExchangeAsync((stream, cancellation) => AnalysisProtocol.SendRequestAsync(stream, text, cancellation),
            AnalysisProtocol.ReceiveResponseAsync, token);
        var document = new NavigationDocument(new Uri(file.FullName).AbsoluteUri, new(0, text, positionEncoding), analysis);
        scope.Disk[dependency.Path] = new(file, fingerprint, document);
        return document;
    }

    private static IEnumerable<DependencyPathInfo?> Imports(DependencyScope scope, NavigationDocument source, CommandReference call)
    {
        if (LocalPath(source.Uri) is not { } path || Path.GetDirectoryName(path) is not { } directory)
            yield break;

        foreach (var link in source.Analysis.Links)
        {
            if (link.DotSourceStart is not { } start || start >= call.Start)
                continue;
            if (DependencyPath(directory, link.RelativePath) is not { } target || !IsScriptPath(target))
            {
                yield return null;
                continue;
            }
            var boundary = IsWithin(directory, target) ? directory :
                Array.Find(scope.Roots, root => IsWithin(root, path) && IsWithin(root, target));
            yield return boundary is null ? null : new(target, boundary);
        }
    }

    private static bool IsWithin(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }

    private static bool IsDirectFile(DependencyPathInfo dependency)
    {
        try
        {
            var current = dependency.Boundary;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return false;
            foreach (var component in Path.GetRelativePath(current, dependency.Path).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, component);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Skipped an inaccessible PowerShell dependency ({ex.GetType().Name}).");
            return false;
        }
    }

    private static bool IsScriptPath(string? path) => Path.GetExtension(path)?.Equals(".ps1", StringComparison.OrdinalIgnoreCase) == true;

    private static CommandReference? ExternalCallAt(NavigationDocument source, int offset) =>
        IsScriptPath(LocalPath(source.Uri)) && source.Analysis is { Diagnostics.Length: 0, ExternalCalls: { } calls }
            ? Array.Find(calls, call => call.Start <= offset && offset < call.End) : null;

    private static IEnumerable<Location> LocalReferences(NavigationDocument source, string name, bool includeDeclaration) =>
        KnownLocalOccurrences(source.Analysis).Where(item => (includeDeclaration || !item.Declaration) &&
            StringComparer.OrdinalIgnoreCase.Equals(item.Name, name)).Select(item => source.Location(item.Start, item.End));

    private static IEnumerable<(string Name, int Start, int End, bool Declaration)> KnownLocalOccurrences(AnalysisResponse analysis)
    {
        var local = analysis.Occurrences.Select(static item => (item.Name, item.Start, item.End, item.Declaration));
        if (HasStaticCallGraph(analysis) && analysis.FunctionCalls is { } calls)
            return local.Concat(calls.Select(static call => (call.Callee, call.Start, call.End, false)));
        return local;
    }

    private sealed record NavigationDocument(string Uri, TextSnapshot Snapshot, AnalysisResponse Analysis)
    {
        internal Location Location(int start, int end) => new(Uri, Snapshot.Range(start, end));
    }
    private sealed record DependencyPathInfo(string Path, string Boundary);
    private sealed record DiskDependency(FileInfo File, WorkspaceSymbolIndex.Fingerprint Fingerprint, NavigationDocument Document);

    private sealed class DependencyScope(KeyValuePair<string, TextSnapshot>[] open, string[] roots)
    {
        internal KeyValuePair<string, TextSnapshot>[] Open { get; } = open;
        internal string[] Roots { get; } = roots;
        internal Dictionary<string, DiskDependency?> Disk { get; } = new(WorkspaceSymbolIndex.PathComparer);
        internal Dictionary<string, KeyValuePair<string, TextSnapshot>> ByPath { get; } = OpenPaths(open);

        private static Dictionary<string, KeyValuePair<string, TextSnapshot>> OpenPaths(KeyValuePair<string, TextSnapshot>[] documents)
        {
            var paths = new Dictionary<string, KeyValuePair<string, TextSnapshot>>(WorkspaceSymbolIndex.PathComparer);
            foreach (var item in documents)
                if (LocalPath(item.Key) is { } path)
                    paths.TryAdd(path, item);
            return paths;
        }
    }
}
