using Nerdbank.MessagePack;
using PolyType;

namespace PowerShellLsp.Worker;

[GenerateShape]
public sealed partial record RuleRequest(int Version, string Text, string? Path, string[] RulePaths,
    SpecterOptions? Configuration = null);

[GenerateShape]
public sealed partial record RuleReply(int Version, RuleFinding[] Findings, string? Error = null);

/// <summary>A rule result with UTF-16 offsets and an LSP severity (1 error, 2 warning, 3 information).</summary>
public sealed record RuleFinding(int Start, int End, string Code, string Message, int Severity,
    RuleAstReference? AstNode, RuleCorrection[] Corrections);

public sealed record RuleAstReference(int Start, int End, string Kind);
public sealed record RuleCorrection(int Start, int End, string NewText, string Title, string? SnippetText = null);

public static class RuleProtocol
{
    public const int Version = 5;
    public const int MaximumRulePaths = 64;
    public const int MaximumFindings = 4096;
    public const int MaximumCodeLength = 512;
    public const int MaximumMessageLength = 8192;
    public const int CorrectionPayloadBudget = 256 * 1024;
    private static readonly MessagePackSerializer Serializer = new();

    public static Task SendAsync(Stream stream, RuleRequest request, CancellationToken token) =>
        AnalysisProtocol.WriteFrameAsync(stream, Serializer.Serialize(request), token);

    public static Task SendAsync(Stream stream, RuleReply reply, CancellationToken token) =>
        AnalysisProtocol.WriteFrameAsync(stream, Serializer.Serialize(reply), token);

    public static RuleRequest? ReadRequest(Stream stream)
    {
        if (AnalysisProtocol.ReadFrameAsync(stream, default).GetAwaiter().GetResult() is not { } frame)
            return null;
        var request = Serializer.Deserialize<RuleRequest>(frame);
        if (request is not { Version: Version, Text.Length: <= AnalysisProtocol.MaximumTextLength, RulePaths.Length: <= MaximumRulePaths } ||
            request.Path is { Length: > 32_767 } || request.RulePaths.Any(static path => path is not { Length: > 0 and <= 32_767 }))
            throw new InvalidDataException("Invalid PowerShell rule request.");
        AnalysisProtocol.ValidateConfiguration(request.Configuration);
        return request;
    }

    public static async Task<RuleReply> ReceiveReplyAsync(Stream stream, CancellationToken token)
    {
        var frame = await AnalysisProtocol.ReadFrameAsync(stream, token)
            ?? throw new EndOfStreamException("No PowerShell rule response was received.");
        var reply = Serializer.Deserialize<RuleReply>(frame);
        if (reply is not { Version: Version, Findings.Length: <= MaximumFindings } || reply.Error is { Length: > MaximumMessageLength } ||
            reply.Findings.Any(static item => item is not { Code.Length: > 0 and <= MaximumCodeLength, Message.Length: <= MaximumMessageLength, Severity: >= 1 and <= 4, Corrections: not null } ||
                !ValidRange(item.Start, item.End) ||
                item.AstNode is { } node && (!ValidRange(node.Start, node.End) || node.Kind is not { Length: > 0 and <= MaximumCodeLength }) ||
                item.Corrections.Any(static edit => edit is not { NewText.Length: <= CorrectionPayloadBudget, Title.Length: > 0 and <= MaximumMessageLength } ||
                    edit.SnippetText is { Length: > CorrectionPayloadBudget } || !ValidRange(edit.Start, edit.End))))
            throw new InvalidDataException("Invalid PowerShell rule response.");
        return reply;
    }

    private static bool ValidRange(int start, int end) => start >= 0 && end >= start && end <= AnalysisProtocol.MaximumTextLength;
}
