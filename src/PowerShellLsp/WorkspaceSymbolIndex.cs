using PowerShellLsp.Worker;

internal sealed class WorkspaceSymbolIndex(PowerShellWorker worker, PositionEncoding positionEncoding)
{
    private const int MaxEntries = 8192;
    internal const int MaxFiles = 512;
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxIndexBytes = 8 * 1024 * 1024;
    private const int MaxSymbolsPerFile = 256;
    private const int MaxCallsPerFile = 1024;
    internal const int MaxResults = 256;
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, IndexEntry> cache = new(PathComparer);

    internal void Invalidate(string[] paths)
    {
        lock (cache)
            foreach (var path in paths)
                cache.Remove(path);
    }

    internal async Task<SymbolInformation[]> SearchAsync(string[] roots, HashSet<string> excluded, string query,
        int limit, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var matches = new List<SymbolInformation>();
            foreach (var (path, file) in await CollectAsync(roots, excluded, cancellationToken))
            {
                if (await GetEntryAsync(path, file, cancellationToken) is not { } item)
                    continue;
                matches.AddRange(item.Symbols.Where(symbol => Matches(symbol.Name, query)).Take(limit - matches.Count));
                if (matches.Count == limit)
                    break;
            }
            return matches.ToArray();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Indexes every eligible file under the roots within the scan limits.</summary>
    internal async Task<WorkspaceFile[]> GetFilesAsync(string[] roots, HashSet<string> excluded,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var files = new List<WorkspaceFile>();
            foreach (var (path, file) in await CollectAsync(roots, excluded, cancellationToken))
                if (await GetEntryAsync(path, file, cancellationToken) is { } item)
                    files.Add(item.File);
            return files.ToArray();
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Dictionary<string, FileInfo>> CollectAsync(string[] roots, HashSet<string> excluded,
        CancellationToken cancellationToken)
    {
        var files = await Task.Run(() => Collect(roots, excluded, cancellationToken), cancellationToken);
        lock (cache)
            foreach (var previous in cache.Keys.Where(path => !files.ContainsKey(path)).ToArray())
                cache.Remove(previous);
        return files;
    }

    private async Task<IndexEntry?> GetEntryAsync(string path, FileInfo file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fingerprint = new Fingerprint(file.Length, file.LastWriteTimeUtc);
        IndexEntry? item;
        lock (cache)
            cache.TryGetValue(path, out item);
        if (item is not null && item.Fingerprint == fingerprint)
            return item;
        if (await IndexAsync(file, fingerprint, cancellationToken) is not { } entry)
            return null;
        lock (cache)
        {
            cancellationToken.ThrowIfCancellationRequested();
            cache[path] = entry;
        }
        return entry;
    }

    private async Task<IndexEntry?> IndexAsync(FileInfo file, Fingerprint fingerprint, CancellationToken cancellationToken)
    {
        if (await ReadScriptAsync(file, fingerprint, cancellationToken) is not { } text)
            return null;

        var result = await worker.ExchangeAsync(
            (stream, token) => AnalysisProtocol.SendRequestAsync(stream, text, token, symbolsOnly: true),
            AnalysisProtocol.ReceiveResponseAsync, cancellationToken);
        if (!IsCurrent(file, fingerprint))
            return null;

        var snapshot = new TextSnapshot(0, text, positionEncoding);
        var uri = new Uri(file.FullName).AbsoluteUri;
        return new(fingerprint, GetSymbols(uri, snapshot, result).Take(MaxSymbolsPerFile).ToArray(),
            WorkspaceFile.Create(uri, null, snapshot, result, MaxCallsPerFile) with { DiskFingerprint = fingerprint });
    }

    internal static async Task<string?> ReadScriptAsync(FileInfo file, Fingerprint fingerprint, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan));
            var buffer = new char[checked((int)fingerprint.Length + 1)];
            int length = await reader.ReadBlockAsync(buffer, cancellationToken);
            if (length == buffer.Length)
                return null;
            return new string(buffer, 0, length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Skipped a workspace script that could not be read ({ex.GetType().Name}).");
            return null;
        }
    }

    internal static bool IsCurrent(FileInfo file, Fingerprint fingerprint)
    {
        try
        {
            file.Refresh();
            return TryFingerprint(file, out var current) && current == fingerprint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"A workspace script could not be checked after indexing ({ex.GetType().Name}).");
            return false;
        }
    }

    internal static Dictionary<string, FileInfo> Collect(string[] roots, HashSet<string> excluded,
        CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, FileInfo>(PathComparer);
        var visited = new HashSet<string>(PathComparer);
        var pending = new Queue<DirectoryInfo>(roots.Select(static root => new DirectoryInfo(root)));
        int entries = 0;
        long bytes = 0;
        while (pending.TryDequeue(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(directory.FullName))
                continue;
            try
            {
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                foreach (var item in directory.EnumerateFileSystemInfos())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++entries > MaxEntries)
                        return files;
                    if (item is DirectoryInfo child && child.Name is not (".git" or ".hg" or "node_modules" or "bin" or "obj") &&
                        (child.Attributes & FileAttributes.ReparsePoint) == 0)
                        pending.Enqueue(child);
                    else if (item is FileInfo file && !excluded.Contains(file.FullName) &&
                        IsPowerShellFile(file.Extension) && TryFingerprint(file, out var fingerprint) &&
                        bytes + fingerprint.Length <= MaxIndexBytes && files.TryAdd(file.FullName, file))
                    {
                        bytes += fingerprint.Length;
                        if (files.Count == MaxFiles)
                            return files;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Skipped an inaccessible workspace directory ({ex.GetType().Name}).");
            }
        }
        return files;
    }

    internal static bool TryFingerprint(FileInfo file, out Fingerprint value)
    {
        value = default;
        if (!file.Exists || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            file.Length is <= 0 or > MaxFileBytes)
            return false;
        value = new(file.Length, file.LastWriteTimeUtc);
        return true;
    }

    internal static bool IsPowerShellFile(string extension) => extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".psm1", StringComparison.OrdinalIgnoreCase) || extension.Equals(".psd1", StringComparison.OrdinalIgnoreCase);

    private static bool Matches(string name, string query)
    {
        int next = 0;
        foreach (char character in name)
        {
            if (next < query.Length && char.ToUpperInvariant(character) == char.ToUpperInvariant(query[next]))
                next++;
        }
        return next == query.Length;
    }

    internal static IEnumerable<SymbolInformation> GetSymbols(string uri, TextSnapshot snapshot, AnalysisResponse result,
        string query = "")
    {
        foreach (var function in result.Functions)
            if (query.Length == 0 || Matches(function.Name, query))
                yield return new(function.Name, 12, new(uri, snapshot.Range(function.Start, function.End)));

        if (result.TypeInfo is { } info)
            foreach (var type in info.Definitions)
                if (query.Length == 0 || Matches(type.Name, query))
                    yield return new(type.Name, TypeKind(type), new(uri, snapshot.Range(type.Start, type.End)));
    }

    internal static int TypeKind(TypeSymbol type) => type.IsEnum ? 10 : 5;

    internal readonly record struct Fingerprint(long Length, DateTime WriteTimeUtc);
    private sealed record IndexEntry(Fingerprint Fingerprint, SymbolInformation[] Symbols, WorkspaceFile File);
}

/// <summary>A name and its source range in a workspace file, used for cross-file navigation.</summary>
internal sealed record WorkspaceName(string Name, int Start, LspRange Range);

/// <summary>Function declarations and plain command calls of an open buffer or indexed disk file.</summary>
internal sealed record WorkspaceFile(string Uri, int? Version, WorkspaceName[] Functions, WorkspaceName[] Calls)
{
    internal WorkspaceSymbolIndex.Fingerprint? DiskFingerprint { get; init; }
    internal bool Declares(string name) =>
        Array.Exists(Functions, function => StringComparer.OrdinalIgnoreCase.Equals(function.Name, name));

    internal static WorkspaceFile Create(string uri, int? version, TextSnapshot snapshot, AnalysisResponse result,
        int maxCalls = AnalysisProtocol.MaximumCommandCalls)
    {
        if (result.Diagnostics.Any(static diagnostic => diagnostic.Code == AnalysisProtocol.StaticParseDeferredCode))
            return new(uri, version, [], []);
        var functions = result.Functions.Where(static function => !function.IsMember).Select(function =>
        {
            int start = function.NameStart ?? function.Start;
            return new WorkspaceName(Unscope(function.Name), start, snapshot.Range(start, function.NameEnd ?? function.End));
        }).ToArray();
        var calls = (result.CommandCalls ?? []).Take(maxCalls)
            .Select(call => new WorkspaceName(call.Name, call.Start, snapshot.Range(call.Start, call.End))).ToArray();
        return new(uri, version, functions, calls);
    }

    internal static string Unscope(string name)
    {
        int colon = name.IndexOf(':');
        return colon >= 0 && name[..colon].ToLowerInvariant() is "global" or "local" or "private" or "script"
            ? name[(colon + 1)..] : name;
    }
}
