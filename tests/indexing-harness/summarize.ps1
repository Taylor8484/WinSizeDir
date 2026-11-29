# SPDX-License-Identifier: GPL-3.0-or-later
#
# Summarises a bench.ps1 raw.jsonl: per configuration and mode, the median, minimum and
# maximum of wall time, CPU time, peak working set and managed allocations, and the
# median entry rate. Writes summary.md next to the raw file. Reads nothing else.
#
#   pwsh -NoProfile -File tests\indexing-harness\summarize.ps1 -OutDir docs\benchmarks\<name>

[CmdletBinding()]
param([Parameter(Mandatory = $true)] [string] $OutDir)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$rows = Get-Content (Join-Path $OutDir 'raw.jsonl') | ForEach-Object { $_ | ConvertFrom-Json }
function Get-Median([double[]] $v) { $s = $v | Sort-Object; $n = $s.Count; if ($n % 2) { $s[($n - 1) / 2] } else { ($s[$n / 2 - 1] + $s[$n / 2]) / 2 } }

$lines = @(
    '| Configuration | Mode | Runs | Wall ms median (min–max) | CPU ms median | Entries/s median | Peak working set MB median | Allocated MB median | Read ops median |'
    '|---|---|---|---|---|---|---|---|---|'
)
foreach ($g in $rows | Group-Object { "$($_.label)|$($_.mode)" } | Sort-Object { $_.Group[0].mode }, Name) {
    $r = $g.Group
    $wall = [double[]]@($r | ForEach-Object { $_.metrics.wallMs })
    $cpu = [double[]]@($r | ForEach-Object { $_.metrics.cpuMs })
    $rate = [double[]]@($r | ForEach-Object { $_.entries / ($_.metrics.wallMs / 1000) })
    $ws = [double[]]@($r | ForEach-Object { $_.metrics.peakWorkingSetBytes / 1MB })
    $alloc = [double[]]@($r | ForEach-Object { $_.metrics.allocatedBytes / 1MB })
    $reads = [double[]]@($r | ForEach-Object { $_.metrics.readOperations })
    $lines += '| {0} | {1} | {2} | {3:N0} ({4:N0}–{5:N0}) | {6:N0} | {7:N0} | {8:N1} | {9:N1} | {10:N0} |' -f `
        $r[0].label, $r[0].mode, $r.Count, (Get-Median $wall), ($wall | Measure-Object -Minimum).Minimum, ($wall | Measure-Object -Maximum).Maximum,
        (Get-Median $cpu), (Get-Median $rate), (Get-Median $ws), (Get-Median $alloc), (Get-Median $reads)
}
$entries = ($rows | Select-Object -First 1).entries
$lines += ''
$lines += "Entries per run: $entries. Every run of a configuration reported the same entry count: $((@($rows | Group-Object label | Where-Object { @($_.Group.entries | Sort-Object -Unique).Count -ne 1 })).Count -eq 0)."
$lines | Set-Content (Join-Path $OutDir 'summary.md') -Encoding utf8NoBOM
$lines
