// SPDX-License-Identifier: GPL-3.0-or-later
#include "allow_list.h"

#include <array>
#include <string_view>

namespace foldersize::spike
{
namespace
{

// windows.storage.dll 10.0.26100.9444 in the Hyper-V guest (FileVersionRaw; the
// FileVersion string reads 10.0.26100.9278). x64, PE TimeDateStamp 0x3511E482,
// SizeOfImage 0x8AE000, PDB {EF42E52B-BA15-CEFD-A22C-B070B2FB6988} age 1.
//
// Function RVAs come from the public PDB for this exact image and match the
// independently published symbol map for the same PDB identity. See
// docs/research/explorer-spike-notes.md, "Guest module 10.0.26100.9444". Public
// symbols give names, not verified signatures or behaviour.
//
// propertyStoreObjectVftable is the public symbol
// ??_7CFSFolderPropertyStore@@6BIPropertyStore@@@ (.rdata). It is what `this` should
// point at when GetValue is called through IPropertyStore; the hook checks it at
// runtime and changes nothing if it differs.
//
// cfsFolderObjectVftable is what run R4 observed at offset 0 of the pointer passed
// to _GetSize: 0x6EFCE8, the public symbol ??_7CFSFolder@@6BCAggregatedUnknown@@@.
// That vftable is not a COM interface, so the pointer is never called through.
// cfsFolderShellFolder2Vftable is ??_7CFSFolder@@6BIShellFolder2@@@; the hook looks
// for it inside the verified object to obtain a real interface pointer.
//
// The development host's identity is deliberately not listed.
constexpr std::string_view kGuest9444Sha256 =
    "CF4793B9E7570F1C6621515D634E2FEE115B51F6009A19E0D1A5D24CEFB55703";

AllowListEntry MakeGuest9444() noexcept
{
    AllowListEntry entry{};
    const auto digest = ParseSha256Hex(kGuest9444Sha256);
    if (!digest)
    {
        return entry; // An all-zero digest never matches a real file.
    }
    entry.identity.version = FileVersion{10, 0, 26100, 9444};
    entry.identity.sha256 = *digest;
    entry.identity.image = PeImageInfo{0x8664, 0x3511E482, 0x8AE000};
    entry.rvas.cfsFolderGetSize = 0x716A0;
    entry.rvas.recursiveFolderOperationPrepare = 0x1369A8;
    entry.rvas.recursiveFolderOperationDo = 0x136450;
    entry.rvas.defCollectionItemGetValue = 0x319C40;
    entry.rvas.defCollectionGetItemProperty = 0x12E3E4;
    entry.rvas.cfsFolderPropertyStoreGetValue = 0x9A800;
    entry.rvas.cfsFolderObjectVftable = 0x6EFCE8;
    entry.rvas.propertyStoreObjectVftable = 0x6A24C8;
    entry.rvas.cfsFolderShellFolder2Vftable = 0x6EF9E8;
    return entry;
}

} // namespace

std::span<const AllowListEntry> CompiledAllowList() noexcept
{
    static const std::array<AllowListEntry, 1> kList = {MakeGuest9444()};
    return kList;
}

} // namespace foldersize::spike
