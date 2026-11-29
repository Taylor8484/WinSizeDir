// SPDX-License-Identifier: GPL-3.0-or-later
//
// Bounded, deduplicating request queue between Explorer's hook path (producer) and
// the background worker (consumer).
//
// Invariants:
// - TryEnqueue never waits. A contended lock reports Busy; a full queue reports Full.
//   In both cases the caller shows nothing (normal Explorer behaviour).
// - A key is pending from TryEnqueue until the worker calls Complete for it; while
//   pending, further TryEnqueue calls for that key report AlreadyPending.
// - The number of pending keys (queued plus in flight) never exceeds the capacity.
#pragma once

#include "srw_lock.h"

#include <cstddef>
#include <cstdint>
#include <deque>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_set>

namespace foldersize::spike
{

enum class EnqueueResult : std::uint8_t
{
    Enqueued,
    AlreadyPending,
    Full,
    Busy,
    Closed,
};

struct Request
{
    std::wstring key;  // Normalised cache key.
    std::wstring path; // Path as Explorer supplied it, used for refresh notifications.
};

class RequestQueue
{
public:
    explicit RequestQueue(std::size_t capacity);
    RequestQueue(const RequestQueue&) = delete;
    RequestQueue& operator=(const RequestQueue&) = delete;
    RequestQueue(RequestQueue&&) = delete;
    RequestQueue& operator=(RequestQueue&&) = delete;
    ~RequestQueue() = default;

    // Hook path. Never waits. Allocates the request strings on success.
    [[nodiscard]] EnqueueResult TryEnqueue(std::wstring_view key, std::wstring_view path) noexcept;

    // Worker path. Waits until a request is available, the queue is closed, or
    // `timeoutMs` elapses. Returns nullopt when closed or on timeout.
    [[nodiscard]] std::optional<Request> WaitPop(DWORD timeoutMs) noexcept;

    // Worker path. Marks a popped key as finished so it may be requested again.
    void Complete(std::wstring_view key) noexcept;

    // Rejects further requests, drops queued ones, and wakes every waiter.
    void Close() noexcept;

    [[nodiscard]] std::size_t PendingCount() noexcept;
    [[nodiscard]] std::size_t Capacity() const noexcept { return capacity_; }

    class ScopedHoldForTest
    {
    public:
        explicit ScopedHoldForTest(RequestQueue& queue) noexcept : guard_(queue.lock_) {}

    private:
        ExclusiveGuard guard_;
    };

private:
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

    std::size_t capacity_;
    bool closed_ = false;
    SrwLock lock_;
    CONDITION_VARIABLE available_ = CONDITION_VARIABLE_INIT;
    std::deque<Request> queue_;
    std::unordered_set<std::wstring, KeyHash, KeyEqual> pending_;
};

} // namespace foldersize::spike
