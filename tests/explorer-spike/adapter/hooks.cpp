// SPDX-License-Identifier: GPL-3.0-or-later
#include "hooks.h"

#include "activation.h"
#include "path_key.h"
#include "resolver.h"
#include "telemetry.h"

#include <windows.h>
#include <detours.h>
#include <propkey.h>
#include <shlobj.h>
#include <tlhelp32.h>

#include <array>
#include <cstring>
#include <cwchar>
#include <new>
#include <string_view>
#include <vector>

namespace foldersize::spike
{
namespace
{

using GetSizeFn = HRESULT(__cdecl*)(void* folder, const void* child, const void* idFolder,
                                    PROPVARIANT* value);
using StoreGetValueFn = HRESULT(__cdecl*)(void* self, const PROPERTYKEY& key, PROPVARIANT* value);
using CopyStepFn = HRESULT(__cdecl*)(void* self);

// After DetourAttach each pointer holds the trampoline to the original function.
// Written once by InstallCandidateHooks before the transaction commits.
// NOLINTBEGIN(cppcoreguidelines-avoid-non-const-global-variables)
GetSizeFn g_getSize = nullptr;
StoreGetValueFn g_storeGetValue = nullptr;
CopyStepFn g_prepare = nullptr;
CopyStepFn g_do = nullptr;
HookSetup g_setup;
thread_local unsigned t_copyDepth = 0;
// NOLINTEND(cppcoreguidelines-avoid-non-const-global-variables)

using PathBuffer = std::array<wchar_t, kMaxKeyChars>;

// Reads the first pointer-sized field of `object` (its vftable pointer, for a
// polymorphic C++ object) and returns it as an RVA into windows.storage.dll.
std::uint32_t VftableRvaOf(const void* object) noexcept
{
    if (object == nullptr)
    {
        return kNoVftable;
    }
    std::uintptr_t vptr = 0;
    std::memcpy(&vptr, object, sizeof(vptr));
    if (vptr < g_setup.moduleBase || vptr - g_setup.moduleBase >= g_setup.moduleSize)
    {
        return kVftableOutsideModule;
    }
    return static_cast<std::uint32_t>(vptr - g_setup.moduleBase);
}

// Builds the filesystem path of `child` inside `folder`. Called only after the folder
// object's vftable matched the allow-listed value. In-process COM calls and small
// allocations only; no disk access is expected [assumption, timed by the caller].
//
// `folder` is the CFSFolder object itself, not an interface pointer: its first vftable
// is the CAggregatedUnknown one, which must not be called as IUnknown. The public PDB
// has 41 CFSFolder vftables, so the object holds at least 41 pointer-sized vftable
// slots; the first 41 slots are searched for the IShellFolder2 vftable, and the
// address of the slot that holds it is the IShellFolder2 interface pointer.
constexpr std::size_t kCfsFolderVftableSlots = 41;

IUnknown* ShellFolderInterfaceOf(void* folder) noexcept
{
    if (g_setup.rvas.cfsFolderShellFolder2Vftable == 0)
    {
        return nullptr;
    }
    const std::uintptr_t wanted = g_setup.moduleBase + g_setup.rvas.cfsFolderShellFolder2Vftable;
    auto* slot = static_cast<std::byte*>(folder);
    for (std::size_t index = 0; index < kCfsFolderVftableSlots; ++index)
    {
        std::uintptr_t vptr = 0;
        std::memcpy(&vptr, slot, sizeof(vptr));
        if (vptr == wanted)
        {
            // NOLINTNEXTLINE(cppcoreguidelines-pro-type-reinterpret-cast)
            return reinterpret_cast<IUnknown*>(slot);
        }
        // NOLINTNEXTLINE(cppcoreguidelines-pro-bounds-pointer-arithmetic)
        slot += sizeof(vptr);
    }
    return nullptr;
}

std::size_t ChildPath(void* folder, const void* child, PathBuffer& out) noexcept
{
    IUnknown* unknown = ShellFolderInterfaceOf(folder);
    if (unknown == nullptr)
    {
        return 0;
    }
    IPersistFolder2* persist = nullptr;
    if (FAILED(unknown->QueryInterface(IID_PPV_ARGS(&persist))) || persist == nullptr)
    {
        return 0;
    }
    PIDLIST_ABSOLUTE parent = nullptr;
    const HRESULT hr = persist->GetCurFolder(&parent);
    persist->Release();
    if (FAILED(hr) || parent == nullptr)
    {
        return 0;
    }
    PIDLIST_ABSOLUTE full = ::ILCombine(parent, static_cast<PCUIDLIST_RELATIVE>(child));
    ::ILFree(parent);
    if (full == nullptr)
    {
        return 0;
    }
    const BOOL ok = ::SHGetPathFromIDListEx(full, out.data(), static_cast<DWORD>(out.size()), GPFIDL_DEFAULT);
    ::ILFree(full);
    return ok != FALSE ? ::wcsnlen(out.data(), out.size()) : 0;
}

// Reads one string property from the store through the original function and copies
// it to out[offset...]. Returns the characters copied, or 0. A failure is recorded as
// an observation carrying the key, HRESULT and VARTYPE, so a run shows which keys this
// store answers.
std::size_t StoreString(void* self, const PROPERTYKEY& key, PathBuffer& out, std::size_t offset) noexcept
{
    PROPVARIANT text;
    PropVariantInit(&text);
    std::size_t chars = 0;
    const HRESULT hr = g_storeGetValue(self, key, &text);
    // Observed on 10.0.26100.9444: this store returns its strings as VT_BSTR.
    const wchar_t* string = nullptr;
    if (SUCCEEDED(hr) && text.vt == VT_LPWSTR)
    {
        string = text.pwszVal;
    }
    else if (SUCCEEDED(hr) && text.vt == VT_BSTR)
    {
        string = text.bstrVal;
    }
    if (string != nullptr && offset < out.size())
    {
        const std::size_t room = out.size() - offset;
        chars = ::wcsnlen(string, room);
        if (chars < room)
        {
            std::wmemcpy(&out.at(offset), string, chars);
        }
        else
        {
            chars = 0; // Too long to key; treated as unknown.
        }
    }
    else
    {
        ObservationData data;
        data.kind = ObservationKind::PropertyStoreSize;
        data.vftableRva = VftableRvaOf(self);
        data.hr = hr;
        data.vt = text.vt;
        data.key = key;
        Observe(data);
    }
    ::PropVariantClear(&text);
    return chars;
}

// Path of the item behind the store: System.ParsingPath, with two fallbacks in case a
// build does not answer it: System.ItemPathDisplay, then System.ItemFolderPathDisplay
// joined with System.FileName.
std::size_t StorePath(void* self, PathBuffer& out) noexcept
{
    std::size_t chars = StoreString(self, PKEY_ParsingPath, out, 0);
    if (chars == 0)
    {
        chars = StoreString(self, PKEY_ItemPathDisplay, out, 0);
    }
    if (chars == 0)
    {
        const std::size_t folderChars = StoreString(self, PKEY_ItemFolderPathDisplay, out, 0);
        if (folderChars != 0 && folderChars + 1 < out.size())
        {
            const bool hasSeparator = out.at(folderChars - 1) == L'\\';
            const std::size_t nameAt = hasSeparator ? folderChars : folderChars + 1;
            if (!hasSeparator)
            {
                out.at(folderChars) = L'\\';
            }
            const std::size_t nameChars = StoreString(self, PKEY_FileName, out, nameAt);
            chars = nameChars != 0 ? nameAt + nameChars : 0;
        }
    }
    return chars;
}

// Hook path: never waits (Resolver::LookupOrRequest uses try-locks only).
void TryServe(std::wstring_view path, PROPVARIANT* value, std::atomic<std::uint64_t>& served) noexcept
{
    Resolver* resolver = ActiveResolver();
    if (resolver == nullptr)
    {
        return;
    }
    const auto bytes = resolver->LookupOrRequest(path);
    if (!bytes)
    {
        return;
    }
    value->vt = VT_UI8;
    value->uhVal.QuadPart = *bytes;
    served.fetch_add(1, std::memory_order_relaxed);
    ObservationData data;
    data.kind = ObservationKind::Served;
    data.vt = VT_UI8;
    data.value = *bytes;
    data.text = path;
    Observe(data);
}

HRESULT __cdecl HookGetSize(void* folder, const void* child, const void* idFolder,
                            PROPVARIANT* value) noexcept
{
    const std::uint64_t start = Ticks();
    const HRESULT hr = g_getSize(folder, child, idFolder, value);
    Counters& counters = GetCounters();
    counters.getSizeCalls.fetch_add(1, std::memory_order_relaxed);
    if (t_copyDepth != 0)
    {
        counters.getSizeInCopyOperation.fetch_add(1, std::memory_order_relaxed);
    }
    else if (SUCCEEDED(hr) && value != nullptr && value->vt == VT_EMPTY)
    {
        counters.getSizeBlank.fetch_add(1, std::memory_order_relaxed);
        const std::uint32_t rva = VftableRvaOf(folder);
        PathBuffer path{};
        std::size_t chars = 0;
        if (g_setup.rvas.cfsFolderObjectVftable == 0 || rva != g_setup.rvas.cfsFolderObjectVftable)
        {
            counters.getSizeVftableUnverified.fetch_add(1, std::memory_order_relaxed);
        }
        else
        {
            chars = child != nullptr ? ChildPath(folder, child, path) : 0;
            if (chars == 0)
            {
                counters.getSizePathFailed.fetch_add(1, std::memory_order_relaxed);
            }
        }
        const std::wstring_view pathView(path.data(), chars);
        const bool underFixture = chars != 0 && IsUnderFixture(pathView);
        if (chars != 0 && !underFixture)
        {
            counters.getSizeOutsideFixture.fetch_add(1, std::memory_order_relaxed);
        }
        else
        {
            ObservationData data;
            data.kind = ObservationKind::GetSizeBlank;
            data.vftableRva = rva;
            data.hr = hr;
            data.text = pathView;
            Observe(data);
        }
        if (g_setup.serve && underFixture)
        {
            TryServe(pathView, value, counters.getSizeServed);
        }
    }
    else if (SUCCEEDED(hr) && value != nullptr && value->vt == VT_UI8)
    {
        counters.getSizeOriginalValue.fetch_add(1, std::memory_order_relaxed);
    }
    RecordDuration(HookId::GetSize, Ticks() - start);
    return hr;
}

HRESULT __cdecl HookStoreGetValue(void* self, const PROPERTYKEY& key, PROPVARIANT* value) noexcept
{
    if (!IsEqualPropertyKey(key, PKEY_Size))
    {
        return g_storeGetValue(self, key, value);
    }
    const std::uint64_t start = Ticks();
    const HRESULT hr = g_storeGetValue(self, key, value);
    Counters& counters = GetCounters();
    counters.storeSizeCalls.fetch_add(1, std::memory_order_relaxed);
    const std::uint32_t rva = VftableRvaOf(self);
    const bool verified =
        g_setup.rvas.propertyStoreObjectVftable != 0 && rva == g_setup.rvas.propertyStoreObjectVftable;
    // Run R2 on 10.0.26100.9444: the store answers System.Size for a folder with
    // S_OK and VT_NULL, not VT_EMPTY. Both carry no payload and both count as blank.
    const bool blank = SUCCEEDED(hr) && value != nullptr && (value->vt == VT_EMPTY || value->vt == VT_NULL);
    PathBuffer path{};
    std::size_t chars = 0;
    if (!verified)
    {
        counters.storeVftableUnverified.fetch_add(1, std::memory_order_relaxed);
    }
    else if (blank)
    {
        chars = StorePath(self, path);
        if (chars == 0)
        {
            counters.storePathFailed.fetch_add(1, std::memory_order_relaxed);
        }
    }
    if (blank)
    {
        counters.storeSizeBlank.fetch_add(1, std::memory_order_relaxed);
    }
    const std::wstring_view pathView(path.data(), chars);
    const bool underFixture = chars != 0 && IsUnderFixture(pathView);
    if (chars != 0 && !underFixture)
    {
        counters.storeOutsideFixture.fetch_add(1, std::memory_order_relaxed);
    }
    else
    {
        ObservationData data;
        data.kind = ObservationKind::PropertyStoreSize;
        data.vftableRva = rva;
        data.hr = hr;
        data.vt = value != nullptr ? value->vt : static_cast<VARTYPE>(VT_ILLEGAL);
        data.key = key;
        data.text = pathView;
        Observe(data);
    }
    if (g_setup.serve && blank && underFixture)
    {
        TryServe(pathView, value, counters.storeServed);
    }
    RecordDuration(HookId::PropertyStoreGetValue, Ticks() - start);
    return hr;
}

class CopyScope
{
public:
    CopyScope() noexcept { ++t_copyDepth; }
    ~CopyScope() { --t_copyDepth; }
    CopyScope(const CopyScope&) = delete;
    CopyScope& operator=(const CopyScope&) = delete;
    CopyScope(CopyScope&&) = delete;
    CopyScope& operator=(CopyScope&&) = delete;
};

HRESULT __cdecl HookPrepare(void* self) noexcept
{
    const std::uint64_t start = Ticks();
    HRESULT hr = S_OK;
    {
        const CopyScope scope;
        hr = g_prepare(self);
    }
    RecordDuration(HookId::CopyPrepare, Ticks() - start);
    return hr;
}

HRESULT __cdecl HookDo(void* self) noexcept
{
    const std::uint64_t start = Ticks();
    HRESULT hr = S_OK;
    {
        const CopyScope scope;
        hr = g_do(self);
    }
    RecordDuration(HookId::CopyDo, Ticks() - start);
    return hr;
}

// Collects every other thread of this process before the transaction starts, so no
// allocation happens while some threads are suspended.
std::vector<DWORD> OtherThreadIds()
{
    std::vector<DWORD> ids;
    HANDLE snapshot = ::CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snapshot == INVALID_HANDLE_VALUE)
    {
        return ids;
    }
    const DWORD self = ::GetCurrentThreadId();
    const DWORD process = ::GetCurrentProcessId();
    THREADENTRY32 entry{};
    entry.dwSize = sizeof(entry);
    for (BOOL more = ::Thread32First(snapshot, &entry); more != FALSE;
         more = ::Thread32Next(snapshot, &entry))
    {
        if (entry.th32OwnerProcessID == process && entry.th32ThreadID != self)
        {
            ids.push_back(entry.th32ThreadID);
        }
    }
    ::CloseHandle(snapshot);
    return ids;
}

template <typename Fn>
LONG Attach(Fn& original, std::uintptr_t base, std::uint32_t rva, Fn detour) noexcept
{
    // NOLINTNEXTLINE(cppcoreguidelines-pro-type-reinterpret-cast,performance-no-int-to-ptr)
    original = reinterpret_cast<Fn>(base + rva);
    return ::DetourAttach(
        reinterpret_cast<PVOID*>(&original), // NOLINT(cppcoreguidelines-pro-type-reinterpret-cast)
        reinterpret_cast<PVOID>(detour));    // NOLINT(cppcoreguidelines-pro-type-reinterpret-cast)
}

LONG InstallHooks(HookCandidate candidate, const HookSetup& setup)
{
    g_setup = setup;
    std::vector<DWORD> ids;
    std::vector<HANDLE> threads;
    try
    {
        ids = OtherThreadIds();
        threads.reserve(ids.size());
    }
    catch (const std::bad_alloc&)
    {
        return ERROR_NOT_ENOUGH_MEMORY;
    }
    if (ids.empty())
    {
        return ERROR_INVALID_THREAD_ID;
    }
    for (const DWORD id : ids)
    {
        HANDLE thread = ::OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_SET_CONTEXT |
                                         THREAD_QUERY_LIMITED_INFORMATION,
                                     FALSE, id);
        if (thread != nullptr)
        {
            threads.push_back(thread); // Capacity reserved above: cannot allocate.
        }
    }

    LONG error = ::DetourTransactionBegin();
    if (error == NO_ERROR)
    {
        for (HANDLE thread : threads)
        {
            error = ::DetourUpdateThread(thread);
            if (error != NO_ERROR)
            {
                break;
            }
        }
    }
    if (error == NO_ERROR)
    {
        const std::uintptr_t base = setup.moduleBase;
        switch (candidate)
        {
        case HookCandidate::PropertyStore:
            error = Attach(g_storeGetValue, base, setup.rvas.cfsFolderPropertyStoreGetValue,
                           static_cast<StoreGetValueFn>(HookStoreGetValue));
            break;
        case HookCandidate::GetSize:
            error = Attach(g_getSize, base, setup.rvas.cfsFolderGetSize, static_cast<GetSizeFn>(HookGetSize));
            if (error == NO_ERROR)
            {
                error = Attach(g_prepare, base, setup.rvas.recursiveFolderOperationPrepare,
                               static_cast<CopyStepFn>(HookPrepare));
            }
            if (error == NO_ERROR)
            {
                error = Attach(g_do, base, setup.rvas.recursiveFolderOperationDo,
                               static_cast<CopyStepFn>(HookDo));
            }
            break;
        case HookCandidate::None:
            break;
        }
    }
    if (error == NO_ERROR)
    {
        error = ::DetourTransactionCommit();
    }
    else
    {
        static_cast<void>(::DetourTransactionAbort());
    }
    for (HANDLE thread : threads)
    {
        ::CloseHandle(thread);
    }
    return error;
}

} // namespace

LONG InstallCandidateHooks(HookCandidate candidate, const HookSetup& setup) noexcept
{
    if (candidate == HookCandidate::None)
    {
        return NO_ERROR;
    }
    try
    {
        return InstallHooks(candidate, setup);
    }
    catch (const std::bad_alloc&)
    {
        // Only the thread-list allocations can throw, and they happen before the
        // transaction begins, so no thread is left suspended.
        return ERROR_NOT_ENOUGH_MEMORY;
    }
}

} // namespace foldersize::spike
