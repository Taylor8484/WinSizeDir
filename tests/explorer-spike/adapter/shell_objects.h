// SPDX-License-Identifier: GPL-3.0-or-later
//
// The spike's three registered shell objects and their class factory.
//
// - PropertyHandler: IPropertyStore on the Directory type (route 2b). Claims only
//   System.Size. With serve=on it returns a mock size for fixture folders; otherwise
//   it returns VT_EMPTY and only records what it is asked.
// - OverlayIdentifier: IShellIconOverlayIdentifier that never claims an item. It is
//   an automatic load point only.
// - ContextMenu: IShellExtInit + IContextMenu that adds no menu items. Opening a
//   folder's context menu is the manual load action.
//
// None of them does anything unless the process is the genuine Explorer;
// DllGetClassObject refuses in every other process.
#pragma once

#include <windows.h>
#include <unknwn.h>

namespace foldersize::spike
{

// Creates the class factory for `clsid`, or returns CLASS_E_CLASSNOTAVAILABLE.
HRESULT GetFactory(REFCLSID clsid, REFIID iid, void** out) noexcept;

// Live objects and server locks, for DllCanUnloadNow.
bool HasLiveObjects() noexcept;

} // namespace foldersize::spike
