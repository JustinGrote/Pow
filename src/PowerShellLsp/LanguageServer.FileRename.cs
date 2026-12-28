using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private const int MaxFileRenameEdits = 256;
    private bool fileRename;

    [JsonRpcMethod("workspace/willRenameFiles", UseSingleObjectParameterDeserialization = true)]
    public async Task<WorkspaceEdit?> WillRenameFiles(FileRenameParams value, CancellationToken cancellationToken)
    {
        EnsureRunning();
        if (!fileRename || value.Files is not [{ } file] ||
            RenameLocalPath(file.OldUri) is not { } oldPath || RenameLocalPath(file.NewUri) is not { } newPath ||
            !IsScriptPath(oldPath) || !IsScriptPath(newPath) || !IsRenamePathComponent(Path.GetFileName(newPath)) ||
            WorkspaceSymbolIndex.PathComparer.Equals(oldPath, newPath))
            return null;

        KeyValuePair<string, TextSnapshot>[] open;
        string[] roots;
        CancellationToken obsolete;
        CancellationTokenSource waiting;
        lock (documents)
        {
            roots = workspaceFolders.Where(root => IsWithinRenameRoot(root, oldPath) && IsWithinRenameRoot(root, newPath)).ToArray();
            if (roots.Length == 0 || documents.Count == 0)
                return null;
            open = [.. documents];
            obsolete = (obsoleteWorkspace ??= new()).Token;
            waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, obsolete);
        }

        using (waiting)
        {
            try
            {
                var token = waiting.Token;
                token.ThrowIfCancellationRequested();
                if (!IsDirectRenamePath(oldPath) || !IsDirectRenamePath(newPath, destination: true))
                    return null;

                var changes = new List<(string Path, TextSnapshot Snapshot, TextDocumentEdit Edit)>();
                var seen = new HashSet<string>(WorkspaceSymbolIndex.PathComparer);
                int editCount = 0;
                foreach (var (uri, snapshot) in open)
                {
                    token.ThrowIfCancellationRequested();
                    if (RenameLocalPath(uri) is not { } path || Path.GetDirectoryName(path) is not { } directory ||
                        WorkspaceSymbolIndex.PathComparer.Equals(path, oldPath) || !roots.Any(root => IsWithinRenameRoot(root, path)))
                        continue;
                    if (!seen.Add(path))
                        return null; // Two client snapshots for the same path cannot be edited safely.
                    if (!snapshot.Text.Contains("PSScriptRoot", StringComparison.OrdinalIgnoreCase) || !IsDirectRenamePath(path))
                        continue;

                    string relative = Path.GetRelativePath(directory, newPath);
                    if (!IsSimpleRenamePath(relative.AsSpan(), Path.DirectorySeparatorChar) ||
                        !WorkspaceSymbolIndex.PathComparer.Equals(DependencyPath(directory, relative), newPath))
                        continue;
                    var caller = await AnalyzeNavigationDocumentAsync(uri, snapshot, token);
                    if (caller.Analysis.Diagnostics.Length != 0)
                        continue;

                    var edits = new List<(int Start, int End, TextEdit Edit)>();
                    int newLength = snapshot.Text.Length;
                    foreach (var link in caller.Analysis.Links)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!TryRenameLinkPath(snapshot.Text, link, out int start, out int end, out char separator) ||
                            !WorkspaceSymbolIndex.PathComparer.Equals(DependencyPath(directory, link.RelativePath), oldPath))
                            continue;

                        string replacement = relative.Replace(Path.DirectorySeparatorChar, separator);
                        var range = snapshot.Range(start, end);
                        if (range.Start.Line != range.End.Line || snapshot.OffsetAt(range.Start) != start ||
                            snapshot.OffsetAt(range.End) != end || ++editCount > MaxFileRenameEdits)
                            return null;
                        newLength += replacement.Length - (end - start);
                        edits.Add((start, end, new(range, replacement)));
                    }

                    if (edits.Count == 0)
                        continue;
                    edits.Sort(static (left, right) => left.Start.CompareTo(right.Start));
                    if (newLength > AnalysisProtocol.MaximumTextLength)
                        return null;
                    for (int i = 1; i < edits.Count; i++)
                        if (edits[i - 1].End > edits[i].Start)
                            return null;
                    changes.Add((path, snapshot, new(new(uri, snapshot.Version), edits.Select(static item => item.Edit).ToArray())));
                }

                if (changes.Count == 0 || !IsDirectRenamePath(oldPath) || !IsDirectRenamePath(newPath, destination: true) ||
                    changes.Exists(change => !IsDirectRenamePath(change.Path)))
                    return null;
                lock (documents)
                {
                    token.ThrowIfCancellationRequested();
                    if (changes.Exists(change => !documents.TryGetValue(change.Edit.TextDocument.Uri, out var current) ||
                        !ReferenceEquals(current, change.Snapshot)))
                        throw new LocalRpcException("A PowerShell caller changed.") { ErrorCode = -32801 };
                    return new(changes.Select(static change => change.Edit).ToArray());
                }
            }
            catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
            {
                throw new LocalRpcException("The PowerShell workspace changed.") { ErrorCode = -32801 };
            }
        }
    }

    private static bool TryRenameLinkPath(string text, FileLink link, out int start, out int end, out char separator)
    {
        start = end = 0;
        separator = default;
        if (link.Start < 0 || link.End > text.Length || link.End <= link.Start || link.End - link.Start < 2)
            return false;
        var literal = text.AsSpan(link.Start, link.End - link.Start);
        if (literal[0] != '"' || literal[^1] != '"')
            return false;
        var expression = literal[1..^1];
        int variableLength = expression.StartsWith("${PSScriptRoot}", StringComparison.OrdinalIgnoreCase) ? "${PSScriptRoot}".Length :
            expression.StartsWith("$PSScriptRoot", StringComparison.OrdinalIgnoreCase) ? "$PSScriptRoot".Length : 0;
        if (variableLength == 0 || expression.Length <= variableLength ||
            expression[variableLength] is not ('/' or '\\'))
            return false;

        // Verify the source spelling, not just the decoded AST value (which can contain escapes).
        var suffix = expression[variableLength..];
        if (link.RelativePath.Length != suffix.Length + 1 || link.RelativePath[0] != '.' ||
            !suffix.SequenceEqual(link.RelativePath.AsSpan(1)) || !IsSimpleRenamePath(suffix[1..], suffix[0]))
            return false;

        separator = suffix[0];
        start = link.Start + variableLength + 2;
        end = link.End - 1;
        return true;
    }

    private static bool IsSimpleRenamePath(ReadOnlySpan<char> path, char separator)
    {
        bool leading = true;
        foreach (var range in path.Split(separator))
        {
            var component = path[range];
            if (leading && (component is "." or ".."))
                continue;
            if (!IsRenamePathComponent(component))
                return false;
            leading = false;
        }
        return !leading;
    }

    private static bool IsRenamePathComponent(ReadOnlySpan<char> component)
    {
        if (component.IsEmpty || component[^1] is ' ' or '.')
            return false;
        foreach (char character in component)
            if (!char.IsAsciiLetterOrDigit(character) && character is not (' ' or '.' or '-' or '_'))
                return false;

        if (!OperatingSystem.IsWindows())
            return true;
        int dot = component.IndexOf('.');
        var stem = (dot < 0 ? component : component[..dot]).TrimEnd(' ');
        return !stem.Equals("CON", StringComparison.OrdinalIgnoreCase) && !stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) &&
            !stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) && !stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) &&
            !(stem.Length == 4 && char.IsAsciiDigit(stem[3]) &&
                (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)));
    }

    private static string? RenameLocalPath(string? uri)
    {
        const string prefix = "file:///";
        if (uri is null || !uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            uri.AsSpan().ContainsAny('?', '#', '\\'))
            return null;
        foreach (string segment in uri[prefix.Length..].Split('/'))
        {
            string component = Uri.UnescapeDataString(segment);
            if (component.Length == 0 || component is "." or ".." || component.AsSpan().ContainsAny('/', '\\'))
                return null;
        }
        return LocalPath(uri);
    }

    private static bool IsWithinRenameRoot(string root, string path) => IsWithin(root, path) &&
        WorkspaceSymbolIndex.PathComparer.Equals(Path.GetFullPath(Path.GetRelativePath(root, path), root), path);

    private static bool IsDirectRenamePath(string path, bool destination = false)
    {
        string current = Path.GetPathRoot(path)!;
        var components = Path.GetRelativePath(current, path).Split(Path.DirectorySeparatorChar);
        try
        {
            // Walk from the filesystem root so a symlink above the workspace is not bypassed.
            if (!IsDirectDirectory(File.GetAttributes(current)))
                return false;
            foreach (string component in components.AsSpan(0, components.Length - 1))
            {
                current = Path.Combine(current, component);
                if (!IsDirectDirectory(File.GetAttributes(current)))
                    return false;
            }
            try
            {
                var attributes = File.GetAttributes(path);
                return !destination && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
            }
            catch (FileNotFoundException) when (destination)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }

        static bool IsDirectDirectory(FileAttributes attributes) =>
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
    }
}
