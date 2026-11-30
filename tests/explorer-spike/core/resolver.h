// SPDX-License-Identifier: GPL-3.0-or-later
//
// Connects the hook path to a background worker:
//
//   hook thread  --LookupOrRequest-->  SizeCache (try-lock)  --miss-->  RequestQueue (try-lock)
//   worker       --WaitPop--> Backend::Query --> SizeCache::Store --> refresh callback
//
// LookupOrRequest is the only call made from Explorer's hook path. It never waits:
// every lock it touches is taken with a Try* acquire, and it performs no I/O.
#pragma once

#include "backend.h"
#include "request_queue.h"
#include "size_cache.h"

#include <windows.h>

#include <atomic>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>

namespace foldersize::spike
{

struct ResolverStats
{
    std::atomic<std::uint64_t> lookups{0};
    std::atomic<std::uint64_t> hits{0};
    std::atomic<std::uint64_t> negativeHits{0};
    std::atomic<std::uint64_t> misses{0};
    std::atomic<std::uint64_t> busy{0};
    std::atomic<std::uint64_t> rejectedKeys{0};
    std::atomic<std::uint64_t> enqueued{0};
    std::atomic<std::uint64_t> alreadyPending{0};
    std::atomic<std::uint64_t> queueFull{0};
    std::atomic<std::uint64_t> queueBusy{0};
    std::atomic<std::uint64_t> queueClosed{0};
    std::atomic<std::uint64_t> backendValue{0};
    std::atomic<std::uint64_t> backendNoValue{0};
    std::atomic<std::uint64_t> backendFailed{0};
    std::atomic<std::uint64_t> backendCancelled{0};
    std::atomic<std::uint64_t> refreshes{0};
};

// Called on the worker thread after a value has been stored. Must not throw.
using RefreshCallback = void (*)(const std::wstring& path, void* context) noexcept;

// Millisecond clock; replaceable for tests.
using ClockFn = std::uint64_t (*)() noexcept;

struct ResolverOptions
{
    SizeCacheLimits cache{};
    std::size_t queueCapacity = 512;
    RefreshCallback refresh = nullptr;
    void* refreshContext = nullptr;
    ClockFn clock = nullptr; // nullptr selects GetTickCount64.
};

class Resolver
{
public:
    Resolver(Backend& backend, ResolverOptions options);
    Resolver(const Resolver&) = delete;
    Resolver& operator=(const Resolver&) = delete;
    Resolver(Resolver&&) = delete;
    Resolver& operator=(Resolver&&) = delete;
    // Stops the worker and waits for it without limit. Callers that cannot guarantee
    // the backend honours cancellation must call Stop with a timeout first and, if it
    // fails, keep the object alive (the adapter deliberately never destroys it).
    ~Resolver();

    // Starts the worker thread. Must not be called from DllMain.
    [[nodiscard]] bool Start() noexcept;

    // Signals cancellation, closes the queue and waits up to `timeoutMs` for the
    // worker to exit. Returns true once the worker has exited. Idempotent.
    [[nodiscard]] bool Stop(DWORD timeoutMs) noexcept;

    // Hook path. Returns a size only for a cached, unexpired, known value. On a miss,
    // requests the value in the background and returns nullopt. Never waits.
    [[nodiscard]] std::optional<std::uint64_t> LookupOrRequest(std::wstring_view path) noexcept;

    [[nodiscard]] SizeCache& Cache() noexcept { return cache_; }
    [[nodiscard]] RequestQueue& Queue() noexcept { return queue_; }
    [[nodiscard]] const ResolverStats& Stats() const noexcept { return stats_; }

private:
    static DWORD WINAPI ThreadMain(void* parameter) noexcept;
    void Run() noexcept;
    [[nodiscard]] std::uint64_t Now() const noexcept;

    Backend& backend_;
    ResolverOptions options_;
    SizeCache cache_;
    RequestQueue queue_;
    ResolverStats stats_;
    HANDLE cancelEvent_ = nullptr;
    HANDLE thread_ = nullptr;
    std::atomic<bool> stopping_{false};
};

} // namespace foldersize::spike
