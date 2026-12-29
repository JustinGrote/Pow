@{
    RootModule = 'lib/Pow.Module.dll'
    ModuleVersion = '0.1.0'
    GUID = 'b3a5cc8d-d4bb-4a29-a7f9-568397b20d65'
    PowerShellVersion = '7.4'
    FunctionsToExport = @()
    CmdletsToExport = @('Get-PowAnalysis', 'Start-StaticWorker', 'Start-DebugWorker', 'Start-CompletionWorker', 'Start-RuleWorker', 'Start-TerminalSession')
    VariablesToExport = @()
    AliasesToExport = @()
}
