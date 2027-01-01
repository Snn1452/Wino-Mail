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

$sourceManifestPath = Join-Path $PSScriptRoot '..\..\src\Wino.Mail.WinUI\Package.appxmanifest'
$sourceManifest = [xml](Get-Content -LiteralPath $sourceManifestPath -Raw)
$version = [string]$sourceManifest.Package.Identity.Version
$profilePath = Join-Path $PSScriptRoot "..\..\scripts\release\windows\profiles\$Channel.json"
$profile = Get-Content -LiteralPath $profilePath -Raw | ConvertFrom-Json
$PackageName = [string]$profile.PackageName
$publisher = [string]$profile.Publisher
if ([string]::IsNullOrWhiteSpace($PackageName) -or [string]::IsNullOrWhiteSpace($publisher)) {
    throw "The $Channel release profile is missing its package identity."
}
$folderName = if ($Channel -eq 'Beta') { "WinoMail_Beta_$version" } else { "WinoMail_SideloadRelease_$(([version]$version).ToString(3))" }
$releaseDirectory = Join-Path (Join-Path (Join-Path $env:RUNNER_TEMP 'Wino Verified Releases') $version) $Channel
$bundlePath = Join-Path $releaseDirectory "$folderName.msixbundle"
$certificatePath = Join-Path $releaseDirectory 'WinoMail_ReleaseSigning.cer'
if (-not (Test-Path -LiteralPath $bundlePath -PathType Leaf)) { throw "Sideload test bundle is missing: $bundlePath" }
if (-not (Test-Path -LiteralPath $certificatePath -PathType Leaf)) { throw "Sideload test certificate is missing: $certificatePath" }

$uiProcess = $null
$package = $null
$certificateImported = $false

function Invoke-PackagedHostSmokeTest {
    param([string]$Argument)

    $resultPath = Join-Path $env:TEMP ("wino-background-sync-ci-" + [guid]::NewGuid().ToString('N') + '.txt')
    try {
        $arguments = $Argument + ' "' + $resultPath + '"'
        $processId = [Wino.CI.PackagedApplicationLauncher]::Activate($script:BackgroundHostAumid, $arguments)
        if ($processId -le 0) { throw "Packaged BackgroundSyncHost activation returned invalid PID $processId." }

        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ([DateTime]::UtcNow -lt $deadline -and -not (Test-Path -LiteralPath $resultPath -PathType Leaf)) {
            Start-Sleep -Milliseconds 100
        }
        if (-not (Test-Path -LiteralPath $resultPath -PathType Leaf)) {
            throw "BackgroundSyncHost did not write the result for $Argument (PID $processId)."
        }

        $parts = ((Get-Content -LiteralPath $resultPath -Raw).Trim() -split '\|', 3)
        if ($parts.Count -lt 2) { throw "BackgroundSyncHost wrote malformed smoke-test output for $Argument." }
        $hostPid = [int]$parts[0]
        $exitCode = [int]$parts[1]
        $failureDetails = if ($parts.Count -ge 3 -and -not [string]::IsNullOrWhiteSpace($parts[2])) {
            [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($parts[2]))
        } else {
            $null
        }

        $exitDeadline = [DateTime]::UtcNow.AddSeconds(15)
        while ([DateTime]::UtcNow -lt $exitDeadline -and (Get-Process -Id $hostPid -ErrorAction SilentlyContinue)) {
            Start-Sleep -Milliseconds 100
        }
        if (Get-Process -Id $hostPid -ErrorAction SilentlyContinue) { throw "BackgroundSyncHost smoke process $hostPid did not exit." }
        if ($exitCode -ne 0) {
            $details = if ($failureDetails) { [Environment]::NewLine + $failureDetails } else { '' }
            throw "BackgroundSyncHost smoke test '$Argument' failed with exit code $exitCode.$details"
        }
    }
    finally {
        Remove-Item -LiteralPath $resultPath -Force -ErrorAction SilentlyContinue
    }
}

try {
$publicCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($certificatePath)
    if ($publicCertificate.Thumbprint -cne $CertificateThumbprint -or $publicCertificate.Subject -cne $publisher) {
        throw 'The public release certificate does not match the expected signer and package Publisher.'
    }
    $trustedCertificatePath = "Cert:\LocalMachine\TrustedPeople\$CertificateThumbprint"
    if (-not (Test-Path -LiteralPath $trustedCertificatePath)) {
        Import-Certificate -FilePath $certificatePath -CertStoreLocation 'Cert:\LocalMachine\TrustedPeople' -ErrorAction Stop | Out-Null
        $certificateImported = $true
    }
    $bundleSignature = Get-AuthenticodeSignature -LiteralPath $bundlePath
    if ($bundleSignature.Status -ne 'Valid' -or $null -eq $bundleSignature.SignerCertificate -or
        $bundleSignature.SignerCertificate.Thumbprint -cne $CertificateThumbprint -or
        $null -eq $bundleSignature.TimeStamperCertificate) {
        throw 'The release bundle must have a valid signature from the persistent certificate and a trusted timestamp.'
    }
    $dependencyDirectory = Join-Path $releaseDirectory 'Dependencies'
    $dependencyPackages = @()
    if (Test-Path -LiteralPath $dependencyDirectory -PathType Container) {
        $dependencyPackages = @(
            Get-ChildItem -LiteralPath $dependencyDirectory -File -Recurse |
                Where-Object { $_.Extension -in @('.appx', '.msix') }
        )
    }

    if ($dependencyPackages.Count -gt 0) {
        Write-Host "Installing $($dependencyPackages.Count) external package dependencies."
        Add-AppxPackage -Path $bundlePath -DependencyPath @($dependencyPackages.FullName) -ForceApplicationShutdown -ErrorAction Stop
    }
    else {
        Add-AppxPackage -Path $bundlePath -ForceApplicationShutdown -ErrorAction Stop
    }

    $package = Get-AppxPackage -Name $PackageName -ErrorAction Stop
$expectedFamilyName = "{0}_7rjpmfvdmr0e4" -f $PackageName
    if ([string]$package.PackageFamilyName -cne $expectedFamilyName) {
        throw "Unexpected $Channel package family: expected $expectedFamilyName, got $($package.PackageFamilyName)"
    }
    if ([string]$package.Version -cne $version) {
        throw "Installed Sideload package version mismatch: expected $version, got $($package.Version)."
    }

    $manifest = Get-AppxPackageManifest $package
    if ([string]$manifest.Package.Identity.Name -cne $PackageName) { throw 'Installed package identity mismatch.' }

    $startupTasks = @($manifest.SelectNodes("//*[local-name()='StartupTask']"))
    if ($startupTasks.Count -ne 1 -or $startupTasks[0].GetAttribute('TaskId') -cne 'WinoStartupId') {
        throw "Expected one UI startup task with TaskId WinoStartupId; found $($startupTasks.Count)."
    }
    $startupOwner = $startupTasks[0].SelectSingleNode("ancestor::*[local-name()='Application'][1]")
    if ($null -eq $startupOwner -or $startupOwner.GetAttribute('Id') -cne 'App') {
        throw 'The sole Windows startup task must belong to the WinUI application.'
    }

    $backgroundApplications = @($manifest.SelectNodes("//*[local-name()='Application'][@Id='BackgroundSyncHost']"))
    if ($backgroundApplications.Count -ne 1) { throw "Expected one BackgroundSyncHost application entry; found $($backgroundApplications.Count)." }
    $backgroundVisuals = @($backgroundApplications[0].SelectNodes(".//*[local-name()='VisualElements']"))
    if ($backgroundVisuals.Count -ne 1 -or $backgroundVisuals[0].GetAttribute('AppListEntry') -cne 'none') {
        throw 'BackgroundSyncHost must remain hidden from the app list.'
    }
    if (@($backgroundApplications[0].SelectNodes(".//*[local-name()='StartupTask']")).Count -ne 0) {
        throw 'BackgroundSyncHost must not register a second Windows startup task.'
    }
    if (@($backgroundApplications[0].SelectNodes(".//*[local-name()='FullTrustProcess']")).Count -ne 1) {
        throw 'The packaged BackgroundSyncHost full-trust activation is missing.'
    }
    if (@($manifest.SelectNodes("//*[local-name()='Capability'][@Name='runFullTrust']")).Count -ne 1) {
        throw 'The package is missing the runFullTrust capability.'
    }

    $script:BackgroundHostPath = Join-Path ([string]$package.InstallLocation) 'BackgroundSyncHost\Wino.Mail.BackgroundSyncHost.exe'
    if (-not (Test-Path -LiteralPath $script:BackgroundHostPath -PathType Leaf)) {
        throw "BackgroundSyncHost was not included in the installed package: $script:BackgroundHostPath"
    }

    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace Wino.CI
{
    [ComImport]
    [Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication(
            [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments,
            uint options,
            out uint processId);
    }

    [ComImport]
    [Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    public class ApplicationActivationManager
    {
    }

    public static class PackagedApplicationLauncher
    {
        public static int Activate(string appUserModelId, string arguments)
        {
            var manager = (IApplicationActivationManager)new ApplicationActivationManager();
            try
            {
                var result = manager.ActivateApplication(appUserModelId, arguments, 0, out var processId);
                Marshal.ThrowExceptionForHR(result);
                return checked((int)processId);
            }
            finally
            {
                if (Marshal.IsComObject(manager))
                    Marshal.ReleaseComObject(manager);
            }
        }
    }
}
'@

    $familyName = [string]$package.PackageFamilyName
    $script:BackgroundHostAumid = "$familyName!BackgroundSyncHost"
    Invoke-PackagedHostSmokeTest '--identity-smoke-test'
    Invoke-PackagedHostSmokeTest '--notification-smoke-test'
    Invoke-PackagedHostSmokeTest '--initialization-smoke-test'

    $uiPid = [Wino.CI.PackagedApplicationLauncher]::Activate("$familyName!App", '')
    if ($uiPid -le 0) { throw "Packaged WinUI activation returned invalid PID $uiPid." }
    $uiProcess = [Diagnostics.Process]::GetProcessById($uiPid)

    $windowDeadline = [DateTime]::UtcNow.AddSeconds(60)
    while ([DateTime]::UtcNow -lt $windowDeadline) {
        $uiProcess.Refresh()
        if ($uiProcess.HasExited) { throw "WinUI exited before showing its first window (PID $uiPid)." }
        if ($uiProcess.MainWindowHandle -ne [IntPtr]::Zero) { break }
        Start-Sleep -Seconds 1
    }
    $uiProcess.Refresh()
    if ($uiProcess.MainWindowHandle -eq [IntPtr]::Zero) { throw "WinUI did not show a window within 60 seconds (PID $uiPid)." }

    $ownershipDeadline = [DateTime]::UtcNow.AddSeconds(30)
    $foregroundOwnershipVerified = $false
    while ([DateTime]::UtcNow -lt $ownershipDeadline) {
        $resultPath = Join-Path $env:TEMP ("wino-background-sync-ci-" + [guid]::NewGuid().ToString('N') + '.txt')
        try {
            $arguments = '--foreground-ownership-smoke-test "' + $resultPath + '"'
            $null = [Wino.CI.PackagedApplicationLauncher]::Activate($script:BackgroundHostAumid, $arguments)
            $probeDeadline = [DateTime]::UtcNow.AddSeconds(10)
            while ([DateTime]::UtcNow -lt $probeDeadline -and -not (Test-Path -LiteralPath $resultPath -PathType Leaf)) {
                Start-Sleep -Milliseconds 100
            }
            if (Test-Path -LiteralPath $resultPath -PathType Leaf) {
                $parts = (Get-Content -LiteralPath $resultPath -Raw).Trim().Split('|')
                if ($parts.Count -ne 2) { throw 'Foreground ownership probe output is malformed.' }
                if ([int]$parts[1] -eq 0) {
                    $foregroundOwnershipVerified = $true
                    break
                }
                if ([int]$parts[1] -notin @(2, 3)) {
                    throw "Foreground ownership probe failed with exit code $($parts[1])."
                }
            }
        }
        finally {
            Remove-Item -LiteralPath $resultPath -Force -ErrorAction SilentlyContinue
        }
        Start-Sleep -Seconds 1
    }
    if (-not $foregroundOwnershipVerified) {
        throw 'WinUI did not acquire runtime ownership or the host failed to detect the matching package family.'
    }

    if (-not $uiProcess.CloseMainWindow()) { throw "CloseMainWindow returned false for WinUI PID $uiPid." }
    if (-not $uiProcess.WaitForExit(30000)) { throw "WinUI PID $uiPid did not finish its lifecycle shutdown within 30 seconds." }
    $uiProcess.Dispose()
    $uiProcess = $null

    Invoke-PackagedHostSmokeTest '--released-ownership-smoke-test'
    Write-Host "Verified: packaged $Channel identity, background notification delivery, full-trust AUMID activation, same-family process detection, and runtime lock handoff."
}
finally {
    if ($null -ne $uiProcess) {
        try {
            if (-not $uiProcess.HasExited) {
                $uiProcess.Kill($true)
                $uiProcess.WaitForExit()
            }
        }
        catch { Write-Warning "Could not stop the CI WinUI process cleanly: $($_.Exception.Message)" }
        $uiProcess.Dispose()
    }

    if ($null -ne $package) {
        Get-AppxPackage -Name $PackageName -ErrorAction SilentlyContinue | ForEach-Object {
            Remove-AppxPackage -Package $_.PackageFullName -ErrorAction SilentlyContinue
        }
    }

    if ($certificateImported) {
        Get-ChildItem 'Cert:\LocalMachine\TrustedPeople' -ErrorAction SilentlyContinue |
            Where-Object Thumbprint -eq $CertificateThumbprint |
            ForEach-Object { Remove-Item -LiteralPath "Cert:\LocalMachine\TrustedPeople\$($_.Thumbprint)" -Force -ErrorAction SilentlyContinue }
    }

    Get-ChildItem 'Cert:\CurrentUser\My' -ErrorAction SilentlyContinue |
        Where-Object Thumbprint -eq $CertificateThumbprint |
        ForEach-Object { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($_.Thumbprint)" -Force -ErrorAction SilentlyContinue }
}
