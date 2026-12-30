using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

// Command help from parameter metadata and comment-based or locally installed help. Like argument completion, it
// constructs only PowerShell's own attributes, so it is safe outside the pipeline thread, and it never runs the
// command, Get-Help, or Update-Help.
internal sealed partial class SessionCompletionCache
{
    private const string AllParameterSets = "__AllParameterSets";
    private const string CommandNamespace = "http://schemas.microsoft.com/maml/dev/command/2004/10";
    private const string MamlNamespace = "http://schemas.microsoft.com/maml/2004/10";
    private const long MaximumHelpFileLength = 32 * 1024 * 1024;
    private static readonly TimeSpan HelpFileBudget = TimeSpan.FromMilliseconds(500);
    private static readonly ConcurrentDictionary<string, string?> installedSynopses = new(StringComparer.OrdinalIgnoreCase);
    private static readonly MethodInfo? typeNameMethod = typeof(Microsoft.PowerShell.ToStringCodeMethods).GetMethod("Type",
        BindingFlags.Static | BindingFlags.NonPublic, [typeof(Type), typeof(bool), typeof(string)]);

    private sealed record HelpParameter(string Name, string Type, string[] Aliases, ParameterAttribute[] Sets, int? ImplicitPosition)
    {
        public bool IsSwitch => Type == "switch";
    }

    private sealed record HelpMetadata(List<HelpParameter> Parameters, CmdletCommonMetadataAttribute? Binding, bool Advanced,
        CommentHelpInfo? Comment, string? HelpFile);

    // The command whose name is at the offset for a hover, or the innermost one whose call contains it otherwise.
    private static CommandAst? FindCommand(ScriptBlockAst ast, CompletionRequest request)
    {
        int offset = request.Offset;
        static IScriptExtent? Head(Ast node) => node is CommandAst { CommandElements: [StringConstantExpressionAst
            { StringConstantType: StringConstantType.BareWord } head, ..] } ? head.Extent : null;
        if (request.Kind == CompletionRequestKind.Hover)
            return ast.Find(node => Head(node) is { } head && head.StartOffset <= offset && offset < head.EndOffset, true) as CommandAst;
        return ast.FindAll(node => Head(node) is not null && node.Extent.StartOffset <= offset && (offset <= node.Extent.EndOffset ||
                request.Text.AsSpan(node.Extent.EndOffset, offset - node.Extent.EndOffset).Trim(" \t").IsEmpty), true)
            .Cast<CommandAst>().MaxBy(static node => node.Extent.StartOffset);
    }

    private CommandInfo? Lookup(string name)
    {
        var info = commandTable.GetValueOrDefault(name);
        for (int depth = 0; info is AliasInfo alias && depth < 5; depth++)
            info = commandTable.GetValueOrDefault(alias.Definition);
        return info;
    }

    private static CommandHelp? Help(CommandInfo info, CommandAst call, int offset, string? description)
    {
        try
        {
            return BuildHelp(info, call, offset, description);
        }
        // Parameter metadata loads third-party types, which must not stop the listener.
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Reading PowerShell command help failed ({ex.GetType().Name}).");
            return null;
        }
    }

    private static CommandHelp? BuildHelp(CommandInfo info, CommandAst call, int offset, string? description)
    {
        if (Metadata(info) is not { } metadata)
            return null;

        var parameters = metadata.Parameters;
        if (metadata.Binding is { SupportsShouldProcess: true })
            parameters = [.. parameters, new("WhatIf", "switch", ["wi"], [new()], null), new("Confirm", "switch", ["cf"], [new()], null)];
        var names = parameters.SelectMany(static parameter => parameter.Sets)
            .Select(static set => set.ParameterSetName)
            .Where(static name => !string.IsNullOrEmpty(name) && name != AllParameterSets)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(CompletionProtocol.MaximumParameterSets).ToList();
        if (names.Count == 0)
            names.Add(AllParameterSets);
        var defaultSet = metadata.Binding?.DefaultParameterSetName;
        var sets = names.Select(set => new CommandParameterSet(set,
            names.Count == 1 || string.Equals(set, defaultSet, StringComparison.OrdinalIgnoreCase),
            parameters.Select(parameter => (Parameter: parameter, Attribute:
                    parameter.Sets.FirstOrDefault(attribute => string.Equals(attribute.ParameterSetName, set, StringComparison.OrdinalIgnoreCase)) ??
                    parameter.Sets.FirstOrDefault(static attribute => attribute.ParameterSetName is null or AllParameterSets)))
                .Where(static item => item.Attribute is not null)
                .Select(static item => new CommandParameterHelp(item.Parameter.Name, item.Parameter.Type, item.Attribute!.Mandatory,
                    item.Attribute.Position >= 0 ? item.Attribute.Position : item.Parameter.ImplicitPosition,
                    item.Attribute.ValueFromPipeline))
                // PowerShell's syntax lists positional parameters by position, then the rest as declared.
                .Select(static (parameter, index) => (parameter, index))
                .OrderBy(static item => item.parameter.Position is null)
                .ThenBy(static item => item.parameter.Position ?? item.index)
                .Select(static item => item.parameter)
                .Take(CompletionProtocol.MaximumParameters).ToArray())).ToArray();

        HelpParameter? Find(string typed)
        {
            bool Matches(HelpParameter parameter, Func<string, bool> test) => test(parameter.Name) || parameter.Aliases.Any(test);
            var matches = parameters.Where(parameter => Matches(parameter,
                candidate => candidate.Equals(typed, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (matches.Length == 0 && typed.Length > 0)
                matches = parameters.Where(parameter => Matches(parameter,
                    candidate => candidate.StartsWith(typed, StringComparison.OrdinalIgnoreCase))).ToArray();
            return matches is [var match] ? match : null;
        }

        var elements = call.CommandElements.Skip(1).ToArray();
        var bound = elements.OfType<CommandParameterAst>().Select(element => Find(element.ParameterName)?.Name)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(CompletionProtocol.MaximumParameters).ToArray();
        var at = Array.FindIndex(elements, element => element.Extent.StartOffset <= offset && offset <= element.Extent.EndOffset);
        CommandParameterAst? active = null;
        if (at >= 0 && elements[at] is CommandParameterAst named)
            active = named;
        else
        {
            // The value being typed, or about to be typed after whitespace, of a parameter that is waiting for one.
            int previous = at >= 0 ? at - 1 : Array.FindLastIndex(elements, element => element.Extent.EndOffset < offset);
            if (previous >= 0 && elements[previous] is CommandParameterAst { Argument: null } waiting &&
                Find(waiting.ParameterName) is { IsSwitch: false })
                active = waiting;
        }

        var comment = metadata.Comment;
        var synopsis = comment?.Synopsis?.Trim() is { Length: > 0 } written ? written
            : InstalledSynopsis(info, comment?.MamlHelpFile ?? metadata.HelpFile) ?? description;
        var helpUri = metadata.Binding?.HelpUri is { Length: > 0 } declared ? declared
            : comment?.Links?.FirstOrDefault(static link => Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https")?.Trim();
        return new(info.Name, info.CommandType.ToString(), string.IsNullOrEmpty(info.ModuleName) ? null : info.ModuleName,
            helpUri is { Length: <= 2048 } ? helpUri : null,
            synopsis?[..Math.Min(synopsis.Length, CompletionProtocol.MaximumSynopsisLength)],
            sets, metadata.Advanced, bound, active is null ? null : Find(active.ParameterName)?.Name);
    }

    private static HelpMetadata? Metadata(CommandInfo info)
    {
        var parameters = new List<HelpParameter>();
        if (info is CmdletInfo cmdlet)
        {
            foreach (var member in cmdlet.ImplementingType.GetMembers(BindingFlags.Instance | BindingFlags.Public))
            {
                var memberType = member switch { PropertyInfo p => p.PropertyType, FieldInfo f => f.FieldType, _ => null };
                // Only PowerShell's own sealed attributes are constructed.
                if (memberType is null || member.GetCustomAttributes(typeof(ParameterAttribute), true) is not { Length: > 0 } sets)
                    continue;
                parameters.Add(new(member.Name, TypeName(memberType),
                    member.GetCustomAttributes(typeof(AliasAttribute), true).Cast<AliasAttribute>().SelectMany(static a => a.AliasNames).ToArray(),
                    sets.Cast<ParameterAttribute>().ToArray(), null));
            }
            return new(parameters, cmdlet.ImplementingType.GetCustomAttribute<CmdletAttribute>(true), true, null, cmdlet.HelpFile);
        }
        if (info is not FunctionInfo function)
            return null;

        var ast = function.ScriptBlock.Ast;
        var definition = ast as FunctionDefinitionAst;
        var block = definition?.Body.ParamBlock ?? (ast as ScriptBlockAst)?.ParamBlock;
        bool advanced = false;
        foreach (var parameter in definition?.Parameters ?? block?.Parameters ?? Enumerable.Empty<ParameterAst>())
        {
            var attributes = parameter.Attributes.OfType<AttributeAst>().Select(static attribute => (Ast: attribute, Type: AttributeType(attribute))).ToArray();
            var declared = attributes.Where(static a => a.Type == typeof(ParameterAttribute)).ToArray();
            advanced |= declared.Length > 0;
            // An attribute with arguments that need the session still makes a parameter of every set.
            ParameterAttribute[] sets = [.. declared.Select(static a => Build(a.Ast, typeof(ParameterAttribute)) as ParameterAttribute ?? new())];
            parameters.Add(new(parameter.Name.VariablePath.UserPath, TypeName(parameter.StaticType),
                attributes.Where(static a => a.Type == typeof(AliasAttribute)).Select(static a => Build(a.Ast, typeof(AliasAttribute)))
                    .OfType<AliasAttribute>().SelectMany(static a => a.AliasNames).ToArray(),
                sets.Length > 0 ? sets : [new()], null));
        }
        var binding = block?.Attributes.Where(static a => AttributeType(a) == typeof(CmdletBindingAttribute))
            .Select(static a => Build(a, typeof(CmdletBindingAttribute))).OfType<CmdletBindingAttribute>().FirstOrDefault();
        if (binding is not { PositionalBinding: false } &&
            parameters.All(static parameter => parameter.Sets.All(static set => set.Position < 0)))
        {
            int position = 0;
            for (int i = 0; i < parameters.Count; i++)
                if (!parameters[i].IsSwitch)
                    parameters[i] = parameters[i] with { ImplicitPosition = position++ };
        }
        var comment = definition?.GetHelpContent() ?? (ast as ScriptBlockAst)?.GetHelpContent();
        return new(parameters, binding, advanced || binding is not null, comment, function.HelpFile);
    }

    private static string TypeName(Type type)
    {
        if (type == typeof(SwitchParameter))
            return "switch";
        try
        {
            if (typeNameMethod?.Invoke(null, [type, true, null]) is string { Length: > 0 and <= 256 } name)
                return name;
        }
        catch (TargetInvocationException) { }
        return type.Name.Length <= 256 ? type.Name : "Object";
    }

    private static string? InstalledSynopsis(CommandInfo info, string? file)
    {
        if (string.IsNullOrWhiteSpace(file))
            return null;
        var key = string.Join('|', info.ModuleName, file, info.Name, CultureInfo.CurrentUICulture.Name);
        if (installedSynopses.TryGetValue(key, out var known))
            return known;

        var elapsed = Stopwatch.StartNew();
        string? synopsis = null;
        foreach (var path in HelpFiles(info, file))
        {
            if (elapsed.Elapsed > HelpFileBudget || (synopsis = ReadSynopsis(path, info.Name, elapsed)) is not null)
                break;
        }
        if (installedSynopses.Count > 1024)
            installedSynopses.Clear();
        // A slow or missing file is not read again; help installed later shows in a new session.
        installedSynopses[key] = synopsis;
        return synopsis;
    }

    // The places Get-Help looks for a module's MAML help, for the UI culture and its parents, then en-US.
    private static IEnumerable<string> HelpFiles(CommandInfo info, string file)
    {
        if (Path.IsPathRooted(file))
        {
            yield return file;
            yield break;
        }
        file = Path.GetFileName(file);
        var cultures = new List<string>();
        for (var culture = CultureInfo.CurrentUICulture; culture.Name.Length > 0 && cultures.Count < 4; culture = culture.Parent)
            cultures.Add(culture.Name);
        if (!cultures.Contains("en-US", StringComparer.OrdinalIgnoreCase))
            cultures.Add("en-US");

        var roots = new List<string>();
        var moduleBase = info.Module?.ModuleBase;
        if (!string.IsNullOrEmpty(moduleBase))
            roots.Add(moduleBase);
        else if (Path.GetDirectoryName(typeof(PSObject).Assembly.Location) is { Length: > 0 } home)
            roots.Add(home);
        var user = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PowerShell", "Help")
            : Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } data ? data
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"), "powershell", "Help");
        if (!string.IsNullOrEmpty(info.ModuleName))
        {
            if (!string.IsNullOrEmpty(moduleBase))
                roots.Add(Path.Combine(user, info.ModuleName, Path.GetFileName(moduleBase.TrimEnd('/', '\\'))));
            roots.Add(Path.Combine(user, info.ModuleName));
        }
        roots.Add(user);
        foreach (var root in roots.Distinct())
        {
            foreach (var culture in cultures)
                yield return Path.Combine(root, culture, file);
            yield return Path.Combine(root, file);
        }
    }

    private static string? ReadSynopsis(string path, string name, Stopwatch elapsed)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaximumHelpFileLength)
                return null;
            using var reader = XmlReader.Create(file.FullName, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                IgnoreComments = true,
            });
            while (elapsed.Elapsed <= HelpFileBudget && reader.ReadToFollowing("details", CommandNamespace))
            {
                if (XNode.ReadFrom(reader) is not XElement details ||
                    !string.Equals(details.Element(XName.Get("name", CommandNamespace))?.Value.Trim(), name, StringComparison.OrdinalIgnoreCase))
                    continue;
                var text = string.Join("\n\n", details.Element(XName.Get("description", MamlNamespace))?
                    .Elements(XName.Get("para", MamlNamespace)).Select(static para => para.Value.Trim())
                    .Where(static para => para.Length > 0) ?? []);
                return text.Length > 0 ? text : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) { }
        return null;
    }
}
