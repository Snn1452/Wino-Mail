#requires -Version 7.0

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9A-Fa-f]{40}$')]
    [string]$CertificateThumbprint,
    [string]$BetaAssetsPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$releaseScript = Join-Path $PSScriptRoot '..\..\scripts\release\windows\build-releases.ps1'
$releaseOutputRoot = Join-Path $env:RUNNER_TEMP 'Wino Beta Test Releases'
. $releaseScript -BetaAssetsPath $BetaAssetsPath -OutputRoot $releaseOutputRoot

$script:CiTestCertificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint" -ErrorAction Stop
if (-not $script:CiTestCertificate.HasPrivateKey) {
    throw "The Beta test certificate has no accessible private key: $CertificateThumbprint"
}

$selection = [pscustomobject]@{ Store = $false; Beta = $true; Sideload = $false; Architectures = @('x64') }
$plan = New-ReleasePlan $selection
$tools = Get-ReleaseTools $selection
$distribution = Get-ReleaseDistributionConfiguration @{
    AppInstallerUri = 'https://ci.invalid/WinoMailBetaIsolated.appinstaller'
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
    $logPath = Join-Path $Staging 'logs/sign-beta-test.log'
    Invoke-ReleaseTool $Tools.SignTool @('sign', '/fd', 'SHA256', '/sha1', $script:CiTestCertificate.Thumbprint, $Bundle) $logPath

    $signature = Get-AuthenticodeSignature -LiteralPath $Bundle
    if ($null -eq $signature.SignerCertificate -or
        $signature.SignerCertificate.Thumbprint -cne $script:CiTestCertificate.Thumbprint) {
        throw 'The Beta bundle signature does not match the ephemeral CI certificate.'
    }

    $certificatePath = Join-Path $readyFolder 'WinoMail_Beta_TestCertificate.cer'
    Export-Certificate -Cert $script:CiTestCertificate -FilePath $certificatePath -Type CERT -Force | Out-Null
    if (-not (Test-Path -LiteralPath $certificatePath -PathType Leaf)) {
        throw "The Beta test certificate was not exported: $certificatePath"
    }
}

$signing = [pscustomobject]@{
    Distributions = @{ Beta = $distribution }
    Configuration = [pscustomobject]@{ PublisherSubject = $script:CiTestCertificate.Subject }
}

# Use the repository's actual Release build and MSIX packager. Only Azure signing is
# replaced with this short-lived certificate; no feed or GitHub Release is published.
$null = Invoke-ReleaseBuild $plan $tools $signing $null

$releaseDir = Join-Path $plan.VersionRoot 'Beta'
$bundlePath = Join-Path $releaseDir "$($plan.SideloadChannels[0].FolderName).msixbundle"
$certificatePath = Join-Path $releaseDir 'WinoMail_Beta_TestCertificate.cer'
if (-not (Test-Path -LiteralPath $bundlePath -PathType Leaf)) { throw "Beta MSIXBundle was not produced: $bundlePath" }
if (-not (Test-Path -LiteralPath $certificatePath -PathType Leaf)) { throw "Beta test certificate was not produced: $certificatePath" }

$signature = Get-AuthenticodeSignature -LiteralPath $bundlePath
if ($null -eq $signature.SignerCertificate -or
    $signature.SignerCertificate.Thumbprint -cne $script:CiTestCertificate.Thumbprint) {
    throw "The final Beta MSIXBundle is not signed with the requested CI certificate: $bundlePath"
}

Write-Host "Beta test bundle: $bundlePath"
Write-Host "Beta test certificate: $certificatePath"
