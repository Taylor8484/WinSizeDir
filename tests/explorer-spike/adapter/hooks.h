// SPDX-License-Identifier: GPL-3.0-or-later
//
// Candidate interceptions in windows.storage.dll, installed with Microsoft Detours.
//
// UNTESTED DRAFT. The signatures below are derived from public-symbol decorated
// names only; calling convention and parameter meaning are assumptions until the
// observe-only runs in the virtual machine confirm them:
//
//   HRESULT CFSFolder::_GetSize(CFSFolder*, PCUITEMID_CHILD, const IDFOLDER*, PROPVARIANT*)   (static)
//   HRESULT CFSFolderPropertyStore::GetValue(this, REFPROPERTYKEY, PROPVARIANT*)             (virtual)
//   HRESULT CRecursiveFolderOperation::Prepare(this)
//   HRESULT CRecursiveFolderOperation::Do(this)                                                (virtual)
//
// On x64 a non-static member function receives `this` in the first integer register,
// so each is declared here as a free function taking the object pointer first.
//
// Every hook calls the original first and returns its HRESULT unchanged. It may only
// replace a successful blank result (VT_EMPTY; for the property store also VT_NULL,
// which is what it returns for folders) with VT_UI8, only for a path under
// C:\FolderSizeSpike\, only with serve=on, and only after the object's vftable
// matched the allow-listed value. The CRecursiveFolderOperation hooks only mark the
// thread so that _GetSize is left untouched inside copy operations.
#pragma once

#include "activation_guards.h"
#include "module_identity.h"

#include <windows.h>

#include <cstddef>
#include <cstdint>

namespace foldersize::spike
{

struct HookSetup
{
    std::uintptr_t moduleBase = 0;
    std::size_t moduleSize = 0;
    TargetRvas rvas{};
    bool serve = false;
};

// Installs the hooks of one candidate in a single Detours transaction, with every
// other thread of the process suspended and updated by Detours. Returns NO_ERROR,
// or the Detours error; on error nothing is attached.
LONG InstallCandidateHooks(HookCandidate candidate, const HookSetup& setup) noexcept;

} // namespace foldersize::spike
