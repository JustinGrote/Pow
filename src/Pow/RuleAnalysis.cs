using PowerShellLsp.Debugging;
using PowerShellLsp.Worker;
using Specter;
using Specter.Builder;
using Specter.Configuration;
using Specter.Execution;
using Specter.Logging;
using Specter.Rules.Builtin;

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
