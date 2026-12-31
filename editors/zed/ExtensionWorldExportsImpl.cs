using static ExtensionWorld.IExtensionWorldImports;
using Context = ExtensionWorld.wit.Imports.zed.extension.IContextServerImports;
using Labels = ExtensionWorld.wit.Imports.zed.extension.ILspImports;
using Process = ExtensionWorld.wit.Imports.zed.extension.IProcessImports;
using Slash = ExtensionWorld.wit.Imports.zed.extension.ISlashCommandImports;

namespace ExtensionWorld;

internal sealed class ExtensionWorldExportsImpl : IExtensionWorldExports
{
    public static void InitExtension() { }

    public static Process.Command LanguageServerCommand(string languageServerId, Worktree worktree) =>
        new(FindServer(worktree), [], []);

    private static string FindServer(Worktree worktree) =>
        worktree.Which("pow") ?? throw new WitException<string>("Put pow on Zed's PATH.", 0);

    private static WitException<string> Unsupported() => new("Not provided by the PowerShell extension.", 0);

    public static string? LanguageServerInitializationOptions(string id, Worktree worktree) => null;
    public static string? LanguageServerWorkspaceConfiguration(string id, Worktree worktree) => null;
    public static string? LanguageServerAdditionalInitializationOptions(string id, string target, Worktree worktree) => null;
    public static string? LanguageServerAdditionalWorkspaceConfiguration(string id, string target, Worktree worktree) => null;
    public static List<CodeLabel?> LabelsForCompletions(string id, List<Labels.Completion> completions) => [];
    public static List<CodeLabel?> LabelsForSymbols(string id, List<Labels.Symbol> symbols) => [];
    public static List<Slash.SlashCommandArgumentCompletion> CompleteSlashCommandArgument(Slash.SlashCommand command, List<string> args) => throw Unsupported();
    public static Slash.SlashCommandOutput RunSlashCommand(Slash.SlashCommand command, List<string> args, Worktree? worktree) => throw Unsupported();
    public static Process.Command ContextServerCommand(string id, Project project) => throw Unsupported();
    public static Context.ContextServerConfiguration? ContextServerConfiguration(string id, Project project) => null;
    public static List<string> SuggestDocsPackages(string provider) => throw Unsupported();
    public static void IndexDocs(string provider, string package, KeyValueStore database) => throw Unsupported();
}
