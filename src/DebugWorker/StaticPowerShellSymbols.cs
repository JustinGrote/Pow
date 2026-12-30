using System.Diagnostics.CodeAnalysis;
using System.Management.Automation.Language;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

public static class StaticPowerShellSymbols
{
    public static FunctionSymbol[] GetFunctions(ScriptBlockAst ast, Token[] tokens) =>
        ast.FindAll(static node => node is FunctionDefinitionAst, searchNestedScriptBlocks: true)
            .Cast<FunctionDefinitionAst>()
            .Select(function => GetOutlineFunction(function, tokens))
            .ToArray();

    /// <summary>Returns plain bare-word command invocations, which cross-file navigation matches by name.</summary>
    public static CommandReference[] GetCommandCalls(ScriptBlockAst ast)
    {
        var calls = new List<CommandReference>();
        foreach (var node in ast.FindAll(static node => node is CommandAst, searchNestedScriptBlocks: true))
        {
            var command = (CommandAst)node;
            if (command.InvocationOperator != TokenKind.Unknown ||
                command.CommandElements[0] is not StringConstantExpressionAst
                    { StringConstantType: StringConstantType.BareWord } name ||
                name.Value.Length == 0 || name.Value.IndexOfAny([':', '/', '\\', '.', '$']) >= 0)
                continue;
            calls.Add(new(name.Extent.StartOffset, name.Extent.EndOffset, name.Value));
            if (calls.Count == AnalysisProtocol.MaximumCommandCalls)
                break;
        }
        return [.. calls];
    }

    public static HashSet<int>? GetLabelOffsets(ScriptBlockAst ast, Token[] tokens)
    {
        if (!tokens.Any(static token => token.Kind == TokenKind.Label))
            return null;

        var offsets = new HashSet<int>();
        foreach (var node in ast.FindAll(static node =>
            node is LabeledStatementAst { Label.Length: > 0 } or BreakStatementAst or ContinueStatementAst,
            searchNestedScriptBlocks: true))
        {
            if (node is LabeledStatementAst statement)
            {
                int start = statement.Extent.StartOffset;
                AddToken(TokenKind.Label, start, start + statement.Label.Length + 1);
                continue;
            }

            var target = node is BreakStatementAst @break ? @break.Label : ((ContinueStatementAst)node).Label;
            if (target is not StringConstantExpressionAst { StringConstantType: StringConstantType.BareWord } reference)
                continue;

            // shortcut: limit references to bare words in lexically enclosing bodies; runtime scope requires execution.
            Ast child = node;
            for (Ast? parent = node.Parent; parent is not (null or ScriptBlockAst or TrapStatementAst); parent = parent.Parent)
            {
                if (parent is LabeledStatementAst labeled &&
                    string.Equals(labeled.Label, reference.Value, StringComparison.OrdinalIgnoreCase) &&
                    (parent is LoopStatementAst loop && child == loop.Body ||
                     parent is SwitchStatementAst && child is StatementBlockAst))
                {
                    AddToken(TokenKind.Identifier, reference.Extent.StartOffset, reference.Extent.EndOffset);
                    break;
                }
                child = parent;
            }
        }
        return offsets;

        void AddToken(TokenKind kind, int start, int end)
        {
            int index = FirstTokenAtOrAfter(tokens, start);
            if (index < tokens.Length && tokens[index] is { Kind: var actual, Extent: var extent } &&
                actual == kind && extent.StartOffset == start && extent.EndOffset == end)
                offsets.Add(start);
        }
    }

    public static ParameterVariableUse[]? GetParameterVariableUses(ScriptBlockAst root, string text, FunctionOccurrence[] occurrences)
    {
        Dictionary<string, FunctionOccurrence>? declarations = null;
        foreach (var occurrence in occurrences)
            if (occurrence is { Declaration: true, ParameterExtents.Length: > 0 })
                (declarations ??= new(StringComparer.OrdinalIgnoreCase)).Add(occurrence.Name, occurrence);
        if (declarations is null && root.ParamBlock is null)
            return null;

        List<ParameterVariableUse> uses = [];
        if (declarations is not null)
            root.Visit(new ParameterUseVisitor(root, text, uses, declarations));

        // Script uses share the cap without displacing existing function results.
        if (uses.Count < AnalysisProtocol.MaximumParameterVariableUses &&
            root.DynamicParamBlock is null && root.ParamBlock is { Parameters.Count: > 0 } paramBlock)
        {
            var parameters = new Dictionary<string, ParameterExtent>(StringComparer.OrdinalIgnoreCase);
            foreach (var parameter in paramBlock.Parameters)
            {
                var name = parameter.Name;
                var extent = name.Extent;
                if (!IsPlainVariable(name, text) ||
                    !parameters.TryAdd(name.VariablePath.UserPath, new(extent.StartOffset, extent.EndOffset)))
                    return uses.Count == 0 ? null : [.. uses];
            }
            root.Visit(new ParameterUseVisitor(root, text, uses, null, parameters));
        }
        return uses.Count == 0 ? null : [.. uses];
    }

    private static bool IsPlainVariable(VariableExpressionAst variable, string text)
    {
        var extent = variable.Extent;
        var name = variable.VariablePath.UserPath;
        return !variable.Splatted && variable.VariablePath.IsUnqualified && name is not ("$" or "^" or "?") &&
            extent.EndOffset - extent.StartOffset == name.Length + 1 && text[extent.StartOffset] == '$' &&
            text.AsSpan(extent.StartOffset + 1, name.Length).SequenceEqual(name.AsSpan());
    }

    private sealed class ParameterUseVisitor(ScriptBlockAst root, string text, List<ParameterVariableUse> uses,
        Dictionary<string, FunctionOccurrence>? declarations, Dictionary<string, ParameterExtent>? scriptParameters = null)
        : AstVisitor2
    {
        private ScriptBlockAst? body = scriptParameters is null ? null : root;
        private Dictionary<string, ParameterExtent>? parameters = scriptParameters;

        public override AstVisitAction VisitFunctionDefinition(FunctionDefinitionAst function)
        {
            if (declarations is null || function.Parent is not NamedBlockAst block || block.Parent != root ||
                !declarations.TryGetValue(function.Name, out var declaration) ||
                declaration is not { Parameters: { } names, ParameterExtents: { } extents })
                return AstVisitAction.SkipChildren;

            var map = new Dictionary<string, ParameterExtent>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < names.Length; i++)
                if (!map.TryAdd(names[i], extents[i]))
                    return AstVisitAction.SkipChildren;
            body = function.Body;
            parameters = map;
            return AstVisitAction.Continue;
        }

        public override AstVisitAction VisitScriptBlock(ScriptBlockAst scriptBlock) =>
            scriptBlock == body || scriptBlock == root ? AstVisitAction.Continue : AstVisitAction.SkipChildren;

        public override AstVisitAction VisitParamBlock(ParamBlockAst paramBlock) => AstVisitAction.SkipChildren;
        public override AstVisitAction VisitParameter(ParameterAst parameter) => AstVisitAction.SkipChildren;
        public override AstVisitAction VisitAttribute(AttributeAst attribute) => AstVisitAction.SkipChildren;
        public override AstVisitAction VisitExpandableStringExpression(ExpandableStringExpressionAst expression) => AstVisitAction.SkipChildren;
        public override AstVisitAction VisitTrap(TrapStatementAst trap) => AstVisitAction.SkipChildren;
        public override AstVisitAction VisitDataStatement(DataStatementAst statement) => AstVisitAction.SkipChildren;
        public override AstVisitAction VisitTypeDefinition(TypeDefinitionAst type) => AstVisitAction.SkipChildren;

        public override AstVisitAction VisitVariableExpression(VariableExpressionAst variable)
        {
            var extent = variable.Extent;
            int start = extent.StartOffset, end = extent.EndOffset;
            if (body is not null && start >= body.Extent.StartOffset && end <= body.Extent.EndOffset &&
                IsPlainVariable(variable, text) &&
                parameters!.TryGetValue(variable.VariablePath.UserPath, out var declaration))
            {
                uses.Add(new(start, end, declaration));
                // shortcut: stop after the first capped batch of uses; revisit if large files need more coverage.
                if (uses.Count == AnalysisProtocol.MaximumParameterVariableUses)
                    return AstVisitAction.StopVisit;
            }
            return AstVisitAction.Continue;
        }
    }

    /// <summary>
    /// Projects data-file hashtable keys when the script is a single hashtable literal, such as a module manifest;
    /// otherwise projects the first top-level assignment of each script-scope variable.
    /// </summary>
    public static OutlineSymbol[]? GetOutlineSymbols(ScriptBlockAst root)
    {
        List<OutlineSymbol> symbols = [];
        if (GetDataFileHashtable(root) is { } data)
            AddDataKeys(data, symbols);
        else
            AddScriptVariables(root, symbols);
        return symbols.Count == 0 ? null : [.. symbols];
    }

    private static HashtableAst? GetDataFileHashtable(ScriptBlockAst root) =>
        root is
        {
            ParamBlock: null, DynamicParamBlock: null, BeginBlock: null, ProcessBlock: null, CleanBlock: null,
            EndBlock: { Unnamed: true, Traps: null or { Count: 0 }, Statements: [PipelineAst pipeline] },
        } && IsHashtableLiteral(pipeline, out var hashtable) ? hashtable : null;

    private static bool IsHashtableLiteral(StatementAst statement, [NotNullWhen(true)] out HashtableAst? hashtable)
    {
        hashtable = statement is PipelineAst
        {
            PipelineElements: [CommandExpressionAst { Redirections.Count: 0, Expression: HashtableAst literal }],
        } ? literal : null;
        return hashtable is not null;
    }

    private static void AddDataKeys(HashtableAst hashtable, List<OutlineSymbol> symbols)
    {
        // Walk iteratively so deep literals reach the symbol cap; the host flattens levels beyond its display depth.
        var pending = new Stack<IEnumerator<Tuple<ExpressionAst, StatementAst>>>();
        pending.Push(hashtable.KeyValuePairs.GetEnumerator());
        while (pending.TryPeek(out var pairs))
        {
            if (!pairs.MoveNext())
            {
                pending.Pop().Dispose();
                continue;
            }
            if (symbols.Count == AnalysisProtocol.MaximumOutlineSymbols)
                break;
            var (key, value) = pairs.Current;
            var name = key is StringConstantExpressionAst constant ? constant.Value : key.Extent.Text;
            if (string.IsNullOrWhiteSpace(name))
                continue;
            symbols.Add(new(key.Extent.StartOffset, Math.Max(key.Extent.EndOffset, value.Extent.EndOffset),
                key.Extent.StartOffset, key.Extent.EndOffset, name, OutlineSymbolKind.DataKey));
            if (IsHashtableLiteral(value, out var nested))
                pending.Push(nested.KeyValuePairs.GetEnumerator());
        }
        while (pending.TryPop(out var remaining))
            remaining.Dispose();
    }

    private static void AddScriptVariables(ScriptBlockAst root, List<OutlineSymbol> symbols)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocks = new[] { root.BeginBlock, root.ProcessBlock, root.EndBlock, root.CleanBlock };
        foreach (var assignment in blocks.OfType<NamedBlockAst>().SelectMany(static block => block.Statements)
                     .OfType<AssignmentStatementAst>())
            foreach (var variable in AssignedVariables(assignment.Left))
            {
                if (symbols.Count == AnalysisProtocol.MaximumOutlineSymbols)
                    return;
                var path = variable.VariablePath;
                if (path.IsDriveQualified || variable.Splatted ||
                    string.Equals(path.UserPath, "null", StringComparison.OrdinalIgnoreCase) || !seen.Add(path.UserPath))
                    continue;
                var extent = variable.Extent;
                symbols.Add(new(assignment.Extent.StartOffset, assignment.Extent.EndOffset,
                    extent.StartOffset, extent.EndOffset, "$" + path.UserPath, OutlineSymbolKind.Variable));
            }
    }

    private static IEnumerable<VariableExpressionAst> AssignedVariables(ExpressionAst target)
    {
        // Unwrap [type] and attribute prefixes; member and index targets do not declare variables.
        while (target is AttributedExpressionAst attributed)
            target = attributed.Child;
        if (target is VariableExpressionAst variable)
            yield return variable;
        else if (target is ArrayLiteralAst list)
            foreach (var element in list.Elements)
                foreach (var nested in AssignedVariables(element))
                    yield return nested;
    }

    public static FunctionSymbol GetOutlineFunction(FunctionDefinitionAst function, Token[] tokens)
    {
        var extent = function.Extent;
        if (function.Parent is FunctionMemberAst)
            return new(extent.StartOffset, extent.EndOffset, function.Name, IsMember: true);

        int index = FirstTokenAtOrAfter(tokens, extent.StartOffset);
        if (index < tokens.Length && tokens[index].Kind is TokenKind.Function or TokenKind.Filter or TokenKind.Workflow)
        {
            index = SkipTrivia(tokens, index + 1);
            if (index < tokens.Length && IsName(tokens[index], function.Name, extent.StartOffset,
                Math.Min(extent.EndOffset, function.Body.Extent.StartOffset)))
            {
                var name = tokens[index].Extent;
                return new(extent.StartOffset, extent.EndOffset, function.Name, name.StartOffset, name.EndOffset);
            }
        }
        return new(extent.StartOffset, extent.EndOffset, function.Name);
    }

    public static TypeMemberSymbol[] GetTypeMembers(TypeDefinitionAst type, Token[] tokens)
    {
        List<TypeMemberSymbol> members = [];
        foreach (var member in type.Members)
        {
            var extent = member.Extent;
            if (member.Parent != type || extent.StartOffset < type.Extent.StartOffset ||
                extent.EndOffset > type.Extent.EndOffset || extent.StartOffset >= extent.EndOffset ||
                string.IsNullOrEmpty(member.Name))
                continue;

            Token? name = null;
            TypeMemberKind kind;
            if (member is PropertyMemberAst property)
            {
                if (type.IsEnum)
                {
                    kind = TypeMemberKind.EnumMember;
                    int index = FirstTokenAtOrAfter(tokens, extent.StartOffset);
                    if (index < tokens.Length && tokens[index].Extent.StartOffset == extent.StartOffset &&
                        tokens[index].Kind == TokenKind.Identifier &&
                        IsName(tokens[index], member.Name, extent.StartOffset, extent.EndOffset))
                        name = tokens[index];
                }
                else
                {
                    kind = TypeMemberKind.Property;
                    int index = FirstHeaderToken(tokens, extent.StartOffset, property.PropertyType, property.Attributes);
                    if (index < tokens.Length && tokens[index] is VariableToken { Kind: TokenKind.Variable } variable &&
                        IsPropertyName(variable, member.Name) &&
                        IsWithin(variable, extent.StartOffset,
                            Math.Min(extent.EndOffset, property.InitialValue?.Extent.StartOffset ?? extent.EndOffset)))
                        name = variable;
                }
            }
            else if (!type.IsEnum && member is FunctionMemberAst method)
            {
                kind = method.IsConstructor ? TypeMemberKind.Constructor : TypeMemberKind.Method;
                int index = FirstHeaderToken(tokens, extent.StartOffset, method.ReturnType, method.Attributes);
                int bodyStart = Math.Min(extent.EndOffset, method.Body.Extent.StartOffset);
                if (index < tokens.Length && IsName(tokens[index], member.Name, extent.StartOffset, bodyStart))
                {
                    int next = SkipTrivia(tokens, index + 1);
                    if (next < tokens.Length && tokens[next].Kind == TokenKind.LParen &&
                        tokens[next].Extent.EndOffset <= bodyStart)
                        name = tokens[index];
                }
            }
            else
                continue;

            if (name is not null)
                members.Add(new(extent.StartOffset, extent.EndOffset, name.Extent.StartOffset, name.Extent.EndOffset,
                    member.Name, kind));
        }
        return members.ToArray();
    }

    private static int FirstHeaderToken(Token[] tokens, int start, TypeConstraintAst? annotation,
        IReadOnlyList<AttributeAst> attributes)
    {
        start = Math.Max(start, annotation?.Extent.EndOffset ?? start);
        if (attributes.Count > 0)
            start = Math.Max(start, attributes[^1].Extent.EndOffset);

        int index = SkipTrivia(tokens, FirstTokenAtOrAfter(tokens, start));
        while (index < tokens.Length && tokens[index].Kind is TokenKind.Hidden or TokenKind.Static)
            index = SkipTrivia(tokens, index + 1);
        return index;
    }

    private static int FirstTokenAtOrAfter(Token[] tokens, int offset)
    {
        int low = 0, high = tokens.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (tokens[middle].Extent.StartOffset < offset)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private static int SkipTrivia(Token[] tokens, int index)
    {
        while (index < tokens.Length &&
            tokens[index].Kind is TokenKind.Comment or TokenKind.NewLine or TokenKind.LineContinuation)
            index++;
        return index;
    }

    private static bool IsName(Token token, string name, int start, int end) =>
        IsWithin(token, start, end) &&
        string.Equals(token is StringToken text ? text.Value : token.Text, name, StringComparison.OrdinalIgnoreCase);

    private static bool IsPropertyName(VariableToken token, string name)
    {
        var path = token.VariablePath;
        var identifier = path.UserPath.AsSpan();
        if (!path.IsUnqualified)
            identifier = identifier[(identifier.IndexOf(':') + 1)..];
        return identifier.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWithin(Token token, int start, int end) =>
        token.Extent.StartOffset >= start && token.Extent.StartOffset < token.Extent.EndOffset &&
        token.Extent.EndOffset <= end;
}
