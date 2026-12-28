$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

Import-Module -Name (Join-Path $PSScriptRoot 'PowerShellLsp.psd1') -Scope Local
Start-PowerShellLspCompletionWorker
