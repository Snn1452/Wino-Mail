#requires -Version 7.0

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Beta', 'Sideload')]
    [string]$Channel,
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9A-Fa-f]{40}$')]
    [string]$CertificateThumbprint
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$releaseScript = Join-Path $PSScriptRoot 'build-releases.ps1'
$releaseOutputRoot = Join-Path $env:RUNNER_TEMP 'Wino Verified Releases'
$buildParameters = @{
    NonInteractive = $true
    TreatWarningsAsErrors = $true
    Architectures = @('x64')
    OutputRoot = $releaseOutputRoot
}
if ($Channel -eq 'Beta') {
    $buildParameters.Beta = $true
    $buildParameters.BetaAssetsPath = Join-Path $repositoryRoot 'scripts\release\Assets\Beta'
}
else {
    $buildParameters.Sideload = $true
}
. $releaseScript @buildParameters

$script:PersistentReleaseCertificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$CertificateThumbprint" -ErrorAction Stop
if (-not $script:PersistentReleaseCertificate.HasPrivateKey) {
    throw "The persistent release certificate has no accessible private key: $CertificateThumbprint"
}
if ($script:PersistentReleaseCertificate.Subject -cne $script:SideloadPublisher) {
    throw 'The persistent release certificate Subject does not match the Beta/Sideload Publisher.'
}
if ($script:PersistentReleaseCertificate.NotBefore -gt (Get-Date)) {
    throw 'The persistent release signing certificate is not yet valid.'
}
if (@($script:PersistentReleaseCertificate.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq '1.3.6.1.5.5.7.3.3' }).Count -eq 0) {
    throw 'The persistent release certificate is missing the Code Signing EKU.'
}

$selection = [pscustomobject]@{
    Store = $false
    Beta = $Channel -eq 'Beta'
    Sideload = $Channel -eq 'Sideload'
    Architectures = @('x64')
}
$plan = New-ReleasePlan $selection
$tools = Get-ReleaseTools $selection
$installerName = 'WinoMail{0}ReleaseBuild.appinstaller' -f $Channel
$distribution = Get-ReleaseDistributionConfiguration @{
    AppInstallerUri = "https://ci.invalid/$installerName"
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

    $certificate = $script:PersistentReleaseCertificate
    $profile = Get-ReleaseProfile $Plan $Channel
    $manifest = Get-ArchiveXml $Bundle 'AppxMetadata/AppxBundleManifest.xml'
    Assert-ReleaseIdentity $manifest.Bundle.Identity $profile.PackageName $certificate.Subject $Plan.Version

    $releaseStaging = Split-Path -Parent $Staging
    $readyFolder = Join-Path $releaseStaging "ready/$Channel"
    $null = New-Item -ItemType Directory -Path $readyFolder -Force
    $signLog = Join-Path $Staging 'logs/sign-release.log'
    $verifyLog = Join-Path $Staging 'logs/verify-release-signature.log'

    Invoke-ReleaseTool $Tools.SignTool @(
        'sign',
        '/fd', 'SHA256',
        '/sha1', $certificate.Thumbprint,
        '/tr', 'http://timestamp.acs.microsoft.com',
        '/td', 'SHA256',
        $Bundle
    ) $signLog
    Invoke-ReleaseTool $Tools.SignTool @('verify', '/pa', '/all', '/v', '/tw', $Bundle) $verifyLog

    $signature = Get-AuthenticodeSignature -LiteralPath $Bundle
    if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate -or
        $signature.SignerCertificate.Thumbprint -cne $certificate.Thumbprint) {
        throw 'The signed MSIXBundle does not use the persistent release signing certificate.'
    }
    if ($null -eq $signature.TimeStamperCertificate) {
        throw 'The signed MSIXBundle has no trusted RFC 3161 timestamp.'
    }

    $certificatePath = Join-Path $readyFolder 'WinoMail_ReleaseSigning.cer'
    Export-Certificate -Cert $certificate -FilePath $certificatePath -Type CERT -Force | Out-Null
    if (-not (Test-Path -LiteralPath $certificatePath -PathType Leaf)) {
        throw "The public release signing certificate was not exported: $certificatePath"
    }
}

$signing = [pscustomobject]@{
    Distributions = @{ $Channel = $distribution }
    Configuration = [pscustomobject]@{ PublisherSubject = $script:PersistentReleaseCertificate.Subject }
}
$null = Invoke-ReleaseBuild $plan $tools $signing $null

$releaseDirectory = Join-Path $plan.VersionRoot $Channel
$selectedChannel = @($plan.SideloadChannels | Where-Object { $_.Name -ceq $Channel })
if ($selectedChannel.Count -ne 1) {
    throw "The Release plan does not contain exactly one $Channel package channel."
}
$bundleName = [string]$selectedChannel[0].FolderName
$bundlePath = Join-Path $releaseDirectory "$bundleName.msixbundle"
$certificatePath = Join-Path $releaseDirectory 'WinoMail_ReleaseSigning.cer'
foreach ($path in @($bundlePath, $certificatePath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "The verified $Channel release output is missing: $path"
    }
}

$signature = Get-AuthenticodeSignature -LiteralPath $bundlePath
if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate -or
    $signature.SignerCertificate.Thumbprint -cne $CertificateThumbprint -or
    $null -eq $signature.TimeStamperCertificate) {
    throw 'The finalized bundle is not validly signed and timestamped with the persistent release certificate.'
}

if ($env:GITHUB_OUTPUT) {
    "release_directory=$releaseDirectory" | Add-Content -LiteralPath $env:GITHUB_OUTPUT -Encoding utf8
    "bundle=$bundlePath" | Add-Content -LiteralPath $env:GITHUB_OUTPUT -Encoding utf8
    "certificate=$certificatePath" | Add-Content -LiteralPath $env:GITHUB_OUTPUT -Encoding utf8
}
Write-Host "$Channel release bundle: $bundlePath"
Write-Host "Persistent signer thumbprint: $CertificateThumbprint"
Write-Host "Timestamp authority: $($signature.TimeStamperCertificate.Subject)"
