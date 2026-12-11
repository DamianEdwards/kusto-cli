[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'install\install-kusto-cli.ps1') -NoExecute

function New-TestPayload
{
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][string[]]$Files
    )

    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    foreach ($relativePath in $Files)
    {
        $path = Join-Path $Directory $relativePath
        New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
        Set-Content -LiteralPath $path -Value $relativePath -NoNewline
    }

    $manifestFiles = @($Files | ForEach-Object { $_.Replace('\', '/') })
    [System.Array]::Sort($manifestFiles, [System.StringComparer]::Ordinal)
    [ordered]@{ files = $manifestFiles } |
        ConvertTo-Json -Depth 3 |
        Set-Content -LiteralPath (Join-Path $Directory 'payload-manifest.json')
}

function Assert-FileExists
{
    param([Parameter(Mandatory)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf))
    {
        throw "Expected file '$Path' was not found."
    }
}

function Assert-FileMissing
{
    param([Parameter(Mandatory)][string]$Path)

    if (Test-Path -LiteralPath $Path)
    {
        throw "File '$Path' should have been removed."
    }
}

function Assert-FailsWith
{
    param([string]$Message, [scriptblock]$Action)

    try
    {
        & $Action
    }
    catch
    {
        if (-not $_.Exception.Message.Contains($Message)) { throw }
        return
    }
    throw "Expected failure containing '$Message'."
}

function Test-ArchiveAttestationGate
{
    $Quality = 'Stable'
    $Repository = 'example/kusto'
    $includeBundle = $false
    $acceptAttestation = $false

    function Get-WindowsArchitecture { 'x64' }
    function Get-ReleaseForQuality
    {
        $names = @('kusto-win-x64.zip', 'checksums.txt')
        if ($includeBundle) { $names += 'attestations.jsonl' }
        @{
            name = 'Fixture'
            tag_name = 'v1.0.0'
            assets = @($names | ForEach-Object { @{ name = $_; url = $_ } })
        }
    }
    function Invoke-GitHubAssetDownload { param($Uri, $OutFile) Set-Content -LiteralPath $OutFile -Value $Uri }
    function Assert-WindowsArchiveIntegrity {}
    function Assert-WindowsArchiveAttestation
    {
        param($ArchivePath, $BundlePath, $Repo, $Tag, $Architecture)
        if ($Repo -ne 'example/kusto' -or $Tag -cne 'v1.0.0' -or $Architecture -ne 'x64' -or
            (Get-Content -LiteralPath $ArchivePath) -ne 'kusto-win-x64.zip' -or
            (Get-Content -LiteralPath $BundlePath) -ne 'attestations.jsonl')
        {
            throw 'Unexpected archive attestation inputs.'
        }
        if (-not $acceptAttestation) { throw 'Fixture attestation denied.' }
    }
    function Expand-WindowsReleaseArchive { throw 'Reached extraction.' }

    Assert-FailsWith 'did not include attestations.jsonl' { Invoke-KustoCliInstall }
    $includeBundle = $true
    Assert-FailsWith 'Fixture attestation denied.' { Invoke-KustoCliInstall }
    $acceptAttestation = $true
    Assert-FailsWith 'Reached extraction.' { Invoke-KustoCliInstall }

    $Quality = 'Dev'
    $Force = $true
    $includeBundle = $false
    Assert-FailsWith 'Reached extraction.' { Invoke-KustoCliInstall }
}

$root = Join-Path ([System.IO.Path]::GetTempPath()) ("kusto-installer-contract-" + [guid]::NewGuid().ToString('N'))
$firstPayload = Join-Path $root 'first'
$secondPayload = Join-Path $root 'second'
$installDirectory = Join-Path $root 'install'

try
{
    $firstFiles = @(
        'kusto.exe',
        'libSkiaSharp.dll',
        'msalruntime.dll',
        'LICENSE',
        'obsolete.json'
    )
    New-TestPayload -Directory $firstPayload -Files $firstFiles
    $firstManifest = @(Assert-PayloadManifestMatches -ExtractDirectory $firstPayload)
    Assert-ExtractedPayloadComplete -ExtractDirectory $firstPayload -RequiredFileNames @('kusto.exe', 'payload-manifest.json')

    $executables = @(Get-WindowsExecutablePayloadFiles -PayloadFiles $firstManifest)
    if (Compare-Object @('kusto.exe', 'libSkiaSharp.dll', 'msalruntime.dll') $executables)
    {
        throw "Executable payload discovery did not return every .exe and .dll file."
    }

    Install-KustoPayload `
        -SourceDirectory $firstPayload `
        -InstallDirectory $installDirectory `
        -KnownPayloadFileNames $firstManifest
    Assert-FileExists -Path (Join-Path $installDirectory 'obsolete.json')

    $secondFiles = @(
        'kusto.exe',
        'msalruntime.dll',
        'future-sidecar.dll',
        'data\future-format.json'
    )
    New-TestPayload -Directory $secondPayload -Files $secondFiles
    $secondManifest = @(Assert-PayloadManifestMatches -ExtractDirectory $secondPayload)
    Install-KustoPayload `
        -SourceDirectory $secondPayload `
        -InstallDirectory $installDirectory `
        -KnownPayloadFileNames $secondManifest

    Assert-FileMissing -Path (Join-Path $installDirectory 'libSkiaSharp.dll')
    Assert-FileMissing -Path (Join-Path $installDirectory 'obsolete.json')
    Assert-FileExists -Path (Join-Path $installDirectory 'future-sidecar.dll')
    Assert-FileExists -Path (Join-Path $installDirectory 'data\future-format.json')

    foreach ($unexpected in @('kusto.cmd', 'unknown.dat'))
    {
        $invalidPayload = Join-Path $root $unexpected
        New-TestPayload -Directory $invalidPayload -Files @('kusto.exe', $unexpected)
        $invalidManifest = @(Assert-PayloadManifestMatches -ExtractDirectory $invalidPayload)
        Assert-FailsWith "Unsupported Windows payload file '$unexpected'." {
            $null = Get-WindowsExecutablePayloadFiles -PayloadFiles $invalidManifest
        }
    }

    Test-ArchiveAttestationGate
    & {
        $ArchiveVerifierSnapshot = 'install-scripts-v2026.01.01.1.1'
        $ArchiveVerifierHashes = @{ arm64 = '0' * 64 }
        function Invoke-WebRequest
        {
            param($Uri, [switch]$UseBasicParsing, $OutFile)
            if ($Uri -cne 'https://raw.githubusercontent.com/DamianEdwards/kusto-cli/refs/tags/install-scripts-v2026.01.01.1.1/kusto-archive-verifier-win-arm64.exe')
            {
                throw "Unexpected verifier URI '$Uri'."
            }
            Set-Content -LiteralPath $OutFile -Value 'not the pinned verifier'
        }
        Assert-FailsWith 'Archive verifier SHA256 mismatch' {
            Assert-WindowsArchiveAttestation -ArchivePath (Join-Path $root 'archive.zip') `
                -BundlePath (Join-Path $root 'attestations.jsonl') -Repo 'example/kusto' -Tag 'v1.0.0' -Architecture arm64
        }

        $verifierPath = Join-Path $root 'kusto-archive-verifier-win-arm64.exe'
        $ArchiveVerifierHashes.arm64 = (Get-FileHash -LiteralPath $verifierPath -Algorithm SHA256).Hash
        function Assert-WindowsBinaryTrust
        {
            param($BinaryPath, $ExpectedSubject, $ExpectedIssuerSha512Thumbprints, $ExpectedParentIssuerSha512Thumbprints)
            if ($BinaryPath -ne $verifierPath -or $ExpectedSubject -ne $ExpectedSignerSubject -or
                (Compare-Object $ExpectedIssuerSha512Thumbprints $ExpectedSignerIssuerSha512Thumbprints) -or
                (Compare-Object $ExpectedParentIssuerSha512Thumbprints $ExpectedSignerParentIssuerSha512Thumbprints))
            {
                throw 'Unexpected archive verifier signing policy.'
            }
            throw 'Fixture verifier signature denied.'
        }
        Assert-FailsWith 'Fixture verifier signature denied.' {
            Assert-WindowsArchiveAttestation -ArchivePath (Join-Path $root 'archive.zip') `
                -BundlePath (Join-Path $root 'attestations.jsonl') -Repo 'example/kusto' -Tag 'v1.0.0' -Architecture arm64
        }
    }

    $completionProfile = Join-Path $root 'Microsoft.PowerShell_profile.ps1'
    $completionScript = Join-Path $root 'missing\kusto-completions.ps1'
    @(
        '$env:KUSTO_INSTALLER_PROFILE_TEST = $true'
        '# Added by the kusto installer for shell completion'
        ". '$completionScript'"
    ) | Set-Content -LiteralPath $completionProfile

    if (-not (Update-PowerShellCompletionProfile -ProfilePath $completionProfile -ScriptPath $completionScript))
    {
        throw 'The legacy PowerShell completion profile entry was not updated.'
    }

    $profileLines = @(Get-Content -LiteralPath $completionProfile)
    if ($profileLines -contains ". '$completionScript'")
    {
        throw 'The legacy unguarded PowerShell completion profile entry was retained.'
    }
    if (-not ($profileLines | Where-Object { $_ -like '*Get-Command*Test-Path*' }))
    {
        throw 'The guarded PowerShell completion profile entry was not written.'
    }

    . $completionProfile
    if ($env:KUSTO_INSTALLER_PROFILE_TEST -ne 'True')
    {
        throw 'The guarded PowerShell completion profile could not be loaded.'
    }

    New-Item -ItemType Directory -Path (Split-Path -Parent $completionScript) -Force | Out-Null
    'throw ''The completion script should not load when kusto is unavailable.''' |
        Set-Content -LiteralPath $completionScript
    $savedPath = $env:PATH
    try
    {
        $env:PATH = ''
        . $completionProfile
    }
    finally
    {
        $env:PATH = $savedPath
    }

    if (Update-PowerShellCompletionProfile -ProfilePath $completionProfile -ScriptPath $completionScript)
    {
        throw 'The PowerShell completion profile update was not idempotent.'
    }

    Write-Host 'Installer payload contract validation passed.'
}
finally
{
    Remove-Item Env:KUSTO_INSTALLER_PROFILE_TEST -ErrorAction SilentlyContinue
    if (Test-Path $root)
    {
        Remove-Item $root -Recurse -Force
    }
}
