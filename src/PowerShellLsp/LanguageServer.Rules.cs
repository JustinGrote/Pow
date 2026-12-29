using System.ComponentModel;
using Nerdbank.MessagePack;
using Pow.Module;
using PowerShellLsp.Worker;
using Specter;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    // Built-in rules that need no runspace run here, in the native host, on a static parse.
    private static readonly Lazy<ScriptAnalyzer> StaticRules = new(RuleAnalysis.CreateStaticAnalyzer);
    private static readonly Lock StaticRulesGate = new();
    // Null disables runspace rules. Only a trusted client enables them.
    private RunspaceRules? runspaceRules;

    // Changed is canceled when the settings change, so queued worker requests for old settings drop out.
    private sealed record RunspaceRules(string[] Paths, CancellationTokenSource Changed);

    [JsonRpcMethod("powershell/setRunspaceRules", UseSingleObjectParameterDeserialization = true)]
    public void SetRunspaceRules(RunspaceRulesParams value)
    {
        EnsureRunning();
        var paths = value.Enabled ? value.RulePaths ?? [] : [];
        // Paths are ignored when disabled, so a bad path cannot keep old rules running.
        if (paths.Length > RuleProtocol.MaximumRulePaths ||
            paths.Any(static path => path is not { Length: > 0 and <= 32_767 } || !Path.IsPathFullyQualified(path)))
            throw new LocalRpcException("Rule paths must be absolute.") { ErrorCode = -32602 };

        // No built-in rule needs a runspace, so without rule paths there is nothing for the worker to run.
        string[]? next = value.Enabled && paths.Length > 0 ? paths : null;
        lock (documents)
        {
            if (next is null ? runspaceRules is null : runspaceRules?.Paths.SequenceEqual(next, StringComparer.Ordinal) == true)
                return;
            runspaceRules?.Changed.Cancel();
            runspaceRules = next is null ? null : new(next, new());
            // A fresh worker reloads rule modules and assemblies, which a running process cannot unload.
            ruleWorker.Reset();
            foreach (var document in documents.Values)
            {
                document.Rules = null;
                document.Diagnostics = null;
            }
            workspaceDiagnosticState?.Discard();
            InvalidateWorkspace();
            if (pushDiagnostics)
                foreach (var (uri, document) in documents)
                    _ = PublishSnapshotDiagnosticsAsync(uri, document);
        }
    }

    // Callers hold the documents lock.
    private Task<RuleFinding[]> AnalyzeRules(TextSnapshot snapshot, string? path, CancellationToken obsolete)
    {
        if (snapshot.Rules is null or { IsFaulted: true } or { IsCanceled: true })
            snapshot.Rules = AnalyzeRulesAsync(snapshot.Text, path, runspaceRules, obsolete);
        return snapshot.Rules;
    }

    private async Task<RuleFinding[]> AnalyzeRulesAsync(string text, string? path, RunspaceRules? rules, CancellationToken token)
    {
        var findings = await Task.Run(() => AnalyzeStaticRules(text, path, token), token);
        if (rules is null)
            return findings;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, rules.Changed.Token);
            var request = new RuleRequest(RuleProtocol.Version, text, path, rules.Paths);
            var reply = await ruleWorker.ExchangeAsync(
                (stream, cancellation) => RuleProtocol.SendAsync(stream, request, cancellation),
                RuleProtocol.ReceiveReplyAsync, linked.Token);
            return [.. findings, .. reply.Findings.Where(finding => finding.End <= text.Length)];
        }
        // Callers discard results for replaced settings.
        catch (OperationCanceledException) when (rules.Changed.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return findings;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or
                                   Win32Exception or MessagePackSerializationException)
        {
            Console.Error.WriteLine($"PowerShell runspace rules failed ({ex.GetType().Name}).");
            return findings;
        }
    }

    private static RuleFinding[] AnalyzeStaticRules(string text, string? path, CancellationToken token)
    {
        try
        {
            lock (StaticRulesGate)
            {
                // Snapshots that became obsolete while waiting for the gate skip the run.
                token.ThrowIfCancellationRequested();
                return RuleAnalysis.Analyze(StaticRules.Value, text, path);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        // Specter isolates rule failures; anything escaping it must not fail the diagnostic request.
        catch (Exception ex)
        {
            Console.Error.WriteLine($"PowerShell rule analysis failed ({ex.GetType().Name}).");
            return [];
        }
    }
}
