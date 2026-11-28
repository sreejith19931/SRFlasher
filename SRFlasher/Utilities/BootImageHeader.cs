using System;
using System.IO;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// Reads the Android boot-image header of a .img file and decides which
    /// partition it belongs to. The rule that makes rooting safe:
    ///
    ///   kernel_size == 0  ->  the image carries only a ramdisk — that is an
    ///                         init_boot-style image (the generic ramdisk on
    ///                         Android 13+ A/B devices; Magisk and KernelSU
    ///                         LKM patches live here)  ->  "init_boot"
    ///   kernel_size  > 0  ->  the image carries a kernel — a boot image
    ///                         (stock boot, KernelSU Next on android12- KMI
    ///                         kernels, APatch kernel patches)  ->  "boot"
    ///
    /// The header is the ground truth: manager names and KMI versions differ
    /// too much to route a patched image by its file name. Returns null when
    /// the file is not readable as an Android boot image — the caller then
    /// falls back to the (weaker) file-name guess.
    ///
    /// Pure and WPF-free so SRFlasher.Tests can exercise it directly.
    /// </summary>
    internal static class BootImageHeader
    {
        private const int HeaderBytesNeeded = 64;
        private const int KernelSizeOffset = 8;       // same offset in v0-v4 headers
        private const int MaxPlausibleKernelBytes = 128 * 1024 * 1024;

        /// <summary>
        /// "init_boot" when the image is a ramdisk-only (kernel-less) image,
        /// "boot" when it carries a kernel, null when it is not readable as
        /// an Android boot image (bad magic, too small, implausible sizes).
        /// </summary>
        public static string DetectPartition(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
                using (var fs = File.OpenRead(path))
                {
                    if (fs.Length < HeaderBytesNeeded) return null;
                    var buf = new byte[HeaderBytesNeeded];
                    if (ReadExact(fs, buf) != HeaderBytesNeeded) return null;
                    if (!HasAndroidMagic(buf)) return null;

                    var kernelSize = BitConverter.ToInt32(buf, KernelSizeOffset);
                    if (kernelSize == 0) return "init_boot";
                    if (kernelSize > 0 && kernelSize < MaxPlausibleKernelBytes) return "boot";
                    return null;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Human phrase for the confirm dialog: what the detection means.
        /// </summary>
        public static string Explain(string detected)
        {
            if (detected == "init_boot")
                return "an init_boot image (no kernel inside — the root ramdisk lives here)";
            if (detected == "boot")
                return "a boot image (carries the kernel — kernel patches live here)";
            return "unknown — the image header could not be read";
        }

        private static bool HasAndroidMagic(byte[] buf)
        {
            var magic = new[] { 'A', 'N', 'D', 'R', 'O', 'I', 'D', '!' };
            for (var i = 0; i < magic.Length; i++)
                if (buf[i] != (byte)magic[i]) return false;
            return true;
        }

        private static int ReadExact(FileStream fs, byte[] buf)
        {
            var read = 0;
            while (read < buf.Length)
            {
                var n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }
            return read;
        }
    }
}
