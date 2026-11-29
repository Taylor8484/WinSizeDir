// SPDX-License-Identifier: GPL-3.0-or-later
#include "shell_objects.h"

#include "activation.h"
#include "clsids.h"
#include "path_key.h"
#include "resolver.h"
#include "telemetry.h"

#include <propkey.h>
#include <propsys.h>
#include <shlobj.h>
#include <shobjidl.h>

#include <array>
#include <atomic>
#include <cwchar>
#include <new>
#include <string_view>

namespace foldersize::spike
{
namespace
{

// NOLINTBEGIN(cppcoreguidelines-avoid-non-const-global-variables)
std::atomic<long> g_liveObjects{0};
std::atomic<long> g_serverLocks{0};
// NOLINTEND(cppcoreguidelines-avoid-non-const-global-variables)

// Reference counting shared by every object. Objects are created with one reference.
class RefCount
{
public:
    RefCount() noexcept { g_liveObjects.fetch_add(1, std::memory_order_relaxed); }
    ~RefCount() { g_liveObjects.fetch_sub(1, std::memory_order_relaxed); }
    RefCount(const RefCount&) = delete;
    RefCount& operator=(const RefCount&) = delete;
    RefCount(RefCount&&) = delete;
    RefCount& operator=(RefCount&&) = delete;

    ULONG Increment() noexcept { return refs_.fetch_add(1, std::memory_order_relaxed) + 1; }
    ULONG Decrement() noexcept { return refs_.fetch_sub(1, std::memory_order_acq_rel) - 1; }

private:
    std::atomic<ULONG> refs_{1};
};

using PathBuffer = std::array<wchar_t, kMaxKeyChars>;

std::size_t CopyPath(const wchar_t* source, PathBuffer& out) noexcept
{
    if (source == nullptr)
    {
        return 0;
    }
    const std::size_t chars = ::wcsnlen(source, out.size());
    if (chars >= out.size())
    {
        return 0; // Too long to key; treated as unknown.
    }
    std::wmemcpy(out.data(), source, chars);
    return chars;
}

class PropertyHandler final : public IPropertyStore,
                              public IPropertyStoreCapabilities,
                              public IInitializeWithFile,
                              public IInitializeWithItem
{
public:
    PropertyHandler() noexcept { GetCounters().handlerCreated.fetch_add(1, std::memory_order_relaxed); }
    PropertyHandler(const PropertyHandler&) = delete;
    PropertyHandler& operator=(const PropertyHandler&) = delete;
    PropertyHandler(PropertyHandler&&) = delete;
    PropertyHandler& operator=(PropertyHandler&&) = delete;

    IFACEMETHODIMP QueryInterface(REFIID iid, void** out) override
    {
        if (out == nullptr)
        {
            return E_POINTER;
        }
        if (IsEqualIID(iid, __uuidof(IUnknown)) || IsEqualIID(iid, __uuidof(IPropertyStore)))
        {
            *out = static_cast<IPropertyStore*>(this);
        }
        else if (IsEqualIID(iid, __uuidof(IPropertyStoreCapabilities)))
        {
            *out = static_cast<IPropertyStoreCapabilities*>(this);
        }
        else if (IsEqualIID(iid, __uuidof(IInitializeWithFile)))
        {
            *out = static_cast<IInitializeWithFile*>(this);
        }
        else if (IsEqualIID(iid, __uuidof(IInitializeWithItem)))
        {
            *out = static_cast<IInitializeWithItem*>(this);
        }
        else
        {
            *out = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return refs_.Increment(); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG remaining = refs_.Decrement();
        if (remaining == 0)
        {
            delete this; // NOLINT(cppcoreguidelines-owning-memory)
        }
        return remaining;
    }

    // IInitializeWithFile
    IFACEMETHODIMP Initialize(LPCWSTR filePath, DWORD /*mode*/) override { return Remember(filePath, 1); }

    // IInitializeWithItem
    IFACEMETHODIMP Initialize(IShellItem* item, DWORD /*mode*/) override
    {
        if (item == nullptr)
        {
            return E_INVALIDARG;
        }
        PWSTR name = nullptr;
        if (FAILED(item->GetDisplayName(SIGDN_FILESYSPATH, &name)))
        {
            return Remember(nullptr, 2);
        }
        const HRESULT hr = Remember(name, 2);
        ::CoTaskMemFree(name);
        return hr;
    }

    // IPropertyStore
    IFACEMETHODIMP GetCount(DWORD* count) override
    {
        if (count == nullptr)
        {
            return E_POINTER;
        }
        *count = 1;
        return S_OK;
    }
    IFACEMETHODIMP GetAt(DWORD index, PROPERTYKEY* key) override
    {
        if (key == nullptr)
        {
            return E_POINTER;
        }
        if (index != 0)
        {
            return E_INVALIDARG;
        }
        *key = PKEY_Size;
        return S_OK;
    }
    IFACEMETHODIMP GetValue(REFPROPERTYKEY key, PROPVARIANT* value) override
    {
        if (value == nullptr)
        {
            return E_POINTER;
        }
        PropVariantInit(value);
        const std::uint64_t start = Ticks();
        Counters& counters = GetCounters();
        counters.handlerGetValue.fetch_add(1, std::memory_order_relaxed);
        const std::wstring_view path(path_.data(), pathChars_);
        const bool underFixture = pathChars_ != 0 && IsUnderFixture(path);
        if (underFixture)
        {
            ObservationData data;
            data.kind = ObservationKind::HandlerGetValue;
            data.key = key;
            data.text = path;
            Observe(data);
        }
        if (IsEqualPropertyKey(key, PKEY_Size))
        {
            counters.handlerSizeRequests.fetch_add(1, std::memory_order_relaxed);
            Resolver* resolver = ActiveResolver();
            if (underFixture && resolver != nullptr && ActiveConfig().serve)
            {
                if (const auto bytes = resolver->LookupOrRequest(path))
                {
                    value->vt = VT_UI8;
                    value->uhVal.QuadPart = *bytes;
                    counters.handlerServed.fetch_add(1, std::memory_order_relaxed);
                    ObservationData data;
                    data.kind = ObservationKind::Served;
                    data.vt = VT_UI8;
                    data.value = *bytes;
                    data.text = path;
                    Observe(data);
                }
            }
        }
        RecordDuration(HookId::HandlerGetValue, Ticks() - start);
        return S_OK;
    }
    IFACEMETHODIMP SetValue(REFPROPERTYKEY /*key*/, REFPROPVARIANT /*value*/) override
    {
        return STG_E_ACCESSDENIED;
    }
    IFACEMETHODIMP Commit() override { return STG_E_ACCESSDENIED; }

    // IPropertyStoreCapabilities
    IFACEMETHODIMP IsPropertyWritable(REFPROPERTYKEY /*key*/) override { return S_FALSE; }

private:
    ~PropertyHandler() = default;

    HRESULT Remember(const wchar_t* path, std::uint64_t how) noexcept
    {
        if (initialized_)
        {
            return HRESULT_FROM_WIN32(ERROR_ALREADY_INITIALIZED);
        }
        initialized_ = true;
        pathChars_ = CopyPath(path, path_);
        GetCounters().handlerInitialized.fetch_add(1, std::memory_order_relaxed);
        const std::wstring_view view(path_.data(), pathChars_);
        if (pathChars_ != 0 && IsUnderFixture(view))
        {
            ObservationData data;
            data.kind = ObservationKind::HandlerInitialize;
            data.value = how; // 1: IInitializeWithFile, 2: IInitializeWithItem
            data.text = view;
            Observe(data);
        }
        return S_OK;
    }

    RefCount refs_;
    bool initialized_ = false;
    PathBuffer path_{};
    std::size_t pathChars_ = 0;
};

class OverlayIdentifier final : public IShellIconOverlayIdentifier
{
public:
    OverlayIdentifier() noexcept { GetCounters().overlayCreated.fetch_add(1, std::memory_order_relaxed); }
    OverlayIdentifier(const OverlayIdentifier&) = delete;
    OverlayIdentifier& operator=(const OverlayIdentifier&) = delete;
    OverlayIdentifier(OverlayIdentifier&&) = delete;
    OverlayIdentifier& operator=(OverlayIdentifier&&) = delete;

    IFACEMETHODIMP QueryInterface(REFIID iid, void** out) override
    {
        if (out == nullptr)
        {
            return E_POINTER;
        }
        if (IsEqualIID(iid, __uuidof(IUnknown)) || IsEqualIID(iid, __uuidof(IShellIconOverlayIdentifier)))
        {
            *out = static_cast<IShellIconOverlayIdentifier*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return refs_.Increment(); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG remaining = refs_.Decrement();
        if (remaining == 0)
        {
            delete this; // NOLINT(cppcoreguidelines-owning-memory)
        }
        return remaining;
    }

    // Never claims an item, so no overlay is ever drawn.
    IFACEMETHODIMP IsMemberOf(LPCWSTR /*path*/, DWORD /*attributes*/) override { return S_FALSE; }
    // No icon is offered. Whether the Shell keeps loading an identifier that fails here
    // is part of the gate 3 test.
    IFACEMETHODIMP GetOverlayInfo(LPWSTR /*iconFile*/, int /*chars*/, int* /*index*/,
                                  DWORD* /*flags*/) override
    {
        return E_FAIL;
    }
    IFACEMETHODIMP GetPriority(int* priority) override
    {
        if (priority == nullptr)
        {
            return E_POINTER;
        }
        *priority = 100; // Lowest priority.
        return S_OK;
    }

private:
    ~OverlayIdentifier() = default;
    RefCount refs_;
};

class ContextMenu final : public IShellExtInit, public IContextMenu
{
public:
    ContextMenu() noexcept { GetCounters().contextMenuCreated.fetch_add(1, std::memory_order_relaxed); }
    ContextMenu(const ContextMenu&) = delete;
    ContextMenu& operator=(const ContextMenu&) = delete;
    ContextMenu(ContextMenu&&) = delete;
    ContextMenu& operator=(ContextMenu&&) = delete;

    IFACEMETHODIMP QueryInterface(REFIID iid, void** out) override
    {
        if (out == nullptr)
        {
            return E_POINTER;
        }
        if (IsEqualIID(iid, __uuidof(IUnknown)) || IsEqualIID(iid, __uuidof(IShellExtInit)))
        {
            *out = static_cast<IShellExtInit*>(this);
        }
        else if (IsEqualIID(iid, __uuidof(IContextMenu)))
        {
            *out = static_cast<IContextMenu*>(this);
        }
        else
        {
            *out = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return refs_.Increment(); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG remaining = refs_.Decrement();
        if (remaining == 0)
        {
            delete this; // NOLINT(cppcoreguidelines-owning-memory)
        }
        return remaining;
    }

    IFACEMETHODIMP Initialize(PCIDLIST_ABSOLUTE /*folder*/, IDataObject* /*data*/, HKEY /*key*/) override
    {
        return S_OK;
    }
    // Adds no items.
    IFACEMETHODIMP QueryContextMenu(HMENU /*menu*/, UINT /*index*/, UINT /*first*/, UINT /*last*/,
                                    UINT /*flags*/) override
    {
        return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0);
    }
    IFACEMETHODIMP InvokeCommand(CMINVOKECOMMANDINFO* /*info*/) override { return E_FAIL; }
    IFACEMETHODIMP GetCommandString(UINT_PTR /*command*/, UINT /*type*/, UINT* /*reserved*/, CHAR* /*name*/,
                                    UINT /*chars*/) override
    {
        return E_NOTIMPL;
    }

private:
    ~ContextMenu() = default;
    RefCount refs_;
};

template <typename T>
class Factory final : public IClassFactory
{
public:
    Factory() noexcept = default;
    Factory(const Factory&) = delete;
    Factory& operator=(const Factory&) = delete;
    Factory(Factory&&) = delete;
    Factory& operator=(Factory&&) = delete;

    IFACEMETHODIMP QueryInterface(REFIID iid, void** out) override
    {
        if (out == nullptr)
        {
            return E_POINTER;
        }
        if (IsEqualIID(iid, __uuidof(IUnknown)) || IsEqualIID(iid, __uuidof(IClassFactory)))
        {
            *out = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return refs_.Increment(); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG remaining = refs_.Decrement();
        if (remaining == 0)
        {
            delete this; // NOLINT(cppcoreguidelines-owning-memory)
        }
        return remaining;
    }

    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID iid, void** out) override
    {
        if (out == nullptr)
        {
            return E_POINTER;
        }
        *out = nullptr;
        if (outer != nullptr)
        {
            return CLASS_E_NOAGGREGATION;
        }
        T* object = new (std::nothrow) T(); // NOLINT(cppcoreguidelines-owning-memory)
        if (object == nullptr)
        {
            return E_OUTOFMEMORY;
        }
        const HRESULT hr = object->QueryInterface(iid, out);
        object->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL lock) override
    {
        if (lock != FALSE)
        {
            g_serverLocks.fetch_add(1, std::memory_order_relaxed);
        }
        else
        {
            g_serverLocks.fetch_sub(1, std::memory_order_relaxed);
        }
        return S_OK;
    }

private:
    ~Factory() = default;
    RefCount refs_;
};

template <typename T>
HRESULT MakeFactory(REFIID iid, void** out) noexcept
{
    auto* factory = new (std::nothrow) Factory<T>(); // NOLINT(cppcoreguidelines-owning-memory)
    if (factory == nullptr)
    {
        return E_OUTOFMEMORY;
    }
    const HRESULT hr = factory->QueryInterface(iid, out);
    factory->Release();
    return hr;
}

} // namespace

HRESULT GetFactory(REFCLSID clsid, REFIID iid, void** out) noexcept
{
    if (IsEqualCLSID(clsid, kClsidPropertyHandler))
    {
        return MakeFactory<PropertyHandler>(iid, out);
    }
    if (IsEqualCLSID(clsid, kClsidOverlay))
    {
        return MakeFactory<OverlayIdentifier>(iid, out);
    }
    if (IsEqualCLSID(clsid, kClsidContextMenu))
    {
        return MakeFactory<ContextMenu>(iid, out);
    }
    return CLASS_E_CLASSNOTAVAILABLE;
}

bool HasLiveObjects() noexcept
{
    return g_liveObjects.load(std::memory_order_relaxed) > 0 ||
           g_serverLocks.load(std::memory_order_relaxed) > 0;
}

} // namespace foldersize::spike
