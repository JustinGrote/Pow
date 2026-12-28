using System.Management.Automation.Language;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

public static class StaticPowerShellParser
{
    public static ParseDiagnostic? TryParse(string text, out ScriptBlockAst? ast, out Token[] tokens, out ParseError[] errors)
    {
        int usingKeyword = text.IndexOf("using", StringComparison.OrdinalIgnoreCase);
        int configuration = text.IndexOf("configuration", StringComparison.OrdinalIgnoreCase);
        // PowerShell's ScanIdentifier matches these contiguous spellings with OrdinalIgnoreCase.
        // Check for their presence anywhere rather than trying to recognize statements, quotation or comments.
        if (usingKeyword >= 0 && (text.Contains("module", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("assembly", StringComparison.OrdinalIgnoreCase)))
            return Defer(usingKeyword, "using".Length, out ast, out tokens, out errors);
        if (configuration >= 0)
            return Defer(configuration, "configuration".Length, out ast, out tokens, out errors);

        ast = Parser.ParseInput(text, out tokens, out errors);
        return null;
    }

    private static ParseDiagnostic Defer(int start, int length, out ScriptBlockAst? ast, out Token[] tokens, out ParseError[] errors)
    {
        ast = null;
        tokens = [];
        errors = [];
        return new(start, start + length, AnalysisProtocol.StaticParseDeferredCode,
            "Static analysis was skipped: this buffer may contain a module, assembly, or DSC configuration directive that PowerShell resolves during parsing.");
    }
}
