# SPDX-License-Identifier: GPL-3.0-or-later
#
# Explorer spike runbook commands. VIRTUAL MACHINE ONLY: every command checks that
# it runs inside a Hyper-V guest and stops otherwise. Never run this on a physical
# machine. See tests/explorer-spike/README.md for the order of runs.
#
#   pwsh -NoProfile -File tests\explorer-spike\vm.ps1 <command> [options]
#
# Non-elevated commands:
#   status             What is registered, opted in, and which processes hold the DLL.
#   fixture            Create the mock fixture folders under C:\FolderSizeSpike.
#   opt-in             Write the per-user opt-in file (see -Candidate, -Serve, -Backend, ...).
#   opt-out            Delete the opt-in file. After an Explorer restart the adapter is inert.
#   rearm              Delete the crash-loop marker. Run before a planned logoff or restart.
#   restart-explorer   Rearm, then end and restart this user's Explorer.
#   log                Show the end of the newest adapter log.
#
# Elevated commands (approve the prompt at the VM console):
#   register           Copy the built DLL to Program Files and register ONE route (-Route).
#   unregister         Remove every registry key this script can create. Idempotent.
#   remove-files       Delete the Program Files copy once no process holds the DLL.
#   crash-dumps        Turn on full local crash dumps for explorer.exe (asked for first).

[CmdletBinding()]
param(
    [Parameter(Position = 0, Mandatory = $true)]
    [ValidateSet('status', 'fixture', 'opt-in', 'opt-out', 'rearm', 'restart-explorer', 'log',
        'register', 'unregister', 'remove-files', 'crash-dumps')]
    [string] $Command,

    [ValidateSet('property-handler', 'overlay', 'context-menu')]
    [string] $Route,

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',

    [ValidateSet('none', 'property-store', 'get-size')]
    [string] $Candidate = 'none',

    [switch] $Serve,

    [ValidateSet('immediate', 'delayed', 'hung', 'disconnected')]
    [string] $Backend = 'immediate',

    [ValidateRange(0, 600000)]
    [int] $DelayMs = 500,

    [switch] $NoRefresh,

    [int] $Lines = 60
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$SpikeRoot = $PSScriptRoot
$RepoRoot = (Resolve-Path (Join-Path $SpikeRoot '..\..')).Path
$DllName = 'foldersize-spike.dll'
$InstallRoot = Join-Path $env:ProgramFiles 'FolderSizeSpike'
$UserDir = Join-Path $env:LOCALAPPDATA 'FolderSizeSpike'
$OptInFile = Join-Path $UserDir 'opt-in.txt'
$ArmedFile = Join-Path $UserDir 'armed.txt'
$FixtureRoot = 'C:\FolderSizeSpike'

# Must match tests/explorer-spike/adapter/clsids.h.
$Clsid = @{
    'property-handler' = '{93F6DBC0-B098-42C3-9978-0CEA4C9A3542}'
    'overlay'          = '{928501EA-2248-4F08-B683-694A930A33FF}'
    'context-menu'     = '{79AA509B-548A-4A34-8726-8ADB18D31DF4}'
}
$ClassNames = @{
    'property-handler' = 'FolderSize spike property handler'
    'overlay'          = 'FolderSize spike overlay identifier (load point only)'
    'context-menu'     = 'FolderSize spike context menu (no items)'
}
$ThreadingModel = @{
    'property-handler' = 'Both'
    'overlay'          = 'Apartment'
    'context-menu'     = 'Apartment'
}
$ClassesRoot = 'HKLM:\SOFTWARE\Classes'
$PropertyHandlerKey = "$ClassesRoot\Directory\ShellEx\PropertyHandler"
$ContextMenuKey = "$ClassesRoot\Directory\shellex\ContextMenuHandlers\FolderSizeSpike"
$OverlayKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers\FolderSizeSpike'
$OverlayParent = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers'
$ApprovedKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved'
$LocalDumpsKey = 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\explorer.exe'

function Assert-VirtualMachine {
    $model = (Get-CimInstance Win32_ComputerSystem).Model
    $guestKey = Test-Path 'HKLM:\SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters'
    if ($model -ne 'Virtual Machine' -or -not $guestKey) {
        throw "Not a Hyper-V guest (model '$model'). This script runs only inside the spike virtual machine."
    }
}

function Test-Elevated {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Assert-Elevated {
    if (-not (Test-Elevated)) { throw "'$Command' needs an elevated PowerShell 7 (Run as administrator)." }
}

function Get-DefaultValue([string] $key) {
    if (-not (Test-Path $key)) { return $null }
    return (Get-Item $key).GetValue('')
}

function Get-ModuleHolders {
    # tasklist /m sees every process when elevated; non-elevated it misses processes of
    # other users and elevated processes. The output says which view it is.
    $raw = & tasklist.exe /m $DllName /fo csv /nh 2>$null
    $holders = @()
    foreach ($line in $raw) {
        if ($line -match '^"([^"]+)","(\d+)"') { $holders += [pscustomobject]@{ Image = $Matches[1]; Pid = [int]$Matches[2] } }
    }
    foreach ($holder in $holders) {
        $process = Get-CimInstance Win32_Process -Filter "ProcessId = $($holder.Pid)" -ErrorAction SilentlyContinue
        $holder | Add-Member Path ($process ? $process.ExecutablePath : '?')
        $holder | Add-Member Session ($process ? $process.SessionId : '?')
    }
    return $holders
}

function Show-Status {
    "Elevated view: $(Test-Elevated)"
    ''
    'Registration:'
    foreach ($route in $Clsid.Keys | Sort-Object) {
        $server = Get-DefaultValue "$ClassesRoot\CLSID\$($Clsid[$route])\InprocServer32"
        "  CLSID $route : $(if ($server) { $server } else { 'not registered' })"
    }
    "  Directory\ShellEx\PropertyHandler = $(Get-DefaultValue $PropertyHandlerKey)"
    "  Directory context-menu handler    = $(Get-DefaultValue $ContextMenuKey)"
    "  Overlay identifier                = $(Get-DefaultValue $OverlayKey)"
    $overlays = @(Get-ChildItem $OverlayParent -ErrorAction SilentlyContinue)
    "  Overlay identifiers registered in total: $($overlays.Count) (names sorted: $((($overlays | ForEach-Object PSChildName | Sort-Object) -join ', ')))"
    "  LocalDumps\explorer.exe: $(if (Test-Path $LocalDumpsKey) { (Get-ItemProperty $LocalDumpsKey | Select-Object DumpFolder, DumpType, DumpCount | Out-String).Trim() } else { 'not set' })"
    ''
    "Opt-in file ($OptInFile):"
    if (Test-Path $OptInFile) { Get-Content $OptInFile | ForEach-Object { "  $_" } } else { '  absent (adapter inert for this user)' }
    "Crash-loop marker: $(if (Test-Path $ArmedFile) { (Get-Content $ArmedFile -Raw).Trim() } else { 'absent' })"
    ''
    "Processes holding ${DllName}:"
    $holders = @(Get-ModuleHolders)
    if ($holders.Count -eq 0) { '  none' } else { $holders | Format-Table -AutoSize | Out-String | ForEach-Object { $_.TrimEnd() } }
    ''
    'Explorer processes:'
    Get-CimInstance Win32_Process -Filter "Name = 'explorer.exe'" |
        ForEach-Object { "  pid $($_.ProcessId) session $($_.SessionId) $($_.ExecutablePath)" }
}

function New-Fixture {
    $folders = 'Small', 'Medium', 'Large', 'Huge', 'Zero', 'Unlisted', 'Files'
    foreach ($name in $folders) { New-Item -ItemType Directory -Force (Join-Path $FixtureRoot $name) | Out-Null }
    # Real files with known sizes, to check that file sizes are unchanged.
    $files = @{ 'Files\one-kib.bin' = 1024; 'Files\ten-kib.bin' = 10240; 'Files\one-mib.bin' = 1048576; 'Files\empty.bin' = 0 }
    foreach ($entry in $files.GetEnumerator()) {
        $path = Join-Path $FixtureRoot $entry.Key
        $stream = [IO.File]::Open($path, [IO.FileMode]::Create)
        try { $stream.SetLength($entry.Value) } finally { $stream.Dispose() }
    }
    $many = Join-Path $FixtureRoot 'Many'
    New-Item -ItemType Directory -Force $many | Out-Null
    1..2000 | ForEach-Object { New-Item -ItemType Directory -Force (Join-Path $many ('D{0:D4}' -f $_)) | Out-Null }
    "Fixture ready under $FixtureRoot (mock sizes are compiled into the adapter; folders on disk are empty)."
}

function Write-OptIn {
    New-Item -ItemType Directory -Force $UserDir | Out-Null
    $lines = @(
        'opt-in=folder-size-spike'
        "candidate=$Candidate"
        "serve=$(if ($Serve) { 'on' } else { 'off' })"
        "backend=$Backend"
        "delay-ms=$DelayMs"
        "refresh=$(if ($NoRefresh) { 'off' } else { 'on' })"
    )
    [IO.File]::WriteAllLines($OptInFile, $lines, [Text.Encoding]::ASCII)
    "Wrote $OptInFile :"
    $lines | ForEach-Object { "  $_" }
    'Takes effect at the next Explorer start (vm.ps1 restart-explorer).'
}

function Restart-UserExplorer {
    # From an elevated prompt the new Explorer would run elevated.
    if (Test-Elevated) { throw 'Run restart-explorer from a NON-elevated PowerShell.' }
    Remove-Item $ArmedFile -ErrorAction SilentlyContinue
    $session = (Get-Process -Id $PID).SessionId
    Get-Process explorer -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session | Stop-Process -Force
    Start-Sleep -Seconds 3
    if (-not (Get-Process explorer -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)) {
        Start-Process (Join-Path $env:WINDIR 'explorer.exe')
    }
    'Explorer restarted.'
}

function Show-Log {
    $log = Get-ChildItem $UserDir -Filter 'adapter-*.log' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1
    if (-not $log) { 'No adapter log yet.'; return }
    "== $($log.FullName)"
    Get-Content $log.FullName -Tail $Lines
}

function Register-Route {
    Assert-Elevated
    if (-not $Route) { throw 'register needs -Route property-handler|overlay|context-menu' }
    $built = Join-Path $RepoRoot "out\x64\$Configuration\adapter\$DllName"
    if (-not (Test-Path $built)) { throw "Build output not found: $built (run spike.ps1 build -Configuration $Configuration)" }
    foreach ($other in $Clsid.Keys) {
        if (Test-Path "$ClassesRoot\CLSID\$($Clsid[$other])") { throw "A spike route is already registered ($other). Run 'vm.ps1 unregister' and restart Explorer first: one route per run." }
    }
    if ($Route -eq 'property-handler' -and (Test-Path $PropertyHandlerKey)) {
        throw "$PropertyHandlerKey already exists (value '$(Get-DefaultValue $PropertyHandlerKey)'). It is a single slot; not overwriting it."
    }

    $hash = (Get-FileHash $built -Algorithm SHA256).Hash
    $targetDir = Join-Path $InstallRoot $hash.Substring(0, 12)
    New-Item -ItemType Directory -Force $targetDir | Out-Null
    $target = Join-Path $targetDir $DllName
    Copy-Item $built $target -Force
    Copy-Item (Join-Path $SpikeRoot 'way-out.cmd') (Join-Path $InstallRoot 'way-out.cmd') -Force

    $classId = $Clsid[$Route]
    $classKey = "$ClassesRoot\CLSID\$classId"
    New-Item -Force $classKey | Out-Null
    Set-Item $classKey -Value $ClassNames[$Route]
    New-Item -Force "$classKey\InprocServer32" | Out-Null
    Set-Item "$classKey\InprocServer32" -Value $target
    New-ItemProperty "$classKey\InprocServer32" -Name ThreadingModel -Value $ThreadingModel[$Route] -Force | Out-Null
    New-ItemProperty $ApprovedKey -Name $classId -Value $ClassNames[$Route] -Force | Out-Null
    switch ($Route) {
        'property-handler' { New-Item -Force $PropertyHandlerKey | Out-Null; Set-Item $PropertyHandlerKey -Value $classId }
        'context-menu' { New-Item -Force $ContextMenuKey | Out-Null; Set-Item $ContextMenuKey -Value $classId }
        'overlay' { New-Item -Force $OverlayKey | Out-Null; Set-Item $OverlayKey -Value $classId }
    }
    "Registered route '$Route' -> $target"
    "DLL SHA-256 $hash ($Configuration)"
    "Way out: $(Join-Path $InstallRoot 'way-out.cmd')"
}

function Unregister-All {
    Assert-Elevated
    foreach ($route in $Clsid.Keys) {
        # Not named $clsid: variable names are case-insensitive, and a local of that
        # name would shadow the $Clsid table for the rest of the loop.
        $classId = $Clsid[$route]
        Remove-Item "$ClassesRoot\CLSID\$classId" -Recurse -Force -ErrorAction SilentlyContinue
        Remove-ItemProperty $ApprovedKey -Name $classId -ErrorAction SilentlyContinue
    }
    if ((Get-DefaultValue $PropertyHandlerKey) -eq $Clsid['property-handler']) { Remove-Item $PropertyHandlerKey -Force }
    Remove-Item $ContextMenuKey -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $OverlayKey -Recurse -Force -ErrorAction SilentlyContinue
    'All spike registrations removed. Restart Explorer (vm.ps1 restart-explorer, non-elevated) so it drops the DLL.'
}

function Remove-InstalledFiles {
    Assert-Elevated
    $holders = @(Get-ModuleHolders)
    if ($holders.Count -gt 0) { $holders | Format-Table | Out-String; throw 'The DLL is still loaded in the processes above. Restart them first.' }
    Remove-Item $InstallRoot -Recurse -Force -ErrorAction SilentlyContinue
    "Removed $InstallRoot"
}

function Enable-CrashDumps {
    Assert-Elevated
    $folder = 'C:\CrashDumps\explorer'
    New-Item -ItemType Directory -Force $folder | Out-Null
    New-Item -Force $LocalDumpsKey | Out-Null
    New-ItemProperty $LocalDumpsKey -Name DumpFolder -PropertyType ExpandString -Value $folder -Force | Out-Null
    New-ItemProperty $LocalDumpsKey -Name DumpType -PropertyType DWord -Value 2 -Force | Out-Null   # 2 = full dump
    New-ItemProperty $LocalDumpsKey -Name DumpCount -PropertyType DWord -Value 5 -Force | Out-Null
    "Full crash dumps for explorer.exe go to $folder (at most 5)."
}

Assert-VirtualMachine
switch ($Command) {
    'status' { Show-Status }
    'fixture' { New-Fixture }
    'opt-in' { Write-OptIn }
    'opt-out' { Remove-Item $OptInFile -ErrorAction SilentlyContinue; 'Opt-in removed. Restart Explorer to make the adapter inert.' }
    'rearm' { Remove-Item $ArmedFile -ErrorAction SilentlyContinue; 'Crash-loop marker removed.' }
    'restart-explorer' { Restart-UserExplorer }
    'log' { Show-Log }
    'register' { Register-Route }
    'unregister' { Unregister-All }
    'remove-files' { Remove-InstalledFiles }
    'crash-dumps' { Enable-CrashDumps }
}
