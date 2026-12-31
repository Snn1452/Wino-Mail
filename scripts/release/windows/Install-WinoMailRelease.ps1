#requires -Version 7.0

[CmdletBinding()]
param(
    [string]$PackageDirectory = $PSScriptRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath($PackageDirectory)
$metadataPath = Join-Path $root 'artifact-metadata.json'
if (-not (Test-Path -LiteralPath $metadataPath -PathType Leaf)) {
    throw "Release metadata is missing: $metadataPath"
}
$metadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json
foreach ($property in @('Channel', 'PackageName', 'PackageFamilyName', 'Publisher', 'PackageVersion', 'BundleFile', 'BundleSha256', 'BundleSizeBytes', 'CertificateFile', 'CertificateThumbprint', 'CertificateSha256')) {
    if ([string]::IsNullOrWhiteSpace([string]$metadata.$property)) { throw "Release metadata is missing $property." }
}
if ([string]$metadata.Channel -notin @('Beta', 'Sideload')) { throw "Unsupported release channel: $($metadata.Channel)" }

$bundlePath = Join-Path $root ([string]$metadata.BundleFile)
$certificatePath = Join-Path $root ([string]$metadata.CertificateFile)
if (-not (Test-Path -LiteralPath $bundlePath -PathType Leaf)) { throw "MSIXBundle is missing: $bundlePath" }
if (-not (Test-Path -LiteralPath $certificatePath -PathType Leaf)) { throw "Release signing certificate is missing: $certificatePath" }

$bundleItem = Get-Item -LiteralPath $bundlePath
if ([long]$bundleItem.Length -ne [long]$metadata.BundleSizeBytes) {
    throw 'MSIXBundle size differs from the signed release metadata. Re-download the Release archive.'
}
$bundleHash = (Get-FileHash -LiteralPath $bundlePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($bundleHash -cne ([string]$metadata.BundleSha256).ToLowerInvariant()) {
    throw 'MSIXBundle SHA-256 differs from the signed release metadata. Re-download the Release archive.'
}
$certificateHash = (Get-FileHash -LiteralPath $certificatePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($certificateHash -cne ([string]$metadata.CertificateSha256).ToLowerInvariant()) {
    throw 'Release certificate SHA-256 differs from the release metadata.'
}

$certificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($certificatePath)
if ($certificate.Thumbprint -cne [string]$metadata.CertificateThumbprint -or $certificate.Subject -cne [string]$metadata.Publisher) {
    throw 'The included public certificate does not match the expected Release signer and package Publisher.'
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($bundlePath)
try {
    $entry = $archive.GetEntry('AppxMetadata/AppxBundleManifest.xml')
    if ($null -eq $entry) { throw 'The MSIXBundle is missing AppxMetadata/AppxBundleManifest.xml.' }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { $bundleManifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
}
finally {
    $archive.Dispose()
}

$identity = $bundleManifest.Bundle.Identity
if ([string]$identity.Name -cne [string]$metadata.PackageName -or
    [string]$identity.Publisher -cne [string]$metadata.Publisher -or
    [string]$identity.Version -cne [string]$metadata.PackageVersion) {
    throw 'The MSIXBundle package identity differs from the release metadata.'
}
$familyName = '{0}_7rjpmfvdmr0e4' -f [string]$metadata.PackageName
if ($familyName -cne [string]$metadata.PackageFamilyName) {
    throw 'The release metadata package family does not match the selected Wino package profile.'
}

$trustedCertificatePath = "Cert:\LocalMachine\TrustedPeople\$($certificate.Thumbprint)"
if (-not (Test-Path -LiteralPath $trustedCertificatePath)) {
    $isAdministrator = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdministrator) {
        throw 'On the first install only, open PowerShell as Administrator to trust the included Release certificate. Once trusted, later updates can run without elevation.'
    }
    Import-Certificate -FilePath $certificatePath -CertStoreLocation 'Cert:\LocalMachine\TrustedPeople' -ErrorAction Stop | Out-Null
}
$trustedCertificate = Get-Item -LiteralPath $trustedCertificatePath -ErrorAction Stop
if ($trustedCertificate.Thumbprint -cne $certificate.Thumbprint) {
    throw 'The trusted certificate store does not contain the expected release signer.'
}

$signature = Get-AuthenticodeSignature -LiteralPath $bundlePath
if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate -or
    $signature.SignerCertificate.Thumbprint -cne $certificate.Thumbprint) {
    throw "Windows does not report a valid signature from the included release certificate. Status: $($signature.Status)."
}
if ($null -eq $signature.TimeStamperCertificate) {
    throw 'The bundle has no trusted RFC 3161 timestamp. Refusing to install a short-lived or untimestamped Release.'
}

$incomingVersion = [version][string]$metadata.PackageVersion
$installed = @(Get-AppxPackage -Name ([string]$metadata.PackageName) -ErrorAction SilentlyContinue |
    Where-Object { $_.PackageFamilyName -ceq [string]$metadata.PackageFamilyName })
if ($installed.Count -gt 1) {
    $installed = @($installed | Sort-Object { [version]$_.Version } -Descending)
}
$current = $installed | Select-Object -First 1
if ($null -ne $current) {
    $currentVersion = [version][string]$current.Version
    if ($currentVersion -eq $incomingVersion) {
        Write-Host "Wino Mail $($metadata.Channel) $incomingVersion is already installed. No reinstall was attempted." -ForegroundColor Green
        Write-Host 'This avoids the same-version/different-content deployment error (0x80073cfb).'
        return
    }
    if ($currentVersion -gt $incomingVersion) {
        throw "Installed version $currentVersion is newer than this Release $incomingVersion. Downgrades are not attempted."
    }
    Write-Host "Updating $($metadata.PackageName) from $currentVersion to $incomingVersion without uninstalling the existing package."
}
else {
    Write-Host "Installing $($metadata.PackageName) $incomingVersion for the current Windows user."
}

$dependencyDirectory = Join-Path $root 'Dependencies'
$dependencies = @()
if (Test-Path -LiteralPath $dependencyDirectory -PathType Container) {
    $dependencies = @(Get-ChildItem -LiteralPath $dependencyDirectory -File -Recurse |
        Where-Object { $_.Extension -in @('.appx', '.msix') } |
        Select-Object -ExpandProperty FullName)
}
if ($dependencies.Count -gt 0) {
    Add-AppxPackage -Path $bundlePath -DependencyPath $dependencies -ForceApplicationShutdown -ErrorAction Stop
}
else {
    Add-AppxPackage -Path $bundlePath -ForceApplicationShutdown -ErrorAction Stop
}

$verified = Get-AppxPackage -Name ([string]$metadata.PackageName) -ErrorAction Stop
if ($verified.PackageFamilyName -cne [string]$metadata.PackageFamilyName -or
    [version]$verified.Version -ne $incomingVersion) {
    throw 'Windows did not report the expected package family and version after installation.'
}
Write-Host "Successfully installed Wino Mail $($metadata.Channel) $incomingVersion." -ForegroundColor Green
if ($null -ne $current) {
    Write-Host 'The existing package was updated in place. Remove-AppxPackage was not used; Windows retains the existing app data for same-family package updates.'
}
else {
    Write-Host 'This is a new installation for this package family.'
}
