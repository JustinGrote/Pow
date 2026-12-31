param(
    [string] $ServerDirectory = (Join-Path $PSScriptRoot '../artifacts/server'),
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/vscode'),
    [string] $Version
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
$nativeHost = if ($IsWindows) { 'pow.exe' } else { 'pow' }
$libraryPrefix = if ($IsWindows) { '' } else { 'lib' }
$libraryExtension = if ($IsWindows) { 'dll' } elseif ($IsMacOS) { 'dylib' } else { 'so' }
$treeSitter = 'tree-sitter', 'tree-sitter-powershell' | ForEach-Object { "$libraryPrefix$_.$libraryExtension" }
foreach ($required in @($nativeHost) + $treeSitter + 'module/Pow.psd1', 'module/lib/DebugWorker.dll', 'module/lib/Pow.Module.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $server $required) -PathType Leaf)) {
        throw "The published server directory is missing $required. Publish the native host and PowerShell module first."
    }
}

$manifest = Get-Content -LiteralPath (Join-Path $extension 'package.json') -Raw | ConvertFrom-Json
$packageVersion = if ($Version) { $Version } else { $manifest.version }
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$null = [IO.Directory]::CreateDirectory($output)
$vsix = Join-Path $output "$($manifest.name)-$packageVersion-$target.vsix"
$packager = Join-Path $extension 'node_modules/@vscode/vsce/vsce'

bun --cwd $extension run build
$staging = [IO.Directory]::CreateTempSubdirectory('pow-vsix-')
try {
    $dist = (New-Item -ItemType Directory -Path (Join-Path $staging.FullName 'dist')).FullName
    foreach ($bundle in Get-ChildItem -LiteralPath (Join-Path $extension 'dist') -File) {
        Copy-Item -LiteralPath $bundle.FullName -Destination $dist
    }
    $runtime = (New-Item -ItemType Directory -Path (Join-Path $staging.FullName 'server')).FullName
    Copy-Item -LiteralPath (Join-Path $server $nativeHost), (Join-Path $server 'ThirdPartyNotices.txt'), (Join-Path $server 'module') -Destination $runtime -Recurse
    Copy-Item -Path (Join-Path $server '*tree-sitter*') -Destination $runtime
    $packagedManifest = Copy-Item -LiteralPath (Join-Path $extension 'package.json') -Destination $staging.FullName -PassThru
    if ($Version) {
        $manifestJson = Get-Content -LiteralPath $packagedManifest.FullName -Raw | ConvertFrom-Json
        $manifestJson.version = $Version
        $manifestJson | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $packagedManifest.FullName -Encoding utf8
    }
    Copy-Item -LiteralPath (Join-Path $extension 'README.md'), (Join-Path $extension 'snippets') -Destination $staging.FullName -Recurse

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
