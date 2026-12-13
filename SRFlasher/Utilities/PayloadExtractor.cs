using System;
using System.Collections.Generic;
using System.IO;

namespace SRFlasher.Utilities
{
    /// <summary>
    /// Reads a single partition image (e.g. init_boot) out of an Android OTA
    /// payload.bin — the file inside every ROM zip. Hand-rolled protobuf
    /// parsing of the DeltaArchiveManifest; the only binary dependency is
    /// ZstdSharp (MIT) for zstd-compressed blocks, the standard compression
    /// on Android 13+ payloads.
    /// Format reference: update_engine/update_metadata.proto (AOSP) —
    /// magic "CrAU", uint64 BE format version, uint64 BE manifest size,
    /// [uint32 BE metadata signature size for v2+], manifest, blobs.
    /// InstallOperation types: REPLACE=0, ZERO=6, DISCARD=7, REPLACE_XZ=8,
    /// REPLACE_ZSTD=14 (minor version 10+). Data offsets are absolute in
    /// the payload file for minor version 4+, relative to the blob section
    /// before that.
    /// </summary>
    internal static class PayloadExtractor
    {
        private const int OpReplace = 0;
        private const int OpReplaceBz = 1;
        private const int OpZero = 6;
        private const int OpDiscard = 7;
        private const int OpReplaceXz = 8;
        private const int OpReplaceZstd = 14;

        /// <summary>Finds payload.bin inside a package ZIP — at the root or
        /// inside a wrapper folder ("MyRom/payload.bin", which right-click
        /// Compress produces). Null when the package carries none.</summary>
        public static System.IO.Compression.ZipArchiveEntry FindPayloadEntry(
            System.IO.Compression.ZipArchive archive)
        {
            if (archive == null) return null;
            var exact = archive.GetEntry("payload.bin");
            if (exact != null) return exact;
            foreach (var e in archive.Entries)
            {
                var name = (e.FullName ?? string.Empty).Replace('\\', '/');
                if (name.EndsWith("/payload.bin", StringComparison.OrdinalIgnoreCase))
                    return e;
            }
            return null;
        }

        /// <summary>Parsed install operation.</summary>
        private sealed class Op
        {
            public int Type;
            public ulong DataOffset;
            public ulong DataLength;
            public List<Tuple<ulong, ulong>> DstExtents; // (start_block, num_blocks)
        }

        /// <summary>Extracts <paramref name="partitionName"/> (e.g. "init_boot")
        /// from payload.bin into targetPath. Returns true on success; on
        /// failure explains in plain language via the log action.</summary>
        public static bool TryExtract(string payloadPath, string partitionName, string targetPath, Action<string> log)
        {
            try
            {
                using (var fs = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var r = new BinaryReader(fs))
                {
                    // ---- header ----
                    var magic = r.ReadBytes(4);
                    if (magic.Length != 4 || magic[0] != 'C' || magic[1] != 'r' || magic[2] != 'A' || magic[3] != 'U')
                    {
                        log("The ROM zip's payload.bin does not look like an Android OTA payload (bad magic).");
                        return false;
                    }
                    var version = ReadUInt64BE(r);
                    var manifestSize = ReadUInt64BE(r);
                    var metadataSigSize = version >= 2 ? ReadUInt32BE(r) : 0u;
                    var manifest = r.ReadBytes((int)manifestSize);
                    if (manifest.Length != (int)manifestSize)
                    {
                        log("The ROM zip's payload.bin is truncated — the download was probably incomplete.");
                        return false;
                    }
                    var blobStart = 4 + 8 + 8 + (version >= 2 ? 4 : 0) + (long)manifestSize + metadataSigSize;

                    // ---- manifest (hand-rolled protobuf) ----
                    ulong blockSize = 4096, minor = 0;
                    var partitionOps = new List<Op>();
                    var pos = 0;
                    while (pos < manifest.Length)
                    {
                        ulong tag;
                        if (!ReadVarint(manifest, ref pos, out tag)) break;
                        var field = (int)(tag >> 3);
                        if (field == 3 && (tag & 7) == 0) { ReadVarint(manifest, ref pos, out blockSize); continue; }
                        if (field == 12 && (tag & 7) == 0) { ReadVarint(manifest, ref pos, out minor); continue; }
                        if (field == 13 && (tag & 7) == 2)
                        {
                            ulong len;
                            ReadVarint(manifest, ref pos, out len);
                            var end = pos + (int)len;
                            ParsePartition(manifest, ref pos, end, partitionName, partitionOps);
                            pos = end;
                            continue;
                        }
                        if (!SkipField(manifest, ref pos, tag))
                        {
                            log("The ROM zip's payload.bin could not be parsed (bad manifest field).");
                            return false;
                        }
                    }

                    if (partitionOps.Count == 0)
                    {
                        log("The ROM zip's payload does not contain a '" + partitionName + "' partition.");
                        return false;
                    }

                    // ---- data blobs ----
                    long written = 0;
                    using (var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        foreach (var op in partitionOps)
                        {
                            var dstBytes = DstBytesOf(op, blockSize);
                            if (op.Type == OpZero || op.Type == OpDiscard)
                            {
                                WriteZeros(outFs, dstBytes);
                                written += (long)dstBytes;
                                continue;
                            }
                            if (op.Type != OpReplace && op.Type != OpReplaceZstd && op.Type != OpReplaceXz && op.Type != OpReplaceBz)
                            {
                                log("This ROM's payload stores " + partitionName + " in a format the app cannot unpack " +
                                    "(operation type " + op.Type + " — a delta format). Use a payload dumper tool for this ROM.");
                                return false;
                            }

                            var dataBase = minor >= 4 ? 0 : blobStart;
                            fs.Seek(dataBase + (long)op.DataOffset, SeekOrigin.Begin);
                            var raw = r.ReadBytes((int)op.DataLength);
                            var data = new byte[dstBytes];
                            if (op.Type == OpReplaceZstd)
                            {
                                var got = 0;
                                try
                                {
                                    // One decompressor library, not two: SharpCompress
                                    // 0.48 and ZstdSharp each carry the same
                                    // System.Numerics.BitOperations shim, and ILRepack
                                    // cannot merge two copies of one type.
                                    using (var zstd = new SharpCompress.Compressors.ZStandard.DecompressionStream(
                                               new MemoryStream(raw)))
                                    {
                                        int n;
                                        while (got < (int)dstBytes &&
                                               (n = zstd.Read(data, got, (int)dstBytes - got)) > 0)
                                            got += n;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    log("The ROM zip's payload.bin uses zstd compression that could not be decoded: " + ex.Message);
                                    return false;
                                }
                                // A short zstd stream used to be zero-filled and
                                // flashed as a valid image. Refuse it instead.
                                if (got < (long)dstBytes)
                                {
                                    log("The ROM zip's payload.bin produced a short image for " + partitionName +
                                        " — refusing to write a corrupt image.");
                                    return false;
                                }
                            }
                            else if (op.Type == OpReplaceBz)
                            {
                                long got = 0;
                                try
                                {
                                    // SharpCompress 0.44 moved the constructor to a
                                    // static Create(stream, mode, concatenated, leaveOpen).
                                    using (var bz = SharpCompress.Compressors.BZip2.BZip2Stream.Create(
                                        new MemoryStream(raw), SharpCompress.Compressors.CompressionMode.Decompress, false))
                                    {
                                        int n;
                                        while (got < (long)dstBytes &&
                                               (n = bz.Read(data, (int)got, (int)((long)dstBytes - got))) > 0)
                                            got += n;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    log("The ROM zip's payload.bin uses bzip2 compression that could not be decoded: " + ex.Message);
                                    return false;
                                }
                                if (got < (long)dstBytes)
                                {
                                    log("The ROM zip's payload.bin produced a short image for " + partitionName +
                                        " — refusing to write a corrupt image.");
                                    return false;
                                }
                            }
                            else if (op.Type == OpReplaceXz)
                            {
                                long got = 0;
                                try
                                {
                                    using (var xz = new SharpCompress.Compressors.Xz.XZStream(new MemoryStream(raw)))
                                    {
                                        int n;
                                        while (got < (long)dstBytes &&
                                               (n = xz.Read(data, (int)got, (int)((long)dstBytes - got))) > 0)
                                            got += n;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    log("The ROM zip's payload.bin uses xz compression that could not be decoded: " + ex.Message);
                                    return false;
                                }
                                if (got < (long)dstBytes)
                                {
                                    log("The ROM zip's payload.bin produced a short image for " + partitionName +
                                        " — refusing to write a corrupt image.");
                                    return false;
                                }
                            }
                            else
                            {
                                if ((ulong)raw.Length != dstBytes)
                                {
                                    log("The ROM zip's payload.bin produced " + raw.Length + " bytes for " + partitionName +
                                        " but " + dstBytes + " were expected — refusing to write a corrupt image.");
                                    return false;
                                }
                                Array.Copy(raw, data, raw.Length);
                            }

                            // Write the operation's data into its destination extents.
                            long dataPos = 0;
                            foreach (var ext in op.DstExtents)
                            {
                                var chunk = (long)(ext.Item2 * blockSize);
                                if (dataPos + chunk > data.Length) chunk = data.Length - dataPos;
                                if (chunk > 0)
                                {
                                    outFs.Seek((long)(ext.Item1 * blockSize), SeekOrigin.Begin);
                                    outFs.Write(data, (int)dataPos, (int)chunk);
                                    dataPos += chunk;
                                }
                            }
                            written += (long)dstBytes;
                        }
                        outFs.SetLength(written);
                    }

                    log("[Payload] Extracted " + partitionName + " from the ROM zip (" +
                        (new FileInfo(targetPath).Length / 1024) + " KB).");
                    return true;
                }
            }
            catch (Exception ex)
            {
                log("Payload extraction failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>Parses one PartitionUpdate message; when its name matches,
        /// its install operations are appended to the sink.</summary>
        private static void ParsePartition(byte[] m, ref int pos, int end, string want, List<Op> sink)
        {
            string name = null;
            var ops = new List<Op>();
            while (pos < end)
            {
                ulong tag;
                if (!ReadVarint(m, ref pos, out tag)) break;
                var field = (int)(tag >> 3);
                var wt = tag & 7;
                if (field == 1 && wt == 2)
                {
                    ulong len;
                    ReadVarint(m, ref pos, out len);
                    name = System.Text.Encoding.UTF8.GetString(m, pos, (int)len);
                    pos += (int)len;
                }
                else if (field == 8 && wt == 2)
                {
                    ulong len;
                    ReadVarint(m, ref pos, out len);
                    var opEnd = pos + (int)len;
                    var p2 = pos;
                    var op = ParseOperation(m, ref p2, opEnd);
                    if (op != null) ops.Add(op);
                    pos = opEnd;
                }
                else if (!SkipField(m, ref pos, tag)) break;
            }
            if (string.Equals(name, want, StringComparison.OrdinalIgnoreCase))
                sink.AddRange(ops);
        }

        private static Op ParseOperation(byte[] m, ref int pos, int end)
        {
            var op = new Op { DstExtents = new List<Tuple<ulong, ulong>>() };
            while (pos < end)
            {
                ulong tag;
                if (!ReadVarint(m, ref pos, out tag)) break;
                var field = (int)(tag >> 3);
                var wt = tag & 7;
                if (field == 1 && wt == 0) { ulong v; ReadVarint(m, ref pos, out v); op.Type = (int)v; }
                else if (field == 2 && wt == 0) { ulong v; ReadVarint(m, ref pos, out v); op.DataOffset = v; }
                else if (field == 3 && wt == 0) { ulong v; ReadVarint(m, ref pos, out v); op.DataLength = v; }
                else if (field == 6 && wt == 2)
                {
                    ulong len;
                    ReadVarint(m, ref pos, out len);
                    var extEnd = pos + (int)len;
                    var p2 = pos;
                    ulong start = 0, count = 0;
                    while (p2 < extEnd)
                    {
                        ulong t2;
                        if (!ReadVarint(m, ref p2, out t2)) break;
                        var f2 = (int)(t2 >> 3);
                        if (f2 == 1 && (t2 & 7) == 0) ReadVarint(m, ref p2, out start);
                        else if (f2 == 2 && (t2 & 7) == 0) { ReadVarint(m, ref p2, out count); op.DstExtents.Add(Tuple.Create(start, count)); }
                        else if (!SkipField(m, ref p2, t2)) break;
                    }
                    pos = extEnd;
                }
                else if (!SkipField(m, ref pos, tag)) break;
            }
            return op;
        }

        private static ulong DstBytesOf(Op o, ulong blockSize)
        {
            ulong total = 0;
            foreach (var e in o.DstExtents) total += e.Item2 * blockSize;
            return total;
        }

        private static void WriteZeros(FileStream fs, ulong count)
        {
            var zeros = new byte[64 * 1024];
            var remaining = (long)count;
            while (remaining > 0)
            {
                var n = (int)Math.Min(remaining, zeros.Length);
                fs.Write(zeros, 0, n);
                remaining -= n;
            }
        }

        private static bool ReadVarint(byte[] b, ref int pos, out ulong value)
        {
            value = 0;
            var shift = 0;
            while (pos < b.Length)
            {
                var byte_ = b[pos++];
                value |= (ulong)(byte_ & 0x7F) << shift;
                if ((byte_ & 0x80) == 0) return true;
                shift += 7;
                if (shift > 63) return false;
            }
            return false;
        }

        private static bool SkipField(byte[] b, ref int pos, ulong tag)
        {
            switch (tag & 7)
            {
                case 0: { ulong v; return ReadVarint(b, ref pos, out v); }
                case 1: pos += 8; return pos <= b.Length;
                case 2: { ulong len; if (!ReadVarint(b, ref pos, out len)) return false; pos += (int)len; return pos <= b.Length; }
                case 5: pos += 4; return pos <= b.Length;
                default: return false; // group/fixed types not expected here
            }
        }

        private static ulong ReadUInt64BE(BinaryReader r)
        {
            var b = r.ReadBytes(8);
            ulong v = 0;
            foreach (var t in b) v = (v << 8) | t;
            return v;
        }

        private static uint ReadUInt32BE(BinaryReader r)
        {
            var b = r.ReadBytes(4);
            uint v = 0;
            foreach (var t in b) v = (v << 8) | t;
            return v;
        }
    }
}
