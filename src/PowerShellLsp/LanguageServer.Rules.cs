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
    private string[]? runspaceRulePaths;

    [JsonRpcMethod("powershell/setRunspaceRules", UseSingleObjectParameterDeserialization = true)]
    public void SetRunspaceRules(RunspaceRulesParams value)
    {
        EnsureRunning();
        var paths = value.RulePaths ?? [];
        if (paths.Length > RuleProtocol.MaximumRulePaths ||
            paths.Any(static path => path is not { Length: > 0 and <= 32_767 } || !Path.IsPathFullyQualified(path)))
            throw new LocalRpcException("Rule paths must be absolute.") { ErrorCode = -32602 };

        string[]? next = value.Enabled ? paths : null;
        lock (documents)
        {
            if (next is null ? runspaceRulePaths is null : runspaceRulePaths?.SequenceEqual(next, StringComparer.Ordinal) == true)
                return;
            runspaceRulePaths = next;
            // A fresh worker reloads rule modules and assemblies, which a running process cannot unload.
            ruleWorker.Reset();
            foreach (var document in documents.Values)
            {
                document.Rules = null;
                document.Diagnostics = null;
            }
            workspaceDiagnosticState?.Disk.Clear();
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
            snapshot.Rules = AnalyzeRulesAsync(snapshot.Text, path, runspaceRulePaths, obsolete);
        return snapshot.Rules;
    }

    private async Task<RuleFinding[]> AnalyzeRulesAsync(string text, string? path, string[]? rulePaths, CancellationToken token)
    {
        var findings = await Task.Run(() => AnalyzeStaticRules(text, path, token), token);
        if (rulePaths is null)
            return findings;

        try
        {
            var request = new RuleRequest(RuleProtocol.Version, text, path, rulePaths);
            var reply = await ruleWorker.ExchangeAsync(
                (stream, cancellation) => RuleProtocol.SendAsync(stream, request, cancellation),
                RuleProtocol.ReceiveReplyAsync, token);
            return [.. findings, .. reply.Findings.Where(finding => finding.End <= text.Length)];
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
