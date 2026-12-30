using System.Management.Automation;
using System.Management.Automation.Runspaces;
using PowerShellLsp.Debugging;
using PowerShellLsp.Worker;

namespace Pow.Module;

[Cmdlet(VerbsLifecycle.Start, "StaticWorker")]
public sealed class StartStaticWorkerCommand : PSCmdlet
{
    protected override void ProcessRecord()
    {
        Console.SetOut(Console.Error);
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        while (AnalysisProtocol.ReceiveRequest(input) is { } request)
        {
            if (request.Formatting is { } formatting)
            {
                var formatted = RuleAnalysis.FormatBuiltin(request.Text, formatting);
                AnalysisProtocol.SendFormattingResponse(output, formatted);
                continue;
            }
            if (request.Rules is { } rules)
            {
                RuleReply reply;
                try
                {
                    reply = new(RuleProtocol.Version, RuleAnalysis.AnalyzeBuiltin(request.Text, rules.Path, rules.Configuration));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"PowerShell rule analysis failed ({ex.GetType().Name}: {ex.Message}).");
                    reply = new(RuleProtocol.Version, [], "Specter rule analysis failed; check the server log for details.");
                }
                RuleProtocol.SendAsync(output, reply, default).GetAwaiter().GetResult();
                continue;
            }
            var response = GetPowAnalysisCommand.Analyze(request.Text, request.SymbolsOnly,
                request.IncludeOutline, request.IncludeLabels);
            AnalysisProtocol.SendResponse(output, response);
        }
    }
}

[Cmdlet(VerbsLifecycle.Start, "DebugWorker")]
public sealed class StartDebugWorkerCommand : PSCmdlet
{
    protected override void ProcessRecord()
    {
        Console.SetOut(Console.Error);
        DebugSession.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), Host);
    }
}

[Cmdlet(VerbsLifecycle.Start, "CompletionWorker")]
public sealed class StartCompletionWorkerCommand : PSCmdlet
{
    protected override void ProcessRecord()
    {
        Console.SetOut(Console.Error);
        PowerShellCompletion.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
    }
}

[Cmdlet(VerbsLifecycle.Start, "RuleWorker")]
public sealed class StartRuleWorkerCommand : PSCmdlet
{
    protected override void ProcessRecord()
    {
        Console.SetOut(Console.Error);
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        string[]? loadedPaths = null;
        Specter.ScriptAnalyzer? analyzer = null;
        string? loadedConfiguration = null;
        while (RuleProtocol.ReadRequest(input) is { } request)
        {
            RuleFinding[] findings;
            try
            {
                string configurationKey = $"{request.Configuration?.Psd}\0{request.Configuration?.Directory}\0{request.Configuration?.Text}\0" +
                    string.Join("\0", (request.Configuration?.EditorConfig ?? []).OrderBy(static item => item.Key, StringComparer.Ordinal)
                        .Select(static item => $"{item.Key}={item.Value}"));
                if (analyzer is null || !loadedPaths!.SequenceEqual(request.RulePaths, StringComparer.Ordinal) ||
                    loadedConfiguration != configurationKey)
                {
                    loadedPaths = request.RulePaths;
                    analyzer = null;
                    loadedConfiguration = configurationKey;
                    analyzer = RuleAnalysis.CreateWorkerAnalyzer(request.RulePaths, request.Configuration);
                }
                findings = RuleAnalysis.Analyze(analyzer, request.Text, request.Path, request.Configuration);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"PowerShell rule analysis failed ({ex.GetType().Name}: {ex.Message}).");
                findings = [];
            }
            RuleProtocol.SendAsync(output, new RuleReply(RuleProtocol.Version, findings), default).GetAwaiter().GetResult();
        }
    }
}

[Cmdlet(VerbsLifecycle.Start, "TerminalSession")]
public sealed class StartTerminalSessionCommand : PSCmdlet
{
    protected override void ProcessRecord()
    {
        string? pipeName = Environment.GetEnvironmentVariable("POW_SESSION_PIPE");
        string? secret = Environment.GetEnvironmentVariable("POW_SESSION_SECRET");
        string? editorPipe = Environment.GetEnvironmentVariable("POW_EDITOR_PIPE");
        string? editorToken = Environment.GetEnvironmentVariable("POW_EDITOR_TOKEN");
        ClearSessionEnvironment();

        ArgumentNullException.ThrowIfNull(pipeName);
        ArgumentNullException.ThrowIfNull(secret);
        if (!string.IsNullOrEmpty(editorPipe) && !string.IsNullOrEmpty(editorToken))
        {
            var editor = new PSObject();
            editor.Properties.Add(new PSNoteProperty("Workspace",
                new TerminalEditorWorkspace(SessionState, new TerminalEditorClient(editorPipe, editorToken))));
            SessionState.PSVariable.Set("global:psEditor", editor);
        }

        var runspace = Runspace.DefaultRunspace ??
            throw new InvalidOperationException("The PowerShell terminal runspace is unavailable.");
        var events = runspace.Events;
        string completionCheckpoint = $"Pow.Completion.{Guid.NewGuid():N}";
        var checkpoint = ScriptBlock.Create("param($callback) $callback.Invoke()");
        checkpoint.DebuggerHidden = true;
        events.SubscribeEvent(null, null, completionCheckpoint, null, checkpoint, true, false);
        TerminalCompletionSession.Start(pipeName, secret, () =>
            events.GenerateEvent(completionCheckpoint, null,
                [new Action(TerminalCompletionSession.CompleteOnIdle)], null), runspace);
        // A script-block handler runs on the pipeline thread, unlike a delegate.
        var refresh = ScriptBlock.Create("[PowerShellLsp.Debugging.TerminalCompletionSession]::RefreshOnIdle()");
        refresh.DebuggerHidden = true;
        events.SubscribeEvent(null, null, PSEngineEvent.OnIdle, null, refresh, true, false);
        events.SubscribeEvent(null, PSEngineEvent.Exiting, Guid.NewGuid().ToString("N"), null,
            (_, _) => TerminalCompletionSession.Stop(), true, false);
    }

    private static void ClearSessionEnvironment()
    {
        Environment.SetEnvironmentVariable("POW_SESSION_PIPE", null);
        Environment.SetEnvironmentVariable("POW_SESSION_SECRET", null);
        Environment.SetEnvironmentVariable("POW_EDITOR_PIPE", null);
        Environment.SetEnvironmentVariable("POW_EDITOR_TOKEN", null);
    }

    private sealed class TerminalEditorWorkspace(SessionState sessionState, TerminalEditorClient editor)
    {
        public void OpenFile(string path)
        {
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("OpenFile requires a local filesystem path.", nameof(path));
            ProviderInfo? provider;
            PSDriveInfo? drive;
            string literalPath;
            try
            {
                literalPath = sessionState.Path.GetUnresolvedProviderPathFromPSPath(path, out provider, out drive);
            }
            catch (Exception ex) when (ex is SessionStateException or ArgumentException)
            {
                throw new ArgumentException($"OpenFile could not resolve '{path}' as a local filesystem path: {ex.Message}", ex);
            }
            if (provider.Name != "FileSystem")
                throw new ArgumentException("OpenFile requires a local filesystem path.", nameof(path));
            editor.OpenFile(literalPath);
        }
    }
}
