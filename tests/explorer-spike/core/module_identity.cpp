// SPDX-License-Identifier: GPL-3.0-or-later
#include "module_identity.h"

#include <windows.h>
#include <bcrypt.h>

#include <cstring>
#include <new>
#include <string_view>
#include <vector>

namespace foldersize::spike
{
namespace
{

// Checked a + b <= limit, without overflow.
bool RangeFits(std::size_t offset, std::size_t length, std::size_t limit) noexcept
{
    return offset <= limit && length <= limit - offset;
}

template <typename T>
bool ReadAt(std::span<const std::uint8_t> bytes, std::size_t offset, T& out) noexcept
{
    if (!RangeFits(offset, sizeof(T), bytes.size()))
    {
        return false;
    }
    std::memcpy(&out, bytes.subspan(offset, sizeof(T)).data(), sizeof(T));
    return true;
}

struct HeaderOffsets
{
    std::size_t sectionTable = 0;
    std::uint16_t sectionCount = 0;
    IMAGE_FILE_HEADER fileHeader{};
    IMAGE_OPTIONAL_HEADER64 optionalHeader{};
};

std::optional<HeaderOffsets> LocateHeaders(std::span<const std::uint8_t> image) noexcept
{
    IMAGE_DOS_HEADER dos{};
    if (!ReadAt(image, 0, dos) || dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew <= 0)
    {
        return std::nullopt;
    }
    const auto ntOffset = static_cast<std::size_t>(dos.e_lfanew);
    DWORD signature = 0;
    if (!ReadAt(image, ntOffset, signature) || signature != IMAGE_NT_SIGNATURE)
    {
        return std::nullopt;
    }
    HeaderOffsets result;
    const std::size_t fileHeaderOffset = ntOffset + sizeof(DWORD);
    if (!ReadAt(image, fileHeaderOffset, result.fileHeader))
    {
        return std::nullopt;
    }
    const std::size_t optionalOffset = fileHeaderOffset + sizeof(IMAGE_FILE_HEADER);
    if (result.fileHeader.SizeOfOptionalHeader < sizeof(IMAGE_OPTIONAL_HEADER64) ||
        !ReadAt(image, optionalOffset, result.optionalHeader) ||
        result.optionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC)
    {
        return std::nullopt;
    }
    result.sectionTable = optionalOffset + result.fileHeader.SizeOfOptionalHeader;
    result.sectionCount = result.fileHeader.NumberOfSections;
    // The whole section table must lie inside the buffer.
    if (!RangeFits(result.sectionTable,
                   static_cast<std::size_t>(result.sectionCount) * sizeof(IMAGE_SECTION_HEADER),
                   image.size()))
    {
        return std::nullopt;
    }
    return result;
}

class AlgorithmHandle
{
public:
    AlgorithmHandle() = default;
    AlgorithmHandle(const AlgorithmHandle&) = delete;
    AlgorithmHandle& operator=(const AlgorithmHandle&) = delete;
    AlgorithmHandle(AlgorithmHandle&&) = delete;
    AlgorithmHandle& operator=(AlgorithmHandle&&) = delete;
    ~AlgorithmHandle()
    {
        if (handle_ != nullptr)
        {
            ::BCryptCloseAlgorithmProvider(handle_, 0);
        }
    }
    BCRYPT_ALG_HANDLE* Put() noexcept { return &handle_; }
    [[nodiscard]] BCRYPT_ALG_HANDLE Get() const noexcept { return handle_; }

private:
    BCRYPT_ALG_HANDLE handle_ = nullptr;
};

class HashHandle
{
public:
    HashHandle() = default;
    HashHandle(const HashHandle&) = delete;
    HashHandle& operator=(const HashHandle&) = delete;
    HashHandle(HashHandle&&) = delete;
    HashHandle& operator=(HashHandle&&) = delete;
    ~HashHandle()
    {
        if (handle_ != nullptr)
        {
            ::BCryptDestroyHash(handle_);
        }
    }
    BCRYPT_HASH_HANDLE* Put() noexcept { return &handle_; }
    [[nodiscard]] BCRYPT_HASH_HANDLE Get() const noexcept { return handle_; }

private:
    BCRYPT_HASH_HANDLE handle_ = nullptr;
};

class FileHandle
{
public:
    explicit FileHandle(HANDLE handle) noexcept : handle_(handle) {}
    FileHandle(const FileHandle&) = delete;
    FileHandle& operator=(const FileHandle&) = delete;
    FileHandle(FileHandle&&) = delete;
    FileHandle& operator=(FileHandle&&) = delete;
    ~FileHandle()
    {
        if (Valid())
        {
            ::CloseHandle(handle_);
        }
    }
    [[nodiscard]] bool Valid() const noexcept
    {
        return handle_ != INVALID_HANDLE_VALUE && handle_ != nullptr;
    }
    [[nodiscard]] HANDLE Get() const noexcept { return handle_; }

private:
    HANDLE handle_;
};

bool Succeeded(NTSTATUS status) noexcept
{
    return status >= 0;
}

int HexValue(char c) noexcept
{
    if (c >= '0' && c <= '9')
    {
        return c - '0';
    }
    if (c >= 'a' && c <= 'f')
    {
        return c - 'a' + 10;
    }
    if (c >= 'A' && c <= 'F')
    {
        return c - 'A' + 10;
    }
    return -1;
}

} // namespace

std::optional<Sha256> Sha256OfBytes(std::span<const std::uint8_t> bytes) noexcept
{
    AlgorithmHandle algorithm;
    if (!Succeeded(::BCryptOpenAlgorithmProvider(algorithm.Put(), BCRYPT_SHA256_ALGORITHM, nullptr, 0)))
    {
        return std::nullopt;
    }
    HashHandle hash;
    if (!Succeeded(::BCryptCreateHash(algorithm.Get(), hash.Put(), nullptr, 0, nullptr, 0, 0)))
    {
        return std::nullopt;
    }
    constexpr std::size_t kChunk = 1U << 20U;
    std::size_t offset = 0;
    while (offset < bytes.size())
    {
        const std::size_t length = (bytes.size() - offset < kChunk) ? bytes.size() - offset : kChunk;
        // BCryptHashData takes a non-const pointer but does not modify the input.
        // NOLINTNEXTLINE(cppcoreguidelines-pro-type-const-cast)
        auto* data = const_cast<PUCHAR>(bytes.subspan(offset, length).data());
        if (!Succeeded(::BCryptHashData(hash.Get(), data, static_cast<ULONG>(length), 0)))
        {
            return std::nullopt;
        }
        offset += length;
    }
    Sha256 digest{};
    if (!Succeeded(::BCryptFinishHash(hash.Get(), digest.data(), static_cast<ULONG>(digest.size()), 0)))
    {
        return std::nullopt;
    }
    return digest;
}

std::optional<Sha256> Sha256OfFile(const wchar_t* path) noexcept
{
    if (path == nullptr)
    {
        return std::nullopt;
    }
    const FileHandle file(::CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
                                        OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN,
                                        nullptr));
    if (!file.Valid())
    {
        return std::nullopt;
    }
    AlgorithmHandle algorithm;
    if (!Succeeded(::BCryptOpenAlgorithmProvider(algorithm.Put(), BCRYPT_SHA256_ALGORITHM, nullptr, 0)))
    {
        return std::nullopt;
    }
    HashHandle hash;
    if (!Succeeded(::BCryptCreateHash(algorithm.Get(), hash.Put(), nullptr, 0, nullptr, 0, 0)))
    {
        return std::nullopt;
    }
    std::vector<std::uint8_t> buffer;
    try
    {
        buffer.resize(1U << 16U);
    }
    catch (const std::bad_alloc&)
    {
        return std::nullopt;
    }
    for (;;)
    {
        DWORD read = 0;
        if (::ReadFile(file.Get(), buffer.data(), static_cast<DWORD>(buffer.size()), &read, nullptr) == FALSE)
        {
            return std::nullopt;
        }
        if (read == 0)
        {
            break;
        }
        if (!Succeeded(::BCryptHashData(hash.Get(), buffer.data(), read, 0)))
        {
            return std::nullopt;
        }
    }
    Sha256 digest{};
    if (!Succeeded(::BCryptFinishHash(hash.Get(), digest.data(), static_cast<ULONG>(digest.size()), 0)))
    {
        return std::nullopt;
    }
    return digest;
}

std::optional<FileVersion> ParseVersionResource(std::span<const std::uint8_t> resource) noexcept
{
    // VS_VERSIONINFO: WORD wLength, WORD wValueLength, WORD wType, WCHAR szKey[16]
    // ("VS_VERSION_INFO" plus terminator), padding to a 32-bit boundary, then
    // VS_FIXEDFILEINFO. See the VS_VERSIONINFO structure in the Windows SDK docs.
    constexpr std::size_t kHeaderWords = 3;
    constexpr std::wstring_view kKey = L"VS_VERSION_INFO";
    constexpr std::size_t kKeyBytes = (kKey.size() + 1) * sizeof(wchar_t);
    constexpr std::size_t kKeyOffset = kHeaderWords * sizeof(WORD);
    constexpr std::size_t kValueOffset = (kKeyOffset + kKeyBytes + 3U) & ~static_cast<std::size_t>(3U);

    WORD totalLength = 0;
    WORD valueLength = 0;
    if (!ReadAt(resource, 0, totalLength) || !ReadAt(resource, sizeof(WORD), valueLength) ||
        totalLength > resource.size() || valueLength < sizeof(VS_FIXEDFILEINFO))
    {
        return std::nullopt;
    }
    const auto bounded = resource.first(totalLength);
    std::array<wchar_t, kKey.size() + 1> key{};
    if (!RangeFits(kKeyOffset, kKeyBytes, bounded.size()))
    {
        return std::nullopt;
    }
    std::memcpy(key.data(), bounded.subspan(kKeyOffset, kKeyBytes).data(), kKeyBytes);
    if (std::wstring_view(key.data(), kKey.size()) != kKey || key.back() != L'\0')
    {
        return std::nullopt;
    }
    VS_FIXEDFILEINFO info{};
    if (!ReadAt(bounded, kValueOffset, info) || info.dwSignature != VS_FFI_SIGNATURE)
    {
        return std::nullopt;
    }
    return FileVersion{HIWORD(info.dwFileVersionMS), LOWORD(info.dwFileVersionMS),
                       HIWORD(info.dwFileVersionLS), LOWORD(info.dwFileVersionLS)};
}

std::optional<FileVersion> ReadFileVersion(const wchar_t* path) noexcept
{
    // The version resource is read directly instead of through GetFileVersionInfoW,
    // because Windows reports a compatibility version for system binaries to callers
    // without a supportedOS manifest (observed on the development host: 6.2 instead
    // of 10.0). The gate must not depend on the host process's manifest.
    if (path == nullptr)
    {
        return std::nullopt;
    }
    HMODULE module =
        ::LoadLibraryExW(path, nullptr, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
    if (module == nullptr)
    {
        return std::nullopt;
    }
    std::optional<FileVersion> result;
    HRSRC info = ::FindResourceW(
        module, MAKEINTRESOURCEW(VS_VERSION_INFO),
        RT_VERSION); // NOLINT(cppcoreguidelines-pro-type-cstyle-cast,performance-no-int-to-ptr)
    if (info != nullptr)
    {
        const DWORD size = ::SizeofResource(module, info);
        HGLOBAL loaded = ::LoadResource(module, info);
        const void* data = (loaded != nullptr) ? ::LockResource(loaded) : nullptr;
        if (data != nullptr && size != 0)
        {
            result = ParseVersionResource(std::span(static_cast<const std::uint8_t*>(data), size));
        }
    }
    ::FreeLibrary(module);
    return result;
}

std::optional<PeImageInfo> ParsePeImageInfo(std::span<const std::uint8_t> image) noexcept
{
    const auto headers = LocateHeaders(image);
    if (!headers)
    {
        return std::nullopt;
    }
    return PeImageInfo{headers->fileHeader.Machine, headers->fileHeader.TimeDateStamp,
                       headers->optionalHeader.SizeOfImage};
}

bool IsRvaInExecutableSection(std::span<const std::uint8_t> image, std::uint32_t rva) noexcept
{
    const auto headers = LocateHeaders(image);
    if (!headers || rva == 0 || rva >= image.size() || rva >= headers->optionalHeader.SizeOfImage)
    {
        return false;
    }
    for (std::uint16_t index = 0; index < headers->sectionCount; ++index)
    {
        IMAGE_SECTION_HEADER section{};
        const std::size_t offset = headers->sectionTable + static_cast<std::size_t>(index) * sizeof(section);
        if (!ReadAt(image, offset, section))
        {
            return false;
        }
        const std::uint64_t start = section.VirtualAddress;
        const std::uint64_t extent = section.Misc.VirtualSize > section.SizeOfRawData
                                         ? section.Misc.VirtualSize
                                         : section.SizeOfRawData;
        const std::uint64_t end = start + extent; // 64-bit: cannot overflow from two 32-bit values.
        if (rva >= start && rva < end)
        {
            return (section.Characteristics & IMAGE_SCN_MEM_EXECUTE) != 0 &&
                   (section.Characteristics & IMAGE_SCN_CNT_CODE) != 0;
        }
    }
    return false;
}

const AllowListEntry* FindAllowListEntry(const ModuleIdentity& identity,
                                         std::span<const AllowListEntry> allowList) noexcept
{
    for (const AllowListEntry& entry : allowList)
    {
        if (entry.identity.version == identity.version && entry.identity.sha256 == identity.sha256 &&
            entry.identity.image == identity.image)
        {
            return &entry;
        }
    }
    return nullptr;
}

std::optional<Sha256> ParseSha256Hex(std::string_view hex) noexcept
{
    Sha256 digest{};
    if (hex.size() != digest.size() * 2)
    {
        return std::nullopt;
    }
    for (std::size_t index = 0; index < digest.size(); ++index)
    {
        // hex.size() == 2 * digest.size() was checked above, so both indices are in range.
        const std::string_view pair = hex.substr(index * 2, 2);
        const int high = HexValue(pair.front());
        const int low = HexValue(pair.back());
        if (high < 0 || low < 0)
        {
            return std::nullopt;
        }
        digest.at(index) = static_cast<std::uint8_t>((high << 4) | low);
    }
    return digest;
}

} // namespace foldersize::spike
