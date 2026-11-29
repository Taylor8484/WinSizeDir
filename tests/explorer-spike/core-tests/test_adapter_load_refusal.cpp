// SPDX-License-Identifier: GPL-3.0-or-later
//
// The adapter DLL must refuse to stay loaded in any process other than the genuine
// %WINDIR%\explorer.exe: its DllMain returns FALSE, so the loader unmaps it at once.
// This test process is not Explorer, so loading the built DLL here must fail.
//
// Loading it here runs only the refusal path: the C runtime start-up, then DllMain's
// process-image check, then unload. Nothing is registered and Explorer is not touched.
#include "test_framework.h"

#include <windows.h>

#include <array>
#include <string>

namespace
{

// out\x64\<Configuration>\core-tests\core-tests.exe -> out\x64\<Configuration>\adapter\foldersize-spike.dll
std::wstring BuiltAdapterPath()
{
    std::array<wchar_t, MAX_PATH> self{};
    const DWORD chars = ::GetModuleFileNameW(nullptr, self.data(), static_cast<DWORD>(self.size()));
    if (chars == 0 || chars >= self.size())
    {
        return {};
    }
    std::wstring path(self.data(), chars);
    const std::size_t exeSlash = path.find_last_of(L'\\');
    if (exeSlash == std::wstring::npos)
    {
        return {};
    }
    const std::size_t dirSlash = path.find_last_of(L'\\', exeSlash - 1);
    if (dirSlash == std::wstring::npos)
    {
        return {};
    }
    return path.substr(0, dirSlash) + L"\\adapter\\foldersize-spike.dll";
}

} // namespace

TEST_CASE(AdapterRefusesToLoadOutsideExplorer)
{
    const std::wstring path = BuiltAdapterPath();
    CHECK(!path.empty());
    // A missing DLL is a failure, not a skip: the check must not pass by accident.
    const DWORD attributes = ::GetFileAttributesW(path.c_str());
    CHECK(attributes != INVALID_FILE_ATTRIBUTES);
    if (attributes == INVALID_FILE_ATTRIBUTES)
    {
        return;
    }

    // LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | SYSTEM32: dependencies come only from the
    // DLL's own folder and System32, never from the current directory.
    HMODULE module = ::LoadLibraryExW(path.c_str(), nullptr,
                                      LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    const DWORD error = ::GetLastError();
    CHECK(module == nullptr);
    if (module != nullptr)
    {
        ::FreeLibrary(module);
        return;
    }
    // ERROR_DLL_INIT_FAILED: DllMain returned FALSE. Any other error means the DLL
    // failed for a different reason, which this test would not be measuring.
    CHECK_EQ(error, static_cast<DWORD>(ERROR_DLL_INIT_FAILED));
    // And it must not be left mapped.
    CHECK(::GetModuleHandleW(L"foldersize-spike.dll") == nullptr);
}
