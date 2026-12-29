using PowerShellLsp.Debugging;
using PowerShellLsp.Worker;
using Specter;
using Specter.Builder;
using Specter.Configuration;
using Specter.Execution;
using Specter.Formatting;
using Specter.Logging;
using Specter.Rules;
using Specter.Rules.Builtin;
using System.Management.Automation.Language;
using System.Reflection;
using System.Text;

namespace Pow.Module;

/// <summary>Runs Specter rules over a static parse, in the static worker and the rule worker.</summary>
public static class RuleAnalysis
{
    // These rules read files from disk: the saved script instead of the open buffer, or other paths
    // a manifest or DSC resource layout names. Rules absent from the configuration run enabled.
    private static readonly string[] DiskReadingRules =
    [
        "PS/UseBOMForUnicodeEncodedFile", "PS/UseUTF8EncodingForHelpFile", "PS/UseToExportFieldsInManifest",
        "PSDSC/DscTestsPresent", "PSDSC/DscExamplesPresent", "PSDSC/UseIdenticalMandatoryParametersForDSC",
    ];

    private static readonly Lazy<ScriptAnalyzer> Builtin = new(CreateStaticAnalyzer);

    /// <summary>Built-in rules that need no runspace and read only the given text, for the static worker.</summary>
    public static ScriptAnalyzer CreateStaticAnalyzer() =>
        CreateBuilder(RunspaceRuleSelection.RunspaceFree)
            .AddBuiltinRules(HostRuleConfiguration())
            .Build();

    private static Dictionary<string, IRuleConfiguration?> HostRuleConfiguration()
    {
        var configuration = new Dictionary<string, IRuleConfiguration?>(Default.RuleConfiguration, StringComparer.OrdinalIgnoreCase);
        foreach (var rule in DiskReadingRules)
            configuration[rule] = new CommonConfiguration(enable: false);
        return configuration;
    }

    /// <summary>
    /// Rules loaded from paths, for the rule worker. Every rule from a path runs here, runspace-free or not,
    /// so the static worker never loads user code. No built-in rule needs a runspace.
    /// </summary>
    public static ScriptAnalyzer CreateWorkerAnalyzer(IEnumerable<string> rulePaths)
    {
        var builder = CreateBuilder(RunspaceRuleSelection.All);
        foreach (var path in rulePaths)
            builder.AddRulesFromPath(path);
        return builder.Build();
    }

    private static ScriptAnalyzerBuilder CreateBuilder(RunspaceRuleSelection selection) =>
        new ScriptAnalyzerBuilder()
            .WithLogger(StandardErrorLogger.Instance)
            // Rule paths come only from an explicit setting in a trusted workspace. Specter's ownership
            // check rejects ordinary files on systems with a group-writable umask.
            .WithExternalRulePolicy(ExternalRulePolicy.Unrestricted)
            .WithRuleComponentProvider(static components => components.UseBuiltinDatabase())
            .WithRuleExecutorFactory(new SequentialRuleExecutorFactory())
            .WithRunspaceRuleSelection(selection);

    private static (ScriptAnalyzer Analyzer, string[] SkippedRules) CreateFormattingAnalyzer(FormatOptions options)
    {
        var configuration = new Dictionary<string, IRuleConfiguration?>(
            Specter.Rules.Builtin.Default.RuleConfiguration, StringComparer.OrdinalIgnoreCase);
        var skippedRules = new List<string>();
        foreach (Type ruleType in BuiltinRules.DefaultRules)
        {
            if (!RuleInfo.TryGetFromRuleType(ruleType, out var ruleInfo) || ruleInfo is null)
                continue;

            if (!typeof(IFormattingRule).IsAssignableFrom(ruleType))
            {
                configuration[ruleInfo.FullName] = new CommonConfiguration(enable: false);
                continue;
            }

            if (ruleInfo.RequiresRunspace)
            {
                skippedRules.Add(ruleInfo.FullName);
                configuration[ruleInfo.FullName] = new CommonConfiguration(enable: false);
                continue;
            }

            if (options.OnType && ruleInfo.Name != "UseConsistentIndentation")
            {
                configuration[ruleInfo.FullName] = new CommonConfiguration(enable: false);
                continue;
            }

            if (configuration.TryGetValue(ruleInfo.FullName, out var defaultConfiguration) &&
                defaultConfiguration is IEditorConfiguration editorConfiguration)
            {
                editorConfiguration = (IEditorConfiguration)Activator.CreateInstance(defaultConfiguration.GetType())!;
                editorConfiguration.Common.Enable = true;
                if (ruleInfo.Name == "UseConsistentIndentation")
                {
                    SetEditorProperty(editorConfiguration, "IndentationSize", options.TabSize);
                    SetEditorProperty(editorConfiguration, "UseTabs", !options.InsertSpaces);
                }
                configuration[ruleInfo.FullName] = editorConfiguration;
            }
            else
            {
                configuration[ruleInfo.FullName] = new CommonConfiguration(enable: true);
            }
        }

        return (CreateBuilder(RunspaceRuleSelection.RunspaceFree).AddBuiltinRules(configuration).Build(),
            skippedRules.ToArray());
    }

    private static void SetEditorProperty(IEditorConfiguration configuration, string name, object value)
    {
        var property = configuration.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        if (property is null || !property.CanWrite || property.PropertyType != value.GetType())
            throw new InvalidOperationException($"Specter formatting configuration '{name}' is unavailable.");
        property.SetValue(configuration, value);
    }

    private static FormatEdit? CreateFormatEdit(string text, Correction correction, FormatOptions options)
    {
        var extent = correction.Extent;
        int start = extent.StartOffset;
        int end = extent.EndOffset;
        if (start < 0 || end < start || end > text.Length)
            throw new InvalidDataException("Specter returned an invalid formatting correction.");

        if (options.Ranges is { } ranges &&
            !ranges.Any(range => extent.StartLineNumber - 1 >= range.First && extent.EndLineNumber - 1 <= range.Last))
            return null;

        string oldText = text[start..end];
        string newText = correction.CorrectionText;
        if (options.OnType)
        {
            int oldIndent = 0;
            while (oldIndent < oldText.Length && oldText[oldIndent] is ' ' or '\t')
                oldIndent++;
            int newIndent = 0;
            while (newIndent < newText.Length && newText[newIndent] is ' ' or '\t')
                newIndent++;
            return oldText[..oldIndent] == newText[..newIndent]
                ? null
                : new(start, start + oldIndent, newText[..newIndent]);
        }

        int prefix = 0;
        int suffix = 0;
        while (suffix < oldText.Length - prefix && suffix < newText.Length - prefix &&
            oldText[oldText.Length - suffix - 1] == newText[newText.Length - suffix - 1])
            suffix++;
        while (prefix < oldText.Length - suffix && prefix < newText.Length - suffix &&
            oldText[prefix] == newText[prefix])
            prefix++;

        int editStart = start + prefix;
        int editEnd = end - suffix;
        string replacement = newText.Substring(prefix, newText.Length - prefix - suffix);
        return editStart == editEnd && replacement.Length == 0 ? null : new(editStart, editEnd, replacement);
    }

    private static bool IsOnTypeFormattingLine(string text, Token[] tokens, int line)
    {
        int start = 0;
        for (int currentLine = 0; currentLine < line; currentLine++)
        {
            int newline = text.AsSpan(start).IndexOf('\n');
            if (newline < 0)
                return false;
            start += newline + 1;
        }

        int end = text.IndexOf('\n', start);
        if (end < 0)
            end = text.Length;
        int brace = start;
        while (brace < end && text[brace] is ' ' or '\t' or '\r')
            brace++;

        if (brace >= end || text[brace] != '}' ||
            !tokens.Any(token => token.Kind == TokenKind.RCurly && token.Extent.StartOffset == brace))
            return false;

        Token? previous = tokens.LastOrDefault(token => token.Extent.EndOffset <= start);
        return previous is not { Kind: TokenKind.LineContinuation };
    }

    private static FormatResponse FormattingFailure(string message) =>
        new(AnalysisProtocol.Version, [], message);

    /// <summary>Built-in findings; rule failures are logged and yield no findings rather than failing the worker.</summary>
    public static RuleFinding[] AnalyzeBuiltin(string text, string? path)
    {
        try
        {
            return Analyze(Builtin.Value, text, path);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"PowerShell rule analysis failed ({ex.GetType().Name}).");
            return [];
        }
    }

    /// <summary>Formats a script using runspace-free Specter formatting rules.</summary>
    public static FormatResponse FormatBuiltin(string text, FormatOptions options)
    {
        if (StaticPowerShellParser.TryParse(text, out var ast, out var tokens, out var errors) is { } deferred)
            return options.OnType ? new(AnalysisProtocol.Version, []) : FormattingFailure(deferred.Message);
        if (errors.Length != 0 || ast is null)
            return new(AnalysisProtocol.Version, []);
        if (options.OnType && options.Ranges is [{ } range] && !IsOnTypeFormattingLine(text, tokens, range.First))
            return new(AnalysisProtocol.Version, []);

        try
        {
            var (analyzer, skippedRules) = CreateFormattingAnalyzer(options);
            if (skippedRules.Length > 0)
                Console.Error.WriteLine($"Specter formatting rules requiring a runspace were skipped: {string.Join(", ", skippedRules)}.");

            var edits = analyzer.AnalyzeScript(ast, tokens)
                .SelectMany(static diagnostic => diagnostic.Corrections ?? Array.Empty<Correction>())
                .Select(correction => CreateFormatEdit(text, correction, options))
                .Where(static edit => edit is not null)
                .Select(static edit => edit!)
                .OrderBy(static edit => edit.Start)
                .ThenBy(static edit => edit.End)
                .ToArray();

            var uniqueEdits = new List<FormatEdit>(edits.Length);
            foreach (var edit in edits)
            {
                if (uniqueEdits.Count > 0)
                {
                    var previous = uniqueEdits[^1];
                    if (edit.Start < previous.End || edit.Start == previous.Start)
                    {
                        if (edit == previous)
                            continue;
                        return FormattingFailure("Specter formatting rules produced overlapping edits.");
                    }
                }
                uniqueEdits.Add(edit);
            }

            long formattedLength = text.Length + uniqueEdits.Sum(static edit => (long)edit.NewText.Length - (edit.End - edit.Start));
            if (formattedLength > AnalysisProtocol.MaximumTextLength || uniqueEdits.Count > AnalysisProtocol.MaximumFormatEdits)
                return FormattingFailure("The formatted script would exceed the PowerShell formatting size limit.");

            if (uniqueEdits.Count == 0)
                return new(AnalysisProtocol.Version, []);

            var formatted = new StringBuilder(text);
            for (int i = uniqueEdits.Count - 1; i >= 0; i--)
            {
                var edit = uniqueEdits[i];
                formatted.Remove(edit.Start, edit.End - edit.Start).Insert(edit.Start, edit.NewText);
            }
            if (StaticPowerShellParser.TryParse(formatted.ToString(), out _, out _, out var formatErrors) is not null ||
                formatErrors.Length != 0)
                return FormattingFailure("Specter formatting produced invalid PowerShell syntax.");

            return new(AnalysisProtocol.Version, uniqueEdits.ToArray());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"PowerShell formatting failed ({ex.GetType().Name}).");
            return FormattingFailure("Specter formatting failed.");
        }
    }

    public static RuleFinding[] Analyze(ScriptAnalyzer analyzer, string text, string? path)
    {
        if (StaticPowerShellParser.TryParse(text, out var ast, out var tokens, out _) is not null || ast is null)
            return [];

        return analyzer.AnalyzeScript(ast, tokens, path)
            .Where(static diagnostic => diagnostic.Rule is { Name.Length: > 0 })
            .Take(RuleProtocol.MaximumFindings)
            .Select(diagnostic => new RuleFinding(
                Math.Min(diagnostic.ScriptExtent.StartOffset, text.Length),
                Math.Clamp(diagnostic.ScriptExtent.EndOffset, Math.Min(diagnostic.ScriptExtent.StartOffset, text.Length), text.Length),
                Truncate(diagnostic.Rule!.Name, RuleProtocol.MaximumCodeLength),
                Truncate(diagnostic.Message ?? "", RuleProtocol.MaximumMessageLength),
                diagnostic.Severity switch
                {
                    DiagnosticSeverity.Information => 3,
                    DiagnosticSeverity.Warning => 2,
                    _ => 1,
                }))
            .ToArray();
    }

    // Custom rules can return any text; the host rejects a whole reply with an oversized field.
    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    private sealed class StandardErrorLogger : IAnalysisLogger
    {
        internal static readonly StandardErrorLogger Instance = new();
        public void Debug(string message) { }
        public void Verbose(string message) { }
        public void Warning(string message) => Console.Error.WriteLine($"Specter: {message}");
        public void Error(string message) => Console.Error.WriteLine($"Specter: {message}");
        public void Error(string message, Exception exception) => Console.Error.WriteLine($"Specter: {message} ({exception.GetType().Name})");
    }
}
