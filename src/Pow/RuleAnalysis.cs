using PowerShellLsp.Debugging;
using PowerShellLsp.Worker;
using Specter;
using Specter.Builder;
using Specter.Configuration;
using Specter.Execution;
using Specter.Logging;

namespace Pow.Module;

/// <summary>Runs Specter rules over a static parse. Shared by the native host and the rule worker.</summary>
public static class RuleAnalysis
{
    public static ScriptAnalyzer CreateAnalyzer(RunspaceRuleSelection selection, IEnumerable<string>? rulePaths = null)
    {
        var builder = new ScriptAnalyzerBuilder()
            .WithLogger(StandardErrorLogger.Instance)
            // Rule paths come only from an explicit setting in a trusted workspace. Specter's ownership
            // check rejects ordinary files on systems with a group-writable umask.
            .WithExternalRulePolicy(ExternalRulePolicy.Unrestricted)
            .WithRuleComponentProvider(static components => components.UseBuiltinDatabase())
            .WithRuleExecutorFactory(new SequentialRuleExecutorFactory())
            .WithRunspaceRuleSelection(selection)
            .AddBuiltinRules();
        foreach (var path in rulePaths ?? [])
            builder.AddRulesFromPath(path);
        return builder.Build();
    }

    public static RuleFinding[] Analyze(ScriptAnalyzer analyzer, string text, string? path)
    {
        if (StaticPowerShellParser.TryParse(text, out var ast, out var tokens, out _) is not null || ast is null)
            return [];

        return analyzer.AnalyzeScript(ast, tokens, path)
            .Where(static diagnostic => diagnostic.Rule is not null)
            .Take(RuleProtocol.MaximumFindings)
            .Select(diagnostic => new RuleFinding(
                Math.Min(diagnostic.ScriptExtent.StartOffset, text.Length),
                Math.Clamp(diagnostic.ScriptExtent.EndOffset, Math.Min(diagnostic.ScriptExtent.StartOffset, text.Length), text.Length),
                diagnostic.Rule!.Name,
                diagnostic.Message,
                diagnostic.Severity switch
                {
                    DiagnosticSeverity.Information => 3,
                    DiagnosticSeverity.Warning => 2,
                    _ => 1,
                }))
            .ToArray();
    }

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
