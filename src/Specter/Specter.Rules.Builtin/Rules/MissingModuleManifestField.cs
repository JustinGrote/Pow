using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management.Automation.Language;
using Specter.Rules;
using Specter.Tools;

namespace Specter.Rules.Builtin.Rules
{
    [IdempotentRule]
    [ThreadsafeRule]
    [Rule("MissingModuleManifestField", typeof(Strings), nameof(Strings.MissingModuleManifestFieldDescription))]
    internal class MissingModuleManifestField : ScriptRule
    {
        private static readonly RequiredField[] s_requiredFields = new[]
        {
            new RequiredField(
                name: "ModuleVersion",
                comment: "# Version number of this module.",
                defaultValue: "'1.0.0.0'"),
        };

        internal MissingModuleManifestField(RuleInfo ruleInfo)
            : base(ruleInfo)
        {
        }

        public override IEnumerable<ScriptDiagnostic> AnalyzeScript(Ast ast, IReadOnlyList<Token> tokens, string? scriptPath)
        {
            if (ast is null)
            {
                throw new ArgumentNullException(nameof(ast));
            }

            if (scriptPath is null || !AstExtensions.IsModuleManifest(scriptPath))
            {
                yield break;
            }

            HashtableAst hashtable = ast
                .FindAll(static node => node is HashtableAst, searchNestedScriptBlocks: false)
                .OfType<HashtableAst>()
                .FirstOrDefault()!;

            if (hashtable is null)
            {
                yield break;
            }

            var presentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in hashtable.KeyValuePairs)
            {
                if (kvp.Item1 is StringConstantExpressionAst keyAst)
                {
                    presentKeys.Add(keyAst.Value);
                }
            }

            if (!LooksLikeModuleManifest(presentKeys))
            {
                yield break;
            }

            foreach (RequiredField required in s_requiredFields)
            {
                if (presentKeys.Contains(required.Name))
                {
                    continue;
                }

                string message = string.Format(
                    CultureInfo.CurrentCulture,
                    "The member '{0}' is not present in the module manifest.",
                    required.Name);

                var correction = BuildInsertionCorrection(hashtable, required);

                yield return CreateDiagnostic(
                    message,
                    hashtable,
                    correction is not null ? new[] { correction } : (IReadOnlyList<Correction>?)null);
            }
        }

        private static Correction? BuildInsertionCorrection(HashtableAst hashtable, RequiredField required)
        {
            if (hashtable.Extent.StartScriptPosition.GetFullScript() is not { } scriptText)
                return null;

            string nl = Environment.NewLine;
            string correctionText = nl + required.Comment + nl + required.Name + " = " + required.DefaultValue + nl;
            string description = string.Format(
                CultureInfo.CurrentCulture,
                Strings.MissingModuleManifestFieldCorrectionDescription,
                required.Name,
                required.DefaultValue);

            int offset = hashtable.Extent.StartOffset + hashtable.Extent.Text.IndexOf('{') + 1;
            var insertExtent = ScriptExtent.FromOffsets(scriptText, hashtable.Extent.File, offset, offset);

            return new Correction(insertExtent, correctionText, description);
        }

        private static bool LooksLikeModuleManifest(HashSet<string> keys)
        {
            return keys.Contains("GUID")
                || keys.Contains("Author")
                || keys.Contains("RootModule")
                || keys.Contains("ModuleToProcess")
                || keys.Contains("ModuleVersion");
        }

        private readonly struct RequiredField
        {
            public readonly string Name;
            public readonly string Comment;
            public readonly string DefaultValue;

            internal RequiredField(string name, string comment, string defaultValue)
            {
                Name = name;
                Comment = comment;
                DefaultValue = defaultValue;
            }
        }
    }
}
