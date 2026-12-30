using System.Management.Automation.Language;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

/// <summary>
/// Resolves variable occurrences to lexical bindings without running the script.
/// </summary>
/// <remarks>
/// The script and each function are scopes; script block literals share their enclosing scope because many
/// commands, such as ForEach-Object, run them there. An unqualified use binds to its scope when that scope
/// assigns the name or declares it as a parameter, otherwise to the nearest enclosing scope that does.
/// <c>$script:</c> uses bind to the script scope and <c>$using:</c> uses resolve like unqualified uses.
/// PowerShell scoping is dynamic, so a binding is only renameable when no enclosing or nested scope binds the
/// same name, no use of the name is unresolved or global, and nothing in the document can reach variables
/// by a computed name.
/// </remarks>
public static class StaticPowerShellVariables
{
    private static readonly HashSet<string> VariableCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "Set-Variable", "sv", "set", "Get-Variable", "gv", "New-Variable", "nv", "Remove-Variable", "rv",
        "Clear-Variable", "clv",
    };

    private static readonly HashSet<string> DynamicCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "Invoke-Expression", "iex",
    };

    private static readonly string[] VariableParameters =
        ["OutVariable", "ErrorVariable", "WarningVariable", "InformationVariable", "PipelineVariable"];

    private static readonly HashSet<string> VariableParameterAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "ov", "ev", "wv", "iv", "pv",
    };

    public static VariableAnalysis? Analyze(ScriptBlockAst root, string text)
    {
        var state = new State(root, text);
        return state.Run();
    }

    private enum Qualifier { None, Script, Global, Local, Private, Using }

    private sealed class Scope(Ast node, Scope? parent)
    {
        public Ast Node { get; } = node;
        public Scope? Parent { get; } = parent;
        public Dictionary<string, Binding> Bindings { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Encloses(Scope other)
        {
            for (var current = other; current is not null; current = current.Parent)
                if (current == this)
                    return true;
            return false;
        }
    }

    private sealed class Binding(string name, Scope? scope)
    {
        public string Name { get; } = name;
        public Scope? Scope { get; } = scope;
        public List<int> Occurrences { get; } = [];
        public bool Blocked { get; set; }
        public FunctionDefinitionAst? Function { get; set; }
        public ParameterAst? Parameter { get; set; }
        public int Index { get; set; } = -1;
    }

    private sealed record Raw(int Start, int End, int NameStart, int NameEnd, string Name, Scope Scope,
        Qualifier Qualifier, VariableOccurrenceKind Kind, ParameterAst? Parameter);

    private sealed class State(ScriptBlockAst root, string text)
    {
        private readonly Dictionary<Ast, Scope> scopes = [];
        private readonly HashSet<string> tainted = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> mentions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Binding> unscoped = new(StringComparer.OrdinalIgnoreCase);
        private bool taintAll;

        public VariableAnalysis? Run()
        {
            var rootScope = new Scope(root, null);
            scopes[root] = rootScope;

            List<Raw> raws = [];
            foreach (var node in root.FindAll(static _ => true, searchNestedScriptBlocks: true))
            {
                switch (node)
                {
                    case VariableExpressionAst variable when Project(variable, rootScope) is { } raw:
                        raws.Add(raw);
                        if (raws.Count > AnalysisProtocol.MaximumVariableOccurrences)
                            return null;
                        break;
                    case CommandAst command:
                        InspectCommand(command);
                        break;
                    case StringConstantExpressionAst constant:
                        InspectString(constant, constant.Value);
                        break;
                    case ExpandableStringExpressionAst expandable:
                        InspectString(expandable, expandable.Value);
                        break;
                    case MemberExpressionAst { Member: StringConstantExpressionAst member } memberAccess:
                        if (member.Value.Equals("SessionState", StringComparison.OrdinalIgnoreCase) ||
                            member.Value.Equals("GetVariableValue", StringComparison.OrdinalIgnoreCase) ||
                            memberAccess is InvokeMemberExpressionAst { Expression: TypeExpressionAst type } &&
                            member.Value.Equals("Create", StringComparison.OrdinalIgnoreCase) &&
                            type.TypeName.Name.Equals("scriptblock", StringComparison.OrdinalIgnoreCase))
                            taintAll = true;
                        break;
                }
            }
            if (raws.Count == 0)
                return null;

            // Writes and parameters create bindings before uses resolve against them.
            foreach (var raw in raws)
            {
                if (raw.Qualifier == Qualifier.Script)
                    GetBinding(rootScope, raw.Name);
                else if (raw.Kind == VariableOccurrenceKind.Write && raw.Qualifier is Qualifier.None or Qualifier.Local or Qualifier.Private)
                {
                    var binding = GetBinding(raw.Scope, raw.Name);
                    if (raw.Qualifier == Qualifier.Private)
                        binding.Blocked = true;
                    if (raw.Parameter is { } parameter)
                        ClassifyParameter(binding, parameter);
                }
            }

            raws.Sort(static (left, right) => left.Start.CompareTo(right.Start));
            List<VariableOccurrence> occurrences = [];
            List<Binding> bindings = [];
            int previousEnd = 0;
            foreach (var raw in raws)
            {
                // Overlapping spans cannot occur in valid syntax; drop rather than emit an inconsistent edit set.
                if (raw.Start < previousEnd)
                {
                    tainted.Add(raw.Name);
                    continue;
                }
                previousEnd = raw.End;
                var binding = raw.Qualifier switch
                {
                    Qualifier.Script => GetBinding(rootScope, raw.Name),
                    Qualifier.Global => GetUnscoped("global:" + raw.Name, raw.Name),
                    Qualifier.Local or Qualifier.Private => GetBinding(raw.Scope, raw.Name),
                    _ => Resolve(raw.Scope, raw.Name),
                };
                if (binding.Index < 0)
                {
                    binding.Index = bindings.Count;
                    bindings.Add(binding);
                }
                binding.Occurrences.Add(occurrences.Count);
                occurrences.Add(new(raw.Start, raw.End, raw.NameStart, raw.NameEnd, binding.Index, raw.Kind));
            }

            AddArguments(bindings, occurrences);
            if (tainted.Count > AnalysisProtocol.MaximumDynamicVariableNames)
                taintAll = true;

            var result = new VariableBinding[bindings.Count];
            for (int index = 0; index < bindings.Count; index++)
            {
                var binding = bindings[index];
                int declaration = binding.Scope is null ? -1 :
                    binding.Occurrences.FindIndex(item => occurrences[item].Kind == VariableOccurrenceKind.Write) is >= 0 and var at
                        ? binding.Occurrences[at] : -1;
                result[index] = new(binding.Name, declaration, declaration >= 0 && IsRenameable(binding),
                    binding.Function is not null);
            }

            return new(result, [.. occurrences], taintAll || tainted.Count == 0 ? null : [.. tainted]);
        }

        private Raw? Project(VariableExpressionAst variable, Scope rootScope)
        {
            string path = variable.VariablePath.UserPath;
            var qualifier = Qualifier.None;
            string name = path;
            int colon = path.IndexOf(':');
            if (colon >= 0)
            {
                name = path[(colon + 1)..];
                switch (path[..colon].ToLowerInvariant())
                {
                    case "script": qualifier = Qualifier.Script; break;
                    case "global": qualifier = Qualifier.Global; break;
                    case "local": qualifier = Qualifier.Local; break;
                    case "private": qualifier = Qualifier.Private; break;
                    case "variable":
                        Taint(name);
                        return null;
                    default:
                        return null;
                }
            }
            else if (variable.Parent is UsingExpressionAst)
                qualifier = Qualifier.Using;

            if (name.Length == 0 || AnalysisProtocol.IsBuiltInVariable(name))
            {
                if (name.Equals("ExecutionContext", StringComparison.OrdinalIgnoreCase))
                    taintAll = true;
                return null;
            }

            Scope? scope = null;
            ParameterAst? parameter = variable.Parent is ParameterAst owner && owner.Name == variable ? owner : null;
            for (Ast? current = variable.Parent; current is not null; current = current.Parent)
            {
                if (current is TypeDefinitionAst or AttributeAst)
                {
                    Taint(name);
                    return null;
                }
                if (scope is null && current is FunctionDefinitionAst function)
                    scope = GetScope(function, rootScope);
            }
            scope ??= rootScope;

            var extent = variable.Extent;
            int start = extent.StartOffset, end = extent.EndOffset;
            if (end > text.Length || end - start < 2 || text[start] is not ('$' or '@'))
            {
                Taint(name);
                return null;
            }
            bool braced = text[start + 1] == '{';
            int innerEnd = braced ? end - 1 : end;
            int nameStart = innerEnd - name.Length;
            if (braced && text[innerEnd] != '}' || nameStart <= start ||
                text[nameStart - 1] is not ('$' or '@' or '{' or ':') ||
                !text.AsSpan(nameStart, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                Taint(name);
                return null;
            }

            return new(start, end, nameStart, innerEnd, name, scope, qualifier,
                parameter is not null || IsWrite(variable) ? VariableOccurrenceKind.Write : VariableOccurrenceKind.Read,
                parameter);
        }

        private Scope GetScope(FunctionDefinitionAst function, Scope rootScope)
        {
            if (scopes.TryGetValue(function, out var scope))
                return scope;
            Scope? parent = null;
            for (Ast? current = function.Parent; current is not null && parent is null; current = current.Parent)
                if (current is FunctionDefinitionAst outer)
                    parent = GetScope(outer, rootScope);
            scope = new(function, parent ?? rootScope);
            scopes[function] = scope;
            return scope;
        }

        private static bool IsWrite(VariableExpressionAst variable)
        {
            Ast child = variable;
            for (Ast? parent = variable.Parent; parent is not null; child = parent, parent = parent.Parent)
            {
                switch (parent)
                {
                    case AttributedExpressionAst:
                    case ArrayLiteralAst:
                        continue;
                    case AssignmentStatementAst assignment:
                        return assignment.Left == child;
                    case ForEachStatementAst loop:
                        return loop.Variable == child;
                    case UnaryExpressionAst unary:
                        return unary.TokenKind is TokenKind.PlusPlus or TokenKind.MinusMinus or
                            TokenKind.PostfixPlusPlus or TokenKind.PostfixMinusMinus;
                    default:
                        return false;
                }
            }
            return false;
        }

        private Binding GetBinding(Scope scope, string name)
        {
            if (!scope.Bindings.TryGetValue(name, out var binding))
                scope.Bindings.Add(name, binding = new(name, scope));
            return binding;
        }

        private Binding GetUnscoped(string key, string name)
        {
            if (!unscoped.TryGetValue(key, out var binding))
                unscoped.Add(key, binding = new(name, null));
            return binding;
        }

        private Binding Resolve(Scope scope, string name)
        {
            for (Scope? current = scope; current is not null; current = current.Parent)
                if (current.Bindings.TryGetValue(name, out var binding))
                    return binding;
            return GetUnscoped(name, name);
        }

        private static void ClassifyParameter(Binding binding, ParameterAst parameter)
        {
            var owner = parameter.Parent is ParamBlockAst block ? block.Parent?.Parent : parameter.Parent;
            // Script parameters are the file's public interface; script block parameters may bind by name at runtime.
            if (owner is not FunctionDefinitionAst function || binding.Function is { } other && other != function)
            {
                binding.Blocked = true;
                return;
            }
            binding.Function = function;
            binding.Parameter = parameter;
        }

        private void AddArguments(List<Binding> bindings, List<VariableOccurrence> occurrences)
        {
            if (taintAll)
                return;
            var functions = root.FindAll(static node => node is FunctionDefinitionAst, searchNestedScriptBlocks: true)
                .Cast<FunctionDefinitionAst>().ToArray();
            var counts = functions.GroupBy(static function => Unscope(function.Name), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static group => group.Key, static group => group.Count(), StringComparer.OrdinalIgnoreCase);
            Dictionary<FunctionDefinitionAst, CommandAst[]> calls = [];
            List<(int Start, int End, int Binding)> arguments = [];
            foreach (var binding in bindings)
            {
                if (binding is not { Function: { } function, Parameter: { } parameter })
                    continue;
                if (function.Name.IndexOfAny([':', '/', '\\']) >= 0 || counts[Unscope(function.Name)] != 1 ||
                    function.Body.DynamicParamBlock is not null)
                {
                    binding.Blocked = true;
                    continue;
                }
                if (!calls.TryGetValue(function, out var commands))
                    calls[function] = commands = [.. root.FindAll(node => node is CommandAst command &&
                        command.InvocationOperator == TokenKind.Unknown &&
                        command.CommandElements[0] is StringConstantExpressionAst { StringConstantType: StringConstantType.BareWord } &&
                        string.Equals(command.GetCommandName(), function.Name, StringComparison.OrdinalIgnoreCase),
                        searchNestedScriptBlocks: true).Cast<CommandAst>()];

                var known = Parameters(function, out var aliases);
                // A renamed parameter must not collide with an alias, so aliases count as taken names.
                tainted.UnionWith(aliases);
                if (function.Extent.Text.Contains("BoundParameters", StringComparison.OrdinalIgnoreCase) ||
                    mentions.Contains(binding.Name) || ByPropertyName(parameter))
                    binding.Blocked = true;
                foreach (var command in commands)
                {
                    foreach (var element in command.CommandElements)
                    {
                        if (element is VariableExpressionAst { Splatted: true })
                            binding.Blocked = true;
                        if (element is not CommandParameterAst argument)
                            continue;
                        int start = argument.Extent.StartOffset, nameEnd = start + 1 + argument.ParameterName.Length;
                        if (string.Equals(argument.ParameterName, binding.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            if (nameEnd <= text.Length && text[start] == '-' &&
                                text.AsSpan(start + 1, argument.ParameterName.Length).SequenceEqual(argument.ParameterName))
                                arguments.Add((start, nameEnd, binding.Index));
                            else
                                binding.Blocked = true;
                        }
                        else if (!known.Contains(argument.ParameterName) &&
                                 !AnalysisProtocol.IsCommonParameter(argument.ParameterName))
                            binding.Blocked = true;
                    }
                }
            }
            if (arguments.Count == 0)
                return;
            if (occurrences.Count + arguments.Count > AnalysisProtocol.MaximumVariableOccurrences)
            {
                taintAll = true;
                return;
            }

            // Arguments never overlap variable spans, so merging by start keeps the list sorted.
            var merged = occurrences.Select(static item => (Item: item, Argument: false))
                .Concat(arguments.Select(static item => (Item: new VariableOccurrence(item.Start, item.End, item.Start + 1,
                    item.End, item.Binding, VariableOccurrenceKind.Argument), Argument: true)))
                .OrderBy(static item => item.Item.Start).ToList();
            occurrences.Clear();
            foreach (var binding in bindings)
                binding.Occurrences.Clear();
            foreach (var (item, _) in merged)
            {
                bindings[item.Binding].Occurrences.Add(occurrences.Count);
                occurrences.Add(item);
            }
        }

        private static HashSet<string> Parameters(FunctionDefinitionAst function, out List<string> aliases)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            aliases = [];
            IEnumerable<ParameterAst> parameters = function.Body.ParamBlock?.Parameters ??
                (IEnumerable<ParameterAst>?)function.Parameters ?? [];
            foreach (var parameter in parameters)
            {
                names.Add(parameter.Name.VariablePath.UserPath);
                foreach (var attribute in parameter.Attributes.OfType<AttributeAst>())
                    if (attribute.TypeName.Name.Equals("Alias", StringComparison.OrdinalIgnoreCase))
                        foreach (var alias in attribute.PositionalArguments.OfType<StringConstantExpressionAst>())
                        {
                            names.Add(alias.Value);
                            aliases.Add(alias.Value);
                        }
            }
            return names;
        }

        private static bool ByPropertyName(ParameterAst parameter) =>
            parameter.Attributes.OfType<AttributeAst>().Any(static attribute => attribute.NamedArguments.Any(static argument =>
                argument.ArgumentName.Equals("ValueFromPipelineByPropertyName", StringComparison.OrdinalIgnoreCase)));

        private bool IsRenameable(Binding binding)
        {
            if (taintAll || binding.Blocked || binding.Scope is not { } scope || tainted.Contains(binding.Name) ||
                unscoped.ContainsKey(binding.Name) || unscoped.ContainsKey("global:" + binding.Name))
                return false;
            // Dynamic scoping lets a nested scope's assignment shadow or be shadowed by this one at runtime.
            foreach (var other in scopes.Values)
                if (other != scope && other.Bindings.ContainsKey(binding.Name) && (other.Encloses(scope) || scope.Encloses(other)))
                    return false;
            return true;
        }

        private void InspectCommand(CommandAst command)
        {
            var elements = command.CommandElements;
            if (command.InvocationOperator is TokenKind.Ampersand or TokenKind.Dot &&
                elements[0] is not ScriptBlockExpressionAst)
                taintAll = true;
            var name = command.GetCommandName() is { } commandName ? commandName[(commandName.LastIndexOf('\\') + 1)..] : null;
            if (name is not null && DynamicCommands.Contains(name))
                taintAll = true;

            for (int index = 1; index < elements.Count; index++)
            {
                if (elements[index] is not CommandParameterAst parameter || !IsVariableParameter(parameter.ParameterName))
                    continue;
                var argument = parameter.Argument ?? (index + 1 < elements.Count &&
                    elements[index + 1] is not CommandParameterAst ? elements[index + 1] : null);
                if (argument is StringConstantExpressionAst { Value: var value })
                    Taint(value.TrimStart('+'));
                else
                    taintAll = true;
            }

            if (name is null || !VariableCommands.Contains(name))
                return;
            bool named = false;
            for (int index = 1; index < elements.Count; index++)
            {
                var element = elements[index];
                if (element is CommandParameterAst parameter)
                {
                    if (parameter.ParameterName.Length > 0 &&
                        "Name".StartsWith(parameter.ParameterName, StringComparison.OrdinalIgnoreCase))
                    {
                        named = true;
                        var argument = parameter.Argument ?? (index + 1 < elements.Count ? elements[index + 1] : null);
                        if (!TaintConstants(argument))
                            taintAll = true;
                    }
                    else if (parameter.Argument is { } inline)
                        TaintConstants(inline);
                    continue;
                }
                if (!TaintConstants(element) && !named)
                    taintAll = true;
            }
            if (elements.Count == 1)
                taintAll = true;
        }

        private static bool IsVariableParameter(string name) =>
            VariableParameterAliases.Contains(name) || name.Length >= 3 &&
            VariableParameters.Any(parameter => parameter.StartsWith(name, StringComparison.OrdinalIgnoreCase));

        private bool TaintConstants(Ast? argument)
        {
            switch (argument)
            {
                case StringConstantExpressionAst constant:
                    Taint(constant.Value);
                    return true;
                case ArrayLiteralAst list:
                    bool all = true;
                    foreach (var element in list.Elements)
                        all &= TaintConstants(element);
                    return all;
                default:
                    return false;
            }
        }

        private void InspectString(Ast node, string value)
        {
            if (value.StartsWith("variable:", StringComparison.OrdinalIgnoreCase))
                Taint(value["variable:".Length..].TrimStart('\\', '/'));
            if (node is StringConstantExpressionAst &&
                !(node.Parent is CommandAst command && command.CommandElements[0] == node) &&
                !(node.Parent is MemberExpressionAst member && member.Member == node) &&
                mentions.Count < AnalysisProtocol.MaximumVariableOccurrences)
                mentions.Add(value);
        }

        private void Taint(string name)
        {
            if (name.Length == 0 || name.IndexOfAny(['*', '?', '[']) >= 0)
                taintAll = true;
            else
                tainted.Add(name);
        }

        private static string Unscope(string name)
        {
            int colon = name.IndexOf(':');
            return colon >= 0 && name[..colon].ToLowerInvariant() is "global" or "local" or "private" or "script"
                ? name[(colon + 1)..] : name;
        }
    }
}
