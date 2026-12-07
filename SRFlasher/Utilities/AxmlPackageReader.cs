using System;
using System.Collections.Generic;
using System.IO;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// Reads the package name out of a compiled (binary) AndroidManifest.xml
    /// — the AXML format inside every APK. Spoofed manager builds randomize
    /// their package name (no "kernelsu" token left to match), so the APK
    /// itself is the only reliable source: parse the string pool, find the
    /// first start-element ("manifest") and take its string-valued
    /// "package" attribute.
    /// Validated against KernelSU Next v3.4.2-spoofed (→ kqvdie.zeykvw.hpbcyd).
    /// </summary>
    internal static class AxmlPackageReader
    {
        public static string ReadPackageName(string apkPath)
        {
            try
            {
                using (var zip = System.IO.Compression.ZipFile.OpenRead(apkPath))
                {
                    var entry = zip.GetEntry("AndroidManifest.xml");
                    if (entry == null) return null;
                    using (var s = entry.Open())
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        return ReadPackageName(ms.ToArray());
                    }
                }
            }
            catch { return null; }
        }

        public static string ReadPackageName(byte[] d)
        {
            try
            {
                if (d == null || d.Length < 16) return null;
                ushort fileType = BitConverter.ToUInt16(d, 0);
                if (fileType != 0x0003) return null; // RES_XML_TYPE

                // First inner chunk must be the string pool.
                ushort poolType = BitConverter.ToUInt16(d, 8);
                if (poolType != 0x0001) return null;
                int poolHdr = BitConverter.ToUInt16(d, 10);
                int poolSize = BitConverter.ToInt32(d, 12);
                int stringCount = BitConverter.ToInt32(d, 16);
                int poolFlags = BitConverter.ToInt32(d, 24);
                int stringsStart = BitConverter.ToInt32(d, 28);
                bool utf8 = (poolFlags & 0x100) != 0;

                Func<int, string> str = index =>
                {
                    if (index < 0 || index >= stringCount) return null;
                    int off = BitConverter.ToInt32(d, 8 + poolHdr + index * 4);
                    int abs = 8 + stringsStart + off;
                    if (abs >= d.Length) return null;
                    if (utf8)
                    {
                        // utf8 pool: u16 len (chars), then len bytes
                        int n = d[abs + 1] < 0x80 ? d[abs + 1] : BitConverter.ToUInt16(d, abs + 1) & 0x7FFF;
                        int skip = d[abs + 1] < 0x80 ? 2 : 3;
                        return System.Text.Encoding.UTF8.GetString(d, abs + skip, n);
                    }
                    int len = BitConverter.ToUInt16(d, abs);
                    return System.Text.Encoding.Unicode.GetString(d, abs + 2, len * 2);
                };

                // Walk chunks after the pool; first START_ELEMENT (0x0102) is <manifest>.
                int pos = 8 + poolSize;
                while (pos + 16 <= d.Length)
                {
                    ushort type = BitConverter.ToUInt16(d, pos);
                    int chunkSize = BitConverter.ToInt32(d, pos + 4);
                    if (chunkSize <= 0 || pos + chunkSize > d.Length) return null;
                    if (type == 0x0102)
                    {
                        int elemName = BitConverter.ToInt32(d, pos + 20);
                        int attrStart = BitConverter.ToUInt16(d, pos + 24);
                        int attrSize = BitConverter.ToUInt16(d, pos + 26);
                        int attrCount = BitConverter.ToUInt16(d, pos + 28);
                        for (int a = 0; a < attrCount; a++)
                        {
                            int abase = pos + 16 + attrStart + a * attrSize;
                            if (abase + 20 > d.Length) return null;
                            var attrName = str(BitConverter.ToInt32(d, abase + 4));
                            if (attrName != "package") continue;
                            byte dataType = d[abase + 15];
                            if (dataType == 3) // STRING
                                return str(BitConverter.ToInt32(d, abase + 8));
                        }
                        return null;
                    }
                    pos += chunkSize;
                }
            }
            catch { }
            return null;
        }
    }
}
