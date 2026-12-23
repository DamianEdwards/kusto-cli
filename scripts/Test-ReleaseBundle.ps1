# Validates that merge-release-bundle.cs and update-release-bundle-metadata.cs
# carry every payload archive and every separately published debug symbols
# archive into checksums.txt and release-metadata.json, including after the
# Windows archives are re-signed and the bundle metadata is regenerated.

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$version = '1.2.3'
$sourceCommit = '0123456789abcdef0123456789abcdef01234567'
$runtimeIdentifiers = @('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')

function Get-ArchiveExtension
{
    param([Parameter(Mandatory)][string]$RuntimeIdentifier)

    return $(if ($RuntimeIdentifier -like 'win-*') { 'zip' } else { 'tar.gz' })
}

function Get-Sha256
{
    param([Parameter(Mandatory)][string]$Path)

    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-SameItems
{
    param(
        [Parameter(Mandatory)][string]$Description,
        [string[]]$Expected,
        [string[]]$Actual
    )

    $expectedText = (@($Expected | Where-Object { $_ }) | Sort-Object) -join ', '
    $actualText = (@($Actual | Where-Object { $_ }) | Sort-Object) -join ', '
    if ($expectedText -ne $actualText)
    {
        throw "$Description expected '$expectedText' but found '$actualText'."
    }
}

function Invoke-BundleScript
{
    param(
        [Parameter(Mandatory)][string]$ScriptName,
        [Parameter(Mandatory)][string[]]$Arguments
    )

    & dotnet (Join-Path $PSScriptRoot $ScriptName) -- @Arguments
    if ($LASTEXITCODE -ne 0)
    {
        throw "$ScriptName exited with code $LASTEXITCODE."
    }
}

function Assert-Bundle
{
    param([Parameter(Mandatory)][string]$Directory)

    $payloadNames = @($runtimeIdentifiers | ForEach-Object { "kusto-$_." + (Get-ArchiveExtension $_) })
    $symbolsNames = @($runtimeIdentifiers | ForEach-Object { "kusto-$_-symbols." + (Get-ArchiveExtension $_) })

    $checksums = @{}
    foreach ($line in Get-Content -LiteralPath (Join-Path $Directory 'checksums.txt'))
    {
        $hash, $name = $line -split '  ', 2
        if ($hash -ne (Get-Sha256 (Join-Path $Directory $name)))
        {
            throw "checksums.txt has a stale SHA256 for '$name'."
        }
        $checksums[$name] = $hash
    }
    Assert-SameItems 'checksums.txt' ($payloadNames + $symbolsNames) @($checksums.Keys)

    $metadata = Get-Content -LiteralPath (Join-Path $Directory 'release-metadata.json') -Raw | ConvertFrom-Json
    if ($metadata.version -ne $version -or $metadata.sourceCommit -ne $sourceCommit)
    {
        throw "release-metadata.json identifies '$($metadata.version)' at '$($metadata.sourceCommit)'."
    }

    Assert-SameItems 'release-metadata.json assets' $payloadNames @($metadata.assets | ForEach-Object { $_.name })
    Assert-SameItems 'release-metadata.json windowsAssets' @('kusto-win-x64.zip', 'kusto-win-arm64.zip') @($metadata.windowsAssets | ForEach-Object { $_.name })
    Assert-SameItems 'release-metadata.json symbols' $symbolsNames @($metadata.symbols | ForEach-Object { $_.name })
    foreach ($entry in @($metadata.assets) + @($metadata.symbols))
    {
        if ($entry.sha256 -ne $checksums[$entry.name])
        {
            throw "release-metadata.json SHA256 for '$($entry.name)' does not match checksums.txt."
        }
    }
    foreach ($symbols in $metadata.symbols)
    {
        if ($symbols.name -ne "kusto-$($symbols.runtimeIdentifier)-symbols." + (Get-ArchiveExtension $symbols.runtimeIdentifier))
        {
            throw "Symbols asset '$($symbols.name)' is attributed to '$($symbols.runtimeIdentifier)'."
        }
    }
}

$root = Join-Path ([System.IO.Path]::GetTempPath()) ("kusto-release-bundle-test-" + [System.Guid]::NewGuid().ToString('N'))
try
{
    $inputDirectory = Join-Path $root 'input'
    $bundleDirectory = Join-Path $root 'bundle'

    foreach ($rid in $runtimeIdentifiers)
    {
        # Each publish job uploads its own artifact; downloading them nests files in per-artifact directories.
        $artifactDirectory = Join-Path $inputDirectory $rid
        New-Item -ItemType Directory -Path $artifactDirectory -Force | Out-Null

        $platform, $architecture = $rid.Split('-', 2)
        $fileType = Get-ArchiveExtension $rid
        $assetName = "kusto-$rid.$fileType"
        Set-Content -LiteralPath (Join-Path $artifactDirectory $assetName) -Value "payload $rid" -NoNewline

        $symbolsAssetName = "kusto-$rid-symbols.$fileType"
        Set-Content -LiteralPath (Join-Path $artifactDirectory $symbolsAssetName) -Value "symbols $rid" -NoNewline
        $symbolsSha256 = Get-Sha256 (Join-Path $artifactDirectory $symbolsAssetName)

        [ordered]@{
            version = $version
            runtimeIdentifier = $rid
            platform = $platform
            architecture = $architecture
            assetName = $assetName
            fileType = $fileType
            commandName = 'kusto'
            sha256 = Get-Sha256 (Join-Path $artifactDirectory $assetName)
            sourceCommit = $sourceCommit
            symbolsAssetName = $symbolsAssetName
            symbolsSha256 = $symbolsSha256
        } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $artifactDirectory "kusto-$rid.json")
    }

    Invoke-BundleScript 'merge-release-bundle.cs' @(
        '--input-directory', $inputDirectory,
        '--output-directory', $bundleDirectory,
        '--release-version', $version,
        '--source-commit', $sourceCommit)
    Assert-Bundle $bundleDirectory
    Write-Host 'merge-release-bundle.cs carries payload and symbols archives.' -ForegroundColor Green

    # Signing replaces the Windows archives, so the release regenerates checksums and metadata from the bundle.
    foreach ($rid in @('win-x64', 'win-arm64'))
    {
        Set-Content -LiteralPath (Join-Path $bundleDirectory "kusto-$rid.zip") -Value "signed payload $rid" -NoNewline
    }
    Invoke-BundleScript 'update-release-bundle-metadata.cs' @('--bundle-directory', $bundleDirectory)
    Assert-Bundle $bundleDirectory
    Write-Host 'update-release-bundle-metadata.cs keeps symbols archives after re-signing.' -ForegroundColor Green
}
finally
{
    if (Test-Path -LiteralPath $root)
    {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
