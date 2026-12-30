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
using System.Text;

namespace Pow.Module;

/// <summary>Runs Specter rules over a static parse, in the static worker and the rule worker.</summary>
public static class RuleAnalysis
{
    private const int MaximumCorrectionsPerFinding = 8;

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

    private static ScriptAnalyzer CreateStaticAnalyzer(SpecterOptions? options)
    {
        var settings = new SpecterSettings(options);
        var configuration = settings.ConfigureRules(Default.RuleConfiguration);
        foreach (var rule in DiskReadingRules)
            configuration[rule] = new CommonConfiguration(false);
        return CreateBuilder(RunspaceRuleSelection.RunspaceFree, settings).AddBuiltinRules(configuration).Build();
    }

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
    public static ScriptAnalyzer CreateWorkerAnalyzer(IEnumerable<string> rulePaths, SpecterOptions? options = null)
    {
        var settings = new SpecterSettings(options);
        var configuration = settings.ConfigureRules(Default.RuleConfiguration);
        var builder = CreateBuilder(RunspaceRuleSelection.All, settings);
        foreach (var path in rulePaths.Concat(settings.RulePaths.Select(path =>
            Path.IsPathFullyQualified(path) ? path : Path.GetFullPath(path, options?.Directory ??
                throw new InvalidDataException("Relative Specter rule paths require a configuration directory.")))).Distinct())
            builder.AddRulesFromPath(path, configuration);
        return builder.Build();
    }

    private static ScriptAnalyzerBuilder CreateBuilder(RunspaceRuleSelection selection, SpecterSettings? settings = null) =>
        new ScriptAnalyzerBuilder()
            .WithLogger(StandardErrorLogger.Instance)
            // Rule paths come only from an explicit setting in a trusted workspace. Specter's ownership
            // check rejects ordinary files on systems with a group-writable umask.
            .WithExternalRulePolicy(ExternalRulePolicy.Unrestricted)
            .WithRuleComponentProvider(components =>
            {
                components.UseBuiltinDatabase();
                if (settings is not null)
                    components.AddSingleton(settings.Platforms);
            })
            .WithRuleExecutorFactory(new SequentialRuleExecutorFactory())
            .WithRunspaceRuleSelection(selection);

    private static (ScriptAnalyzer Analyzer, string[] SkippedRules) CreateFormattingAnalyzer(FormatOptions options, string? onlyRule = null)
    {
        var settings = new SpecterSettings(options.Configuration, options.Preset);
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

            if (onlyRule is not null && ruleInfo.FullName != onlyRule)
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

            configuration.TryGetValue(ruleInfo.FullName, out var defaultConfiguration);
            configuration[ruleInfo.FullName] = settings.BuiltinsDisabled ? new CommonConfiguration(false) :
                settings.Configure(ruleInfo.FullName, defaultConfiguration, true, options.TabSize, options.InsertSpaces);
        }

        return (CreateBuilder(RunspaceRuleSelection.RunspaceFree, settings).AddBuiltinRules(configuration).Build(),
            skippedRules.ToArray());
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
        // Specter inserts the OS line ending; keep the document's own.
        int firstNewline = text.IndexOf('\n');
        string newline = firstNewline < 0 ? Environment.NewLine : firstNewline > 0 && text[firstNewline - 1] == '\r' ? "\r\n" : "\n";
        string newText = correction.CorrectionText.ReplaceLineEndings(newline);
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

    /// <summary>Built-in findings from the static worker.</summary>
    public static RuleFinding[] AnalyzeBuiltin(string text, string? path, SpecterOptions? options = null)
    {
        return Analyze(options is null ? Builtin.Value : CreateStaticAnalyzer(options), text, path, options);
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

            var settings = new SpecterSettings(options.Configuration);
            FormatEdit[] Corrections(string source, ScriptBlockAst sourceAst, Token[] sourceTokens) =>
                analyzer.AnalyzeScript(sourceAst, sourceTokens, options.Path)
                    .Where(diagnostic => diagnostic.Rule is null || !settings.IsExcluded(diagnostic.Rule.FullName, options.Path))
                    .SelectMany(static diagnostic => diagnostic.Corrections ?? Array.Empty<Correction>())
                    .Select(correction => CreateFormatEdit(source, correction, options))
                    .OfType<FormatEdit>()
                    .OrderBy(static edit => edit.Start)
                    .ThenBy(static edit => edit.End)
                    .ToArray();

            var edits = Corrections(text, ast, tokens);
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
                        return FormatSequentially(text, options);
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
            string result = formatted.ToString();
            if (StaticPowerShellParser.TryParse(result, out var resultAst, out var resultTokens, out var formatErrors) is not null ||
                resultAst is null || formatErrors.Length != 0)
                return FormattingFailure("Specter formatting produced invalid PowerShell syntax.");

            // Rules can depend on each other (alignment on indentation); then they must run in order.
            if (Corrections(result, resultAst, resultTokens).Length > 0)
                return FormatSequentially(text, options);

            return new(AnalysisProtocol.Version, uniqueEdits.ToArray());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"PowerShell formatting failed ({ex.GetType().Name}).");
            return FormattingFailure("Specter formatting failed.");
        }
    }

    private sealed class FormatRegion(int start, int end)
    {
        public int OriginalStart { get; } = start;
        public int OriginalEnd { get; } = end;
        public int Start { get; set; } = start;
        public int End { get; set; } = end;
    }

    // Mirrors Specter's BuiltinEditors order: alignment needs the columns that indentation produces.
    private static readonly string[] FormattingOrder =
    [
        "PlaceCloseBrace", "PlaceOpenBrace", "UseConsistentWhitespace", "UseConsistentIndentation",
        "AlignAssignmentStatement", "UseCorrectCasing", "AvoidTrailingWhitespace",
        "AvoidSemicolonsAsLineTerminators", "AvoidUsingDoubleQuotesForConstantString", "AvoidExclaimOperator",
    ];

    private static int FormattingOrderOf(Type ruleType)
    {
        int index = Array.IndexOf(FormattingOrder, ruleType.Name);
        return index < 0 ? FormattingOrder.Length : index;
    }

    private static FormatResponse FormatSequentially(string original, FormatOptions options)
    {
        var lineStarts = new List<int> { 0 };
        for (int i = 0; i < original.Length; i++)
            if (original[i] == '\n')
                lineStarts.Add(i + 1);

        var regions = new List<FormatRegion>();
        if (options.Ranges is null)
            regions.Add(new(0, original.Length));
        else
        {
            foreach (var range in options.Ranges.OrderBy(static range => range.First))
            {
                if (range.First >= lineStarts.Count)
                    continue;
                int start = lineStarts[range.First];
                int end = range.Last + 1 < lineStarts.Count ? lineStarts[range.Last + 1] - 1 : original.Length;
                if (end > start && original[end - 1] == '\r')
                    end--;
                if (regions.Count > 0 && start <= regions[^1].End)
                {
                    var previous = regions[^1];
                    regions[^1] = new(previous.OriginalStart, Math.Max(previous.OriginalEnd, end));
                }
                else
                    regions.Add(new(start, end));
            }
        }

        string text = original;
        var unrestricted = options with { Ranges = null };
        var settings = new SpecterSettings(options.Configuration);
        foreach (var ruleType in BuiltinRules.DefaultRules.OrderBy(FormattingOrderOf))
        {
            if (!typeof(IFormattingRule).IsAssignableFrom(ruleType) ||
                !RuleInfo.TryGetFromRuleType(ruleType, out var info) || info is null || info.RequiresRunspace ||
                options.OnType && info.Name != "UseConsistentIndentation" ||
                settings.IsExcluded(info.FullName, options.Path))
                continue;

            var (analyzer, _) = CreateFormattingAnalyzer(unrestricted, info.FullName);
            for (int pass = 0; ; pass++)
            {
                if (StaticPowerShellParser.TryParse(text, out var ast, out var tokens, out var errors) is not null ||
                    ast is null || errors.Length != 0)
                    return FormattingFailure("Specter formatting produced invalid or deferred PowerShell syntax.");

                var candidates = analyzer.AnalyzeScript(ast, tokens, options.Path)
                    .SelectMany(static diagnostic => diagnostic.Corrections ?? Array.Empty<Correction>())
                    .Select(correction => CreateFormatEdit(text, correction, unrestricted))
                    .OfType<FormatEdit>()
                    .Where(edit => regions.Any(region => edit.Start >= region.Start && edit.End <= region.End))
                    .OrderBy(static edit => edit.Start)
                    .ThenBy(static edit => edit.End)
                    .ToArray();
                if (candidates.Length == 0)
                    break;
                if (pass == 32)
                    return FormattingFailure("Specter formatting did not converge.");

                var selected = new List<FormatEdit>();
                foreach (var edit in candidates)
                    if (selected.Count == 0 || edit.Start >= selected[^1].End && edit.Start != selected[^1].Start)
                        selected.Add(edit);

                var buffer = new StringBuilder(text);
                for (int i = selected.Count - 1; i >= 0; i--)
                {
                    var edit = selected[i];
                    int delta = edit.NewText.Length - (edit.End - edit.Start);
                    buffer.Remove(edit.Start, edit.End - edit.Start).Insert(edit.Start, edit.NewText);
                    bool assigned = false;
                    foreach (var region in regions)
                    {
                        if (!assigned && edit.Start >= region.Start && edit.End <= region.End)
                        {
                            region.End += delta;
                            assigned = true;
                        }
                        else if (edit.End <= region.Start)
                        {
                            region.Start += delta;
                            region.End += delta;
                        }
                    }
                }
                if (buffer.Length > AnalysisProtocol.MaximumTextLength)
                    return FormattingFailure("The formatted script would exceed the PowerShell formatting size limit.");
                text = buffer.ToString();
            }
        }

        if (StaticPowerShellParser.TryParse(text, out _, out _, out var finalErrors) is not null || finalErrors.Length != 0)
            return FormattingFailure("Specter formatting produced invalid PowerShell syntax.");

        var result = new List<FormatEdit>();
        foreach (var region in regions)
        {
            string before = original[region.OriginalStart..region.OriginalEnd];
            string after = text[region.Start..region.End];
            int prefix = 0, suffix = 0;
            while (prefix < before.Length && prefix < after.Length && before[prefix] == after[prefix])
                prefix++;
            while (suffix < before.Length - prefix && suffix < after.Length - prefix &&
                   before[^(suffix + 1)] == after[^(suffix + 1)])
                suffix++;
            if (prefix != before.Length || prefix != after.Length)
                result.Add(new(region.OriginalStart + prefix, region.OriginalEnd - suffix,
                    after.Substring(prefix, after.Length - prefix - suffix)));
        }
        return new(AnalysisProtocol.Version, result.ToArray());
    }

    public static RuleFinding[] Analyze(ScriptAnalyzer analyzer, string text, string? path, SpecterOptions? options = null)
    {
        if (StaticPowerShellParser.TryParse(text, out var ast, out var tokens, out _) is not null || ast is null)
            return [];

        var settings = new SpecterSettings(options);
        var diagnostics = analyzer.AnalyzeScript(ast, tokens, path)
            .Where(diagnostic => diagnostic.Rule is { Name.Length: > 0 } rule && !settings.IsExcluded(rule.FullName, path))
            .Take(RuleProtocol.MaximumFindings)
            .ToArray();
        var nodes = FindRuleNodes(ast, diagnostics);
        int budget = RuleProtocol.CorrectionPayloadBudget;
        var findings = new RuleFinding[diagnostics.Length];
        for (int i = 0; i < diagnostics.Length; i++)
        {
            var diagnostic = diagnostics[i];
            int start = Math.Clamp(diagnostic.ScriptExtent.StartOffset, 0, text.Length);
            findings[i] = new(
                start, Math.Clamp(diagnostic.ScriptExtent.EndOffset, start, text.Length),
                Truncate(diagnostic.Rule!.Name, RuleProtocol.MaximumCodeLength),
                Truncate(diagnostic.Message ?? "", RuleProtocol.MaximumMessageLength),
                diagnostic.Severity switch
                {
                    DiagnosticSeverity.Information => 3,
                    DiagnosticSeverity.Warning => 2,
                    _ => 1,
                }, nodes[i], GetRuleCorrections(diagnostic, text, ref budget));
        }
        return findings;
    }

    private static RuleAstReference[] FindRuleNodes(ScriptBlockAst root, ScriptDiagnostic[] diagnostics)
    {
        var references = new RuleAstReference[diagnostics.Length];
        if (diagnostics.Length == 0)
            return references;

        var indexes = Enumerable.Range(0, diagnostics.Length)
            .OrderBy(i => diagnostics[i].ScriptExtent.StartOffset);
        using var nodes = root.FindAll(static _ => true, searchNestedScriptBlocks: true)
            .OrderBy(static node => node.Extent.StartOffset).GetEnumerator();
        var active = new PriorityQueue<Ast, int>();
        bool more = nodes.MoveNext();
        foreach (int i in indexes)
        {
            var diagnostic = diagnostics[i];
            int offset = diagnostic.ScriptExtent.StartOffset;
            // Extent-only rules (including whitespace rules) use the smallest node at the diagnostic start.
            while (more && nodes.Current.Extent.StartOffset <= offset)
            {
                var node = nodes.Current;
                active.Enqueue(node, node.Extent.EndOffset - node.Extent.StartOffset);
                more = nodes.MoveNext();
            }
            while (active.TryPeek(out var node, out _) && node.Extent.EndOffset <= offset)
                active.Dequeue();
            Ast target = diagnostic is ScriptAstDiagnostic exact ? exact.Ast :
                active.TryPeek(out var anchor, out _) ? anchor : root;
            references[i] = new(target.Extent.StartOffset, target.Extent.EndOffset, target.GetType().Name);
        }
        return references;
    }

    private static RuleCorrection[] GetRuleCorrections(ScriptDiagnostic diagnostic, string text, ref int budget)
    {
        List<RuleCorrection> edits = [];
        foreach (var correction in diagnostic.Corrections ?? [])
        {
            int start = correction.Extent.StartOffset;
            int end = correction.Extent.EndOffset;
            if (start < 0 || end < start || end > text.Length)
            {
                Console.Error.WriteLine("Specter returned an invalid rule correction extent.");
                continue;
            }
            string replacement = correction.CorrectionText;
            if (text.AsSpan(start, end - start).SequenceEqual(replacement))
                continue;
            string title = Truncate(string.IsNullOrWhiteSpace(correction.Description) ? diagnostic.Message : correction.Description,
                RuleProtocol.MaximumMessageLength);
            if (title.Length == 0 || replacement.Length > AnalysisProtocol.MaximumTextLength - (text.Length - (end - start)))
                continue;
            string? snippet = (correction as SnippetCorrection)?.SnippetText;
            int remaining = budget - title.Length - 32 - replacement.Length;
            int snippetLength = snippet?.Length ?? 0;
            if (snippetLength > remaining)
                continue;
            budget = remaining - snippetLength;
            edits.Add(new(start, end, replacement, title, snippet));
            if (edits.Count == MaximumCorrectionsPerFinding)
                break;
        }
        return [.. edits];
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
