// SPDX-License-Identifier: GPL-3.0-or-later
#include "activation.h"

#include "allow_list.h"
#include "backend.h"
#include "hooks.h"
#include "module_identity.h"
#include "telemetry.h"

#include <psapi.h>
#include <shlobj.h>

#include <array>
#include <atomic>
#include <charconv>
#include <cwchar>
#include <new>
#include <span>
#include <string>

namespace foldersize::spike
{
namespace
{

enum class State : std::uint8_t
{
    Idle,
    Starting,
    Active,
    Inert,
};

enum class Outcome : std::uint8_t
{
    Active,
    InertUnpinned, // Guards 2 or 3 failed: nothing was started; the module may unload.
    InertPinned,   // Failed after the module was pinned and the log opened.
};

// NOLINTBEGIN(cppcoreguidelines-avoid-non-const-global-variables)
std::atomic<State> g_state{State::Idle};
std::atomic<int> g_genuine{-1};
std::atomic<bool> g_pinned{false};
HMODULE g_self = nullptr;
// Written only by the activation thread before g_state becomes Active (release);
// read by other threads only after observing Active (acquire).
SpikeConfig g_config;
Resolver* g_resolver = nullptr;
// NOLINTEND(cppcoreguidelines-avoid-non-const-global-variables)

constexpr std::wstring_view kFixtureRoot = L"C:\\FolderSizeSpike\\";
constexpr std::size_t kPathChars = 1024;

bool EqualsIgnoreCase(std::wstring_view a, std::wstring_view b) noexcept
{
    return a.size() == b.size() && a.size() <= 0x7FFFFFFF &&
           ::CompareStringOrdinal(a.data(), static_cast<int>(a.size()), b.data(), static_cast<int>(b.size()),
                                  TRUE) == CSTR_EQUAL;
}

const wchar_t* CandidateName(HookCandidate candidate) noexcept
{
    switch (candidate)
    {
    case HookCandidate::None:
        return L"none";
    case HookCandidate::PropertyStore:
        return L"property-store";
    case HookCandidate::GetSize:
        return L"get-size";
    }
    return L"?";
}

const wchar_t* BackendName(BackendModeSetting mode) noexcept
{
    switch (mode)
    {
    case BackendModeSetting::Immediate:
        return L"immediate";
    case BackendModeSetting::Delayed:
        return L"delayed";
    case BackendModeSetting::Hung:
        return L"hung";
    case BackendModeSetting::Disconnected:
        return L"disconnected";
    }
    return L"?";
}

MockMode ToMockMode(BackendModeSetting mode) noexcept
{
    switch (mode)
    {
    case BackendModeSetting::Immediate:
        return MockMode::Immediate;
    case BackendModeSetting::Delayed:
        return MockMode::Delayed;
    case BackendModeSetting::Hung:
        return MockMode::Hung;
    case BackendModeSetting::Disconnected:
        return MockMode::Disconnected;
    }
    return MockMode::Disconnected;
}

// Formats into a fixed buffer (truncating) and logs it. Activation thread only.
template <typename... Args>
void LogFormat(const wchar_t* format, Args... args) noexcept
{
    std::array<wchar_t, 1024> line{};
    if (::_snwprintf_s(line.data(), line.size(), _TRUNCATE, format, args...) < 0)
    {
        line.back() = L'\0';
    }
    LogLine(line.data());
}

std::array<wchar_t, 65> HexDigest(const Sha256& digest) noexcept
{
    constexpr std::wstring_view kHex = L"0123456789ABCDEF";
    std::array<wchar_t, 65> text{};
    for (std::size_t index = 0; index < digest.size(); ++index)
    {
        text.at(index * 2) = kHex.at(digest.at(index) >> 4U);
        text.at(index * 2 + 1) = kHex.at(digest.at(index) & 0x0FU);
    }
    return text;
}

void RefreshCallback(const std::wstring& path, void* /*context*/) noexcept
{
    // Worker thread only. SHCNF_FLUSHNOWAIT returns once delivery has begun.
    if (!g_config.refresh)
    {
        return;
    }
    ::SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, path.c_str(), nullptr);
    GetCounters().refreshSent.fetch_add(1, std::memory_order_relaxed);
    ObservationData data;
    data.kind = ObservationKind::Refresh;
    data.text = path;
    Observe(data);
}

bool IsLiveGenuineExplorer(DWORD pid) noexcept
{
    HANDLE process = ::OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (process == nullptr)
    {
        return false;
    }
    DWORD exitCode = 0;
    std::array<wchar_t, kPathChars> image{};
    auto imageChars = static_cast<DWORD>(image.size());
    const bool alive = ::GetExitCodeProcess(process, &exitCode) != FALSE && exitCode == STILL_ACTIVE;
    const bool named = ::QueryFullProcessImageNameW(process, 0, image.data(), &imageChars) != FALSE;
    ::CloseHandle(process);
    std::array<wchar_t, kPathChars> windows{};
    const UINT windowsChars = ::GetSystemWindowsDirectoryW(windows.data(), static_cast<UINT>(windows.size()));
    if (!alive || !named || windowsChars == 0 || windowsChars >= windows.size())
    {
        return false;
    }
    return IsGenuineExplorerPath(std::wstring_view(image.data(), imageChars),
                                 std::wstring_view(windows.data(), windowsChars));
}

// Crash-loop breaker. On activation the adapter writes %LOCALAPPDATA%\FolderSizeSpike\
// armed.txt holding its process id. "vm.ps1 restart-explorer" and "vm.ps1 rearm" delete
// it. If activation finds the file and the process it names is no longer a running
// Explorer, the previous Explorer ended without going through the runbook (a crash, or
// a logoff or restart that was not prepared with "rearm"), and the adapter stays inert
// until the maintainer runs "vm.ps1 rearm". A second Explorer process while the first
// is still running (separate-process folder windows) is allowed.
bool CheckCrashBreaker(const std::wstring& directory)
{
    const std::wstring marker = directory + L"\\armed.txt";
    HANDLE existing = ::CreateFileW(marker.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE,
                                    nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (existing != INVALID_HANDLE_VALUE)
    {
        std::array<char, 64> buffer{};
        DWORD read = 0;
        const BOOL ok =
            ::ReadFile(existing, buffer.data(), static_cast<DWORD>(buffer.size() - 1), &read, nullptr);
        ::CloseHandle(existing);
        DWORD previous = 0;
        const std::string_view text(buffer.data(), ok != FALSE ? read : 0);
        constexpr std::string_view kPrefix = "pid=";
        if (text.starts_with(kPrefix))
        {
            const std::string_view digits = text.substr(kPrefix.size());
            static_cast<void>(std::from_chars(digits.data(), digits.data() + digits.size(), // NOLINT
                                              previous));
        }
        if (previous != 0 && previous != ::GetCurrentProcessId() && IsLiveGenuineExplorer(previous))
        {
            LogFormat(L"crash-loop breaker: Explorer process %lu is still running; this is an additional "
                      L"Explorer process",
                      previous);
            return true;
        }
        LogFormat(
            L"crash-loop breaker TRIPPED: Explorer process %lu ended without 'vm.ps1 restart-explorer' or "
            L"'vm.ps1 rearm'. Staying inert. Collect the crash dump, then run 'vm.ps1 rearm'.",
            previous);
        return false;
    }
    HANDLE created = ::CreateFileW(marker.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_DELETE,
                                   nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (created == INVALID_HANDLE_VALUE)
    {
        LogFormat(L"crash-loop breaker: cannot create armed.txt (error %lu); staying inert",
                  ::GetLastError());
        return false;
    }
    const std::string content = "pid=" + std::to_string(::GetCurrentProcessId()) + "\r\n";
    DWORD written = 0;
    const BOOL ok =
        ::WriteFile(created, content.data(), static_cast<DWORD>(content.size()), &written, nullptr);
    ::CloseHandle(created);
    return ok != FALSE;
}

bool NeededRvasValid(HookCandidate candidate, const TargetRvas& rvas, std::span<const std::uint8_t> image)
{
    const auto check = [&](const wchar_t* name, std::uint32_t rva)
    {
        const bool valid = IsRvaInExecutableSection(image, rva);
        LogFormat(L"rva %ls = 0x%X %ls", name, rva, valid ? L"in executable section" : L"INVALID");
        return valid;
    };
    switch (candidate)
    {
    case HookCandidate::None:
        return true;
    case HookCandidate::PropertyStore:
        return check(L"CFSFolderPropertyStore::GetValue", rvas.cfsFolderPropertyStoreGetValue);
    case HookCandidate::GetSize:
    {
        const bool getSize = check(L"CFSFolder::_GetSize", rvas.cfsFolderGetSize);
        const bool prepare =
            check(L"CRecursiveFolderOperation::Prepare", rvas.recursiveFolderOperationPrepare);
        const bool run = check(L"CRecursiveFolderOperation::Do", rvas.recursiveFolderOperationDo);
        return getSize && prepare && run;
    }
    }
    return false;
}

Outcome Activate()
{
    if (!IsHyperVGuest())
    {
        return Outcome::InertUnpinned;
    }
    const auto config = ReadSpikeConfig();
    if (!config)
    {
        return Outcome::InertUnpinned;
    }

    // From here on code in this module may keep running (reporter, worker, hooks), so
    // the module is pinned first and never unloads before Explorer exits.
    HMODULE pinned = nullptr;
    if (::GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCWSTR>(&g_state), // NOLINT(cppcoreguidelines-pro-type-reinterpret-cast)
            &pinned) == FALSE)
    {
        return Outcome::InertUnpinned;
    }
    g_pinned.store(true, std::memory_order_release);
    if (!OpenTelemetryLog())
    {
        return Outcome::InertPinned;
    }

    std::array<wchar_t, kPathChars> self{};
    static_cast<void>(::GetModuleFileNameW(g_self, self.data(), static_cast<DWORD>(self.size())));
    LogFormat(L"---- activation: pid=%lu adapter=%ls", ::GetCurrentProcessId(), self.data());
    LogFormat(L"config: candidate=%ls serve=%ls backend=%ls delay-ms=%lu refresh=%ls extract-hooks=%ls",
              CandidateName(config->candidate), config->serve ? L"on" : L"off", BackendName(config->backend),
              config->delayMs, config->refresh ? L"on" : L"off", config->extractHooks ? L"on" : L"off");

    auto optIn = SpikeOptInPath();
    if (!optIn || optIn->find_last_of(L'\\') == std::wstring::npos)
    {
        return Outcome::InertPinned;
    }
    optIn->resize(optIn->find_last_of(L'\\'));
    if (!CheckCrashBreaker(*optIn))
    {
        return Outcome::InertPinned;
    }
    if (config->extractHooks)
    {
        LogLine(L"extract-hooks=on is not implemented in this build; staying inert");
        return Outcome::InertPinned;
    }

    HMODULE storage = nullptr;
    if (::GetModuleHandleExW(0, L"windows.storage.dll", &storage) == FALSE)
    {
        LogLine(L"windows.storage.dll is not loaded; staying inert");
        return Outcome::InertPinned;
    }
    std::array<wchar_t, kPathChars> storagePath{};
    const DWORD storageChars =
        ::GetModuleFileNameW(storage, storagePath.data(), static_cast<DWORD>(storagePath.size()));
    MODULEINFO info{};
    if (storageChars == 0 || storageChars >= storagePath.size() ||
        ::GetModuleInformation(::GetCurrentProcess(), storage, &info, sizeof(info)) == FALSE ||
        info.lpBaseOfDll == nullptr || info.SizeOfImage == 0)
    {
        LogLine(L"cannot read windows.storage.dll module information; staying inert");
        return Outcome::InertPinned;
    }
    const std::span<const std::uint8_t> image(static_cast<const std::uint8_t*>(info.lpBaseOfDll),
                                              info.SizeOfImage);
    const auto pe = ParsePeImageInfo(image);
    const auto version = ReadFileVersion(storagePath.data());
    const auto digest = Sha256OfFile(storagePath.data());
    if (!pe || !version || !digest)
    {
        LogLine(L"cannot read windows.storage.dll identity; staying inert");
        return Outcome::InertPinned;
    }
    const ModuleIdentity identity{*version, *digest, *pe};
    LogFormat(L"windows.storage.dll %ls version=%u.%u.%u.%u sha256=%ls machine=0x%X timestamp=0x%08X "
              L"size-of-image=0x%X base=%p",
              storagePath.data(), version->major, version->minor, version->build, version->revision,
              HexDigest(*digest).data(), pe->machine, pe->timeDateStamp, pe->sizeOfImage, info.lpBaseOfDll);
    const AllowListEntry* entry = FindAllowListEntry(identity, CompiledAllowList());
    if (entry == nullptr)
    {
        LogLine(L"module identity is not in the allow-list: Explorer left unchanged");
        return Outcome::InertPinned;
    }
    LogLine(L"module identity matches the allow-list");
    if (!NeededRvasValid(config->candidate, entry->rvas, image))
    {
        LogLine(L"a required RVA is not in an executable section: Explorer left unchanged");
        return Outcome::InertPinned;
    }

    // Mock data only. The backend and resolver live for the rest of the process: the
    // worker may be blocked in a hung mock and the hooks may still reference them.
    // NOLINTBEGIN(cppcoreguidelines-owning-memory): deliberately never freed.
    auto* backend =
        new (std::nothrow) MockBackend(ToMockMode(config->backend), config->delayMs, SpikeFixtureTable());
    if (backend == nullptr)
    {
        return Outcome::InertPinned;
    }
    ResolverOptions options;
    options.refresh = RefreshCallback;
    g_config = *config;
    auto* resolver = new (std::nothrow) Resolver(*backend, options);
    // NOLINTEND(cppcoreguidelines-owning-memory)
    if (resolver == nullptr)
    {
        return Outcome::InertPinned;
    }

    // Hooks go in before this DLL starts any other thread (see private_heap.cpp).
    // Until activation completes, ActiveResolver() is null and hooks only observe.
    if (config->candidate != HookCandidate::None)
    {
        HookSetup setup;
        setup.moduleBase = reinterpret_cast<std::uintptr_t>(info.lpBaseOfDll); // NOLINT
        setup.moduleSize = info.SizeOfImage;
        setup.rvas = entry->rvas;
        setup.serve = config->serve;
        const LONG error = InstallCandidateHooks(config->candidate, setup);
        if (error != NO_ERROR)
        {
            LogFormat(L"hook installation failed (Detours error %ld); no hook is active", error);
            return Outcome::InertPinned;
        }
        LogFormat(L"hooks installed for candidate %ls", CandidateName(config->candidate));
    }
    if (!resolver->Start())
    {
        // Hooks, if any, stay installed but never serve: ActiveResolver() stays null.
        LogLine(L"resolver failed to start; values are never served in this process");
        return Outcome::InertPinned;
    }
    g_resolver = resolver;
    if (!StartReporter())
    {
        LogLine(L"reporter thread failed to start; evidence after this line is not written");
    }
    LogLine(L"active");
    return Outcome::Active;
}

DWORD WINAPI ActivationThread(void* parameter) noexcept
{
    auto* reference = static_cast<HMODULE>(parameter);
    Outcome outcome = Outcome::InertPinned;
    try
    {
        outcome = Activate();
    }
    catch (...)
    {
        outcome = g_pinned.load(std::memory_order_acquire) ? Outcome::InertPinned : Outcome::InertUnpinned;
    }
    g_state.store(outcome == Outcome::Active ? State::Active : State::Inert, std::memory_order_release);
    if (outcome == Outcome::InertUnpinned)
    {
        // Nothing of ours is running; drop the reference taken for this thread.
        ::FreeLibraryAndExitThread(reference, 0);
    }
    return 0;
}

} // namespace

void SetSelfModule(HMODULE module) noexcept
{
    g_self = module;
}

bool IsGenuineExplorerProcess() noexcept
{
    int cached = g_genuine.load(std::memory_order_acquire);
    if (cached >= 0)
    {
        return cached == 1;
    }
    std::array<wchar_t, kPathChars> image{};
    std::array<wchar_t, kPathChars> windows{};
    const DWORD imageChars = ::GetModuleFileNameW(nullptr, image.data(), static_cast<DWORD>(image.size()));
    const UINT windowsChars = ::GetSystemWindowsDirectoryW(windows.data(), static_cast<UINT>(windows.size()));
    const bool genuine = imageChars != 0 && imageChars < image.size() && windowsChars != 0 &&
                         windowsChars < windows.size() &&
                         IsGenuineExplorerPath(std::wstring_view(image.data(), imageChars),
                                               std::wstring_view(windows.data(), windowsChars));
    cached = genuine ? 1 : 0;
    g_genuine.store(cached, std::memory_order_release);
    return genuine;
}

void EnsureActivationStarted() noexcept
{
    if (!IsGenuineExplorerProcess())
    {
        return;
    }
    State expected = State::Idle;
    if (!g_state.compare_exchange_strong(expected, State::Starting, std::memory_order_acq_rel))
    {
        return;
    }
    // The thread holds its own reference so the module cannot unload under it.
    HMODULE reference = nullptr;
    if (::GetModuleHandleExW(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
            reinterpret_cast<LPCWSTR>(&g_state), // NOLINT(cppcoreguidelines-pro-type-reinterpret-cast)
            &reference) == FALSE)
    {
        g_state.store(State::Inert, std::memory_order_release);
        return;
    }
    HANDLE thread = ::CreateThread(nullptr, 0, ActivationThread, reference, 0, nullptr);
    if (thread == nullptr)
    {
        ::FreeLibrary(reference);
        g_state.store(State::Inert, std::memory_order_release);
        return;
    }
    ::CloseHandle(thread);
}

bool IsActive() noexcept
{
    return g_state.load(std::memory_order_acquire) == State::Active;
}

bool IsPinned() noexcept
{
    return g_pinned.load(std::memory_order_acquire);
}

const SpikeConfig& ActiveConfig() noexcept
{
    return g_config;
}

Resolver* ActiveResolver() noexcept
{
    return IsActive() ? g_resolver : nullptr;
}

bool IsUnderFixture(std::wstring_view path) noexcept
{
    return path.size() > kFixtureRoot.size() &&
           EqualsIgnoreCase(path.substr(0, kFixtureRoot.size()), kFixtureRoot);
}

} // namespace foldersize::spike
