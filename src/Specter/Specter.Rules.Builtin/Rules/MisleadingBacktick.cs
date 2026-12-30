using System;
using System.Collections.Generic;
using System.Management.Automation.Language;
using System.Text.RegularExpressions;
using Specter.Rules;

namespace Specter.Rules.Builtin.Rules
{
    [IdempotentRule]
    [ThreadsafeRule]
    [Rule("MisleadingBacktick", typeof(Strings), nameof(Strings.MisleadingBacktickDescription))]
    internal class MisleadingBacktick : ScriptRule
    {
        private static readonly Regex s_trailingEscapedWhitespace = new Regex(@"`(\s+)$", RegexOptions.Compiled);

        internal MisleadingBacktick(RuleInfo ruleInfo)
            : base(ruleInfo)
        {
        }

        public override IEnumerable<ScriptDiagnostic> AnalyzeScript(Ast ast, IReadOnlyList<Token> tokens, string? scriptPath)
        {
            if (ast is null)
            {
                throw new ArgumentNullException(nameof(ast));
            }

            string text = ast.Extent.Text;
            string[] lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            int nextLineOffset = 0;
            int tokenIndex = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int lineOffset = nextLineOffset;
                nextLineOffset += line.Length;
                if (nextLineOffset < text.Length &&
                    text[nextLineOffset++] == '\r' && nextLineOffset < text.Length && text[nextLineOffset] == '\n')
                    nextLineOffset++;

                Match match = s_trailingEscapedWhitespace.Match(line);
                if (!match.Success)
                    continue;

                int backtick = ast.Extent.StartOffset + lineOffset + match.Index;
                while (tokenIndex < tokens.Count && tokens[tokenIndex].Extent.EndOffset <= backtick)
                    tokenIndex++;
                if (tokenIndex < tokens.Count && tokens[tokenIndex].Extent.StartOffset <= backtick &&
                    tokens[tokenIndex].Kind is TokenKind.Comment or TokenKind.StringLiteral or TokenKind.StringExpandable
                        or TokenKind.HereStringLiteral or TokenKind.HereStringExpandable)
                    continue;

                Group whitespaceGroup = match.Groups[1];
                int startOffset = backtick + 1;
                int lineNumber = ast.Extent.StartLineNumber + i;
                var extent = new ScriptExtent(whitespaceGroup.Value,
                    new ScriptPosition(text, scriptPath, line, startOffset, lineNumber, whitespaceGroup.Index + 1),
                    new ScriptPosition(text, scriptPath, line, startOffset + whitespaceGroup.Length, lineNumber, line.Length + 1));
                var correction = new Correction(extent, string.Empty, Strings.MisleadingBacktickError);

                yield return CreateDiagnostic(Strings.MisleadingBacktickError, extent, new[] { correction });
            }
        }
    }
}
