using System.ComponentModel;
using Nerdbank.MessagePack;
using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    // Null disables runspace rules. Only a trusted client enables them.
    private RunspaceRules? runspaceRules;
    private string? specterConfigurationPath;
    // Formatting only; a Preset in the Specter configuration takes precedence in the worker.
    private string? formattingPreset;

    private SpecterConfiguration CaptureSpecterConfiguration()
    {
        lock (documents)
            return new(specterConfigurationPath, [.. workspaceFolders]);
    }

    private void ApplySpecterSetting(System.Text.Json.JsonElement settings)
    {
        if (settings.ValueKind != System.Text.Json.JsonValueKind.Object)
            return;
        if (settings.TryGetProperty("formattingPreset", out var preset))
        {
            if (preset.ValueKind is not (System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Null) ||
                preset.GetString() is { Length: > 0 } name && !FormattingPresets.Contains(name))
                throw new LocalRpcException("Formatting preset must be OTBS, Allman, Stroustrup, or empty.") { ErrorCode = -32602 };
            lock (documents)
                formattingPreset = preset.GetString() is { Length: > 0 } selected ? selected : null;
        }
        if (!settings.TryGetProperty("specterConfigurationPath", out var value))
            return;
        if (value.ValueKind is not (System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Null))
            throw new LocalRpcException("Specter configuration path must be a string.") { ErrorCode = -32602 };
        string? path = value.GetString();
        if (path is { Length: > 32_767 })
            throw new LocalRpcException("Specter configuration path exceeds the size limit.") { ErrorCode = -32602 };
        lock (documents)
        {
            if (specterConfigurationPath == path)
                return;
            specterConfigurationPath = path;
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
            if (diagnosticRefresh)
                _ = RefreshDiagnosticsAsync();
        }
    }

    private static readonly HashSet<string> FormattingPresets = new(StringComparer.OrdinalIgnoreCase) { "OTBS", "Allman", "Stroustrup" };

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

        // An enabled client may also load RulePaths from a Specter configuration.
        string[]? next = value.Enabled ? paths : null;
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
    private Task<RuleFinding[]> AnalyzeRules(TextSnapshot snapshot, string? path, CancellationToken obsolete,
        SpecterOptions? configuration = null)
    {
        configuration ??= CaptureSpecterConfiguration().ForFile(path);
        string key = ConfigurationKey(configuration);
        if (snapshot.RuleConfigurationKey != key || snapshot.Rules is null or { IsFaulted: true } or { IsCanceled: true })
        {
            snapshot.RuleConfigurationKey = key;
            snapshot.Diagnostics = null;
            snapshot.Rules = AnalyzeRulesAsync(snapshot.Text, path, runspaceRules, obsolete, configuration);
        }
        return snapshot.Rules;
    }

    private static string ConfigurationKey(SpecterOptions configuration) =>
        $"{configuration.Psd}\0{configuration.Directory}\0{configuration.Text}\0" +
        string.Join("\0", (configuration.EditorConfig ?? []).OrderBy(static item => item.Key, StringComparer.Ordinal)
            .Select(static item => $"{item.Key}={item.Value}"));

    private async Task<RuleFinding[]> AnalyzeRulesAsync(string text, string? path, RunspaceRules? rules, CancellationToken token,
        SpecterOptions configuration)
    {
        var findings = await AnalyzeBuiltinRulesAsync(text, path, token, configuration);
        if (rules is null || rules.Paths.Length == 0 && configuration.Text is null)
            return findings;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, rules.Changed.Token);
            var request = new RuleRequest(RuleProtocol.Version, text, path, rules.Paths, configuration);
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

    // Built-in rules need no runspace; the static worker runs them so the native host never loads PowerShell.
    private async Task<RuleFinding[]> AnalyzeBuiltinRulesAsync(string text, string? path, CancellationToken token, SpecterOptions configuration)
    {
        try
        {
            var reply = await worker.ExchangeAsync(
                (stream, cancellation) => AnalysisProtocol.SendRulesRequestAsync(stream, text, path, cancellation, configuration),
                RuleProtocol.ReceiveReplyAsync, token);
            if (reply.Error is { } error)
                throw new LocalRpcException(error) { ErrorCode = -32803 };
            return [.. reply.Findings.Where(finding => finding.End <= text.Length)];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or
                                   Win32Exception or MessagePackSerializationException)
        {
            Console.Error.WriteLine($"PowerShell rule analysis failed ({ex.GetType().Name}).");
            return [];
        }
    }
}
