# Third-Party Notices

SR Flasher's own source code is released under the MIT License (see `LICENSE`).
Bundled third-party tools keep their own licenses; the full Apache License 2.0
and GNU General Public License v2 texts are in `LICENSES/`.

## Bundled executables (in `SRFlasher/tools/`)

### Android platform-tools (`adb.exe`, `fastboot.exe`, `AdbWinApi.dll`, `AdbWinUsbApi.dll`)
- Source: https://developer.android.com/tools/releases/platform-tools
- Bundled version: Android SDK Platform-Tools 37.0.0-14910828 (see `SRFlasher/tools/VERSIONS.md`)
- License: **Apache License 2.0** (portions BSD / Apache 2.0)
- Full license text: [LICENSES/Apache-2.0.txt](LICENSES/Apache-2.0.txt)
- Copyright © The Android Open Source Project
- NOTICE: https://android.googlesource.com/platform/system/core/+/main/NOTICE

### e2fsprogs 1.47 (`make_f2fs.exe`, `mke2fs.exe`, `mke2fs.conf`)
- Source: https://git.kernel.org/pub/scm/fs/ext2/e2fsprogs.git
- Bundled version: e2fsprogs 1.47 (see `SRFlasher/tools/VERSIONS.md`)
- License: **GPL-2.0** (GNU General Public License, version 2)
- Full license text: [LICENSES/GPL-2.0.txt](LICENSES/GPL-2.0.txt)
- Copyright © Theodore Ts'o and e2fsprogs contributors
- The bundled files are unmodified and distributed as separate executables
  (`make_f2fs.exe`, `mke2fs.exe`) plus the separate configuration file
  `mke2fs.conf`. They are not linked into SR Flasher's own code.
- **Written offer for source:** the corresponding source code for e2fsprogs
  1.47 is available at
  https://git.kernel.org/pub/scm/fs/ext2/e2fsprogs.git. You can also request a
  copy by opening an issue at https://github.com/sreejith19931/SRFlasher/issues.

### payload-dumper-go (`payload-dumper-go.exe`)
- Source: https://github.com/ssut/payload-dumper-go
- License: **Apache License 2.0**
- Full license text: [LICENSES/Apache-2.0.txt](LICENSES/Apache-2.0.txt)
- Copyright © ssut and contributors
- Used to extract partition images from OTA `payload.bin`.

## NuGet dependencies (restored at build time)

The packages in `SRFlasher/packages.config` are restored at build time. All are
MIT-licensed; see https://licenses.nuget.org/MIT and each package's `.nuspec`
for the license and copyright notice.

- `ILRepack.Lib.MSBuild.Task` 2.0.48 — build-time only; merges the managed assemblies.
- `Microsoft.Bcl.AsyncInterfaces` 10.0.10
- `System.Buffers` 4.6.1
- `SharpCompress` 0.50.12 — archive decompression (zstd, xz, bzip2)
- `System.Memory` 4.5.5
- `System.Runtime.CompilerServices.Unsafe` 6.1.2
- `System.Threading.Channels` 10.0.10
- `System.Threading.Tasks.Extensions` 4.6.3

## Brand assets

- The SR Flasher logo, icon and UI artwork in `brand/` and `SRFlasher/Assets/`
  are original works © 2026 SR, distributed under the repository's MIT license.
- The device-manufacturer logos in `SRFlasher/Logos/` (Samsung, Xiaomi/POCO,
  OnePlus, Google, etc.) are **trademarks of their respective owners**, used here
  solely and nominatively to identify which device a brand profile applies to.
  No affiliation with or endorsement by any manufacturer is implied.
