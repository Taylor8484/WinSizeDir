// SPDX-License-Identifier: GPL-3.0-or-later
#include "test_framework.h"

#include "backend.h"
#include "path_key.h"
#include "resolver.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <string>
#include <thread>
#include <utility>
#include <vector>

using namespace foldersize::spike;

namespace
{

struct RefreshCounter
{
    std::atomic<int> count{0};
};

void CountRefresh(const std::wstring& /*path*/, void* context) noexcept
{
    static_cast<RefreshCounter*>(context)->count.fetch_add(1);
}

std::vector<std::pair<std::wstring, std::uint64_t>> Table()
{
    std::vector<std::pair<std::wstring, std::uint64_t>> table;
    table.emplace_back(*NormaliseKey(L"C:\\T\\Known"), 4096);
    table.emplace_back(*NormaliseKey(L"C:\\T\\Zero"), 0);
    return table;
}

template <typename Predicate>
bool Eventually(Predicate predicate, DWORD timeoutMs = 5000)
{
    const ULONGLONG start = ::GetTickCount64();
    while (::GetTickCount64() - start < timeoutMs)
    {
        if (predicate())
        {
            return true;
        }
        ::Sleep(5);
    }
    return predicate();
}

class Stopwatch
{
public:
    Stopwatch() noexcept
    {
        ::QueryPerformanceFrequency(&frequency_);
        ::QueryPerformanceCounter(&start_);
    }
    [[nodiscard]] double ElapsedMicros() const noexcept
    {
        LARGE_INTEGER now{};
        ::QueryPerformanceCounter(&now);
        return static_cast<double>(now.QuadPart - start_.QuadPart) * 1'000'000.0 /
               static_cast<double>(frequency_.QuadPart);
    }

private:
    LARGE_INTEGER frequency_{};
    LARGE_INTEGER start_{};
};

// A backend that ignores the cancel event until the test releases it, to exercise
// Stop with a timeout against an uncooperative backend.
class UncooperativeBackend final : public Backend
{
public:
    UncooperativeBackend() : release_(::CreateEventW(nullptr, TRUE, FALSE, nullptr)) {}
    UncooperativeBackend(const UncooperativeBackend&) = delete;
    UncooperativeBackend& operator=(const UncooperativeBackend&) = delete;
    UncooperativeBackend(UncooperativeBackend&&) = delete;
    UncooperativeBackend& operator=(UncooperativeBackend&&) = delete;
    ~UncooperativeBackend() override { ::CloseHandle(release_); }

    BackendResult Query(std::wstring_view /*key*/, HANDLE /*cancelEvent*/) noexcept override
    {
        entered_ = true;
        ::WaitForSingleObject(release_, INFINITE);
        return {BackendStatus::Failed, 0};
    }
    void Release() noexcept { ::SetEvent(release_); }
    [[nodiscard]] bool Entered() const noexcept { return entered_; }

private:
    HANDLE release_;
    std::atomic<bool> entered_{false};
};

} // namespace

TEST_CASE(ResolverServesValueAfterBackgroundFetchAndRefreshesOnce)
{
    MockBackend backend(MockMode::Immediate, 0, Table());
    RefreshCounter refreshes;
    ResolverOptions options;
    options.refresh = &CountRefresh;
    options.refreshContext = &refreshes;
    Resolver resolver(backend, options);
    CHECK(resolver.Start());

    // First call is a miss: nothing is shown, a request is queued.
    CHECK(!resolver.LookupOrRequest(L"C:\\T\\Known").has_value());
    CHECK(Eventually([&] { return resolver.LookupOrRequest(L"c:\\t\\known").has_value(); }));
    CHECK_EQ(resolver.LookupOrRequest(L"C:\\T\\Known").value_or(0), 4096ULL);
    // A later hit must not trigger another refresh: no feedback loop.
    for (int i = 0; i < 100; ++i)
    {
        static_cast<void>(resolver.LookupOrRequest(L"C:\\T\\Known"));
    }
    ::Sleep(100);
    CHECK_EQ(refreshes.count.load(), 1);
    CHECK(resolver.Stop(5000));
}

TEST_CASE(ResolverShowsZeroForRealZeroAndBlankForNoValue)
{
    MockBackend backend(MockMode::Immediate, 0, Table());
    Resolver resolver(backend, ResolverOptions{});
    CHECK(resolver.Start());
    static_cast<void>(resolver.LookupOrRequest(L"C:\\T\\Zero"));
    static_cast<void>(resolver.LookupOrRequest(L"C:\\T\\Unlisted"));
    CHECK(Eventually([&] { return resolver.LookupOrRequest(L"C:\\T\\Zero").has_value(); }));
    CHECK_EQ(resolver.LookupOrRequest(L"C:\\T\\Zero").value_or(99), 0ULL);
    CHECK(Eventually([&] { return resolver.Stats().backendNoValue.load() >= 1; }));
    CHECK(!resolver.LookupOrRequest(L"C:\\T\\Unlisted").has_value());
    CHECK(resolver.Stats().negativeHits.load() >= 1);
    CHECK(resolver.Stop(5000));
}

TEST_CASE(ResolverNeverWaitsWhileBackendIsHung)
{
    MockBackend backend(MockMode::Hung, 0, Table());
    Resolver resolver(backend, ResolverOptions{});
    CHECK(resolver.Start());
    // Let the worker pick up one request and hang inside the backend.
    static_cast<void>(resolver.LookupOrRequest(L"C:\\T\\Known"));
    ::Sleep(50);

    double worst = 0.0;
    double total = 0.0;
    constexpr int kCalls = 20'000;
    for (int i = 0; i < kCalls; ++i)
    {
        const std::wstring path = L"C:\\T\\Item" + std::to_wstring(i % 2000);
        const Stopwatch watch;
        const auto value = resolver.LookupOrRequest(path);
        const double micros = watch.ElapsedMicros();
        CHECK(!value.has_value());
        worst = std::max(worst, micros);
        total += micros;
    }
    test::RecordNote("hung backend: " + std::to_string(kCalls) + " lookups, mean " +
                     std::to_string(total / kCalls) + " us, max " + std::to_string(worst) + " us");
    // Generous bound against scheduler noise; a wait on the hung backend would never return.
    CHECK(worst < 50'000.0);
    CHECK(resolver.Stats().queueFull.load() > 0); // 2000 distinct keys > 512 capacity.
    const Stopwatch stopWatch;
    CHECK(resolver.Stop(5000));
    test::RecordNote("stop with hung backend and full queue took " +
                     std::to_string(stopWatch.ElapsedMicros()) + " us");
}

TEST_CASE(ResolverDisconnectedBackendLeavesBlankAndBacksOff)
{
    MockBackend backend(MockMode::Disconnected, 0, Table());
    RefreshCounter refreshes;
    ResolverOptions options;
    options.refresh = &CountRefresh;
    options.refreshContext = &refreshes;
    options.cache.negativeTtlMs = 60'000;
    Resolver resolver(backend, options);
    CHECK(resolver.Start());
    static_cast<void>(resolver.LookupOrRequest(L"C:\\T\\Known"));
    CHECK(Eventually([&] { return resolver.Stats().backendFailed.load() == 1; }));
    for (int i = 0; i < 1000; ++i)
    {
        CHECK(!resolver.LookupOrRequest(L"C:\\T\\Known").has_value());
    }
    ::Sleep(50);
    // Backed off: the failure is cached, so no further backend calls and no refresh.
    CHECK_EQ(resolver.Stats().backendFailed.load(), 1ULL);
    CHECK_EQ(refreshes.count.load(), 0);
    CHECK(resolver.Stop(5000));
}

TEST_CASE(ResolverDelayedBackendValueArrivesLater)
{
    MockBackend backend(MockMode::Delayed, 200, Table());
    RefreshCounter refreshes;
    ResolverOptions options;
    options.refresh = &CountRefresh;
    options.refreshContext = &refreshes;
    Resolver resolver(backend, options);
    CHECK(resolver.Start());
    const Stopwatch watch;
    CHECK(!resolver.LookupOrRequest(L"C:\\T\\Known").has_value());
    CHECK(watch.ElapsedMicros() < 50'000.0);
    CHECK(!resolver.LookupOrRequest(L"C:\\T\\Known").has_value());
    CHECK(Eventually([&] { return resolver.LookupOrRequest(L"C:\\T\\Known").has_value(); }));
    CHECK_EQ(refreshes.count.load(), 1);
    CHECK(resolver.Stop(5000));
}

TEST_CASE(ResolverHandlesThousandsOfRequestsFromManyThreads)
{
    MockBackend backend(MockMode::Immediate, 0, Table());
    ResolverOptions options;
    options.cache.capacity = 1024;
    options.queueCapacity = 256;
    Resolver resolver(backend, options);
    CHECK(resolver.Start());
    std::vector<std::thread> threads;
    threads.reserve(8);
    std::atomic<std::uint64_t> served{0};
    for (int t = 0; t < 8; ++t)
    {
        threads.emplace_back(
            [&, t]
            {
                for (int i = 0; i < 5000; ++i)
                {
                    const std::wstring path = L"C:\\T\\Many" + std::to_wstring((i * 7 + t) % 4000);
                    if (resolver.LookupOrRequest(path).has_value())
                    {
                        served.fetch_add(1);
                    }
                    if (resolver.LookupOrRequest(L"C:\\T\\Known").has_value())
                    {
                        served.fetch_add(1);
                    }
                }
            });
    }
    for (auto& thread : threads)
    {
        thread.join();
    }
    CHECK(resolver.Cache().Size() <= resolver.Cache().Capacity());
    CHECK(resolver.Queue().PendingCount() <= resolver.Queue().Capacity());
    CHECK_EQ(resolver.Stats().lookups.load(), 80'000ULL);
    test::RecordNote("80000 lookups from 8 threads; served " + std::to_string(served.load()) +
                     ", queue full " + std::to_string(resolver.Stats().queueFull.load()) + ", busy " +
                     std::to_string(resolver.Stats().busy.load() + resolver.Stats().queueBusy.load()));
    CHECK(resolver.Stop(5000));
}

TEST_CASE(ResolverStopsWithRequestsInFlight)
{
    MockBackend backend(MockMode::Delayed, 10'000, Table());
    Resolver resolver(backend, ResolverOptions{});
    CHECK(resolver.Start());
    for (int i = 0; i < 300; ++i)
    {
        static_cast<void>(resolver.LookupOrRequest(L"C:\\T\\Flight" + std::to_wstring(i)));
    }
    ::Sleep(50);
    const Stopwatch watch;
    CHECK(resolver.Stop(5000));
    CHECK(watch.ElapsedMicros() < 5'000'000.0);
    // After stop, the hook path still returns at once and shows nothing.
    CHECK(!resolver.LookupOrRequest(L"C:\\T\\Known").has_value());
    CHECK(resolver.Stats().queueClosed.load() >= 1);
}

TEST_CASE(ResolverStopTimesOutAgainstUncooperativeBackendWithoutHanging)
{
    UncooperativeBackend backend;
    Resolver resolver(backend, ResolverOptions{});
    CHECK(resolver.Start());
    static_cast<void>(resolver.LookupOrRequest(L"C:\\T\\Known"));
    CHECK(Eventually([&] { return backend.Entered(); }));
    const Stopwatch watch;
    CHECK(!resolver.Stop(100)); // Reports failure instead of hanging.
    CHECK(watch.ElapsedMicros() < 2'000'000.0);
    CHECK(!resolver.LookupOrRequest(L"C:\\T\\Known").has_value());
    backend.Release();
    CHECK(resolver.Stop(5000));
}

TEST_CASE(ResolverIsSingleUse)
{
    MockBackend backend(MockMode::Immediate, 0, Table());
    Resolver resolver(backend, ResolverOptions{});
    CHECK(resolver.Start());
    CHECK(resolver.Stop(5000));
    CHECK(!resolver.Start());
}

TEST_CASE(SpikeFixtureHasRealZeroAndOmitsUnlisted)
{
    MockBackend backend(MockMode::Immediate, 0, SpikeFixtureTable());
    const auto zero = backend.Query(*NormaliseKey(L"C:\\FolderSizeSpike\\Zero"), nullptr);
    CHECK(zero.status == BackendStatus::Value);
    CHECK_EQ(zero.bytes, 0ULL);
    const auto unlisted = backend.Query(*NormaliseKey(L"C:\\FolderSizeSpike\\Unlisted"), nullptr);
    CHECK(unlisted.status == BackendStatus::NoValue);
    const auto huge = backend.Query(*NormaliseKey(L"C:\\FolderSizeSpike\\Huge"), nullptr);
    CHECK(huge.status == BackendStatus::Value);
    CHECK(huge.bytes > 0xFFFFFFFFULL);
    const auto outside = backend.Query(*NormaliseKey(L"C:\\Windows"), nullptr);
    CHECK(outside.status == BackendStatus::NoValue);
    const auto first = backend.Query(*NormaliseKey(L"C:\\FolderSizeSpike\\Many\\D0001"), nullptr);
    CHECK(first.status == BackendStatus::Value);
    CHECK_EQ(first.bytes, 1000ULL);
    const auto last = backend.Query(*NormaliseKey(L"c:\\foldersizespike\\many\\d2000"), nullptr);
    CHECK(last.status == BackendStatus::Value);
    CHECK_EQ(last.bytes, 2'000'000ULL);
    const auto beyond = backend.Query(*NormaliseKey(L"C:\\FolderSizeSpike\\Many\\D2001"), nullptr);
    CHECK(beyond.status == BackendStatus::NoValue);
    CHECK_EQ(SpikeFixtureTable().size(), 5U + kSpikeManyCount);
}
