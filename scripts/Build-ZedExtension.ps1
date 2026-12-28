param(
    [string] $OutputPath = (Join-Path $PSScriptRoot '../artifacts/zed-extension')
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

if (-not $IsLinux -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'The Zed package build currently requires Linux x64; the output is portable WebAssembly.'
}

$source = Join-Path $PSScriptRoot '../editors/zed'
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$manifest = Join-Path $source 'extension.toml'
$zedRevision = '3b41dc26161f439597e42a189131869c46775d8c'
$abi = '0.6.0'
$grammarRevision = [regex]::Match((Get-Content -LiteralPath $manifest -Raw), '(?m)^rev = "([a-f0-9]{40})"$').Groups[1].Value
if (-not $grammarRevision) { throw 'The PowerShell grammar must be pinned in extension.toml.' }

$scratch = [IO.Directory]::CreateTempSubdirectory('powershell-lsp-zed-')
try {
    $wit = (New-Item -ItemType Directory -Path (Join-Path $scratch.FullName 'wit')).FullName
    foreach ($interface in 'common', 'context-server', 'dap', 'extension', 'github', 'http-client', 'lsp', 'nodejs', 'platform', 'process', 'slash-command') {
        Invoke-WebRequest "https://raw.githubusercontent.com/zed-industries/zed/$zedRevision/crates/extension_api/wit/since_v$abi/$interface.wit" `
            -OutFile (Join-Path $wit "$interface.wit") -TimeoutSec 60
    }

    $publish = Join-Path $scratch.FullName 'publish'
    dotnet build (Join-Path $source 'PowerShellLsp.Zed.csproj') -c Release "-p:ZedWitDirectory=$wit" "-p:PublishDir=$publish" `
        '-p:ErrorLog=build-errors.sarif%2Cversion=2.1'

    $archive = Join-Path $scratch.FullName 'grammar.tar.gz'
    $grammar = (New-Item -ItemType Directory -Path (Join-Path $scratch.FullName 'grammar')).FullName
    $grammarWasm = Join-Path $scratch.FullName 'powershell.wasm'
    Invoke-WebRequest "https://codeload.github.com/airbus-cert/tree-sitter-powershell/tar.gz/$grammarRevision" `
        -OutFile $archive -TimeoutSec 60
    tar -xzf $archive --strip-components=1 -C $grammar
    $clang = Join-Path $HOME '.wasi-sdk/wasi-sdk-29.0/bin/clang'
    & $clang -nostartfiles -fPIC -shared -O1 '-Wl,--no-entry' '-Wl,--export=tree_sitter_powershell' '-Wl,--max-memory=4294967296' `
        -o $grammarWasm -I (Join-Path $grammar 'src') (Join-Path $grammar 'src/parser.c') (Join-Path $grammar 'src/scanner.c')

    $null = New-Item -ItemType Directory -Force -Path (Join-Path $output 'grammars')
    Copy-Item -LiteralPath $manifest, (Join-Path $source 'languages'), (Join-Path $source 'debug_adapter_schemas') `
        -Destination $output -Recurse -Force
    Copy-Item -LiteralPath $grammarWasm -Destination (Join-Path $output 'grammars/powershell.wasm') -Force
    Copy-Item -LiteralPath (Join-Path $grammar 'LICENSE') -Destination (Join-Path $output 'grammars/LICENSE-powershell') -Force

    $version = [version] $abi
    $name = [Text.Encoding]::ASCII.GetBytes('zed:api-version')
    $section = [byte[]] (0, (1 + $name.Length + 6), $name.Length) + $name +
        [byte[]] (0, $version.Major, 0, $version.Minor, 0, $version.Build)
    [IO.File]::WriteAllBytes((Join-Path $output 'extension.wasm'),
        [IO.File]::ReadAllBytes((Join-Path $publish 'PowerShellLsp.Zed.wasm')) + $section)
    Write-Output $output
}
finally {
    $scratch.Delete($true)
}
