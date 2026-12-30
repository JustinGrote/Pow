using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Reflection;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

/// <summary>
/// Names and descriptions of the session's variables and loaded commands, so they can be completed and hovered
/// without running anything in it.
/// </summary>
internal sealed partial class SessionCompletionCache
{
    private const BindingFlags Internal = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int CommandKind = 3;
    private const int VariableKind = 6;
    private readonly string[] variables;
    private readonly string[] commands;
    private readonly Dictionary<string, string?> variableDescriptions;
    private readonly Dictionary<string, string?> commandDescriptions;

    private readonly Dictionary<string, CommandInfo> commandTable;
    // Register-ArgumentCompleter only stores script blocks, which need the session: just their keys are kept.
    private readonly string[] scriptCompleters;
    private readonly HashSet<string> nativeCompleters;

    private SessionCompletionCache(Dictionary<string, string?> variables, Dictionary<string, string?> commands,
        Dictionary<string, CommandInfo> commandTable, string[] scriptCompleters, HashSet<string> nativeCompleters)
    {
        this.commandTable = commandTable;
        this.scriptCompleters = scriptCompleters;
        this.nativeCompleters = nativeCompleters;
        variableDescriptions = variables;
        commandDescriptions = commands;
        this.variables = Sorted(variables.Keys);
        this.commands = Sorted(commands.Keys);
    }

    // Must run on the runspace's pipeline thread: the engine's tables are not thread-safe.
    // PowerShell has no public API that enumerates them without running a command.
    internal static SessionCompletionCache? Capture(Runspace runspace)
    {
        var context = Property(runspace, "ExecutionContext");
        var state = Property(context, "TopLevelSessionState");
        if (Table(state, "GetVariableTable") is not IDictionary<string, PSVariable> variables ||
            Table(state, "GetFunctionTable") is not IDictionary<string, FunctionInfo> functions ||
            Table(state, "GetAliasTable") is not IDictionary<string, AliasInfo> aliases ||
            Table(state, "GetCmdletTable") is not IDictionary<string, List<CmdletInfo>> cmdlets)
            return null;

        var variableDescriptions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in variables.Values)
            if (item.Visibility == SessionStateEntryVisibility.Public && (item.Options & ScopedItemOptions.Private) == 0)
                variableDescriptions[item.Name] = Shorten(item.Description);

        // Later entries win, matching how PowerShell resolves a name: alias, then function, then cmdlet.
        var commandDescriptions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var commandTable = new Dictionary<string, CommandInfo>(StringComparer.OrdinalIgnoreCase);
        void Add(CommandInfo command, string name, string? description)
        {
            commandTable[name] = command;
            commandDescriptions[name] = Shorten(description);
        }
        foreach (var (name, entries) in cmdlets)
            if (entries.FirstOrDefault(static cmdlet => cmdlet.Visibility == SessionStateEntryVisibility.Public) is { } cmdlet)
                Add(cmdlet, name, null);
        foreach (var item in functions.Values)
            if (item.Visibility == SessionStateEntryVisibility.Public && (item.Options & ScopedItemOptions.Private) == 0)
                Add(item, item.Name, item.Description);
        foreach (var item in aliases.Values)
            if (item.Visibility == SessionStateEntryVisibility.Public && (item.Options & ScopedItemOptions.Private) == 0)
                Add(item, item.Name, item.Description);

        return new(variableDescriptions, commandDescriptions, commandTable, Keys(context, "CustomArgumentCompleters"),
            Keys(context, "NativeArgumentCompleters").ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private static string[] Keys(object? context, string name) =>
        Property(context, name) is IDictionary<string, ScriptBlock> completers ? completers.Keys.ToArray() : [];

    private static string? Shorten(string? description) => string.IsNullOrWhiteSpace(description) ? null
        : description[..Math.Min(description.Length, CompletionProtocol.MaximumDescriptionLength)];

    internal static CompletionReply Annotate(SessionCompletionCache? cache, CompletionRequest request, CompletionReply reply)
    {
        HashSet<string>? documentVariables = null;
        if (reply.Choices.Any(static choice => choice.Kind == VariableKind) &&
            StaticPowerShellParser.TryParse(request.Text, out var ast, out _, out _) is null && ast is not null)
            documentVariables = VisibleDocumentVariables(ast, reply.Start);

        return reply with
        {
            Choices = reply.Choices.Select(choice => choice.Kind switch
            {
                CommandKind => choice with { Description = cache?.commandDescriptions.GetValueOrDefault(choice.Text) },
                VariableKind => AnnotateVariable(choice),
                _ => choice,
            }).ToArray(),
        };

        CompletionChoice AnnotateVariable(CompletionChoice choice)
        {
            var path = choice.Text.TrimStart('$', '@');
            if (path is ['{', .., '}'])
                path = path[1..^1];
            return documentVariables?.Contains(path) == true
                ? choice with { IsDocumentVariable = true }
                : choice with { Description = cache?.VariableDescription(path) };
        }
    }

    // Only global variables are cached, so other scopes and drives have no description.
    private string? VariableDescription(string path) => variableDescriptions.GetValueOrDefault(
        path.StartsWith("global:", StringComparison.OrdinalIgnoreCase) ? path["global:".Length..] : path);

    /// <summary>
    /// Answers a hover over a variable or command name, or a request for the help of a command. A null reply means the
    /// session has to look the command up; <paramref name="resolve"/> does that when it runs on the pipeline thread.
    /// </summary>
    internal static CompletionReply? Describe(SessionCompletionCache? cache, CompletionRequest request,
        Func<string, CommandInfo?>? resolve = null)
    {
        var none = new CompletionReply(CompletionProtocol.Version, 0, 0, []);
        if (StaticPowerShellParser.TryParse(request.Text, out var ast, out _, out _) is not null || ast is null)
            return none;

        bool Covers(Ast node) => node.Extent.StartOffset <= request.Offset && request.Offset < node.Extent.EndOffset;
        if (request.Kind == CompletionRequestKind.Hover &&
            ast.Find(node => node is VariableExpressionAst && Covers(node), true) is VariableExpressionAst variable)
        {
            // A parameter of an enclosing scope is a different variable from a global of the same name.
            bool Declares(IEnumerable<ParameterAst>? parameters) => parameters?.Any(parameter =>
                parameter.Name.VariablePath.UserPath.Equals(variable.VariablePath.UserPath, StringComparison.OrdinalIgnoreCase)) == true;
            for (var scope = variable.Parent; scope is not null; scope = scope.Parent)
                if (Declares((scope as ScriptBlockAst)?.ParamBlock?.Parameters) || Declares((scope as FunctionDefinitionAst)?.Parameters))
                    return none;
            var description = cache?.VariableDescription(variable.VariablePath.UserPath);
            var text = variable.Extent.Text;
            return description is null || text.Length > 2048 ? none : new(CompletionProtocol.Version,
                variable.Extent.StartOffset, text.Length, [new(text, text, VariableKind, description)]);
        }

        if (FindCommand(ast, request) is not { CommandElements: [StringConstantExpressionAst name, ..] } command ||
            name.Extent.Text.Length > 2048)
            return none;
        var info = cache?.Lookup(name.Value) ?? resolve?.Invoke(name.Value);
        if (info is null)
            return resolve is null && request.Kind == CompletionRequestKind.Command ? null : none;

        var commandDescription = cache?.commandDescriptions.GetValueOrDefault(name.Value);
        var help = Help(info, command, request.Offset, commandDescription);
        var typed = name.Extent.Text;
        CompletionChoice[] choices = request.Kind == CompletionRequestKind.Hover && commandDescription is not null
            ? [new(typed, typed, CommandKind, commandDescription)] : [];
        return help is null && choices.Length == 0 ? none : new(CompletionProtocol.Version,
            name.Extent.StartOffset, typed.Length, choices, Command: help);
    }

    private static object? Property(object? instance, string name) =>
        instance?.GetType().GetProperty(name, Internal)?.GetValue(instance);

    private static object? Table(object? state, string name) =>
        state?.GetType().GetMethod(name, Internal, Type.EmptyTypes)?.Invoke(state, null);

    private static string[] Sorted(IEnumerable<string> names) =>
        names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// Answers a variable, command name, or argument value request. A null reply means the session has to be asked,
    /// for the given purpose.
    /// </summary>
    internal static (CompletionReply? Reply, string Purpose) Complete(SessionCompletionCache? cache, CompletionRequest request)
    {
        int offset = request.Offset;
        if (StaticPowerShellParser.TryParse(request.Text, out var ast, out var tokens, out _) is not null || ast is null)
            return (null, "completion of a buffer that cannot be statically parsed");

        var token = TokenAt(tokens, offset);
        if (token is VariableToken || token?.Text == "$")
        {
            var reply = cache?.CompleteVariable(ast, token, offset);
            return (reply, "variable completion (not answered by the session cache)");
        }

        if (ast.Find(node => node is CommandAst { CommandElements: [StringConstantExpressionAst
                { StringConstantType: StringConstantType.BareWord } name, ..] } &&
                name.Extent.StartOffset < offset && offset <= name.Extent.EndOffset, true)
            is CommandAst { CommandElements: [StringConstantExpressionAst head, ..] } && IsCommandName(head.Value))
        {
            var prefix = request.Text[head.Extent.StartOffset..offset];
            var reply = cache is null ? null : Reply(head.Extent.StartOffset, head.Extent.EndOffset,
                cache.commands.Where(name => IsCommandName(name) && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(name => new CompletionChoice(name, name, CommandKind, cache.commandDescriptions[name])));
            return (reply, "command completion (not answered by the session cache)");
        }

        // "-Name:" is waiting for a value.
        if (token?.Text is ['-', ..] text && !text.EndsWith(':'))
            return (null, "parameter completion");

        try
        {
            if (cache?.CompleteArgument(ast, request.Text, offset) is var (argument, argumentPurpose) &&
                (argument is not null || argumentPurpose is not null))
                return (argument, argumentPurpose ?? "");
        }
        // Parameter metadata runs third-party attribute code, which must not stop the listener.
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Argument completion outside the session failed ({ex.GetType().Name}).");
        }
        int start = offset;
        while (start > 0 && (char.IsLetterOrDigit(request.Text[start - 1]) || request.Text[start - 1] == '_'))
            start--;
        return (null, start > 0 && request.Text[start - 1] is '.' or ':'
            ? "member or path completion" : "argument, path, or type completion");
    }

    private CompletionReply? CompleteVariable(ScriptBlockAst ast, Token token, int offset)
    {
        int start = token.Extent.StartOffset;
        var prefix = token.Extent.Text[1..(offset - start)];
        var sigil = token.Extent.Text[..1];
        var scope = "";
        IEnumerable<string> names;
        var documentVariables = VisibleDocumentVariables(ast, start);
        int colon = prefix.IndexOf(':');
        if (colon < 0)
            names = Sorted(documentVariables.Where(static path => !path.Contains(':')).Concat(variables));
        else
        {
            scope = prefix[..(colon + 1)];
            prefix = prefix[(colon + 1)..];
            if (scope.Equals("env:", StringComparison.OrdinalIgnoreCase))
                names = Sorted(Environment.GetEnvironmentVariables().Keys.Cast<string>());
            else if (scope.Equals("global:", StringComparison.OrdinalIgnoreCase))
                names = Sorted(documentVariables.Where(path => path.StartsWith(scope, StringComparison.OrdinalIgnoreCase))
                    .Select(path => path[scope.Length..]).Concat(variables));
            else
                return null;
        }

        return Reply(start, token.Extent.EndOffset, names
            .Where(name => IsVariableName(name) && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(name =>
            {
                bool fromDocument = documentVariables.Contains(scope + name);
                return new CompletionChoice($"{sigil}{scope}{name}", name, VariableKind,
                    fromDocument ? null : VariableDescription(scope + name), fromDocument);
            }));
    }

    private static HashSet<string> VisibleDocumentVariables(ScriptBlockAst ast, int before)
    {
        var current = ast.FindAll(node => node is ScriptBlockAst block && !IsDotSourced(block) &&
                node.Extent.StartOffset <= before && before < node.Extent.EndOffset, true)
            .OfType<ScriptBlockAst>().LastOrDefault() ?? ast;
        var visible = new HashSet<ScriptBlockAst>();
        for (Ast? parent = current; parent is not null; parent = parent.Parent)
            if (parent is ScriptBlockAst block && !IsDotSourced(block))
                visible.Add(block);

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in ast.FindAll(static node => node is AssignmentStatementAst or ParameterAst or ForEachStatementAst, true))
        {
            var variable = node switch
            {
                AssignmentStatementAst { Left: ConvertExpressionAst { Child: VariableExpressionAst typed } } => typed,
                AssignmentStatementAst assignment => assignment.Left as VariableExpressionAst,
                ParameterAst parameter => parameter.Name,
                _ => ((ForEachStatementAst)node).Variable,
            };
            if (variable is null || variable.Extent.EndOffset > before)
                continue;

            var scope = DeclarationScope(node);
            if (!visible.Contains(scope))
                continue;

            var path = variable.VariablePath;
            var name = path.UserPath[(path.UserPath.IndexOf(':') + 1)..];
            if (path.IsScript)
                scope = ast;
            if (path.IsGlobal)
            {
                paths.Add($"global:{name}");
                paths.Add(name);
            }
            else if (path.IsUnqualified || path.IsScript || path.IsLocal || path.IsPrivate)
            {
                if (!path.IsPrivate || scope == current)
                    paths.Add(name);
                if (scope == ast && (!path.IsPrivate || scope == current))
                    paths.Add($"script:{name}");
                if (scope == current)
                {
                    paths.Add($"local:{name}");
                    paths.Add($"private:{name}");
                }
            }
        }
        return paths;

        ScriptBlockAst DeclarationScope(Ast node)
        {
            for (Ast? parent = node.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is ScriptBlockAst block && !IsDotSourced(block))
                    return block;
                if (parent is FunctionDefinitionAst function)
                    return function.Body;
            }
            return ast;
        }

        static bool IsDotSourced(ScriptBlockAst block) =>
            block.Parent is ScriptBlockExpressionAst
                { Parent: CommandAst { InvocationOperator: TokenKind.Dot, CommandElements: [var head, ..] } } expression &&
            ReferenceEquals(head, expression);
    }

    private static Token? TokenAt(IEnumerable<Token> tokens, int offset)
    {
        foreach (var token in tokens)
        {
            if (token.Extent.StartOffset >= offset || token.Extent.EndOffset < offset)
                continue;
            return token is StringExpandableToken { NestedTokens: { } nested } ? TokenAt(nested, offset) ?? token : token;
        }
        return null;
    }

    private static bool IsCommandName(string name) =>
        name.Length is > 0 and <= 2048 && char.IsLetter(name[0]) &&
        name.All(static character => char.IsLetterOrDigit(character) || character is '-' or '_');

    // Other names need ${braces}, which is left to PowerShell's own completion.
    private static bool IsVariableName(string name) =>
        name.Length is > 0 and <= 1024 &&
        name.All(static character => char.IsLetterOrDigit(character) || character is '_' or '?');

    // No match may only mean the cache is stale or incomplete, so the session is asked instead.
    private static CompletionReply? Reply(int start, int end, IEnumerable<CompletionChoice> matches)
    {
        var choices = matches.Take(CompletionProtocol.MaximumChoices).ToArray();
        return choices.Length == 0 ? null : new(CompletionProtocol.Version, start, end - start, choices);
    }
}
