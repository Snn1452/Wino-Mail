#requires -Version 7.0

[CmdletBinding()]
param(
    [string]$Repository = 'Snn1452/Wino-Mail',
    [string]$OutputDirectory = (Join-Path $env:LOCALAPPDATA 'WinoMail\ReleaseSigning')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $IsWindows) { throw 'Release signing certificate provisioning must run on Windows.' }
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    throw 'GitHub CLI (gh) is required. Install it, run gh auth login, then retry.'
}
& gh auth status --hostname github.com
if ($LASTEXITCODE -ne 0) { throw 'GitHub CLI is not authenticated. Run gh auth login first.' }

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$betaProfilePath = Join-Path $repositoryRoot 'scripts\release\windows\profiles\Beta.json'
$sideloadProfilePath = Join-Path $repositoryRoot 'scripts\release\windows\profiles\Sideload.json'
$betaProfile = Get-Content -LiteralPath $betaProfilePath -Raw | ConvertFrom-Json
$sideloadProfile = Get-Content -LiteralPath $sideloadProfilePath -Raw | ConvertFrom-Json
$publisher = [string]$betaProfile.Publisher
if ([string]::IsNullOrWhiteSpace($publisher) -or $publisher -cne [string]$sideloadProfile.Publisher) {
    throw 'Beta and Sideload profiles must keep the same existing Publisher before creating a shared release signer.'
}

$secretNames = @('WINO_RELEASE_SIGNING_PFX_BASE64', 'WINO_RELEASE_SIGNING_PFX_PASSWORD')
$existingSecrets = @(& gh secret list --repo $Repository 2>&1)
if ($LASTEXITCODE -ne 0) {
    throw "Could not list Actions secret names for $Repository. The account needs permission to manage repository Actions secrets."
}
foreach ($secretName in $secretNames) {
    if (@($existingSecrets | Where-Object { "$_" -match "^\s*$([regex]::Escape($secretName))\s" }).Count -gt 0) {
        throw "The Actions secret $secretName already exists. This script will not silently rotate an existing release-signing identity."
    }
}

$null = New-Item -ItemType Directory -Path $OutputDirectory -Force
$pfxPath = Join-Path $OutputDirectory 'WinoMail_ReleaseSigning.pfx'
$cerPath = Join-Path $OutputDirectory 'WinoMail_ReleaseSigning.cer'
if ((Test-Path -LiteralPath $pfxPath) -or (Test-Path -LiteralPath $cerPath)) {
    throw "Signing output already exists in $OutputDirectory. No existing certificate or private key was overwritten."
}

$password = Read-Host 'Create a PFX backup passphrase (16+ characters; several unrelated words are fine)' -AsSecureString
if ($password.Length -lt 16) { throw 'The PFX backup password must contain at least 16 characters.' }

$certificateParameters = @{
    Type = 'CodeSigningCert'
    Subject = $publisher
    FriendlyName = 'Wino Mail persistent Release signing'
    KeyAlgorithm = 'RSA'
    KeyLength = 2048
    HashAlgorithm = 'SHA256'
    KeyExportPolicy = 'Exportable'
    CertStoreLocation = 'Cert:\CurrentUser\My'
    NotBefore = (Get-Date).AddMinutes(-5)
    NotAfter = (Get-Date).AddYears(10)
}
$certificate = New-SelfSignedCertificate @certificateParameters

if ($null -eq $certificate -or -not $certificate.HasPrivateKey) {
    throw 'Windows did not create an exportable release-signing certificate with a private key.'
}
if ($certificate.Subject -cne $publisher) {
    Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($certificate.Thumbprint)" -Force -ErrorAction SilentlyContinue
    throw "The generated certificate Subject differs from the package Publisher. Expected '$publisher'; received '$($certificate.Subject)'."
}
if (@($certificate.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq '1.3.6.1.5.5.7.3.3' }).Count -eq 0) {
    Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($certificate.Thumbprint)" -Force -ErrorAction SilentlyContinue
    throw 'The generated certificate does not contain the Code Signing EKU.'
}

try {
    Export-PfxCertificate -Cert $certificate -FilePath $pfxPath -Password $password -Force | Out-Null
    Export-Certificate -Cert $certificate -FilePath $cerPath -Type CERT -Force | Out-Null
    if (-not (Test-Path -LiteralPath $pfxPath -PathType Leaf) -or -not (Test-Path -LiteralPath $cerPath -PathType Leaf)) {
        throw 'The private PFX backup or public certificate export is missing.'
    }

    $pfxBase64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($pfxPath))
    $passwordText = [Net.NetworkCredential]::new('', $password).Password

    function Set-GitHubSecretFromStandardInput {
        param([string]$Name, [string]$Value)

        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = (Get-Command gh -ErrorAction Stop).Source
        $start.UseShellExecute = $false
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.ArgumentList.Add('secret')
        $start.ArgumentList.Add('set')
        $start.ArgumentList.Add($Name)
        $start.ArgumentList.Add('--repo')
        $start.ArgumentList.Add($Repository)

        $process = [Diagnostics.Process]::new()
        $process.StartInfo = $start
        if (-not $process.Start()) { throw "Could not start gh to set $Name." }
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        try {
            $process.StandardInput.Write($Value)
        }
        finally {
            $process.StandardInput.Close()
        }
        $process.WaitForExit()
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) {
            throw "GitHub rejected Actions secret $Name (exit $($process.ExitCode)). $stdout $stderr"
        }
        $process.Dispose()
        Write-Host "Configured Actions secret: $Name"
    }

    $firstSecretCreated = $false
    try {
        Set-GitHubSecretFromStandardInput -Name $secretNames[0] -Value $pfxBase64
        $firstSecretCreated = $true
        Set-GitHubSecretFromStandardInput -Name $secretNames[1] -Value $passwordText
    }
    catch {
        if ($firstSecretCreated) {
            & gh secret delete $secretNames[0] --repo $Repository
            if ($LASTEXITCODE -ne 0) { Write-Warning "Could not roll back the partially created Actions secret $($secretNames[0])." }
        }
        throw
    }
}
catch {
    Write-Warning "Certificate files were retained for recovery at $OutputDirectory. No private key was committed or uploaded as a file."
    throw
}
finally {
    $pfxBase64 = $null
    $passwordText = $null
}

Write-Host ''
Write-Host 'Persistent Release signing identity created and stored in GitHub Actions secrets.' -ForegroundColor Green
Write-Host "Publisher: $publisher"
Write-Host "Thumbprint: $($certificate.Thumbprint)"
Write-Host "Valid through: $($certificate.NotAfter.ToString('u'))"
Write-Host "Private backup (keep offline): $pfxPath"
Write-Host "Public certificate: $cerPath"
Write-Host ''
Write-Warning 'The private PFX backup and its password must be kept safe. Do not commit or upload the PFX. The public CER is distributed with each Release.'
