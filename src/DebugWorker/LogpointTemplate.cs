using System.Management.Automation.Language;
using System.Text;
using PowerShellLsp.Worker;

namespace PowerShellLsp.Debugging;

internal static class LogpointTemplate
{
    // Braces are delimiters even inside PowerShell strings. Use {{ and }} for literal braces outside expressions.
    internal static string Compile(string message)
    {
        if (message.Length > DebugProtocol.MaximumLogMessageLength)
            throw new InvalidDataException($"A logpoint message may contain up to {DebugProtocol.MaximumLogMessageLength} characters.");

        var result = new StringBuilder("[string]::Concat([string[]]@(\n");
        var literal = new StringBuilder();

        void FlushLiteral()
        {
            if (literal.Length == 0)
                return;
            result.Append('\'').Append(CodeGeneration.EscapeSingleQuotedStringContent(literal.ToString())).AppendLine("'");
            literal.Clear();
        }

        for (int i = 0; i < message.Length; i++)
        {
            var character = message[i];
            if (character is not ('{' or '}'))
            {
                literal.Append(character);
                continue;
            }
            if (i + 1 < message.Length && message[i + 1] == character)
            {
                literal.Append(character);
                i++;
                continue;
            }
            int end = message.AsSpan(i + 1).IndexOfAny('{', '}');
            if (character != '{' || end < 0 || message[i + 1 + end] != '}')
                throw new InvalidDataException("Logpoints require non-nested {expression} placeholders. Use {{ and }} for literal braces.");

            var expression = message.Substring(i + 1, end).Trim();
            if (DebugSession.ExpressionError(expression, "A logpoint placeholder", out var expressionText) is { } error)
                throw new InvalidDataException(error);
            FlushLiteral();
            result.Append("[PowerShellLsp.Debugging.DebugSession]::FormatLogpointValue((")
                .Append(expressionText).Append("\n))\n");
            i += end + 1;
        }

        FlushLiteral();
        return result.Append("))").ToString();
    }
}
