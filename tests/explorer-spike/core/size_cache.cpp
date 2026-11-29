// SPDX-License-Identifier: GPL-3.0-or-later
#include "size_cache.h"

#include <limits>
#include <new>

namespace foldersize::spike
{
namespace
{

std::uint64_t SaturatingAdd(std::uint64_t a, std::uint64_t b) noexcept
{
    return (std::numeric_limits<std::uint64_t>::max() - a < b) ? std::numeric_limits<std::uint64_t>::max()
                                                               : a + b;
}

} // namespace

SizeCache::SizeCache(SizeCacheLimits limits) : limits_(limits)
{
    if (limits_.capacity == 0)
    {
        limits_.capacity = 1;
    }
    entries_.reserve(limits_.capacity);
}

LookupResult SizeCache::TryLookup(std::wstring_view key, std::uint64_t nowMs) noexcept
{
    const TrySharedGuard guard(lock_);
    if (!guard.Owned())
    {
        return {LookupKind::Busy, 0};
    }
    const auto it = entries_.find(key);
    if (it == entries_.end())
    {
        return {LookupKind::Miss, 0};
    }
    Entry& entry = it->second;
    if (nowMs >= entry.expiresAtMs)
    {
        return {LookupKind::Miss, 0};
    }
    entry.lastAccessMs.store(nowMs, std::memory_order_relaxed);
    if (!entry.known)
    {
        return {LookupKind::NegativeHit, 0};
    }
    return {LookupKind::Hit, entry.bytes};
}

bool SizeCache::Store(std::wstring_view key, std::optional<std::uint64_t> bytes, std::uint64_t nowMs) noexcept
{
    const ExclusiveGuard guard(lock_);
    try
    {
        auto it = entries_.find(key);
        if (it == entries_.end())
        {
            while (entries_.size() >= limits_.capacity)
            {
                EvictOneLocked();
            }
            it = entries_.try_emplace(std::wstring(key)).first;
        }
        Entry& entry = it->second;
        entry.known = bytes.has_value();
        entry.bytes = bytes.value_or(0);
        entry.expiresAtMs = SaturatingAdd(nowMs, bytes ? limits_.positiveTtlMs : limits_.negativeTtlMs);
        entry.lastAccessMs.store(nowMs, std::memory_order_relaxed);
        return true;
    }
    catch (const std::bad_alloc&)
    {
        return false;
    }
}

void SizeCache::EvictOneLocked() noexcept
{
    // Linear scan for the least recently used entry. Runs only on the worker thread
    // when the cache is full; capacity is a few thousand entries in the spike.
    auto victim = entries_.begin();
    if (victim == entries_.end())
    {
        return;
    }
    std::uint64_t oldest = victim->second.lastAccessMs.load(std::memory_order_relaxed);
    for (auto it = entries_.begin(); it != entries_.end(); ++it)
    {
        const std::uint64_t access = it->second.lastAccessMs.load(std::memory_order_relaxed);
        if (access < oldest)
        {
            oldest = access;
            victim = it;
        }
    }
    entries_.erase(victim);
}

void SizeCache::Clear() noexcept
{
    const ExclusiveGuard guard(lock_);
    entries_.clear();
}

std::size_t SizeCache::Size() noexcept
{
    const ExclusiveGuard guard(lock_);
    return entries_.size();
}

} // namespace foldersize::spike
