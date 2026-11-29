// SPDX-License-Identifier: GPL-3.0-or-later
//
// Evidence collection inside Explorer.
//
// Hook threads never do I/O, never allocate and never wait here: they update atomic
// counters and claim one slot of a fixed observation array with a single atomic
// increment. A reporter thread, started by activation, writes everything to
// %LOCALAPPDATA%\FolderSizeSpike\adapter-<pid>.log. Slots are never reused, so the
// first kObservationSlots observations of a process are kept and later ones are
// only counted.
#pragma once

#include <windows.h>
#include <propsys.h>

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <string_view>

namespace foldersize::spike
{

enum class HookId : std::uint8_t
{
    GetSize,
    PropertyStoreGetValue,
    CopyPrepare,
    CopyDo,
    HandlerGetValue,
    Count,
};

enum class ObservationKind : std::uint8_t
{
    GetSizeBlank,      // _GetSize returned success with VT_EMPTY.
    PropertyStoreSize, // CFSFolderPropertyStore::GetValue was asked for System.Size.
    HandlerInitialize, // The Directory property handler was initialised for an item.
    HandlerGetValue,   // The Directory property handler was asked for a property.
    Served,            // A hook or the handler replaced a blank with a mock value.
    Refresh,           // SHChangeNotify(SHCNE_UPDATEITEM) was sent for a path.
};

inline constexpr std::size_t kObservationSlots = 512;
inline constexpr std::size_t kObservationTextChars = 260;
inline constexpr std::uint32_t kNoVftable = 0;
inline constexpr std::uint32_t kVftableOutsideModule = 0xFFFFFFFFU;

struct Counters
{
    std::atomic<std::uint64_t> getSizeCalls{0};
    std::atomic<std::uint64_t> getSizeBlank{0};
    std::atomic<std::uint64_t> getSizeOriginalValue{0};
    std::atomic<std::uint64_t> getSizeInCopyOperation{0};
    std::atomic<std::uint64_t> getSizeVftableUnverified{0};
    std::atomic<std::uint64_t> getSizePathFailed{0};
    std::atomic<std::uint64_t> getSizeOutsideFixture{0};
    std::atomic<std::uint64_t> getSizeServed{0};
    std::atomic<std::uint64_t> storeSizeCalls{0};
    std::atomic<std::uint64_t> storeSizeBlank{0};
    std::atomic<std::uint64_t> storeVftableUnverified{0};
    std::atomic<std::uint64_t> storePathFailed{0};
    std::atomic<std::uint64_t> storeOutsideFixture{0};
    std::atomic<std::uint64_t> storeServed{0};
    std::atomic<std::uint64_t> handlerCreated{0};
    std::atomic<std::uint64_t> handlerInitialized{0};
    std::atomic<std::uint64_t> handlerGetValue{0};
    std::atomic<std::uint64_t> handlerSizeRequests{0};
    std::atomic<std::uint64_t> handlerServed{0};
    std::atomic<std::uint64_t> overlayCreated{0};
    std::atomic<std::uint64_t> contextMenuCreated{0};
    std::atomic<std::uint64_t> refreshSent{0};
    std::atomic<std::uint64_t> observationsDropped{0};
};

Counters& GetCounters() noexcept;

// QueryPerformanceCounter ticks.
std::uint64_t Ticks() noexcept;

// Hook path: records one call's duration in ticks.
void RecordDuration(HookId hook, std::uint64_t ticks) noexcept;

struct ObservationData
{
    ObservationKind kind = ObservationKind::GetSizeBlank;
    std::uint32_t vftableRva = kNoVftable;
    HRESULT hr = S_OK;
    VARTYPE vt = VT_EMPTY;
    PROPERTYKEY key{};
    std::uint64_t value = 0;
    std::wstring_view text; // Copied, truncated to kObservationTextChars - 1.
};

// Hook path: copies `data` into the next free slot, or counts it as dropped.
void Observe(const ObservationData& data) noexcept;

// Activation thread only. Opens the log; returns false if it cannot be opened, and
// the adapter then stays inert. Starts no thread.
bool OpenTelemetryLog() noexcept;

// Activation thread only, after hooks are installed (see private_heap.cpp): starts
// the reporter thread.
bool StartReporter() noexcept;

// Activation and reporter threads only: appends one line, written immediately.
void LogLine(std::wstring_view line) noexcept;

} // namespace foldersize::spike
