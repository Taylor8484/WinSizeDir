// SPDX-License-Identifier: GPL-3.0-or-later
#include "test_framework.h"

#include "activation_guards.h"
#include "module_identity.h"

#include <windows.h>
#include <psapi.h>

#include <array>
#include <cstring>
#include <span>
#include <string>
#include <string_view>
#include <vector>

using namespace foldersize::spike;

namespace
{

std::span<const std::uint8_t> OwnImage()
{
    MODULEINFO info{};
    ::GetModuleInformation(::GetCurrentProcess(), ::GetModuleHandleW(nullptr), &info, sizeof(info));
    return {static_cast<const std::uint8_t*>(info.lpBaseOfDll), info.SizeOfImage};
}

std::uint32_t RvaOf(const void* address)
{
    const auto base = reinterpret_cast<std::uintptr_t>(
        ::GetModuleHandleW(nullptr)); // NOLINT(cppcoreguidelines-pro-type-reinterpret-cast)
    const auto target =
        reinterpret_cast<std::uintptr_t>(address); // NOLINT(cppcoreguidelines-pro-type-reinterpret-cast)
    return static_cast<std::uint32_t>(target - base);
}

int SomeCodeInThisImage()
{
    return 7;
}

const int kSomeData = 3;

} // namespace

TEST_CASE(Sha256MatchesKnownVector)
{
    // FIPS 180-2 test vector: SHA-256("abc").
    constexpr std::string_view kInput = "abc";
    const auto digest =
        Sha256OfBytes(std::span(reinterpret_cast<const std::uint8_t*>(kInput.data()),
                                kInput.size())); // NOLINT(cppcoreguidelines-pro-type-reinterpret-cast)
    const auto expected = ParseSha256Hex("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    CHECK(digest.has_value());
    CHECK(expected.has_value());
    CHECK(digest == expected);
}

TEST_CASE(Sha256OfFileMatchesSha256OfBytes)
{
    std::array<wchar_t, MAX_PATH> directory{};
    std::array<wchar_t, MAX_PATH> path{};
    CHECK(::GetTempPathW(static_cast<DWORD>(directory.size()), directory.data()) != 0);
    CHECK(::GetTempFileNameW(directory.data(), L"fsk", 0, path.data()) != 0);
    std::vector<std::uint8_t> content(200'000);
    for (std::size_t i = 0; i < content.size(); ++i)
    {
        content[i] = static_cast<std::uint8_t>(i * 31U);
    }
    HANDLE file = ::CreateFileW(path.data(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS,
                                FILE_ATTRIBUTE_TEMPORARY, nullptr);
    CHECK(file != INVALID_HANDLE_VALUE);
    DWORD written = 0;
    CHECK(::WriteFile(file, content.data(), static_cast<DWORD>(content.size()), &written, nullptr) != FALSE);
    ::CloseHandle(file);
    const auto fromFile = Sha256OfFile(path.data());
    const auto fromBytes = Sha256OfBytes(content);
    ::DeleteFileW(path.data());
    CHECK(fromFile.has_value());
    CHECK(fromFile == fromBytes);
    CHECK(!Sha256OfFile(L"C:\\this path does not exist\\x.dll").has_value());
}

TEST_CASE(ParseSha256HexRejectsMalformedInput)
{
    CHECK(!ParseSha256Hex("").has_value());
    CHECK(!ParseSha256Hex("zz7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad").has_value());
    CHECK(!ParseSha256Hex("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015a").has_value());
    CHECK(ParseSha256Hex("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD").has_value());
}

TEST_CASE(PeParserReadsOwnImage)
{
    const auto image = OwnImage();
    const auto info = ParsePeImageInfo(image);
    CHECK(info.has_value());
    if (info)
    {
        CHECK_EQ(info->machine, static_cast<std::uint16_t>(IMAGE_FILE_MACHINE_AMD64));
        CHECK_EQ(static_cast<std::size_t>(info->sizeOfImage), image.size());
    }
}

TEST_CASE(PeParserRejectsMalformedBuffers)
{
    CHECK(!ParsePeImageInfo({}).has_value());
    std::vector<std::uint8_t> tiny(10, 0);
    CHECK(!ParsePeImageInfo(tiny).has_value());

    // Copy real headers, then corrupt them one way at a time.
    const auto image = OwnImage();
    std::vector<std::uint8_t> headers(image.begin(), image.begin() + 4096);
    CHECK(ParsePeImageInfo(headers).has_value());

    auto badMagic = headers;
    badMagic[0] = 'X';
    CHECK(!ParsePeImageInfo(badMagic).has_value());

    auto hugeOffset = headers;
    const LONG farAway = 0x7FFFFFF0;
    std::memcpy(hugeOffset.data() + offsetof(IMAGE_DOS_HEADER, e_lfanew), &farAway, sizeof(farAway));
    CHECK(!ParsePeImageInfo(hugeOffset).has_value());

    auto negativeOffset = headers;
    const LONG negative = -4;
    std::memcpy(negativeOffset.data() + offsetof(IMAGE_DOS_HEADER, e_lfanew), &negative, sizeof(negative));
    CHECK(!ParsePeImageInfo(negativeOffset).has_value());

    // Truncate inside the optional header.
    LONG ntOffset = 0;
    std::memcpy(&ntOffset, headers.data() + offsetof(IMAGE_DOS_HEADER, e_lfanew), sizeof(ntOffset));
    const std::vector<std::uint8_t> truncated(headers.begin(), headers.begin() + ntOffset + 40);
    CHECK(!ParsePeImageInfo(truncated).has_value());

    // Section count far beyond the buffer.
    auto manySections = headers;
    const WORD sections = 0xFFFF;
    std::memcpy(manySections.data() + ntOffset + sizeof(DWORD) +
                    offsetof(IMAGE_FILE_HEADER, NumberOfSections),
                &sections, sizeof(sections));
    CHECK(!ParsePeImageInfo(manySections).has_value());
}

TEST_CASE(RvaCheckAcceptsCodeAndRejectsDataHeadersAndOutOfRange)
{
    const auto image = OwnImage();
    CHECK(IsRvaInExecutableSection(
        image, RvaOf(reinterpret_cast<const void*>(
                   &SomeCodeInThisImage)))); // NOLINT(cppcoreguidelines-pro-type-reinterpret-cast)
    CHECK(!IsRvaInExecutableSection(image, RvaOf(&kSomeData)));
    CHECK(!IsRvaInExecutableSection(image, 0));
    CHECK(!IsRvaInExecutableSection(image, 16)); // Inside the headers.
    CHECK(!IsRvaInExecutableSection(image, static_cast<std::uint32_t>(image.size())));
    CHECK(!IsRvaInExecutableSection(image, 0xFFFFFFFFU));
    CHECK(!IsRvaInExecutableSection({}, 0x1000));
}

TEST_CASE(AllowListRequiresEveryFieldToMatch)
{
    ModuleIdentity identity;
    identity.version = {10, 0, 26100, 10068};
    identity.sha256 = *ParseSha256Hex("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    identity.image = {IMAGE_FILE_MACHINE_AMD64, 0x12345678, 0x8C4000};

    CHECK(FindAllowListEntry(identity, {}) == nullptr); // Empty list: inert.

    std::vector<AllowListEntry> list(1);
    list[0].identity = identity;
    CHECK(FindAllowListEntry(identity, list) == list.data());

    auto other = identity;
    other.version.revision = 10069;
    CHECK(FindAllowListEntry(other, list) == nullptr);
    other = identity;
    other.sha256[31] ^= 1U;
    CHECK(FindAllowListEntry(other, list) == nullptr);
    other = identity;
    other.image.timeDateStamp ^= 1U;
    CHECK(FindAllowListEntry(other, list) == nullptr);
    other = identity;
    other.image.sizeOfImage += 0x1000;
    CHECK(FindAllowListEntry(other, list) == nullptr);
}

TEST_CASE(FileVersionOfSystemModuleIsReadable)
{
    // windows.storage.dll is read rather than kernel32.dll: Windows reports a
    // compatibility version for kernel32.dll to processes without a supportedOS
    // manifest, which would make this test depend on the test's own manifest.
    std::array<wchar_t, MAX_PATH> system{};
    CHECK(::GetSystemDirectoryW(system.data(), static_cast<UINT>(system.size())) != 0);
    for (const wchar_t* name : {L"\\windows.storage.dll", L"\\kernel32.dll"})
    {
        const std::wstring path = std::wstring(system.data()) + name;
        const auto version = ReadFileVersion(path.c_str());
        CHECK(version.has_value());
        if (version)
        {
            std::string narrow;
            for (const wchar_t* c = name; *c != L'\0';
                 ++c) // NOLINT(cppcoreguidelines-pro-bounds-pointer-arithmetic)
            {
                narrow.push_back(static_cast<char>(*c));
            }
            test::RecordNote("ReadFileVersion(" + narrow + ") = " + std::to_string(version->major) + "." +
                             std::to_string(version->minor) + "." + std::to_string(version->build) + "." +
                             std::to_string(version->revision));
        }
    }
    // Both must report the real major version even though this test executable has
    // no supportedOS manifest.
    const auto storage = ReadFileVersion((std::wstring(system.data()) + L"\\windows.storage.dll").c_str());
    CHECK(storage.has_value() && storage->major == 10);
    const auto kernel = ReadFileVersion((std::wstring(system.data()) + L"\\kernel32.dll").c_str());
    CHECK(kernel.has_value() && kernel->major == 10);
    CHECK(!ReadFileVersion(L"C:\\this path does not exist\\x.dll").has_value());
}

TEST_CASE(VersionResourceParserRejectsMalformedBlocks)
{
    CHECK(!ParseVersionResource({}).has_value());
    // A well-formed block: header, key, padding, VS_FIXEDFILEINFO.
    std::vector<std::uint8_t> block(40 + sizeof(VS_FIXEDFILEINFO), 0);
    const WORD total = static_cast<WORD>(block.size());
    const WORD valueLength = sizeof(VS_FIXEDFILEINFO);
    std::memcpy(block.data(), &total, sizeof(total));
    std::memcpy(block.data() + 2, &valueLength, sizeof(valueLength));
    constexpr std::wstring_view kKey = L"VS_VERSION_INFO";
    std::memcpy(block.data() + 6, kKey.data(), kKey.size() * sizeof(wchar_t));
    VS_FIXEDFILEINFO info{};
    info.dwSignature = VS_FFI_SIGNATURE;
    info.dwFileVersionMS = MAKELONG(0, 10);
    info.dwFileVersionLS = MAKELONG(10068, 26100);
    std::memcpy(block.data() + 40, &info, sizeof(info));
    const auto good = ParseVersionResource(block);
    CHECK(good.has_value() && good->major == 10 && good->minor == 0 && good->build == 26100 &&
          good->revision == 10068);

    auto badSignature = block;
    badSignature[40] ^= 0xFFU;
    CHECK(!ParseVersionResource(badSignature).has_value());
    auto badKey = block;
    badKey[6] = 'X';
    CHECK(!ParseVersionResource(badKey).has_value());
    auto overlong = block;
    const WORD tooLong = static_cast<WORD>(block.size() + 1);
    std::memcpy(overlong.data(), &tooLong, sizeof(tooLong));
    CHECK(!ParseVersionResource(overlong).has_value());
    const std::vector<std::uint8_t> truncated(block.begin(), block.begin() + 50);
    CHECK(!ParseVersionResource(truncated).has_value());
}

TEST_CASE(ExplorerPathGuardComparesFullPath)
{
    const std::wstring_view windows = L"C:\\Windows";
    CHECK(IsGenuineExplorerPath(L"C:\\Windows\\explorer.exe", windows));
    CHECK(IsGenuineExplorerPath(L"c:\\windows\\EXPLORER.EXE", windows));
    CHECK(!IsGenuineExplorerPath(L"C:\\Windows\\System32\\explorer.exe", windows));
    CHECK(!IsGenuineExplorerPath(L"C:\\Temp\\explorer.exe", windows));
    CHECK(!IsGenuineExplorerPath(L"C:\\Windows\\explorer.exe.bak", windows));
    CHECK(!IsGenuineExplorerPath(L"C:\\Windows\\explorerx.exe", windows));
    CHECK(!IsGenuineExplorerPath(L"C:\\Windows\\notepad.exe", windows));
    CHECK(!IsGenuineExplorerPath(L"\\\\?\\C:\\Windows\\explorer.exe", windows));
    CHECK(!IsGenuineExplorerPath(L"C:\\Windows/explorer.exe", windows));
    CHECK(!IsGenuineExplorerPath(L"C:\\Windows\\explorer.exe", L"C:\\Windows\\"));
    CHECK(!IsGenuineExplorerPath(L"", windows));
    CHECK(!IsGenuineExplorerPath(L"C:\\Windows\\explorer.exe", L""));
    CHECK(!IsGenuineExplorerPath(L"explorer.exe", windows));
}

TEST_CASE(TestProcessIsNotExplorer)
{
    // The guard must reject this very test process.
    std::wstring image(32768, L'\0');
    const DWORD length = ::GetModuleFileNameW(nullptr, image.data(), static_cast<DWORD>(image.size()));
    image.resize(length);
    std::array<wchar_t, MAX_PATH> windows{};
    const UINT windowsLength =
        ::GetSystemWindowsDirectoryW(windows.data(), static_cast<UINT>(windows.size()));
    CHECK(!IsGenuineExplorerPath(image, std::wstring_view(windows.data(), windowsLength)));
}

TEST_CASE(SpikeConfigRequiresOptInLineFirst)
{
    CHECK(!ParseSpikeConfig("").has_value());
    CHECK(!ParseSpikeConfig("candidate=get-size\n").has_value());
    CHECK(!ParseSpikeConfig("opt-in=yes\n").has_value());
    const auto minimal = ParseSpikeConfig("opt-in=folder-size-spike\n");
    CHECK(minimal.has_value());
    if (minimal)
    {
        CHECK(minimal->candidate == HookCandidate::None);
        CHECK(!minimal->extractHooks);
        CHECK(minimal->backend == BackendModeSetting::Immediate);
        CHECK(!minimal->serve);
    }
}

TEST_CASE(SpikeConfigParsesEverySetting)
{
    const auto config = ParseSpikeConfig("\xEF\xBB\xBF# comment\r\n"
                                         "opt-in = folder-size-spike\r\n"
                                         "candidate=get-size\r\n"
                                         "extract-hooks=on\r\n"
                                         "backend=delayed\r\n"
                                         "delay-ms=1500\r\n"
                                         "refresh=off\r\n"
                                         "serve=on\r\n");
    CHECK(config.has_value());
    if (config)
    {
        CHECK(config->candidate == HookCandidate::GetSize);
        CHECK(config->extractHooks);
        CHECK(config->backend == BackendModeSetting::Delayed);
        CHECK_EQ(config->delayMs, 1500U);
        CHECK(!config->refresh);
        CHECK(config->serve);
    }
    const auto store = ParseSpikeConfig("opt-in=folder-size-spike\ncandidate=property-store\nbackend=hung\n");
    CHECK(store.has_value() && store->candidate == HookCandidate::PropertyStore &&
          store->backend == BackendModeSetting::Hung);
}

TEST_CASE(SpikeConfigRejectsUnknownMalformedAndOversizedInput)
{
    CHECK(!ParseSpikeConfig("opt-in=folder-size-spike\ncandidate=inject\n").has_value());
    CHECK(!ParseSpikeConfig("opt-in=folder-size-spike\nunknown=1\n").has_value());
    CHECK(!ParseSpikeConfig("opt-in=folder-size-spike\nserve=maybe\n").has_value());
    CHECK(!ParseSpikeConfig("opt-in=folder-size-spike\nnot a setting\n").has_value());
    CHECK(!ParseSpikeConfig("opt-in=folder-size-spike\ndelay-ms=-1\n").has_value());
    CHECK(!ParseSpikeConfig("opt-in=folder-size-spike\ndelay-ms=99999999999\n").has_value());
    CHECK(!ParseSpikeConfig("opt-in=folder-size-spike\ndelay-ms=12x\n").has_value());
    std::string oversized = "opt-in=folder-size-spike\n";
    oversized.append(kMaxSpikeConfigBytes, '#');
    CHECK(!ParseSpikeConfig(oversized).has_value());
}

TEST_CASE(HyperVGuardIsReadOnlyAndReportsHost)
{
    // On the development host this must be false; inside the VM it must be true.
    // The test only records the value: it cannot know where it runs.
    test::RecordNote(std::string("IsHyperVGuest() = ") + (IsHyperVGuest() ? "true" : "false"));
}
