using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using PowerShellLsp.Debugging;
using PowerShellLsp.Worker;
using Specter.Configuration;
using Specter.Configuration.Psd;
using Specter.Tools;
using System.Management.Automation.Language;

namespace Pow.Module;

internal sealed class SpecterSettings
{
    private readonly JObject settings;
    private readonly Dictionary<string, JObject> rules;
    private readonly Dictionary<string, string> editor;
    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        Converters = { new StringEnumConverter() },
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
    });

    internal SpecterSettings(SpecterOptions? options)
    {
        settings = new();
        if (options?.Text is { } text)
        {
            if (options.Psd)
            {
                if (StaticPowerShellParser.TryParse(text, out var ast, out _, out var errors) is not null ||
                    ast is null || errors.Length != 0 ||
                    AstTools.GetExpressionAstFromScriptAst(ast) is not HashtableAst table)
                    throw new InvalidDataException("Specter configuration must be a static PowerShell hashtable.");
                settings = JObject.FromObject(new PsdDataParser().ConvertAstValue(table));
            }
            else
                settings = JObject.Parse(text);
        }
        rules = new(StringComparer.OrdinalIgnoreCase);
        if (settings.GetValue("Rules", StringComparison.OrdinalIgnoreCase) is { } configuredRules)
        {
            if (configuredRules is not JObject ruleObject)
                throw new InvalidDataException("Specter Rules must be an object.");
            foreach (var property in ruleObject.Properties())
                rules.Add(property.Name, property.Value as JObject ??
                    throw new InvalidDataException($"Specter rule '{property.Name}' must be an object."));
        }
        editor = options?.EditorConfig ?? new(StringComparer.OrdinalIgnoreCase);
    }

    internal bool BuiltinsDisabled => string.Equals(
        settings.GetValue("BuiltinRulePreference", StringComparison.OrdinalIgnoreCase)?.Value<string>(), "none",
        StringComparison.OrdinalIgnoreCase);
    internal string[] RulePaths => settings.GetValue("RulePaths", StringComparison.OrdinalIgnoreCase)?.ToObject<string[]>() ?? [];
    internal PlatformContext Platforms => new(
        Specter.Configuration.Json.JsonScriptAnalyzerConfiguration.FromString(settings.ToString()).TargetPlatforms);

    internal IRuleConfiguration Configure(string name, IRuleConfiguration? defaults, bool formatting, int tabSize = 4, bool insertSpaces = true)
    {
        rules.TryGetValue(name, out var configured);
        Type type = defaults?.GetType() ?? typeof(CommonConfiguration);
        var value = defaults is null ? new JObject { ["Enable"] = true } : JObject.FromObject(defaults, Serializer);
        if (formatting && defaults is Specter.Formatting.IEditorConfiguration)
            value["Common"] = new JObject { ["Enable"] = true };

        if (name == "PS/UseConsistentIndentation")
        {
            if (formatting)
            {
                value["IndentationSize"] = tabSize;
                value["UseTabs"] = !insertSpaces;
            }
            string? style = Property("powershell_indent_style", "indent_style");
            string? size = Property("powershell_indent_size", "indent_size");
            string? width = Property("powershell_tab_width", "tab_width");
            if (style is "tab" or "space")
                value["UseTabs"] = style == "tab";
            if (size == "tab")
                size = width;
            if (size is not null && size != "unset")
                value["IndentationSize"] = PositiveInteger(size, "indent_size");
            if (style is "tab" or "space" || size is not null && size != "unset")
                value["Common"] = new JObject { ["Enable"] = true };
        }
        if (name == "PS/AvoidTrailingWhitespace" && Property("powershell_trim_trailing_whitespace", "trim_trailing_whitespace") is { } trim && trim != "unset")
        {
            if (!bool.TryParse(trim, out bool enabled))
                throw new InvalidDataException("EditorConfig trim_trailing_whitespace must be true or false.");
            if (type == typeof(CommonConfiguration))
                value["Enable"] = enabled;
            else
                value["Common"] = new JObject { ["Enable"] = enabled };
        }

        if (configured is not null)
        {
            value.Merge(configured, new JsonMergeSettings
            {
                PropertyNameComparison = StringComparison.OrdinalIgnoreCase,
                MergeArrayHandling = MergeArrayHandling.Replace,
            });
            if (type == typeof(CommonConfiguration) &&
                configured.GetValue("Common", StringComparison.OrdinalIgnoreCase) is JObject commonConfiguration &&
                commonConfiguration.GetValue("Enable", StringComparison.OrdinalIgnoreCase) is { } commonEnable)
                value["Enable"] = commonEnable;
            if (configured.GetValue("Enable", StringComparison.OrdinalIgnoreCase) is { } enabled)
            {
                if (type == typeof(CommonConfiguration))
                    value["Enable"] = enabled;
                else
                {
                    var common = value.GetValue("Common", StringComparison.OrdinalIgnoreCase) as JObject ?? new();
                    common["Enable"] = enabled;
                    value["Common"] = common;
                }
            }
        }
        if (name == "PS/UseConsistentIndentation" &&
            value.GetValue("IndentationSize", StringComparison.OrdinalIgnoreCase)?.Value<int>() is not (> 0 and <= 256))
            throw new InvalidDataException("Specter IndentationSize must be between 1 and 256.");
        return value.ToObject(type, Serializer) as IRuleConfiguration ??
            throw new InvalidDataException($"Invalid Specter rule configuration for '{name}'.");
    }

    private string? Property(string specific, string general) =>
        editor.TryGetValue(specific, out var value) ? value : editor.GetValueOrDefault(general);

    private static int PositiveInteger(string value, string property) =>
        int.TryParse(value, out int result) && result is > 0 and <= 256 ? result :
            throw new InvalidDataException($"EditorConfig {property} must be between 1 and 256.");

    internal Dictionary<string, IRuleConfiguration?> ConfigureRules(IReadOnlyDictionary<string, IRuleConfiguration?> defaults)
    {
        var result = new Dictionary<string, IRuleConfiguration?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, configuration) in defaults)
        {
            if (BuiltinsDisabled)
                result[name] = new CommonConfiguration(false);
            else if (configuration is not null)
                result[name] = Configure(name, configuration, false);
            else if (rules.ContainsKey(name))
                result[name] = Deferred(name);
            else if (name == "PS/AvoidTrailingWhitespace")
                result[name] = Configure(name, null, false);
            else
                result[name] = null;
        }
        foreach (var name in rules.Keys)
            if (!result.ContainsKey(name))
                result[name] = Deferred(name);
        return result;
    }

    // For rules whose configuration type is known only when Specter constructs them.
    private Specter.Configuration.Json.JsonRuleConfiguration Deferred(string name)
    {
        var common = Configure(name, null, false).Common;
        var value = (JObject)rules[name].DeepClone();
        // The converted type reads Enable from Common, and some rules default it to false.
        value["Common"] = new JObject { ["Enable"] = common.Enable };
        return new(common, value);
    }

    // Filtered here because Specter drops ExcludePaths for rules without a CommonConfiguration.
    internal bool IsExcluded(string rule, string? path)
    {
        if (!rules.TryGetValue(rule, out var configured))
            return false;
        var excluded = configured.GetValue("ExcludePaths", StringComparison.OrdinalIgnoreCase) ??
            (configured.GetValue("Common", StringComparison.OrdinalIgnoreCase) as JObject)?
                .GetValue("ExcludePaths", StringComparison.OrdinalIgnoreCase);
        return excluded is JArray &&
            new CommonConfiguration { ExcludePaths = excluded.ToObject<string[]>() }.IsPathExcluded(path);
    }
}
