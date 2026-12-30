using System.Text;
using PowerShellLsp.Worker;
using StreamJsonRpc;

internal sealed partial class LanguageServer
{
    private static readonly TimeSpan HoverTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SignatureTimeout = TimeSpan.FromSeconds(1);
    private bool markdownHover;

    [JsonRpcMethod("powershell/commandHelpUri", UseSingleObjectParameterDeserialization = true)]
    public async Task<CommandHelpUriResult?> CommandHelpUri(DocumentPositionParams value, CancellationToken cancellationToken)
    {
        var (document, offset, result, obsolete, deferred) = await WithAnalysisAsync(new(value.TextDocument), (snapshot, analysis) =>
            (snapshot, RequestOffset(snapshot, value.Position), analysis, snapshot.Obsolete.Token, HasDeferredParse(analysis)),
            cancellationToken);
        if (deferred || Volatile.Read(ref completionMode) is not { } mode)
            return null;
        var reply = await LiveCommandAsync(mode, value.TextDocument.Uri, document, offset, CompletionRequestKind.Command,
            mode.Timeout, obsolete, cancellationToken);
        return reply?.Command is { HelpUri: { } uri } help && IsLiveCommand(document, result, reply) && IsWebUri(uri)
            ? new(help.Name, uri) : null;
    }

    private static bool HasDeferredParse(AnalysisResponse result) =>
        result.Diagnostics.Any(static diagnostic => diagnostic.Code == AnalysisProtocol.StaticParseDeferredCode);

    private static bool IsWebUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>Asks the live session about a command, or returns null when it has nothing current to say.</summary>
    private async Task<CompletionReply?> LiveCommandAsync(CompletionMode mode, string uri, TextSnapshot document, int offset,
        CompletionRequestKind kind, TimeSpan timeout, CancellationToken obsolete, CancellationToken cancellationToken)
    {
        if (document.Text.Length > CompletionProtocol.MaximumTextLength || offset > document.Text.Length)
            return null;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, obsolete);
        CompletionReply? reply;
        try
        {
            reply = mode.Endpoint is { } endpoint
                ? await TerminalCompletionClient.TryCompleteAsync(endpoint, document.Text, offset, timeout,
                    static _ => Task.CompletedTask, waiting.Token, kind)
                : await isolatedCompletion.TryCompleteAsync(uri, document.Text, offset, waiting.Token, kind);
        }
        catch (OperationCanceledException) when (obsolete.IsCancellationRequested)
        {
            throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
        }
        if (obsolete.IsCancellationRequested)
            throw new LocalRpcException("The document changed.") { ErrorCode = -32801 };
        cancellationToken.ThrowIfCancellationRequested();
        return reply is { Status: CompletionStatus.Ok } && reply.Start >= 0 && reply.Start <= offset && reply.Length >= 0 &&
            reply.Length <= document.Text.Length - reply.Start && ReferenceEquals(mode, Volatile.Read(ref completionMode))
            ? reply : null;
    }

    // A function declared in the document may differ from the session's command of the same name.
    private static bool IsLiveCommand(TextSnapshot document, AnalysisResponse result, CompletionReply reply) =>
        reply.Length > 0 && FindFunctionDeclaration(result, document.Text.Substring(reply.Start, reply.Length)) is null;

    private Hover CommandHover(CompletionReply reply, CommandHelp help, LspRange range)
    {
        var description = reply.Choices is [{ Description: { } text }] ? text : null;
        var origin = help.Module is { Length: > 0 } module ? $"{help.CommandType} from module {module}" : help.CommandType;
        if (!markdownHover)
        {
            var plain = new StringBuilder();
            foreach (var set in help.ParameterSets)
                plain.AppendLine(Syntax(help, set).Label);
            plain.AppendLine().AppendLine(origin);
            foreach (var paragraph in new[] { help.Synopsis, description })
                if (!string.IsNullOrWhiteSpace(paragraph))
                    plain.AppendLine().AppendLine(paragraph.Trim());
            if (help.HelpUri is { } plainUri && IsWebUri(plainUri))
                plain.AppendLine().Append("Online help: ").AppendLine(plainUri);
            return new(new("plaintext", plain.ToString().TrimEnd()), range);
        }

        var markdown = new StringBuilder("```powershell\n");
        foreach (var set in help.ParameterSets)
            markdown.Append(Syntax(help, set).Label.Replace("```", "` ` `", StringComparison.Ordinal)).Append('\n');
        markdown.Append("```\n");
        foreach (var paragraph in new[] { help.Synopsis, description })
            if (!string.IsNullOrWhiteSpace(paragraph))
                markdown.Append('\n').Append(EscapeMarkdown(paragraph.Trim())).Append('\n');
        markdown.Append('\n').Append('*').Append(EscapeMarkdown(origin)).Append("*\n");
        if (help.HelpUri is { } uri && IsWebUri(uri))
            markdown.Append("\n[Online help](").Append(new Uri(uri).AbsoluteUri.Replace("(", "%28", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal))
                .Append(")\n");
        return new(new("markdown", markdown.ToString().TrimEnd()), range);
    }

    private static string EscapeMarkdown(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            if (character is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '<' or '>' or '(' or ')' or '#' or '+' or
                '-' or '!' or '|' or '~' or '&')
                escaped.Append('\\');
            escaped.Append(character);
        }
        return escaped.ToString();
    }

    private static SignatureInformation Syntax(CommandHelp help, CommandParameterSet set)
    {
        var parameters = new SignatureParameter[set.Parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            var parameter = set.Parameters[i];
            var name = $"-{parameter.Name}";
            var piece = parameter.Type == "switch" ? name
                : parameter.Position is null ? $"{name} <{parameter.Type}>" : $"[{name}] <{parameter.Type}>";
            parameters[i] = new(parameter.Mandatory ? piece : $"[{piece}]");
        }
        var label = string.Join(' ', parameters.Select(static parameter => parameter.Label).Prepend(help.Name));
        return new(help.CommonParameters ? label + " [<CommonParameters>]" : label, parameters, help.Synopsis);
    }

    private SignatureHelp? CommandSignatures(CommandHelp help)
    {
        if (help.ParameterSets.Length == 0)
            return null;
        bool Matches(CommandParameterSet set, bool withActive) => help.Bound.Append(withActive ? help.Active : null)
            .All(name => name is null || set.Parameters.Any(parameter => StringComparer.OrdinalIgnoreCase.Equals(parameter.Name, name)));
        int active = -1;
        foreach (bool withActive in new[] { true, false })
        {
            active = Array.FindIndex(help.ParameterSets, set => set.IsDefault && Matches(set, withActive));
            if (active < 0)
                active = Array.FindIndex(help.ParameterSets, set => Matches(set, withActive));
            if (active >= 0)
                break;
        }
        if (active < 0)
            active = Math.Max(0, Array.FindIndex(help.ParameterSets, static set => set.IsDefault));

        var signatures = help.ParameterSets.Select(set => Syntax(help, set)).ToArray();
        var parameters = help.ParameterSets[active].Parameters;
        int parameter = help.Active is { } name
            ? Array.FindIndex(parameters, item => StringComparer.OrdinalIgnoreCase.Equals(item.Name, name)) : -1;
        return new(signatures, parameter >= 0 ? parameter : noActiveSignatureParameter ? null : parameters.Length, active);
    }

    private static string CommandDocumentation(string? existing, CommandHelp help)
    {
        var paragraphs = new List<string>();
        foreach (var paragraph in new[] { help.Synopsis, existing })
            if (!string.IsNullOrWhiteSpace(paragraph) && !paragraphs.Contains(paragraph.Trim(), StringComparer.Ordinal))
                paragraphs.Add(paragraph.Trim());
        paragraphs.Add(string.Join('\n', help.ParameterSets.Select(set => Syntax(help, set).Label)));
        return string.Join("\n\n", paragraphs.Where(static paragraph => paragraph.Length > 0));
    }
}
