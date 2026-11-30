// SPDX-License-Identifier: GPL-3.0-or-later
#include "test_framework.h"

#include "path_key.h"
#include "request_queue.h"
#include "size_cache.h"

#include <windows.h>

#include <atomic>
#include <string>
#include <thread>
#include <vector>

using namespace foldersize::spike;

namespace
{

int KindValue(LookupKind kind)
{
    return static_cast<int>(kind);
}

int ResultValue(EnqueueResult result)
{
    return static_cast<int>(result);
}

} // namespace

TEST_CASE(PathKeyIsCaseInsensitiveAndBounded)
{
    const auto lower = NormaliseKey(L"c:\\folderSizeSpike\\small");
    const auto upper = NormaliseKey(L"C:\\FOLDERSIZESPIKE\\SMALL");
    CHECK(lower.has_value());
    CHECK(upper.has_value());
    CHECK(lower == upper);
    CHECK(!NormaliseKey(L"").has_value());
    const std::wstring tooLong(kMaxKeyChars + 1, L'a');
    CHECK(!NormaliseKey(tooLong).has_value());
    const std::wstring atLimit(kMaxKeyChars, L'a');
    CHECK(NormaliseKey(atLimit).has_value());
}

TEST_CASE(CacheDistinguishesZeroFromUnknownFromMiss)
{
    SizeCache cache({16, 1000, 100});
    CHECK_EQ(KindValue(cache.TryLookup(L"A", 0).kind), KindValue(LookupKind::Miss));
    CHECK(cache.Store(L"ZERO", 0ULL, 0));
    CHECK(cache.Store(L"NONE", std::nullopt, 0));
    const LookupResult zero = cache.TryLookup(L"ZERO", 1);
    CHECK_EQ(KindValue(zero.kind), KindValue(LookupKind::Hit));
    CHECK_EQ(zero.bytes, 0ULL);
    CHECK_EQ(KindValue(cache.TryLookup(L"NONE", 1).kind), KindValue(LookupKind::NegativeHit));
}

TEST_CASE(CacheExpiresEntriesInsteadOfServingStale)
{
    SizeCache cache({16, 1000, 100});
    CHECK(cache.Store(L"K", 42ULL, 0));
    CHECK(cache.Store(L"N", std::nullopt, 0));
    CHECK_EQ(KindValue(cache.TryLookup(L"K", 999).kind), KindValue(LookupKind::Hit));
    CHECK_EQ(KindValue(cache.TryLookup(L"K", 1000).kind), KindValue(LookupKind::Miss));
    CHECK_EQ(KindValue(cache.TryLookup(L"N", 99).kind), KindValue(LookupKind::NegativeHit));
    CHECK_EQ(KindValue(cache.TryLookup(L"N", 100).kind), KindValue(LookupKind::Miss));
}

TEST_CASE(CacheNeverExceedsCapacityAndEvictsLeastRecentlyUsed)
{
    SizeCache cache({4, 100'000, 100'000});
    for (int i = 0; i < 4; ++i)
    {
        CHECK(cache.Store(std::to_wstring(i), static_cast<std::uint64_t>(i), static_cast<std::uint64_t>(i)));
    }
    // Touch key 0 so that key 1 becomes the least recently used.
    CHECK_EQ(KindValue(cache.TryLookup(L"0", 10).kind), KindValue(LookupKind::Hit));
    CHECK(cache.Store(L"new", 7ULL, 11));
    CHECK_EQ(cache.Size(), static_cast<std::size_t>(4));
    CHECK_EQ(KindValue(cache.TryLookup(L"1", 12).kind), KindValue(LookupKind::Miss));
    CHECK_EQ(KindValue(cache.TryLookup(L"0", 12).kind), KindValue(LookupKind::Hit));
    for (int i = 0; i < 1000; ++i)
    {
        CHECK(cache.Store(L"bulk" + std::to_wstring(i), 1ULL, 20));
    }
    CHECK_EQ(cache.Size(), static_cast<std::size_t>(4));
}

TEST_CASE(CacheLookupReportsBusyInsteadOfWaiting)
{
    SizeCache cache({16, 1000, 1000});
    CHECK(cache.Store(L"K", 1ULL, 0));
    std::atomic<bool> held{false};
    std::atomic<bool> release{false};
    std::thread holder(
        [&]
        {
            const SizeCache::ScopedHoldForTest hold(cache);
            held = true;
            while (!release)
            {
                ::Sleep(1);
            }
        });
    while (!held)
    {
        ::Sleep(1);
    }
    LARGE_INTEGER frequency{};
    LARGE_INTEGER start{};
    LARGE_INTEGER end{};
    ::QueryPerformanceFrequency(&frequency);
    ::QueryPerformanceCounter(&start);
    const LookupResult result = cache.TryLookup(L"K", 1);
    ::QueryPerformanceCounter(&end);
    release = true;
    holder.join();
    CHECK_EQ(KindValue(result.kind), KindValue(LookupKind::Busy));
    const double micros = static_cast<double>(end.QuadPart - start.QuadPart) * 1'000'000.0 /
                          static_cast<double>(frequency.QuadPart);
    // The bound is generous to tolerate scheduler noise; the point is that the call
    // returned while another thread held the lock indefinitely.
    CHECK(micros < 50'000.0);
    test::RecordNote("TryLookup under a held lock returned Busy in " + std::to_string(micros) + " us");
}

TEST_CASE(QueueDeduplicatesAndBoundsPendingKeys)
{
    RequestQueue queue(3);
    CHECK_EQ(ResultValue(queue.TryEnqueue(L"A", L"a")), ResultValue(EnqueueResult::Enqueued));
    CHECK_EQ(ResultValue(queue.TryEnqueue(L"A", L"a")), ResultValue(EnqueueResult::AlreadyPending));
    CHECK_EQ(ResultValue(queue.TryEnqueue(L"B", L"b")), ResultValue(EnqueueResult::Enqueued));
    CHECK_EQ(ResultValue(queue.TryEnqueue(L"C", L"c")), ResultValue(EnqueueResult::Enqueued));
    CHECK_EQ(ResultValue(queue.TryEnqueue(L"D", L"d")), ResultValue(EnqueueResult::Full));
    CHECK_EQ(queue.PendingCount(), static_cast<std::size_t>(3));

    auto first = queue.WaitPop(0);
    CHECK(first.has_value());
    if (first)
    {
        CHECK(first->key == L"A");
        CHECK(first->path == L"a");
        // Still pending (in flight) until Complete.
        CHECK_EQ(ResultValue(queue.TryEnqueue(L"A", L"a")), ResultValue(EnqueueResult::AlreadyPending));
        queue.Complete(first->key);
    }
    CHECK_EQ(ResultValue(queue.TryEnqueue(L"A", L"a")), ResultValue(EnqueueResult::Enqueued));
}

TEST_CASE(QueueEnqueueReportsBusyInsteadOfWaiting)
{
    RequestQueue queue(8);
    std::atomic<bool> held{false};
    std::atomic<bool> release{false};
    std::thread holder(
        [&]
        {
            const RequestQueue::ScopedHoldForTest hold(queue);
            held = true;
            while (!release)
            {
                ::Sleep(1);
            }
        });
    while (!held)
    {
        ::Sleep(1);
    }
    const EnqueueResult result = queue.TryEnqueue(L"A", L"a");
    release = true;
    holder.join();
    CHECK_EQ(ResultValue(result), ResultValue(EnqueueResult::Busy));
}

TEST_CASE(QueueCloseWakesWaitersAndRejectsNewRequests)
{
    RequestQueue queue(8);
    std::atomic<bool> returned{false};
    std::thread waiter(
        [&]
        {
            const auto item = queue.WaitPop(INFINITE);
            returned = !item.has_value();
        });
    ::Sleep(50);
    queue.Close();
    waiter.join();
    CHECK(returned.load());
    CHECK_EQ(ResultValue(queue.TryEnqueue(L"A", L"a")), ResultValue(EnqueueResult::Closed));
}

TEST_CASE(QueueWaitPopTimesOut)
{
    RequestQueue queue(8);
    const ULONGLONG start = ::GetTickCount64();
    CHECK(!queue.WaitPop(50).has_value());
    CHECK(::GetTickCount64() - start < 5000);
}
