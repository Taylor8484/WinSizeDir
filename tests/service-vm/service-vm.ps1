# SPDX-License-Identifier: GPL-3.0-or-later
#
# Installs the FolderSize service for trying it out, and removes it again. VIRTUAL MACHINE
# ONLY: it checks that it runs inside a Hyper-V guest and stops otherwise. This is not the
# product's installer (ADR-010).
#
#   pwsh -NoProfile -File tests\service-vm\service-vm.ps1 <command> [-Letter R]
#
# Commands (all elevated):
#   install   Build the service and the command-line tool, register the service with the reduced
#             identity of ADR-003, start it and wait until the test drive is indexed.
#   check     Compare the sizes it gives with the known totals of the fixture tree.
#   remove    Stop and unregister the service and delete everything "install" made.
#
# It needs a test drive from tests\indexing-harness\fixture.ps1 ("create", "populate" and
# "journal-create"), and only reads it. The service indexes no other kind of drive.
#
# The service does not start with Windows. After a restart, attach the drive again
# (fixture.ps1 attach) and run: sc.exe start FolderSize
#
# Ordinary users see no sizes until an administrator turns them on, and off again, with
#   & 'C:\Program Files\FolderSize-VM\foldersize.exe' show-sizes everyone
#   & 'C:\Program Files\FolderSize-VM\foldersize.exe' show-sizes administrators

[CmdletBinding()]
param(
    [Parameter(Position = 0, Mandatory = $true)]
    [ValidateSet('install', 'check', 'remove')]
    [string] $Command,

    [ValidatePattern('^[F-Z]$')]
    [string] $Letter = 'R'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Letter = $Letter.ToUpperInvariant()

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Fixture = Join-Path $RepoRoot 'tests\indexing-harness\fixture.ps1'
$Service = 'FolderSize'
$ProgramFolder = Join-Path $env:ProgramFiles 'FolderSize-VM'
$IndexFolder = Join-Path $env:ProgramData 'FolderSize-VM'
$Program = Join-Path $ProgramFolder 'FolderSize.Service.Host.exe'
$Tool = Join-Path $ProgramFolder 'foldersize.exe'
$Marker = Join-Path $ProgramFolder 'installed-by-service-vm.txt' # Says the folder is ours to delete.
$SettingsKey = 'HKLM:\SOFTWARE\FolderSize'
$LogKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\FolderSize'

function Assert-VirtualMachine {
    $model = (Get-CimInstance Win32_ComputerSystem).Model
    if ($model -ne 'Virtual Machine' -or -not (Test-Path 'HKLM:\SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters')) {
        throw "Not a Hyper-V guest (model '$model'). The service is installed only inside the test virtual machine."
    }
}

function Assert-Elevated {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw "'$Command' needs an elevated PowerShell 7." }
}

function Invoke-Checked([string] $file, [string[]] $arguments) {
    $output = & $file @arguments
    if ($LASTEXITCODE -ne 0) { $output | Out-Host; throw "$file $($arguments -join ' ') failed ($LASTEXITCODE)" }
}

# The registered service, or nothing. Stops if another program registered that name.
function Get-OwnService {
    $found = Get-CimInstance Win32_Service -Filter "Name='$Service'"
    if ($found -and -not $found.PathName.StartsWith("`"$Program`"", [StringComparison]::OrdinalIgnoreCase)) {
        throw "A service called $Service exists that this script did not install: $($found.PathName)"
    }
    return $found
}

function Assert-TestDrive {
    $volume = Get-Volume -DriveLetter $Letter -ErrorAction SilentlyContinue
    if (-not $volume -or $volume.FileSystem -ne 'NTFS' -or $volume.FileSystemLabel -ne 'FSFIXTURE') {
        throw "Drive ${Letter}: is not a test drive labelled FSFIXTURE. Make one with: pwsh -File $Fixture create -Letter $Letter (or 'attach' if it exists)"
    }
    & fsutil.exe usn queryjournal "${Letter}:" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Drive ${Letter}: has no change journal. Make one with: pwsh -File $Fixture journal-create -Letter $Letter" }
}

function New-IndexFolder([Security.Principal.SecurityIdentifier] $serviceSid) {
    # What src\FolderSize.Storage\ProtectedDirectory.cs asks for: owned by Administrators, and
    # open to SYSTEM, Administrators and this one service only. The service checks it again.
    $administrators = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetAccessRuleProtection($true, $false)
    $security.SetOwner($administrators)
    foreach ($sid in [Security.Principal.SecurityIdentifier]::new('S-1-5-18'), $administrators, $serviceSid) {
        $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    }
    [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($IndexFolder), $security)
}

function Install-Service {
    if (Get-OwnService) { throw "The service is already installed. Use 'remove' first." }
    foreach ($path in $ProgramFolder, $IndexFolder) {
        if (Test-Path -LiteralPath $path) { throw "$path already exists. Use 'remove' first." }
    }
    Assert-TestDrive

    $staging = Join-Path $RepoRoot 'out\service-vm'
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    'Building...'
    foreach ($project in 'FolderSize.Service.Host', 'FolderSize.Cli') {
        Invoke-Checked dotnet @('publish', (Join-Path $RepoRoot "src\$project"), '-c', 'Release', '--self-contained', '-o', $staging)
    }

    try {
        New-Item -ItemType Directory $ProgramFolder | Out-Null
        Set-Content -LiteralPath $Marker 'Test installation. Remove it with tests\service-vm\service-vm.ps1 remove.'
        Copy-Item -Path "$staging\*" -Destination $ProgramFolder -Recurse

        New-Service -Name $Service -DisplayName 'FolderSize (test installation)' -StartupType Manual `
            -BinaryPathName "`"$Program`" --index `"$IndexFolder`" --volume ${Letter}:\" | Out-Null
        Invoke-Checked sc.exe @('sidtype', $Service, 'restricted')
        Invoke-Checked sc.exe @('privs', $Service, 'SeImpersonatePrivilege')
        New-IndexFolder ([Security.Principal.NTAccount]::new("NT SERVICE\$Service").Translate([Security.Principal.SecurityIdentifier]))
        New-Item -Path $LogKey -Force | Out-Null
        Set-ItemProperty -Path $LogKey -Name EventMessageFile -Value (Join-Path $ProgramFolder 'System.Diagnostics.EventLog.Messages.dll')

        Start-Service $Service
        $limit = (Get-Date).AddMinutes(2)
        do {
            Start-Sleep -Milliseconds 500
            $status = & $Tool status
            $ready = $LASTEXITCODE -eq 0 -and ($status -match 'up to date')
        } until ($ready -or (Get-Date) -gt $limit)
        if (-not $ready) { throw "Drive ${Letter}: was not indexed within 2 minutes. Last status: $($status -join '; ')" }
    } catch {
        'Installation failed. What the service logged:' | Out-Host
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $Service } -MaxEvents 10 -ErrorAction SilentlyContinue |
            Format-List TimeCreated, Message | Out-Host
        Uninstall-Service | Out-Host
        throw
    }

    $status
    "Installed. Try: & '$Tool' size ${Letter}:\fx"
}

function Test-Sizes {
    if (-not (Get-OwnService)) { throw "The service is not installed. Use 'install' first." }
    $file = Join-Path $RepoRoot 'out\fixture\expected.json'
    & $Fixture expected -Out $file | Out-Null
    $directories = (Get-Content -LiteralPath $file -Raw | ConvertFrom-Json -AsHashtable).directories
    $wrong = 0
    foreach ($name in $directories.Keys) {
        $folder = "${Letter}:\fx" + ($name ? "\$name" : '')
        # Nobody but SYSTEM may list this one, so the service must not give this user its size.
        $expected = $name -eq 'denied' ? 'no size' : "$($directories[$name].total)"
        $line = [string](& $Tool size $folder)
        $actual = $line -match '([\d,]+) bytes?\)?$' ? $Matches[1].Replace(',', '') : 'no size'
        if ($actual -ne $expected) { $wrong++; "WRONG: expected $expected, got: $line" }
    }
    if ($wrong) { throw "$wrong of $($directories.Count) folders are wrong." }
    "All $($directories.Count) folders of the fixture tree are right."
}

function Uninstall-Service {
    $found = Get-OwnService
    if ($found) {
        if ($found.State -ne 'Stopped') { Stop-Service $Service }
        Invoke-Checked sc.exe @('delete', $Service)
    }

    if (Test-Path -LiteralPath $ProgramFolder) {
        if (-not (Test-Path -LiteralPath $Marker)) { throw "$ProgramFolder was not made by this script; it is left alone." }
        Remove-Item -LiteralPath $ProgramFolder -Recurse -Force
    }

    if (Test-Path -LiteralPath $IndexFolder) {
        $known = '^vol-[0-9a-f]{32}\.(current(\.tmp)?|g\d+\.db(-wal|-shm|-journal)?)$'
        $other = @(Get-ChildItem -LiteralPath $IndexFolder -Force | Where-Object { $_.PSIsContainer -or $_.Name -notmatch $known })
        if ($other) { throw "$IndexFolder holds something the service did not make ($($other[0].Name)); it is left alone." }
        Remove-Item -LiteralPath $IndexFolder -Recurse -Force
    }

    if (Test-Path $SettingsKey) {
        Remove-ItemProperty -Path $SettingsKey -Name ShowTotalsToEveryone -ErrorAction SilentlyContinue
        $key = Get-Item $SettingsKey
        if ($key.ValueCount -eq 0 -and $key.SubKeyCount -eq 0) { Remove-Item $SettingsKey }
    }
    if (Test-Path $LogKey) { Remove-Item $LogKey }
    'Removed the service, its program, its index and its settings. The test drive is unchanged.'
}

Assert-VirtualMachine
Assert-Elevated
switch ($Command) {
    'install' { Install-Service }
    'check' { Test-Sizes }
    'remove' { Uninstall-Service }
}
