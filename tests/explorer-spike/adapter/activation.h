// SPDX-License-Identifier: GPL-3.0-or-later
//
// Once-per-process activation of the spike adapter.
//
// DllMain only records the module handle. The first DllGetClassObject call in the
// genuine Explorer process starts one activation thread, which runs every guard in
// order and stays inert if any fails:
//
//   1. process image is exactly %WINDIR%\explorer.exe (checked before the thread starts;
//      in any other process DllGetClassObject refuses and nothing else happens)
//   2. Hyper-V guest (spike-only safety catch against a load on a physical host)
//   3. opt-in file %LOCALAPPDATA%\FolderSizeSpike\opt-in.txt exists and parses
//   4. crash-loop breaker: see CheckCrashBreaker in activation.cpp
//   5. windows.storage.dll matches the compiled-in allow-list on every identity field,
//      and every RVA the selected candidate needs lies in an executable section
//
// Only then is the module pinned, the mock backend and resolver started, and the
// selected candidate's hooks installed in one Detours transaction.
#pragma once

#include "activation_guards.h"
#include "resolver.h"

#include <windows.h>

#include <string_view>

namespace foldersize::spike
{

void SetSelfModule(HMODULE module) noexcept;

// Guard 1, evaluated once per process and cached.
bool IsGenuineExplorerProcess() noexcept;

// Starts activation once. Safe to call from any COM entry point; never waits.
void EnsureActivationStarted() noexcept;

// True once activation has completed successfully (acquire semantics).
bool IsActive() noexcept;

// True once the module is pinned (it then never unloads).
bool IsPinned() noexcept;

// Valid only when IsActive() is true.
const SpikeConfig& ActiveConfig() noexcept;
Resolver* ActiveResolver() noexcept;

// Case-insensitive test for the spike fixture root, C:\FolderSizeSpike\. Values are
// requested and served only for paths under it.
bool IsUnderFixture(std::wstring_view path) noexcept;

} // namespace foldersize::spike
