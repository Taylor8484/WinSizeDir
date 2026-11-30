# SPDX-License-Identifier: GPL-3.0-or-later
#
# Build, test, format and lint the Explorer spike.
#
#   pwsh -NoProfile -File tests/explorer-spike/spike.ps1 <command> [-Configuration Debug|Release]
#
# Commands:
#   fetch-deps    Clone Microsoft Detours at the pinned release commit (network, once).
#   build         Build explorer-spike.slnx: core, core-tests, detours-lib and the adapter DLL (x64).
#                 Building the adapter does not register or load it; that is vm.ps1, in the VM only.
#   test          Run core-tests.exe (non-elevated; loads nothing into Explorer). One test
#                 loads the built adapter DLL into the test process and expects the load
#                 to be refused, because the test process is not Explorer.
#   import-check  Fail if the adapter DLL imports a cross-process or global-hook function,
#                 or imports from a DLL not on the allowed list.
#   format        Rewrite sources with clang-format.
#   format-check  Fail if any source differs from clang-format output.
#   lint          Run clang-tidy over every spike source file.
#   all           fetch-deps, format-check, build Debug and Release, import-check, test, lint.
#
# This script never registers anything, never touches Explorer and never elevates.

[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('fetch-deps', 'build', 'test', 'format', 'format-check', 'lint', 'import-check', 'all')]
    [string] $Command = 'all',

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$SpikeRoot = $PSScriptRoot
$RepoRoot = (Resolve-Path (Join-Path $SpikeRoot '..\..')).Path

# Microsoft Detours v4.0.1 release tag. Licence verified at this commit: MIT
# (LICENSE.md). See THIRD-PARTY-NOTICES.md.
$DetoursUrl = 'https://github.com/microsoft/Detours'
$DetoursCommit = 'e4bfd6b03e50de46b47abfbd1e46b384f0c5f833'
$DetoursDir = Join-Path $SpikeRoot 'third_party\detours'

function Get-VsInstallPath {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found at $vswhere" }
    $path = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $path) { throw 'No Visual Studio installation with the x64 C++ tools was found.' }
    return $path
}

function Get-Tool([string] $relative) {
    $tool = Join-Path (Get-VsInstallPath) $relative
    if (-not (Test-Path $tool)) { throw "Tool not found: $tool" }
    return $tool
}

function Get-SourceFiles {
    Get-ChildItem -Path (Join-Path $SpikeRoot 'core'), (Join-Path $SpikeRoot 'core-tests'), (Join-Path $SpikeRoot 'adapter') `
        -Recurse -Include *.cpp, *.h -File | Sort-Object FullName
}

function Invoke-FetchDeps {
    if (Test-Path (Join-Path $DetoursDir '.git')) {
        $head = (git -C $DetoursDir rev-parse HEAD).Trim()
        if ($head -ne $DetoursCommit) { throw "Detours checkout is at $head, expected $DetoursCommit. Delete $DetoursDir and re-run." }
        Write-Host "Detours already at $DetoursCommit"
        return
    }
    git clone --quiet --no-checkout $DetoursUrl $DetoursDir
    if ($LASTEXITCODE -ne 0) { throw 'git clone failed' }
    git -C $DetoursDir -c advice.detachedHead=false checkout --quiet $DetoursCommit
    if ($LASTEXITCODE -ne 0) { throw 'git checkout failed' }
    $head = (git -C $DetoursDir rev-parse HEAD).Trim()
    if ($head -ne $DetoursCommit) { throw "Detours checkout is at $head, expected $DetoursCommit" }
    Write-Host "Fetched Detours $DetoursCommit"
}

function Invoke-Build([string] $config) {
    if (-not (Test-Path (Join-Path $DetoursDir 'src\detours.h'))) { throw 'Detours sources missing: run "spike.ps1 fetch-deps" first.' }
    $msbuild = Get-Tool 'MSBuild\Current\Bin\amd64\MSBuild.exe'
    & $msbuild (Join-Path $SpikeRoot 'explorer-spike.slnx') /nologo /v:minimal /m /restore:false `
        "/p:Configuration=$config" '/p:Platform=x64'
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($config)" }
}

function Invoke-Test([string] $config) {
    $exe = Join-Path $RepoRoot "out\x64\$config\core-tests\core-tests.exe"
    if (-not (Test-Path $exe)) { throw "Test executable not found: $exe (build first)" }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw "core-tests failed ($config)" }
}

# Import check for the adapter DLL. The adapter works only inside its own process, so
# its import table must not contain anything that reaches into another process or
# installs a system-wide hook, and it may import only from the listed system DLLs.
#
# VirtualProtectEx and VirtualQueryEx are imported by Detours (detours.cpp,
# DetourVirtualProtectSameExecuteEx), which is called with GetCurrentProcess() only.
# Detours' creatwth.cpp and uimports.cpp, which write to other processes, are not
# compiled (third_party/detours-lib.vcxproj). The import table cannot show which
# process handle a call receives; Test-CrossProcessSource checks the adapter's own
# OpenProcess and OpenThread calls.
$AllowedImportDlls = @('SHELL32.dll', 'ole32.dll', 'KERNEL32.dll', 'bcrypt.dll', 'ADVAPI32.dll')
$ForbiddenImports = @(
    'WriteProcessMemory', 'ReadProcessMemory', 'VirtualAllocEx', 'VirtualAllocEx2', 'VirtualFreeEx',
    'CreateRemoteThread', 'CreateRemoteThreadEx', 'QueueUserAPC', 'QueueUserAPC2',
    'SetWindowsHookExA', 'SetWindowsHookExW', 'SetWinEventHook',
    'DebugActiveProcess', 'CreateProcessA', 'CreateProcessW', 'CreateProcessAsUserW',
    'NtWriteVirtualMemory', 'NtCreateThreadEx', 'NtQueueApcThread', 'RtlCreateUserThread',
    'MapViewOfFile2', 'DuplicateHandle'
)

function Test-CrossProcessSource {
    # Every OpenProcess in the adapter may ask only for query rights; every OpenThread
    # must be on a thread of this process (filtered by th32OwnerProcessID in hooks.cpp).
    $sources = Get-ChildItem (Join-Path $SpikeRoot 'adapter'), (Join-Path $SpikeRoot 'core') -Recurse -Include *.cpp, *.h -File
    $problems = @()
    foreach ($file in $sources) {
        $text = Get-Content $file.FullName -Raw
        foreach ($match in [regex]::Matches($text, 'OpenProcess\s*\(([^;]*)\)\s*;')) {
            if ($match.Groups[1].Value -notmatch '^\s*PROCESS_QUERY_LIMITED_INFORMATION\s*,') {
                $problems += "$($file.Name): OpenProcess with rights other than PROCESS_QUERY_LIMITED_INFORMATION"
            }
        }
        if ($text -match 'OpenThread\s*\(' -and $text -notmatch 'th32OwnerProcessID\s*==\s*process') {
            $problems += "$($file.Name): OpenThread without the same-process filter"
        }
    }
    return $problems
}

function Invoke-ImportCheck([string] $config) {
    $dll = Join-Path $RepoRoot "out\x64\$config\adapter\foldersize-spike.dll"
    if (-not (Test-Path $dll)) { throw "Adapter DLL not found: $dll (build first)" }
    $msvc = (Get-ChildItem (Join-Path (Get-VsInstallPath) 'VC\Tools\MSVC') | Sort-Object Name | Select-Object -Last 1).FullName
    $dumpbin = Join-Path $msvc 'bin\Hostx64\x64\dumpbin.exe'
    if (-not (Test-Path $dumpbin)) { throw "dumpbin.exe not found at $dumpbin" }
    $lines = & $dumpbin /nologo /imports $dll
    if ($LASTEXITCODE -ne 0) { throw "dumpbin failed on $dll" }
    $dlls = @(); $functions = @()
    foreach ($line in $lines) {
        if ($line -match '^\s{4}(\S+\.dll)\s*$') { $dlls += $Matches[1] }
        elseif ($line -match '^\s+[0-9A-F]+\s+([A-Za-z_][A-Za-z0-9_@]*)\s*$') { $functions += $Matches[1] }
    }
    if ($dlls.Count -eq 0) { throw "Import check: no import table parsed from $dll" }
    $problems = @()
    foreach ($d in $dlls) { if ($AllowedImportDlls -notcontains $d) { $problems += "imports from $d, which is not on the allowed list" } }
    foreach ($f in $functions) { if ($ForbiddenImports -contains $f) { $problems += "imports forbidden function $f" } }
    $problems += Test-CrossProcessSource
    if ($problems.Count -gt 0) {
        $problems | ForEach-Object { Write-Host "  $_" }
        throw "Import check failed ($config)"
    }
    Write-Host "import check ($config): $($dlls.Count) DLLs, $($functions.Count) functions, none forbidden"
}

function Invoke-Format([bool] $check) {
    $clangFormat = Get-Tool 'VC\Tools\Llvm\x64\bin\clang-format.exe'
    $files = @(Get-SourceFiles | ForEach-Object FullName)
    if ($check) {
        & $clangFormat --dry-run --Werror "--style=file:$RepoRoot\.clang-format" @files
        if ($LASTEXITCODE -ne 0) { throw 'clang-format check failed' }
        Write-Host "clang-format: $($files.Count) files clean"
    } else {
        & $clangFormat -i "--style=file:$RepoRoot\.clang-format" @files
        if ($LASTEXITCODE -ne 0) { throw 'clang-format failed' }
    }
}

function Invoke-Lint {
    $clangTidy = Get-Tool 'VC\Tools\Llvm\x64\bin\clang-tidy.exe'
    $vs = Get-VsInstallPath
    $msvcVersion = (Get-Content (Join-Path $vs 'VC\Auxiliary\Build\Microsoft.VCToolsVersion.v145.default.txt') -Raw).Trim()
    $msvcInclude = Join-Path $vs "VC\Tools\MSVC\$msvcVersion\include"
    $sdkRoot = 'C:\Program Files (x86)\Windows Kits\10\Include\10.0.26100.0'
    $includes = @($msvcInclude, "$sdkRoot\ucrt", "$sdkRoot\um", "$sdkRoot\shared", "$sdkRoot\winrt", "$sdkRoot\cppwinrt") |
        ForEach-Object { "-imsvc$_" }
    $common = @('--driver-mode=cl', '/std:c++20', '/EHsc', '/W4', '/DWIN32_LEAN_AND_MEAN', '/DNOMINMAX', '/DUNICODE', '/D_UNICODE',
        '/D_WIN32_WINNT=0x0A00', '/DWINVER=0x0A00', '/D_AMD64_', '--target=x86_64-pc-windows-msvc',
        "/I$SpikeRoot\core") + $includes + @("-imsvc$DetoursDir\src")
    $failed = 0
    $files = @(Get-SourceFiles | Where-Object Extension -eq '.cpp')
    foreach ($file in $files) {
        # No --config-file: clang-tidy finds the nearest .clang-tidy, so core-tests can
        # inherit and narrow the repository configuration.
        & $clangTidy --quiet $file.FullName -- @common 2>&1 |
            Where-Object { $_ -notmatch '^\d+ warnings? generated\.$' -and $_ -notmatch '^Suppressed \d+ warnings' -and $_ -notmatch '^Use -header-filter' }
        if ($LASTEXITCODE -ne 0) { $failed++ }
    }
    if ($failed -ne 0) { throw "clang-tidy reported problems in $failed of $($files.Count) files" }
    Write-Host "clang-tidy: $($files.Count) files clean"
}

switch ($Command) {
    'fetch-deps' { Invoke-FetchDeps }
    'build' { Invoke-Build $Configuration }
    'test' { Invoke-Test $Configuration }
    'format' { Invoke-Format $false }
    'format-check' { Invoke-Format $true }
    'lint' { Invoke-Lint }
    'import-check' { Invoke-ImportCheck $Configuration }
    'all' {
        Invoke-FetchDeps
        Invoke-Format $true
        Invoke-Build 'Debug'
        Invoke-Build 'Release'
        Invoke-ImportCheck 'Debug'
        Invoke-ImportCheck 'Release'
        Invoke-Test 'Debug'
        Invoke-Test 'Release'
        Invoke-Lint
    }
}
