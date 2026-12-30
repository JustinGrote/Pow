using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using PowerShellLsp.Worker;

/// <summary>
/// The provisional, tree-sitter pass of semantic highlighting. It approximates the PowerShell parser's token kinds
/// so that the worker's result changes as little as possible on screen.
/// </summary>
internal static class FastHighlighter
{
    private const string Library = "tree-sitter";
    private const string GrammarLibrary = "tree-sitter-powershell";
    private static readonly ConcurrentDictionary<ushort, string> Types = new();
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "begin", "break", "catch", "class", "clean", "continue", "data", "do", "dynamicparam", "else", "elseif", "end",
        "enum", "exit", "filter", "finally", "for", "foreach", "function", "hidden", "if", "in", "inlinescript",
        "parallel", "param", "process", "return", "sequence", "static", "switch", "throw", "trap", "try", "until",
        "using", "while", "workflow",
    };
    private static readonly HashSet<string> Operators =
        ["=", "+=", "-=", "*=", "/=", "%=", "??=", "??", "+", "-", "*", "/", "%", "..", "++", "--", "!", ","];

    internal static Highlight[] Highlight(string text, bool includeLabels)
    {
        var parser = ts_parser_new();
        nint tree = 0;
        nint source = 0;
        try
        {
            if (ts_parser_set_language(parser, tree_sitter_powershell()) == 0)
                throw new InvalidOperationException("The tree-sitter PowerShell grammar is incompatible with the runtime.");
            byte[] bytes = Encoding.Unicode.GetBytes(text);
            source = Marshal.AllocHGlobal(Math.Max(bytes.Length, 2));
            if (bytes.Length > 0)
                Marshal.Copy(bytes, 0, source, bytes.Length);
            tree = ts_parser_parse_string_encoding(parser, 0, source, (uint)bytes.Length, Utf16);
            var cursor = ts_tree_cursor_new(ts_tree_root_node(tree));
            try
            {
                return Walk(ref cursor, text, includeLabels);
            }
            finally
            {
                ts_tree_cursor_delete(ref cursor);
            }
        }
        finally
        {
            if (tree != 0)
                ts_tree_delete(tree);
            ts_parser_delete(parser);
            if (source != 0)
                Marshal.FreeHGlobal(source);
        }
    }

    private static Highlight[] Walk(ref Cursor cursor, string text, bool includeLabels)
    {
        var highlights = new List<Highlight>();
        var parents = new Stack<string>();
        string previous = "";
        bool afterUsing = false;

        void Add(int start, int end, HighlightKind kind)
        {
            // Error recovery can include surrounding whitespace in a node.
            while (start < end && char.IsWhiteSpace(text[start]))
                start++;
            while (end > start && char.IsWhiteSpace(text[end - 1]))
                end--;
            if (start < end)
                highlights.Add(new(start, end, kind));
        }

        // Returns whether the node's children still need to be visited.
        bool Visit(Node node, string type)
        {
            int start = (int)ts_node_start_byte(node) / sizeof(char);
            int end = (int)ts_node_end_byte(node) / sizeof(char);
            string parent = parents.TryPeek(out var value) ? value : "";
            HighlightKind? kind = null;
            if (ts_node_is_named(node) == 0)
            {
                if (Keywords.Contains(type))
                    kind = HighlightKind.Keyword;
                else if (Operators.Contains(type) ||
                         type is ['-', _, ..] && char.IsAsciiLetter(type[1]) && !parent.StartsWith("switch_", StringComparison.Ordinal))
                    kind = HighlightKind.Operator;
            }
            else
            {
                switch (type)
                {
                    case "comment":
                        kind = HighlightKind.Comment;
                        break;
                    case "string_literal":
                        kind = HighlightKind.String;
                        break;
                    case "integer_literal" or "real_literal":
                        kind = HighlightKind.Number;
                        break;
                    case "variable":
                        kind = HighlightKind.Variable;
                        break;
                    case "type_name":
                        kind = HighlightKind.Type;
                        break;
                    case "class_attribute":
                        kind = HighlightKind.Keyword;
                        break;
                    case "label" when includeLabels:
                        kind = HighlightKind.Label;
                        break;
                    case "simple_name":
                        if (includeLabels && previous is "break" or "continue")
                            kind = HighlightKind.Label;
                        else if (parent == "class_statement")
                            kind = HighlightKind.Type;
                        else if (text.AsSpan(start, end - start).Trim().Equals("default", StringComparison.OrdinalIgnoreCase))
                            kind = HighlightKind.Keyword;
                        break;
                    case "switch_clause_condition" when text.AsSpan(start, end - start).Equals("default", StringComparison.OrdinalIgnoreCase):
                        kind = HighlightKind.Keyword;
                        break;
                    case "generic_token" when afterUsing:
                        afterUsing = false;
                        kind = HighlightKind.Keyword;
                        break;
                    case "command_name":
                        var name = text[start..end];
                        if (Keywords.Contains(name))
                        {
                            afterUsing = name.Equals("using", StringComparison.OrdinalIgnoreCase);
                            kind = HighlightKind.Keyword;
                        }
                        else if (name.Length > 0 && !char.IsAsciiDigit(name[0]))
                            kind = HighlightKind.Function;
                        else if (name.IndexOf("..", StringComparison.Ordinal) is > 0 and var range)
                        {
                            // The grammar reads a foreach range such as 1..10 as a command name.
                            Add(start, start + range, HighlightKind.Number);
                            Add(start + range, start + range + 2, HighlightKind.Operator);
                            Add(start + range + 2, end, HighlightKind.Number);
                            return false;
                        }
                        break;
                    case "expression_with_unary_operator" when end - start > 1 && text[start] == '-' && char.IsAsciiDigit(text[start + 1]):
                        // PowerShell scans a negative literal as one number.
                        kind = HighlightKind.Number;
                        break;
                    case "class_statement" or "enum_statement":
                        // The grammar has no node for these two keywords.
                        Add(start, Math.Min(end, start + (type[0] == 'c' ? "class" : "enum").Length), HighlightKind.Keyword);
                        break;
                }
            }

            previous = type;
            if (kind is not { } found)
                return true;
            Add(start, end, found);
            return false;
        }

        while (true)
        {
            var node = ts_tree_cursor_current_node(ref cursor);
            string type = TypeOf(node);
            if (Visit(node, type) && ts_tree_cursor_goto_first_child(ref cursor) != 0)
            {
                parents.Push(type);
                continue;
            }
            while (ts_tree_cursor_goto_next_sibling(ref cursor) == 0)
            {
                if (ts_tree_cursor_goto_parent(ref cursor) == 0)
                    return [.. highlights];
                parents.Pop();
            }
        }
    }

    private static string TypeOf(Node node)
    {
        ushort symbol = ts_node_symbol(node);
        return Types.TryGetValue(symbol, out var type)
            ? type
            : Types[symbol] = Marshal.PtrToStringUTF8(ts_node_type(node))!;
    }

    private const int Utf16 = 1; // TSInputEncodingUTF16LE

    [StructLayout(LayoutKind.Sequential)]
    private struct Node
    {
        private uint context0, context1, context2, context3;
        private nint id, tree;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Cursor
    {
        private nint tree, id;
        private uint context0, context1, context2;
    }

    [DllImport(GrammarLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint tree_sitter_powershell();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ts_parser_new();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ts_parser_delete(nint parser);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern byte ts_parser_set_language(nint parser, nint language);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ts_parser_parse_string_encoding(nint parser, nint oldTree, nint source, uint length, int encoding);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ts_tree_delete(nint tree);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern Node ts_tree_root_node(nint tree);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern Cursor ts_tree_cursor_new(Node node);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ts_tree_cursor_delete(ref Cursor cursor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern Node ts_tree_cursor_current_node(ref Cursor cursor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern byte ts_tree_cursor_goto_first_child(ref Cursor cursor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern byte ts_tree_cursor_goto_next_sibling(ref Cursor cursor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern byte ts_tree_cursor_goto_parent(ref Cursor cursor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern ushort ts_node_symbol(Node node);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ts_node_type(Node node);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern byte ts_node_is_named(Node node);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ts_node_start_byte(Node node);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ts_node_end_byte(Node node);
}
