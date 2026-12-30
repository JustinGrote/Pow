using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private WorkspaceDiagnosticState? workspaceDiagnosticState;

    [JsonRpcMethod("workspace/diagnostic", UseSingleObjectParameterDeserialization = true)]
    public async Task<WorkspaceDiagnosticReport> WorkspaceDiagnostics(WorkspaceDiagnosticParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (workspaceDiagnosticState is not { } diagnostics)
            throw new LocalRpcException("Workspace diagnostics were not enabled.") { ErrorCode = -32601 };
        if (value.PreviousResultIds is null)
            throw new LocalRpcException("Workspace diagnostics require previousResultIds.") { ErrorCode = -32602 };

        CancellationToken obsolete;
        CancellationTokenSource pending;
        lock (documents)
        {
            EnsureRunning();
            obsolete = (obsoleteWorkspace ??= new()).Token;
            pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, obsolete);
        }

        using (pending)
        {
            var token = pending.Token;
            await using var progress = await BeginWorkDoneProgressAsync(value.WorkDoneToken, "Analyzing PowerShell workspace diagnostics");
            try
            {
                await diagnostics.Gate.WaitAsync(token);
                try
                {
                    return await PullWorkspaceDiagnosticsAsync(diagnostics, value.PreviousResultIds, token);
                }
                finally
                {
                    diagnostics.Gate.Release();
                }
            }
            catch (OperationCanceledException) when (obsolete.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw ObsoleteWorkspaceDiagnostics();
            }
        }
    }

    private async Task<WorkspaceDiagnosticReport> PullWorkspaceDiagnosticsAsync(WorkspaceDiagnosticState diagnostics,
        PreviousDiagnosticResult[] previousResults, CancellationToken token)
    {
        string[] roots;
        KeyValuePair<string, TextSnapshot>[] open;
        Dictionary<string, DiskDiagnostic> cached;
        RunspaceRules? runspace;
        int generation;
        lock (documents)
        {
            token.ThrowIfCancellationRequested();
            runspace = runspaceRules;
            roots = [.. workspaceFolders];
            open = [.. documents];
            cached = new(diagnostics.Disk, WorkspaceSymbolIndex.PathComparer);
            generation = diagnostics.Generation;
        }

        var previous = new Dictionary<string, PreviousDiagnosticResult>(WorkspaceSymbolIndex.PathComparer);
        foreach (var result in previousResults.Take(2 * (WorkspaceSymbolIndex.MaxFiles + MaxOpenDocuments)))
        {
            token.ThrowIfCancellationRequested();
            if (result?.Value is not null && result.Uri is { } uri && !uri.AsSpan().ContainsAny('?', '#') &&
                LocalPath(uri) is { } path)
                previous.TryAdd(path, result);
        }

        var paths = new HashSet<string>(WorkspaceSymbolIndex.PathComparer);
        var items = new List<WorkspaceDocumentDiagnosticReport>();
        var openPaths = open.Select(static item => LocalPath(item.Key)).OfType<string>()
            .Where(path => WorkspaceSymbolIndex.IsPowerShellFile(Path.GetExtension(path)) &&
                roots.Any(root => IsWithin(root, path)))
            .ToHashSet(WorkspaceSymbolIndex.PathComparer);
        var files = await Task.Run(() => WorkspaceSymbolIndex.Collect(
            roots.Where(IsDirectDiagnosticPath).ToArray(), openPaths, token), token);
        var configuration = CaptureSpecterConfiguration();
        var settings = new Dictionary<string, SpecterOptions>(WorkspaceSymbolIndex.PathComparer);
        foreach (string path in openPaths.Concat(files.Keys).Distinct(WorkspaceSymbolIndex.PathComparer))
        {
            token.ThrowIfCancellationRequested();
            settings[path] = configuration.ForFile(path);
        }

        // An open overlay owns the URI, version, and result ID, including when its text is unsaved.
        foreach (var (uri, snapshot) in open)
        {
            token.ThrowIfCancellationRequested();
            if (LocalPath(uri) is not { } path || !WorkspaceSymbolIndex.IsPowerShellFile(Path.GetExtension(path)) ||
                !roots.Any(root => IsWithin(root, path)) || !paths.Add(path))
                continue;

            Task<AnalysisResponse> analysis;
            lock (documents)
            {
                token.ThrowIfCancellationRequested();
                analysis = Analyze(snapshot, snapshot.Obsolete.Token);
            }
            var result = await analysis.WaitAsync(token);
            Task<RuleFinding[]> rules;
            lock (documents)
            {
                token.ThrowIfCancellationRequested();
                rules = AnalyzeRules(snapshot, path, snapshot.Obsolete.Token, settings[path]);
            }
            var findings = await rules.WaitAsync(token);
            lock (documents)
            {
                token.ThrowIfCancellationRequested();
                // A configuration change can replace the rule task while this scan waits for it.
                if (snapshot.Rules != rules)
                    throw ObsoleteWorkspaceDiagnostics();
                AddReport(path, uri, snapshot.Version, GetDocumentDiagnosticReport(snapshot, result, findings));
            }
        }

        var disk = new Dictionary<string, DiskDiagnostic>(WorkspaceSymbolIndex.PathComparer);
        foreach (var (path, file) in files)
        {
            token.ThrowIfCancellationRequested();
            if (!WorkspaceSymbolIndex.TryFingerprint(file, out var fingerprint))
                continue;
            if (!IsDirectDiagnosticPath(path) || !WorkspaceSymbolIndex.IsCurrent(file, fingerprint))
                throw ObsoleteWorkspaceDiagnostics();
            string configurationKey = ConfigurationKey(settings[path]);
            if (!cached.TryGetValue(path, out var entry) || entry.Fingerprint != fingerprint || entry.ConfigurationKey != configurationKey)
            {
                if (await WorkspaceSymbolIndex.ReadScriptAsync(file, fingerprint, token) is not { } text)
                {
                    if (!WorkspaceSymbolIndex.IsCurrent(file, fingerprint))
                        throw ObsoleteWorkspaceDiagnostics();
                    continue;
                }
                var result = await worker.ExchangeAsync(
                    (stream, cancellation) => AnalysisProtocol.SendRequestAsync(stream, text, cancellation),
                    AnalysisProtocol.ReceiveResponseAsync, token);
                var findings = await AnalyzeRulesAsync(text, path, runspace, token, settings[path]);
                var snapshot = new TextSnapshot(0, text, positionEncoding);
                entry = new(fingerprint, GetDocumentDiagnosticReport(snapshot, result, findings), configurationKey);
                // Cache each file as it finishes, so a scan canceled by an edit does not discard the work.
                lock (documents)
                {
                    if (generation == diagnostics.Generation)
                        diagnostics.Disk[path] = entry;
                }
            }
            disk.Add(path, entry);
            paths.Add(path);
            string uri = previous.TryGetValue(path, out var old) ? old.Uri : new Uri(path).AbsoluteUri;
            AddReport(path, uri, null, entry.Report);
        }

        foreach (var (path, entry) in disk)
        {
            token.ThrowIfCancellationRequested();
            if (!IsDirectDiagnosticPath(path) || !WorkspaceSymbolIndex.IsCurrent(files[path], entry.Fingerprint))
                throw ObsoleteWorkspaceDiagnostics();
        }

        lock (documents)
        {
            token.ThrowIfCancellationRequested();
            foreach (var (path, old) in previous)
            {
                if (!paths.Contains(path) && diagnostics.Reported.Contains(path))
                {
                    items.Add(new(old.Uri, documents.GetValueOrDefault(old.Uri)?.Version, "full", null, []));
                    // Retain pending clears only while the client continues to send a previous ID.
                    paths.Add(path);
                }
            }
            diagnostics.Reported = paths;
            if (generation == diagnostics.Generation)
                diagnostics.Disk = disk;
        }
        return new([.. items]);

        void AddReport(string path, string uri, int? version, DiagnosticReport report)
        {
            bool unchanged = previous.TryGetValue(path, out var old) && old.Value == report.ResultId;
            items.Add(new(uri, version, unchanged ? "unchanged" : "full", report.ResultId, unchanged ? null : report.Items));
        }
    }

    private static bool IsDirectDiagnosticPath(string path) => IsDirectFile(new(path, Path.GetPathRoot(path)!));

    private static LocalRpcException ObsoleteWorkspaceDiagnostics() => new("The PowerShell workspace changed.")
    {
        ErrorCode = -32802,
        ErrorData = new DiagnosticCancellationData(true),
    };

    private sealed record DiskDiagnostic(WorkspaceSymbolIndex.Fingerprint Fingerprint, DiagnosticReport Report, string ConfigurationKey);

    private sealed class WorkspaceDiagnosticState
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal Dictionary<string, DiskDiagnostic> Disk = new(WorkspaceSymbolIndex.PathComparer);
        internal HashSet<string> Reported = new(WorkspaceSymbolIndex.PathComparer);
        // Changes whenever cached entries are discarded, so scans that started earlier do not store stale entries.
        internal int Generation;

        internal void Discard(IEnumerable<string>? paths = null)
        {
            Generation++;
            if (paths is null)
                Disk.Clear();
            else
                foreach (var path in paths)
                    Disk.Remove(path);
        }
    }
}
