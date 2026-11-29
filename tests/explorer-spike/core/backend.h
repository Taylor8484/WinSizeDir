// SPDX-License-Identifier: GPL-3.0-or-later
//
// Backend interface used by the background worker, and the mock backend for the
// spike. The mock serves hard-coded values only; nothing here reads a real index,
// a real volume, or any privileged data.
#pragma once

#include <windows.h>

#include <cstdint>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace foldersize::spike
{

enum class BackendStatus : std::uint8_t
{
    Value,     // `bytes` is the folder's size (may be zero).
    NoValue,   // The backend has no size for this key. Shown as blank, never as zero.
    Failed,    // Disconnected, timed out or errored. Shown as blank; retried later.
    Cancelled, // The cancel event was signalled before an answer.
};

struct BackendResult
{
    BackendStatus status = BackendStatus::Failed;
    std::uint64_t bytes = 0;
};

class Backend
{
public:
    Backend() = default;
    Backend(const Backend&) = delete;
    Backend& operator=(const Backend&) = delete;
    Backend(Backend&&) = delete;
    Backend& operator=(Backend&&) = delete;
    virtual ~Backend() = default;

    // Called only on the worker thread. Implementations must return promptly once
    // `cancelEvent` is signalled.
    virtual BackendResult Query(std::wstring_view key, HANDLE cancelEvent) noexcept = 0;
};

enum class MockMode : std::uint8_t
{
    Immediate,    // Answer at once.
    Delayed,      // Answer after `delayMs`, unless cancelled.
    Hung,         // Never answer; return Cancelled when the cancel event is signalled.
    Disconnected, // Return Failed at once.
};

class MockBackend final : public Backend
{
public:
    // `table` maps normalised keys to sizes. Keys absent from the table get NoValue.
    MockBackend(MockMode mode, DWORD delayMs, std::vector<std::pair<std::wstring, std::uint64_t>> table);

    BackendResult Query(std::wstring_view key, HANDLE cancelEvent) noexcept override;

private:
    MockMode mode_;
    DWORD delayMs_;
    std::vector<std::pair<std::wstring, std::uint64_t>> table_;
};

// The hard-coded fixture used inside the virtual machine. Keys are normalised paths
// under C:\FolderSizeSpike. "Zero" is a real zero; "Unlisted" is deliberately absent
// so that blank versus zero can be checked side by side. For the load tests (gate 4),
// C:\FolderSizeSpike\Many\D0001 to D2000 have size n * 1000 bytes, so a sorted view
// can be checked against a known order.
std::vector<std::pair<std::wstring, std::uint64_t>> SpikeFixtureTable();

inline constexpr unsigned kSpikeManyCount = 2000;

} // namespace foldersize::spike
