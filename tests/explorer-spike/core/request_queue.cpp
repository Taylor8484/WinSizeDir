// SPDX-License-Identifier: GPL-3.0-or-later
#include "request_queue.h"

#include <new>
#include <utility>

namespace foldersize::spike
{

RequestQueue::RequestQueue(std::size_t capacity) : capacity_(capacity == 0 ? 1 : capacity)
{
    pending_.reserve(capacity_);
}

EnqueueResult RequestQueue::TryEnqueue(std::wstring_view key, std::wstring_view path) noexcept
{
    // Allocate before taking the lock so the lock is held only for constant-time work.
    Request request;
    std::wstring pendingKey;
    try
    {
        request.key.assign(key);
        request.path.assign(path);
        pendingKey.assign(key);
    }
    catch (const std::bad_alloc&)
    {
        return EnqueueResult::Full;
    }

    const TryExclusiveGuard guard(lock_);
    if (!guard.Owned())
    {
        return EnqueueResult::Busy;
    }
    if (closed_)
    {
        return EnqueueResult::Closed;
    }
    if (pending_.find(key) != pending_.end())
    {
        return EnqueueResult::AlreadyPending;
    }
    if (pending_.size() >= capacity_)
    {
        return EnqueueResult::Full;
    }
    try
    {
        // Both containers have capacity reserved for pending_; deque growth may still
        // allocate. On failure neither container is left changed.
        queue_.push_back(std::move(request));
        try
        {
            pending_.insert(std::move(pendingKey));
        }
        catch (const std::bad_alloc&)
        {
            queue_.pop_back();
            return EnqueueResult::Full;
        }
    }
    catch (const std::bad_alloc&)
    {
        return EnqueueResult::Full;
    }
    ::WakeConditionVariable(&available_);
    return EnqueueResult::Enqueued;
}

std::optional<Request> RequestQueue::WaitPop(DWORD timeoutMs) noexcept
{
    const ULONGLONG start = ::GetTickCount64();
    const ExclusiveGuard guard(lock_);
    while (!closed_ && queue_.empty())
    {
        DWORD remaining = INFINITE;
        if (timeoutMs != INFINITE)
        {
            const ULONGLONG elapsed = ::GetTickCount64() - start;
            if (elapsed >= timeoutMs)
            {
                return std::nullopt;
            }
            remaining = timeoutMs - static_cast<DWORD>(elapsed);
        }
        if (::SleepConditionVariableSRW(&available_, lock_.Native(), remaining, 0) == FALSE &&
            ::GetLastError() == ERROR_TIMEOUT)
        {
            return std::nullopt;
        }
    }
    if (closed_)
    {
        return std::nullopt;
    }
    Request request = std::move(queue_.front());
    queue_.pop_front();
    return request;
}

void RequestQueue::Complete(std::wstring_view key) noexcept
{
    const ExclusiveGuard guard(lock_);
    const auto it = pending_.find(key);
    if (it != pending_.end())
    {
        pending_.erase(it);
    }
}

void RequestQueue::Close() noexcept
{
    {
        const ExclusiveGuard guard(lock_);
        closed_ = true;
        queue_.clear();
        pending_.clear();
    }
    ::WakeAllConditionVariable(&available_);
}

std::size_t RequestQueue::PendingCount() noexcept
{
    const ExclusiveGuard guard(lock_);
    return pending_.size();
}

} // namespace foldersize::spike
