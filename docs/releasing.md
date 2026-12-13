# Releasing SR Flasher

A release is five edits and one tag. This page is the checklist.

## 1. Bump the version

The same version lives in three places. Change all three to the same string,
for example `1.3.2`:

| File | Line |
|---|---|
| `SRFlasher/Properties/AssemblyInfo.cs` | `AssemblyVersion` and `AssemblyFileVersion` |
| `SRFlasher/SRFlasher.csproj` | `<AssetVersion Condition=...>1.3.2</AssetVersion>` |
| `CHANGELOG.md` | a new `## [1.3.2] — YYYY-MM-DD` section |

`scripts/check-release.ps1` fails when they disagree. Run it first:

```bat
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/check-release.ps1
```

## 2. Run the offline gate

```bat
msbuild SRFlasher.slnx -p:Configuration=Debug -nologo
SRFlasher.Tests\bin\Debug\SRFlasher.Tests.exe
```

The last line prints the number of checks. README.md and CONTRIBUTING.md must
carry the same number; CI checks this, and so does `check-release.ps1`.

## 3. Build the release files

```bat
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build-release.ps1 -Version 1.3.2
```

This runs a Release build and prints the name, size and SHA-256 of
`SRFlasher_AllInOne.exe` and `SRFlasher_v<version>_Portable.zip`.

## 4. Check the merged exe

```bat
SRFlasher\bin\Release\SRFlasher.exe --selftest
```

It must print `SELF-TEST PASSED`. This proves the ILRepack merge and the
embedded tools before anyone downloads the file.

## 5. Tag and publish

```bat
git tag v1.3.2
git push origin v1.3.2
```

The `Release` workflow checks the tag against the assembly version, builds,
runs the gate, and attaches the exe, the zip and `SHA256SUMS.txt`.

## The exe is unsigned

There is no code-signing certificate, so the exe is **unsigned** and Windows
may show a SmartScreen warning on the first run. The release notes say this.
The SHA-256 sum in `SHA256SUMS.txt` is how a user checks the file before
running it:

```bat
certutil -hashfile SRFlasher_AllInOne.exe SHA256
```

Do not add a signing step.
