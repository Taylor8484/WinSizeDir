# SPDX-License-Identifier: GPL-3.0-or-later
#
# Phase 1 index build benchmark (SPEC §12). VIRTUAL MACHINE ONLY, elevated. Builds and
# publishes a fresh index generation of -Root -Runs times (after one unrecorded run) and
# writes each run's JSON line. Each publish deletes the previous generation.
#
#   pwsh -NoProfile -File tests\indexing-harness\bench-index.ps1 -OutDir docs\benchmarks\<name> [-Root S:\] [-Runs 5]

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $OutDir,
    [string] $Root = 'S:\',
    [string] $DbDir = 'C:\FolderSizeFixtures\db-bench',
    [int] $Runs = 5
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Harness = Join-Path $RepoRoot 'out\dotnet\bin\IndexingHarness\release_win-x64\indexing-harness.exe'
if ((Get-CimInstance Win32_ComputerSystem).Model -ne 'Virtual Machine') { throw 'Not a Hyper-V guest.' }
New-Item -ItemType Directory -Force $OutDir | Out-Null
$raw = Join-Path $OutDir 'raw.jsonl'
if (Test-Path $raw) { throw "$raw exists; choose a new -OutDir." }

$cv = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
[ordered]@{
    utc = (Get-Date).ToUniversalTime().ToString('o')
    machine = 'Hyper-V Generation 2 guest (results are virtual-machine results)'
    osBuild = "$($cv.CurrentBuild).$($cv.UBR)"
    cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name.Trim()
    logicalProcessors = [Environment]::ProcessorCount
    memoryGB = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB, 1)
    root = $Root
    databaseDirectory = "$DbDir (guest system disk)"
    sqlite = 'Microsoft.Data.Sqlite 10.0.15, SQLitePCLRaw 2.1.13 (SQLite 3.53.x); WAL, synchronous=FULL'
    harnessCommit = (& git -C $RepoRoot rev-parse --short HEAD)
    harnessDirty = [bool](& git -C $RepoRoot status --porcelain)
    harnessSha256 = (Get-FileHash $Harness -Algorithm SHA256).Hash
    defenderRealTime = (Get-MpComputerStatus -ErrorAction SilentlyContinue).RealTimeProtectionEnabled
} | ConvertTo-Json | Set-Content (Join-Path $OutDir 'environment.json') -Encoding utf8NoBOM

for ($i = 0; $i -le $Runs; $i++) {
    $line = & $Harness index-build --root $Root --dir $DbDir --key bench --label "run-$i" | Select-Object -Last 1
    if ($LASTEXITCODE -ne 0) { throw "index-build failed: $line" }
    $o = $line | ConvertFrom-Json
    Write-Host ('  run {0}: enumerate+load {1:N0} ms, index {2:N0}, totals {3:N0}, verify {4:N0}, publish {5:N0}; db {6:N0} MB, WAL after load {7:N0} MB, peak WS {8:N0} MB' -f $i,
        $o.enumerateAndLoadMs, $o.indexMs, $o.totalsMs, $o.verifyMs, $o.publishMs, ($o.databaseBytes / 1MB), ($o.walBytesAfterLoad / 1MB), ($o.metrics.peakWorkingSetBytes / 1MB))
    if ($i -gt 0) { $line | Add-Content -Path $raw -Encoding utf8NoBOM }
}
Write-Host "Raw results: $raw"
