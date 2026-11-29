// SPDX-License-Identifier: GPL-3.0-or-later
#include "resolver.h"

#include "path_key.h"

#include <array>

namespace foldersize::spike
{
namespace
{

std::uint64_t DefaultClock() noexcept
{
    return ::GetTickCount64();
}

// How long WaitPop blocks before the worker re-checks the stop flag.
constexpr DWORD kWorkerPollMs = 250;

} // namespace

Resolver::Resolver(Backend& backend, ResolverOptions options)
    : backend_(backend), options_(options), cache_(options.cache), queue_(options.queueCapacity)
{
    if (options_.clock == nullptr)
    {
        options_.clock = &DefaultClock;
    }
}

Resolver::~Resolver()
{
    static_cast<void>(Stop(INFINITE));
    if (cancelEvent_ != nullptr)
    {
        ::CloseHandle(cancelEvent_);
    }
}

std::uint64_t Resolver::Now() const noexcept
{
    return options_.clock();
}

bool Resolver::Start() noexcept
{
    if (thread_ != nullptr)
    {
        return true;
    }
    // A resolver is single-use: once stopped, its queue is closed for good.
    if (stopping_.load(std::memory_order_acquire))
    {
        return false;
    }
    if (cancelEvent_ == nullptr)
    {
        cancelEvent_ = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (cancelEvent_ == nullptr)
        {
            return false;
        }
    }
    thread_ = ::CreateThread(nullptr, 0, &Resolver::ThreadMain, this, 0, nullptr);
    return thread_ != nullptr;
}

bool Resolver::Stop(DWORD timeoutMs) noexcept
{
    stopping_.store(true, std::memory_order_release);
    if (cancelEvent_ != nullptr)
    {
        ::SetEvent(cancelEvent_);
    }
    queue_.Close();
    if (thread_ == nullptr)
    {
        return true;
    }
    if (::WaitForSingleObject(thread_, timeoutMs) != WAIT_OBJECT_0)
    {
        return false;
    }
    ::CloseHandle(thread_);
    thread_ = nullptr;
    return true;
}

std::optional<std::uint64_t> Resolver::LookupOrRequest(std::wstring_view path) noexcept
{
    stats_.lookups.fetch_add(1, std::memory_order_relaxed);
    std::array<wchar_t, kMaxKeyChars> keyBuffer{};
    const auto keyLength = NormaliseKeyInto(path, keyBuffer.data(), keyBuffer.size());
    if (!keyLength)
    {
        stats_.rejectedKeys.fetch_add(1, std::memory_order_relaxed);
        return std::nullopt;
    }
    const std::wstring_view key(keyBuffer.data(), *keyLength);

    const LookupResult found = cache_.TryLookup(key, Now());
    switch (found.kind)
    {
    case LookupKind::Hit:
        stats_.hits.fetch_add(1, std::memory_order_relaxed);
        return found.bytes;
    case LookupKind::NegativeHit:
        stats_.negativeHits.fetch_add(1, std::memory_order_relaxed);
        return std::nullopt;
    case LookupKind::Busy:
        stats_.busy.fetch_add(1, std::memory_order_relaxed);
        return std::nullopt;
    case LookupKind::Miss:
        stats_.misses.fetch_add(1, std::memory_order_relaxed);
        break;
    }

    switch (queue_.TryEnqueue(key, path))
    {
    case EnqueueResult::Enqueued:
        stats_.enqueued.fetch_add(1, std::memory_order_relaxed);
        break;
    case EnqueueResult::AlreadyPending:
        stats_.alreadyPending.fetch_add(1, std::memory_order_relaxed);
        break;
    case EnqueueResult::Full:
        stats_.queueFull.fetch_add(1, std::memory_order_relaxed);
        break;
    case EnqueueResult::Busy:
        stats_.queueBusy.fetch_add(1, std::memory_order_relaxed);
        break;
    case EnqueueResult::Closed:
        stats_.queueClosed.fetch_add(1, std::memory_order_relaxed);
        break;
    }
    return std::nullopt;
}

DWORD WINAPI Resolver::ThreadMain(void* parameter) noexcept
{
    static_cast<Resolver*>(parameter)->Run();
    return 0;
}

void Resolver::Run() noexcept
{
    while (!stopping_.load(std::memory_order_acquire))
    {
        auto request = queue_.WaitPop(kWorkerPollMs);
        if (!request)
        {
            continue;
        }
        const BackendResult result = backend_.Query(request->key, cancelEvent_);
        switch (result.status)
        {
        case BackendStatus::Value:
            stats_.backendValue.fetch_add(1, std::memory_order_relaxed);
            if (cache_.Store(request->key, result.bytes, Now()) && options_.refresh != nullptr &&
                !stopping_.load(std::memory_order_acquire))
            {
                stats_.refreshes.fetch_add(1, std::memory_order_relaxed);
                options_.refresh(request->path, options_.refreshContext);
            }
            break;
        case BackendStatus::NoValue:
            stats_.backendNoValue.fetch_add(1, std::memory_order_relaxed);
            static_cast<void>(cache_.Store(request->key, std::nullopt, Now()));
            break;
        case BackendStatus::Failed:
            // Negative entry with the short TTL: blank now, retried after it expires.
            stats_.backendFailed.fetch_add(1, std::memory_order_relaxed);
            static_cast<void>(cache_.Store(request->key, std::nullopt, Now()));
            break;
        case BackendStatus::Cancelled:
            stats_.backendCancelled.fetch_add(1, std::memory_order_relaxed);
            break;
        }
        queue_.Complete(request->key);
    }
}

} // namespace foldersize::spike
