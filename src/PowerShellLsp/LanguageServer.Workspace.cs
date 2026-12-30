using System.Text.Json;
using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private const long WorkspaceModelLifetimeMilliseconds = 5000;
    private WorkspaceModel? workspaceModel;

    private sealed record WorkspaceModel(CancellationToken Generation, Task<(WorkspaceFile[] Files, long Completed)> Build);

    /// <summary>A function reference with the offset that identifies it in its document version.</summary>
    private sealed record FunctionReference(string Uri, int? Version, int Start, LspRange Range,
        WorkspaceSymbolIndex.Fingerprint? DiskFingerprint)
    {
        internal Location Location => new(Uri, Range);
    }

    /// <summary>
    /// Returns open buffers, then indexed workspace files that aren't open. A model is shared until the workspace
    /// changes or briefly expires, so disk edits made without file watching are picked up on a later request.
    /// </summary>
    private async Task<WorkspaceFile[]> GetWorkspaceFilesAsync(JsonElement workDoneToken, CancellationToken cancellationToken)
    {
        Task<(WorkspaceFile[] Files, long Completed)> build;
        CancellationToken obsolete;
        bool started = false;
        lock (documents)
        {
            obsolete = (obsoleteWorkspace ??= new()).Token;
            if (workspaceModel is { Build: { IsFaulted: false, IsCanceled: false } current } model &&
                model.Generation == obsolete && (!current.IsCompleted ||
                    Environment.TickCount64 - current.Result.Completed < WorkspaceModelLifetimeMilliseconds))
                build = current;
            else
            {
                KeyValuePair<string, TextSnapshot>[] open = [.. documents];
                string[] roots = [.. workspaceFolders];
                var index = roots.Length > 0 ? workspaceIndex ??= new(worker, positionEncoding) : null;
                build = BuildWorkspaceModelAsync(open, roots, index, obsolete);
                workspaceModel = new(obsolete, build);
                started = true;
            }
        }

        try
        {
            WorkspaceFile[] files;
            await using (started && workDoneToken.ValueKind != JsonValueKind.Undefined
                ? await BeginWorkDoneProgressAsync(workDoneToken, "Indexing PowerShell workspace") : default)
                files = (await build.WaitAsync(cancellationToken)).Files;
            obsolete.ThrowIfCancellationRequested();
            return files;
        }
        catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
        {
            throw new LocalRpcException("The PowerShell workspace changed.") { ErrorCode = -32801 };
        }
    }

    private async Task<(WorkspaceFile[] Files, long Completed)> BuildWorkspaceModelAsync(KeyValuePair<string, TextSnapshot>[] open, string[] roots,
        WorkspaceSymbolIndex? index, CancellationToken obsolete)
    {
        await Task.Yield();
        var files = new List<WorkspaceFile>();
        foreach (var (uri, snapshot) in open)
        {
            Task<AnalysisResponse> analysis;
            lock (documents)
            {
                obsolete.ThrowIfCancellationRequested();
                analysis = Analyze(snapshot, snapshot.Obsolete.Token);
            }
            files.Add(WorkspaceFile.Create(uri, snapshot.Version, snapshot, await analysis.WaitAsync(obsolete)));
        }
        if (index is not null)
        {
            var excluded = open.Select(static item => LocalPath(item.Key)).OfType<string>()
                .ToHashSet(WorkspaceSymbolIndex.PathComparer);
            files.AddRange(await index.GetFilesAsync(roots, excluded, obsolete));
        }
        return ([.. files], Environment.TickCount64);
    }

    private void EnsureCurrent(NavigationDocument source)
    {
        lock (documents)
        {
            if (!documents.TryGetValue(source.Uri, out var current) || !ReferenceEquals(current, source.Snapshot))
                throw new LocalRpcException("The PowerShell document changed.") { ErrorCode = -32801 };
        }
    }

    /// <summary>Finds the source call at an offset that names a function this document doesn't declare.</summary>
    private static CommandReference? UndeclaredCallAt(NavigationDocument source, int offset) =>
        source.Analysis.CommandCalls is { } calls &&
        Array.Find(calls, call => call.Start <= offset && offset < call.End) is { } call &&
        !source.Analysis.Functions.Any(function => !function.IsMember &&
            StringComparer.OrdinalIgnoreCase.Equals(WorkspaceFile.Unscope(function.Name), call.Name))
            ? call : null;

    private static HashSet<string> DeclaringFiles(WorkspaceFile[] files, string sourceUri, string name) =>
        files.Where(file => file.Uri != sourceUri && file.Declares(name)).Select(static file => file.Uri)
            .ToHashSet(StringComparer.Ordinal);

    private static object? WorkspaceDefinition(WorkspaceFile[] files, HashSet<string> targets, string name)
    {
        var locations = files.Where(file => targets.Contains(file.Uri)).SelectMany(file => file.Functions
                .Where(function => StringComparer.OrdinalIgnoreCase.Equals(function.Name, name))
                .Select(function => new Location(file.Uri, function.Range)))
            .Take(WorkspaceSymbolIndex.MaxResults).ToArray();
        return locations switch
        {
            [] => null,
            [var single] => single,
            _ => locations,
        };
    }

    /// <summary>
    /// Collects calls of a function across the workspace. The targets are the files whose declaration is selected;
    /// files that declare their own function with the same name are skipped.
    /// </summary>
    private static List<FunctionReference> FunctionReferences(WorkspaceFile[] files, NavigationDocument source, string name,
        HashSet<string> targets, bool includeDeclaration)
    {
        var references = new List<FunctionReference>();
        var seen = new HashSet<(string, int)>();
        void Add(string uri, int? version, int start, LspRange range, WorkspaceSymbolIndex.Fingerprint? fingerprint = null)
        {
            if (references.Count < WorkspaceSymbolIndex.MaxResults && seen.Add((uri, start)))
                references.Add(new(uri, version, start, range, fingerprint));
        }

        int version = source.Snapshot.Version;
        if (targets.Contains(source.Uri))
        {
            foreach (var item in KnownLocalOccurrences(source.Analysis))
                if ((includeDeclaration || !item.Declaration) && StringComparer.OrdinalIgnoreCase.Equals(item.Name, name))
                    Add(source.Uri, version, item.Start, source.Snapshot.Range(item.Start, item.End));
        }
        foreach (var call in source.Analysis.CommandCalls ?? [])
            if (StringComparer.OrdinalIgnoreCase.Equals(call.Name, name))
                Add(source.Uri, version, call.Start, source.Snapshot.Range(call.Start, call.End));

        foreach (var file in files)
        {
            bool target = targets.Contains(file.Uri);
            if (file.Uri == source.Uri || (!target && file.Declares(name)))
                continue;
            if (target && includeDeclaration)
                foreach (var function in file.Functions)
                    if (StringComparer.OrdinalIgnoreCase.Equals(function.Name, name))
                        Add(file.Uri, file.Version, function.Start, function.Range, file.DiskFingerprint);
            foreach (var call in file.Calls)
                if (StringComparer.OrdinalIgnoreCase.Equals(call.Name, name))
                    Add(file.Uri, file.Version, call.Start, call.Range, file.DiskFingerprint);
        }
        return references;
    }
}
