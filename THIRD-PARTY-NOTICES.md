# Third-party notices

For every component or borrowed source file, record: name, repository, exact version or commit, licence (verified at that commit), which files use it, and its required notice text.

No third-party source code is vendored in this repository, and no code has been copied from another project.

## Microsoft Detours

- **Repository:** https://github.com/microsoft/Detours
- **Version:** release tag `v4.0.1`, commit `e4bfd6b03e50de46b47abfbd1e46b384f0c5f833` (2018-04-06)
- **Licence:** MIT. Verified in `LICENSE.md` at that commit. The source file headers carry only the copyright line "Copyright (c) Microsoft Corporation. All rights reserved." and no different licence.
- **How it is obtained:** not vendored. `tests/explorer-spike/spike.ps1 fetch-deps` clones the repository into `tests/explorer-spike/third_party/detours/` and checks out the commit above. The script refuses any other commit. That folder is ignored by Git.
- **What is built:** `tests/explorer-spike/third_party/detours-lib.vcxproj` compiles only `src/detours.cpp`, `src/disasm.cpp` and `src/modules.cpp` into a static library. `creatwth.cpp`, `image.cpp` and `uimports.cpp` are not built.
- **Where it is used:** statically linked into the Explorer spike adapter, `tests/explorer-spike/adapter/` (`foldersize-spike.dll`), which calls `DetourTransactionBegin`, `DetourUpdateThread`, `DetourAttach`, `DetourTransactionCommit` and `DetourTransactionAbort` from `hooks.cpp`. No Detours source is modified. The spike DLL is not distributed; it is built and loaded only inside the test virtual machine.
- **Purpose:** provisional hooking library for the Phase 0A Explorer spike (SPEC §3, §8; ADR-002). Its use is not decided.
- **Required notice** (from `LICENSE.md` at that commit), to accompany any distributed binary that contains it:

```
# Copyright (c) Microsoft Corporation

All rights reserved.

# MIT License

Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies
of the Software, and to permit persons to whom the Software is furnished to do
so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED *AS IS*, WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
