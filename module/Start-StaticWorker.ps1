$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# The library path is already absolute; enumerate it without initializing the PowerShell filesystem commands.
$options = [IO.EnumerationOptions]::new()
$options.MatchType = [IO.MatchType]::Win32
$options.MatchCasing = [IO.MatchCasing]::CaseInsensitive
$options.AttributesToSkip = [IO.FileAttributes]::Hidden
$libraries = [IO.Directory]::GetFiles([IO.Path]::Combine($PSScriptRoot, 'lib'), '*.dll', $options)
[Array]::Sort($libraries, [StringComparer]::CurrentCultureIgnoreCase)
if ($libraries.Length -gt 0) {
    Add-Type -LiteralPath $libraries
}
Import-Module -Name ([IO.Path]::Combine($PSScriptRoot, 'PowerShellLsp.psd1')) -Scope Local

$inputStream = [Console]::OpenStandardInput()
$outputStream = [Console]::OpenStandardOutput()
while ($null -ne ($request = [PowerShellLsp.Worker.AnalysisProtocol]::ReceiveRequest($inputStream))) {
    if ($null -ne $request.Formatting) {
        $formatted = [PowerShellLsp.Debugging.PowerShellFormatting]::Format($request.Text, $request.Formatting)
        [PowerShellLsp.Worker.AnalysisProtocol]::SendFormattingResponse($outputStream, $formatted)
        continue
    }
    $response = Get-PowerShellLspAnalysis -Text $request.Text -SymbolsOnly:$request.SymbolsOnly `
        -IncludeOutline:$request.IncludeOutline -IncludeLabels:$request.IncludeLabels
    [PowerShellLsp.Worker.AnalysisProtocol]::SendResponse($outputStream, $response)
}
