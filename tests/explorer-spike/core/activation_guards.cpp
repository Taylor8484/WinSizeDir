// SPDX-License-Identifier: GPL-3.0-or-later
#include "activation_guards.h"

#include <windows.h>
#include <knownfolders.h>
#include <shlobj.h>

#include <charconv>
#include <limits>
#include <new>
#include <string>
#include <vector>

namespace foldersize::spike
{
namespace
{

bool EqualsIgnoreCase(std::wstring_view a, std::wstring_view b) noexcept
{
    if (a.size() != b.size() || a.size() > static_cast<std::size_t>(std::numeric_limits<int>::max()))
    {
        return false;
    }
    return ::CompareStringOrdinal(a.data(), static_cast<int>(a.size()), b.data(), static_cast<int>(b.size()),
                                  TRUE) == CSTR_EQUAL;
}

std::string_view Trim(std::string_view text) noexcept
{
    constexpr std::string_view kSpace = " \t\r";
    const auto first = text.find_first_not_of(kSpace);
    if (first == std::string_view::npos)
    {
        return {};
    }
    const auto last = text.find_last_not_of(kSpace);
    return text.substr(first, last - first + 1);
}

bool ParseBool(std::string_view value, bool& out) noexcept
{
    if (value == "on" || value == "true" || value == "1")
    {
        out = true;
        return true;
    }
    if (value == "off" || value == "false" || value == "0")
    {
        out = false;
        return true;
    }
    return false;
}

bool ApplySetting(std::string_view key, std::string_view value, SpikeConfig& config) noexcept
{
    if (key == "candidate")
    {
        if (value == "none")
        {
            config.candidate = HookCandidate::None;
        }
        else if (value == "property-store")
        {
            config.candidate = HookCandidate::PropertyStore;
        }
        else if (value == "get-size")
        {
            config.candidate = HookCandidate::GetSize;
        }
        else
        {
            return false;
        }
        return true;
    }
    if (key == "extract-hooks")
    {
        return ParseBool(value, config.extractHooks);
    }
    if (key == "refresh")
    {
        return ParseBool(value, config.refresh);
    }
    if (key == "serve")
    {
        return ParseBool(value, config.serve);
    }
    if (key == "backend")
    {
        if (value == "immediate")
        {
            config.backend = BackendModeSetting::Immediate;
        }
        else if (value == "delayed")
        {
            config.backend = BackendModeSetting::Delayed;
        }
        else if (value == "hung")
        {
            config.backend = BackendModeSetting::Hung;
        }
        else if (value == "disconnected")
        {
            config.backend = BackendModeSetting::Disconnected;
        }
        else
        {
            return false;
        }
        return true;
    }
    if (key == "delay-ms")
    {
        std::uint32_t parsed = 0;
        const char* first = value.data();
        const char* last =
            value.data() + value.size(); // NOLINT(cppcoreguidelines-pro-bounds-pointer-arithmetic)
        const auto [end, error] = std::from_chars(first, last, parsed);
        if (error != std::errc{} || end != last || parsed > 600'000)
        {
            return false;
        }
        config.delayMs = parsed;
        return true;
    }
    return false;
}

} // namespace

bool IsGenuineExplorerPath(std::wstring_view processImage, std::wstring_view windowsDirectory) noexcept
{
    if (processImage.empty() || windowsDirectory.empty() || windowsDirectory.back() == L'\\' ||
        windowsDirectory.back() == L'/')
    {
        return false;
    }
    constexpr std::wstring_view kSuffix = L"\\explorer.exe";
    if (processImage.size() != windowsDirectory.size() + kSuffix.size())
    {
        return false;
    }
    return EqualsIgnoreCase(processImage.substr(0, windowsDirectory.size()), windowsDirectory) &&
           EqualsIgnoreCase(processImage.substr(windowsDirectory.size()), kSuffix);
}

bool IsHyperVGuest() noexcept
{
    HKEY key = nullptr;
    const LSTATUS status =
        ::RegOpenKeyExW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Virtual Machine\\Guest\\Parameters", 0,
                        KEY_QUERY_VALUE | KEY_WOW64_64KEY, &key);
    if (status != ERROR_SUCCESS)
    {
        return false;
    }
    ::RegCloseKey(key);
    return true;
}

std::optional<SpikeConfig> ParseSpikeConfig(std::string_view text) noexcept
{
    if (text.size() > kMaxSpikeConfigBytes)
    {
        return std::nullopt;
    }
    // Skip a UTF-8 byte-order mark if present.
    constexpr std::string_view kBom = "\xEF\xBB\xBF";
    if (text.starts_with(kBom))
    {
        text.remove_prefix(kBom.size());
    }
    SpikeConfig config;
    bool sawOptIn = false;
    while (!text.empty())
    {
        const auto newline = text.find('\n');
        const std::string_view rawLine = text.substr(0, newline);
        text = (newline == std::string_view::npos) ? std::string_view{} : text.substr(newline + 1);
        const std::string_view line = Trim(rawLine);
        if (line.empty() || line.front() == '#')
        {
            continue;
        }
        const auto equals = line.find('=');
        if (equals == std::string_view::npos)
        {
            return std::nullopt;
        }
        const std::string_view key = Trim(line.substr(0, equals));
        const std::string_view value = Trim(line.substr(equals + 1));
        if (!sawOptIn)
        {
            if (key != "opt-in" || value != "folder-size-spike")
            {
                return std::nullopt;
            }
            sawOptIn = true;
            continue;
        }
        if (!ApplySetting(key, value, config))
        {
            return std::nullopt;
        }
    }
    if (!sawOptIn)
    {
        return std::nullopt;
    }
    return config;
}

std::optional<std::wstring> SpikeOptInPath()
{
    PWSTR localAppData = nullptr;
    if (FAILED(::SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_DEFAULT, nullptr, &localAppData)))
    {
        ::CoTaskMemFree(localAppData);
        return std::nullopt;
    }
    std::wstring path(localAppData);
    ::CoTaskMemFree(localAppData);
    path += L"\\FolderSizeSpike\\opt-in.txt";
    return path;
}

std::optional<SpikeConfig> ReadSpikeConfig() noexcept
{
    try
    {
        const auto path = SpikeOptInPath();
        if (!path)
        {
            return std::nullopt;
        }
        HANDLE file = ::CreateFileW(path->c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                                    FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE)
        {
            return std::nullopt;
        }
        std::vector<char> buffer(kMaxSpikeConfigBytes + 1);
        DWORD read = 0;
        const BOOL ok = ::ReadFile(file, buffer.data(), static_cast<DWORD>(buffer.size()), &read, nullptr);
        ::CloseHandle(file);
        if (ok == FALSE || read > kMaxSpikeConfigBytes)
        {
            return std::nullopt;
        }
        return ParseSpikeConfig(std::string_view(buffer.data(), read));
    }
    catch (const std::bad_alloc&)
    {
        return std::nullopt;
    }
}

} // namespace foldersize::spike
