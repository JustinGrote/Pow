using EditorConfig.Core;
using PowerShellLsp.Worker;

// One instance per operation: no configuration file is reread halfway through a workspace scan.
internal sealed class SpecterConfiguration(string? configuredPath, string[] roots)
{
    private readonly Dictionary<string, (string? Text, bool Psd, string? Directory)> configurations = new(WorkspaceSymbolIndex.PathComparer);
    private readonly Dictionary<string, EditorConfigFile> editorFiles = new(WorkspaceSymbolIndex.PathComparer);
    private readonly Dictionary<string, string?> discovered = new(WorkspaceSymbolIndex.PathComparer);
    private EditorConfigParser? editorParser;
    private static readonly HashSet<string> ConsumedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "indent_style", "indent_size", "tab_width", "trim_trailing_whitespace",
        "powershell_indent_style", "powershell_indent_size", "powershell_tab_width", "powershell_trim_trailing_whitespace",
    };

    internal SpecterOptions ForFile(string? path)
    {
        string? root = path is null ? roots.FirstOrDefault() : roots
            .Where(root => Path.GetRelativePath(root, path) is var relative && !Path.IsPathRooted(relative) &&
                relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .OrderByDescending(static root => root.Length).FirstOrDefault();
        string? directory = root ?? (path is null ? null : Path.GetDirectoryName(path));
        string? file = !string.IsNullOrWhiteSpace(configuredPath)
            ? Path.IsPathFullyQualified(configuredPath) ? configuredPath :
                directory is null ? throw new InvalidDataException("A relative Specter configuration needs a workspace or saved file.") :
                Path.GetFullPath(configuredPath, directory)
            : FindConfiguration(directory, root);
        (string? Text, bool Psd, string? Directory) configuration = default;
        if (file is not null && !configurations.TryGetValue(file, out configuration))
        {
            string extension = Path.GetExtension(file);
            if (!extension.Equals(".json", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".psd1", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Specter configuration must be a .json or .psd1 file.");
            configuration = (ReadConfiguration(file), extension.Equals(".psd1", StringComparison.OrdinalIgnoreCase), Path.GetDirectoryName(file));
            configurations.Add(file, configuration);
        }

        Dictionary<string, string>? properties = null;
        if (path is not null)
        {
            editorParser ??= new EditorConfigParser(file =>
            {
                if (!editorFiles.TryGetValue(file, out var parsed))
                {
                    using var reader = new StringReader(ReadConfiguration(file));
                    parsed = EditorConfigFile.Parse(reader, Path.GetDirectoryName(file), Path.GetFileName(file));
                    editorFiles.Add(file, parsed);
                }
                return parsed;
            });
            // Only what SpecterSettings reads crosses to the worker, which limits the property count.
            properties = editorParser.Parse(path).Properties
                .Where(static item => ConsumedProperties.Contains(item.Key))
                .ToDictionary(static item => item.Key, static item => item.Value, StringComparer.OrdinalIgnoreCase);
        }
        return new(configuration.Text, configuration.Psd, configuration.Directory, properties);
    }

    private string? FindConfiguration(string? directory, string? root)
    {
        if (directory is null)
            return null;
        if (discovered.TryGetValue(directory, out var found))
            return found;
        // Workspace roots own discovery; a loose saved script searches its parent directories.
        for (string? current = directory; current is not null; current = root is null ? Path.GetDirectoryName(current) : null)
            foreach (string name in new[] { "specter.json", "specter.psd1" })
            {
                string candidate = Path.Combine(current, name);
                if (configurations.ContainsKey(candidate) || File.Exists(candidate))
                {
                    discovered[directory] = candidate;
                    return candidate;
                }
            }
        discovered[directory] = null;
        return null;
    }

    private static string ReadConfiguration(string file)
    {
        // Opening a FIFO blocks forever; it and other special files report no length, so don't open them.
        var info = new FileInfo(file);
        if (((info.ResolveLinkTarget(true) as FileInfo) ?? info).Length == 0)
            return "";
        using var reader = new StreamReader(file);
        var buffer = new char[AnalysisProtocol.MaximumTextLength + 1];
        int length = reader.ReadBlock(buffer, 0, buffer.Length);
        if (length > AnalysisProtocol.MaximumTextLength)
            throw new InvalidDataException("Specter or EditorConfig configuration exceeds the size limit.");
        return new string(buffer, 0, length);
    }
}
