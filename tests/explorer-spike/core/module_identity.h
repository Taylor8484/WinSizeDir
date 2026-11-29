// SPDX-License-Identifier: GPL-3.0-or-later
//
// Module-identity gate. The adapter activates only if the windows.storage.dll that
// Explorer has loaded matches an allow-list entry on every field: file version,
// SHA-256 of the file on disk, and the PE TimeDateStamp and SizeOfImage of the image
// in memory (so a file replaced on disk after Explorer started does not match).
//
// The allow-list in this spike is a compiled-in table (adapter/allow_list.cpp) holding
// only the virtual machine's module identity. An empty table makes the adapter inert. How the product will
// obtain entries for new Windows builds (bundled offline maps or an opt-in symbol lookup) is an open
// maintainer decision (ADR-002); this table does not select either option.
#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <span>
#include <string_view>

namespace foldersize::spike
{

using Sha256 = std::array<std::uint8_t, 32>;

struct FileVersion
{
    std::uint16_t major = 0;
    std::uint16_t minor = 0;
    std::uint16_t build = 0;
    std::uint16_t revision = 0;

    friend bool operator==(const FileVersion&, const FileVersion&) = default;
};

struct PeImageInfo
{
    std::uint16_t machine = 0;
    std::uint32_t timeDateStamp = 0;
    std::uint32_t sizeOfImage = 0;

    friend bool operator==(const PeImageInfo&, const PeImageInfo&) = default;
};

struct ModuleIdentity
{
    FileVersion version;
    Sha256 sha256{};
    PeImageInfo image;
};

// Relative virtual addresses of the candidate functions for one module identity.
// Zero means "not available for this identity"; the adapter then skips that hook.
struct TargetRvas
{
    std::uint32_t cfsFolderGetSize = 0;
    std::uint32_t recursiveFolderOperationPrepare = 0;
    std::uint32_t recursiveFolderOperationDo = 0;
    std::uint32_t defCollectionItemGetValue = 0;
    std::uint32_t defCollectionGetItemProperty = 0;
    std::uint32_t cfsFolderPropertyStoreGetValue = 0;
    // Expected vftable pointer, as an RVA, at offset 0 of the object each hook receives:
    // the CFSFolder passed to _GetSize, and the `this` passed to
    // CFSFolderPropertyStore::GetValue. Zero means "not yet observed and verified
    // against the public symbols": the hook then stays observe-only. A hook
    // dereferences that object (QueryInterface) only when the pointer matches.
    std::uint32_t cfsFolderObjectVftable = 0;
    std::uint32_t propertyStoreObjectVftable = 0;
    // RVA of CFSFolder's IShellFolder2 vftable. The pointer passed to _GetSize is not
    // a COM interface pointer (run R4: its first vftable is the CAggregatedUnknown
    // one), so the hook finds the IShellFolder2 subobject by looking for this vftable
    // inside the verified object and uses only that as a COM pointer. Zero: never.
    std::uint32_t cfsFolderShellFolder2Vftable = 0;
};

struct AllowListEntry
{
    ModuleIdentity identity;
    TargetRvas rvas;
};

// SHA-256 of a file's contents, using the CNG (BCrypt) provider. Reads the file in
// bounded chunks. Returns nullopt on any error.
std::optional<Sha256> Sha256OfFile(const wchar_t* path) noexcept;

// SHA-256 of a byte range. Exposed for tests.
std::optional<Sha256> Sha256OfBytes(std::span<const std::uint8_t> bytes) noexcept;

// Fixed file version from the VS_FIXEDFILEINFO in the file's RT_VERSION resource.
// Loads the file as a data file only; no code in it runs.
std::optional<FileVersion> ReadFileVersion(const wchar_t* path) noexcept;

// Parses a VS_VERSIONINFO resource block. Every offset is bounds-checked. Exposed for tests.
std::optional<FileVersion> ParseVersionResource(std::span<const std::uint8_t> resource) noexcept;

// Parses the DOS, NT and optional headers from `image`, which must contain at least
// the headers. Every offset is bounds-checked against `image.size()`. Only PE32+
// (x64) images are accepted.
std::optional<PeImageInfo> ParsePeImageInfo(std::span<const std::uint8_t> image) noexcept;

// True if `rva` lies inside a section marked executable and inside `image`.
// `image` must cover the whole mapped image (SizeOfImage bytes).
bool IsRvaInExecutableSection(std::span<const std::uint8_t> image, std::uint32_t rva) noexcept;

// Returns the entry whose identity matches on every field, or nullptr.
const AllowListEntry* FindAllowListEntry(const ModuleIdentity& identity,
                                         std::span<const AllowListEntry> allowList) noexcept;

// Parses 64 hex digits into a digest. Exposed for the compiled-in table and tests.
std::optional<Sha256> ParseSha256Hex(std::string_view hex) noexcept;

} // namespace foldersize::spike
