[CmdletBinding()]
param(
    [ValidateSet('Dev', 'PreRelease', 'Stable')]
    [string]$Quality = 'Stable',

    [switch]$Force,

    [string]$TargetPath = (Join-Path $HOME '.kusto\bin'),

    [bool]$UpdatePath = $true,

    [string]$Repository = 'DamianEdwards/kusto-cli',

    [string]$ExpectedSignerSubject = 'CN=Damian Edwards, O=Damian Edwards, L=Issaquah, S=Washington, C=US',

    [Parameter(DontShow = $true)]
    [switch]$NoExecute
)

$ErrorActionPreference = 'Stop'

$ArchiveVerifierSnapshot = 'install-scripts-v2026.12.11.14.1'
$ArchiveVerifierHashes = @{
    x64   = '994E55D8235655BD10C7E4AD27A7018B216F8BC8812792FECA72BA8288F5552A'
    arm64 = '82A132014BAEA1E4FEA4026A4DECE129B3F1E32F038A0DE8FC04DC95BB242CE2'
}

# Keep this single-sourced here; the release workflow reads these values from the installer script.
$ExpectedSignerIssuerSha512Thumbprints = @(
    '1c93dcf4e032b19949a67722d0c25e683309fbcd36110da84129f45d8175b709ebc6ef3439596ece9eb8f2dae1967b856adc49ba74535244a8a5db5fb48fa7b9'
    '1770433e5d2c028e0bf8640a0345bdb86307e7cc2a99cfbe93acf9d960a996d1c63b2d5cf30d52e7741df4fd057ea778442f75c1b62ee2106c66333078a04e6d'
)
$ExpectedSignerParentIssuerSha512Thumbprints = @(
    '46f16bb99340f8d728c83ff093af9d4cff87811d432f92a804741144f0f3fc0aa8011b1efe0c24e0480bd6c7cb7af699077f9b8fc7ec8a40f9f7a186725224c6'
)

$runningOnWindows = if (Get-Variable -Name IsWindows -ErrorAction SilentlyContinue)
{
    [bool]$IsWindows
}
else
{
    [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)
}

if (-not $runningOnWindows -and -not $NoExecute)
{
    $scriptName = if ($MyInvocation.MyCommand.Name) { $MyInvocation.MyCommand.Name } else { 'install-kusto-cli.ps1' }
    Write-Error "$scriptName currently supports Windows only. Running on '$([System.Runtime.InteropServices.RuntimeInformation]::OSDescription)' is not yet supported."
    exit 1
}

function Normalize-PathEntry
{
    param([Parameter(Mandatory)][string]$PathEntry)

    return $PathEntry.Trim().TrimEnd('\').ToLowerInvariant()
}

function Ensure-PathContains
{
    param(
        [Parameter(Mandatory)][string]$Entry,
        [Parameter(Mandatory)][System.EnvironmentVariableTarget]$Target
    )

    $current = [System.Environment]::GetEnvironmentVariable('PATH', $Target)
    $existingEntries = @()
    if (-not [string]::IsNullOrWhiteSpace($current))
    {
        $existingEntries = @($current.Split(';', [System.StringSplitOptions]::RemoveEmptyEntries))
    }

    $normalizedTarget = Normalize-PathEntry -PathEntry $Entry
    $alreadyPresent = $existingEntries | Where-Object { (Normalize-PathEntry -PathEntry $_) -eq $normalizedTarget } | Select-Object -First 1
    if ($alreadyPresent)
    {
        return $false
    }

    $updated = if ([string]::IsNullOrWhiteSpace($current))
    {
        $Entry
    }
    else
    {
        $current.TrimEnd(';') + ';' + $Entry
    }

    [System.Environment]::SetEnvironmentVariable('PATH', $updated, $Target)
    return $true
}

function Get-PowerShellCompletionProfilePath
{
    if ($PROFILE -is [string])
    {
        return $PROFILE
    }

    if ($PROFILE.PSObject.Properties.Name -contains 'CurrentUserAllHosts' -and -not [string]::IsNullOrWhiteSpace($PROFILE.CurrentUserAllHosts))
    {
        return $PROFILE.CurrentUserAllHosts
    }

    return [string]$PROFILE
}

function Get-NativeCommandOutput
{
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$ArgumentList
    )

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $FilePath
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    foreach ($argument in $ArgumentList)
    {
        $startInfo.ArgumentList.Add($argument)
    }

    $process = [System.Diagnostics.Process]::Start($startInfo)
    if ($null -eq $process)
    {
        throw "Failed to start '$FilePath'."
    }

    try
    {
        $standardOutput = $process.StandardOutput.ReadToEnd()
        $standardError = $process.StandardError.ReadToEnd()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($standardOutput))
        {
            $message = if ([string]::IsNullOrWhiteSpace($standardError)) { "Command exited with code $($process.ExitCode)." } else { $standardError.Trim() }
            throw "Failed to generate completion script: $message"
        }
        return $standardOutput
    }
    finally
    {
        $process.Dispose()
    }
}

function Get-PowerShellCompletionProfileEntry
{
    param([Parameter(Mandatory)][string]$ScriptPath)

    $escapedScriptPath = $ScriptPath.Replace("'", "''")
    return "if ((Get-Command -Name 'kusto' -CommandType Application -ErrorAction SilentlyContinue) -and (Test-Path -LiteralPath '$escapedScriptPath')) { . '$escapedScriptPath' }"
}

function Update-PowerShellCompletionProfile
{
    param(
        [Parameter(Mandatory)][string]$ProfilePath,
        [Parameter(Mandatory)][string]$ScriptPath
    )

    $marker = '# Added by the kusto installer for shell completion'
    $profileEntry = Get-PowerShellCompletionProfileEntry -ScriptPath $ScriptPath
    $profileContent = if (Test-Path -LiteralPath $ProfilePath) { Get-Content -LiteralPath $ProfilePath -Raw } else { '' }
    $newline = if ($profileContent.Contains("`r`n")) { "`r`n" } else { [Environment]::NewLine }
    $profileLines = @($profileContent -split '\r?\n')
    $updatedLines = [System.Collections.Generic.List[string]]::new()
    $entryAdded = $false

    for ($index = 0; $index -lt $profileLines.Count; $index++)
    {
        if ($profileLines[$index].Trim() -eq $marker)
        {
            if (-not $entryAdded)
            {
                $updatedLines.Add($marker)
                $updatedLines.Add($profileEntry)
                $entryAdded = $true
            }

            if ($index + 1 -lt $profileLines.Count)
            {
                $index++
            }
            continue
        }

        $updatedLines.Add($profileLines[$index])
    }

    if (-not $entryAdded)
    {
        if ($updatedLines.Count -eq 1 -and $updatedLines[0] -eq '')
        {
            $updatedLines.Clear()
        }
        elseif ($updatedLines.Count -gt 0 -and $updatedLines[$updatedLines.Count - 1] -ne '')
        {
            $updatedLines.Add('')
        }

        $updatedLines.Add($marker)
        $updatedLines.Add($profileEntry)
    }

    $updatedContent = $updatedLines -join $newline
    if ($updatedContent -eq $profileContent)
    {
        return $false
    }

    $profileDirectory = Split-Path -Parent $ProfilePath
    if (-not [string]::IsNullOrWhiteSpace($profileDirectory))
    {
        New-Item -ItemType Directory -Path $profileDirectory -Force | Out-Null
    }
    Set-Content -LiteralPath $ProfilePath -Value $updatedContent -NoNewline -Encoding utf8
    return $true
}

function Try-EnablePowerShellCompletion
{
    param([Parameter(Mandatory)][string]$CommandPath)

    $registerCommand = Get-Command Register-ArgumentCompleter -ErrorAction SilentlyContinue
    if ($null -eq $registerCommand -or -not $registerCommand.Parameters.ContainsKey('Native'))
    {
        return [pscustomobject]@{ Status = 'Unavailable'; Message = 'PowerShell native completion is not supported by this shell.' }
    }

    try
    {
        $profilePath = Get-PowerShellCompletionProfilePath
        $scriptPath = Join-Path (Split-Path -Parent $CommandPath) 'kusto-completions.ps1'
        $scriptContent = Get-NativeCommandOutput -FilePath $CommandPath -ArgumentList @('completions', 'script', 'pwsh')
        Set-Content -LiteralPath $scriptPath -Value $scriptContent -Encoding utf8
        $profileUpdated = Update-PowerShellCompletionProfile -ProfilePath $profilePath -ScriptPath $scriptPath

        return [pscustomobject]@{
            Status = 'Enabled'
            ProfilePath = $profilePath
            ProfileUpdated = $profileUpdated
            ScriptPath = $scriptPath
            Message = $null
        }
    }
    catch
    {
        return [pscustomobject]@{ Status = 'Failed'; Message = $_.Exception.Message }
    }
}

function Get-HttpStatusCode
{
    param([Parameter(Mandatory)][System.Exception]$Exception)

    $responseProperty = $Exception.PSObject.Properties['Response']
    if ($null -eq $responseProperty -or $null -eq $Exception.Response)
    {
        return $null
    }

    try
    {
        return [int]$Exception.Response.StatusCode
    }
    catch
    {
        return $null
    }
}

function Invoke-GitHubApi
{
    param([Parameter(Mandatory)][string]$Uri)

    $token = if (-not [string]::IsNullOrWhiteSpace($env:GH_TOKEN))
    {
        $env:GH_TOKEN
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN))
    {
        $env:GITHUB_TOKEN
    }
    else
    {
        $null
    }

    $headers = @{
        Accept       = 'application/vnd.github+json'
        'User-Agent' = 'kusto-cli-install-script'
    }
    if ($token)
    {
        $headers.Authorization = "Bearer $token"
    }

    Invoke-RestMethod -Method Get -Uri $Uri -Headers $headers
}

function Invoke-GitHubAssetDownload
{
    param(
        [Parameter(Mandatory)][string]$Uri,
        [Parameter(Mandatory)][string]$OutFile
    )

    $token = if (-not [string]::IsNullOrWhiteSpace($env:GH_TOKEN))
    {
        $env:GH_TOKEN
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN))
    {
        $env:GITHUB_TOKEN
    }
    else
    {
        $null
    }

    $headers = @{
        Accept       = 'application/octet-stream'
        'User-Agent' = 'kusto-cli-install-script'
    }
    if ($token)
    {
        $headers.Authorization = "Bearer $token"
    }

    Invoke-WebRequest -Uri $Uri -Headers $headers -OutFile $OutFile
}

function Get-ReleaseByTag
{
    param(
        [Parameter(Mandatory)][string]$Repo,
        [Parameter(Mandatory)][string]$Tag
    )

    $tagUri = "https://api.github.com/repos/$Repo/releases/tags/$Tag"
    try
    {
        return Invoke-GitHubApi -Uri $tagUri
    }
    catch
    {
        if ((Get-HttpStatusCode -Exception $_.Exception) -eq 404)
        {
            return $null
        }

        throw
    }
}

function Get-ReleaseAsset
{
    param(
        [Parameter(Mandatory)]$Release,
        [Parameter(Mandatory)][string]$AssetName
    )

    return $Release.assets | Where-Object { $_.name -eq $AssetName } | Select-Object -First 1
}

function Get-ReleaseAssetDownloadUri
{
    param([Parameter(Mandatory)]$Asset)

    if (-not [string]::IsNullOrWhiteSpace($Asset.url))
    {
        return $Asset.url
    }

    return $Asset.browser_download_url
}

function Get-WindowsArchitecture
{
    # Avoid PSReadLine's RuntimeInformation shim in Windows PowerShell 5.1.
    # PROCESSOR_ARCHITEW6432 identifies the native OS when the shell is emulated.
    $arch = if (-not [string]::IsNullOrWhiteSpace($env:PROCESSOR_ARCHITEW6432))
    {
        $env:PROCESSOR_ARCHITEW6432
    }
    else
    {
        $env:PROCESSOR_ARCHITECTURE
    }

    if ([string]::IsNullOrWhiteSpace($arch))
    {
        throw 'Unable to determine Windows architecture from PROCESSOR_ARCHITEW6432 or PROCESSOR_ARCHITECTURE. Only x64 and arm64 are supported.'
    }

    switch ($arch)
    {
        'AMD64' { return 'x64' }
        'ARM64' { return 'arm64' }
        default { throw "Unsupported Windows architecture '$arch'. Only x64 and arm64 are supported." }
    }
}

function Get-CompatibleRelativePath
{
    param(
        [Parameter(Mandatory)][string]$BasePath,
        [Parameter(Mandatory)][string]$TargetPath
    )

    $baseFullPath = [System.IO.Path]::GetFullPath($BasePath).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $targetFullPath = [System.IO.Path]::GetFullPath($TargetPath)
    $baseUri = [System.Uri]::new($baseFullPath)
    $targetUri = [System.Uri]::new($targetFullPath)
    $relativePath = [System.Uri]::UnescapeDataString($baseUri.MakeRelativeUri($targetUri).ToString())
    return $relativePath.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
}

function Get-ReleaseForQuality
{
    param(
        [Parameter(Mandatory)][string]$Repo,
        [Parameter(Mandatory)][string]$SelectedQuality,
        [Parameter(Mandatory)][string]$AssetName
    )

    $allReleases = @(Invoke-GitHubApi -Uri "https://api.github.com/repos/$Repo/releases?per_page=100" | ForEach-Object { $_ })
    $bestRelease = $null
    $bestVersion = $null
    $legacyDevRelease = $null

    foreach ($release in $allReleases)
    {
        if ($release.draft)
        {
            continue
        }

        if ($release.tag_name -eq 'dev')
        {
            if ($SelectedQuality -eq 'Dev' -and $null -ne (Get-ReleaseAsset -Release $release -AssetName $AssetName))
            {
                $legacyDevRelease = $release
            }
            continue
        }

        if ($release.tag_name -eq 'install-scripts' -or $release.tag_name -like 'install-scripts-v*')
        {
            continue
        }

        $asset = Get-ReleaseAsset -Release $release -AssetName $AssetName
        if ($null -eq $asset)
        {
            continue
        }

        $isDevRelease = $release.tag_name -match '(^v?.*-dev\.)|(\.dev\.)'
        $matchesQuality = switch ($SelectedQuality)
        {
            'Dev' { $release.prerelease -and $isDevRelease }
            'PreRelease' { -not $isDevRelease }
            'Stable' { -not $release.prerelease }
            default { $false }
        }
        if (-not $matchesQuality)
        {
            continue
        }

        $candidateVersion = $release.tag_name.TrimStart('v')
        try
        {
            $null = Parse-SemanticVersion -Value $candidateVersion
        }
        catch
        {
            Write-Verbose "Skipping release '$($release.tag_name)' because its tag is not SemVer."
            continue
        }

        if ($null -eq $bestRelease -or (Compare-SemanticVersion -Left $candidateVersion -Right $bestVersion) -gt 0)
        {
            $bestRelease = $release
            $bestVersion = $candidateVersion
        }
    }

    if ($null -ne $bestRelease)
    {
        return $bestRelease
    }

    if ($SelectedQuality -eq 'Dev' -and $null -ne $legacyDevRelease)
    {
        Write-Verbose "No immutable SemVer development release was found; using the legacy standing 'dev' release."
        return $legacyDevRelease
    }

    throw "No '$SelectedQuality' release containing '$AssetName' was found in '$Repo'."
}

function Get-ExpectedSha256
{
    param(
        [Parameter(Mandatory)][string]$ChecksumsPath,
        [Parameter(Mandatory)][string]$AssetName
    )

    $line = @(Get-Content -Path $ChecksumsPath | Where-Object { $_ -match "\s\*?$([regex]::Escape($AssetName))$" } | Select-Object -First 1)
    if ($line.Count -eq 0)
    {
        throw "checksums.txt did not contain an entry for '$AssetName'."
    }

    $match = [regex]::Match($line[0], '^\s*([0-9a-fA-F]{64})\s+\*?.+$')
    if (-not $match.Success)
    {
        throw "Invalid checksum line format for '$AssetName' in checksums.txt."
    }

    return $match.Groups[1].Value.ToLowerInvariant()
}

function Get-KustoInstallerTrustConfiguration
{
    return [pscustomobject]@{
        ExpectedSignerSubject = $ExpectedSignerSubject
        ExpectedSignerIssuerSha512Thumbprints = @($ExpectedSignerIssuerSha512Thumbprints)
        ExpectedSignerParentIssuerSha512Thumbprints = @($ExpectedSignerParentIssuerSha512Thumbprints)
    }
}

function Get-WindowsExecutablePayloadFiles
{
    param([Parameter(Mandatory)][string[]]$PayloadFiles)

    return @(
        $PayloadFiles |
            Where-Object {
                $extension = [System.IO.Path]::GetExtension($_)
                if ($extension -ieq '.exe' -or $extension -ieq '.dll')
                {
                    return $true
                }
                if ($_ -ieq 'LICENSE' -or $extension -ieq '.md' -or $extension -ieq '.json')
                {
                    return $false
                }
                throw "Unsupported Windows payload file '$_'."
            } |
            Sort-Object -Unique
    )
}

function Assert-WindowsArchiveAttestation
{
    param(
        [Parameter(Mandatory)][string]$ArchivePath,
        [Parameter(Mandatory)][string]$BundlePath,
        [Parameter(Mandatory)][string]$Repo,
        [Parameter(Mandatory)][string]$Tag,
        [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string]$Architecture
    )

    $expectedHash = $ArchiveVerifierHashes[$Architecture]
    if ($ArchiveVerifierSnapshot -cnotmatch '\Ainstall-scripts-v[0-9.]+\z' -or
        $expectedHash -notmatch '\A[0-9a-f]{64}\z')
    {
        throw 'Archive verifier metadata is missing. Use the published signed Windows installer.'
    }

    $verifierName = "kusto-archive-verifier-win-$Architecture.exe"
    $verifierPath = Join-Path (Split-Path -Parent $ArchivePath) $verifierName
    $verifierUri = "https://raw.githubusercontent.com/DamianEdwards/kusto-cli/refs/tags/$ArchiveVerifierSnapshot/$verifierName"
    Invoke-WebRequest -Uri $verifierUri -UseBasicParsing -OutFile $verifierPath

    $actualHash = (Get-FileHash -LiteralPath $verifierPath -Algorithm SHA256).Hash
    if ($actualHash -ine $expectedHash)
    {
        throw "Archive verifier SHA256 mismatch for '$verifierName'. Use the published signed Windows installer."
    }

    $null = Assert-WindowsBinaryTrust -BinaryPath $verifierPath -ExpectedSubject $ExpectedSignerSubject -ExpectedIssuerSha512Thumbprints $ExpectedSignerIssuerSha512Thumbprints -ExpectedParentIssuerSha512Thumbprints $ExpectedSignerParentIssuerSha512Thumbprints
    & $verifierPath $ArchivePath $BundlePath $Repo "refs/tags/$Tag"
    if ($LASTEXITCODE -ne 0)
    {
        throw "Archive attestation verification failed for '$([System.IO.Path]::GetFileName($ArchivePath))' from '$Repo' at tag '$Tag'."
    }
}

#region SharedProvenanceFunctions

function Get-CertificateSha512Thumbprint
{
    param([Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate)

    $sha512 = [System.Security.Cryptography.SHA512]::Create()
    try
    {
        $hashBytes = $sha512.ComputeHash($Certificate.RawData)
        return ([System.BitConverter]::ToString($hashBytes)).Replace('-', '').ToLowerInvariant()
    }
    finally
    {
        $sha512.Dispose()
    }
}

function Get-ChainStatusMessages
{
    param([Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Chain]$Chain)

    return @($Chain.ChainStatus |
            Where-Object { $_.Status -ne [System.Security.Cryptography.X509Certificates.X509ChainStatusFlags]::NoError } |
            ForEach-Object {
                $statusText = $_.Status.ToString()
                $infoText = $_.StatusInformation.Trim()
                if ([string]::IsNullOrWhiteSpace($infoText))
                {
                    $statusText
                }
                else
                {
                    "$statusText ($infoText)"
                }
            })
}

function Write-CertificateDetailsVerbose
{
    param(
        [Parameter(Mandatory)][string]$Description,
        [System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate
    )

    if ($null -eq $Certificate)
    {
        Write-Verbose "$Description certificate: <null>"
        return
    }

    Write-Verbose ("{0} certificate: Subject='{1}', Issuer='{2}', Thumbprint='{3}', NotBefore='{4:O}', NotAfter='{5:O}'" -f `
            $Description, `
            $Certificate.Subject, `
            $Certificate.Issuer, `
            $Certificate.Thumbprint, `
            $Certificate.NotBefore, `
            $Certificate.NotAfter)
}

function Write-CertificateChainVerbose
{
    param(
        [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Chain]$Chain,
        [Parameter(Mandatory)][string]$Description
    )

    Write-Verbose "$Description certificate chain contains $($Chain.ChainElements.Count) element(s)."

    for ($index = 0; $index -lt $Chain.ChainElements.Count; $index++)
    {
        Write-CertificateDetailsVerbose -Description "$Description chain[$index]" -Certificate $Chain.ChainElements[$index].Certificate
    }

    $statuses = Get-ChainStatusMessages -Chain $Chain
    if ($statuses.Count -eq 0)
    {
        Write-Verbose "$Description certificate chain status: NoError."
        return
    }

    foreach ($status in $statuses)
    {
        Write-Verbose "$Description certificate chain status: $status"
    }
}

function Assert-WindowsArchiveIntegrity
{
    param(
        [Parameter(Mandatory)][string]$ArchivePath,
        [Parameter(Mandatory)][string]$AssetName,
        [Parameter(Mandatory)][string]$ChecksumsPath,
        [string]$ReleaseMetadataPath
    )

    Write-Verbose "Validating archive SHA256 for '$AssetName' using '$ChecksumsPath'."
    $expectedSha = Get-ExpectedSha256 -ChecksumsPath $ChecksumsPath -AssetName $AssetName
    $actualSha = (Get-FileHash -Path $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Verbose "checksums.txt expected SHA256 for '$AssetName': '$expectedSha'."
    Write-Verbose "Actual SHA256 for '$ArchivePath': '$actualSha'."

    if ($expectedSha -ne $actualSha)
    {
        throw "SHA256 mismatch for '$AssetName'. Expected '$expectedSha' but got '$actualSha'."
    }

    if (-not [string]::IsNullOrWhiteSpace($ReleaseMetadataPath))
    {
        Write-Verbose "Validating release metadata for '$AssetName' using '$ReleaseMetadataPath'."
        $metadata = Get-Content -Path $ReleaseMetadataPath -Raw | ConvertFrom-Json
        $metadataAsset = $metadata.assets | Where-Object { $_.name -eq $AssetName } | Select-Object -First 1
        if ($null -eq $metadataAsset)
        {
            throw "release-metadata.json did not contain asset '$AssetName'."
        }

        $metadataSha = $metadataAsset.sha256.ToLowerInvariant()
        Write-Verbose "release-metadata.json SHA256 for '$AssetName': '$metadataSha'."
        if ($metadataSha -ne $expectedSha)
        {
            throw "release-metadata.json SHA256 for '$AssetName' did not match checksums.txt."
        }
    }

    return $actualSha
}

function Expand-WindowsReleaseArchive
{
    param(
        [Parameter(Mandatory)][string]$ArchivePath,
        [Parameter(Mandatory)][string]$DestinationPath
    )

    Write-Verbose "Expanding '$ArchivePath' to '$DestinationPath'."
    Expand-Archive -Path $ArchivePath -DestinationPath $DestinationPath -Force

    $binaryPath = Join-Path $DestinationPath 'kusto.exe'
    if (-not (Test-Path $binaryPath))
    {
        throw "Downloaded archive '$([System.IO.Path]::GetFileName($ArchivePath))' did not contain 'kusto.exe'."
    }

    Write-Verbose "Found extracted Windows binary '$binaryPath'."
    return [pscustomobject]@{
        BinaryPath = $binaryPath
        ExtractDirectory = $DestinationPath
    }
}

function Assert-ExtractedPayloadComplete
{
    param(
        [Parameter(Mandatory)][string]$ExtractDirectory,
        [Parameter(Mandatory)][string[]]$RequiredFileNames
    )

    $present = @(Get-ChildItem -Path $ExtractDirectory -File | ForEach-Object { $_.Name })
    $missing = @($RequiredFileNames | Where-Object { $_ -notin $present })
    if ($missing.Count -gt 0)
    {
        $listing = ($present | Sort-Object) -join ', '
        throw "Extracted archive at '$ExtractDirectory' is missing required file(s): $($missing -join ', '). Found: $listing."
    }
}

function Assert-PayloadManifestMatches
{
    param([Parameter(Mandatory)][string]$ExtractDirectory)

    $manifestName = 'payload-manifest.json'
    $manifestPath = Join-Path $ExtractDirectory $manifestName
    if (-not (Test-Path -LiteralPath $manifestPath))
    {
        throw "Extracted archive is missing required '$manifestName'."
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($manifest -isnot [pscustomobject] -or
        $manifest.PSObject.Properties.Name -notcontains 'files' -or
        $manifest.files -isnot [array])
    {
        throw "'$manifestName' must be a JSON object with a 'files' array."
    }
    $entries = @($manifest.files)
    if ($entries.Count -eq 0)
    {
        throw "'$manifestName' did not declare any payload files."
    }

    $root = [System.IO.Path]::GetFullPath($ExtractDirectory).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $declared = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $previousEntry = $null
    foreach ($entry in $entries)
    {
        if ($entry -isnot [string] -or [string]::IsNullOrWhiteSpace($entry) -or [System.IO.Path]::IsPathRooted($entry))
        {
            throw "'$manifestName' contains invalid install-relative path '$entry'."
        }
        if ($entry.Contains('\'))
        {
            throw "'$manifestName' path '$entry' is not slash-normalized."
        }
        if ($null -ne $previousEntry -and [System.StringComparer]::Ordinal.Compare($previousEntry, $entry) -gt 0)
        {
            throw "'$manifestName' paths must be sorted using ordinal comparison."
        }
        $previousEntry = $entry

        $normalized = $entry.Replace('/', [System.IO.Path]::DirectorySeparatorChar).Replace('\', [System.IO.Path]::DirectorySeparatorChar)
        $fullPath = [System.IO.Path]::GetFullPath((Join-Path $ExtractDirectory $normalized))
        if (-not $fullPath.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase))
        {
            throw "'$manifestName' contains path outside the payload: '$entry'."
        }

        $relativePath = Get-CompatibleRelativePath -BasePath $ExtractDirectory -TargetPath $fullPath
        if ($entry -cne $relativePath.Replace('\', '/'))
        {
            throw "'$manifestName' path '$entry' is not normalized."
        }
        if (-not $declared.Add($relativePath))
        {
            throw "'$manifestName' contains duplicate path '$entry'."
        }
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf))
        {
            throw "Extracted archive is missing file '$entry' declared by '$manifestName'."
        }
    }

    $actual = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    Get-ChildItem -Path $ExtractDirectory -File -Recurse |
        ForEach-Object {
            $relativePath = Get-CompatibleRelativePath -BasePath $ExtractDirectory -TargetPath $_.FullName
            if ($relativePath -ne $manifestName)
            {
                $null = $actual.Add($relativePath)
            }
        }
    if (-not $declared.SetEquals($actual))
    {
        throw "'$manifestName' does not exactly describe the extracted payload; the manifest itself must be excluded."
    }

    return @($declared | Sort-Object)
}

function Get-InstalledManifestPayloadFiles
{
    param([Parameter(Mandatory)][string]$InstallDirectory)

    $manifestPath = Join-Path $InstallDirectory 'payload-manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath))
    {
        return @()
    }

    try
    {
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        if ($manifest -isnot [pscustomobject] -or
            $manifest.PSObject.Properties.Name -notcontains 'files' -or
            $manifest.files -isnot [array])
        {
            throw 'Installed payload manifest must be a JSON object with a files array.'
        }
        $entries = @($manifest.files)
        $root = [System.IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
        $validated = @(
            foreach ($entry in $entries)
            {
                if ($entry -isnot [string] -or
                    [string]::IsNullOrWhiteSpace($entry) -or
                    [System.IO.Path]::IsPathRooted($entry) -or
                    $entry.Contains('\'))
                {
                    throw "Installed payload manifest contains an invalid path."
                }
                $normalized = $entry.Replace('/', [System.IO.Path]::DirectorySeparatorChar).Replace('\', [System.IO.Path]::DirectorySeparatorChar)
                $fullPath = [System.IO.Path]::GetFullPath((Join-Path $InstallDirectory $normalized))
                if (-not $fullPath.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase))
                {
                    throw "Installed payload manifest contains a path outside the installation."
                }
                $relativePath = Get-CompatibleRelativePath -BasePath $InstallDirectory -TargetPath $fullPath
                if ($entry -cne $relativePath.Replace('\', '/'))
                {
                    throw 'Installed payload manifest contains a non-normalized path.'
                }
                $relativePath
            }
        )
        return $validated
    }
    catch
    {
        Write-Verbose "Ignoring an invalid installed payload manifest during stale-file cleanup. $($_.Exception.Message)"
        return @()
    }
}

function Install-KustoPayload
{
    param(
        [Parameter(Mandatory)][string]$SourceDirectory,
        [Parameter(Mandatory)][string]$InstallDirectory,
        [string[]]$KnownPayloadFileNames = @()
    )

    $installRoot = [System.IO.Path]::GetFullPath($InstallDirectory)
    $stagingDir = $installRoot + '.new'
    $previousDir = $installRoot + '.old'
    $managedPayloadFileNames = @(
        $KnownPayloadFileNames
        Get-InstalledManifestPayloadFiles -InstallDirectory $installRoot
        'payload-manifest.json'
    ) | Sort-Object -Unique

    if (Test-Path $stagingDir)
    {
        Remove-Item $stagingDir -Recurse -Force
    }
    if (Test-Path $previousDir)
    {
        Remove-Item $previousDir -Recurse -Force
    }

    # Stage: copy the entire extracted payload into installRoot.new
    New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
    Copy-Item -Path (Join-Path $SourceDirectory '*') -Destination $stagingDir -Recurse -Force

    New-Item -ItemType Directory -Path $installRoot, $previousDir -Force | Out-Null
    $mutationStarted = $false
    try
    {
        foreach ($relativePath in $managedPayloadFileNames)
        {
            $installedPath = Join-Path $installRoot $relativePath
            if (-not (Test-Path -LiteralPath $installedPath -PathType Leaf))
            {
                continue
            }

            $backupPath = Join-Path $previousDir $relativePath
            New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force | Out-Null
            Copy-Item -LiteralPath $installedPath -Destination $backupPath -Force
        }

        $mutationStarted = $true
        foreach ($relativePath in $managedPayloadFileNames)
        {
            Remove-Item -LiteralPath (Join-Path $installRoot $relativePath) -Force -ErrorAction SilentlyContinue
        }

        foreach ($stagedFile in Get-ChildItem -Path $stagingDir -File -Recurse)
        {
            $relativePath = Get-CompatibleRelativePath -BasePath $stagingDir -TargetPath $stagedFile.FullName
            $destinationPath = Join-Path $installRoot $relativePath
            New-Item -ItemType Directory -Path (Split-Path -Parent $destinationPath) -Force | Out-Null
            Copy-Item -LiteralPath $stagedFile.FullName -Destination $destinationPath -Force
        }
    }
    catch
    {
        if ($mutationStarted)
        {
            foreach ($relativePath in $managedPayloadFileNames)
            {
                Remove-Item -LiteralPath (Join-Path $installRoot $relativePath) -Force -ErrorAction SilentlyContinue
            }

            foreach ($backupFile in Get-ChildItem -Path $previousDir -File -Recurse)
            {
                $relativePath = Get-CompatibleRelativePath -BasePath $previousDir -TargetPath $backupFile.FullName
                $destinationPath = Join-Path $installRoot $relativePath
                New-Item -ItemType Directory -Path (Split-Path -Parent $destinationPath) -Force | Out-Null
                Copy-Item -LiteralPath $backupFile.FullName -Destination $destinationPath -Force
            }
        }

        throw
    }
    finally
    {
        Remove-Item $stagingDir, $previousDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-StatusStep
{
    param(
        [Parameter(Mandatory)][string]$Message,
        [Parameter(Mandatory)][scriptblock]$Action
    )

    Write-Host "$Message... " -NoNewline
    & $Action
    Write-Host 'done'
}

function Get-ReleaseStatusLabel
{
    param(
        [Parameter(Mandatory)][string]$SelectedQuality,
        [Parameter(Mandatory)]$Release
    )

    $releaseLabel =
        switch ($SelectedQuality)
        {
            'Stable' { 'latest stable release' }
            'PreRelease' { 'latest prerelease' }
            'Dev' { 'latest development build' }
            default { 'release' }
        }

    $releaseVersion = if (-not [string]::IsNullOrWhiteSpace($Release.tag_name))
    {
        $Release.tag_name
    }
    elseif (-not [string]::IsNullOrWhiteSpace($Release.name))
    {
        $Release.name
    }
    else
    {
        'unknown version'
    }

    return "$releaseLabel ($releaseVersion)"
}

function Get-ValidatedCertificateChain
{
    param(
        [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,
        [Parameter(Mandatory)][string]$Description,
        [switch]$IgnoreTimeValidity
    )

    Write-CertificateDetailsVerbose -Description $Description -Certificate $Certificate
    Write-Verbose "Building $Description certificate chain. IgnoreTimeValidity=$IgnoreTimeValidity."

    $chain = [System.Security.Cryptography.X509Certificates.X509Chain]::new()
    $chain.ChainPolicy.RevocationMode = [System.Security.Cryptography.X509Certificates.X509RevocationMode]::Online
    $chain.ChainPolicy.RevocationFlag = [System.Security.Cryptography.X509Certificates.X509RevocationFlag]::EntireChain
    $chain.ChainPolicy.UrlRetrievalTimeout = [TimeSpan]::FromSeconds(15)
    $chain.ChainPolicy.VerificationFlags = if ($IgnoreTimeValidity)
    {
        [System.Security.Cryptography.X509Certificates.X509VerificationFlags]::IgnoreNotTimeValid
    }
    else
    {
        [System.Security.Cryptography.X509Certificates.X509VerificationFlags]::NoFlag
    }

    $ok = $chain.Build($Certificate)
    if ($ok)
    {
        Write-CertificateChainVerbose -Chain $chain -Description $Description
        return $chain
    }

    $statuses = Get-ChainStatusMessages -Chain $chain
    Write-CertificateChainVerbose -Chain $chain -Description $Description
    $statusMessage = if ($statuses.Count -gt 0)
    {
        $statuses -join '; '
    }
    else
    {
        'unknown chain validation failure'
    }

    throw "$Description certificate chain validation failed: $statusMessage"
}

function Get-ImmediateIssuerCertificate
{
    param(
        [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Chain]$Chain,
        [Parameter(Mandatory)][string]$Description
    )

    if ($Chain.ChainElements.Count -lt 2)
    {
        throw "$Description certificate chain did not include an issuing certificate."
    }

    $issuerCertificate = $Chain.ChainElements[1].Certificate
    if ($null -eq $issuerCertificate)
    {
        throw "$Description certificate chain did not provide an issuing certificate."
    }

    Write-CertificateDetailsVerbose -Description "$Description issuer" -Certificate $issuerCertificate
    return $issuerCertificate
}

function Get-ParentIntermediateIssuerCertificate
{
    param(
        [Parameter(Mandatory)][System.Security.Cryptography.X509Certificates.X509Chain]$Chain,
        [Parameter(Mandatory)][string]$Description
    )

    if ($Chain.ChainElements.Count -lt 3)
    {
        Write-Verbose "$Description certificate chain did not include a parent issuer fallback candidate."
        return $null
    }

    $parentIndex = 2
    $parentCertificate = $Chain.ChainElements[$parentIndex].Certificate
    if ($null -eq $parentCertificate)
    {
        Write-Verbose "$Description certificate chain did not provide a parent issuer fallback candidate."
        return $null
    }

    $isRootCandidate = ($parentIndex -eq ($Chain.ChainElements.Count - 1)) -or
        [string]::Equals($parentCertificate.Subject, $parentCertificate.Issuer, [System.StringComparison]::OrdinalIgnoreCase)
    if ($isRootCandidate)
    {
        Write-Verbose "$Description parent issuer fallback candidate resolved to a root certificate. Root certificates are never used for issuer fallback."
        return $null
    }

    Write-CertificateDetailsVerbose -Description "$Description parent issuer" -Certificate $parentCertificate
    return $parentCertificate
}

function Normalize-DistinguishedNameKey
{
    param([Parameter(Mandatory)][string]$Key)

    $normalized = $Key.Trim().ToUpperInvariant()
    if ($normalized -eq 'ST')
    {
        return 'S'
    }

    return $normalized
}

function Parse-DistinguishedName
{
    param([Parameter(Mandatory)][string]$DistinguishedName)

    $result = @{}
    foreach ($segment in $DistinguishedName -split ',')
    {
        $match = [regex]::Match($segment, '^\s*([^=]+?)\s*=\s*(.+?)\s*$')
        if (-not $match.Success)
        {
            throw "Could not parse distinguished name segment '$segment' from '$DistinguishedName'."
        }

        $key = Normalize-DistinguishedNameKey -Key $match.Groups[1].Value
        $value = $match.Groups[2].Value.Trim()
        if ([string]::IsNullOrWhiteSpace($value))
        {
            throw "Distinguished name key '$key' in '$DistinguishedName' has an empty value."
        }

        if ($result.ContainsKey($key))
        {
            throw "Distinguished name '$DistinguishedName' contains duplicate key '$key', which is not supported."
        }

        $result[$key] = $value
    }

    return $result
}

function Get-WindowsBinaryTrustEvidence
{
    param(
        [Parameter(Mandatory)][string]$BinaryPath
    )

    $resolvedBinaryPath = [System.IO.Path]::GetFullPath($BinaryPath)
    Write-Verbose "Inspecting Authenticode signature for '$resolvedBinaryPath'."

    $signature = Get-AuthenticodeSignature -FilePath $resolvedBinaryPath
    $statusMessage = if ([string]::IsNullOrWhiteSpace($signature.StatusMessage)) { 'No additional details were provided.' } else { $signature.StatusMessage }
    Write-Verbose "Authenticode signature status for '$resolvedBinaryPath': $($signature.Status) - $statusMessage"

    if ($signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid)
    {
        throw "Authenticode signature validation failed for '$resolvedBinaryPath': $($signature.Status) - $statusMessage"
    }

    if ($null -eq $signature.SignerCertificate)
    {
        throw "Authenticode signature on '$resolvedBinaryPath' did not include a signer certificate."
    }

    $signerChain = Get-ValidatedCertificateChain -Certificate $signature.SignerCertificate -Description 'Signer' -IgnoreTimeValidity
    $issuerCertificate = Get-ImmediateIssuerCertificate -Chain $signerChain -Description 'Signer'
    $issuerThumbprint = Get-CertificateSha512Thumbprint -Certificate $issuerCertificate
    Write-Verbose "Signer issuer SHA512 thumbprint for '$resolvedBinaryPath': '$issuerThumbprint'."
    $parentIssuerCertificate = Get-ParentIntermediateIssuerCertificate -Chain $signerChain -Description 'Signer'
    $parentIssuerThumbprint = $null
    if ($null -ne $parentIssuerCertificate)
    {
        $parentIssuerThumbprint = Get-CertificateSha512Thumbprint -Certificate $parentIssuerCertificate
        Write-Verbose "Signer parent issuer SHA512 thumbprint for '$resolvedBinaryPath': '$parentIssuerThumbprint'."
    }

    if ($null -eq $signature.TimeStamperCertificate)
    {
        throw "Expected a timestamped signature for '$resolvedBinaryPath', but no timestamp certificate was present."
    }

    $timestampChain = Get-ValidatedCertificateChain -Certificate $signature.TimeStamperCertificate -Description 'Timestamp'

    return [pscustomobject]@{
        BinaryPath = $resolvedBinaryPath
        Signature = $signature
        SignerCertificate = $signature.SignerCertificate
        SignerSubject = $signature.SignerCertificate.Subject
        SignerChain = $signerChain
        SignerIssuerCertificate = $issuerCertificate
        SignerIssuerSha512Thumbprint = $issuerThumbprint
        SignerParentIssuerCertificate = $parentIssuerCertificate
        SignerParentIssuerSha512Thumbprint = $parentIssuerThumbprint
        TimeStamperCertificate = $signature.TimeStamperCertificate
        TimeStamperChain = $timestampChain
    }
}

function Get-NormalizedSha512ThumbprintSet
{
    param(
        [Parameter(Mandatory)][string[]]$Thumbprints,
        [Parameter(Mandatory)][string]$Description
    )

    $normalizedThumbprintSet = @($Thumbprints |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        ForEach-Object { $_.Trim().ToLowerInvariant() })
    if ($normalizedThumbprintSet.Count -eq 0)
    {
        throw "At least one expected $Description SHA512 thumbprint is required."
    }

    return $normalizedThumbprintSet
}

function Format-Sha512ThumbprintSet
{
    param([Parameter(Mandatory)][string[]]$Thumbprints)

    return ($Thumbprints | ForEach-Object { "'$_'" }) -join ', '
}

function Test-Sha512ThumbprintMatch
{
    param(
        [Parameter(Mandatory)][string]$ActualThumbprint,
        [Parameter(Mandatory)][string[]]$ExpectedThumbprints
    )

    $match = $ExpectedThumbprints |
        Where-Object { [string]::Equals($_, $ActualThumbprint, [System.StringComparison]::OrdinalIgnoreCase) } |
        Select-Object -First 1
    return ($null -ne $match)
}

function Assert-SignerIssuerTrust
{
    param(
        [Parameter(Mandatory)]$Evidence,
        [Parameter(Mandatory)][string[]]$ExpectedIssuerThumbprints,
        [string[]]$ExpectedParentIssuerThumbprints = @()
    )

    $expectedIssuerThumbprintSet = Get-NormalizedSha512ThumbprintSet -Thumbprints $ExpectedIssuerThumbprints -Description 'signer issuer'
    $formattedExpectedIssuerThumbprints = Format-Sha512ThumbprintSet -Thumbprints $expectedIssuerThumbprintSet
    Write-Verbose "Validating signer immediate issuer SHA512 thumbprint for '$($Evidence.BinaryPath)'. Expected one of $formattedExpectedIssuerThumbprints, actual '$($Evidence.SignerIssuerSha512Thumbprint)'."

    if (Test-Sha512ThumbprintMatch -ActualThumbprint $Evidence.SignerIssuerSha512Thumbprint -ExpectedThumbprints $expectedIssuerThumbprintSet)
    {
        Write-Verbose "Signer immediate issuer matched configured issuer SHA512 thumbprints for '$($Evidence.BinaryPath)'."
        return [pscustomobject]@{
            MatchSource = 'ImmediateIssuer'
            Certificate = $Evidence.SignerIssuerCertificate
            Sha512Thumbprint = $Evidence.SignerIssuerSha512Thumbprint
            UsedFallback = $false
        }
    }

    Write-Verbose "Signer immediate issuer thumbprint for '$($Evidence.BinaryPath)' did not match configured issuer SHA512 thumbprints. Evaluating parent issuer fallback."
    $expectedParentIssuerThumbprintSet = @($ExpectedParentIssuerThumbprints |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        ForEach-Object { $_.Trim().ToLowerInvariant() })
    if ($expectedParentIssuerThumbprintSet.Count -eq 0)
    {
        throw "Signer issuer certificate '$($Evidence.SignerIssuerCertificate.Subject)' has SHA512 thumbprint '$($Evidence.SignerIssuerSha512Thumbprint)', expected one of: $formattedExpectedIssuerThumbprints. Parent issuer fallback is not configured."
    }

    $formattedExpectedParentIssuerThumbprints = Format-Sha512ThumbprintSet -Thumbprints $expectedParentIssuerThumbprintSet

    if ($null -eq $Evidence.SignerParentIssuerCertificate -or [string]::IsNullOrWhiteSpace($Evidence.SignerParentIssuerSha512Thumbprint))
    {
        throw "Signer issuer certificate '$($Evidence.SignerIssuerCertificate.Subject)' has SHA512 thumbprint '$($Evidence.SignerIssuerSha512Thumbprint)', expected one of: $formattedExpectedIssuerThumbprints. Parent issuer fallback expected one of: $formattedExpectedParentIssuerThumbprints, but no parent intermediate issuer was available."
    }

    Write-Verbose "Falling back to signer parent issuer SHA512 thumbprint for '$($Evidence.BinaryPath)'. Expected one of $formattedExpectedParentIssuerThumbprints, actual '$($Evidence.SignerParentIssuerSha512Thumbprint)'."
    if (Test-Sha512ThumbprintMatch -ActualThumbprint $Evidence.SignerParentIssuerSha512Thumbprint -ExpectedThumbprints $expectedParentIssuerThumbprintSet)
    {
        Write-Verbose "Signer parent issuer fallback matched configured parent issuer SHA512 thumbprints for '$($Evidence.BinaryPath)'."
        return [pscustomobject]@{
            MatchSource = 'ParentIssuer'
            Certificate = $Evidence.SignerParentIssuerCertificate
            Sha512Thumbprint = $Evidence.SignerParentIssuerSha512Thumbprint
            UsedFallback = $true
        }
    }

    throw "Signer issuer certificate '$($Evidence.SignerIssuerCertificate.Subject)' has SHA512 thumbprint '$($Evidence.SignerIssuerSha512Thumbprint)', expected one of: $formattedExpectedIssuerThumbprints. Fallback parent issuer certificate '$($Evidence.SignerParentIssuerCertificate.Subject)' has SHA512 thumbprint '$($Evidence.SignerParentIssuerSha512Thumbprint)', expected one of: $formattedExpectedParentIssuerThumbprints."
}

function Assert-WindowsBinaryTrust
{
    param(
        [Parameter(Mandatory)][string]$BinaryPath,
        [Parameter(Mandatory)][string]$ExpectedSubject,
        [Parameter(Mandatory)][string[]]$ExpectedIssuerSha512Thumbprints,
        [string[]]$ExpectedParentIssuerSha512Thumbprints = @()
    )

    $evidence = Get-WindowsBinaryTrustEvidence -BinaryPath $BinaryPath
    Write-Verbose "Validating signer subject for '$($evidence.BinaryPath)'."

    $actualSubject = $evidence.SignerSubject
    $expectedSubjectParts = Parse-DistinguishedName -DistinguishedName $ExpectedSubject
    $actualSubjectParts = Parse-DistinguishedName -DistinguishedName $actualSubject
    foreach ($key in $expectedSubjectParts.Keys)
    {
        if (-not $actualSubjectParts.ContainsKey($key))
        {
            throw "Signer subject '$actualSubject' is missing required field '$key' from expected subject '$ExpectedSubject'."
        }

        $actualValue = $actualSubjectParts[$key]
        $expectedValue = $expectedSubjectParts[$key]
        if (-not [string]::Equals($actualValue, $expectedValue, [System.StringComparison]::OrdinalIgnoreCase))
        {
            throw "Signer subject '$actualSubject' has '$key=$actualValue', expected '$key=$expectedValue'."
        }
    }

    $issuerTrustMatch = Assert-SignerIssuerTrust `
        -Evidence $evidence `
        -ExpectedIssuerThumbprints $ExpectedIssuerSha512Thumbprints `
        -ExpectedParentIssuerThumbprints $ExpectedParentIssuerSha512Thumbprints

    Add-Member -InputObject $evidence -NotePropertyName SignerIssuerTrustMatch -NotePropertyValue $issuerTrustMatch -Force
    Write-Verbose "Windows binary trust verification succeeded for '$($evidence.BinaryPath)'."
    return $evidence
}

#endregion SharedProvenanceFunctions

function Get-KustoVersionString
{
    param([Parameter(Mandatory)][string]$BinaryPath)

    try
    {
        $output = & $BinaryPath --version 2>$null
        if ($LASTEXITCODE -eq 0 -and $output)
        {
            $firstLine = @($output | Select-Object -First 1)[0]
            $match = [regex]::Match($firstLine, '\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z\.-]+)?')
            if ($match.Success)
            {
                return $match.Value
            }
        }
    }
    catch
    {
    }

    $versionInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($BinaryPath)
    $candidate = if (-not [string]::IsNullOrWhiteSpace($versionInfo.ProductVersion))
    {
        $versionInfo.ProductVersion
    }
    else
    {
        $versionInfo.FileVersion
    }

    if ([string]::IsNullOrWhiteSpace($candidate))
    {
        throw "Could not determine version for '$BinaryPath'."
    }

    $metadataMatch = [regex]::Match($candidate, '\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z\.-]+)?')
    if (-not $metadataMatch.Success)
    {
        throw "Version '$candidate' for '$BinaryPath' was not in an expected format."
    }

    return $metadataMatch.Value
}

function Parse-SemanticVersion
{
    param([Parameter(Mandatory)][string]$Value)

    $match = [regex]::Match($Value, '^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?:\.\d+)?(?:-(?<prerelease>[0-9A-Za-z\.-]+))?$')
    if (-not $match.Success)
    {
        throw "Version '$Value' is not a supported semantic version format."
    }

    return [ordered]@{
        Major = [int]$match.Groups['major'].Value
        Minor = [int]$match.Groups['minor'].Value
        Patch = [int]$match.Groups['patch'].Value
        PreRelease = $match.Groups['prerelease'].Value
    }
}

function Compare-SemanticVersion
{
    param(
        [Parameter(Mandatory)][string]$Left,
        [Parameter(Mandatory)][string]$Right
    )

    $leftVersion = Parse-SemanticVersion -Value $Left
    $rightVersion = Parse-SemanticVersion -Value $Right

    foreach ($part in @('Major', 'Minor', 'Patch'))
    {
        if ($leftVersion[$part] -gt $rightVersion[$part])
        {
            return 1
        }

        if ($leftVersion[$part] -lt $rightVersion[$part])
        {
            return -1
        }
    }

    $leftPre = $leftVersion.PreRelease
    $rightPre = $rightVersion.PreRelease
    if ([string]::IsNullOrWhiteSpace($leftPre) -and [string]::IsNullOrWhiteSpace($rightPre))
    {
        return 0
    }

    if ([string]::IsNullOrWhiteSpace($leftPre))
    {
        return 1
    }

    if ([string]::IsNullOrWhiteSpace($rightPre))
    {
        return -1
    }

    $leftIdentifiers = $leftPre.Split('.', [System.StringSplitOptions]::RemoveEmptyEntries)
    $rightIdentifiers = $rightPre.Split('.', [System.StringSplitOptions]::RemoveEmptyEntries)
    $maxLength = [Math]::Max($leftIdentifiers.Length, $rightIdentifiers.Length)

    for ($index = 0; $index -lt $maxLength; $index++)
    {
        if ($index -ge $leftIdentifiers.Length)
        {
            return -1
        }

        if ($index -ge $rightIdentifiers.Length)
        {
            return 1
        }

        $leftIdentifier = $leftIdentifiers[$index]
        $rightIdentifier = $rightIdentifiers[$index]
        $leftIsNumeric = $leftIdentifier -match '^\d+$'
        $rightIsNumeric = $rightIdentifier -match '^\d+$'

        if ($leftIsNumeric -and $rightIsNumeric)
        {
            $leftNumeric = [System.Numerics.BigInteger]::Parse($leftIdentifier)
            $rightNumeric = [System.Numerics.BigInteger]::Parse($rightIdentifier)
            if ($leftNumeric -gt $rightNumeric)
            {
                return 1
            }

            if ($leftNumeric -lt $rightNumeric)
            {
                return -1
            }

            continue
        }

        if ($leftIsNumeric -and -not $rightIsNumeric)
        {
            return -1
        }

        if (-not $leftIsNumeric -and $rightIsNumeric)
        {
            return 1
        }

        $identifierComparison = [string]::CompareOrdinal($leftIdentifier, $rightIdentifier)
        if ($identifierComparison -gt 0)
        {
            return 1
        }

        if ($identifierComparison -lt 0)
        {
            return -1
        }
    }

    return 0
}

function Invoke-KustoCliInstall
{
    $architecture = Get-WindowsArchitecture
    $assetName = "kusto-win-$architecture.zip"
    Write-Verbose "Selecting release asset '$assetName' for quality '$Quality' from '$Repository'."

    $release = Get-ReleaseForQuality -Repo $Repository -SelectedQuality $Quality -AssetName $assetName
    Write-Verbose "Selected release '$($release.name)' ($($release.tag_name))."
    $releaseStatusLabel = Get-ReleaseStatusLabel -SelectedQuality $Quality -Release $release

    $asset = Get-ReleaseAsset -Release $release -AssetName $assetName
    if ($null -eq $asset)
    {
        throw "Release '$($release.name)' does not contain expected asset '$assetName'."
    }

    if ($Quality -eq 'Dev' -and -not $Force)
    {
        $confirmation = Read-Host "Dev quality skips archive attestation and Authenticode verification but still enforces checksums. Type YES to continue"
        if ($confirmation -cne 'YES')
        {
            throw 'Installation canceled by user.'
        }
    }

    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("kusto-install-" + [guid]::NewGuid().ToString('N'))
    $downloadPath = Join-Path $tempRoot $assetName
    $extractPath = Join-Path $tempRoot 'extract'

    Write-Verbose "Using temporary workspace '$tempRoot'."

    try
    {
        New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

        Invoke-StatusStep -Message "Downloading $releaseStatusLabel" -Action {
            $assetDownloadUri = Get-ReleaseAssetDownloadUri -Asset $asset
            Write-Verbose "Downloading release asset from '$assetDownloadUri' to '$downloadPath'."
            Invoke-GitHubAssetDownload -Uri $assetDownloadUri -OutFile $downloadPath
        }

        $checksumsAsset = Get-ReleaseAsset -Release $release -AssetName 'checksums.txt'
        if ($null -eq $checksumsAsset)
        {
            throw "Release '$($release.name)' did not include checksums.txt."
        }

        $checksumsPath = Join-Path $tempRoot 'checksums.txt'
        $checksumsDownloadUri = Get-ReleaseAssetDownloadUri -Asset $checksumsAsset
        Write-Verbose "Downloading checksums from '$checksumsDownloadUri' to '$checksumsPath'."
        Invoke-GitHubAssetDownload -Uri $checksumsDownloadUri -OutFile $checksumsPath

        $releaseMetadataPath = $null
        $releaseMetadataAsset = Get-ReleaseAsset -Release $release -AssetName 'release-metadata.json'
        if ($null -ne $releaseMetadataAsset)
        {
            $releaseMetadataPath = Join-Path $tempRoot 'release-metadata.json'
            $releaseMetadataDownloadUri = Get-ReleaseAssetDownloadUri -Asset $releaseMetadataAsset
            Write-Verbose "Downloading release metadata from '$releaseMetadataDownloadUri' to '$releaseMetadataPath'."
            Invoke-GitHubAssetDownload -Uri $releaseMetadataDownloadUri -OutFile $releaseMetadataPath
        }

        Invoke-StatusStep -Message 'Verifying asset checksums' -Action {
            $null = Assert-WindowsArchiveIntegrity -ArchivePath $downloadPath -AssetName $assetName -ChecksumsPath $checksumsPath -ReleaseMetadataPath $releaseMetadataPath
        }

        if ($Quality -ne 'Dev')
        {
            $bundleAsset = Get-ReleaseAsset -Release $release -AssetName 'attestations.jsonl'
            if ($null -eq $bundleAsset)
            {
                throw "Release '$($release.tag_name)' did not include attestations.jsonl."
            }
            $bundlePath = Join-Path $tempRoot 'attestations.jsonl'
            Invoke-GitHubAssetDownload -Uri (Get-ReleaseAssetDownloadUri -Asset $bundleAsset) -OutFile $bundlePath
            Invoke-StatusStep -Message 'Verifying archive provenance' -Action {
                Assert-WindowsArchiveAttestation -ArchivePath $downloadPath -BundlePath $bundlePath -Repo $Repository -Tag $release.tag_name -Architecture $architecture
            }
        }

        $extractedPayload = Expand-WindowsReleaseArchive -ArchivePath $downloadPath -DestinationPath $extractPath
        $downloadedBinaryPath = $extractedPayload.BinaryPath
        $extractDirectory = $extractedPayload.ExtractDirectory

        Assert-ExtractedPayloadComplete -ExtractDirectory $extractDirectory -RequiredFileNames @('kusto.exe', 'payload-manifest.json')
        $manifestPayloadFiles = @(Assert-PayloadManifestMatches -ExtractDirectory $extractDirectory)
        if ($Quality -ne 'Dev')
        {
            Invoke-StatusStep -Message 'Verifying asset provenance' -Action {
                $executablePayloadFiles = @(Get-WindowsExecutablePayloadFiles -PayloadFiles $manifestPayloadFiles)
                foreach ($payloadName in $executablePayloadFiles)
                {
                    $payloadPath = Join-Path $extractDirectory $payloadName
                    $null = Assert-WindowsBinaryTrust -BinaryPath $payloadPath -ExpectedSubject $ExpectedSignerSubject -ExpectedIssuerSha512Thumbprints $ExpectedSignerIssuerSha512Thumbprints -ExpectedParentIssuerSha512Thumbprints $ExpectedSignerParentIssuerSha512Thumbprints
                }
            }
        }
        else
        {
            Write-Host 'Checksums verified. Skipping archive attestation and Authenticode verification for the unsigned development build.'
        }

        Invoke-StatusStep -Message 'Validating packaged runtime' -Action {
            $smokePath = Join-Path $tempRoot 'chart-self-test.png'
            & $downloadedBinaryPath '_diag' 'chart-self-test' '--output' $smokePath | Out-Null
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $smokePath))
            {
                throw 'The downloaded Kusto CLI failed its packaged chart check.'
            }
        }

        $installDirectory = [System.IO.Path]::GetFullPath($TargetPath)
        Write-Verbose "Installing to '$installDirectory'."
        New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null

        $destinationPath = Join-Path $installDirectory 'kusto.exe'
        $downloadedVersion = Get-KustoVersionString -BinaryPath $downloadedBinaryPath
        $installedVersion = $downloadedVersion
        Write-Verbose "Downloaded kusto.exe version: '$downloadedVersion'."

        $shouldInstall = $true
        if (Test-Path $destinationPath)
        {
            $existingVersion = Get-KustoVersionString -BinaryPath $destinationPath
            $comparison = Compare-SemanticVersion -Left $downloadedVersion -Right $existingVersion
            Write-Verbose "Existing kusto.exe version at '$destinationPath': '$existingVersion'. Comparison result: $comparison."
            if ($comparison -le 0)
            {
                $shouldInstall = $false
                $installedVersion = $existingVersion
                Write-Host "Existing kusto.exe version '$existingVersion' is newer than or equal to downloaded version '$downloadedVersion'; skipping overwrite."
            }
        }

        if ($shouldInstall)
        {
            Invoke-StatusStep -Message "Installing $downloadedVersion to '$installDirectory'" -Action {
                Install-KustoPayload `
                    -SourceDirectory $extractDirectory `
                    -InstallDirectory $installDirectory `
                    -KnownPayloadFileNames $manifestPayloadFiles
            }
        }

        if ($UpdatePath)
        {
            $sessionPathUpdated = Ensure-PathContains -Entry $installDirectory -Target Process
            $userPathUpdated = Ensure-PathContains -Entry $installDirectory -Target User

            if ($sessionPathUpdated)
            {
                Write-Host "Added '$installDirectory' to current session PATH."
            }
            else
            {
                Write-Host "Current session PATH already contains '$installDirectory'."
            }

            if ($userPathUpdated)
            {
                Write-Host "Added '$installDirectory' to user PATH (will take effect in new terminal sessions)."
            }
            else
            {
                Write-Host "User PATH already contains '$installDirectory'."
            }
        }
        else
        {
            Write-Host "Skipped PATH updates because -UpdatePath was set to false."
        }

        $completionResult = Try-EnablePowerShellCompletion -CommandPath $destinationPath
        switch ($completionResult.Status)
        {
            'Enabled'
            {
                if ($completionResult.ProfileUpdated)
                {
                    Write-Host "Enabled PowerShell tab completion in '$($completionResult.ProfilePath)'. Restart PowerShell to load it."
                }
                else
                {
                    Write-Host "Updated PowerShell tab completion script at '$($completionResult.ScriptPath)'."
                }
            }
            'Unavailable' { Write-Host $completionResult.Message }
            'Failed' { Write-Warning "kusto was installed, but PowerShell tab completion could not be enabled automatically: $($completionResult.Message)" }
        }

        Write-Host "kusto $installedVersion is ready to use from '$installDirectory'." -ForegroundColor Green
    }
    finally
    {
        if (Test-Path $tempRoot)
        {
            Write-Verbose "Cleaning up temporary workspace '$tempRoot'."
            Remove-Item -Path $tempRoot -Recurse -Force
        }
    }
}

if (-not $NoExecute)
{
    Invoke-KustoCliInstall
}

# SIG # Begin signature block
# MII9KgYJKoZIhvcNAQcCoII9GzCCPRcCAQExDzANBglghkgBZQMEAgEFADB5Bgor
# BgEEAYI3AgEEoGswaTA0BgorBgEEAYI3AgEeMCYCAwEAAAQQH8w7YFlLCE63JNLG
# KX7zUQIBAAIBAAIBAAIBAAIBADAxMA0GCWCGSAFlAwQCAQUABCDT6gDl07DUWpWY
# sGJoH0+RUn+KAp8SSoKm/+CJaNgf1KCCIewwggXMMIIDtKADAgECAhBUmNLR1FsZ
# lUgTecgRwIeZMA0GCSqGSIb3DQEBDAUAMHcxCzAJBgNVBAYTAlVTMR4wHAYDVQQK
# ExVNaWNyb3NvZnQgQ29ycG9yYXRpb24xSDBGBgNVBAMTP01pY3Jvc29mdCBJZGVu
# dGl0eSBWZXJpZmljYXRpb24gUm9vdCBDZXJ0aWZpY2F0ZSBBdXRob3JpdHkgMjAy
# MDAeFw0yMDA0MTYxODM2MTZaFw00NTA0MTYxODQ0NDBaMHcxCzAJBgNVBAYTAlVT
# MR4wHAYDVQQKExVNaWNyb3NvZnQgQ29ycG9yYXRpb24xSDBGBgNVBAMTP01pY3Jv
# c29mdCBJZGVudGl0eSBWZXJpZmljYXRpb24gUm9vdCBDZXJ0aWZpY2F0ZSBBdXRo
# b3JpdHkgMjAyMDCCAiIwDQYJKoZIhvcNAQEBBQADggIPADCCAgoCggIBALORKgeD
# Bmf9np3gx8C3pOZCBH8Ppttf+9Va10Wg+3cL8IDzpm1aTXlT2KCGhFdFIMeiVPvH
# or+Kx24186IVxC9O40qFlkkN/76Z2BT2vCcH7kKbK/ULkgbk/WkTZaiRcvKYhOuD
# PQ7k13ESSCHLDe32R0m3m/nJxxe2hE//uKya13NnSYXjhr03QNAlhtTetcJtYmrV
# qXi8LW9J+eVsFBT9FMfTZRY33stuvF4pjf1imxUs1gXmuYkyM6Nix9fWUmcIxC70
# ViueC4fM7Ke0pqrrBc0ZV6U6CwQnHJFnni1iLS8evtrAIMsEGcoz+4m+mOJyoHI1
# vnnhnINv5G0Xb5DzPQCGdTiO0OBJmrvb0/gwytVXiGhNctO/bX9x2P29Da6SZEi3
# W295JrXNm5UhhNHvDzI9e1eM80UHTHzgXhgONXaLbZ7LNnSrBfjgc10yVpRnlyUK
# xjU9lJfnwUSLgP3B+PR0GeUw9gb7IVc+BhyLaxWGJ0l7gpPKWeh1R+g/OPTHU3mg
# trTiXFHvvV84wRPmeAyVWi7FQFkozA8kwOy6CXcjmTimthzax7ogttc32H83rwjj
# O3HbbnMbfZlysOSGM1l0tRYAe1BtxoYT2v3EOYI9JACaYNq6lMAFUSw0rFCZE4e7
# swWAsk0wAly4JoNdtGNz764jlU9gKL431VulAgMBAAGjVDBSMA4GA1UdDwEB/wQE
# AwIBhjAPBgNVHRMBAf8EBTADAQH/MB0GA1UdDgQWBBTIftJqhSobyhmYBAcnz1AQ
# T2ioojAQBgkrBgEEAYI3FQEEAwIBADANBgkqhkiG9w0BAQwFAAOCAgEAr2rd5hnn
# LZRDGU7L6VCVZKUDkQKL4jaAOxWiUsIWGbZqWl10QzD0m/9gdAmxIR6QFm3FJI9c
# Zohj9E/MffISTEAQiwGf2qnIrvKVG8+dBetJPnSgaFvlVixlHIJ+U9pW2UYXeZJF
# xBA2CFIpF8svpvJ+1Gkkih6PsHMNzBxKq7Kq7aeRYwFkIqgyuH4yKLNncy2RtNwx
# AQv3Rwqm8ddK7VZgxCwIo3tAsLx0J1KH1r6I3TeKiW5niB31yV2g/rarOoDXGpc8
# FzYiQR6sTdWD5jw4vU8w6VSp07YEwzJ2YbuwGMUrGLPAgNW3lbBeUU0i/OxYqujY
# lLSlLu2S3ucYfCFX3VVj979tzR/SpncocMfiWzpbCNJbTsgAlrPhgzavhgplXHT2
# 6ux6anSg8Evu75SjrFDyh+3XOjCDyft9V77l4/hByuVkrrOj7FjshZrM77nq81YY
# uVxzmq/FdxeDWds3GhhyVKVB0rYjdaNDmuV3fJZ5t0GNv+zcgKCf0Xd1WF81E+Al
# GmcLfc4l+gcK5GEh2NQc5QfGNpn0ltDGFf5Ozdeui53bFv0ExpK91IjmqaOqu/dk
# ODtfzAzQNb50GQOmxapMomE2gj4d8yu8l13bS3g7LfU772Aj6PXsCyM2la+YZr9T
# 03u4aUoqlmZpxJTG9F9urJh4iIAGXKKy7aIwggajMIIEi6ADAgECAhMzAA7BJ/c0
# go2+vRJZAAAADsEnMA0GCSqGSIb3DQEBDAUAMFoxCzAJBgNVBAYTAlVTMR4wHAYD
# VQQKExVNaWNyb3NvZnQgQ29ycG9yYXRpb24xKzApBgNVBAMTIk1pY3Jvc29mdCBJ
# RCBWZXJpZmllZCBDUyBBT0MgQ0EgMDQwHhcNMjYxMjA5MDU1OTIxWhcNMjYxMjEy
# MDU1OTIxWjBnMQswCQYDVQQGEwJVUzETMBEGA1UECBMKV2FzaGluZ3RvbjERMA8G
# A1UEBxMISXNzYXF1YWgxFzAVBgNVBAoTDkRhbWlhbiBFZHdhcmRzMRcwFQYDVQQD
# Ew5EYW1pYW4gRWR3YXJkczCCAaIwDQYJKoZIhvcNAQEBBQADggGPADCCAYoCggGB
# AIrLg/yuRQGzh7Qgy1Th6RaNZFjiC6pXYa0VFAI50SAcRFCfw5M+J8YzmRawy2Os
# ikQqGRynQPpgGN9UaPK48HeiX+LT/tAX7G5aupYPYGPrQds6Zy4Z7rSZNG2AXwGa
# vClaqfi0j7tzqKpJbHLZgtdA8CZ7Wjc+Q0TGlJ2knsowHEwu10ildESbVHHJfGJc
# WKErcesPOibxs6HNBgSEU6rpI9FLpSNXP2UFt/fxdx078n4bTXl7jPbc4GDiI5bV
# o0ExiqEGjqlkv+Awe3pKOh1WOzPF8y7pcTcdmWD9ytIRY7KgQ3arf2x+ExDzo2wl
# 2Si/01TUZyPZ2WH1naX6ZzWEIUDGG13hRzhS4I4rdB701J/X6L44YImPNR7vNyHb
# tKQCsTRKvjPGSozfRlq5Pn0qrT7puW4eT8Y2BJtRxDk/XB82N7hPEnV/dVFHEXbS
# GyZGiiQrrWLZEncDNXypglrJbc0WtTQKD57kz7TFKffJ7erAR2975gU5Hfu3Fj1o
# vwIDAQABo4IB0zCCAc8wDAYDVR0TAQH/BAIwADAOBgNVHQ8BAf8EBAMCB4AwOgYD
# VR0lBDMwMQYKKwYBBAGCN2EBAAYIKwYBBQUHAwMGGSsGAQQBgjdh8PiHLKGwwBPl
# htEVg5ShoiEwHQYDVR0OBBYEFK6Tm5aA8SI0rmtqXevqxo1U51bEMB8GA1UdIwQY
# MBaAFGslQd77a3z9GIAKLX+Pdl2qcz24MGcGA1UdHwRgMF4wXKBaoFiGVmh0dHA6
# Ly93d3cubWljcm9zb2Z0LmNvbS9wa2lvcHMvY3JsL01pY3Jvc29mdCUyMElEJTIw
# VmVyaWZpZWQlMjBDUyUyMEFPQyUyMENBJTIwMDQuY3JsMHQGCCsGAQUFBwEBBGgw
# ZjBkBggrBgEFBQcwAoZYaHR0cDovL3d3dy5taWNyb3NvZnQuY29tL3BraW9wcy9j
# ZXJ0cy9NaWNyb3NvZnQlMjBJRCUyMFZlcmlmaWVkJTIwQ1MlMjBBT0MlMjBDQSUy
# MDA0LmNydDBUBgNVHSAETTBLMEkGBFUdIAAwQTA/BggrBgEFBQcCARYzaHR0cDov
# L3d3dy5taWNyb3NvZnQuY29tL3BraW9wcy9Eb2NzL1JlcG9zaXRvcnkuaHRtMA0G
# CSqGSIb3DQEBDAUAA4ICAQCXfQ5g5Mn6ZZcOl6BBZJyeWfO/xBrSpi6QkVcKVCYR
# 5Gp5a2w6h2y0KHm9auZlt74tjUcDshMupD5ryY3Atu4b56tgMycwQ+FmQc4w0sn0
# mqgbXzjg6DXCxFrWT16+w1rb9gtRPDRWlh6RdUtHlmkBX5lmWe4fH9aC4oWYXEyq
# lhljSxJvtID9euNIR3v2z+8XqtW+VpOYg9XDRJwpzD763VG/qfwyS0ytLwPaUIdP
# UvHF58OqSMe72iR2O08YuUGHCgPfDqaahXveRq43TqCaCE7EER1+Rshn5dJp9BVD
# IuVPxbjJ8Jt8m5LJSTHNQkE6LtAM0BLu22H0hdFerUZy+miyVo/k6RD82erc+ic5
# QvbaX7FZtDJApL5By/Nu3LUvV/JGAiJoGj+a5YKQtW0nMpu66PQftLBP9p3EfHVu
# YugurUfk5zCKF3koqdp1fHRsKaVZ4txRblViXZqzY1mpGxqefXmedqqbToIu+7Th
# QFIuDfMASdrb+bgAYx1qUxOH9/pXP35fXJzAqNU/LZ1NcnByUv49novonpFfHGwf
# 4DRwC4/rMFE5W1ZCjGqTUF3N6+iWNK+7Y68y3KmQwU9cpEioy4vEYm9a19P66QYJ
# u/hwF8rEFjjpWwM4VxHlMDgIIx5ZJyqLuYlmUNDhgKjtHjWhDyyaoLcIP2Vo2+G2
# 9DCCBqMwggSLoAMCAQICEzMADsEn9zSCjb69ElkAAAAOwScwDQYJKoZIhvcNAQEM
# BQAwWjELMAkGA1UEBhMCVVMxHjAcBgNVBAoTFU1pY3Jvc29mdCBDb3Jwb3JhdGlv
# bjErMCkGA1UEAxMiTWljcm9zb2Z0IElEIFZlcmlmaWVkIENTIEFPQyBDQSAwNDAe
# Fw0yNjEyMDkwNTU5MjFaFw0yNjEyMTIwNTU5MjFaMGcxCzAJBgNVBAYTAlVTMRMw
# EQYDVQQIEwpXYXNoaW5ndG9uMREwDwYDVQQHEwhJc3NhcXVhaDEXMBUGA1UEChMO
# RGFtaWFuIEVkd2FyZHMxFzAVBgNVBAMTDkRhbWlhbiBFZHdhcmRzMIIBojANBgkq
# hkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAisuD/K5FAbOHtCDLVOHpFo1kWOILqldh
# rRUUAjnRIBxEUJ/Dkz4nxjOZFrDLY6yKRCoZHKdA+mAY31Ro8rjwd6Jf4tP+0Bfs
# blq6lg9gY+tB2zpnLhnutJk0bYBfAZq8KVqp+LSPu3OoqklsctmC10DwJntaNz5D
# RMaUnaSeyjAcTC7XSKV0RJtUccl8YlxYoStx6w86JvGzoc0GBIRTqukj0UulI1c/
# ZQW39/F3HTvyfhtNeXuM9tzgYOIjltWjQTGKoQaOqWS/4DB7eko6HVY7M8XzLulx
# Nx2ZYP3K0hFjsqBDdqt/bH4TEPOjbCXZKL/TVNRnI9nZYfWdpfpnNYQhQMYbXeFH
# OFLgjit0HvTUn9fovjhgiY81Hu83Idu0pAKxNEq+M8ZKjN9GWrk+fSqtPum5bh5P
# xjYEm1HEOT9cHzY3uE8SdX91UUcRdtIbJkaKJCutYtkSdwM1fKmCWsltzRa1NAoP
# nuTPtMUp98nt6sBHb3vmBTkd+7cWPWi/AgMBAAGjggHTMIIBzzAMBgNVHRMBAf8E
# AjAAMA4GA1UdDwEB/wQEAwIHgDA6BgNVHSUEMzAxBgorBgEEAYI3YQEABggrBgEF
# BQcDAwYZKwYBBAGCN2Hw+IcsobDAE+WG0RWDlKGiITAdBgNVHQ4EFgQUrpObloDx
# IjSua2pd6+rGjVTnVsQwHwYDVR0jBBgwFoAUayVB3vtrfP0YgAotf492XapzPbgw
# ZwYDVR0fBGAwXjBcoFqgWIZWaHR0cDovL3d3dy5taWNyb3NvZnQuY29tL3BraW9w
# cy9jcmwvTWljcm9zb2Z0JTIwSUQlMjBWZXJpZmllZCUyMENTJTIwQU9DJTIwQ0El
# MjAwNC5jcmwwdAYIKwYBBQUHAQEEaDBmMGQGCCsGAQUFBzAChlhodHRwOi8vd3d3
# Lm1pY3Jvc29mdC5jb20vcGtpb3BzL2NlcnRzL01pY3Jvc29mdCUyMElEJTIwVmVy
# aWZpZWQlMjBDUyUyMEFPQyUyMENBJTIwMDQuY3J0MFQGA1UdIARNMEswSQYEVR0g
# ADBBMD8GCCsGAQUFBwIBFjNodHRwOi8vd3d3Lm1pY3Jvc29mdC5jb20vcGtpb3Bz
# L0RvY3MvUmVwb3NpdG9yeS5odG0wDQYJKoZIhvcNAQEMBQADggIBAJd9DmDkyfpl
# lw6XoEFknJ5Z87/EGtKmLpCRVwpUJhHkanlrbDqHbLQoeb1q5mW3vi2NRwOyEy6k
# PmvJjcC27hvnq2AzJzBD4WZBzjDSyfSaqBtfOODoNcLEWtZPXr7DWtv2C1E8NFaW
# HpF1S0eWaQFfmWZZ7h8f1oLihZhcTKqWGWNLEm+0gP1640hHe/bP7xeq1b5Wk5iD
# 1cNEnCnMPvrdUb+p/DJLTK0vA9pQh09S8cXnw6pIx7vaJHY7Txi5QYcKA98OppqF
# e95GrjdOoJoITsQRHX5GyGfl0mn0FUMi5U/FuMnwm3ybkslJMc1CQTou0AzQEu7b
# YfSF0V6tRnL6aLJWj+TpEPzZ6tz6JzlC9tpfsVm0MkCkvkHL827ctS9X8kYCImga
# P5rlgpC1bScym7ro9B+0sE/2ncR8dW5i6C6tR+TnMIoXeSip2nV8dGwppVni3FFu
# VWJdmrNjWakbGp59eZ52qptOgi77tOFAUi4N8wBJ2tv5uABjHWpTE4f3+lc/fl9c
# nMCo1T8tnU1ycHJS/j2ei+iekV8cbB/gNHALj+swUTlbVkKMapNQXc3r6JY0r7tj
# rzLcqZDBT1ykSKjLi8Rib1rX0/rpBgm7+HAXysQWOOlbAzhXEeUwOAgjHlknKou5
# iWZQ0OGAqO0eNaEPLJqgtwg/ZWjb4bb0MIIHKDCCBRCgAwIBAgITMwAAABYxko2S
# AmV7mgAAAAAAFjANBgkqhkiG9w0BAQwFADBjMQswCQYDVQQGEwJVUzEeMBwGA1UE
# ChMVTWljcm9zb2Z0IENvcnBvcmF0aW9uMTQwMgYDVQQDEytNaWNyb3NvZnQgSUQg
# VmVyaWZpZWQgQ29kZSBTaWduaW5nIFBDQSAyMDIxMB4XDTI2MDMyNjE4MTEyOVoX
# DTMxMDMyNjE4MTEyOVowWjELMAkGA1UEBhMCVVMxHjAcBgNVBAoTFU1pY3Jvc29m
# dCBDb3Jwb3JhdGlvbjErMCkGA1UEAxMiTWljcm9zb2Z0IElEIFZlcmlmaWVkIENT
# IEFPQyBDQSAwNDCCAiIwDQYJKoZIhvcNAQEBBQADggIPADCCAgoCggIBAMpV+sjb
# 6Akwz/RtDk5Uo1284BLMttRQy9e5/5WXtga6h89pkdWjeAwcXmKdP4YxKkhx8hn2
# q1dTVQbryvLy81tC04vg2bfSJ9emojX4HKIBYs7VhPRafMbtc866hN55aw1m/kWa
# PEKxF4Fm/LPLMLJdlu7URB8nFZMfh5tTC0CJb2uox/14OP/BiGIR8214lXdkV6Js
# PbO0Iev0mEV133tducIeBChMipzTZfnGVEq1QYFr7460cEGOIn+7AGfNOSq7gWOl
# mNB4m2uZ1r66vUJPaN+VYgH/Kmfu7tX229b3Alsli38fYS0nQY41bElntMS7yNY+
# Kd047eXM8/tS3NL+ZUNX3ge5xZqW2aytrrNIbwGgQnzsgzxBJvu9+b87jUWFiRS/
# z1YiPkRLY7iTHKIxJ973kIyK8K5itE/aEq/Ht6A8ytaAMMGTEwuCspk72FE1Qyby
# +TfDlv1KiAc7IlWHHIWbxoVd8jGCoMXhLSDhuFuGfOWOZKUIuW6YxlxcUYOOkXa0
# 2gC7dUYUZi0e1NI1Uq9mmAHdvjKdqgORs9/5aDjnbeO3hWd5qwGBmELWytkjY0Kc
# IEF+CMurTimoQoBYSiHJbYrb0pKSQe+3lVoTVpzdi36jKI7MxLnu1fBAMksa8uD8
# 5cU7RU29zMOd18h9dgTEH9pvY+4xLB3lUgE7AgMBAAGjggHcMIIB2DAOBgNVHQ8B
# Af8EBAMCAYYwEAYJKwYBBAGCNxUBBAMCAQAwHQYDVR0OBBYEFGslQd77a3z9GIAK
# LX+Pdl2qcz24MFQGA1UdIARNMEswSQYEVR0gADBBMD8GCCsGAQUFBwIBFjNodHRw
# Oi8vd3d3Lm1pY3Jvc29mdC5jb20vcGtpb3BzL0RvY3MvUmVwb3NpdG9yeS5odG0w
# GQYJKwYBBAGCNxQCBAweCgBTAHUAYgBDAEEwEgYDVR0TAQH/BAgwBgEB/wIBADAf
# BgNVHSMEGDAWgBTZQSmwDw9jbO9p1/XNKZ6kSGow5jBwBgNVHR8EaTBnMGWgY6Bh
# hl9odHRwOi8vd3d3Lm1pY3Jvc29mdC5jb20vcGtpb3BzL2NybC9NaWNyb3NvZnQl
# MjBJRCUyMFZlcmlmaWVkJTIwQ29kZSUyMFNpZ25pbmclMjBQQ0ElMjAyMDIxLmNy
# bDB9BggrBgEFBQcBAQRxMG8wbQYIKwYBBQUHMAKGYWh0dHA6Ly93d3cubWljcm9z
# b2Z0LmNvbS9wa2lvcHMvY2VydHMvTWljcm9zb2Z0JTIwSUQlMjBWZXJpZmllZCUy
# MENvZGUlMjBTaWduaW5nJTIwUENBJTIwMjAyMS5jcnQwDQYJKoZIhvcNAQEMBQAD
# ggIBAAbVUF5UdNVEGWOVxkPciIzHA/IyNDIs1oSdW7mY4ObaFEEl8fwawEsBOasc
# BzwXjuOaTkKelQ+IiC4JvDpn8pWPgOyiKrbbw1Iswt7AV8YyuLu7A0YshILlxyny
# 9R0AMMQixLZ0T5Aj07CQOm/de5QPt36ECBwtVww6XUCx8Rm2xl6eEa9JhSub8W4u
# rQGoQYv0Zczlz4ej2ryj5Wf9L4ZZA3bL6CRE7XmzSQjTmdSmr904PiuL2uBWzq2K
# kR3RhmoaAP4Jk2JplasNM5Bs0+dx3YX2o6xRrbSaJiu6hPk/AkBoj5BCJMTZkl4w
# k6Q6nOFNSCpUxnBmJ0RRkoKq51p5ADTxbCeRAx8rIfNpTyPjxQtxTiFTC8yy/t9K
# 6s570YB1FAI+8XxZxIrmgMd7xVUkzi2/oooKb3UeovH0lqYGBEjpHZJ9jee7boQb
# Oe7SsKD/vr3PzFabg9VwLZlovpWUpWoWnU2w3xiozJ/m35tsZVvT2egUpwkb9TDI
# aXFGZAGV94FRDHn/K2XNnOwSeGskX19MB+N7yPc51fmUSd49MVAtGW/NkUGpRech
# 5Aq/d8dCML2bZ+j9nTUMgj+qnd3wuEZVRbQEIbTh9HAck0fyKqoIb+qh8y/6TKbY
# DEEOcfM2BGMvrQk4WIGCK6u8uFhA2EH3kpaiMUDqyFCeCCQxMIIHnjCCBYagAwIB
# AgITMwAAAAeHozSje6WOHAAAAAAABzANBgkqhkiG9w0BAQwFADB3MQswCQYDVQQG
# EwJVUzEeMBwGA1UEChMVTWljcm9zb2Z0IENvcnBvcmF0aW9uMUgwRgYDVQQDEz9N
# aWNyb3NvZnQgSWRlbnRpdHkgVmVyaWZpY2F0aW9uIFJvb3QgQ2VydGlmaWNhdGUg
# QXV0aG9yaXR5IDIwMjAwHhcNMjEwNDAxMjAwNTIwWhcNMzYwNDAxMjAxNTIwWjBj
# MQswCQYDVQQGEwJVUzEeMBwGA1UEChMVTWljcm9zb2Z0IENvcnBvcmF0aW9uMTQw
# MgYDVQQDEytNaWNyb3NvZnQgSUQgVmVyaWZpZWQgQ29kZSBTaWduaW5nIFBDQSAy
# MDIxMIICIjANBgkqhkiG9w0BAQEFAAOCAg8AMIICCgKCAgEAsvDArxmIKOLdVHpM
# SWxpCFUJtFL/ekr4weslKPdnF3cpTeuV8veqtmKVgok2rO0D05BpyvUDCg1wdsoE
# tuxACEGcgHfjPF/nZsOkg7c0mV8hpMT/GvB4uhDvWXMIeQPsDgCzUGzTvoi76YDp
# xDOxhgf8JuXWJzBDoLrmtThX01CE1TCCvH2sZD/+Hz3RDwl2MsvDSdX5rJDYVuR3
# bjaj2QfzZFmwfccTKqMAHlrz4B7ac8g9zyxlTpkTuJGtFnLBGasoOnn5NyYlf0xF
# 9/bjVRo4Gzg2Yc7KR7yhTVNiuTGH5h4eB9ajm1OCShIyhrKqgOkc4smz6obxO+Hx
# KeJ9bYmPf6KLXVNLz8UaeARo0BatvJ82sLr2gqlFBdj1sYfqOf00Qm/3B4XGFPDK
# /H04kteZEZsBRc3VT2d/iVd7OTLpSH9yCORV3oIZQB/Qr4nD4YT/lWkhVtw2v2s0
# TnRJubL/hFMIQa86rcaGMhNsJrhysLNNMeBhiMezU1s5zpusf54qlYu2v5sZ5zL0
# KvBDLHtL8F9gn6jOy3v7Jm0bbBHjrW5yQW7S36ALAt03QDpwW1JG1Hxu/FUXJbBO
# 2AwwVG4Fre+ZQ5Od8ouwt59FpBxVOBGfN4vN2m3fZx1gqn52GvaiBz6ozorgIEjn
# +PhUXILhAV5Q/ZgCJ0u2+ldFGjcCAwEAAaOCAjUwggIxMA4GA1UdDwEB/wQEAwIB
# hjAQBgkrBgEEAYI3FQEEAwIBADAdBgNVHQ4EFgQU2UEpsA8PY2zvadf1zSmepEhq
# MOYwVAYDVR0gBE0wSzBJBgRVHSAAMEEwPwYIKwYBBQUHAgEWM2h0dHA6Ly93d3cu
# bWljcm9zb2Z0LmNvbS9wa2lvcHMvRG9jcy9SZXBvc2l0b3J5Lmh0bTAZBgkrBgEE
# AYI3FAIEDB4KAFMAdQBiAEMAQTAPBgNVHRMBAf8EBTADAQH/MB8GA1UdIwQYMBaA
# FMh+0mqFKhvKGZgEByfPUBBPaKiiMIGEBgNVHR8EfTB7MHmgd6B1hnNodHRwOi8v
# d3d3Lm1pY3Jvc29mdC5jb20vcGtpb3BzL2NybC9NaWNyb3NvZnQlMjBJZGVudGl0
# eSUyMFZlcmlmaWNhdGlvbiUyMFJvb3QlMjBDZXJ0aWZpY2F0ZSUyMEF1dGhvcml0
# eSUyMDIwMjAuY3JsMIHDBggrBgEFBQcBAQSBtjCBszCBgQYIKwYBBQUHMAKGdWh0
# dHA6Ly93d3cubWljcm9zb2Z0LmNvbS9wa2lvcHMvY2VydHMvTWljcm9zb2Z0JTIw
# SWRlbnRpdHklMjBWZXJpZmljYXRpb24lMjBSb290JTIwQ2VydGlmaWNhdGUlMjBB
# dXRob3JpdHklMjAyMDIwLmNydDAtBggrBgEFBQcwAYYhaHR0cDovL29uZW9jc3Au
# bWljcm9zb2Z0LmNvbS9vY3NwMA0GCSqGSIb3DQEBDAUAA4ICAQB/JSqe/tSr6t1m
# CttXI0y6XmyQ41uGWzl9xw+WYhvOL47BV09Dgfnm/tU4ieeZ7NAR5bguorTCNr58
# HOcA1tcsHQqt0wJsdClsu8bpQD9e/al+lUgTUJEV80Xhco7xdgRrehbyhUf4pkeA
# hBEjABvIUpD2LKPho5Z4DPCT5/0TlK02nlPwUbv9URREhVYCtsDM+31OFU3fDV8B
# mQXv5hT2RurVsJHZgP4y26dJDVF+3pcbtvh7R6NEDuYHYihfmE2HdQRq5jRvLE1E
# b59PYwISFCX2DaLZ+zpU4bX0I16ntKq4poGOFaaKtjIA1vRElItaOKcwtc04CBrX
# SfyL2Op6mvNIxTk4OaswIkTXbFL81ZKGD+24uMCwo/pLNhn7VHLfnxlMVzHQVL+b
# Ha9KhTyzwdG/L6uderJQn0cGpLQMStUuNDArxW2wF16QGZ1NtBWgKA8Kqv48M8Hf
# FqNifN6+zt6J0GwzvU8g0rYGgTZR8zDEIJfeZxwWDHpSxB5FJ1VVU1LIAtB7o9PX
# bjXzGifaIMYTzU4YKt4vMNwwBmetQDHhdAtTPplOXrnI9SI6HeTtjDD3iUN/7ygb
# ahmYOHk7VB7fwT4ze+ErCbMh6gHV1UuXPiLciloNxH6K4aMfZN1oLVk6YFeIJEok
# uPgNPa6EnTiOL60cPqfny+Fq8UiuZzGCGpQwghqQAgEBMHEwWjELMAkGA1UEBhMC
# VVMxHjAcBgNVBAoTFU1pY3Jvc29mdCBDb3Jwb3JhdGlvbjErMCkGA1UEAxMiTWlj
# cm9zb2Z0IElEIFZlcmlmaWVkIENTIEFPQyBDQSAwNAITMwAOwSf3NIKNvr0SWQAA
# AA7BJzANBglghkgBZQMEAgEFAKBeMBAGCisGAQQBgjcCAQwxAjAAMBkGCSqGSIb3
# DQEJAzEMBgorBgEEAYI3AgEEMC8GCSqGSIb3DQEJBDEiBCDYqJ5qD5F3pJwAMhky
# wBjzN04tgMbseiwmyVcSSoj+ozANBgkqhkiG9w0BAQEFAASCAYAJgITYij/OTT7N
# F7sHeFAZ0HrCFbaSuef3Gu9yGeV2TFwMWS4ZCsaLX17noWAFU+VqPXQwjI+GlGn7
# d3tyeagsCZl62RXmdJmaYHt9DesiTKQsmZ453gAkaSX+MaWjwSXic1d1QmXL1oTY
# n+jGNFC3KlaVN/min+bvA8+IUKKIIsuhqO+5dggzEASCZj266PUwvWLx7y1dF9pw
# y5fhEv/y5m6Q1ADtNSqtxHnnPftuXbB4mkE0PBQP5qgNgDLXszqygv/n1NSE0nYo
# ACZ/fPbOZvFUtOCKV7IOCUrR8xAUK8UmCkC5R9Yh6AYqb3bx9H4JKhWrR5TT/kaX
# yAkMf7l2MaqDLMpMahJh5gHDrokYdEX2EZQnjZPoWeVTM4YhxdlMAi9dYMx6+aaj
# PtttL1s+xmJ8VfDk1g8r5+d4fL1RDsm2R6GuzORWRzuzTCiI5ZkC/6x5EDmDJfOi
# GvczdAOCwJsHxLcs8aIueZtN7MVewHbzySecsx/cR6pXnjqmWHahghgUMIIYEAYK
# KwYBBAGCNwMDATGCGAAwghf8BgkqhkiG9w0BBwKgghftMIIX6QIBAzEPMA0GCWCG
# SAFlAwQCAQUAMIIBYgYLKoZIhvcNAQkQAQSgggFRBIIBTTCCAUkCAQEGCisGAQQB
# hFkKAwEwMTANBglghkgBZQMEAgEFAAQglp3g7n5J0CmL9AfN0cj5Zs+wg9zjB8Pt
# bTb1IbQDHRUCBmr83+AksRgTMjAyNjEyMTEwMjA5MDQuMzg5WjAEgAIB9KCB4aSB
# 3jCB2zELMAkGA1UEBhMCVVMxEzARBgNVBAgTCldhc2hpbmd0b24xEDAOBgNVBAcT
# B1JlZG1vbmQxHjAcBgNVBAoTFU1pY3Jvc29mdCBDb3Jwb3JhdGlvbjElMCMGA1UE
# CxMcTWljcm9zb2Z0IEFtZXJpY2EgT3BlcmF0aW9uczEnMCUGA1UECxMeblNoaWVs
# ZCBUU1MgRVNOOjdEMDAtMDVFMC1EOTQ3MTUwMwYDVQQDEyxNaWNyb3NvZnQgUHVi
# bGljIFJTQSBUaW1lIFN0YW1waW5nIEF1dGhvcml0eaCCDyEwggeCMIIFaqADAgEC
# AhMzAAAABeXPD/9mLsmHAAAAAAAFMA0GCSqGSIb3DQEBDAUAMHcxCzAJBgNVBAYT
# AlVTMR4wHAYDVQQKExVNaWNyb3NvZnQgQ29ycG9yYXRpb24xSDBGBgNVBAMTP01p
# Y3Jvc29mdCBJZGVudGl0eSBWZXJpZmljYXRpb24gUm9vdCBDZXJ0aWZpY2F0ZSBB
# dXRob3JpdHkgMjAyMDAeFw0yMDExMTkyMDMyMzFaFw0zNTExMTkyMDQyMzFaMGEx
# CzAJBgNVBAYTAlVTMR4wHAYDVQQKExVNaWNyb3NvZnQgQ29ycG9yYXRpb24xMjAw
# BgNVBAMTKU1pY3Jvc29mdCBQdWJsaWMgUlNBIFRpbWVzdGFtcGluZyBDQSAyMDIw
# MIICIjANBgkqhkiG9w0BAQEFAAOCAg8AMIICCgKCAgEAnnznUmP94MWfBX1jtQYi
# oxwe1+eXM9ETBb1lRkd3kcFdcG9/sqtDlwxKoVIcaqDb+omFio5DHC4RBcbyQHjX
# CwMk/l3TOYtgoBjxnG/eViS4sOx8y4gSq8Zg49REAf5huXhIkQRKe3Qxs8Sgp02K
# HAznEa/Ssah8nWo5hJM1xznkRsFPu6rfDHeZeG1Wa1wISvlkpOQooTULFm809Z0Z
# YlQ8Lp7i5F9YciFlyAKwn6yjN/kR4fkquUWfGmMopNq/B8U/pdoZkZZQbxNlqJOi
# BGgCWpx69uKqKhTPVi3gVErnc/qi+dR8A2MiAz0kN0nh7SqINGbmw5OIRC0EsZ31
# WF3Uxp3GgZwetEKxLms73KG/Z+MkeuaVDQQheangOEMGJ4pQZH55ngI0Tdy1bi69
# INBV5Kn2HVJo9XxRYR/JPGAaM6xGl57Ei95HUw9NV/uC3yFjrhc087qLJQawSC3x
# zY/EXzsT4I7sDbxOmM2rl4uKK6eEpurRduOQ2hTkmG1hSuWYBunFGNv21Kt4N20A
# KmbeuSnGnsBCd2cjRKG79+TX+sTehawOoxfeOO/jR7wo3liwkGdzPJYHgnJ54Uxb
# ckF914AqHOiEV7xTnD1a69w/UTxwjEugpIPMIIE67SFZ2PMo27xjlLAHWW3l1CEA
# FjLNHd3EQ79PUr8FUXetXr0CAwEAAaOCAhswggIXMA4GA1UdDwEB/wQEAwIBhjAQ
# BgkrBgEEAYI3FQEEAwIBADAdBgNVHQ4EFgQUa2koOjUvSGNAz3vYr0npPtk92yEw
# VAYDVR0gBE0wSzBJBgRVHSAAMEEwPwYIKwYBBQUHAgEWM2h0dHA6Ly93d3cubWlj
# cm9zb2Z0LmNvbS9wa2lvcHMvRG9jcy9SZXBvc2l0b3J5Lmh0bTATBgNVHSUEDDAK
# BggrBgEFBQcDCDAZBgkrBgEEAYI3FAIEDB4KAFMAdQBiAEMAQTAPBgNVHRMBAf8E
# BTADAQH/MB8GA1UdIwQYMBaAFMh+0mqFKhvKGZgEByfPUBBPaKiiMIGEBgNVHR8E
# fTB7MHmgd6B1hnNodHRwOi8vd3d3Lm1pY3Jvc29mdC5jb20vcGtpb3BzL2NybC9N
# aWNyb3NvZnQlMjBJZGVudGl0eSUyMFZlcmlmaWNhdGlvbiUyMFJvb3QlMjBDZXJ0
# aWZpY2F0ZSUyMEF1dGhvcml0eSUyMDIwMjAuY3JsMIGUBggrBgEFBQcBAQSBhzCB
# hDCBgQYIKwYBBQUHMAKGdWh0dHA6Ly93d3cubWljcm9zb2Z0LmNvbS9wa2lvcHMv
# Y2VydHMvTWljcm9zb2Z0JTIwSWRlbnRpdHklMjBWZXJpZmljYXRpb24lMjBSb290
# JTIwQ2VydGlmaWNhdGUlMjBBdXRob3JpdHklMjAyMDIwLmNydDANBgkqhkiG9w0B
# AQwFAAOCAgEAX4h2x35ttVoVdedMeGj6TuHYRJklFaW4sTQ5r+k77iB79cSLNe+G
# zRjv4pVjJviceW6AF6ycWoEYR0LYhaa0ozJLU5Yi+LCmcrdovkl53DNt4EXs87KD
# ogYb9eGEndSpZ5ZM74LNvVzY0/nPISHz0Xva71QjD4h+8z2XMOZzY7YQ0Psw+ety
# NZ1CesufU211rLslLKsO8F2aBs2cIo1k+aHOhrw9xw6JCWONNboZ497mwYW5EfN0
# W3zL5s3ad4Xtm7yFM7Ujrhc0aqy3xL7D5FR2J7x9cLWMq7eb0oYioXhqV2tgFqbK
# HeDick+P8tHYIFovIP7YG4ZkJWag1H91KlELGWi3SLv10o4KGag42pswjybTi4to
# QcC/irAodDW8HNtX+cbz0sMptFJK+KObAnDFHEsukxD+7jFfEV9Hh/+CSxKRsmnu
# iovCWIOb+H7DRon9TlxydiFhvu88o0w35JkNbJxTk4MhF/KgaXn0GxdH8elEa2Im
# q45gaa8D+mTm8LWVydt4ytxYP/bqjN49D9NZ81coE6aQWm88TwIf4R4YZbOpMKN0
# CyejaPNN41LGXHeCUMYmBx3PkP8ADHD1J2Cr/6tjuOOCztfp+o9Nc+ZoIAkpUcA/
# X2gSMkgHAPUvIdtoSAHEUKiBhI6JQivRepyvWcl+JYbYbBh7pmgAXVswggeXMIIF
# f6ADAgECAhMzAAAAXyrk+CNFvBpJAAAAAABfMA0GCSqGSIb3DQEBDAUAMGExCzAJ
# BgNVBAYTAlVTMR4wHAYDVQQKExVNaWNyb3NvZnQgQ29ycG9yYXRpb24xMjAwBgNV
# BAMTKU1pY3Jvc29mdCBQdWJsaWMgUlNBIFRpbWVzdGFtcGluZyBDQSAyMDIwMB4X
# DTI2MDkxNzE4NTcyNVoXDTI3MDkxNDE4NTcyNVowgdsxCzAJBgNVBAYTAlVTMRMw
# EQYDVQQIEwpXYXNoaW5ndG9uMRAwDgYDVQQHEwdSZWRtb25kMR4wHAYDVQQKExVN
# aWNyb3NvZnQgQ29ycG9yYXRpb24xJTAjBgNVBAsTHE1pY3Jvc29mdCBBbWVyaWNh
# IE9wZXJhdGlvbnMxJzAlBgNVBAsTHm5TaGllbGQgVFNTIEVTTjo3RDAwLTA1RTAt
# RDk0NzE1MDMGA1UEAxMsTWljcm9zb2Z0IFB1YmxpYyBSU0EgVGltZSBTdGFtcGlu
# ZyBBdXRob3JpdHkwggIiMA0GCSqGSIb3DQEBAQUAA4ICDwAwggIKAoICAQDnVJfD
# XnS7N1UNpKD3LzU3QoXX76YDBak2lFCAXysRz01aKzCEq0qBF6uH4+NdIduLAiqV
# m9fi7pXBEN02Y2jagFF+J4TEatM3DnqRosIHfXBW/IEy3kvGLiGQhzbUST6mgDNT
# 0SFGCxSvsxglAspwEvTsYZff88Z1Kss1OSDFpTP/ahm9yZLh/yqqhUE5SHbaJrtA
# Ukc9Q5rXaajEabN7bwW734nG2jyQsRn0az0rYJNisvGzopI/XRbCOi4CPZ9KCofY
# 86hvd66KDMvCmaPpiH4p0m7Q1gE1+gQFMktXuQ/HkehleRJ/9jPeH0b1dA0Vw2Jt
# Oq2mRHw+l2Ngx1Em+egRVr/y+t9zmxu5ismRV5n0fXodVQYOwMdY+8ufUxLExODh
# N3cm/pjm2cCeX/IfGJAWUTXNb9zZ8p9i8P5lxJ4oRi9ROanfX9tnRXymYQ4P0gve
# AQJvtrpwaGwxm+nODpZQ2lbroLAv+bkxcsTOszSok2dhQXVGRpDwhi4ZjN0k9/Tq
# LQK7914SyJktuGQJxkbdZWP8m4GNhCIqXw4rCqz/9BrCfs5zLFTVxYvcnfvHo+1r
# oLIqvFnauuIUEyAgMkckgMniTA+Ke+WRQNvAueOjSGzRKaL3Td6YN0b0gf+9cbM9
# KIUi96H7myDd6JdhuSWR8dhk4zmZE/mwToZdXQIDAQABo4IByzCCAccwHQYDVR0O
# BBYEFFKHTw3RLnp4xXmi9vYKgO/8OVrcMB8GA1UdIwQYMBaAFGtpKDo1L0hjQM97
# 2K9J6T7ZPdshMGwGA1UdHwRlMGMwYaBfoF2GW2h0dHA6Ly93d3cubWljcm9zb2Z0
# LmNvbS9wa2lvcHMvY3JsL01pY3Jvc29mdCUyMFB1YmxpYyUyMFJTQSUyMFRpbWVz
# dGFtcGluZyUyMENBJTIwMjAyMC5jcmwweQYIKwYBBQUHAQEEbTBrMGkGCCsGAQUF
# BzAChl1odHRwOi8vd3d3Lm1pY3Jvc29mdC5jb20vcGtpb3BzL2NlcnRzL01pY3Jv
# c29mdCUyMFB1YmxpYyUyMFJTQSUyMFRpbWVzdGFtcGluZyUyMENBJTIwMjAyMC5j
# cnQwDAYDVR0TAQH/BAIwADAWBgNVHSUBAf8EDDAKBggrBgEFBQcDCDAOBgNVHQ8B
# Af8EBAMCB4AwZgYDVR0gBF8wXTBRBgwrBgEEAYI3TIN9AQEwQTA/BggrBgEFBQcC
# ARYzaHR0cDovL3d3dy5taWNyb3NvZnQuY29tL3BraW9wcy9Eb2NzL1JlcG9zaXRv
# cnkuaHRtMAgGBmeBDAEEAjANBgkqhkiG9w0BAQwFAAOCAgEAMaJXDO66NeEKKad9
# MWk1RCgFCQbQDV9aXj8riioUKHr8kr7Fl0DjYY0aghnlBvGWzhwxMMd8QIev4Dln
# Mhn0Bk4O8eQ+u9MBu0rfB1rKQO9tYsL4s/RJmncel5qpff34xKiOyWb4CiqmrBAH
# TFrMGtn95LYCFqgo1d3RyguEn0SfDOE7T8LsWAYb64tZLmoFDvvrq+mC4SNt+02K
# 9Tmh2j1heU+49uaEdEnAFyFlIVss1X/0l1x7qcPN0bnX2juw4nDMAhIsNOWFc3Z7
# Mfg2pEikVij07aq+M1d80Oiimoeh6DQGgM9px2i6IlOtngXYXJhLWXBBatjUJLfr
# bO6SEVZ6UGI6TwcLF/Jcs+eSsooh3Eh6ARUfP/YjNyHFBVz2OTZ36ZRl1Q9IbJph
# kEAZhhj9d1Xn/sbq8Ldahnh25xOgJLOEjiTenxOV+eyAxpK5Db8yvK5tfvDqO8/H
# T41eFi5L1E5zLZKC3zjqr7MDOFYzZoVqnCZ/9oa9Qi0+OIRx02QR/BOEYuGU7an4
# 0UMDx5YBfr1UI2KAYBSF7L08UmRtiy1ssTEZMsQkHaaZY+mVJ1A2OIo/XMTmT2XF
# bJ2o/1SzC+9gxx71CaEvV1mhTJ7tjQG4PNScBo+gomN7ckP27R1gNNR3GqLsPQVl
# sjhDSOXgLkv1S0bB8qouEx0VwyMxggdGMIIHQgIBATB4MGExCzAJBgNVBAYTAlVT
# MR4wHAYDVQQKExVNaWNyb3NvZnQgQ29ycG9yYXRpb24xMjAwBgNVBAMTKU1pY3Jv
# c29mdCBQdWJsaWMgUlNBIFRpbWVzdGFtcGluZyBDQSAyMDIwAhMzAAAAXyrk+CNF
# vBpJAAAAAABfMA0GCWCGSAFlAwQCAQUAoIIEnzARBgsqhkiG9w0BCRACDzECBQAw
# GgYJKoZIhvcNAQkDMQ0GCyqGSIb3DQEJEAEEMBwGCSqGSIb3DQEJBTEPFw0yNjEy
# MTEwMjA5MDRaMC8GCSqGSIb3DQEJBDEiBCBV0rghimOJGZCGAEqoBzzEFt21b25V
# 6e3FqmP3nqbEXjCBuQYLKoZIhvcNAQkQAi8xgakwgaYwgaMwgaAEIGz2CX6rV/SA
# 4NKFJPRKsLdQXmycedbifzBeUsdbLiXDMHwwZaRjMGExCzAJBgNVBAYTAlVTMR4w
# HAYDVQQKExVNaWNyb3NvZnQgQ29ycG9yYXRpb24xMjAwBgNVBAMTKU1pY3Jvc29m
# dCBQdWJsaWMgUlNBIFRpbWVzdGFtcGluZyBDQSAyMDIwAhMzAAAAXyrk+CNFvBpJ
# AAAAAABfMIIDYQYLKoZIhvcNAQkQAhIxggNQMIIDTKGCA0gwggNEMIICLAIBATCC
# AQmhgeGkgd4wgdsxCzAJBgNVBAYTAlVTMRMwEQYDVQQIEwpXYXNoaW5ndG9uMRAw
# DgYDVQQHEwdSZWRtb25kMR4wHAYDVQQKExVNaWNyb3NvZnQgQ29ycG9yYXRpb24x
# JTAjBgNVBAsTHE1pY3Jvc29mdCBBbWVyaWNhIE9wZXJhdGlvbnMxJzAlBgNVBAsT
# Hm5TaGllbGQgVFNTIEVTTjo3RDAwLTA1RTAtRDk0NzE1MDMGA1UEAxMsTWljcm9z
# b2Z0IFB1YmxpYyBSU0EgVGltZSBTdGFtcGluZyBBdXRob3JpdHmiIwoBATAHBgUr
# DgMCGgMVAHEJOt7wvLuYy68AiPJTS+6G8uxvoGcwZaRjMGExCzAJBgNVBAYTAlVT
# MR4wHAYDVQQKExVNaWNyb3NvZnQgQ29ycG9yYXRpb24xMjAwBgNVBAMTKU1pY3Jv
# c29mdCBQdWJsaWMgUlNBIFRpbWVzdGFtcGluZyBDQSAyMDIwMA0GCSqGSIb3DQEB
# CwUAAgUA7sWwlDAiGA8yMDI2MTIxMDIzMTMyNFoYDzIwMjYxMjExMjMxMzI0WjB3
# MD0GCisGAQQBhFkKBAExLzAtMAoCBQDuxbCUAgEAMAoCAQACAgbEAgH/MAcCAQAC
# AhJ4MAoCBQDuxwIUAgEAMDYGCisGAQQBhFkKBAIxKDAmMAwGCisGAQQBhFkKAwKg
# CjAIAgEAAgMHoSChCjAIAgEAAgMBhqAwDQYJKoZIhvcNAQELBQADggEBADW/SDw3
# A1FPgMn2EjuRacm2eVf7du4cXdArXU+4isQTp/bvp8BCu2DIGtcpifDds6FPoYHY
# taKWmxM6MDrgrmWmi3R8aIddXRgARiarymPK7QAe/oOqhY/FNCB7gzqEjk4K8/WS
# bNapGv3wGDLCmi7U9jvgSudLnFTuBQYCeUXbpCCzlNm2F2rMPIbu/jINT0PmxyRs
# cvkzDTDIs0crzKW9At3GBWyJ877D/I8mV/Wi9dfhTS8gIb5mtC8RwiGYSszXmQi/
# cfytl3vgEkJ+z6TzNKEAwD/PO+3FVaKuj2h8o1R1u6Bl2RG9/R1yC1/G0nqfdZpL
# s2ZShF/h2sIHLakwDQYJKoZIhvcNAQEBBQAEggIAwtPKcdZgRZGnvZpskrzgq0bo
# MA5j+Qv02DbLelr/QeieDO3QSjTnB9p9O4efbH6bSZ1EJDGjdgwD584dX3KzxPvQ
# 0WLTx5KU9K6qirVguaVjyUxZ+g5uB7vaUP/1yiWuw4uI+x1+HvZX4a8PyTlE3hIq
# oFWU9f8mTc12AvqUHA+5XDJy1wKirYnzw+elRzLWkdMfFNbjtv1FwNs/aq/Rz5NF
# 9vLXIfe/bToP2BqiGqBsKdV7SdVEThEZtu+96OpcymrIrnedZUGbs6d+A4hTogl9
# AT2mwPuZTEs/BIBHAz3wmMcXyXBf5O0Hb5HqruQkH3pwGQpPTe6Y52qZWXE14rL8
# nqgb+mJTcj0Wn3Nln85C1Rxk1bltBCFOL6LKVeQf+4MlQVjxR9fCRADmA2z7W66H
# SI2M2Z28uQ9dy/GuTfmq1jCV+rMvx7Lnz4jbdxfJiUVDBh1ngvjed5XzJ0mSeGmx
# fJ/n33/JCMdnLwm3TEz/q+6aaFMODMnYGPZUe1lCWmuUxH6XXbCkA1t0F73UxC1q
# lqDdBm/NkIcYvLQq3h2Alfmft+GG+zQQxbEIv8kObg151P7br3o2CaWM+W4qP3Bj
# RB4DZ/P6H7jWHfwMnxhQeVnc6N9P6gfQEvpywXt9/NnG/1rrOzn7b+E9gmqIv85j
# 9YIBsVT7+/dreN2WqX4=
# SIG # End signature block
