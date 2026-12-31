param(
    [datetime] $Date = [datetime]::UtcNow,
    [switch] $Prerelease,
    [switch] $Stable
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if ($Prerelease -and $Stable) {
    throw 'Specify either -Prerelease or -Stable, not both.'
}

$year = $Date.ToUniversalTime().Year
$month = $Date.ToUniversalTime().Month
$tagPattern = '^v(?<year>\d+)\.(?<month>\d+)\.(?<patch>\d+)(?:-beta(?<beta>\d+))?$'

$releaseJson = & gh release list --limit 1000 --exclude-drafts --json tagName
if ($LASTEXITCODE -ne 0) {
    throw 'Failed to list published and prerelease GitHub releases.'
}
$publishedTags = @($releaseJson | ConvertFrom-Json | ForEach-Object { $_.tagName })

$draftJson = & gh release list --limit 1000 --json tagName,isDraft
if ($LASTEXITCODE -ne 0) {
    throw 'Failed to list draft GitHub releases.'
}
$draftTags = @($draftJson | ConvertFrom-Json | Where-Object isDraft | ForEach-Object { $_.tagName })

$patches = @()
$betaVersions = @{}
$stablePatches = @()
foreach ($tag in $publishedTags + $draftTags) {
    $match = [regex]::Match([string] $tag, $tagPattern)
    if (-not $match.Success) {
        continue
    }
    $tagYear = [int] $match.Groups['year'].Value
    $tagMonth = [int] $match.Groups['month'].Value
    if ($tagYear -ne $year -or $tagMonth -ne $month) {
        continue
    }

    $patch = [int] $match.Groups['patch'].Value
    $patches += $patch
    $betaGroup = $match.Groups['beta']
    if ($betaGroup.Success) {
        if (-not $betaVersions.ContainsKey($patch)) {
            $betaVersions[$patch] = @()
        }
        $betaVersions[$patch] += [int] $betaGroup.Value
    } else {
        $stablePatches += $patch
    }
}

$maximumPatch = if ($patches.Count -gt 0) { ($patches | Measure-Object -Maximum).Maximum } else { 0 }
$patch = if ($maximumPatch -gt 0 -and $stablePatches -contains $maximumPatch) {
    $maximumPatch + 1
} elseif ($maximumPatch -gt 0) {
    $maximumPatch
} else {
    1
}
$stableVersion = "$year.$month.$patch"

if ($Stable) {
    Write-Output "v$stableVersion"
    return
}

if (-not $Prerelease) {
    Write-Output "v$stableVersion"
    return
}

$beta = 1
while ($betaVersions.ContainsKey($patch) -and $betaVersions[$patch] -contains $beta) {
    $beta++
}
Write-Output "v$stableVersion-beta$beta"
