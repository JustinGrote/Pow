param(
    [string] $ServerDirectory = (Join-Path $PSScriptRoot '../artifacts/server'),
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/vscode')
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

$extension = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../editors/vscode')).Path
$serverDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ServerDirectory)
$null = [IO.Directory]::CreateDirectory($serverDirectory)
$server = (Resolve-Path -LiteralPath $serverDirectory).Path
$arch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$platform = if ($IsWindows) { 'win32' } elseif ($IsLinux) { 'linux' } elseif ($IsMacOS) { 'darwin' }
if (-not $platform -or $arch -notin 'x64', 'arm64') {
    throw 'Build the VSIX on Linux, macOS, or Windows x64/arm64.'
}
$target = "$platform-$arch"
$nativeHost = if ($IsWindows) { 'powershell-lsp.exe' } else { 'powershell-lsp' }
foreach ($required in $nativeHost, 'module/PowerShellLsp.psd1', 'module/Start-CompletionWorker.ps1',
    'module/Start-TerminalSession.ps1', 'module/lib/DebugWorker.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $server $required) -PathType Leaf)) {
        throw "The published server directory is missing $required. Publish the native host and debug worker first."
    }
}

$manifest = Get-Content -LiteralPath (Join-Path $extension 'package.json') -Raw | ConvertFrom-Json
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$null = [IO.Directory]::CreateDirectory($output)
$vsix = Join-Path $output "$($manifest.name)-$($manifest.version)-$target.vsix"
$packager = Join-Path $extension 'node_modules/@vscode/vsce/vsce'

bun run --cwd $extension build
$staging = [IO.Directory]::CreateTempSubdirectory('powershell-lsp-vsix-')
try {
    $dist = (New-Item -ItemType Directory -Path (Join-Path $staging.FullName 'dist')).FullName
    foreach ($bundle in Get-ChildItem -LiteralPath (Join-Path $extension 'dist') -File) {
        Copy-Item -LiteralPath $bundle.FullName -Destination $dist
    }
    $runtime = (New-Item -ItemType Directory -Path (Join-Path $staging.FullName 'server')).FullName
    Copy-Item -LiteralPath (Join-Path $server $nativeHost), (Join-Path $server 'module') -Destination $runtime -Recurse
    Copy-Item -LiteralPath (Join-Path $extension 'package.json'), (Join-Path $extension 'README.md') -Destination $staging.FullName

    Push-Location -LiteralPath $staging.FullName
    try {
        bun $packager package --no-dependencies --allow-missing-repository --skip-license --target $target --out $vsix
    }
    finally {
        Pop-Location
    }
    Write-Output $vsix
}
finally {
    $staging.Delete($true)
}
