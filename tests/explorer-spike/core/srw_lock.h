// SPDX-License-Identifier: GPL-3.0-or-later
//
// Thin RAII wrappers over SRWLOCK. The Try* guards never wait: they either own the
// lock on return or report that they do not. Code on Explorer's hook path uses only
// the Try* guards.
#pragma once

#include <windows.h>

namespace foldersize::spike
{

class SrwLock
{
public:
    SrwLock() noexcept = default;
    SrwLock(const SrwLock&) = delete;
    SrwLock& operator=(const SrwLock&) = delete;
    SrwLock(SrwLock&&) = delete;
    SrwLock& operator=(SrwLock&&) = delete;
    ~SrwLock() = default;

    [[nodiscard]] SRWLOCK* Native() noexcept { return &lock_; }

private:
    SRWLOCK lock_ = SRWLOCK_INIT;
};

// Blocking exclusive guard. Never used on the hook path.
class ExclusiveGuard
{
public:
    explicit ExclusiveGuard(SrwLock& lock) noexcept : lock_(lock)
    {
        ::AcquireSRWLockExclusive(lock_.Native());
    }
    ExclusiveGuard(const ExclusiveGuard&) = delete;
    ExclusiveGuard& operator=(const ExclusiveGuard&) = delete;
    ExclusiveGuard(ExclusiveGuard&&) = delete;
    ExclusiveGuard& operator=(ExclusiveGuard&&) = delete;
    ~ExclusiveGuard() { ::ReleaseSRWLockExclusive(lock_.Native()); }

private:
    SrwLock& lock_;
};

// Non-blocking exclusive guard.
class TryExclusiveGuard
{
public:
    explicit TryExclusiveGuard(SrwLock& lock) noexcept
        : lock_(lock), owned_(::TryAcquireSRWLockExclusive(lock_.Native()) != FALSE)
    {
    }
    TryExclusiveGuard(const TryExclusiveGuard&) = delete;
    TryExclusiveGuard& operator=(const TryExclusiveGuard&) = delete;
    TryExclusiveGuard(TryExclusiveGuard&&) = delete;
    TryExclusiveGuard& operator=(TryExclusiveGuard&&) = delete;
    ~TryExclusiveGuard()
    {
        if (owned_)
        {
            ::ReleaseSRWLockExclusive(lock_.Native());
        }
    }

    [[nodiscard]] bool Owned() const noexcept { return owned_; }

private:
    SrwLock& lock_;
    bool owned_;
};

// Non-blocking shared guard.
class TrySharedGuard
{
public:
    explicit TrySharedGuard(SrwLock& lock) noexcept
        : lock_(lock), owned_(::TryAcquireSRWLockShared(lock_.Native()) != FALSE)
    {
    }
    TrySharedGuard(const TrySharedGuard&) = delete;
    TrySharedGuard& operator=(const TrySharedGuard&) = delete;
    TrySharedGuard(TrySharedGuard&&) = delete;
    TrySharedGuard& operator=(TrySharedGuard&&) = delete;
    ~TrySharedGuard()
    {
        if (owned_)
        {
            ::ReleaseSRWLockShared(lock_.Native());
        }
    }

    [[nodiscard]] bool Owned() const noexcept { return owned_; }

private:
    SrwLock& lock_;
    bool owned_;
};

} // namespace foldersize::spike
