@{
    RootModule = 'PowerShellLsp.psm1'
    ModuleVersion = '0.1.0'
    GUID = 'b3a5cc8d-d4bb-4a29-a7f9-568397b20d65'
    PowerShellVersion = '7.4'
    FunctionsToExport = @('Get-PowerShellLspAnalysis', 'Start-PowerShellLspDebugWorker', 'Start-PowerShellLspCompletionWorker', 'Start-PowerShellLspTerminalSession')
    CmdletsToExport = @()
    VariablesToExport = @()
    AliasesToExport = @()
}
