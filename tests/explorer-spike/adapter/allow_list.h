// SPDX-License-Identifier: GPL-3.0-or-later
#pragma once

#include "module_identity.h"

#include <span>

namespace foldersize::spike
{

// The compiled-in allow-list of windows.storage.dll identities the spike adapter may
// hook. Spike-only: it does not select a build-recognition option (ADR-002). An empty
// result means the adapter stays inert.
std::span<const AllowListEntry> CompiledAllowList() noexcept;

} // namespace foldersize::spike
