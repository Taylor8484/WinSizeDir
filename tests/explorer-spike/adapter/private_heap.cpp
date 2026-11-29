// SPDX-License-Identifier: GPL-3.0-or-later
//
// Replaces operator new and delete for this DLL only (it links the static CRT, so the
// replacement does not affect Explorer or any other module).
//
// Why: Detours suspends every other thread of Explorer while a transaction is open,
// and DetourUpdateThread allocates with operator new for each thread it suspends.
// If an earlier-suspended Explorer thread held the process-heap lock, that allocation
// would deadlock Explorer. With a private heap, the only lock involved belongs to
// this DLL, and InstallCandidateHooks runs before the DLL starts any other thread.
#include <windows.h>

#include <cstddef>
#include <new>

namespace
{

HANDLE PrivateHeap() noexcept
{
    static HANDLE heap = ::HeapCreate(0, 0, 0);
    return heap;
}

void* Allocate(std::size_t size) noexcept
{
    HANDLE heap = PrivateHeap();
    return heap != nullptr ? ::HeapAlloc(heap, 0, size == 0 ? 1 : size) : nullptr;
}

void Release(void* pointer) noexcept
{
    if (pointer != nullptr)
    {
        ::HeapFree(PrivateHeap(), 0, pointer);
    }
}

} // namespace

// NOLINTBEGIN(cert-dcl54-cpp,misc-new-delete-overloads,hicpp-new-delete-operators)
void* operator new(std::size_t size)
{
    void* pointer = Allocate(size);
    if (pointer == nullptr)
    {
        throw std::bad_alloc();
    }
    return pointer;
}

void* operator new[](std::size_t size)
{
    return operator new(size);
}

void* operator new(std::size_t size, const std::nothrow_t& /*unused*/) noexcept
{
    return Allocate(size);
}

void* operator new[](std::size_t size, const std::nothrow_t& /*unused*/) noexcept
{
    return Allocate(size);
}

void operator delete(void* pointer) noexcept
{
    Release(pointer);
}

void operator delete[](void* pointer) noexcept
{
    Release(pointer);
}

void operator delete(void* pointer, std::size_t /*unused*/) noexcept
{
    Release(pointer);
}

void operator delete[](void* pointer, std::size_t /*unused*/) noexcept
{
    Release(pointer);
}

void operator delete(void* pointer, const std::nothrow_t& /*unused*/) noexcept
{
    Release(pointer);
}

void operator delete[](void* pointer, const std::nothrow_t& /*unused*/) noexcept
{
    Release(pointer);
}
// NOLINTEND(cert-dcl54-cpp,misc-new-delete-overloads,hicpp-new-delete-operators)
