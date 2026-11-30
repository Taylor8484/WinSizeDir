// SPDX-License-Identifier: GPL-3.0-or-later
#include "telemetry.h"

#include "activation_guards.h"

#include <array>
#include <cwchar>
#include <limits>
#include <new>
#include <string>

namespace foldersize::spike
{
namespace
{

struct Slot
{
    std::atomic<bool> ready{false};
    ObservationKind kind = ObservationKind::GetSizeBlank;
    DWORD threadId = 0;
    std::uint32_t vftableRva = kNoVftable;
    HRESULT hr = S_OK;
    VARTYPE vt = VT_EMPTY;
    PROPERTYKEY key{};
    std::uint64_t value = 0;
    std::array<wchar_t, kObservationTextChars> text{};
};

// Duration buckets, in microseconds: <1, <10, <100, <1000, <10000, and the rest.
inline constexpr std::array<std::uint64_t, 5> kBucketLimitsUs = {1, 10, 100, 1000, 10000};

struct Timing
{
    std::atomic<std::uint64_t> calls{0};
    std::atomic<std::uint64_t> totalTicks{0};
    std::atomic<std::uint64_t> maxTicks{0};
    std::array<std::atomic<std::uint64_t>, kBucketLimitsUs.size() + 1> buckets{};
};

using LineBuffer = std::array<wchar_t, 1024>;

// Process-lifetime state. The adapter is pinned before telemetry starts and never
// unloads, so none of this is destroyed while a hook could still touch it.
// NOLINTBEGIN(cppcoreguidelines-avoid-non-const-global-variables)
Counters g_counters;
std::array<Slot, kObservationSlots> g_slots;
std::atomic<std::size_t> g_nextSlot{0};
std::array<Timing, static_cast<std::size_t>(HookId::Count)> g_timing;
std::atomic<std::uint64_t> g_frequency{0};
HANDLE g_log = INVALID_HANDLE_VALUE;
SRWLOCK g_logLock = SRWLOCK_INIT;
// NOLINTEND(cppcoreguidelines-avoid-non-const-global-variables)

constexpr std::array<const wchar_t*, static_cast<std::size_t>(HookId::Count)> kHookNames = {
    L"CFSFolder::_GetSize", L"CFSFolderPropertyStore::GetValue(System.Size)",
    L"CRecursiveFolderOperation::Prepare", L"CRecursiveFolderOperation::Do", L"Handler::GetValue"};

const wchar_t* KindName(ObservationKind kind) noexcept
{
    switch (kind)
    {
    case ObservationKind::GetSizeBlank:
        return L"get-size-blank";
    case ObservationKind::PropertyStoreSize:
        return L"store-size";
    case ObservationKind::HandlerInitialize:
        return L"handler-init";
    case ObservationKind::HandlerGetValue:
        return L"handler-get";
    case ObservationKind::Served:
        return L"served";
    case ObservationKind::Refresh:
        return L"refresh";
    }
    return L"?";
}

std::uint64_t TicksToMicros(std::uint64_t ticks) noexcept
{
    const std::uint64_t frequency = g_frequency.load(std::memory_order_relaxed);
    if (frequency == 0)
    {
        return 0;
    }
    constexpr std::uint64_t kMicrosPerSecond = 1'000'000;
    if (ticks > std::numeric_limits<std::uint64_t>::max() / kMicrosPerSecond)
    {
        return std::numeric_limits<std::uint64_t>::max();
    }
    return ticks * kMicrosPerSecond / frequency;
}

void WriteUtf8(std::wstring_view text) noexcept
{
    if (g_log == INVALID_HANDLE_VALUE || text.empty() ||
        text.size() > static_cast<std::size_t>(std::numeric_limits<int>::max() / 4))
    {
        return;
    }
    try
    {
        // The length is passed explicitly, so text need not be null-terminated.
        const int inputChars = static_cast<int>(text.size());
        const int bytes = ::WideCharToMultiByte(
            CP_UTF8, 0, text.data(), // NOLINT(bugprone-suspicious-stringview-data-usage)
            inputChars, nullptr, 0, nullptr, nullptr);
        if (bytes <= 0)
        {
            return;
        }
        std::string utf8(static_cast<std::size_t>(bytes), '\0');
        if (::WideCharToMultiByte(CP_UTF8, 0,
                                  text.data(), // NOLINT(bugprone-suspicious-stringview-data-usage)
                                  inputChars, utf8.data(), bytes, nullptr, nullptr) != bytes)
        {
            return;
        }
        DWORD written = 0;
        static_cast<void>(
            ::WriteFile(g_log, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr));
    }
    catch (const std::bad_alloc&)
    {
        // Logging is best effort; nothing else depends on it. Count the loss.
        g_counters.observationsDropped.fetch_add(1, std::memory_order_relaxed);
    }
}

// Formats into a fixed buffer, truncating. Reporter thread only.
template <typename... Args>
void FormatInto(LineBuffer& buffer, const wchar_t* format, Args... args) noexcept
{
    if (::_snwprintf_s(buffer.data(), buffer.size(), _TRUNCATE, format, args...) < 0)
    {
        buffer.back() = L'\0';
    }
}

void FlushObservations(std::size_t& flushed) noexcept
{
    const std::size_t claimed = g_nextSlot.load(std::memory_order_acquire);
    const std::size_t limit = claimed < g_slots.size() ? claimed : g_slots.size();
    while (flushed < limit)
    {
        const Slot& slot = g_slots.at(flushed);
        if (!slot.ready.load(std::memory_order_acquire))
        {
            return; // Still being written; try again on the next pass.
        }
        std::array<wchar_t, 39> fmtid{};
        if (::StringFromGUID2(slot.key.fmtid, fmtid.data(), static_cast<int>(fmtid.size())) == 0)
        {
            fmtid.front() = L'\0';
        }
        LineBuffer line{};
        FormatInto(
            line, L"obs #%zu %ls tid=%lu vftable=0x%08X hr=0x%08X vt=%u key=%ls,%lu value=%llu text=%ls",
            flushed, KindName(slot.kind), slot.threadId, slot.vftableRva, static_cast<unsigned>(slot.hr),
            static_cast<unsigned>(slot.vt), fmtid.data(), slot.key.pid, slot.value, slot.text.data());
        LogLine(line.data());
        ++flushed;
    }
}

void WriteSnapshot() noexcept
{
    const Counters& c = g_counters;
    LineBuffer line{};
    FormatInto(line,
               L"counters get-size: calls=%llu blank=%llu original-value=%llu in-copy=%llu "
               L"vftable-unverified=%llu path-failed=%llu outside-fixture=%llu served=%llu",
               c.getSizeCalls.load(), c.getSizeBlank.load(), c.getSizeOriginalValue.load(),
               c.getSizeInCopyOperation.load(), c.getSizeVftableUnverified.load(), c.getSizePathFailed.load(),
               c.getSizeOutsideFixture.load(), c.getSizeServed.load());
    LogLine(line.data());
    FormatInto(line,
               L"counters store: size-calls=%llu blank=%llu vftable-unverified=%llu path-failed=%llu "
               L"outside-fixture=%llu served=%llu",
               c.storeSizeCalls.load(), c.storeSizeBlank.load(), c.storeVftableUnverified.load(),
               c.storePathFailed.load(), c.storeOutsideFixture.load(), c.storeServed.load());
    LogLine(line.data());
    FormatInto(
        line,
        L"counters handler: created=%llu initialized=%llu get-value=%llu size-requests=%llu served=%llu; "
        L"overlay-created=%llu context-menu-created=%llu refresh-sent=%llu observations-dropped=%llu",
        c.handlerCreated.load(), c.handlerInitialized.load(), c.handlerGetValue.load(),
        c.handlerSizeRequests.load(), c.handlerServed.load(), c.overlayCreated.load(),
        c.contextMenuCreated.load(), c.refreshSent.load(), c.observationsDropped.load());
    LogLine(line.data());
    for (std::size_t index = 0; index < g_timing.size(); ++index)
    {
        const Timing& timing = g_timing.at(index);
        const std::uint64_t calls = timing.calls.load();
        if (calls == 0)
        {
            continue;
        }
        const std::uint64_t meanTicks = timing.totalTicks.load() / calls;
        FormatInto(line,
                   L"timing %ls: calls=%llu mean_us=%llu max_us=%llu buckets_us <1:%llu <10:%llu <100:%llu "
                   L"<1000:%llu <10000:%llu >=10000:%llu",
                   kHookNames.at(index), calls, TicksToMicros(meanTicks),
                   TicksToMicros(timing.maxTicks.load()), timing.buckets.at(0).load(),
                   timing.buckets.at(1).load(), timing.buckets.at(2).load(), timing.buckets.at(3).load(),
                   timing.buckets.at(4).load(), timing.buckets.at(5).load());
        LogLine(line.data());
    }
}

DWORD WINAPI ReporterThread(void* /*unused*/) noexcept
{
    constexpr DWORD kFlushIntervalMs = 1000;
    constexpr unsigned kSnapshotEveryPasses = 10;
    std::size_t flushed = 0;
    for (unsigned pass = 1;; ++pass)
    {
        ::Sleep(kFlushIntervalMs);
        FlushObservations(flushed);
        if (pass % kSnapshotEveryPasses == 0)
        {
            WriteSnapshot();
        }
    }
}

} // namespace

Counters& GetCounters() noexcept
{
    return g_counters;
}

std::uint64_t Ticks() noexcept
{
    LARGE_INTEGER now{};
    ::QueryPerformanceCounter(&now);
    return static_cast<std::uint64_t>(now.QuadPart);
}

void RecordDuration(HookId hook, std::uint64_t ticks) noexcept
{
    const auto index = static_cast<std::size_t>(hook);
    if (index >= g_timing.size())
    {
        return;
    }
    Timing& timing = g_timing.at(index);
    timing.calls.fetch_add(1, std::memory_order_relaxed);
    timing.totalTicks.fetch_add(ticks, std::memory_order_relaxed);
    std::uint64_t previous = timing.maxTicks.load(std::memory_order_relaxed);
    while (ticks > previous &&
           !timing.maxTicks.compare_exchange_weak(previous, ticks, std::memory_order_relaxed))
    {
    }
    const std::uint64_t micros = TicksToMicros(ticks);
    std::size_t bucket = 0;
    while (bucket < kBucketLimitsUs.size() && micros >= kBucketLimitsUs.at(bucket))
    {
        ++bucket;
    }
    timing.buckets.at(bucket).fetch_add(1, std::memory_order_relaxed);
}

void Observe(const ObservationData& data) noexcept
{
    const std::size_t index = g_nextSlot.fetch_add(1, std::memory_order_acq_rel);
    if (index >= g_slots.size())
    {
        g_counters.observationsDropped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    Slot& slot = g_slots.at(index);
    slot.kind = data.kind;
    slot.threadId = ::GetCurrentThreadId();
    slot.vftableRva = data.vftableRva;
    slot.hr = data.hr;
    slot.vt = data.vt;
    slot.key = data.key;
    slot.value = data.value;
    const std::size_t room = slot.text.size() - 1;
    const std::size_t chars = data.text.size() < room ? data.text.size() : room;
    data.text.copy(slot.text.data(), chars);
    slot.text.at(chars) = L'\0';
    slot.ready.store(true, std::memory_order_release);
}

bool OpenTelemetryLog() noexcept
{
    LARGE_INTEGER frequency{};
    if (::QueryPerformanceFrequency(&frequency) == FALSE || frequency.QuadPart <= 0)
    {
        return false;
    }
    g_frequency.store(static_cast<std::uint64_t>(frequency.QuadPart), std::memory_order_relaxed);
    try
    {
        auto path = SpikeOptInPath();
        if (!path)
        {
            return false;
        }
        const auto separator = path->find_last_of(L'\\');
        if (separator == std::wstring::npos)
        {
            return false;
        }
        path->resize(separator);
        *path += L"\\adapter-" + std::to_wstring(::GetCurrentProcessId()) + L".log";
        g_log = ::CreateFileW(path->c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
                              OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    }
    catch (const std::bad_alloc&)
    {
        return false;
    }
    return g_log != INVALID_HANDLE_VALUE;
}

bool StartReporter() noexcept
{
    HANDLE thread = ::CreateThread(nullptr, 0, ReporterThread, nullptr, 0, nullptr);
    if (thread == nullptr)
    {
        return false;
    }
    ::CloseHandle(thread);
    return true;
}

void LogLine(std::wstring_view line) noexcept
{
    SYSTEMTIME now{};
    ::GetLocalTime(&now);
    std::array<wchar_t, 32> stamp{};
    const int stampChars = ::swprintf_s(stamp.data(), stamp.size(), L"%02u:%02u:%02u.%03u ", now.wHour,
                                        now.wMinute, now.wSecond, now.wMilliseconds);
    ::AcquireSRWLockExclusive(&g_logLock);
    if (stampChars > 0)
    {
        WriteUtf8(std::wstring_view(stamp.data(), static_cast<std::size_t>(stampChars)));
    }
    WriteUtf8(line);
    WriteUtf8(L"\r\n");
    ::ReleaseSRWLockExclusive(&g_logLock);
}

} // namespace foldersize::spike
