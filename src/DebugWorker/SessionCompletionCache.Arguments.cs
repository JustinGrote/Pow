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

    private sealed record Parameter(string Name, Type Type, string[] Aliases, int[] Positions,
        (Type? Type, Attribute? Instance)[] Attributes, bool IsCommon = false)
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
        if (Parameters(info) is not var (parameters, positionalByOrder))
            return default;

        var elements = command.CommandElements.Skip(1).ToArray();
        var named = new HashSet<Parameter>();
        foreach (var element in elements.OfType<CommandParameterAst>())
            if (Find(parameters, element.ParameterName) is { } found)
                named.Add(found);
            else
                return default;

        var bound = new Hashtable(StringComparer.OrdinalIgnoreCase);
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
                        bound[parameter.Name] = Constant(argument);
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
                    bound[parameter.Name] = Constant(element);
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
        if (validateSet.Type is not null || type.IsEnum)
        {
            var values = validateSet.Type is null ? Enum.GetNames(type) :
                validateSet.Instance is ValidateSetAttribute set ? Run(() => set.ValidValues.ToArray()) : null;
            return (values is null ? null : Reply(start, stop, values
                .Where(value => value.Length is > 0 and <= 1024 && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(static value => new CompletionChoice(Quote(value), value, ValueKind))), null);
        }

        if (scriptCompleters.Any(key => IsCompleterFor(key, info.Name, typedName, target.Name)))
            return (null, "argument completion (registered script completer)");

        // A completer attribute that could not be built, or that holds a script block, needs the session.
        var completer = target.Attributes.FirstOrDefault(static attribute =>
            attribute.Type is null || attribute.Type.IsAssignableTo(typeof(ArgumentCompleterAttribute)));
        var completions = target.Attributes.Select(static attribute => attribute.Instance)
            .OfType<ArgumentCompletionsAttribute>().FirstOrDefault();
        Func<IEnumerable<CompletionResult>?>? complete = null;
        if (completer.Instance is ArgumentCompleterAttribute source)
            complete = () => (source is IArgumentCompleterFactory factory ? factory.Create() :
                    source.Type is { Assembly.IsDynamic: false } completerType
                        ? Activator.CreateInstance(completerType) as IArgumentCompleter : null)
                ?.CompleteArgument(info.Name, target.Name, prefix, command, bound)?.ToArray();
        else if (completer == default && completions is not null)
            complete = () => completions.CompleteArgument(info.Name, target.Name, prefix, command, bound).ToArray();

        var results = complete is null ? null : Run(complete);
        return (results is null ? null : Reply(start, stop, results
            .Where(static item => item?.CompletionText.Length is > 0 and <= 2048 && item.ListItemText.Length <= 2048)
            .Select(static item => new CompletionChoice(item.CompletionText, item.ListItemText, ValueKind))), null);
    }

    // Completers are arbitrary .NET code: one that is slow or expects a runspace must not break the listener.
    private static T? Run<T>(Func<T?> code) where T : class
    {
        try
        {
            var task = Task.Run(code);
            return task.Wait(CompleterTimeout) ? task.Result : null;
        }
        catch (AggregateException)
        {
            return null;
        }
    }

    private static object? Constant(Ast ast)
    {
        try
        {
            return ast.SafeGetValue();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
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
                var attributes = parameter.Attributes.OfType<AttributeAst>().Select(Build).ToArray();
                parameters.Add(new(parameter.Name.VariablePath.UserPath, parameter.StaticType,
                    attributes.Select(static a => a.Instance).OfType<AliasAttribute>().SelectMany(static a => a.AliasNames).ToArray(),
                    Positions(attributes.Select(static a => a.Instance)), attributes));
            }
            var binding = block?.Attributes.Select(Build).Select(static a => a.Instance).OfType<CmdletBindingAttribute>().FirstOrDefault();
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
            var attributes = member.GetCustomAttributes(true).Cast<Attribute>().ToArray();
            var aliases = attributes.OfType<AliasAttribute>().SelectMany(static a => a.AliasNames).ToArray();
            // Common parameters carry no [Parameter] attribute and are never positional.
            if (attributes.OfType<ParameterAttribute>().Any() || type == typeof(CommonParameters))
                yield return new(member.Name, memberType, aliases, Positions(attributes),
                    attributes.Select(static a => ((Type?)a.GetType(), (Attribute?)a)).ToArray(),
                    type == typeof(CommonParameters));
        }
    }

    private static int[] Positions(IEnumerable<Attribute?> attributes) => attributes.OfType<ParameterAttribute>()
        .Select(static a => a.Position).Where(static position => position >= 0).Distinct().ToArray();

    // Builds an attribute from constant and type arguments only, so no script code runs.
    private static (Type? Type, Attribute? Instance) Build(AttributeAst ast)
    {
        var type = ast.TypeName.GetReflectionAttributeType();
        if (type is null || type.Assembly.IsDynamic)
            return (null, null);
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
                return (type, null);
            foreach (var argument in ast.NamedArguments)
                if (type.GetProperty(argument.ArgumentName,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase) is { CanWrite: true } property)
                    property.SetValue(instance, argument.ExpressionOmitted ? true :
                        LanguagePrimitives.ConvertTo(Value(argument.Argument), property.PropertyType));
            return (type, instance);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidCastException or
            TargetInvocationException or MethodAccessException)
        {
            return (type, null);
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
