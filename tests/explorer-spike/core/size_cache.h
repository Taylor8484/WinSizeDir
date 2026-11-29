// SPDX-License-Identifier: GPL-3.0-or-later
//
// Bounded in-process cache of folder sizes for the Explorer spike.
//
// Invariants:
// - TryLookup never waits. If the lock is contended it reports Busy, and the caller
//   falls back to Explorer's normal behaviour (a blank Size cell).
// - A known size of zero (Hit, bytes == 0) is distinct from "no value" (NegativeHit)
//   and from "not cached" (Miss). Only Hit may be shown to the user.
// - The number of entries never exceeds the capacity given at construction.
// - Expired entries are reported as Miss, never served stale.
#pragma once

#include "srw_lock.h"

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_map>

namespace foldersize::spike
{

enum class LookupKind : std::uint8_t
{
    Hit,         // A known size; `bytes` is valid (and may be zero).
    NegativeHit, // The backend answered that it has no value, or failed recently.
    Miss,        // Not cached, or expired.
    Busy,        // Lock contended; nothing is known. Never waits.
};

struct LookupResult
{
    LookupKind kind = LookupKind::Miss;
    std::uint64_t bytes = 0;
};

struct SizeCacheLimits
{
    std::size_t capacity = 4096;
    std::uint64_t positiveTtlMs = 60'000;
    std::uint64_t negativeTtlMs = 2'000;
};

class SizeCache
{
public:
    explicit SizeCache(SizeCacheLimits limits);
    SizeCache(const SizeCache&) = delete;
    SizeCache& operator=(const SizeCache&) = delete;
    SizeCache(SizeCache&&) = delete;
    SizeCache& operator=(SizeCache&&) = delete;
    ~SizeCache() = default;

    // Hook path. Never waits, never allocates.
    [[nodiscard]] LookupResult TryLookup(std::wstring_view key, std::uint64_t nowMs) noexcept;

    // Worker path. May wait for the lock. `bytes == nullopt` stores a negative entry.
    // Returns false only if memory could not be allocated.
    bool Store(std::wstring_view key, std::optional<std::uint64_t> bytes, std::uint64_t nowMs) noexcept;

    void Clear() noexcept;
    [[nodiscard]] std::size_t Size() noexcept;
    [[nodiscard]] std::size_t Capacity() const noexcept { return limits_.capacity; }

    // Test support: holds the lock exclusively so tests can prove TryLookup reports
    // Busy instead of waiting. Not used by the adapter.
    class ScopedHoldForTest
    {
    public:
        explicit ScopedHoldForTest(SizeCache& cache) noexcept : guard_(cache.lock_) {}

    private:
        ExclusiveGuard guard_;
    };

private:
    struct Entry
    {
        bool known = false;
        std::uint64_t bytes = 0;
        std::uint64_t expiresAtMs = 0;
        std::atomic<std::uint64_t> lastAccessMs{0};
    };

    struct KeyHash
    {
        using is_transparent = void;
        std::size_t operator()(std::wstring_view key) const noexcept
        {
            return std::hash<std::wstring_view>{}(key);
        }
    };
    struct KeyEqual
    {
        using is_transparent = void;
        bool operator()(std::wstring_view lhs, std::wstring_view rhs) const noexcept { return lhs == rhs; }
    };

    void EvictOneLocked() noexcept;

    SizeCacheLimits limits_;
    SrwLock lock_;
    std::unordered_map<std::wstring, Entry, KeyHash, KeyEqual> entries_;
};

} // namespace foldersize::spike
