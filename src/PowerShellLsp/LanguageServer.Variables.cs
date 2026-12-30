using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private const int MaxVariableNameLength = 128;

    
    private static LocalVariable? FindLocalVariable(TextSnapshot document, AnalysisResponse analysis, int offset)
    {
        if (analysis is not { Diagnostics.Length: 0, Variables: { Occurrences: { Length: > 0 } occurrences } variables })
            return null;

        int low = 0, high = occurrences.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (occurrences[middle].Start <= offset)
                low = middle + 1;
            else
                high = middle;
        }
        int index = low - 1;
        if (index < 0 || offset >= occurrences[index].End)
            return null;

        var occurrence = occurrences[index];
        var binding = variables.Bindings[occurrence.Binding];
        var matches = new List<VariableOccurrence>();
        foreach (var item in occurrences)
        {
            if (item.Binding != occurrence.Binding)
                continue;
            if (item.End > document.Text.Length)
                return null;
            matches.Add(item);
        }
        return new(variables, binding, occurrence, matches);
    }

    private static IEnumerable<(int Start, int End, bool Declaration)> LocalVariableOccurrences(LocalVariable variable,
        bool includeDeclaration)
    {
        var declaration = variable.Binding.Declaration >= 0
            ? variable.Variables.Occurrences[variable.Binding.Declaration] : (VariableOccurrence?)null;
        foreach (var item in variable.Matches)
            if (includeDeclaration || item != declaration)
                yield return (item.Start, item.End, item.Kind == VariableOccurrenceKind.Write);
    }

    private static LocalVariable? VariableRenameTarget(TextSnapshot document, AnalysisResponse result, int offset)
    {
        if (result.HasDynamicInvocation || FindLocalVariable(document, result, offset) is not
                { Binding: { Renameable: true, Declaration: >= 0 } binding } variable)
            return null;
        foreach (var item in variable.Matches)
            if (!document.Text.AsSpan(item.NameStart, item.NameEnd - item.NameStart)
                    .Equals(binding.Name, StringComparison.OrdinalIgnoreCase))
                return null;
        return variable;
    }

    private static WorkspaceEdit RenameVariable(TextSnapshot document, string uri, LocalVariable variable, string requested)
    {
        var name = requested.StartsWith('$') ? requested[1..] : requested;
        if (!IsBareVariableName(name))
            throw new LocalRpcException("Choose a variable name using letters, digits, or underscores that does not start with a digit.")
                { ErrorCode = -32602 };

        var binding = variable.Binding;
        if (!StringComparer.OrdinalIgnoreCase.Equals(binding.Name, name) &&
            (AnalysisProtocol.IsBuiltInVariable(name) || binding.Parameter && AnalysisProtocol.IsCommonParameter(name) ||
             Array.Exists(variable.Variables.Bindings, other => StringComparer.OrdinalIgnoreCase.Equals(other.Name, name)) ||
             variable.Variables.DynamicNames?.Contains(name, StringComparer.OrdinalIgnoreCase) == true))
            throw new LocalRpcException("The new variable name is already used or reserved in this script.") { ErrorCode = -32803 };

        var edits = variable.Matches.Select(item => new TextEdit(document.Range(item.NameStart, item.NameEnd), name)).ToArray();
        return new WorkspaceEdit([new(new(uri, document.Version), edits)]);
    }

    private static bool IsBareVariableName(string name) =>
        name.Length is > 0 and <= MaxVariableNameLength && (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(static character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private sealed record LocalVariable(VariableAnalysis Variables, VariableBinding Binding, VariableOccurrence Occurrence,
        List<VariableOccurrence> Matches);
}
