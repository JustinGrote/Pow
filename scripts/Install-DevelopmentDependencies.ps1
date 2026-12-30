$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-StrictMode -Version Latest

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
Push-Location -LiteralPath $root
try {
    if ($IsLinux) {
        sudo -A apt-get update
        sudo -A apt-get install -y --no-install-recommends `
            clang dbus-x11 libasound2t64 libcups2t64 libgbm1 libgtk-3-0t64 libnss3 libxkbcommon0 `
            lua-busted python3 xauth xvfb zlib1g-dev
    }

    if (-not (Get-Module -ListAvailable -Name Pester | Where-Object Version -eq '6.3.0')) {
        $modules = if ($IsWindows) {
            Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'PowerShell/Modules'
        } else {
            Join-Path $HOME '.local/share/powershell/Modules'
        }
        $destination = Join-Path $modules 'Pester/6.3.0'
        if (Test-Path -LiteralPath $destination) {
            throw "Pester 6.3.0 exists at $destination but is not available on PSModulePath."
        }

        $scratch = [IO.Directory]::CreateDirectory((Join-Path $root "artifacts/temp/$([guid]::NewGuid().ToString('N'))"))
        try {
            $package = Join-Path $scratch.FullName 'pester.nupkg'
            $extracted = Join-Path $scratch.FullName 'Pester'
            Invoke-WebRequest https://cdn.powershellgallery.com/packages/pester.6.3.0.nupkg -OutFile $package
            [IO.Compression.ZipFile]::ExtractToDirectory($package, $extracted)
            $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination)
            Move-Item -LiteralPath $extracted -Destination $destination
        } finally {
            $scratch.Delete($true)
        }
    }

    Import-Module Pester -RequiredVersion 6.3.0
    bun install --frozen-lockfile --ignore-scripts
    dotnet restore Pow.slnx
    dotnet restore tests/PowerShellLsp.Tests
} finally {
    Pop-Location
}
