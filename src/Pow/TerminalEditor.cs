using System.Management.Automation;
using System.Management.Automation.Language;
using PowerShellLsp.Debugging;
using PowerShellLsp.Worker;

namespace Pow.Editor;

/// <summary>The shared terminal's <c>$psEditor</c>, shaped like PowerShell Editor Services' EditorObject.</summary>
public sealed class EditorObject
{
    private readonly TerminalEditorClient client;
    private readonly PathResolver paths;

    internal EditorObject(SessionState sessionState, TerminalEditorClient client)
    {
        this.client = client;
        paths = new(sessionState);
        Workspace = new(client, paths);
        Window = new(client);
    }

    public EditorWorkspace Workspace { get; }
    public EditorWindow Window { get; }

    public EditorContext GetEditorContext()
    {
        var context = client.Invoke(EditorRequestKind.GetEditorContext, "GetEditorContext").Context ??
            throw new InvalidOperationException("The editor did not return its active editor.");
        return new(client, Workspace, paths, context);
    }
}

public sealed class EditorWorkspace
{
    private readonly TerminalEditorClient client;
    private readonly PathResolver paths;

    internal EditorWorkspace(TerminalEditorClient client, PathResolver paths)
    {
        this.client = client;
        this.paths = paths;
    }

    /// <summary>The first workspace folder, or null without one.</summary>
    public string? Path => Paths.FirstOrDefault();

    public string[] Paths => client.Invoke(EditorRequestKind.GetWorkspacePaths, "Workspace.Paths").Paths ?? [];

    public void NewFile() => NewFile(string.Empty);

    public void NewFile(string content) => client.Invoke(EditorRequestKind.NewFile, "NewFile", text: content ?? string.Empty);

    public void OpenFile(string filePath) => client.OpenFile(paths.Resolve(filePath, "OpenFile"));

    /// <summary>Opens a file; the editor decides whether it opens as a preview.</summary>
    public void OpenFile(string filePath, bool preview) => OpenFile(filePath);

    public void CloseFile(string filePath)
    {
        var (path, uri) = paths.ResolveDocument(filePath, "CloseFile");
        client.Invoke(EditorRequestKind.CloseFile, "CloseFile", path: path, uri: uri);
    }

    public void SaveFile(string filePath)
    {
        var (path, uri) = paths.ResolveDocument(filePath, "SaveFile");
        client.Invoke(EditorRequestKind.SaveFile, "SaveFile", path: path, uri: uri);
    }

    public void SaveFile(string oldFilePath, string newFilePath)
    {
        var (path, uri) = paths.ResolveDocument(oldFilePath, "SaveFile");
        string target = paths.Resolve(newFilePath, "SaveFile");
        client.Invoke(EditorRequestKind.SaveFile, "SaveFile", path: path, uri: uri, target: target);
    }
}

public sealed class EditorWindow
{
    private readonly TerminalEditorClient client;

    internal EditorWindow(TerminalEditorClient client) => this.client = client;

    public void ShowInformationMessage(string message) => Show(message, EditorMessageLevel.Information);
    public void ShowWarningMessage(string message) => Show(message, EditorMessageLevel.Warning);
    public void ShowErrorMessage(string message) => Show(message, EditorMessageLevel.Error);

    public void SetStatusBarMessage(string message) => SetStatusBarMessage(message, 0);

    /// <param name="timeout">Milliseconds to show the message, or 0 to keep it until replaced.</param>
    public void SetStatusBarMessage(string message, int timeout)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(timeout);
        client.Invoke(EditorRequestKind.SetStatusBarMessage, "SetStatusBarMessage", text: Truncate(message ?? string.Empty),
            timeout: timeout);
    }

    private void Show(string message, EditorMessageLevel level)
    {
        if (string.IsNullOrEmpty(message))
            throw new ArgumentException("The message cannot be empty.", nameof(message));
        client.Invoke(EditorRequestKind.ShowMessage, "Show" + level + "Message", text: Truncate(message), level: level);
    }

    private static string Truncate(string message) =>
        message.Length <= EditorProtocol.MaximumMessageLength ? message : message[..EditorProtocol.MaximumMessageLength];
}

/// <summary>A snapshot of the active editor when <c>GetEditorContext()</c> was called.</summary>
public sealed class EditorContext
{
    private readonly TerminalEditorClient client;
    private readonly PowerShellLsp.Worker.EditorContext context;

    internal EditorContext(TerminalEditorClient client, EditorWorkspace workspace, PathResolver paths,
        PowerShellLsp.Worker.EditorContext context)
    {
        this.client = client;
        this.context = context;
        CursorPosition = FilePosition.FromProtocol(context.Cursor);
        SelectedRange = new(FilePosition.FromProtocol(context.Selection.Start), FilePosition.FromProtocol(context.Selection.End));
        CurrentFile = new(client, workspace, paths, this, context);
    }

    public FileContext CurrentFile { get; }
    public FileRange SelectedRange { get; }
    public FilePosition CursorPosition { get; }

    public void SetSelection(int startLine, int startColumn, int endLine, int endColumn) =>
        SetSelection(new FileRange(new(startLine, startColumn), new(endLine, endColumn)));

    public void SetSelection(FilePosition startPosition, FilePosition endPosition) =>
        SetSelection(new FileRange(startPosition, endPosition));

    public void SetSelection(FileRange selectionRange)
    {
        ArgumentNullException.ThrowIfNull(selectionRange);
        client.Invoke(EditorRequestKind.SetSelection, "SetSelection", uri: context.Uri, range: selectionRange.ToProtocol(),
            documentVersion: context.DocumentVersion);
    }
}

public sealed class FileContext
{
    private readonly TerminalEditorClient client;
    private readonly EditorWorkspace workspace;
    private readonly PathResolver paths;
    private readonly EditorContext editorContext;
    private readonly PowerShellLsp.Worker.EditorContext context;
    private readonly int[] lineStarts;
    private ScriptBlockAst? ast;
    private Token[]? tokens;

    internal FileContext(TerminalEditorClient client, EditorWorkspace workspace, PathResolver paths, EditorContext editorContext,
        PowerShellLsp.Worker.EditorContext context)
    {
        this.client = client;
        this.workspace = workspace;
        this.paths = paths;
        this.editorContext = editorContext;
        this.context = context;
        lineStarts = LineStarts(context.Text);
        Uri = new(context.Uri);
    }

    public string Path => context.Path;
    public Uri Uri { get; }
    public string Language => context.Language.Length > 0 ? context.Language : "Unknown";

    /// <summary>The path relative to the first containing workspace folder, or the full path outside one.</summary>
    public string WorkspacePath
    {
        get
        {
            if (!Uri.IsFile)
                return Path;
            foreach (string folder in workspace.Paths)
            {
                string relative = System.IO.Path.GetRelativePath(folder, Path);
                if (relative != ".." && !relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                    !System.IO.Path.IsPathRooted(relative))
                    return relative;
            }
            return Path;
        }
    }

    /// <summary>The PowerShell AST, or null when parsing could load dependencies (<c>using module</c>, DSC).</summary>
    public ScriptBlockAst? Ast
    {
        get
        {
            Parse();
            return ast;
        }
    }

    public IReadOnlyList<Token> Tokens
    {
        get
        {
            Parse();
            return tokens!;
        }
    }

    public FileRange FileRange => new(new(1, 1), ToFilePosition(context.Text.Length));

    public string GetText() => context.Text;

    public string GetText(FileRange bufferRange)
    {
        ArgumentNullException.ThrowIfNull(bufferRange);
        int start = Offset(bufferRange.Start);
        return context.Text[start..Math.Max(start, Offset(bufferRange.End))];
    }

    public string[] GetTextLines() => SplitLines(context.Text);

    public string[] GetTextLines(FileRange fileRange) => SplitLines(GetText(fileRange));

    /// <summary>Replaces the selection, or inserts at the cursor without one.</summary>
    public void InsertText(string textToInsert)
    {
        var selection = editorContext.SelectedRange;
        InsertText(textToInsert, selection.HasRange() ? selection : new(editorContext.CursorPosition, editorContext.CursorPosition));
    }

    public void InsertText(string textToInsert, FilePosition insertPosition) =>
        InsertText(textToInsert, new FileRange(insertPosition, insertPosition));

    public void InsertText(string textToInsert, int insertLine, int insertColumn) =>
        InsertText(textToInsert, new FilePosition(insertLine, insertColumn));

    public void InsertText(string textToInsert, int startLine, int startColumn, int endLine, int endColumn) =>
        InsertText(textToInsert, new FileRange(new(startLine, startColumn), new(endLine, endColumn)));

    public void InsertText(string textToInsert, FileRange insertRange)
    {
        ArgumentNullException.ThrowIfNull(textToInsert);
        ArgumentNullException.ThrowIfNull(insertRange);
        client.Invoke(EditorRequestKind.InsertText, "InsertText", uri: context.Uri, text: textToInsert,
            range: insertRange.ToProtocol(), documentVersion: context.DocumentVersion);
    }

    public void Save() => client.Invoke(EditorRequestKind.SaveFile, "Save", uri: context.Uri);

    public void SaveAs(string newFilePath)
    {
        if (string.IsNullOrEmpty(newFilePath))
            throw new ArgumentException("SaveAs requires a local filesystem path.", nameof(newFilePath));
        string target = Uri.IsFile && !System.IO.Path.IsPathRooted(newFilePath)
            ? System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, newFilePath))
            : paths.Resolve(newFilePath, "SaveAs");
        if (File.Exists(target))
            throw new IOException($"The file '{target}' already exists.");
        client.Invoke(EditorRequestKind.SaveFile, "SaveAs", uri: context.Uri, target: target);
    }

    private void Parse()
    {
        if (tokens is not null)
            return;
        StaticPowerShellParser.TryParse(context.Text, out ast, out var parsed, out _);
        tokens = parsed;
    }

    private int Offset(FilePosition position)
    {
        ArgumentNullException.ThrowIfNull(position);
        if (position.Line < 1 || position.Line > lineStarts.Length || position.Column < 1)
            throw new ArgumentOutOfRangeException(nameof(position), "The position is outside the document.");
        int start = lineStarts[position.Line - 1];
        int end = position.Line < lineStarts.Length ? lineStarts[position.Line] : context.Text.Length;
        return Math.Min(start + position.Column - 1, end);
    }

    private FilePosition ToFilePosition(int offset)
    {
        int line = Array.BinarySearch(lineStarts, offset);
        line = line < 0 ? ~line - 1 : line;
        return new(line + 1, offset - lineStarts[line] + 1);
    }

    private static int[] LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                i++;
            if (text[i] is '\n' or '\r')
                starts.Add(i + 1);
        }
        return [.. starts];
    }

    private static string[] SplitLines(string text) => text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
}

/// <summary>A one-based line and column.</summary>
public sealed class FilePosition
{
    public FilePosition(int line, int column)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(line, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(column, 1);
        Line = line;
        Column = column;
    }

    public int Line { get; }
    public int Column { get; }

    internal static FilePosition FromProtocol(EditorPosition position) => new(position.Line + 1, position.Character + 1);
    internal EditorPosition ToProtocol() => new(Line - 1, Column - 1);

    public override string ToString() => $"{Line}:{Column}";
}

public sealed class FileRange
{
    public FileRange(FilePosition start, FilePosition end)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        Start = start;
        End = end;
    }

    public FilePosition Start { get; }
    public FilePosition End { get; }

    public bool HasRange() => Start.Line != End.Line || Start.Column != End.Column;

    internal EditorRange ToProtocol() =>
        EditorProtocol.IsValid(new EditorRange(Start.ToProtocol(), End.ToProtocol()))
            ? new(Start.ToProtocol(), End.ToProtocol())
            : throw new ArgumentException("The range must not end before it starts.");

    public override string ToString() => $"{Start}-{End}";
}

internal sealed class PathResolver(SessionState sessionState)
{
    /// <summary>Resolves a literal PowerShell path, relative to the current location, to a local filesystem path.</summary>
    internal string Resolve(string path, string operation)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentException($"{operation} requires a local filesystem path.", nameof(path));
        ProviderInfo? provider;
        string literalPath;
        try
        {
            literalPath = sessionState.Path.GetUnresolvedProviderPathFromPSPath(path, out provider, out _);
        }
        catch (Exception ex) when (ex is SessionStateException or ArgumentException)
        {
            throw new ArgumentException($"{operation} could not resolve '{path}' as a local filesystem path: {ex.Message}", ex);
        }
        if (provider.Name != "FileSystem")
            throw new ArgumentException($"{operation} requires a local filesystem path.", nameof(path));
        return literalPath;
    }

    /// <summary>Resolves a file path, or passes through the <c>untitled:</c> URI of an unsaved document.</summary>
    internal (string? Path, string? Uri) ResolveDocument(string path, string operation) =>
        path?.StartsWith("untitled:", StringComparison.OrdinalIgnoreCase) == true
            ? (null, path)
            : (Resolve(path!, operation), null);
}
