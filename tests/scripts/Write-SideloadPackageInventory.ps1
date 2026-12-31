#requires -Version 7.0

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Leaf })]
    [string]$BundlePath,
    [Parameter(Mandatory)]
    [string]$OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$bundlePathResolved = (Resolve-Path -LiteralPath $BundlePath).Path
$bundleBytes = (Get-Item -LiteralPath $bundlePathResolved).Length
$rows = [Collections.Generic.List[object]]::new()
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('Wino-Sideload-Package-Inventory-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $tempRoot -Force

try {
    $bundle = [IO.Compression.ZipFile]::OpenRead($bundlePathResolved)
    try {
        $packages = @($bundle.Entries | Where-Object { $_.FullName -match '\.(msix|appx)$' })
        if ($packages.Count -eq 0) {
            throw 'The MSIXBundle contains no inner MSIX or APPX packages.'
        }

        foreach ($package in $packages) {
            $innerPath = Join-Path $tempRoot ([guid]::NewGuid().ToString('N') + [IO.Path]::GetExtension($package.FullName))
            $input = $package.Open()
            try {
                $output = [IO.File]::Open($innerPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                try { $input.CopyTo($output) } finally { $output.Dispose() }
            }
            finally { $input.Dispose() }

            $inner = [IO.Compression.ZipFile]::OpenRead($innerPath)
            try {
                foreach ($entry in $inner.Entries) {
                    if ([string]::IsNullOrEmpty($entry.Name)) { continue }
                    $normalized = $entry.FullName.Replace('\', '/')
                    $category = if ($normalized -match '(^|/)BackgroundSyncHost/') { 'BackgroundSyncHost' } else { 'Application' }
                    $rows.Add([pscustomobject]@{
                        Package = $package.FullName
                        Category = $category
                        Path = $normalized
                        SizeBytes = [long]$entry.Length
                      CompressedSizeBytes = [long]$entry.CompressedLength
                    })
                }
            }
            finally { $inner.Dispose() }
        }
    }
    finally { $bundle.Dispose() }

    if ($rows.Count -eq 0) { throw 'The inner MSIX packages contain no file entries.' }
    $duplicatePlatformModels = @($rows | Where-Object { $_.Path -match '^Wino\.Platform\.Windows/Models/(Nlu|Magika)/' })
    $rootNluModels = @($rows | Where-Object { $_.Path -match '^Models/Nlu/pack-v18/' })
    $rootMagikaModels = @($rows | Where-Object { $_.Path -match '^Models/Magika/standard_v3_3/' })
    $hostAiPayload = @($rows | Where-Object {
        $_.Category -eq 'BackgroundSyncHost' -and
        ($_.Path -match '(^|/)Models/' -or $_.Path -match '(^|/)(onnxruntime[^/]*|DirectML)\.dll$')
    })

    $outputDirectory = Split-Path -Parent $OutputPath
    if (-not (Test-Path -LiteralPath $outputDirectory -PathType Container)) {
        $null = New-Item -ItemType Directory -Path $outputDirectory -Force
    }
    $rows | Sort-Object Package, Path | Export-Csv -LiteralPath $OutputPath -NoTypeInformation -Encoding utf8

    $totalUncompressed = [long](($rows | Measure-Object -Property SizeBytes -Sum).Sum)
    $totalCompressed = [long](($rows | Measure-Object -Property CompressedSizeBytes -Sum).Sum)
    $hostRows = @($rows | Where-Object Category -eq 'BackgroundSyncHost')
    $hostBytes = if ($hostRows.Count -gt 0) { [long](($hostRows | Measure-Object -Property SizeBytes -Sum).Sum) } else { 0L }
    $hostCompressedBytes = if ($hostRows.Count -gt 0) { [long](($hostRows | Measure-Object -Property CompressedSizeBytes -Sum).Sum) } else { 0L }
    $duplicatePlatformModelBytes = if ($duplicatePlatformModels.Count -gt 0) { [long](($duplicatePlatformModels | Measure-Object -Property SizeBytes -Sum).Sum) } else { 0L }
    $duplicatePlatformModelCompressedBytes = if ($duplicatePlatformModels.Count -gt 0) { [long](($duplicatePlatformModels | Measure-Object -Property CompressedSizeBytes -Sum).Sum) } else { 0L }
    $summary = [Collections.Generic.List[string]]::new()
    $summary.Add('## Sideload package inventory')
    $summary.Add('')
    $summary.Add(('- MSIXBundle: **{0:N0} bytes** ({1:N2} MiB)' -f $bundleBytes, ($bundleBytes / 1MB)))
    $summary.Add(('- Uncompressed inner package files: **{0:N0} bytes** across {1:N0} files' -f $totalUncompressed, $rows.Count))
    $summary.Add(('- Compressed inner package files: **{0:N0} bytes**' -f $totalCompressed))
    $summary.Add(('- BackgroundSyncHost files: **{0:N0} uncompressed bytes** and **{1:N0} compressed bytes** across {2:N0} files' -f $hostBytes, $hostCompressedBytes, $hostRows.Count))
    $summary.Add(('- Duplicate Wino.Platform.Windows model entries: **{0:N0}** ({1:N0} uncompressed; {2:N0} compressed bytes)' -f $duplicatePlatformModels.Count, $duplicatePlatformModelBytes, $duplicatePlatformModelCompressedBytes))
    $summary.Add(('- BackgroundSyncHost local AI entries: **{0:N0}**' -f $hostAiPayload.Count))
    $summary.Add('')
    $summary.Add('### Largest package files by compressed size')
    $summary.Add('')
    $summary.Add('| Compressed (bytes) | Uncompressed (bytes) | Package | Path |')
    $summary.Add('| ---: | ---: | --- | --- |')
    foreach ($row in $rows | Sort-Object CompressedSizeBytes -Descending | Select-Object -First 40) {
        $safePath = $row.Path.Replace('|', '\|')
        $summary.Add(('| {0:N0} | {1:N0} | {2} | {3} |' -f $row.CompressedSizeBytes, $row.SizeBytes, $row.Package, $safePath))
    }
    $summaryText = $summary -join [Environment]::NewLine
    Write-Host $summaryText
    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $summaryText
    }

    if ($duplicatePlatformModels.Count -gt 0) {
        $paths = ($duplicatePlatformModels | Select-Object -ExpandProperty Path -Unique) -join ', '
        throw "Duplicate Wino.Platform.Windows model payload remains in the MSIX: $paths. Inventory: $OutputPath"
    }
    if ($rootNluModels.Count -eq 0 -or $rootMagikaModels.Count -eq 0) {
        throw "The canonical application-root NLU or Magika model payload is missing. Inventory: $OutputPath"
    }
    if ($hostAiPayload.Count -gt 0) {
        $paths = ($hostAiPayload | Select-Object -ExpandProperty Path -Unique) -join ', '
        throw "Unexpected local AI payload remains in BackgroundSyncHost: $paths. Inventory: $OutputPath"
    }

    Write-Host "Sideload bundle inventory checks passed: $bundleBytes bytes compressed."
}
finally {
    if (Test-Path -LiteralPath $tempRoot -PathType Container) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}
