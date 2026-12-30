using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Internal;
using System.Management.Automation.Language;
using System.Reflection;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

// Completes command argument values from parameter metadata, using only sources that need no runspace.
// Anything uncertain returns no reply, which leaves the request to PowerShell's own completion.
internal sealed partial class SessionCompletionCache
{
    private const int ValueKind = 12;
    private static readonly TimeSpan CompleterTimeout = TimeSpan.FromMilliseconds(500);
    // Only the single pipe listener uses these.
    private static readonly HashSet<string> slowAttempts = new(StringComparer.OrdinalIgnoreCase);
    private static Task? outstanding;

    // Create runs the attribute's constructor, which may be third-party code.
    private sealed record Declared(Type? Type, Func<Attribute?> Create);

    private sealed record Parameter(string Name, Type Type, string[] Aliases, int[] Positions,
        Declared[] Attributes, bool IsCommon = false)
    {
        public bool IsSwitch => Type == typeof(SwitchParameter);
    }

    private (CompletionReply? Reply, string? Purpose) CompleteArgument(ScriptBlockAst ast, string text, int offset)
    {
        // The innermost command whose arguments the cursor is in, or directly after on the same line.
        var command = ast.FindAll(node => node is CommandAst { CommandElements: [var head, ..] } &&
                head.Extent.EndOffset < offset && (offset <= node.Extent.EndOffset ||
                    text.AsSpan(node.Extent.EndOffset, offset - node.Extent.EndOffset).Trim(" \t").IsEmpty), true)
            .Cast<CommandAst>().MaxBy(static node => node.Extent.StartOffset);
        if (command?.GetCommandName() is not { } typedName)
            return default;

        var info = commandTable.GetValueOrDefault(typedName);
        for (int depth = 0; info is AliasInfo alias && depth < 5; depth++)
            info = commandTable.GetValueOrDefault(alias.Definition);
        if (info is not (CmdletInfo or FunctionInfo))
            return (null, nativeCompleters.Contains(typedName) ? "native argument completion (registered script completer)" : null);
        // A function defined in the buffer replaces the session's command, and only PowerShell's completion reads it.
        if (ast.Find(node => node is FunctionDefinitionAst definition && definition.Name[(definition.Name.LastIndexOf(':') + 1)..] is var defined &&
                (defined.Equals(typedName, StringComparison.OrdinalIgnoreCase) ||
                 defined.Equals(info.Name, StringComparison.OrdinalIgnoreCase)), true) is not null)
            return default;
        if (Parameters(info) is not var (parameters, positionalByOrder))
            return default;

        var elements = command.CommandElements.Skip(1).ToArray();
        var named = new HashSet<Parameter>();
        // Values stay unevaluated until a completer needs them.
        var bound = new Hashtable(StringComparer.OrdinalIgnoreCase);
        foreach (var element in elements.OfType<CommandParameterAst>())
            if (Find(parameters, element.ParameterName) is { } found)
            {
                named.Add(found);
                if (found.IsSwitch && element.Argument is null)
                    bound[found.Name] = SwitchParameter.Present;
            }
            else
                return default;

        Parameter? awaiting = null, target = null;
        Ast? word = null;
        int positional = 0, end = command.CommandElements[0].Extent.EndOffset;
        foreach (var element in elements)
        {
            if (element.Extent.StartOffset >= offset)
                break;
            bool atCursor = offset <= element.Extent.EndOffset;
            end = element.Extent.EndOffset;
            if (element is CommandParameterAst name)
            {
                var parameter = Find(parameters, name.ParameterName)!;
                awaiting = null;
                if (name.Argument is { } argument)
                {
                    if (atCursor)
                        (target, word) = (parameter, argument);
                    else
                        bound[parameter.Name] = argument;
                }
                else if (name.Extent.Text.EndsWith(':') || !parameter.IsSwitch && !atCursor)
                    awaiting = parameter;
                else if (atCursor)
                    return default;
            }
            else if (element is VariableExpressionAst { Splatted: true })
                return default;
            else
            {
                var parameter = awaiting ?? Positional(parameters, named, positionalByOrder, positional++);
                awaiting = null;
                if (atCursor)
                    (target, word) = (parameter, element);
                else if (parameter is not null)
                    bound[parameter.Name] = element;
                else
                    return default;
            }
        }

        int start = offset, stop = offset;
        var prefix = "";
        if (word is StringConstantExpressionAst { StringConstantType: StringConstantType.BareWord } bare)
        {
            (start, stop) = (bare.Extent.StartOffset, bare.Extent.EndOffset);
            prefix = text[start..offset];
        }
        else if (word is not null || end < offset && !text.AsSpan(end, offset - end).Trim(" \t").IsEmpty)
            return default;
        else
            target = awaiting ?? Positional(parameters, named, positionalByOrder, positional);

        if (target is null)
            return default;

        var elementType = target.Type.GetElementType() ?? target.Type;
        var type = Nullable.GetUnderlyingType(elementType) ?? elementType;
        var validateSet = target.Attributes.FirstOrDefault(static attribute => attribute.Type == typeof(ValidateSetAttribute));
        var key = $"{info.Name}:{target.Name}";
        // Running the session's completion now could run the same code twice at once.
        var pending = (new CompletionReply(CompletionProtocol.Version, 0, 0, []), (string?)null);
        if (validateSet is not null || type.IsEnum)
        {
            string[]? values;
            if (validateSet is null)
                values = Enum.GetNames(type);
            else
            {
                (values, var running) = Run(key, () => (validateSet.Create() as ValidateSetAttribute)?.ValidValues.ToArray());
                if (running)
                    return pending;
            }
            return (values is null ? null : Reply(start, stop, values
                .Where(value => value.Length is > 0 and <= 1024 && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(static value => new CompletionChoice(Quote(value), value, ValueKind))), null);
        }

        if (scriptCompleters.Any(completerKey => IsCompleterFor(completerKey, info.Name, typedName, target.Name)))
            return (null, "argument completion (registered script completer)");

        // A completer attribute that could not be built, or that holds a script block, needs the session.
        var completer = target.Attributes.FirstOrDefault(static attribute =>
            attribute.Type is null || attribute.Type.IsAssignableTo(typeof(ArgumentCompleterAttribute)));
        var completions = target.Attributes.FirstOrDefault(static attribute =>
            attribute.Type == typeof(ArgumentCompletionsAttribute));
        if (completer is null && completions is null)
            return default;

        // A value that is not constant is unknown to the completer, which leaves the request to PowerShell.
        try
        {
            foreach (var name in bound.Keys.Cast<string>().ToArray())
                if (bound[name] is Ast value)
                    bound[name] = value.SafeGetValue();
        }
        catch (InvalidOperationException)
        {
            return default;
        }

        var (results, busy) = Run(key, () =>
        {
            if (completer is null)
                return (completions!.Create() as ArgumentCompletionsAttribute)?
                    .CompleteArgument(info.Name, target.Name, prefix, command, bound).ToArray();
            if (completer.Create() is not ArgumentCompleterAttribute source)
                return null;
            var instance = source is IArgumentCompleterFactory factory ? factory.Create() :
                source.Type is { Assembly.IsDynamic: false } completerType
                    ? Activator.CreateInstance(completerType) as IArgumentCompleter : null;
            return instance?.CompleteArgument(info.Name, target.Name, prefix, command, bound)?.ToArray();
        });
        return busy ? pending : (results is null ? null : Reply(start, stop, results
            .Where(static item => item?.CompletionText.Length is > 0 and <= 2048 && item.ListItemText.Length <= 2048)
            .Select(static item => new CompletionChoice(item.CompletionText, item.ListItemText, ValueKind))), null);
    }

    // Completers are arbitrary .NET code that cannot be stopped, so at most one attempt is in flight. Running is true
    // while one is; a null result otherwise means PowerShell has to answer, as it does for code once found to be slow.
    private static (T? Result, bool Running) Run<T>(string key, Func<T?> code) where T : class
    {
        if (outstanding is { IsCompleted: false })
            return (null, true);
        if (slowAttempts.Contains(key))
            return (null, false);
        var task = Task.Run(code);
        try
        {
            if (task.Wait(CompleterTimeout))
                return (task.Result, false);
        }
        catch (AggregateException)
        {
            return (null, false);
        }
        outstanding = task;
        slowAttempts.Add(key);
        return (null, true);
    }

    private static string Quote(string value) =>
        value[0] != '-' && value.All(static c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '\\' or '/' or ':')
            ? value : $"'{value.Replace("'", "''")}'";

    private static bool IsCompleterFor(string key, string name, string typedName, string parameter)
    {
        int colon = key.LastIndexOf(':');
        if (!key.AsSpan(colon + 1).Equals(parameter, StringComparison.OrdinalIgnoreCase))
            return false;
        if (colon < 0)
            return true;
        var command = key[(key.LastIndexOf('\\', colon) + 1)..colon];
        return command.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            command.Equals(typedName, StringComparison.OrdinalIgnoreCase);
    }

    private static Parameter? Find(Parameter[] parameters, string name)
    {
        bool Matches(Parameter parameter, Func<string, bool> test) => test(parameter.Name) || parameter.Aliases.Any(test);
        var matches = parameters.Where(parameter => Matches(parameter,
            candidate => candidate.Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matches.Length == 0)
            matches = parameters.Where(parameter => Matches(parameter,
                candidate => candidate.StartsWith(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        return matches is [var match] ? match : null;
    }

    private static Parameter? Positional(Parameter[] parameters, HashSet<Parameter> named, bool byOrder, int index)
    {
        var candidates = parameters.Where(parameter => !named.Contains(parameter));
        if (byOrder)
            return candidates.Where(static parameter => !parameter.IsSwitch && !parameter.IsCommon).ElementAtOrDefault(index);
        // Parameter sets can give one position to several parameters; only PowerShell can tell which applies.
        var positions = candidates.SelectMany(static parameter => parameter.Positions
                .Select(position => (position, parameter)))
            .GroupBy(static item => item.position, static item => item.parameter)
            .OrderBy(static group => group.Key).ElementAtOrDefault(index)?.Distinct().ToArray();
        return positions is [var only] ? only : null;
    }

    private static (Parameter[] Parameters, bool PositionalByOrder)? Parameters(CommandInfo info)
    {
        var parameters = new List<Parameter>();
        bool advanced, byOrder = false;
        if (info is CmdletInfo cmdlet)
        {
            advanced = true;
            parameters.AddRange(Reflected(cmdlet.ImplementingType));
        }
        else
        {
            var ast = ((FunctionInfo)info).ScriptBlock.Ast;
            var function = ast as FunctionDefinitionAst;
            var block = function?.Body.ParamBlock ?? (ast as ScriptBlockAst)?.ParamBlock;
            foreach (var parameter in function?.Parameters ?? block?.Parameters ?? Enumerable.Empty<ParameterAst>())
            {
                var attributes = parameter.Attributes.OfType<AttributeAst>().Select(static attribute =>
                {
                    var type = AttributeType(attribute);
                    return new Declared(type, () => type is null ? null : Build(attribute, type));
                }).ToArray();
                // Only PowerShell's own sealed attributes are constructed to read the metadata.
                var metadata = attributes.Where(static a => a.Type == typeof(ParameterAttribute) || a.Type == typeof(AliasAttribute))
                    .Select(static a => a.Create()).ToArray();
                parameters.Add(new(parameter.Name.VariablePath.UserPath, parameter.StaticType,
                    metadata.OfType<AliasAttribute>().SelectMany(static a => a.AliasNames).ToArray(),
                    Positions(metadata), attributes));
            }
            var binding = block?.Attributes.Where(static a => AttributeType(a) == typeof(CmdletBindingAttribute))
                .Select(static a => Build(a, typeof(CmdletBindingAttribute))).OfType<CmdletBindingAttribute>().FirstOrDefault();
            advanced = binding is not null || parameters.Any(static p => p.Attributes.Any(static a => a.Type == typeof(ParameterAttribute)));
            byOrder = binding is not { PositionalBinding: false } && parameters.All(static p => p.Positions.Length == 0);
        }
        if (advanced)
            parameters.AddRange(Reflected(typeof(CommonParameters)));
        return (parameters.ToArray(), byOrder);
    }

    private static IEnumerable<Parameter> Reflected(Type type)
    {
        foreach (var member in type.GetMembers(BindingFlags.Instance | BindingFlags.Public))
        {
            var memberType = member switch { PropertyInfo p => p.PropertyType, FieldInfo f => f.FieldType, _ => null };
            if (memberType is null)
                continue;
            // Attribute types are read without constructing them; only the ones named below are instantiated.
            var attributes = CustomAttributeData.GetCustomAttributes(member).Select(data => new Declared(data.AttributeType,
                () => member.GetCustomAttributes(data.AttributeType, true).FirstOrDefault() as Attribute)).ToArray();
            var metadata = member.GetCustomAttributes(typeof(ParameterAttribute), true)
                .Concat(member.GetCustomAttributes(typeof(AliasAttribute), true)).Cast<Attribute>().ToArray();
            var aliases = metadata.OfType<AliasAttribute>().SelectMany(static a => a.AliasNames).ToArray();
            // Common parameters carry no [Parameter] attribute and are never positional.
            if (metadata.OfType<ParameterAttribute>().Any() || type == typeof(CommonParameters))
                yield return new(member.Name, memberType, aliases, Positions(metadata), attributes,
                    type == typeof(CommonParameters));
        }
    }

    private static int[] Positions(IEnumerable<Attribute?> attributes) => attributes.OfType<ParameterAttribute>()
        .Select(static a => a.Position).Where(static position => position >= 0).Distinct().ToArray();

    private static Type? AttributeType(AttributeAst ast) =>
        ast.TypeName.GetReflectionAttributeType() is { Assembly.IsDynamic: false } type ? type : null;

    // Builds an attribute from constant and type arguments only, so no script code runs.
    private static Attribute? Build(AttributeAst ast, Type type)
    {
        try
        {
            object Value(ExpressionAst expression) => expression switch
            {
                TypeExpressionAst { TypeName: var name } => name.GetReflectionType() is { Assembly.IsDynamic: false } found
                    ? found : throw new InvalidOperationException("The type needs the session."),
                _ => expression.SafeGetValue(),
            };
            var arguments = ast.PositionalArguments.Select(Value).ToArray();
            var constructor = type.GetConstructors().Select(c => (Constructor: c, Parameters: c.GetParameters()))
                .Select(c => (c.Constructor, Arguments: Arguments(c.Parameters, arguments)))
                .FirstOrDefault(static c => c.Arguments is not null);
            if (constructor.Constructor?.Invoke(constructor.Arguments) is not Attribute instance)
                return null;
            foreach (var argument in ast.NamedArguments)
                if (type.GetProperty(argument.ArgumentName,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase) is { CanWrite: true } property)
                    property.SetValue(instance, argument.ExpressionOmitted ? true :
                        LanguagePrimitives.ConvertTo(Value(argument.Argument), property.PropertyType));
            return instance;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidCastException or
            TargetInvocationException or MethodAccessException)
        {
            return null;
        }
    }

    private static object?[]? Arguments(ParameterInfo[] parameters, object[] values)
    {
        if (parameters is [{ ParameterType: var type }] && type == typeof(string[]) && values.All(static v => v is string))
            return [values.Cast<string>().ToArray()];
        return parameters.Length == values.Length && parameters.Zip(values).All(static pair => pair.First.ParameterType.IsInstanceOfType(pair.Second))
            ? values : null;
    }
}
