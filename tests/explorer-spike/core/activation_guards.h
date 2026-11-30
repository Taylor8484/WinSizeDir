// SPDX-License-Identifier: GPL-3.0-or-later
//
// Activation guards for the Explorer spike adapter. The adapter does nothing beyond
// returning from DllMain unless ALL of these pass, in this order:
//
//   1. The host process image is exactly %WINDIR%\explorer.exe (full path compare).
//   2. The machine is a Hyper-V guest.  SPIKE-ONLY SAFETY CATCH, NOT A PRODUCT
//      DESIGN: it exists to stop an accidental load on a developer's physical host.
//   3. An explicit opt-in file written by the VM runbook exists and parses.
//   4. The loaded windows.storage.dll matches the compiled-in allow-list
//      (see module_identity.h). The list is compiled into the adapter (adapter/allow_list.cpp)
//      and holds only the virtual machine's identity; an empty list means inert.
//
// The functions here are pure or read-only so that they can be unit-tested on a
// host without loading anything into Explorer.
#pragma once

#include <cstdint>
#include <optional>
#include <string>
#include <string_view>

namespace foldersize::spike
{

// Guard 1. `processImage` is GetModuleFileNameW(nullptr); `windowsDirectory` is
// GetSystemWindowsDirectoryW. Case-insensitive ordinal comparison of the full path.
// Any prefix such as \\?\ , a trailing separator, or a different directory fails.
bool IsGenuineExplorerPath(std::wstring_view processImage, std::wstring_view windowsDirectory) noexcept;

// Guard 2. Reads (never writes) HKLM\SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters.
// Spike-only safety catch; see the comment above.
bool IsHyperVGuest() noexcept;

// The hook candidate selected by the opt-in file. One candidate per Explorer session
// ("change one thing per run").
enum class HookCandidate : std::uint8_t
{
    None,          // Load and log only; install no hooks.
    PropertyStore, // Detour CFSFolderPropertyStore::GetValue (property-store candidate).
    GetSize,       // Detour CFSFolder::_GetSize plus the copy-engine guard hooks.
};

enum class BackendModeSetting : std::uint8_t
{
    Immediate,
    Delayed,
    Hung,
    Disconnected,
};

struct SpikeConfig
{
    HookCandidate candidate = HookCandidate::None;
    // Also detour CDefCollection::Item_GetValue/_GetItemProperty so the view extracts
    // the size instead of using its cached find data. Off by default; a separate run.
    bool extractHooks = false;
    BackendModeSetting backend = BackendModeSetting::Immediate;
    std::uint32_t delayMs = 500;
    bool refresh = true;
    // Off (default): hooks call the original, record what they saw and change nothing.
    // On: hooks may replace a blank folder size with a mock value. Serving also needs
    // the expected vftable for this module identity in the allow-list (see
    // module_identity.h), so the first run for any identity is always observe-only.
    bool serve = false;
};

// Guard 3 parser. Format: UTF-8 or ASCII text, one `key=value` per line, '#' starts
// a comment. The first non-comment line must be exactly `opt-in=folder-size-spike`.
// Unknown keys, malformed lines, or input over 4096 bytes reject the whole file.
std::optional<SpikeConfig> ParseSpikeConfig(std::string_view text) noexcept;

inline constexpr std::size_t kMaxSpikeConfigBytes = 4096;

// Path of the opt-in file: %LOCALAPPDATA%\FolderSizeSpike\opt-in.txt
std::optional<std::wstring> SpikeOptInPath();

// Reads and parses the opt-in file. Returns nullopt if it is absent or invalid.
std::optional<SpikeConfig> ReadSpikeConfig() noexcept;

} // namespace foldersize::spike
