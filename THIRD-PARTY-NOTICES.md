# Third-party notices

For every component or borrowed source file, record: name, repository, exact version or commit, licence (verified at that commit), which files use it, and its required notice text.

No third-party source code is vendored in this repository, and no code has been copied from another project. Package dependencies are listed below with exact versions. The `packages.lock.json` files pin every transitive package.

## Microsoft.Data.Sqlite and Microsoft.Data.Sqlite.Core

- **Packages:** `Microsoft.Data.Sqlite` 10.0.15 (direct, exact version), `Microsoft.Data.Sqlite.Core` 10.0.15 (transitive), from nuget.org.
- **Repository:** https://github.com/dotnet/dotnet, commit `8e0f8ed2312954727f8919d7d1c2f78b483b4ee7` (from the package's own `.nuspec`).
- **Licence:** MIT. This is the package's licence expression, and it was verified in `src/efcore/LICENSE.txt` at that commit.
- **Where it is used:** `src/FolderSize.Storage` (SQLite access, ADR-004).
- **Required notice** (from `src/efcore/LICENSE.txt` at that commit):

```
The MIT License (MIT)

Copyright (c) .NET Foundation and Contributors

All rights reserved.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## SQLitePCLRaw (bundle_e_sqlite3, core, provider.e_sqlite3, lib.e_sqlite3)

- **Packages:** `SQLitePCLRaw.bundle_e_sqlite3`, `SQLitePCLRaw.core`, `SQLitePCLRaw.provider.e_sqlite3` and `SQLitePCLRaw.lib.e_sqlite3`, all 2.1.13, transitive through `Microsoft.Data.Sqlite.Core`, from nuget.org.
- **Repository:** https://github.com/ericsink/SQLitePCL.raw.
- **Licence:** Apache-2.0. This is each package's licence expression at version 2.1.13.
- **Provenance gap.** The 2.1.13 packages name no commit, and the repository has no `v2.1.13` tag; the newest tag is `v2.1.12`, commit `ca835d21508bff43121c65081035840ac5006c4c`. `LICENSE.TXT` was read at that commit and on the default branch, and the two are identical. The packages contain no licence file of their own.
- **Licence text:** the Apache License 2.0 text as fetched at that commit is in `licenses/SQLitePCL.raw-Apache-2.0-LICENSE.TXT`.
- **NOTICE.** `NOTICE.TXT` at that commit states the copyright: "Version prior to 2.0 were labeled with the copyright owned by Zumero. In 2.0, this changed to SourceGear. There is no legal distinction, as Zumero is simply a dba name for SourceGear. And in either case, the open source license remains the same, Apache v2." It also carries the SQLite blessing below, a Microsoft Open Technologies Apache-2.0 notice, and the licences for SQLCipher and OpenSSL. The last two apply only to SQLitePCLRaw's SQLCipher bundles, which this project does not use.
- **Native code.** `SQLitePCLRaw.lib.e_sqlite3` ships the SQLite library as `runtimes/win-x64/native/e_sqlite3.dll`: SHA-256 `B7385D722C83FB52142A00477A726723745916D22A555711EE89834C1111FB2E`, 1,978,880 bytes. Its embedded SQLite source id is dated 2026-06-26 (SQLite 3.53.x). SQLite itself is in the public domain; NOTICE.TXT quotes it: "The author disclaims copyright to this source code. In place of a legal notice, here is a blessing: May you do good and not evil. May you find forgiveness for yourself and forgive others. May you share freely, never taking more than you give."
- **Where it is used:** loaded by `Microsoft.Data.Sqlite` in `src/FolderSize.Storage`.

`SQLitePCLRaw.core` also declares `System.Memory` 4.5.3 and its dependencies (MIT, .NET Foundation) for netstandard2.0. On .NET 10 the SDK prunes them because the framework provides them, and they are not in the lock file.

## System.ServiceProcess.ServiceController and System.Diagnostics.EventLog

- **Packages:** `System.ServiceProcess.ServiceController` 10.0.15 (direct, exact version), `System.Diagnostics.EventLog` 10.0.15 (transitive), from nuget.org.
- **Repository:** https://github.com/dotnet/dotnet, commit `8e0f8ed2312954727f8919d7d1c2f78b483b4ee7` (from the packages' own `.nuspec`).
- **Licence:** MIT. This is the packages' licence expression, and it was verified in `src/runtime/LICENSE.TXT` at that commit.
- **Where they are used:** `src/FolderSize.Service.Host` (running as a Windows service, ADR-003).
- **Required notice:** the same MIT text and copyright line as for Microsoft.Data.Sqlite above.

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
