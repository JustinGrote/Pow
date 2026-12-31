param(
    [Parameter(Mandatory)]
    [string] $RunId,

    [Parameter(Mandatory)]
    [string] $Repository,

    [Parameter(Mandatory)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$null = New-Item -ItemType Directory -Force -Path $OutputDirectory
$artifactRows = @(& gh api --paginate "repos/$Repository/actions/runs/$RunId/artifacts" --jq '.artifacts[] | select(.name | startswith("pow-")) | select(.name | endswith(".vsix")) | [.id, .name, .digest] | @tsv')
if ($LASTEXITCODE -ne 0) {
    throw 'Failed to list VSIX artifacts for the workflow run.'
}

foreach ($row in $artifactRows) {
    $fields = $row -split "`t", 3
    if ($fields.Count -ne 3) {
        throw "Unexpected VSIX artifact metadata: $row"
    }

    $artifactId = $fields[0]
    $artifactName = $fields[1]
    $expectedDigest = $fields[2].Substring('sha256:'.Length).ToLowerInvariant()
    $outputPath = Join-Path $OutputDirectory $artifactName

    & gh api "repos/$Repository/actions/artifacts/$artifactId/zip" > $outputPath
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to download VSIX artifact $artifactName."
    }

    $actualDigest = (Get-FileHash -LiteralPath $outputPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualDigest -ne $expectedDigest) {
        throw "Downloaded VSIX artifact $artifactName has SHA256 $actualDigest, expected $expectedDigest."
    }
}

$vsix = @(Get-ChildItem -LiteralPath $OutputDirectory -Filter '*.vsix' -File -Recurse)
if ($vsix.Count -ne 6) {
    throw "Expected 6 raw VSIX artifacts, found $($vsix.Count)."
}
