#requires -Version 7.0

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9A-Fa-f]{40}$')]
    [string]$CertificateThumbprint
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$releaseScript = Join-Path $PSScriptRoot '..\..\scripts\release\windows\build-releases.ps1'
$releaseOutputRoot = Join-Path $env:RUNNER_TEMP 'Wino Sideload Test Releases'
. $releaseScript -NonInteractive -TreatWarningsAsErrors -Sideload -Architectures x64 -OutputRoot $releaseOutputRoot

$script:CiTestCertificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint" -ErrorAction Stop
if (-not $script:CiTestCertificate.HasPrivateKey) {
    throw "The Sideload test certificate has no accessible private key: $CertificateThumbprint"
}

$selection = [pscustomobject]@{ Store = $false; Beta = $false; Sideload = $true; Architectures = @('x64') }
$plan = New-ReleasePlan $selection
$tools = Get-ReleaseTools $selection
$distribution = Get-ReleaseDistributionConfiguration @{
    AppInstallerUri = 'https://ci.invalid/WinoMailSideloadIsolated.appinstaller'
    PackageBaseUri = 'https://ci.invalid/'
}

function Sign-SideloadRelease {
    param(
        [string]$Bundle,
        [object]$Plan,
        [object]$Tools,
        [object]$Signing,
        [string]$Staging,
        [string]$Channel = 'Sideload'
    )

    $profile = Get-ReleaseProfile $Plan $Channel
    $manifest = Get-ArchiveXml $Bundle 'AppxMetadata/AppxBundleManifest.xml'
    Assert-ReleaseIdentity $manifest.Bundle.Identity $profile.PackageName $script:CiTestCertificate.Subject $Plan.Version

    $channelInfo = @($Plan.SideloadChannels | Where-Object { $_.Name -eq $Channel } | Select-Object -First 1)
    if ($channelInfo.Count -ne 1) { throw "Release channel '$Channel' was not found in the release plan." }

    $releaseStaging = Split-Path -Parent $Staging
    $readyFolder = Join-Path $releaseStaging "ready/$Channel"
    $null = New-Item -ItemType Directory -Path $readyFolder -Force
    $logPath = Join-Path $Staging 'logs/sign-sideload-test.log'
    Invoke-ReleaseTool $Tools.SignTool @('sign', '/fd', 'SHA256', '/sha1', $script:CiTestCertificate.Thumbprint, $Bundle) $logPath

    $signature = Get-AuthenticodeSignature -LiteralPath $Bundle
    if ($null -eq $signature.SignerCertificate -or
        $signature.SignerCertificate.Thumbprint -cne $script:CiTestCertificate.Thumbprint) {
        throw 'The Sideload bundle signature does not match the ephemeral CI certificate.'
    }

    $certificatePath = Join-Path $readyFolder 'WinoMail_Sideload_TestCertificate.cer'
    Export-Certificate -Cert $script:CiTestCertificate -FilePath $certificatePath -Type CERT -Force | Out-Null
    if (-not (Test-Path -LiteralPath $certificatePath -PathType Leaf)) {
        throw "The Sideload test certificate was not exported: $certificatePath"
    }
}

$signing = [pscustomobject]@{
    Distributions = @{ Sideload = $distribution }
    Configuration = [pscustomobject]@{ PublisherSubject = $script:CiTestCertificate.Subject }
}

# Use the repository's actual Release build and MSIX packager. Only Azure signing is
# replaced with this short-lived certificate; no feed or GitHub Release is published.
try {
    $null = Invoke-ReleaseBuild $plan $tools $signing $null
}
catch {
    # Preserve useful evidence from failed packaging runs. The release builder deliberately
    # keeps its staging directory on failure so the exported payload and PRI can be inspected.
    try {
        $stagingRoot = Join-Path $releaseOutputRoot '.staging'
        $staging = Get-ChildItem -LiteralPath $stagingRoot -Directory -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending |
            Select-Object -First 1

        $repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
        $hostPublishRoot = Join-Path $repositoryRoot 'src\Wino.Mail.WinUI\obj\x64\Release\BackgroundSyncHosts'
        Write-Host "BackgroundSyncHost publish root: $hostPublishRoot"
        if (Test-Path -LiteralPath $hostPublishRoot -PathType Container) {
            $hostFiles = @(Get-ChildItem -LiteralPath $hostPublishRoot -File -Recurse)
            Write-Host "BackgroundSyncHost publish file count: $($hostFiles.Count)"
            foreach ($file in $hostFiles | Where-Object { $_.Name -match '^(Wino\.Mail\.BackgroundSyncHost|hostfxr|hostpolicy|coreclr|Itenso\.TimePeriod)' }) {
                Write-Host ("Host publish file: {0}" -f [IO.Path]::GetRelativePath($hostPublishRoot, $file.FullName))
            }
        }
        else {
            Write-Warning 'The BackgroundSyncHost publish directory does not exist.'
        }

        if ($null -ne $staging) {
            $exportRoot = Join-Path $staging.FullName 'exports\x64'
            $payloadRoot = Join-Path $exportRoot 'payload'
            $payloadList = Join-Path $exportRoot 'payload-paths.txt'
            Write-Host "Release staging directory: $($staging.FullName)"
            if (Test-Path -LiteralPath $payloadList -PathType Leaf) {
                $hostPayloadPaths = @(Get-Content -LiteralPath $payloadList | Where-Object { $_ -like 'BackgroundSyncHost\*' })
                Write-Host "Exported BackgroundSyncHost payload path count: $($hostPayloadPaths.Count)"
                foreach ($relativePath in $hostPayloadPaths | Where-Object { $_ -match '(hostfxr|hostpolicy|coreclr|Itenso\.TimePeriod|Wino\.Mail\.BackgroundSyncHost)' }) {
                    $payloadFile = Join-Path $payloadRoot $relativePath
                    Write-Host ("Exported host payload: {0} (exists: {1})" -f $relativePath, (Test-Path -LiteralPath $payloadFile -PathType Leaf))
                }
            }
            else {
                Write-Warning 'The release payload-paths.txt file was not produced.'
            }

            $priDumpPath = Join-Path $staging.FullName 'Sideload\pri\x64\before.xml'
            if (Test-Path -LiteralPath $priDumpPath -PathType Leaf) {
                [xml]$priDump = Get-Content -LiteralPath $priDumpPath -Raw
                $priHostPaths = @(
                    $priDump.SelectNodes("//*[local-name()='Candidate'][@type='Path']/*[local-name()='Value']") |
                        ForEach-Object { $_.InnerText } |
                        Where-Object { $_ -like 'BackgroundSyncHost\*' }
                )
                Write-Host "PRI BackgroundSyncHost path candidate count: $($priHostPaths.Count)"
                foreach ($path in $priHostPaths | Where-Object { $_ -match '(hostfxr|hostpolicy|coreclr|Itenso\.TimePeriod|Wino\.Mail\.BackgroundSyncHost)' }) {
                    Write-Host "PRI host path: $path"
                }
            }
            else {
                Write-Warning 'The original PRI dump was not produced.'
            }
        }
    }
    catch {
        Write-Warning "Could not collect background-host packaging diagnostics: $($_.Exception.Message)"
    }

    throw
}

$releaseDir = Join-Path $plan.VersionRoot 'Sideload'
$bundlePath = Join-Path $releaseDir "$($plan.SideloadChannels[0].FolderName).msixbundle"
$certificatePath = Join-Path $releaseDir 'WinoMail_Sideload_TestCertificate.cer'
if (-not (Test-Path -LiteralPath $bundlePath -PathType Leaf)) { throw "Sideload MSIXBundle was not produced: $bundlePath" }
if (-not (Test-Path -LiteralPath $certificatePath -PathType Leaf)) { throw "Sideload test certificate was not produced: $certificatePath" }

$signature = Get-AuthenticodeSignature -LiteralPath $bundlePath
if ($null -eq $signature.SignerCertificate -or
    $signature.SignerCertificate.Thumbprint -cne $script:CiTestCertificate.Thumbprint) {
    throw "The final Sideload MSIXBundle is not signed with the requested CI certificate: $bundlePath"
}

Write-Host "Sideload test bundle: $bundlePath"
Write-Host "Sideload test certificate: $certificatePath"
