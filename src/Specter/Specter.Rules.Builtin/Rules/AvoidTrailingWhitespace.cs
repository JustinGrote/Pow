using System;
using System.Collections.Generic;
using System.Management.Automation.Language;
using Specter.Rules.Builtin.Editors;
using Specter.Formatting;
using Specter.Rules;

namespace Specter.Rules.Builtin.Rules
{
    [IdempotentRule]
    [ThreadsafeRule]
    [Rule("AvoidTrailingWhitespace", typeof(Strings), nameof(Strings.AvoidTrailingWhitespaceDescription), Severity = DiagnosticSeverity.Information)]
    internal class AvoidTrailingWhitespace : ScriptRule, IFormattingRule
    {
        internal AvoidTrailingWhitespace(RuleInfo ruleInfo)
            : base(ruleInfo)
        {
        }

        public IScriptEditor CreateEditor() => new AvoidTrailingWhitespaceEditor(new AvoidTrailingWhitespaceEditorConfiguration());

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
                if (nextLineOffset < text.Length)
                {
                    if (text[nextLineOffset++] == '\r' && nextLineOffset < text.Length && text[nextLineOffset] == '\n')
                        nextLineOffset++;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                char lastChar = line[line.Length - 1];
                if (lastChar != ' ' && lastChar != '\t')
                {
                    continue;
                }

                int trailingStart = line.Length - 1;
                while (trailingStart > 0 && (line[trailingStart - 1] == ' ' || line[trailingStart - 1] == '\t'))
                {
                    trailingStart--;
                }

                int lineNumber = ast.Extent.StartLineNumber + i;
                int startColumn = trailingStart + 1;
                int endColumn = line.Length + 1;
                string whitespaceText = line.Substring(trailingStart);
                int startOffset = ast.Extent.StartOffset + lineOffset + trailingStart;
                int endOffset = ast.Extent.StartOffset + lineOffset + line.Length;

                while (tokenIndex < tokens.Count && tokens[tokenIndex].Extent.EndOffset <= startOffset)
                    tokenIndex++;
                // Inside a token or after a backtick, removing spaces can change the script's meaning.
                if ((tokenIndex < tokens.Count && tokens[tokenIndex].Kind != TokenKind.Comment &&
                     tokens[tokenIndex].Extent.StartOffset < endOffset) ||
                    (trailingStart > 0 && line[trailingStart - 1] == '`'))
                    continue;

                var extent = new ScriptExtent(
                    whitespaceText,
                    new ScriptPosition(text, scriptPath, line, startOffset, lineNumber, startColumn),
                    new ScriptPosition(text, scriptPath, line, endOffset, lineNumber, endColumn));

                var correction = new Correction(extent, string.Empty, Strings.AvoidTrailingWhitespaceError);

                yield return CreateDiagnostic(Strings.AvoidTrailingWhitespaceError, extent, new[] { correction });
            }
        }
    }
}
