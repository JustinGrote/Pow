using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

public static class PowerShellCompletion
{
    public static void Run(Stream input, Stream output)
    {
        var runspace = Runspace.DefaultRunspace;
        while (CompletionProtocol.ReadRequest(input) is { } request)
        {
            var reply = request.Hover ? null : Complete(request, isolated: true);
            var cache = SessionCompletionCache.Capture(runspace);
            reply = reply is null ? SessionCompletionCache.Describe(cache, request) : SessionCompletionCache.Annotate(cache, request, reply);
            CompletionProtocol.SendAsync(output, reply, default).GetAwaiter().GetResult();
        }
    }

    internal static CompletionReply Complete(CompletionRequest request, bool isolated)
    {
        try
        {
            using var pipeline = PowerShell.Create(RunspaceMode.CurrentRunspace);
            if (isolated)
            {
                var directory = Directory.Exists(request.Directory) ? request.Directory : Environment.CurrentDirectory;
                pipeline.AddCommand("Microsoft.PowerShell.Management\\Set-Location")
                    .AddParameter("LiteralPath", directory)
                    .AddParameter("ErrorAction", ActionPreference.Stop)
                    .Invoke();
                pipeline.Commands.Clear();
            }
            var completion = CommandCompletion.CompleteInput(request.Text, request.Offset, new Hashtable(), pipeline);
            var choices = completion.CompletionMatches
                .Where(static item => item.CompletionText.Length is > 0 and <= 2048 && item.ListItemText.Length <= 2048)
                .Take(CompletionProtocol.MaximumChoices)
                .Select(static item => new CompletionChoice(item.CompletionText, item.ListItemText, item.ResultType switch
                {
                    CompletionResultType.Command => 3,
                    CompletionResultType.Method => 2,
                    CompletionResultType.ParameterName => 5,
                    CompletionResultType.Variable => 6,
                    CompletionResultType.Type => 7,
                    CompletionResultType.Namespace => 9,
                    CompletionResultType.Property => 10,
                    CompletionResultType.ParameterValue => 12,
                    CompletionResultType.Keyword or CompletionResultType.DynamicKeyword => 14,
                    CompletionResultType.ProviderItem => 17,
                    CompletionResultType.ProviderContainer => 19,
                    _ => 1,
                })).ToArray();
            return new(CompletionProtocol.Version, completion.ReplacementIndex, completion.ReplacementLength, choices);
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException or ArgumentException)
        {
            return new(CompletionProtocol.Version, 0, 0, [], CompletionStatus.Failed);
        }
    }
}
