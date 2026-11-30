// SPDX-License-Identifier: GPL-3.0-or-later
//
// DLL entry points. DllMain only records the module handle: no thread creation, no
// I/O, no COM and no hook work under the loader lock. Activation starts from the
// first DllGetClassObject call, and only in the genuine Explorer process.
#include "activation.h"
#include "shell_objects.h"

#include <windows.h>

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID /*reserved*/)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        // Refuse the load outside the genuine Explorer: returning FALSE makes the
        // loader unmap the DLL at once, so it does not stay in other programs that
        // show shell file dialogs. The check reads the process image path and the
        // Windows directory (kernel32 only), which is safe under the loader lock.
        if (!foldersize::spike::IsGenuineExplorerProcess())
        {
            return FALSE;
        }
        foldersize::spike::SetSelfModule(module);
    }
    return TRUE;
}

_Check_return_ STDAPI DllGetClassObject(_In_ REFCLSID clsid, _In_ REFIID iid, _Outptr_ LPVOID FAR* out)
{
    if (out == nullptr)
    {
        return E_POINTER;
    }
    *out = nullptr;
    // Inert everywhere except the genuine Explorer: other processes that show shell UI
    // get "class not available", and the DLL can unload from them again.
    if (!foldersize::spike::IsGenuineExplorerProcess())
    {
        return CLASS_E_CLASSNOTAVAILABLE;
    }
    foldersize::spike::EnsureActivationStarted();
    return foldersize::spike::GetFactory(clsid, iid, out);
}

__control_entrypoint(DllExport) STDAPI DllCanUnloadNow()
{
    return (foldersize::spike::IsPinned() || foldersize::spike::HasLiveObjects()) ? S_FALSE : S_OK;
}
