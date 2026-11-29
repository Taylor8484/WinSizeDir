# SPDX-License-Identifier: GPL-3.0-or-later
#
# Phase 0B benchmark runner (SPEC §12). VIRTUAL MACHINE ONLY, elevated. Runs the harness
# enumerate command repeatedly against the benchmark fixture volume and writes every run
# as one JSON line, plus the environment it ran in.
#
#   pwsh -NoProfile -File tests\indexing-harness\bench.ps1 -OutDir docs\benchmarks\<name> [-Runs 5]
#
# Warm: one unrecorded run, then -Runs recorded runs back to back.
# Cold: the fixture VHDX is detached and attached again before every recorded run, which
# empties the guest's file system cache for that volume. The host may still cache the
# VHDX file, so a "cold" run here is guest-cold, not device-cold.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $OutDir,

    [int] $Runs = 5,

    [string] $Root = 'S:\bench',

    [string] $Vhdx = 'C:\FolderSizeFixtures\bench.vhdx',

    [string] $Letter = 'S',

    [string] $Label = 'FSBENCH',

    # 'directory': the directory-provider set run first. 'layout': the file layout provider
    # against the directory provider and the baseline, all over the whole volume (-Root must
    # then be a volume root such as S:\).
    [ValidateSet('directory', 'layout')]
    [string] $Set = 'directory'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Harness = Join-Path $RepoRoot 'out\dotnet\bin\IndexingHarness\release_win-x64\indexing-harness.exe'
$Fixture = Join-Path $PSScriptRoot 'fixture.ps1'
if (-not (Test-Path $Harness)) { throw "Harness not built: $Harness" }
$model = (Get-CimInstance Win32_ComputerSystem).Model
if ($model -ne 'Virtual Machine') { throw "Not a Hyper-V guest (model '$model')." }

New-Item -ItemType Directory -Force $OutDir | Out-Null
$raw = Join-Path $OutDir 'raw.jsonl'
if (Test-Path $raw) { throw "$raw exists; choose a new -OutDir." }

# Configurations: name, harness arguments, and whether it also runs cold.
$Configs = @(
    @{ Name = 'directory-null-4KiB'; Args = @('--provider', 'directory', '--sink', 'null', '--buffer', '4096'); Cold = $false }
    @{ Name = 'directory-null-64KiB'; Args = @('--provider', 'directory', '--sink', 'null', '--buffer', '65536'); Cold = $true }
    @{ Name = 'directory-null-256KiB'; Args = @('--provider', 'directory', '--sink', 'null', '--buffer', '262144'); Cold = $false }
    @{ Name = 'directory-null-1MiB'; Args = @('--provider', 'directory', '--sink', 'null', '--buffer', '1048576'); Cold = $true }
    @{ Name = 'directory-null-4MiB'; Args = @('--provider', 'directory', '--sink', 'null', '--buffer', '4194304'); Cold = $false }
    @{ Name = 'directory-count-64KiB'; Args = @('--provider', 'directory', '--sink', 'count', '--buffer', '65536'); Cold = $false }
    @{ Name = 'directory-totals-64KiB'; Args = @('--provider', 'directory', '--sink', 'totals', '--buffer', '65536'); Cold = $false }
    @{ Name = 'dotnet-baseline'; Args = @('--provider', 'dotnet'); Cold = $true }
)
if ($Set -eq 'layout') {
    $Configs = @(
        @{ Name = 'layout-null-64KiB'; Args = @('--provider', 'layout', '--sink', 'null', '--buffer', '65536'); Cold = $false }
        @{ Name = 'layout-null-1MiB'; Args = @('--provider', 'layout', '--sink', 'null', '--buffer', '1048576'); Cold = $true }
        @{ Name = 'layout-null-4MiB'; Args = @('--provider', 'layout', '--sink', 'null', '--buffer', '4194304'); Cold = $true }
        @{ Name = 'layout-totals-1MiB'; Args = @('--provider', 'layout', '--sink', 'totals', '--buffer', '1048576'); Cold = $false }
        @{ Name = 'directory-null-64KiB'; Args = @('--provider', 'directory', '--sink', 'null', '--buffer', '65536'); Cold = $true }
        @{ Name = 'directory-totals-64KiB'; Args = @('--provider', 'directory', '--sink', 'totals', '--buffer', '65536'); Cold = $false }
        @{ Name = 'dotnet-baseline'; Args = @('--provider', 'dotnet'); Cold = $true }
    )
}

function Invoke-Run([hashtable] $config, [string] $mode, [int] $index, [bool] $record) {
    $line = & $Harness enumerate --root $Root --label $config.Name @($config.Args) | Select-Object -Last 1
    if ($LASTEXITCODE -notin 0) { throw "harness failed ($LASTEXITCODE) on $($config.Name): $line" }
    if ($record) {
        $obj = $line | ConvertFrom-Json -AsHashtable
        $obj['mode'] = $mode
        $obj['run'] = $index
        ($obj | ConvertTo-Json -Compress -Depth 5) | Add-Content -Path $raw -Encoding utf8NoBOM
        $m = $obj['metrics']
        Write-Host ('  {0,-24} {1,-4} #{2}  {3,9:N0} ms  cpu {4,8:N0} ms  entries {5}' -f $config.Name, $mode, $index, $m['wallMs'], $m['cpuMs'], $obj['entries'])
    }
}

function Restart-Volume {
    & pwsh -NoProfile -File $Fixture detach -Path $Vhdx -Letter $Letter -Label $Label | Out-Null
    & pwsh -NoProfile -File $Fixture attach -Path $Vhdx -Letter $Letter -Label $Label | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'remount failed' }
}

# Environment record (SPEC §12: build, hardware, filters, Defender, cache state).
$cv = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$mp = Get-MpComputerStatus -ErrorAction SilentlyContinue
$environment = [ordered]@{
    utc = (Get-Date).ToUniversalTime().ToString('o')
    machine = 'Hyper-V Generation 2 guest (results are virtual-machine results)'
    osBuild = "$($cv.CurrentBuild).$($cv.UBR)"
    displayVersion = $cv.DisplayVersion
    cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name.Trim()
    logicalProcessors = [Environment]::ProcessorCount
    memoryGB = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB, 1)
    guestDisk = (Get-PhysicalDisk | Select-Object -First 1 | ForEach-Object { "$($_.FriendlyName) ($($_.BusType))" })
    fixture = "$Vhdx, dynamic VHDX on the guest system disk, NTFS, label $Label"
    defenderRealTime = if ($mp) { $mp.RealTimeProtectionEnabled } else { 'unknown' }
    filterDrivers = @(& fltmc.exe filters 2>$null | Select-Object -Skip 3 | ForEach-Object { ($_ -split '\s+')[0] } | Where-Object { $_ })
    dotnet = (& dotnet --version)
    harnessCommit = (& git -C $RepoRoot rev-parse --short HEAD)
    harnessDirty = [bool](& git -C $RepoRoot status --porcelain)
    harnessSha256 = (Get-FileHash $Harness -Algorithm SHA256).Hash
    indexingLibrarySha256 = (Get-FileHash (Join-Path (Split-Path $Harness) 'FolderSize.Indexing.dll') -Algorithm SHA256).Hash
    runsPerConfiguration = $Runs
}
$environment | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $OutDir 'environment.json') -Encoding utf8NoBOM

Write-Host "Warm runs"
foreach ($c in $Configs) {
    Invoke-Run $c 'warm' 0 $false
    for ($i = 1; $i -le $Runs; $i++) { Invoke-Run $c 'warm' $i $true }
}

Write-Host "Cold runs (remount before each)"
foreach ($c in $Configs | Where-Object { $_.Cold }) {
    for ($i = 1; $i -le $Runs; $i++) {
        Restart-Volume
        Invoke-Run $c 'cold' $i $true
    }
}

Write-Host "Raw results: $raw"
