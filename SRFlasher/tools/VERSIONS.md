# Bundled tool versions

These are the binaries embedded in the all-in-one `SRFlasher_AllInOne.exe`.
The app writes them to `%LOCALAPPDATA%\SRFlasher\Bundled\tools` and checks each
file against the embedded size and SHA-256 on every start.

Platform tools version: **37.0.0-14910828** (Android SDK Platform-Tools).

| File | Source | SHA-256 |
|---|---|---|
| `adb.exe` | Android SDK Platform-Tools 37.0.0 | `957e46b8615f7af5b7292a2ddabe98d2e61940c3fb2b0545756507f080613e71` |
| `fastboot.exe` | Android SDK Platform-Tools 37.0.0 | `dd55fef77ab2753b6423f37f39d91cb00ce53ab4539a2431577f07c4abcaa32a` |
| `AdbWinApi.dll` | Android SDK Platform-Tools 37.0.0 | `120bef587119c6cb926b86b9be90fdfbce38937588eae28cd91a94ce63c7b965` |
| `AdbWinUsbApi.dll` | Android SDK Platform-Tools 37.0.0 | `6ca69a2ca0e31309c087d288f058977d421ad03500e4c3e1dbd981241a069c60` |
| `payload-dumper-go.exe` | payload-dumper-go (see notices) | `cd017857a28d029e80b0830531bcc960be5bbd4b8c937b122024285197012cd7` |
| `make_f2fs.exe` | e2fsprogs 1.47 (GPL-2.0) | `01a711f897a2bba5098e166eda714d6beb162902e34f9743796f31f1c7168b9b` |
| `mke2fs.exe` | e2fsprogs 1.47 (GPL-2.0) | `555e63c35a7b4df426aebb69a09d9c30648379bd800f94d4009ccc1f0429f10b` |
| `mke2fs.conf` | e2fsprogs 1.47 (GPL-2.0) | `ad58a58dcdd24d85055814ca9cac67db89d4e67c434e96774bdce0d0a007d067` |

To check a downloaded release on Windows, compare each file with
`certutil -hashfile adb.exe SHA256`.

To update a binary: replace the file, update its hash here, and rebuild the
all-in-one exe. The app rejects an extracted file that does not match.
