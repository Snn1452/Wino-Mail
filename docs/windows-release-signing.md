# Windows Release signing and installation

This fork uses its own persistent signing identity for Beta and Stable Sideload Releases. It does not use Wino's private Azure signing account or public download feed.

## One-time signing setup

Requirements: Windows, PowerShell 7, GitHub CLI (gh), and permission to manage Actions secrets in Snn1452/Wino-Mail.

1. Run gh auth login and confirm gh auth status.
2. From the repository root, run:

~~~powershell
pwsh -NoProfile -File scripts/release/windows/Initialize-ReleaseSigning.ps1
~~~

3. Choose a strong PFX backup password when prompted. The script creates one RSA 2048 Code Signing certificate for the existing Publisher, valid for ten years. It stores the password-protected PFX under %LOCALAPPDATA%\WinoMail\ReleaseSigning and uploads only the PFX bytes and password as the repository Actions secrets:
   - WINO_RELEASE_SIGNING_PFX_BASE64
   - WINO_RELEASE_SIGNING_PFX_PASSWORD

Keep the PFX file and its password in a safe offline backup. Never commit or attach the PFX to a Release. The public .cer is included with each Release.

The setup script refuses to overwrite existing secrets or local certificate files. It does not silently rotate an existing signing identity.

## Publishing a Release

The Publish signed Windows Release workflow runs when a version tag is pushed. The tag must match the version already present in src/Wino.Mail.WinUI/Package.appxmanifest; no version-bump commit is required.

Beta (published as a GitHub prerelease):

~~~powershell
git tag beta/v2.2.26.0
git push origin beta/v2.2.26.0
~~~

Stable Sideload:

~~~powershell
git tag sideload/v2.2.26.0
git push origin sideload/v2.2.26.0
~~~

Use each version tag once. Published Releases are immutable. If a workflow fails after creating its draft Release, rerun that failed workflow: it resumes the draft, replaces assets with the same names, verifies the complete asset list, and only then publishes it. A published Release is never overwritten. Publishing happens only after compilation, persistent signing, timestamp verification, package inventory, installation, and BackgroundSyncHost runtime checks all pass.

The resulting GitHub Release contains the MSIXBundle, the public signing certificate, the installer ZIP, metadata, inventory, and SHA-256 checksums.

## Installing or updating

1. Download the Release's installer ZIP and extract it.
2. If this is the first install on this Windows device and the Release certificate is not yet trusted, open PowerShell as Administrator. After the certificate is trusted once, subsequent updates can run from a normal PowerShell window.
3. Run:

~~~powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File .\Install-WinoMailRelease.ps1
~~~

The installer validates the bundle identity, Publisher, version, SHA-256 values, signing certificate, and timestamp. On the first install, it imports the included public certificate into LocalMachine\TrustedPeople. This is the Windows MSIX trust store for a self-signed package publisher; the installer does not add the certificate to the Trusted Root store. Subsequent Releases signed by the same certificate reuse that trust entry.

For an existing installation, the installer:
- requires the same package family and Publisher;
- skips an already-installed identical version rather than reinstalling different bytes under the same version;
- refuses downgrades;
- installs only a higher version using Add-AppxPackage;
- never calls Remove-AppxPackage.

Windows performs an in-place package update for the same package family. The existing app data is not deleted. Beta (WinoMail.Beta) and Sideload (WinoMail.Sideload) are separate families and do not share settings or app data.

## Why old Releases are not rewritten

The historic 2.2.11 and 2.2.23 Beta packages were signed with seven-day CI certificates and were not timestamped. Their signatures cannot be made long-lived by changing the certificate file beside them. Their assets remain unchanged. Installing a different package under the same version can also produce 0x80073cfb.

The next higher-version Release is built with the persistent signer and an RFC 3161 timestamp. A trusted timestamp allows Windows to validate the signature at signing time after the signing certificate later expires, provided the timestamp chain remains trusted.

## Trust model

This fork-generated certificate is self-signed. It is intended for the controlled devices where its public .cer is explicitly trusted; it is not a publicly trusted commercial certificate. Other users must deliberately trust the same public certificate before installing the packages. Public mass distribution requires a publicly trusted signing service/certificate and is outside this fork's current credentials.
