// SPDX-License-Identifier: GPL-3.0-or-later
#include "backend.h"

#include "path_key.h"

#include <array>
#include <cwchar>

namespace foldersize::spike
{

MockBackend::MockBackend(MockMode mode, DWORD delayMs,
                         std::vector<std::pair<std::wstring, std::uint64_t>> table)
    : mode_(mode), delayMs_(delayMs), table_(std::move(table))
{
}

BackendResult MockBackend::Query(std::wstring_view key, HANDLE cancelEvent) noexcept
{
    switch (mode_)
    {
    case MockMode::Disconnected:
        return {BackendStatus::Failed, 0};
    case MockMode::Hung:
        if (cancelEvent != nullptr)
        {
            ::WaitForSingleObject(cancelEvent, INFINITE);
        }
        return {BackendStatus::Cancelled, 0};
    case MockMode::Delayed:
        if (cancelEvent != nullptr && ::WaitForSingleObject(cancelEvent, delayMs_) == WAIT_OBJECT_0)
        {
            return {BackendStatus::Cancelled, 0};
        }
        break;
    case MockMode::Immediate:
        break;
    }
    for (const auto& [entryKey, bytes] : table_)
    {
        if (entryKey == key)
        {
            return {BackendStatus::Value, bytes};
        }
    }
    return {BackendStatus::NoValue, 0};
}

std::vector<std::pair<std::wstring, std::uint64_t>> SpikeFixtureTable()
{
    constexpr std::uint64_t kKiB = 1024;
    constexpr std::uint64_t kMiB = kKiB * kKiB;
    constexpr std::uint64_t kGiB = kMiB * kKiB;
    const std::array<std::pair<const wchar_t*, std::uint64_t>, 5> raw = {{
        {L"C:\\FolderSizeSpike\\Small", 1234},
        {L"C:\\FolderSizeSpike\\Medium", 5 * kMiB},
        {L"C:\\FolderSizeSpike\\Large", 3 * kGiB},
        {L"C:\\FolderSizeSpike\\Huge", 2 * kGiB * kKiB}, // 2 TiB, larger than any 32-bit value
        {L"C:\\FolderSizeSpike\\Zero", 0},
        // C:\FolderSizeSpike\Unlisted is intentionally absent.
    }};
    std::vector<std::pair<std::wstring, std::uint64_t>> table;
    table.reserve(std::size(raw) + kSpikeManyCount);
    for (const auto& [path, bytes] : raw)
    {
        if (auto key = NormaliseKey(path))
        {
            table.emplace_back(std::move(*key), bytes);
        }
    }
    std::array<wchar_t, 64> name{};
    for (unsigned index = 1; index <= kSpikeManyCount; ++index)
    {
        const int written =
            ::swprintf_s(name.data(), name.size(), L"C:\\FolderSizeSpike\\Many\\D%04u", index);
        if (written <= 0)
        {
            continue;
        }
        if (auto key = NormaliseKey(std::wstring_view(name.data(), static_cast<std::size_t>(written))))
        {
            table.emplace_back(std::move(*key), static_cast<std::uint64_t>(index) * 1000U);
        }
    }
    return table;
}

} // namespace foldersize::spike
