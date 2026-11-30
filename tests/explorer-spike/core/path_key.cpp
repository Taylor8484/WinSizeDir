// SPDX-License-Identifier: GPL-3.0-or-later
#include "path_key.h"

#include <windows.h>

#include <array>
#include <limits>
#include <utility>

namespace foldersize::spike
{

std::optional<std::size_t> NormaliseKeyInto(std::wstring_view path, wchar_t* out,
                                            std::size_t outChars) noexcept
{
    if (path.empty() || out == nullptr || outChars < kMaxKeyChars || path.size() > kMaxKeyChars)
    {
        return std::nullopt;
    }
    // Checked narrowing: kMaxKeyChars is far below INT_MAX, but keep the check explicit.
    if (path.size() > static_cast<std::size_t>(std::numeric_limits<int>::max()))
    {
        return std::nullopt;
    }
    const int sourceChars = static_cast<int>(path.size());
    // The explicit length sourceChars is passed, so no terminator is required.
    // NOLINTNEXTLINE(bugprone-suspicious-stringview-data-usage)
    const int written = ::LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_UPPERCASE, path.data(), sourceChars, out,
                                        static_cast<int>(kMaxKeyChars), nullptr, nullptr, 0);
    if (written <= 0 || std::cmp_greater(written, kMaxKeyChars))
    {
        return std::nullopt;
    }
    return static_cast<std::size_t>(written);
}

std::optional<std::wstring> NormaliseKey(std::wstring_view path)
{
    std::array<wchar_t, kMaxKeyChars> buffer{};
    const auto length = NormaliseKeyInto(path, buffer.data(), buffer.size());
    if (!length)
    {
        return std::nullopt;
    }
    return std::wstring(buffer.data(), *length);
}

} // namespace foldersize::spike
