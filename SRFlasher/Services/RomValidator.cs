using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace SRFlasher.Services
{
    /// <summary>
    /// What a package is, decided from its own contents rather than its file
    /// extension. This decides how it may be installed.
    /// </summary>
    public enum RomPackageKind
    {
        /// <summary>Nothing recognisable — no assumption is made.</summary>
        Unknown,
        /// <summary>A single boot-chain image (.img).</summary>
        BootImage,
        /// <summary>A zip carrying loose boot-chain images (boot.img, dtbo.img…).</summary>
        BootChainZip,
        /// <summary>A zip whose images live inside payload.bin (most A/B custom ROMs).</summary>
        PayloadOta,
        /// <summary>A factory image zip (android-info.txt + nested image archives).</summary>
        FactoryImage,
        /// <summary>A recovery-flashable zip (GApps, Magisk, kernel packages).</summary>
        AddOnZip,
        /// <summary>A HyperOS/MIUI fastboot package (.tar.gz).</summary>
        FastbootTgz
    }

    /// <summary>How a package has to be installed.</summary>
    public enum RomInstallMethod
    {
        /// <summary>Not decided yet (nothing selected).</summary>
        None,
        /// <summary>Partitions can be written directly over fastboot.</summary>
        FastbootFlash,
        /// <summary>The package installs itself from recovery (adb sideload).</summary>
        Sideload,
        /// <summary>Needs a method this app does not implement.</summary>
        Unsupported
    }

    /// <summary>
    /// Validates ROM files for compatibility, integrity, and format requirements.
    /// </summary>
    public class RomValidator
    {
        private readonly LoggingService _logger;

        // Supported ROM file formats. A lone .img is handled separately: it is a
        // single partition image, not a ROM, so the 50 MB floor does not apply.
        private static readonly string[] SupportedExtensions = { ".zip", ".tar.gz", ".tgz" };

        // Minimum ROM size (50 MB)
        private const long MinimumRomSize = 50 * 1024 * 1024;

        // A single boot/init_boot image is legitimately small (8-64 MB).
        private const long MinimumSingleImageSize = 512 * 1024;

        // Maximum ROM size (5 GB). Above this a ZIP is refused.
        internal const long MaximumRomSize = 5L * 1024 * 1024 * 1024;

        // A HyperOS/MIUI fastboot package (.tgz) is legitimately larger than a
        // custom ROM ZIP — up to 12 GB. Above 5 GB it is accepted with a
        // warning about the free space its extraction needs.
        internal const long MaximumFastbootPackageSize = 12L * 1024 * 1024 * 1024;

        // Partitions this app can flash, in the order the UI offers them.
        private static readonly string[] KnownPartitions = { "boot", "init_boot", "vendor_boot", "dtbo", "recovery" };

        public class ValidationResult
        {
            public bool IsValid { get; set; }
            public string[] Errors { get; set; }
            public string[] Warnings { get; set; }
            public RomFileInfo FileInfo { get; set; }

            /// <summary>Codename(s) the package declares; empty when it names none.</summary>
            public string[] DeviceIdentifiers { get; set; }

            /// <summary>Archive entry the identifiers came from, for the log.</summary>
            public string DeviceIdentifierSource { get; set; }

            /// <summary>Partitions the archive carries; empty when it names none.</summary>
            public string[] FlashablePartitions { get; set; } = new string[0];

            // ==================== What this package actually is ====================
            // The distinction that matters: a package whose images are inside a
            // payload.bin cannot be installed by writing partitions over fastboot.
            // Classifying it here stops the app from calling a boot-chain write a
            // ROM install.

            /// <summary>Package family, decided from the archive's own contents.</summary>
            public RomPackageKind Kind { get; set; } = RomPackageKind.Unknown;

            /// <summary>How this package is meant to be installed.</summary>
            public RomInstallMethod InstallMethod { get; set; } = RomInstallMethod.None;

            /// <summary>Short human name for the package family.</summary>
            public string KindDisplay { get; set; } = string.Empty;

            /// <summary>One sentence stating what installing this package writes.</summary>
            public string PlanNote { get; set; } = string.Empty;

            /// <summary>
            /// Partitions that a fastboot flash of this package may write, as the
            /// package itself declares them. Empty means "not derivable" — never
            /// fall back to the saved check boxes, which would guess.
            /// </summary>
            public string[] PlanPartitions { get; set; } = new string[0];
        }

        public class RomFileInfo
        {
            public string FileName { get; set; }
            public long FileSize { get; set; }
            public string FileExtension { get; set; }
            public DateTime CreatedDate { get; set; }
            public DateTime ModifiedDate { get; set; }
        }

        /// <summary>What the app needs to know about a ROM archive's contents.</summary>
        public class ZipFacts
        {
            public bool HasPayloadBin { get; set; }
            public string[] DeviceIdentifiers { get; set; } = new string[0];
            public string DeviceIdentifierSource { get; set; }

            /// <summary>
            /// Partitions the archive actually carries as .img files, in the
            /// order the UI lists them. Empty for payload.bin packages, whose
            /// images are inside the payload rather than in the archive.
            /// </summary>
            public string[] FlashablePartitions { get; set; } = new string[0];

            /// <summary>True for a factory image (fastboot update package).</summary>
            public bool HasAndroidInfo { get; set; }

            /// <summary>True for a recovery-flashable package (updater-script).</summary>
            public bool HasUpdaterScript { get; set; }

            /// <summary>True when the archive carries nested archives (factory images).</summary>
            public bool HasNestedArchive { get; set; }

            /// <summary>
            /// The package's own build fingerprint (metadata 'post-build='). Used
            /// to tell a package built on a DIFFERENT ROM base from one that
            /// matches what the phone already runs: stage 1 writes only
            /// vendor_boot and recovery, so the recovery runs the kernel that is
            /// already there.
            /// </summary>
            public string PostBuild { get; set; }

            public string Error { get; set; }
        }

        /// <summary>A checksum published next to the ROM file.</summary>
        public class ExpectedChecksum
        {
            public string Algorithm { get; set; }
            public string Hash { get; set; }
            public string SourcePath { get; set; }
        }

        public RomValidator()
        {
            _logger = LoggingService.Instance;
        }

        /// <summary>
        /// Structural acceptance test for a ZIP that is about to be bound to the
        /// sideload action (ADDITIONAL FILES → APPLY UPDATE.ZIP). The ROM picker
        /// refuses a tiny stub; a package added on that page used to skip every
        /// check. The 50 MB floor is applied only to packages that claim to be a
        /// payload ROM, because add-on zips (Magisk and friends) are legitimately
        /// small.
        /// </summary>
        public bool TryCheckUpdatePackage(string zipPath, out string reason)
            => TryCheckUpdatePackage(zipPath, out reason, out _);

        public bool TryCheckUpdatePackage(string zipPath, out string reason, out bool hasPayloadBin)
        {
            reason = null;
            hasPayloadBin = false;
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            {
                reason = "The file could not be found.";
                return false;
            }
            if (!Path.GetExtension(zipPath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Only .zip packages can be sideloaded.";
                return false;
            }

            try
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var archive = ZipFile.OpenRead(zipPath))
                {
                    foreach (var entry in archive.Entries)
                        names.Add((entry.FullName ?? string.Empty).Replace('\\', '/'));
                }

                // Entries are matched by PATH SUFFIX, not by an exact root
                // path: a ROM compressed as a folder (right-click > Compress
                // gives "MyRom/payload.bin") is a perfectly good package, and
                // rejecting it would be wrong. A nested ZIP alone no longer
                // counts as flashable — a ZIP holding only another ZIP installs
                // nothing, it just burns the sideload wait.
                var hasPayload = HasPackageEntry(names, "payload.bin");
                hasPayloadBin = hasPayload;
                var declaresPayload = HasPackageEntry(names, "payload_properties.txt") ||
                                      HasPackageEntry(names, "payload_metadata.bin");
                var hasUpdaterScript = HasPackageEntry(names, "META-INF/com/google/android/updater-script");
                var hasAndroidInfo = HasPackageEntry(names, "android-info.txt");

                if (declaresPayload && !hasPayload)
                {
                    reason = "This ZIP is a payload-ROM shell: it declares a payload " +
                             "(payload_properties.txt) but carries no payload.bin, so there is nothing to install.";
                    return false;
                }
                if (!hasPayload && !hasUpdaterScript && !hasAndroidInfo)
                {
                    reason = "This ZIP is not a flashable package: it has no payload.bin, no " +
                             "META-INF/com/google/android/updater-script and no android-info.txt.";
                    return false;
                }
                if (hasAndroidInfo && !hasPayload && !hasUpdaterScript)
                {
                    reason = "This is a factory fastboot image, not a recovery/sideload package. " +
                             "Extract its images and flash them from the ROM tab, or use the full .tar.gz package.";
                    return false;
                }

                var length = new FileInfo(zipPath).Length;
                if (hasPayload && length < MinimumRomSize)
                {
                    reason = $"This payload ROM is too small ({FormatFileSize(length)}) to be a real OTA. " +
                             $"Minimum required: {FormatFileSize(MinimumRomSize)}.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                reason = "The ZIP could not be read: " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Validate a ROM file comprehensively.
        /// </summary>
        public async Task<ValidationResult> ValidateAsync(string romFilePath)
        {
            var result = new ValidationResult
            {
                Errors = new string[0],
                Warnings = new string[0],
                DeviceIdentifiers = new string[0]
            };

            var errors = new List<string>();
            var warnings = new List<string>();

            _logger.Information("Starting ROM validation for {RomPath}", romFilePath);

            // Check if file exists
            if (!File.Exists(romFilePath))
            {
                errors.Add($"ROM file not found: {romFilePath}");
                _logger.Error("ROM file not found: {RomPath}", romFilePath);
                result.Errors = errors.ToArray();
                result.IsValid = false;
                return result;
            }

            try
            {
                var fileInfo = new FileInfo(romFilePath);
                result.FileInfo = new RomFileInfo
                {
                    FileName = fileInfo.Name,
                    FileSize = fileInfo.Length,
                    FileExtension = fileInfo.Extension,
                    CreatedDate = fileInfo.CreationTime,
                    ModifiedDate = fileInfo.LastWriteTime
                };

                // A single image is a first-class input (the root flow and the
                // "flash one image" path). It is not a ROM, so it gets its own
                // extension and size rules.
                var isSingleImage = fileInfo.Extension.Equals(".img", StringComparison.OrdinalIgnoreCase);

                // Validate extension
                if (!IsValidExtension(fileInfo.Extension) && !isSingleImage)
                {
                    errors.Add($"Unsupported file format: {fileInfo.Extension}. Supported formats: {string.Join(", ", SupportedExtensions)} and .img");
                    _logger.Warning("Unsupported ROM file format: {Extension}", fileInfo.Extension);
                }

                // Validate file size
                var minimumSize = isSingleImage ? MinimumSingleImageSize : MinimumRomSize;
                if (fileInfo.Length < minimumSize)
                {
                    errors.Add(isSingleImage
                        ? $"The image is too small ({FormatFileSize(fileInfo.Length)}) to be a partition image. Minimum: {FormatFileSize(minimumSize)}"
                        : $"ROM file is too small ({FormatFileSize(fileInfo.Length)}). Minimum required: {FormatFileSize(MinimumRomSize)}");
                    _logger.Warning("ROM file too small: {FileSize} bytes", fileInfo.Length);
                }

                var nameLower = fileInfo.Name.ToLowerInvariant();
                var isFastbootPackage = fileInfo.Extension.Equals(".tgz", StringComparison.OrdinalIgnoreCase) ||
                                        nameLower.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase);
                var sizeLimit = isFastbootPackage ? MaximumFastbootPackageSize : MaximumRomSize;
                if (fileInfo.Length > sizeLimit)
                {
                    errors.Add($"ROM file is too large ({FormatFileSize(fileInfo.Length)}). Maximum allowed: {FormatFileSize(sizeLimit)}");
                    _logger.Warning("ROM file too large: {FileSize} bytes", fileInfo.Length);
                }
                else if (isFastbootPackage && fileInfo.Length > MaximumRomSize)
                {
                    warnings.Add($"Large fastboot package ({FormatFileSize(fileInfo.Length)}): extraction needs about " +
                        $"{FormatFileSize(fileInfo.Length * 3)} of free space on the temp drive.");
                }

                // Check file readability
                try
                {
                    using (var stream = File.OpenRead(romFilePath))
                    {
                        var buffer = new byte[4096];
                        var bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length);
                        if (bytesRead == 0)
                        {
                            errors.Add("ROM file is empty or unreadable");
                            _logger.Error("ROM file is empty or unreadable: {RomPath}", romFilePath);
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Cannot read ROM file: {ex.Message}");
                    _logger.Error("Failed to read ROM file: {RomPath}: {Message}", romFilePath, ex.Message);
                }

                // Read what the package says about itself: whether it carries a
                // payload, and which device(s) it was built for. The device list
                // is what the compatibility gate compares against the phone.
                ZipFacts facts = null;
                if (fileInfo.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    facts = ReadZipFacts(romFilePath);
                    if (facts.Error != null)
                    {
                        warnings.Add($"Could not read ZIP contents: {facts.Error}");
                        _logger.Warning("Failed to read ZIP contents: {Message}", facts.Error);
                    }

                    if (facts.HasPayloadBin)
                    {
                        _logger.Information("ROM detected as OTA format (contains payload.bin)");
                    }

                    result.DeviceIdentifiers = facts.DeviceIdentifiers ?? new string[0];
                    result.DeviceIdentifierSource = facts.DeviceIdentifierSource;
                    result.FlashablePartitions = facts.FlashablePartitions;
                }
                else if (fileInfo.Extension.Equals(".tgz", StringComparison.OrdinalIgnoreCase) ||
                         (fileInfo.Extension.Equals(".gz", StringComparison.OrdinalIgnoreCase) &&
                          fileInfo.Name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.Information("ROM detected as HyperOS/MIUI fastboot package (tar.gz)");
                    warnings.Add("HyperOS/MIUI fastboot package: all flashable images inside will be flashed (partition selection is not used).");
                }

                // Decide what the package is and how it must be installed. This is
                // the difference between "flash the boot chain" and "install a ROM",
                // and it is what every plan sentence in the UI is built from.
                ApplyPackagePlan(result, result.FileInfo, facts, isSingleImage);

                // Extraction goes to %TEMP%, not next to the ROM file. Check the
                // drive that will actually receive the images, and refuse rather
                // than start a wipe with too little room.
                try
                {
                    var tempRoot = Path.GetPathRoot(Path.GetTempPath());
                    var drive = new DriveInfo(tempRoot);
                    // The payload plus the raw images it unpacks to: about
                    // three times the package. A .tgz is counted the same way.
                    var needed = isSingleImage ? 0 : fileInfo.Length * 3;
                    if (needed > 0 && drive.AvailableFreeSpace < needed)
                    {
                        errors.Add($"Not enough free space on {tempRoot} for extraction: " +
                            $"{FormatFileSize(drive.AvailableFreeSpace)} free, {FormatFileSize(needed)} needed. " +
                            "Free some space before you flash.");
                        _logger.Warning("Not enough temp space for ROM extraction");
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warning("Failed to check disk space: {Message}", ex.Message);
                }

                result.IsValid = errors.Count == 0;
            }
            catch (Exception ex)
            {
                errors.Add($"Validation error: {ex.Message}");
                _logger.Error("ROM validation failed: {Message}", ex.Message);
                result.IsValid = false;
            }

            result.Errors = errors.ToArray();
            result.Warnings = warnings.ToArray();

            if (result.IsValid)
            {
                _logger.Information("ROM validation passed: {FileName} ({FileSize})",
                    result.FileInfo?.FileName, FormatFileSize(result.FileInfo?.FileSize ?? 0));
            }
            else
            {
                _logger.Warning("ROM validation failed with {ErrorCount} error(s)", result.Errors.Length);
            }

            return result;
        }

        /// <summary>
        /// Read the facts this app cares about out of a ROM archive. Recovery and
        /// A/B packages declare their device in META-INF/com/android/metadata
        /// (pre-device=...), fastboot firmware packages in android-info.txt
        /// (require board=...). Anything unreadable is reported, never thrown.
        /// </summary>
        public ZipFacts ReadZipFacts(string romFilePath)
        {
            var facts = new ZipFacts();

            if (string.IsNullOrWhiteSpace(romFilePath) || !File.Exists(romFilePath))
                return facts;

            if (!romFilePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return facts;

            try
            {
                using (var archive = ZipFile.OpenRead(romFilePath))
                {
                    facts.HasPayloadBin = FindEntry(archive, "payload.bin") != null;

                    // What the package actually carries: a ROM that ships only
                    // boot and dtbo must not be flashed to five partitions.
                    facts.FlashablePartitions = ReadFlashablePartitions(archive);

                    // Family markers: a factory image declares android-info.txt and
                    // ships nested archives; a recovery package ships an updater-script.
                    var names = archive.Entries
                        .Select(e => (e.FullName ?? string.Empty).Replace('\\', '/'))
                        .ToList();

                    facts.HasAndroidInfo = names.Any(n =>
                        string.Equals(n, "android-info.txt", StringComparison.OrdinalIgnoreCase));
                    facts.HasUpdaterScript = names.Any(n =>
                        string.Equals(n, "META-INF/com/google/android/updater-script", StringComparison.OrdinalIgnoreCase));
                    facts.HasNestedArchive = names.Any(n =>
                        n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

                    var metadata = FindEntry(archive, "META-INF/com/android/metadata");
                    if (metadata != null)
                    {
                        var metadataText = ReadEntryText(metadata);
                        facts.DeviceIdentifiers = ParseMetadataDevices(metadataText);
                        facts.PostBuild = ParseMetadataValue(metadataText, "post-build=");
                        if (facts.DeviceIdentifiers.Length > 0)
                            facts.DeviceIdentifierSource = "META-INF/com/android/metadata";
                    }

                    if (facts.DeviceIdentifiers.Length == 0)
                    {
                        var androidInfo = FindEntry(archive, "android-info.txt");
                        if (androidInfo != null)
                        {
                            facts.DeviceIdentifiers = ParseAndroidInfoDevices(ReadEntryText(androidInfo));
                            if (facts.DeviceIdentifiers.Length > 0)
                                facts.DeviceIdentifierSource = "android-info.txt";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                facts.Error = ex.Message;
            }

            return facts;
        }

        /// <summary>
        /// .img files in the archive that map to a partition this app can flash,
        /// in the order the UI lists them. Names are separator-normalised first,
        /// because Windows-built archives can store nested paths with backslashes.
        /// </summary>
        private static string[] ReadFlashablePartitions(ZipArchive archive)
        {
            var present = new HashSet<string>(
                archive.Entries
                    .Select(e => (e.FullName ?? string.Empty).Replace('\\', '/'))
                    .Where(n => n.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                    .Select(n => Path.GetFileNameWithoutExtension(n).ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);

            return KnownPartitions.Where(present.Contains).ToArray();
        }

        /// <summary>
        /// Decide the package family and the installation route from the archive's
        /// own contents. Attached to the validation result so the UI and the flash
        /// pipeline work from one classification instead of guessing per surface.
        /// </summary>
        private static void ApplyPackagePlan(ValidationResult result, RomFileInfo file, ZipFacts facts,
            bool isSingleImage = false)
        {
            var ext = (file.FileExtension ?? string.Empty).ToLowerInvariant();
            var isTarGz = ext == ".tgz" ||
                (ext == ".gz" && file.FileName != null &&
                 file.FileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase));

            if (isSingleImage)
            {
                result.Kind = RomPackageKind.BootImage;
                result.InstallMethod = RomInstallMethod.FastbootFlash;
                result.KindDisplay = "Single partition image";
                result.PlanPartitions = new string[0];
                result.PlanNote = "One image file. The app reads its header and asks you to confirm the " +
                    "partition before it writes — it never picks the partition from the file name alone.";
                return;
            }

            if (isTarGz)
            {
                result.Kind = RomPackageKind.FastbootTgz;
                result.InstallMethod = RomInstallMethod.FastbootFlash;
                result.KindDisplay = "Fastboot ROM package (.tar.gz)";
                result.PlanNote = "Writes every image inside the package, including system images — a full firmware install.";
                return;
            }

            if (ext == ".tar")
            {
                result.Kind = RomPackageKind.Unknown;
                result.InstallMethod = RomInstallMethod.Unsupported;
                result.KindDisplay = "Plain .tar archive";
                result.PlanNote = "Only gzipped .tar.gz / .tgz packages can be extracted.";
                return;
            }

            if (facts == null)
            {
                result.Kind = RomPackageKind.Unknown;
                result.InstallMethod = RomInstallMethod.Unsupported;
                result.KindDisplay = "Unreadable package";
                result.PlanNote = "The archive could not be inspected.";
                return;
            }

            // A payload.bin ROM: fastboot can only write its boot-chain images, so
            // the install is two-stage — stage 1 writes the boot chain over
            // fastboot and reboots to recovery; stage 2 sideloads the package so
            // its own installer writes system, vendor and product.
            if (facts.HasPayloadBin)
            {
                result.Kind = RomPackageKind.PayloadOta;
                result.InstallMethod = RomInstallMethod.Sideload;
                result.KindDisplay = "Payload ROM package (2-stage: fastboot boot chain → recovery install)";
                result.PlanPartitions = facts.FlashablePartitions;
                result.PlanNote = "Stage 1 flashes the boot-chain images from the payload over fastboot, then " +
                    "reboots to recovery. Stage 2 sideloads this package so its own installer writes " +
                    "system, vendor and product — fastboot cannot write those.";
                return;
            }

            if (facts.HasAndroidInfo)
            {
                result.Kind = RomPackageKind.FactoryImage;
                result.InstallMethod = RomInstallMethod.Unsupported;
                result.KindDisplay = "Factory image package";
                result.PlanNote = "Factory images install with 'fastboot update', which this app does not run yet.";
                return;
            }

            if (facts.FlashablePartitions.Length > 0)
            {
                result.Kind = RomPackageKind.BootChainZip;
                result.InstallMethod = RomInstallMethod.FastbootFlash;
                result.KindDisplay = "Boot-chain package (loose images)";
                result.PlanPartitions = facts.FlashablePartitions;
                result.PlanNote = $"Writes only the partitions this package ships: {string.Join(", ", facts.FlashablePartitions)}.";
                return;
            }

            if (facts.HasUpdaterScript)
            {
                result.Kind = RomPackageKind.AddOnZip;
                result.InstallMethod = RomInstallMethod.Sideload;
                result.KindDisplay = "Recovery-flashable ZIP (add-on)";
                result.PlanNote = "Recovery-only package: it is applied from recovery, not written with fastboot.";
                return;
            }

            result.Kind = RomPackageKind.Unknown;
            result.InstallMethod = RomInstallMethod.Unsupported;
            result.KindDisplay = facts.HasNestedArchive
                ? "Archive of archives (not a flashable package)"
                : "Unrecognised package";
            result.PlanNote = "Nothing in this archive identifies it as a ROM, boot image or recovery ZIP.";
        }

        /// <summary>
        /// True when one of the package's declared codenames is the connected
        /// device. Device names are compared case-insensitively.
        /// </summary>
        public static bool MatchesDevice(string[] identifiers, string codename)
        {
            if (identifiers == null || identifiers.Length == 0 || string.IsNullOrWhiteSpace(codename))
                return false;

            var device = codename.Trim();
            return identifiers.Any(id => string.Equals(id, device, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Look for a checksum file published next to the ROM
        /// (rom.zip.sha256, rom.sha256, rom.zip.md5, …).
        /// </summary>
        public ExpectedChecksum FindExpectedChecksum(string romFilePath)
        {
            if (string.IsNullOrWhiteSpace(romFilePath) || !File.Exists(romFilePath))
                return null;

            var candidates = new[]
            {
                romFilePath + ".sha256",
                romFilePath + ".sha256sum",
                Path.ChangeExtension(romFilePath, ".sha256"),
                romFilePath + ".md5",
                Path.ChangeExtension(romFilePath, ".md5")
            };

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate))
                    continue;

                try
                {
                    // Both a bare digest and "digest  filename" are common, and a
                    // release can publish one list for several files.
                    foreach (var line in File.ReadAllLines(candidate))
                    {
                        var parts = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length == 0) continue;

                        var token = parts[0].TrimStart('*');
                        var algorithm = DetectAlgorithm(token);
                        if (algorithm == null) continue;

                        // A line that names a file only counts for that file.
                        if (parts.Length > 1)
                        {
                            var named = Path.GetFileName(parts[1].TrimStart('*').Replace('/', '\\'));
                            if (!string.Equals(named, Path.GetFileName(romFilePath), StringComparison.OrdinalIgnoreCase))
                                continue;
                        }

                        return new ExpectedChecksum
                        {
                            Algorithm = algorithm,
                            Hash = token.ToLowerInvariant(),
                            SourcePath = candidate
                        };
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warning("Could not read checksum file {Path}: {Message}", candidate, ex.Message);
                }
            }

            return null;
        }

        /// <summary>
        /// Work out the algorithm from a digest (64 hex = SHA-256, 32 hex = MD5).
        /// Returns null for anything else, including pasted junk.
        /// </summary>
        public static string DetectAlgorithm(string hash)
        {
            if (string.IsNullOrWhiteSpace(hash))
                return null;

            var value = hash.Trim();
            if (!value.All(Uri.IsHexDigit))
                return null;

            if (value.Length == 64) return "SHA256";
            if (value.Length == 32) return "MD5";
            return null;
        }

        /// <summary>
        /// Calculate SHA256 hash of a ROM file (for integrity verification).
        /// </summary>
        public Task<string> CalculateSha256Async(string filePath, Action<double> progressCallback = null)
        {
            return CalculateHashAsync(filePath, "SHA256", progressCallback);
        }

        /// <summary>
        /// Calculate a file hash with the given algorithm ("SHA256" or "MD5").
        /// </summary>
        public async Task<string> CalculateHashAsync(string filePath, string algorithm, Action<double> progressCallback = null)
        {
            try
            {
                _logger.Information("Calculating {Algorithm} hash for {FilePath}", algorithm, filePath);

                using (var hasher = CreateHasher(algorithm))
                using (var fileStream = File.OpenRead(filePath))
                {
                    var fileInfo = new FileInfo(filePath);
                    long totalBytes = fileInfo.Length;
                    long processedBytes = 0;

                    var buffer = new byte[4096 * 1024]; // 4MB buffer
                    int bytesRead;

                    while ((bytesRead = await fileStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        hasher.TransformBlock(buffer, 0, bytesRead, null, 0);
                        processedBytes += bytesRead;
                        progressCallback?.Invoke((double)processedBytes / totalBytes);
                    }

                    hasher.TransformFinalBlock(buffer, 0, 0);
                    string hashString = BitConverter.ToString(hasher.Hash).Replace("-", "").ToLowerInvariant();

                    _logger.Information("{Algorithm} calculated: {Hash} for {FilePath}", algorithm, hashString, filePath);
                    return hashString;
                }
            }
            catch (Exception ex)
            {
                _logger.Error("Failed to calculate {Algorithm} for {FilePath}: {Message}", algorithm, filePath, ex.Message);
                throw;
            }
        }

        private static HashAlgorithm CreateHasher(string algorithm)
        {
            switch ((algorithm ?? string.Empty).ToUpperInvariant())
            {
                case "MD5":
                    return MD5.Create();
                case "SHA256":
                    return SHA256.Create();
                default:
                    throw new ArgumentException($"Unsupported hash algorithm: {algorithm}", nameof(algorithm));
            }
        }

        private static ZipArchiveEntry FindEntry(ZipArchive archive, string path)
        {
            // Archives created by Windows tools can store nested names with
            // backslashes, which the ZIP spec does not allow but readers see.
            var wanted = path.Replace('\\', '/');
            foreach (var e in archive.Entries)
            {
                if (string.Equals((e.FullName ?? string.Empty).Replace('\\', '/'), wanted,
                        StringComparison.OrdinalIgnoreCase))
                    return e;
            }
            // A package wrapped in one folder ("MyRom/payload.bin") is still a
            // valid package — fall back to a suffix match before giving up.
            foreach (var e in archive.Entries)
            {
                var name = (e.FullName ?? string.Empty).Replace('\\', '/');
                if (name.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase))
                    return e;
            }
            return null;
        }

        /// <summary>True when the package carries this entry at the ZIP root or
        /// inside a wrapper folder.</summary>
        internal static bool HasPackageEntry(ISet<string> names, string entryPath)
        {
            if (names == null || string.IsNullOrEmpty(entryPath)) return false;
            var wanted = entryPath.Replace('\\', '/');
            if (names.Contains(wanted)) return true;
            foreach (var n in names)
            {
                if (n != null && n.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// A metadata file is a few hundred bytes. The entry is read up to this
        /// cap, so a malformed ZIP cannot make the app read a huge entry into
        /// memory on the selection path, before any flash.
        /// </summary>
        internal const int MaximumMetadataTextBytes = 256 * 1024;

        private static string ReadEntryText(ZipArchiveEntry entry)
        {
            if (entry == null) return string.Empty;
            using (var stream = entry.Open())
            {
                return ReadTextCapped(stream, MaximumMetadataTextBytes);
            }
        }

        /// <summary>Read at most maxBytes of UTF-8 text from a stream.</summary>
        internal static string ReadTextCapped(Stream stream, int maxBytes)
        {
            if (stream == null || maxBytes <= 0) return string.Empty;
            var buffer = new byte[8192];
            using (var memory = new MemoryStream())
            {
                var total = 0;
                while (total < maxBytes)
                {
                    var want = Math.Min(buffer.Length, maxBytes - total);
                    var read = stream.Read(buffer, 0, want);
                    if (read <= 0) break;
                    memory.Write(buffer, 0, read);
                    total += read;
                }
                return System.Text.Encoding.UTF8.GetString(memory.ToArray());
            }
        }

        /// <summary>One 'key=value' line of the OTA metadata; null when absent.</summary>
        private static string ParseMetadataValue(string text, string key)
        {
            foreach (var line in (text ?? string.Empty).Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                    return trimmed.Substring(key.Length).Trim();
            }
            return null;
        }

        private static string[] ParseMetadataDevices(string text)
        {
            foreach (var line in (text ?? string.Empty).Split('\n'))
            {
                var trimmed = line.Trim();
                // pre-device is the device installed onto; post-device applies to a
                // different device afterwards and is not what we protect against.
                if (trimmed.StartsWith("pre-device=", StringComparison.OrdinalIgnoreCase))
                    return SplitDevices(trimmed.Substring("pre-device=".Length));
            }

            return new string[0];
        }

        private static string[] ParseAndroidInfoDevices(string text)
        {
            var keys = new[] { "require board=", "board=", "require device=", "device=" };

            foreach (var line in (text ?? string.Empty).Split('\n'))
            {
                var trimmed = line.Trim();
                foreach (var key in keys)
                {
                    if (trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                    {
                        var ids = SplitDevices(trimmed.Substring(key.Length));
                        if (ids.Length > 0)
                            return ids;
                    }
                }
            }

            return new string[0];
        }

        private static string[] SplitDevices(string value)
        {
            return (value ?? string.Empty)
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(v => v.Trim())
                .Where(v => v.Length > 0 && v.Length <= 64)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        private bool IsValidExtension(string extension)
        {
            return Array.Exists(SupportedExtensions, ext => ext.Equals(extension, StringComparison.OrdinalIgnoreCase));
        }

        private string FormatFileSize(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            double len = bytes;
            int order = 0;

            while (len >= 1024 && order < sizes.Length - 1)
            {
                order++;
                len = len / 1024;
            }

            return $"{len:0.##} {sizes[order]}";
        }
    }
}
