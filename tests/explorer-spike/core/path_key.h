// SPDX-License-Identifier: GPL-3.0-or-later
//
// Cache key derivation for the Explorer spike. A key is the full filesystem path,
// upper-cased with the invariant locale so that lookups are case-insensitive.
//
// Spike assumption (untested): invariant upper-casing approximates NTFS
// case-insensitive name comparison closely enough for mock fixtures. The product
// will key by file identity, not path (see docs/spec/accounting.md).
#pragma once

#include <cstddef>
#include <optional>
#include <string>
#include <string_view>

namespace foldersize::spike
{

// Longest path, in UTF-16 code units, that the spike will key. Longer paths are
// treated as unknown so that every buffer on the hook path has a fixed bound.
inline constexpr std::size_t kMaxKeyChars = 1024;

// Writes the normalised key for `path` into `out`, which must hold kMaxKeyChars
// characters. Returns the key length, or std::nullopt if the path is empty, too
// long, or cannot be mapped. Performs no heap allocation.
std::optional<std::size_t> NormaliseKeyInto(std::wstring_view path, wchar_t* out,
                                            std::size_t outChars) noexcept;

// Convenience wrapper for code that is not on the hook path.
std::optional<std::wstring> NormaliseKey(std::wstring_view path);

} // namespace foldersize::spike
