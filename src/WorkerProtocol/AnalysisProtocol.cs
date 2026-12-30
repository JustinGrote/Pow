using System.Buffers.Binary;
using Nerdbank.MessagePack;
using PolyType;

namespace PowerShellLsp.Worker;

[GenerateShape]
public sealed partial record AnalysisRequest(int Version, string Text, bool SymbolsOnly = false, FormatOptions? Formatting = null,
    bool IncludeOutline = false, bool IncludeLabels = false, RuleOptions? Rules = null);

/// <summary>Asks for built-in Specter findings instead of analysis; the reply is a <see cref="RuleReply"/>.</summary>
public sealed record RuleOptions(string? Path, SpecterOptions? Configuration = null);

public sealed record SpecterOptions(string? Text, bool Psd, string? Directory, Dictionary<string, string>? EditorConfig);

[GenerateShape]
public sealed partial record FormatResponse(int Version, FormatEdit[] Edits, string? Error = null);

public sealed record FormatOptions(int TabSize, bool InsertSpaces, FormatLineRange[]? Ranges, bool OnType = false,
    string? Path = null, SpecterOptions? Configuration = null, string? Preset = null);
public sealed record FormatLineRange(int First, int Last);
public sealed record FormatEdit(int Start, int End, string NewText);

[GenerateShape]
public sealed partial record AnalysisResponse(
    int Version, ParseDiagnostic[] Diagnostics, FunctionSymbol[] Functions, Fold[] Folds, Highlight[] Highlights,
    FunctionOccurrence[] Occurrences, FileLink[] Links, bool HasDynamicInvocation, TypeAnalysis? TypeInfo,
    CommandReference[]? ExternalCalls, FunctionCall[]? FunctionCalls, ParameterVariableUse[]? ParameterVariableUses,
    OutlineSymbol[]? Outline = null, VariableAnalysis? Variables = null, CommandReference[]? CommandCalls = null);

public sealed record ParseDiagnostic(int Start, int End, string Code, string Message);
public sealed record FunctionSymbol(int Start, int End, string Name, int? NameStart = null, int? NameEnd = null,
    bool IsMember = false);
public sealed record Fold(int Start, int End);
public sealed record Highlight(int Start, int End, HighlightKind Kind);
public sealed record FunctionOccurrence(int Start, int End, string Name, bool Declaration,
    string[]? Parameters = null, NamedArgument[]? NamedArguments = null, PositionalHint[]? PositionalHints = null,
    ParameterExtent[]? ParameterExtents = null, bool HasSplat = false);
public readonly record struct ParameterExtent(int Start, int End);
public readonly record struct ParameterVariableUse(int Start, int End, ParameterExtent Declaration);
public sealed record NamedArgument(int Start, int End, string Name);
public sealed record PositionalHint(int Start, string Name, int End, int ParameterIndex);
public sealed record FileLink(int Start, int End, string RelativePath, int? DotSourceStart = null);
public sealed record CommandReference(int Start, int End, string Name);
public sealed record FunctionCall(int Start, int End, string Caller, string Callee);
public sealed record TypeAnalysis(TypeSymbol[] Definitions, TypeReference[] References);
public sealed record TypeSymbol(int Start, int End, int NameStart, int NameEnd, string Name, bool IsEnum, string? BaseName,
    TypeMemberSymbol[]? Members = null);
public sealed record TypeMemberSymbol(int Start, int End, int NameStart, int NameEnd, string Name, TypeMemberKind Kind);
public sealed record TypeReference(int Start, int End, string Name);
/// <summary>An outline-only symbol: a script-scope variable assignment or a data-file hashtable key.</summary>
public sealed record OutlineSymbol(int Start, int End, int NameStart, int NameEnd, string Name, OutlineSymbolKind Kind);

/// <summary>
/// Scope-resolved variable occurrences sorted by start offset. Each occurrence names a binding; a binding's
/// <see cref="VariableBinding.Declaration"/> indexes its first write. <see cref="DynamicNames"/> lists names the
/// document may access dynamically, such as Set-Variable arguments, so rename treats them as taken.
/// </summary>
public sealed record VariableAnalysis(VariableBinding[] Bindings, VariableOccurrence[] Occurrences, string[]? DynamicNames = null);
public sealed record VariableBinding(string Name, int Declaration, bool Renameable, bool Parameter = false);
/// <summary>An occurrence spans the whole reference; the name span is the identifier a rename replaces.</summary>
public readonly record struct VariableOccurrence(int Start, int End, int NameStart, int NameEnd, int Binding,
    VariableOccurrenceKind Kind);

public enum VariableOccurrenceKind { Read, Write, Argument }
public enum TypeMemberKind { Method, Property, Constructor, EnumMember }
public enum OutlineSymbolKind { Variable, DataKey }

public enum HighlightKind
{
    Comment,
    Keyword,
    String,
    Number,
    Operator,
    Variable,
    Type,
    Function,
    Label,
}

public static class AnalysisProtocol
{
    public const int Version = 26;
    public const string StaticParseDeferredCode = "PowerShellLspStaticParseDeferred";
    public const int MaximumTextLength = 1_000_000;
    public const int MaximumFormatEdits = 4096;
    public const int MaximumParameterVariableUses = 4096;
    public const int MaximumOutlineSymbols = 4096;
    public const int MaximumVariableOccurrences = 16384;
    public const int MaximumDynamicVariableNames = 1024;
    public const int MaximumCommandCalls = 4096;
    private const int MaximumFrameLength = 8 * 1024 * 1024;
    private static readonly MessagePackSerializer Serializer = new();

    public static async Task SendRequestAsync(Stream stream, string text, CancellationToken cancellationToken,
        bool symbolsOnly = false, bool includeOutline = false, bool includeLabels = false)
    {
        await WriteFrameAsync(stream, Serializer.Serialize(new AnalysisRequest(Version, text, symbolsOnly,
            IncludeOutline: includeOutline, IncludeLabels: includeLabels)), cancellationToken);
    }

    public static async Task<AnalysisResponse> ReceiveResponseAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] frame = await ReadFrameAsync(stream, cancellationToken)
            ?? throw new EndOfStreamException("The PowerShell analysis worker exited without a response.");
        AnalysisResponse? response = Serializer.Deserialize<AnalysisResponse>(frame);
        if (response is not { Version: Version, Diagnostics: not null, Functions: not null, Folds: not null,
                              Highlights: not null, Occurrences: not null, Links: not null } ||
            response.TypeInfo is { Definitions: null } or { References: null } ||
            response.ParameterVariableUses is { Length: > MaximumParameterVariableUses } ||
            response.CommandCalls is { Length: > MaximumCommandCalls } ||
            response.Outline is { Length: > MaximumOutlineSymbols } ||
            response.Outline?.Any(static symbol => symbol is null || string.IsNullOrEmpty(symbol.Name) ||
                !Enum.IsDefined(symbol.Kind) || symbol.Start < 0 || symbol.Start > symbol.NameStart || symbol.NameStart > symbol.NameEnd ||
                symbol.NameEnd > symbol.End) == true ||
            response.Variables is { } variables && !IsValid(variables))
            throw new InvalidDataException("Invalid PowerShell analysis response.");

        return response;
    }

    private static bool IsValid(VariableAnalysis variables)
    {
        if (variables is not { Bindings: { Length: <= MaximumVariableOccurrences } bindings,
                Occurrences: { Length: <= MaximumVariableOccurrences } occurrences } ||
            variables.DynamicNames is { Length: > MaximumDynamicVariableNames } ||
            variables.DynamicNames?.Any(static name => string.IsNullOrEmpty(name)) == true)
            return false;

        int previousEnd = 0;
        foreach (var occurrence in occurrences)
        {
            if (occurrence.Start < previousEnd || occurrence.Start > occurrence.NameStart ||
                occurrence.NameStart >= occurrence.NameEnd || occurrence.NameEnd > occurrence.End ||
                (uint)occurrence.Binding >= (uint)bindings.Length || !Enum.IsDefined(occurrence.Kind))
                return false;
            previousEnd = occurrence.End;
        }
        for (int index = 0; index < bindings.Length; index++)
        {
            if (bindings[index] is not { Name.Length: > 0 } binding ||
                binding.Declaration != -1 && ((uint)binding.Declaration >= (uint)occurrences.Length ||
                    occurrences[binding.Declaration].Binding != index))
                return false;
        }
        return true;
    }

    /// <summary>Automatic and preference variables that static rename must neither change nor introduce.</summary>
    public static bool IsBuiltInVariable(string name) => BuiltInVariables.Contains(name);

    /// <summary>Common parameter names that a renamed function parameter must not take.</summary>
    public static bool IsCommonParameter(string name) => CommonParameters.Contains(name);

    private static readonly HashSet<string> BuiltInVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "$", "?", "^", "_", "args", "ConfirmPreference", "ConsoleFileName", "DebugPreference", "EnabledExperimentalFeatures",
        "Error", "ErrorActionPreference", "ErrorView", "Event", "EventArgs", "EventSubscriber", "ExecutionContext", "false",
        "foreach", "FormatEnumerationLimit", "HOME", "Host", "InformationPreference", "input", "IsCoreCLR", "IsLinux",
        "IsMacOS", "IsWindows", "LASTEXITCODE", "LogCommandHealthEvent", "LogCommandLifecycleEvent", "LogEngineHealthEvent",
        "LogEngineLifecycleEvent", "LogProviderHealthEvent", "LogProviderLifecycleEvent", "Matches", "MaximumHistoryCount",
        "MyInvocation", "NestedPromptLevel", "null", "OFS", "OutputEncoding", "PID", "PROFILE", "ProgressPreference",
        "PSBoundParameters", "PSCmdlet", "PSCommandPath", "PSCulture", "PSDebugContext", "PSDefaultParameterValues",
        "PSEdition", "PSEmailServer", "PSHOME", "PSItem", "PSModuleAutoLoadingPreference", "PSNativeCommandArgumentPassing",
        "PSNativeCommandUseErrorActionPreference", "PSScriptRoot", "PSSenderInfo", "PSSessionApplicationName",
        "PSSessionConfigurationName", "PSSessionOption", "PSStyle", "PSUICulture", "PSVersionTable", "PWD", "Sender",
        "ShellId", "StackTrace", "switch", "this", "Transcript", "true", "VerbosePreference", "WarningPreference",
        "WhatIfPreference",
    };

    private static readonly HashSet<string> CommonParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Confirm", "Debug", "ErrorAction", "ErrorVariable", "InformationAction", "InformationVariable", "OutBuffer",
        "OutVariable", "PipelineVariable", "ProgressAction", "Verbose", "WarningAction", "WarningVariable", "WhatIf",
    };

    public static Task SendFormattingRequestAsync(Stream stream, string text, FormatOptions options,
        CancellationToken cancellationToken) =>
        WriteFrameAsync(stream, Serializer.Serialize(new AnalysisRequest(Version, text, Formatting: options)), cancellationToken);

    public static Task SendRulesRequestAsync(Stream stream, string text, string? path, CancellationToken cancellationToken,
        SpecterOptions? configuration = null) =>
        WriteFrameAsync(stream, Serializer.Serialize(new AnalysisRequest(Version, text, Rules: new(path, configuration))), cancellationToken);

    public static async Task<FormatResponse> ReceiveFormattingResponseAsync(Stream stream, CancellationToken cancellationToken)
    {
        var frame = await ReadFrameAsync(stream, cancellationToken)
            ?? throw new EndOfStreamException("The PowerShell formatting worker exited without a response.");
        var response = Serializer.Deserialize<FormatResponse>(frame);
        return response is { Version: Version, Edits.Length: <= MaximumFormatEdits }
            ? response : throw new InvalidDataException("Invalid PowerShell formatting response.");
    }

    public static AnalysisRequest? ReceiveRequest(Stream stream)
    {
        byte[]? frame = ReadFrameAsync(stream, default).GetAwaiter().GetResult();
        if (frame is null)
            return null;

        AnalysisRequest? request = Serializer.Deserialize<AnalysisRequest>(frame);
        if (request is not { Version: Version, Text.Length: <= MaximumTextLength })
            throw new InvalidDataException("Invalid PowerShell analysis request.");
        if (request.IncludeOutline && (request.SymbolsOnly || request.Formatting is not null))
            throw new InvalidDataException("Invalid PowerShell outline request.");
        if (request.IncludeLabels && (request.SymbolsOnly || request.Formatting is not null))
            throw new InvalidDataException("Invalid PowerShell label request.");
        if (request.Rules is { } rules && (request.SymbolsOnly || request.Formatting is not null ||
            request.IncludeOutline || request.IncludeLabels || rules.Path is { Length: > 32_767 }))
            throw new InvalidDataException("Invalid PowerShell rule request.");
        if (request.Formatting is { } formatting &&
            (request.SymbolsOnly || formatting.TabSize is < 1 or > 16 || formatting.Ranges is { Length: > 64 } ||
             formatting.Path is { Length: > 32_767 } || formatting.Preset is { Length: > 64 } ||
             formatting.Ranges?.Any(static range => range is not { First: >= 0 } || range.Last < range.First) == true ||
             formatting.OnType && (formatting.Ranges is not [{ First: >= 0 } line] || line.First != line.Last)))
            throw new InvalidDataException("Invalid PowerShell formatting request.");
        ValidateConfiguration(request.Rules?.Configuration ?? request.Formatting?.Configuration);

        return request;
    }

    internal static void ValidateConfiguration(SpecterOptions? configuration)
    {
        if (configuration?.Text is { Length: > MaximumTextLength } ||
            configuration?.Directory is { Length: > 32_767 } ||
            configuration?.EditorConfig is { } properties && (properties.Count > 256 ||
                properties.Any(static item => item.Key.Length > 512 || item.Value is not { Length: <= 8192 })))
            throw new InvalidDataException("Invalid Specter configuration.");
    }

    public static void SendResponse(Stream stream, AnalysisResponse response) =>
        WriteFrameAsync(stream, Serializer.Serialize(response), default).GetAwaiter().GetResult();

    public static void SendFormattingResponse(Stream stream, FormatResponse response) =>
        WriteFrameAsync(stream, Serializer.Serialize(response), default).GetAwaiter().GetResult();

    internal static async Task<byte[]?> ReadFrameAsync(
        Stream stream, CancellationToken cancellationToken, int maximumLength = MaximumFrameLength)
    {
        byte[] header = new byte[sizeof(int)];
        if (await stream.ReadAsync(header.AsMemory(0, 1), cancellationToken) == 0)
            return null;

        await stream.ReadExactlyAsync(header.AsMemory(1), cancellationToken);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > maximumLength)
            throw new InvalidDataException($"Invalid worker frame length: {length}.");

        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return payload;
    }

    internal static async Task WriteFrameAsync(
        Stream stream, byte[] payload, CancellationToken cancellationToken, int maximumLength = MaximumFrameLength)
    {
        if (payload.Length == 0 || payload.Length > maximumLength)
            throw new InvalidDataException($"Invalid worker frame length: {payload.Length}.");

        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}
