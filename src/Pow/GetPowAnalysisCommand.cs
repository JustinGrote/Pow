using System.Management.Automation;
using System.Management.Automation.Language;
using PowerShellLsp.Debugging;
using PowerShellLsp.Worker;

namespace Pow.Module;

[Cmdlet(VerbsCommon.Get, "PowAnalysis")]
[OutputType(typeof(AnalysisResponse))]
public sealed class GetPowAnalysisCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    [AllowEmptyString]
    public string Text { get; set; } = "";

    [Parameter]
    public SwitchParameter SymbolsOnly { get; set; }

    [Parameter]
    public SwitchParameter IncludeOutline { get; set; }

    [Parameter]
    public SwitchParameter IncludeLabels { get; set; }

    protected override void ProcessRecord() => WriteObject(Analyze(
        Text, SymbolsOnly.IsPresent, IncludeOutline.IsPresent, IncludeLabels.IsPresent));

    public static AnalysisResponse Analyze(string text, bool symbolsOnly = false, bool includeOutline = false,
        bool includeLabels = false)
    {
        var deferred = StaticPowerShellParser.TryParse(text, out var ast, out var tokens, out var errors);
        if (deferred is not null)
            return new(AnalysisProtocol.Version, [deferred], [], [], [], [], [], true, null, null, null, null);

        if (symbolsOnly)
            return new(AnalysisProtocol.Version, [], StaticPowerShellSymbols.GetFunctions(ast!, tokens),
                [], [], [], [], false, GetTypeAnalysis(ast!, tokens, text, definitionsOnly: true), null, null, null,
                CommandCalls: StaticPowerShellSymbols.GetCommandCalls(ast!));

        var functionAsts = ast!.FindAll(static node => node is FunctionDefinitionAst, true)
            .Cast<FunctionDefinitionAst>().ToArray();
        var functions = functionAsts.Select(function => StaticPowerShellSymbols.GetOutlineFunction(function, tokens))
            .ToArray();
        var diagnostics = errors.Select(error => new ParseDiagnostic(
            error.Extent.StartOffset, error.Extent.EndOffset, error.ErrorId, error.Message)).ToArray();
        var folds = ast.FindAll(static node =>
                node is StatementBlockAst or ScriptBlockExpressionAst or FunctionDefinitionAst, true)
            .Where(block => block.Extent.EndLineNumber > block.Extent.StartLineNumber)
            .Select(block => new Fold(block.Extent.StartOffset, block.Extent.EndOffset)).ToArray();

        var labelOffsets = includeLabels ? StaticPowerShellSymbols.GetLabelOffsets(ast, tokens) : null;
        var highlights = tokens.Select(token =>
        {
            HighlightKind? kind = token.Kind switch
            {
                _ when labelOffsets?.Contains(token.Extent.StartOffset) == true => HighlightKind.Label,
                TokenKind.Comment => HighlightKind.Comment,
                TokenKind.Variable or TokenKind.SplattedVariable => HighlightKind.Variable,
                TokenKind.StringLiteral or TokenKind.StringExpandable or TokenKind.HereStringLiteral
                    or TokenKind.HereStringExpandable => HighlightKind.String,
                TokenKind.Number => HighlightKind.Number,
                _ => GetTokenHighlightKind(token),
            };
            return kind is { } value
                ? new Highlight(token.Extent.StartOffset, token.Extent.EndOffset, value)
                : null;
        }).Where(static item => item is not null).Select(static item => item!).ToArray();

        bool hasDynamicInvocation = ast.UsingStatements.Count > 0;
        var links = GetFileLinks(ast, text);
        HashSet<int>? staticImports = null;
        foreach (var link in links)
            if (link.DotSourceStart is { } start)
                (staticImports ??= []).Add(start);

        List<CommandReference>? externalCalls =
            staticImports is not null && !hasDynamicInvocation ? [] : null;
        bool checkScriptParameters = ast.ParamBlock is { Parameters.Count: > 0 } &&
            ast.DynamicParamBlock is null && errors.Length == 0 && !hasDynamicInvocation;
        FunctionOccurrence[] occurrences = [];
        FunctionCall[]? functionCalls = null;
        if (functionAsts.Length > 0 || externalCalls is not null || checkScriptParameters)
            occurrences = GetFunctionOccurrences(ast, functionAsts, tokens, ref hasDynamicInvocation, staticImports,
                ref externalCalls, ref functionCalls, checkScriptParameters);

        var parameterVariableUses = errors.Length == 0 && !hasDynamicInvocation &&
            (occurrences.Length > 0 || checkScriptParameters)
                ? StaticPowerShellSymbols.GetParameterVariableUses(ast, text, occurrences)
                : null;
        return new(AnalysisProtocol.Version, diagnostics, functions, folds, highlights, occurrences, links,
            hasDynamicInvocation, GetTypeAnalysis(ast, tokens, text, includeOutline: includeOutline),
            externalCalls?.ToArray(), functionCalls, parameterVariableUses,
            includeOutline ? StaticPowerShellSymbols.GetOutlineSymbols(ast) : null,
            errors.Length == 0 ? StaticPowerShellVariables.Analyze(ast, text) : null,
            CommandCalls: StaticPowerShellSymbols.GetCommandCalls(ast));
    }

    private static HighlightKind? GetTokenHighlightKind(Token token)
    {
        if (token.TokenFlags.HasFlag(TokenFlags.Keyword))
            return HighlightKind.Keyword;
        if (token.TokenFlags.HasFlag(TokenFlags.TypeName))
            return HighlightKind.Type;
        if (token.TokenFlags.HasFlag(TokenFlags.CommandName))
            return HighlightKind.Function;
        if ((token.TokenFlags & (TokenFlags.BinaryOperator | TokenFlags.AssignmentOperator |
            TokenFlags.UnaryOperator)) != 0)
            return HighlightKind.Operator;
        return null;
    }

    private static TypeAnalysis? GetTypeAnalysis(ScriptBlockAst ast, Token[] tokens, string text,
        bool definitionsOnly = false, bool includeOutline = false)
    {
        if (!text.Contains("class", StringComparison.OrdinalIgnoreCase) &&
            !text.Contains("enum", StringComparison.OrdinalIgnoreCase))
            return null;

        var nodes = ast.FindAll(node => node is TypeDefinitionAst ||
            !definitionsOnly && node is TypeExpressionAst or TypeConstraintAst, true).ToArray();
        var definitionAsts = nodes.OfType<TypeDefinitionAst>().ToArray();
        var nameCounts = definitionAsts.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(item => item.Key, item => item.Count(), StringComparer.OrdinalIgnoreCase);
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        var definitions = new List<TypeSymbol>();
        foreach (var definition in definitionAsts)
        {
            if (definition.Parent != ast.EndBlock || !ast.EndBlock.Unnamed || nameCounts[definition.Name] != 1)
                continue;
            int afterAttributes = definition.Attributes.Count > 0
                ? definition.Attributes[^1].Extent.EndOffset
                : definition.Extent.StartOffset;
            string keyword = definition.IsEnum ? "Enum" : "Class";
            while (index < tokens.Length && tokens[index].Extent.StartOffset < definition.Extent.EndOffset &&
                (tokens[index].Extent.StartOffset < afterAttributes || tokens[index].Kind.ToString() != keyword))
                index++;
            if (index + 1 >= tokens.Length || tokens[index].Extent.StartOffset >= definition.Extent.EndOffset)
                continue;
            var nameToken = tokens[index + 1];
            if (!string.Equals(nameToken.Text, definition.Name, StringComparison.OrdinalIgnoreCase))
                continue;

            string? baseName = definition.IsClass && definition.BaseTypes.Count > 0 &&
                definition.BaseTypes[0].TypeName is TypeName
                    ? definition.BaseTypes[0].TypeName.FullName
                    : null;
            declared.Add(definition.Name);
            var members = includeOutline ? StaticPowerShellSymbols.GetTypeMembers(definition, tokens) : null;
            definitions.Add(new(definition.Extent.StartOffset, definition.Extent.EndOffset,
                nameToken.Extent.StartOffset, nameToken.Extent.EndOffset, definition.Name, definition.IsEnum,
                baseName, members));
        }
        if (declared.Count == 0)
            return null;
        if (definitionsOnly)
            return new([.. definitions], []);

        var references = nodes.Where(node => node is not TypeDefinitionAst)
            .Select(node => ((Ast)node) switch
            {
                TypeExpressionAst expression when expression.TypeName is TypeName name &&
                    declared.Contains(name.FullName) => new TypeReference(
                        name.Extent.StartOffset, name.Extent.EndOffset, name.FullName),
                TypeConstraintAst constraint when constraint.TypeName is TypeName name &&
                    declared.Contains(name.FullName) => new TypeReference(
                        name.Extent.StartOffset, name.Extent.EndOffset, name.FullName),
                _ => null,
            }).Where(static item => item is not null).Select(static item => item!).ToArray();
        return new([.. definitions], references);
    }

    private static FileLink[] GetFileLinks(ScriptBlockAst ast, string text)
    {
        if (!text.Contains("PSScriptRoot", StringComparison.OrdinalIgnoreCase))
            return [];
        var links = new List<FileLink>();
        foreach (var command in ast.FindAll(static node =>
            node is CommandAst { InvocationOperator: TokenKind.Dot or TokenKind.Ampersand }, true).Cast<CommandAst>())
        {
            if (command.CommandElements[0] is not ExpandableStringExpressionAst argument ||
                argument.NestedExpressions.Count != 1 ||
                argument.NestedExpressions[0] is not VariableExpressionAst variable ||
                !string.Equals(variable.VariablePath.UserPath, "PSScriptRoot", StringComparison.OrdinalIgnoreCase) ||
                !argument.Value.StartsWith(variable.Extent.Text, StringComparison.OrdinalIgnoreCase))
                continue;
            string suffix = argument.Value[variable.Extent.Text.Length..];
            if (suffix.Length <= 5 || suffix.IndexOfAny(['*', '?']) >= 0 ||
                !suffix.StartsWith('/') && !suffix.StartsWith('\\') ||
                !suffix.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
                continue;
            int? dotSource = command.InvocationOperator == TokenKind.Dot && command.CommandElements.Count == 1 &&
                IsDirectScriptCommand(command, ast) ? command.Extent.StartOffset : null;
            links.Add(new(argument.Extent.StartOffset, argument.Extent.EndOffset, "." + suffix, dotSource));
        }
        return [.. links];
    }

    private static bool IsDirectScriptCommand(CommandAst command, ScriptBlockAst ast) =>
        command.Redirections.Count == 0 && command.Parent is PipelineAst
        {
            PipelineElements.Count: 1, Parent: var parent
        } && parent == ast.EndBlock && ast.EndBlock.Unnamed;

    private static FunctionOccurrence[] GetFunctionOccurrences(ScriptBlockAst ast, FunctionDefinitionAst[] functions,
        Token[] tokens, ref bool hasDynamicInvocation, HashSet<int>? staticImports,
        ref List<CommandReference>? externalCalls, ref FunctionCall[]? functionCalls, bool checkScriptParameters)
    {
        var tokensByOffset = new Dictionary<int, int>();
        for (int index = 0; index < tokens.Length; index++)
            tokensByOffset[tokens[index].Extent.StartOffset] = index;
        var nameCounts = functions.GroupBy(UnscopeFunctionName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(item => item.Key, item => item.Count(), StringComparer.OrdinalIgnoreCase);
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var positionalParameters = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var occurrences = new List<FunctionOccurrence>();
        foreach (var function in functions)
        {
            if (function.Parent is not NamedBlockAst block || block.Parent != ast ||
                function.Name.IndexOfAny([':', '/', '\\']) >= 0 || nameCounts[function.Name] != 1 ||
                !tokensByOffset.TryGetValue(function.Extent.StartOffset, out int keywordIndex) ||
                keywordIndex + 1 >= tokens.Length)
                continue;
            var nameToken = tokens[keywordIndex + 1];
            if (!string.Equals(nameToken.Text, function.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            declared.Add(function.Name);
            IReadOnlyList<ParameterAst> parameters =
                (IReadOnlyList<ParameterAst>?)function.Body.ParamBlock?.Parameters ??
                (IReadOnlyList<ParameterAst>?)function.Parameters ?? [];
            string[] names = [.. parameters.Select(item => item.Name.VariablePath.UserPath)];
            ParameterExtent[]? extents = null;
            if (names.Length > 0 && function.Body.DynamicParamBlock is null)
            {
                extents = [.. parameters.Select(item =>
                    new ParameterExtent(item.Name.Extent.StartOffset, item.Name.Extent.EndOffset))];
                if ((function.Body.ParamBlock is null || function.Body.ParamBlock.Attributes.Count == 0) &&
                    parameters.All(item => item.Attributes.Count == 0))
                    positionalParameters[function.Name] = names;
            }
            occurrences.Add(new(nameToken.Extent.StartOffset, nameToken.Extent.EndOffset, function.Name, true,
                names, null, null, extents));
        }
        if (declared.Count == 0 && externalCalls is null && !checkScriptParameters)
            return [];

        var calls = functionCalls is null ? new List<FunctionCall>() : [.. functionCalls];
        foreach (var command in ast.FindAll(static node => node is CommandAst, true).Cast<CommandAst>())
        {
            string? commandName = command.GetCommandName();
            if ((!hasDynamicInvocation || externalCalls is not null) &&
                (command.InvocationOperator is TokenKind.Ampersand or TokenKind.Dot ||
                 IsDynamicCommand(commandName)))
            {
                hasDynamicInvocation = true;
                if (externalCalls is not null &&
                    staticImports?.Contains(command.Extent.StartOffset) != true)
                    externalCalls = null;
            }
            if (commandName is null ||
                command.InvocationOperator != TokenKind.Unknown ||
                command.CommandElements[0] is not StringConstantExpressionAst
                    { StringConstantType: StringConstantType.BareWord } constant)
                continue;
            var extent = constant.Extent;
            if (!declared.Contains(commandName))
            {
                if (externalCalls is not null && !nameCounts.ContainsKey(commandName) &&
                    IsDirectScriptCommand(command, ast))
                    externalCalls.Add(new(extent.StartOffset, extent.EndOffset, commandName));
                continue;
            }

            Ast? scope = command.Parent;
            while (scope is not null and not ScriptBlockAst)
                scope = scope.Parent;
            if (scope == ast)
            {
                bool hasSplat = false;
                var arguments = command.CommandElements.Select<CommandElementAst, NamedArgument?>(element =>
                {
                    if (element is CommandParameterAst parameter)
                        return new(parameter.Extent.StartOffset,
                            parameter.Extent.StartOffset + 1 + parameter.ParameterName.Length,
                            parameter.ParameterName);
                    if (element is VariableExpressionAst { Splatted: true })
                        hasSplat = true;
                    return null;
                }).Where(static item => item is not null).Select(static item => item!).ToArray();
                PositionalHint[]? positional = null;
                if (arguments.Length == 0 && positionalParameters.TryGetValue(commandName, out var slots))
                    positional = GetPositionalHints(command, slots);
                occurrences.Add(new(extent.StartOffset, extent.EndOffset, commandName, false,
                    null, arguments, positional, null, hasSplat));
            }
            else if (scope?.Parent is FunctionDefinitionAst caller && declared.Contains(caller.Name))
            {
                calls.Add(new(extent.StartOffset, extent.EndOffset, caller.Name, commandName));
            }
        }
        functionCalls = calls.Count > 0 ? [.. calls] : null;
        return [.. occurrences];
    }

    private static bool IsDynamicCommand(string? name) =>
        name?.Split(['\\'], StringSplitOptions.None)[^1] is "Invoke-Expression" or "iex" or "Import-Module"
            or "ipmo" or "New-Alias" or "nal" or "Set-Alias" or "sal";

    private static string UnscopeFunctionName(FunctionDefinitionAst function)
    {
        int colon = function.Name.IndexOf(':');
        return colon >= 0 && function.Name[..colon].ToLowerInvariant() is
            "global" or "local" or "private" or "script"
                ? function.Name[(colon + 1)..]
                : function.Name;
    }

    private static PositionalHint[] GetPositionalHints(CommandAst command, string[] names)
    {
        var elements = command.CommandElements;
        if (elements.Count < 2 || elements.Count > names.Length + 1 || command.Redirections.Count > 0 ||
            command.Parent is not PipelineAst { PipelineElements.Count: 1 })
            return [];
        for (int index = 1; index < elements.Count; index++)
            if (elements[index] is not ConstantExpressionAst constant || constant.Extent.Text.StartsWith('-'))
                return [];
        return [.. Enumerable.Range(1, elements.Count - 1).Select(index =>
            new PositionalHint(elements[index].Extent.StartOffset, names[index - 1],
                elements[index].Extent.EndOffset, index - 1))];
    }
}
