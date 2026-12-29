# Vendored Specter

This folder contains the .NET libraries of [Specter](https://github.com/rjmholt/Specter), a PowerShell linting and analysis library by Robert Holt, copied from commit `c3a63dc`. Specter is licensed under the [MIT license](LICENSE).

Only `Specter.Api`, `Specter`, and `Specter.Rules.Builtin` are included. The Specter PowerShell module, server mode, legacy compatibility layer, settings files, and build scripts are not.

## Local changes

- The projects target `net8.0` and reference `System.Management.Automation` 7.4 for compilation only. Newtonsoft.Json is 13.0.4 to match the rest of the solution.
- `RequiresRunspaceAttribute` marks rules that need a PowerShell runspace. `RuleInfo.RequiresRunspace` is true for marked rules and for PowerShell module rules.
- `ScriptAnalyzerBuilder.WithRunspaceRuleSelection` selects all rules, only runspace-free rules, or only runspace-required rules. Runspace-free selection does not create the PowerShell module rule provider.
- PowerShell module rule info is created through `RuleInfo.CreateForPowerShellFunction` instead of private-constructor reflection, so it works under trimming.
- The constrained rule runspace pool no longer passes a null host, which PowerShell 7.4 rejects.
- Single-file warnings are suppressed where Specter falls back from an empty assembly location.
