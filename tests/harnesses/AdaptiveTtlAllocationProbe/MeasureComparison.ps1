param(
    [Parameter(Mandatory)][string]$CurrentDirectory,
    [Parameter(Mandatory)][string]$BaselineDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$currentRoot = (Resolve-Path -LiteralPath $CurrentDirectory).Path
$baselineRoot = (Resolve-Path -LiteralPath $BaselineDirectory).Path
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Use a new output directory to preserve previous attempts.' }
$null = New-Item -ItemType Directory -Path $OutputDirectory
$outputRoot = (Resolve-Path -LiteralPath $OutputDirectory).Path

function Get-Manifest([string]$Root) {
    @(Get-ChildItem -LiteralPath $Root -Recurse -File | ForEach-Object {
        [pscustomobject]@{ Path = [IO.Path]::GetRelativePath($Root, $_.FullName); Hash = (Get-FileHash -LiteralPath $_.FullName).Hash }
    } | Sort-Object Path)
}
$currentFiles = Get-Manifest $currentRoot
$baselineFiles = Get-Manifest $baselineRoot
if (Compare-Object $currentFiles.Path $baselineFiles.Path) { throw 'Runtime file populations differ.' }
$different = @($currentFiles | Where-Object {
    $path = $_.Path
    $_.Hash -ne ($baselineFiles | Where-Object Path -eq $path).Hash
})
if ($different.Count -ne 2 -or @($different | Where-Object Path -notin @('Excalibur.Caching.dll', 'Excalibur.Caching.pdb')).Count -ne 0) {
    throw 'Expected only caching DLL/PDB to differ.'
}
@{ current = $currentFiles; baseline = $baselineFiles } | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $outputRoot 'payload-manifests.json')
$runs = @()
for ($block = 1; $block -le 2; $block++) {
    $position = 0
    foreach ($arm in @('current', 'baseline', 'baseline', 'current')) {
        $position++
        $root = if ($arm -eq 'current') { $currentRoot } else { $baselineRoot }
        $name = "$block-$position-$arm"
        $csv = Join-Path $outputRoot "$name.csv"
        $metadata = Join-Path $outputRoot "$name.metadata.txt"
        & (Join-Path $root 'AdaptiveTtlAllocationProbe.exe') > $csv 2> $metadata
        $processExit = $LASTEXITCODE
        $processExit | Set-Content (Join-Path $outputRoot "$name.exit")
        if ($processExit -ne 0) { throw "Process $name failed: $processExit" }
        $expectedHash = (Get-FileHash -LiteralPath (Join-Path $root 'Excalibur.Caching.dll')).Hash
        if (!(Select-String -LiteralPath $metadata -SimpleMatch "SHA256=$expectedHash")) { throw "Wrong loaded assembly in $name" }
        $rows = @(Import-Csv -LiteralPath $csv)
        if ($rows.Count -ne 2 -or $rows[0].cacheSize -ne '100' -or $rows[1].cacheSize -ne '1000' -or @($rows | Where-Object invocations -ne '100000').Count -ne 0) {
            throw "Invalid measurement population in $name"
        }
        $runs += [pscustomobject]@{ block = $block; position = $position; arm = $arm; rows = $rows; metadata = Get-Content -LiteralPath $metadata }
    }
}
$pairs = @()
foreach ($block in 1, 2) {
    foreach ($size in '100', '1000') {
        foreach ($candidate in @($runs | Where-Object { $_.block -eq $block -and $_.arm -eq 'current' })) {
            foreach ($baseline in @($runs | Where-Object { $_.block -eq $block -and $_.arm -eq 'baseline' })) {
                $a = $candidate.rows | Where-Object cacheSize -eq $size
                $b = $baseline.rows | Where-Object cacheSize -eq $size
                $ratio = ([double]$a.elapsedTicks / [double]$a.stopwatchFrequency) / ([double]$b.elapsedTicks / [double]$b.stopwatchFrequency)
                $pairs += [pscustomobject]@{ block = $block; cacheSize = $size; currentPosition = $candidate.position; baselinePosition = $baseline.position; savedBytesPerCall = ([double]$b.allocatedBytes - [double]$a.allocatedBytes) / 100000; elapsedRatio = $ratio; investigateElapsed = $ratio -gt 1.1 }
            }
        }
    }
}
@{ runs = $runs; comparisons = $pairs; scope = 'New source-isolated finite caller-thread allocation comparison; elapsed ratios are diagnostics only.' } |
    ConvertTo-Json -Depth 7 | Set-Content (Join-Path $outputRoot 'comparison.json')
$pairs | Format-Table
