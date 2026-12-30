param(
    [ValidateSet('Server', 'VSCode')]
    [string] $Suite = 'Server',
    [string] $Filter,
    [string] $CodeVersion,
    [ValidateSet('trusted', 'restricted', 'workspace-diagnostics')]
    [string] $Label
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

if (($Filter -and $Suite -ne 'Server') -or ($CodeVersion -and $Suite -ne 'VSCode') -or ($Label -and $Suite -ne 'VSCode')) {
    throw 'Use -Filter with the Server suite and -CodeVersion or -Label with the VSCode suite.'
}

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$hostName = if ($IsWindows) { 'pow.exe' } else { 'pow' }
$server = Join-Path $root "artifacts/server/$hostName"
$sarif = '-p:ErrorLog=build-errors.sarif%2Cversion=2.1'
$headless = $IsLinux -and -not $env:DISPLAY -and -not $env:WAYLAND_DISPLAY
$originalDirectory = [Environment]::CurrentDirectory
$originalEnv = @{}
foreach ($name in 'POW_SERVER', 'POW_TEST_SERVER', 'XDG_RUNTIME_DIR', 'TMPDIR', 'TMP', 'TEMP') {
    $originalEnv[$name] = [Environment]::GetEnvironmentVariable($name)
}

Push-Location -LiteralPath $root
try {
    [Environment]::CurrentDirectory = $root
    if ($Suite -eq 'Server') {
        dotnet publish src/PowerShellLsp -c Release -o artifacts/server $sarif
        dotnet publish src/Pow -c Release -o artifacts/server/module/lib $sarif
        # Restore before changing temp paths so NuGet can coordinate its shared package cache.
        dotnet restore tests/PowerShellLsp.Tests
    } elseif ($env:POW_TEST_VSIX) {
        if ($env:POW_SERVER) {
            throw 'Unset POW_SERVER when testing the installed VSIX.'
        }
    } else {
        $env:POW_SERVER = (Resolve-Path -LiteralPath $server).Path
        bun run --cwd editors/vscode build
    }

    $scratch = [IO.Directory]::CreateDirectory((Join-Path $root "artifacts/temp/$([guid]::NewGuid().ToString('N').Substring(0, 12))"))
    try {
        $testTemp = $scratch.FullName
        if ($IsLinux) {
            chmod 700 $scratch.FullName
            # .NET named pipes and Electron sockets have short Unix path limits.
            $testTemp = "/proc/$PID/cwd/artifacts/temp/$($scratch.Name)"
            if ($Suite -eq 'VSCode' -and $headless) {
                $env:XDG_RUNTIME_DIR = $testTemp
            }
        }
        # macOS has no short /proc alias; leave its system temp in place for named pipes.
        if (-not $IsMacOS) {
            $env:TMPDIR = $env:TMP = $env:TEMP = $testTemp
        }

        if ($Suite -eq 'Server') {
            $env:POW_TEST_SERVER = $server
            $testArgs = if ($Filter) { '--filter', $Filter }
            dotnet test tests/PowerShellLsp.Tests --no-restore $sarif @testArgs
            if (-not $Filter) {
                # Named pipes cache their temp directory, so start PowerShell after setting TMPDIR.
                & (Get-Process -Id $PID).Path -NoProfile -Command {
                    Import-Module Pester -RequiredVersion 6.3.0 -ErrorAction Stop
                    Invoke-Pester -Configuration @{ Run = @{ Path = './tests/PowerShellLsp.Module.Tests.ps1'; Exit = $true } }
                }
            }
        } else {
            $diagnosticsFixture = Join-Path $root 'artifacts/vscode-workspace-diagnostics-fixture'
            if ($env:POW_TEST_REPORT_DIR) {
                [IO.Directory]::CreateDirectory($env:POW_TEST_REPORT_DIR)
            }
            if (Test-Path -LiteralPath $diagnosticsFixture) {
                Remove-Item -LiteralPath $diagnosticsFixture -Recurse -Force
            }
            $null = [IO.Directory]::CreateDirectory($diagnosticsFixture)
            $testArgs = if ($CodeVersion) { '--code-version', $CodeVersion }
            if ($Label) {
                $testArgs += '--label', $Label
            }
            try {
                if ($headless) {
                    dbus-run-session -- xvfb-run -a bun run --cwd editors/vscode test:acceptance @testArgs
                } else {
                    bun run --cwd editors/vscode test:acceptance @testArgs
                }
            } finally {
                if (Test-Path -LiteralPath $diagnosticsFixture) {
                    Remove-Item -LiteralPath $diagnosticsFixture -Recurse -Force
                }
            }
        }
    } finally {
        $scratch.Delete($true)
    }
} finally {
    foreach ($name in $originalEnv.Keys) {
        [Environment]::SetEnvironmentVariable($name, $originalEnv[$name])
    }
    [Environment]::CurrentDirectory = $originalDirectory
    Pop-Location
}
