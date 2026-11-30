// SPDX-License-Identifier: GPL-3.0-or-later
//
// Class identifiers of the three spike shell objects. Generated for this spike only;
// they identify nothing outside the virtual machine. The registration script
// (tests/explorer-spike/vm.ps1) uses the same values.
#pragma once

#include <guiddef.h>

namespace foldersize::spike
{

// {93F6DBC0-B098-42C3-9978-0CEA4C9A3542} Property handler on the Directory type (route 2b).
inline constexpr GUID kClsidPropertyHandler = {
    0x93F6DBC0, 0xB098, 0x42C3, {0x99, 0x78, 0x0C, 0xEA, 0x4C, 0x9A, 0x35, 0x42}};

// {928501EA-2248-4F08-B683-694A930A33FF} Icon overlay identifier. Never claims an item;
// it exists only as an automatic load point at Explorer start.
inline constexpr GUID kClsidOverlay = {
    0x928501EA, 0x2248, 0x4F08, {0xB6, 0x83, 0x69, 0x4A, 0x93, 0x0A, 0x33, 0xFF}};

// {79AA509B-548A-4A34-8726-8ADB18D31DF4} Context-menu handler on Directory. Adds no
// menu items; opening a folder's context menu is the manual load action for gate 1.
inline constexpr GUID kClsidContextMenu = {
    0x79AA509B, 0x548A, 0x4A34, {0x87, 0x26, 0x8A, 0xDB, 0x18, 0xD3, 0x1D, 0xF4}};

} // namespace foldersize::spike
