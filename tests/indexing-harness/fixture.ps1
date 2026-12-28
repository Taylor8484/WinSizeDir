# SPDX-License-Identifier: GPL-3.0-or-later
#
# Synthetic NTFS test volumes for the Phase 0B indexing harness. VIRTUAL MACHINE ONLY:
# every command checks that it runs inside a Hyper-V guest and stops otherwise.
#
#   pwsh -NoProfile -File tests\indexing-harness\fixture.ps1 <command> [options]
#
# Commands (all elevated except "expected"):
#   create     Create a dynamic VHDX, attach it, make one NTFS partition and assign -Letter.
#   populate   Build the deterministic correctness tree under <Letter>:\fx (refuses if it exists).
#   expected   Write the known per-directory totals of that tree as JSON (reads no disk).
#   attach     Attach the VHDX again (cold-cache runs) and make sure it has -Letter.
#   detach     Detach the VHDX.
#   remove     Detach and delete the VHDX file.
#   journal-create / journal-delete / journal-query
#              Create, delete or show the USN journal of the fixture volume (Phase 2 tests;
#              maintainer decision of 2026-11-29: test volumes only). Product code never does this.
#
# The expected totals are computed from the $Entries table below, not by reading the
# volume, so they are an independent oracle for the providers (SPEC §5.1, §12).
# The script never touches a volume other than the one on the VHDX it created.

[CmdletBinding()]
param(
    [Parameter(Position = 0, Mandatory = $true)]
    [ValidateSet('create', 'populate', 'expected', 'attach', 'detach', 'remove', 'journal-create', 'journal-delete', 'journal-query')]
    [string] $Command,

    [string] $Path = 'C:\FolderSizeFixtures\fixture.vhdx',

    [ValidatePattern('^[F-Z]$')]
    [string] $Letter = 'R',

    [ValidateRange(256, 262144)]
    [int] $SizeMB = 1024,

    [string] $Label = 'FSFIXTURE',

    [string] $Out,

    # journal-create: maximum size and allocation delta in bytes (fsutil usn createjournal m= a=).
    [long] $JournalMax = 32MB,

    [long] $JournalDelta = 4MB
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Out) { $Out = Join-Path $RepoRoot 'out\fixture\expected.json' }

# The long-path directory chain: 8 levels of 49-character names, so the file below sits
# more than 400 characters deep.
$LongDirs = @(1..8 | ForEach-Object { 'level-{0:D2}-{1}' -f $_, ('x' * 40) })
$LongDir = 'longpath\' + ($LongDirs -join '\')

# One row per directory entry the fixture creates. Kind decides how populate creates it
# and how much it contributes to the logical total of its directory (SPEC §6):
#   dir           an ordinary directory, contributes 0
#   file          a file of Size bytes, contributes Size
#   sparse        a sparse file of logical Size with only its first 4 KiB written, contributes Size
#   compressed    a file in an NTFS-compressed directory, contributes Size
#   streams       a file of Size bytes plus a named stream of StreamSize bytes, contributes Size only
#   hardlink      another name for Target, contributes the target's Size
#   junction      a directory junction to Target, contributes 0 and is not walked
#   dirsymlink    a directory symbolic link to Target, contributes 0 and is not walked
#   filesymlink   a file symbolic link to Target, contributes 0
$Entries = @(
    @{ Path = 'rootfile.bin'; Kind = 'file'; Size = 50 }
    @{ Path = 'plain'; Kind = 'dir' }
    @{ Path = 'plain\a.bin'; Kind = 'file'; Size = 1000 }
    @{ Path = 'plain\b.bin'; Kind = 'file'; Size = 2000 }
    @{ Path = 'plain\sub'; Kind = 'dir' }
    @{ Path = 'plain\sub\c.bin'; Kind = 'file'; Size = 3000 }
    @{ Path = 'empty'; Kind = 'dir' }
    @{ Path = 'zero'; Kind = 'dir' }
    @{ Path = 'zero\z.bin'; Kind = 'file'; Size = 0 }
    @{ Path = 'resident'; Kind = 'dir' }
    @{ Path = 'resident\tiny.txt'; Kind = 'file'; Size = 100 }
    @{ Path = 'sparse'; Kind = 'dir' }
    @{ Path = 'sparse\sparse.bin'; Kind = 'sparse'; Size = 10485760 }
    @{ Path = 'compressed'; Kind = 'dir'; Compress = $true }
    @{ Path = 'compressed\comp.bin'; Kind = 'compressed'; Size = 1048576 }
    @{ Path = 'streams'; Kind = 'dir' }
    @{ Path = 'streams\ads.bin'; Kind = 'streams'; Size = 5000; StreamSize = 7000 }
    @{ Path = 'links'; Kind = 'dir' }
    @{ Path = 'links\same'; Kind = 'dir' }
    @{ Path = 'links\same\orig.bin'; Kind = 'file'; Size = 4096 }
    @{ Path = 'links\same\link1.bin'; Kind = 'hardlink'; Target = 'links\same\orig.bin' }
    @{ Path = 'links\other'; Kind = 'dir' }
    @{ Path = 'links\other\link2.bin'; Kind = 'hardlink'; Target = 'links\same\orig.bin' }
    @{ Path = 'denied'; Kind = 'dir'; Deny = $true }
    @{ Path = 'denied\secret.bin'; Kind = 'file'; Size = 6000 }
    @{ Path = 'denied\link3.bin'; Kind = 'hardlink'; Target = 'links\same\orig.bin' }
    @{ Path = 'reparse'; Kind = 'dir' }
    @{ Path = 'reparse\j'; Kind = 'junction'; Target = 'plain' }
    @{ Path = 'reparse\ds'; Kind = 'dirsymlink'; Target = 'plain' }
    @{ Path = 'reparse\s.bin'; Kind = 'filesymlink'; Target = 'plain\a.bin' }
    @{ Path = 'shortnames'; Kind = 'dir' }
    @{ Path = 'shortnames\Long File Name Number One.bin'; Kind = 'file'; Size = 1500 }
    @{ Path = 'longpath'; Kind = 'dir' }
) + @(
    for ($i = 1; $i -le $LongDirs.Count; $i++) { @{ Path = 'longpath\' + ($LongDirs[0..($i - 1)] -join '\'); Kind = 'dir' } }
) + @(
    @{ Path = "$LongDir\long.bin"; Kind = 'file'; Size = 777 }
)

function Assert-VirtualMachine {
    $model = (Get-CimInstance Win32_ComputerSystem).Model
    if ($model -ne 'Virtual Machine' -or -not (Test-Path 'HKLM:\SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters')) {
        throw "Not a Hyper-V guest (model '$model'). Fixture volumes are created only inside the test virtual machine."
    }
}

function Assert-Elevated {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw "'$Command' needs an elevated PowerShell 7." }
}

function Get-FixtureDisk {
    $image = Get-DiskImage -ImagePath $Path -ErrorAction SilentlyContinue
    if (-not $image -or -not $image.Attached) { return $null }
    return $image | Get-Disk
}

function Assert-FixtureVolume {
    # Only ever write to the volume on our own VHDX.
    $disk = Get-FixtureDisk
    if (-not $disk) { throw "$Path is not attached." }
    $part = $disk | Get-Partition | Where-Object DriveLetter -eq $Letter
    if (-not $part) { throw "Drive ${Letter}: is not on $Path." }
    $volume = $part | Get-Volume
    if ($volume.FileSystem -ne 'NTFS' -or $volume.FileSystemLabel -ne $Label) { throw "Drive ${Letter}: is not the NTFS fixture volume labelled $Label." }
}

function Invoke-Diskpart([string[]] $lines) {
    $script = New-TemporaryFile
    try {
        Set-Content -Path $script -Value $lines -Encoding ascii
        $output = & diskpart.exe /s $script.FullName
        if ($LASTEXITCODE -ne 0) { $output | Write-Host; throw "diskpart failed ($LASTEXITCODE)" }
    } finally { Remove-Item $script -ErrorAction SilentlyContinue }
}

function New-FixtureVolume {
    Assert-Elevated
    if (Test-Path $Path) { throw "$Path already exists. Use 'remove' first." }
    if (Test-Path "${Letter}:\") { throw "Drive ${Letter}: is already in use." }
    New-Item -ItemType Directory -Force (Split-Path $Path) | Out-Null
    Invoke-Diskpart @(
        "create vdisk file=`"$Path`" maximum=$SizeMB type=expandable"
        "select vdisk file=`"$Path`""
        'attach vdisk'
        'create partition primary'
        "format fs=ntfs quick label=`"$Label`""
        "assign letter=$Letter"
    )
    Assert-FixtureVolume
    "Created $Path ($SizeMB MB, dynamic) as ${Letter}: NTFS '$Label'."
}

function Mount-FixtureVolume {
    Assert-Elevated
    if (-not (Get-FixtureDisk)) { Mount-DiskImage -ImagePath $Path | Out-Null }
    $part = Get-FixtureDisk | Get-Partition | Where-Object Type -ne 'Reserved' | Select-Object -First 1
    if ($part.DriveLetter -ne $Letter) {
        if (Test-Path "${Letter}:\") { throw "Drive ${Letter}: is in use by another volume." }
        $part | Set-Partition -NewDriveLetter $Letter
    }
    Assert-FixtureVolume
    "Attached $Path as ${Letter}:."
}

function Dismount-FixtureVolume {
    Assert-Elevated
    if (Get-FixtureDisk) { Dismount-DiskImage -ImagePath $Path | Out-Null }
    "Detached $Path."
}

function New-SizedFile([string] $file, [long] $size, [byte] $fill) {
    $stream = [IO.File]::Open($file, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $chunk = [byte[]]::new([Math]::Min([long]65536, [Math]::Max([long]1, $size)))
        [Array]::Fill($chunk, $fill)
        $left = $size
        while ($left -gt 0) {
            $n = [int][Math]::Min([long]$chunk.Length, $left)
            $stream.Write($chunk, 0, $n)
            $left -= $n
        }
    } finally { $stream.Dispose() }
}

function Build-Tree {
    Assert-Elevated
    Assert-FixtureVolume
    $root = "${Letter}:\fx"
    if (Test-Path $root) { throw "$root already exists; the tree is built once per volume. Use 'remove' and 'create' to start again." }

    # Short names on for this volume only, before anything is created (SPEC §6: DOS aliases).
    & fsutil.exe 8dot3name set "${Letter}:" 0 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'fsutil 8dot3name set failed' }

    New-Item -ItemType Directory $root | Out-Null
    $fill = [byte]1
    foreach ($e in $Entries) {
        # \\?\ keeps the long-path rows working whatever the LongPathsEnabled setting is.
        $full = "\\?\$root\$($e.Path)"
        switch ($e.Kind) {
            'dir' {
                [IO.Directory]::CreateDirectory($full) | Out-Null
                if ($e.ContainsKey('Compress')) {
                    & compact.exe /c "$root\$($e.Path)" | Out-Null
                    if ($LASTEXITCODE -ne 0) { throw "compact failed on $($e.Path)" }
                }
            }
            'file' { New-SizedFile $full $e.Size $fill }
            'compressed' { New-SizedFile $full $e.Size ([byte][char]'A') }
            'sparse' {
                [IO.File]::Open($full, [IO.FileMode]::CreateNew).Dispose()
                & fsutil.exe sparse setflag "$root\$($e.Path)" | Out-Null
                if ($LASTEXITCODE -ne 0) { throw 'fsutil sparse setflag failed' }
                $s = [IO.File]::Open($full, [IO.FileMode]::Open, [IO.FileAccess]::Write)
                try {
                    $s.SetLength($e.Size)
                    $block = [byte[]]::new(4096); [Array]::Fill($block, [byte]7)
                    $s.Write($block, 0, $block.Length)
                } finally { $s.Dispose() }
            }
            'streams' {
                New-SizedFile $full $e.Size $fill
                $extra = [byte[]]::new($e.StreamSize); [Array]::Fill($extra, [byte]9)
                Set-Content -LiteralPath "$root\$($e.Path)" -Stream 'extra' -Value $extra -AsByteStream
            }
            'hardlink' { New-Item -ItemType HardLink -Path "$root\$($e.Path)" -Target "$root\$($e.Target)" | Out-Null }
            'junction' { New-Item -ItemType Junction -Path "$root\$($e.Path)" -Target "$root\$($e.Target)" | Out-Null }
            'dirsymlink' { New-Item -ItemType SymbolicLink -Path "$root\$($e.Path)" -Target "$root\$($e.Target)" | Out-Null }
            'filesymlink' { New-Item -ItemType SymbolicLink -Path "$root\$($e.Path)" -Target "$root\$($e.Target)" | Out-Null }
            default { throw "Unknown kind $($e.Kind)" }
        }
        $fill = [byte](($fill % 250) + 1)
    }

    # Access-denied directory: only SYSTEM may list it. The files inside first get their
    # own explicit copy of the inherited ACL, so the change does not propagate to them; in
    # particular the hard link inside is the same file as links\same\orig.bin, whose ACL
    # must stay as it was.
    foreach ($e in $Entries | Where-Object { $_.ContainsKey('Deny') }) {
        $dir = "$root\$($e.Path)"
        Get-ChildItem -LiteralPath $dir -Force | ForEach-Object {
            & icacls.exe $_.FullName /inheritance:d | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "icacls failed on $($_.FullName)" }
        }
        & icacls.exe $dir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "icacls failed on $dir" }
        # Whoever creates a directory can get an entry of its own there, which is not inherited.
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        & icacls.exe $dir /remove:g '*S-1-5-32-544' "*$me" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "icacls failed on $dir" }
    }

    Test-Tree $root
    "Fixture tree ready under $root."
}

function Test-Tree([string] $root) {
    # Spot checks that the tree is what the table says, before it is used as an oracle.
    $problems = @()
    $sparse = Get-Item -LiteralPath "$root\sparse\sparse.bin"
    if (-not ($sparse.Attributes -band [IO.FileAttributes]::SparseFile)) { $problems += 'sparse.bin is not sparse' }
    $comp = Get-Item -LiteralPath "$root\compressed\comp.bin"
    if (-not ($comp.Attributes -band [IO.FileAttributes]::Compressed)) { $problems += 'comp.bin is not compressed' }
    $stream = Get-Item -LiteralPath "$root\streams\ads.bin" -Stream 'extra'
    if ($stream.Length -ne 7000) { $problems += "ads.bin:extra is $($stream.Length) bytes" }
    foreach ($p in 'reparse\j', 'reparse\ds', 'reparse\s.bin') {
        if (-not ((Get-Item -LiteralPath "$root\$p" -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { $problems += "$p is not a reparse point" }
    }
    $short = (& cmd.exe /c "dir /x `"$root\shortnames`"") -join "`n"
    if ($short -notmatch '~1\.BIN') { $problems += 'no 8.3 short name was generated in shortnames' }
    try {
        Get-ChildItem -LiteralPath "$root\denied" -ErrorAction Stop | Out-Null
        $problems += 'denied can be listed without backup privilege'
    } catch [UnauthorizedAccessException] { }
    if ((Get-Item -LiteralPath "$root\links\same\orig.bin").Length -ne 4096) { $problems += 'orig.bin has the wrong size' }
    if (-not (Test-Path -LiteralPath "\\?\$root\$LongDir\long.bin")) { $problems += 'long.bin is missing' }
    if ($problems) { $problems | ForEach-Object { Write-Host "  $_" }; throw 'Fixture check failed.' }
}

function Get-Contribution($e) {
    switch ($e.Kind) {
        { $_ -in 'file', 'sparse', 'compressed', 'streams' } { return [long]$e.Size }
        'hardlink' { return [long]($Entries | Where-Object { $_.Path -eq $e.Target }).Size }
        default { return [long]0 }
    }
}

function Write-Expected {
    # Per directory: total logical bytes of everything below it and the number of
    # non-directory entries directly in it. Root is "".
    $dirs = [ordered]@{ '' = [ordered]@{ total = [long]0; fileEntries = [long]0 } }
    foreach ($e in $Entries | Where-Object Kind -eq 'dir') { $dirs[$e.Path] = [ordered]@{ total = [long]0; fileEntries = [long]0 } }
    foreach ($e in $Entries | Where-Object Kind -ne 'dir') {
        $parent = Split-Path $e.Path -Parent
        $dirs[$parent].fileEntries++
        $bytes = Get-Contribution $e
        $p = $parent
        while ($true) {
            $dirs[$p].total += $bytes
            if ($p -eq '') { break }
            $p = Split-Path $p -Parent
        }
    }
    $doc = [ordered]@{
        description = 'Known per-directory logical totals of the Phase 0B fixture tree, computed from the fixture table (SPEC §6 rules).'
        root = 'fx'
        directories = $dirs
    }
    New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
    $doc | ConvertTo-Json -Depth 5 | Set-Content -Path $Out -Encoding utf8NoBOM
    "Wrote $Out ($($dirs.Count) directories; root total $($dirs[''].total) bytes)."
}

if ($Command -ne 'expected') { Assert-VirtualMachine }
switch ($Command) {
    'create' { New-FixtureVolume }
    'populate' { Build-Tree }
    'expected' { Write-Expected }
    'attach' { Mount-FixtureVolume }
    'detach' { Dismount-FixtureVolume }
    'journal-create' {
        Assert-Elevated; Assert-FixtureVolume
        & fsutil.exe usn createjournal "${Letter}:" "m=$JournalMax" "a=$JournalDelta"
        if ($LASTEXITCODE -ne 0) { throw 'fsutil usn createjournal failed' }
        & fsutil.exe usn queryjournal "${Letter}:"
    }
    'journal-delete' {
        Assert-Elevated; Assert-FixtureVolume
        & fsutil.exe usn deletejournal /d "${Letter}:"
        if ($LASTEXITCODE -ne 0) { throw 'fsutil usn deletejournal failed' }
        "Deleted the journal of ${Letter}:."
    }
    'journal-query' {
        Assert-Elevated; Assert-FixtureVolume
        & fsutil.exe usn queryjournal "${Letter}:"
    }
    'remove' {
        Assert-Elevated
        if (Get-FixtureDisk) { Dismount-DiskImage -ImagePath $Path | Out-Null }
        if (Test-Path $Path) { Remove-Item -LiteralPath $Path -Force }
        "Removed $Path."
    }
}
