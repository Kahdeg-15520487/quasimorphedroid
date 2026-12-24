using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace QuasimorphDroid
{
    /// <summary>
    /// On-device retargeting of a mod's Unity AssetBundles from Windows (BuildTarget.StandaloneWindows64
    /// = 5) to Android (BuildTarget.Android = 13): the same edit port/modassets.py
    /// (pmunity.android_data.patch_bundle_platform) does at build time for bundled mods.
    ///
    /// Mod authors ship bundles built for the Steam (Windows) player; Unity's Android player refuses
    /// them ("created for another build target ... File's Build target is: 5") and the mod throws
    /// while loading its resources (ModConfigMenu's mcmassets6 broke the main menu). This patch
    /// rewrites the target platform uint32 inside every SerializedFile (node with flag 4) of a
    /// UnityFS bundle:
    ///   UnityFS header: sig, format, unityVersion, unityRevision, size, ciSize, uiSize, flags
    ///   blocks-info (compressed; 0 none / 1 LZMA / 2-3 LZ4 block): hash, blocks[usz,csz,bfl],
    ///     nodes[off,sz,fl,name]
    ///   blocks: 0 raw / 1 LZMA (5 props bytes + stream) / 2-3 LZ4 block
    ///   SerializedFile header: format = BE u32 at 8 (9..21 header at 20, 22+ at 48), byte 16 =
    ///     big-endian flag, unity version cstring, then the platform u32.
    /// The platform word is patched in the decompressed block that holds it; touched blocks are
    /// stored uncompressed (block table rebuilt, file rewritten temp+move), so uncompressed
    /// offsets/sizes never move.
    /// </summary>
    public static class ModRetarget
    {
        const uint AndroidPlatform = 13;

        public static int RetargetFolder(string root)
        {
            int changed = 0;
            try
            {
                if (!Directory.Exists(root)) return 0;
                foreach (var path in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    if (ext == ".dll" || ext == ".pdb" || ext == ".json" || ext == ".png" || ext == ".jpg" ||
                        ext == ".jpeg" || ext == ".txt" || ext == ".ini" || ext == ".md" || ext == ".xml" ||
                        ext == ".cfg" || ext == ".log") continue;
                    try
                    {
                        if (!IsBundle(path)) continue;
                        if (RetargetBundle(path)) changed++;
                    }
                    catch (Exception e)
                    {
                        DroidLog.Write("modassets: " + Path.GetFileName(path) + ": " + e.Message);
                    }
                }
            }
            catch (Exception e) { DroidLog.Write("modassets: " + e.Message); }
            return changed;
        }

        static bool IsBundle(string path)
        {
            try
            {
                using (var f = File.OpenRead(path))
                {
                    var b = new byte[7];
                    if (f.Read(b, 0, 7) != 7) return false;
                    return b[0] == (byte)'U' && b[1] == (byte)'n' && b[2] == (byte)'i' && b[3] == (byte)'t' && b[4] == (byte)'y' &&
                           ((b[5] == (byte)'F' && b[6] == (byte)'S') || (b[5] == (byte)'W' && b[6] == (byte)'e') || (b[5] == (byte)'R' && b[6] == (byte)'a'));
                }
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------ big-endian readers/writers

        static ushort U16BE(byte[] d, int o) { return (ushort)((d[o] << 8) | d[o + 1]); }
        static uint U32BE(byte[] d, int o) { return ((uint)d[o] << 24) | ((uint)d[o + 1] << 16) | ((uint)d[o + 2] << 8) | d[o + 3]; }
        static uint U32LE(byte[] d, int o) { return (uint)d[o] | ((uint)d[o + 1] << 8) | ((uint)d[o + 2] << 16) | ((uint)d[o + 3] << 24); }
        static ulong U64BE(byte[] d, int o) { return ((ulong)U32BE(d, o) << 32) | U32BE(d, o + 4); }

        static void PutU32BE(byte[] d, int o, uint v) { d[o] = (byte)(v >> 24); d[o + 1] = (byte)(v >> 16); d[o + 2] = (byte)(v >> 8); d[o + 3] = (byte)v; }
        static void PutU64BE(byte[] d, int o, ulong v) { PutU32BE(d, o, (uint)(v >> 32)); PutU32BE(d, o + 4, (uint)v); }

        static void WriteU16BE(Stream s, ushort v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
        static void WriteU32BE(Stream s, uint v) { s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
        static void WriteU64BE(Stream s, ulong v) { WriteU32BE(s, (uint)(v >> 32)); WriteU32BE(s, (uint)v); }

        static byte[] Slice(byte[] d, int off, int len)
        {
            var r = new byte[len];
            Array.Copy(d, off, r, 0, len);
            return r;
        }

        static string CStr(byte[] d, ref int p)
        {
            return Encoding.UTF8.GetString(CStrBytes(d, ref p));
        }

        static byte[] CStrBytes(byte[] d, ref int p)
        {
            int e = p;
            while (e < d.Length && d[e] != 0) e++;
            if (e >= d.Length) throw new Exception("unterminated string");
            var r = Slice(d, p, e - p);
            p = e + 1;
            return r;
        }

        // ------------------------------------------------------------------ compression

        static byte[] Lz4Decompress(byte[] src, int outSize)
        {
            var dst = new byte[outSize];
            int ip = 0, op = 0, n = src.Length;
            while (ip < n)
            {
                int token = src[ip++];
                int lit = token >> 4;
                if (lit == 15) { int b; do { b = src[ip++]; lit += b; } while (b == 255); }
                if (op + lit > outSize) throw new Exception("lz4: literals overflow");
                Array.Copy(src, ip, dst, op, lit);
                ip += lit; op += lit;
                if (ip >= n) break;
                int off = src[ip] | (src[ip + 1] << 8);
                ip += 2;
                if (off == 0 || off > op) throw new Exception("lz4: bad offset");
                int ml = token & 0x0f;
                if (ml == 15) { int b; do { b = src[ip++]; ml += b; } while (b == 255); }
                ml += 4;
                if (op + ml > outSize) throw new Exception("lz4: match overflow");
                int rp = op - off;
                for (int k = 0; k < ml; k++) dst[op + k] = dst[rp + k];
                op += ml;
            }
            if (op != outSize) throw new Exception("lz4: size " + op + " != " + outSize);
            return dst;
        }

        static byte[] LzmaDecompress(byte[] src, int outSize)
        {
            if (src.Length < 5) throw new Exception("lzma: short block");
            var props = Slice(src, 0, 5);
            var dec = new SevenZip.Compression.LZMA.Decoder();
            dec.SetDecoderProperties(props);
            using (var inp = new MemoryStream(src, 5, src.Length - 5))
            using (var outp = new MemoryStream(outSize))
            {
                dec.Code(inp, outp, src.Length - 5, outSize, null);
                return outp.ToArray();
            }
        }

        // ------------------------------------------------------------------ serialized file header

        /// <summary>Offset of the target-platform uint32 in a SerializedFile header (pmunity unity_version.sf_header).</summary>
        static void SfPlatformOffset(byte[] head, out int poff, out bool big, out uint cur)
        {
            if (head.Length < 40) throw new Exception("serialized header too short");
            uint fmt = U32BE(head, 8);
            if (fmt < 9 || fmt > 23) throw new Exception("unsupported SerializedFile format " + fmt);
            int p = fmt >= 22 ? 48 : 20;
            big = head[16] != 0;
            int end = p;
            while (end < head.Length && head[end] != 0) end++;
            if (end >= head.Length) throw new Exception("no unity version in header");
            string uv = Encoding.ASCII.GetString(head, p, end - p);
            for (int i = 0; i < uv.Length && !(uv[i] >= '0' && uv[i] <= '9'); i++) throw new Exception("bad unity version");
            poff = end + 1;
            if (poff + 4 > head.Length) throw new Exception("short platform field");
            cur = big ? U32BE(head, poff) : U32LE(head, poff);
        }

        // ------------------------------------------------------------------ bundle patch

        static bool RetargetBundle(string path)
        {
            byte[] file = File.ReadAllBytes(path);
            int p = 0;
            string sig = CStr(file, ref p);
            if (sig != "UnityFS") return false;
            uint format = U32BE(file, p); p += 4;
            string uv = CStr(file, ref p);
            string ur = CStr(file, ref p);
            ulong totalSize = U64BE(file, p); p += 8;
            uint ciSize = U32BE(file, p); p += 4;
            uint uiSize = U32BE(file, p); p += 4;
            uint flags = U32BE(file, p); p += 4;
            int headerEnd = format >= 7 ? ((p + 15) & ~15) : p;
            bool infoAtEnd = (flags & 0x80) != 0;
            long dataStart;
            int infoOff;
            if (infoAtEnd)
            {
                infoOff = (int)((long)totalSize - ciSize);
                dataStart = headerEnd;
            }
            else
            {
                infoOff = headerEnd;
                dataStart = (long)headerEnd + ciSize;
                if ((flags & 0x200) != 0) dataStart = (dataStart + 15) & ~15L;
            }
            if (infoOff < 0 || infoOff + (int)ciSize > file.Length) throw new Exception("blocks info outside file");
            byte[] ci = Slice(file, infoOff, (int)ciSize);
            uint comp = flags & 0x3f;
            byte[] info = comp == 0 ? ci : comp == 1 ? LzmaDecompress(ci, (int)uiSize) : Lz4Decompress(ci, (int)uiSize);

            int q = 16;                                            // 16-byte hash
            int nBlocks = (int)U32BE(info, q); q += 4;
            if (nBlocks <= 0 || nBlocks > 100000) throw new Exception("bad block count");
            var usz = new uint[nBlocks];
            var csz = new uint[nBlocks];
            var bfl = new ushort[nBlocks];
            for (int i = 0; i < nBlocks; i++)
            {
                usz[i] = U32BE(info, q); q += 4;
                csz[i] = U32BE(info, q); q += 4;
                bfl[i] = U16BE(info, q); q += 2;
            }
            int nNodes = (int)U32BE(info, q); q += 4;
            if (nNodes < 0 || nNodes > 1000000) throw new Exception("bad node count");
            var nodeOff = new long[nNodes];
            var nodeSz = new long[nNodes];
            var nodeFl = new uint[nNodes];
            var nodeName = new byte[nNodes][];
            for (int i = 0; i < nNodes; i++)
            {
                nodeOff[i] = (long)U64BE(info, q); q += 8;
                nodeSz[i] = (long)U64BE(info, q); q += 8;
                nodeFl[i] = U32BE(info, q); q += 4;
                nodeName[i] = CStrBytes(info, ref q);
            }
            if (q > info.Length) throw new Exception("blocks info overrun");

            var fpos = new long[nBlocks];
            var upos = new long[nBlocks];
            {
                long fp = dataStart, up = 0;
                for (int i = 0; i < nBlocks; i++)
                {
                    fpos[i] = fp; upos[i] = up;
                    if (fp < 0 || fp + csz[i] > file.Length) throw new Exception("block " + i + " outside file");
                    fp += csz[i]; up += usz[i];
                }
            }

            var plain = new byte[nBlocks][];
            var dirty = new bool[nBlocks];
            Func<int, byte[]> plainOf = i =>
            {
                if (plain[i] != null) return plain[i];
                byte[] raw = Slice(file, (int)fpos[i], (int)csz[i]);
                uint c = (uint)(bfl[i] & 0x3f);
                byte[] pl;
                if (c == 0) pl = raw;
                else if (c == 2 || c == 3) pl = Lz4Decompress(raw, (int)usz[i]);
                else if (c == 1) pl = LzmaDecompress(raw, (int)usz[i]);
                else throw new Exception("block compression " + c);
                if (pl.Length != usz[i]) throw new Exception("block " + i + " decompressed size mismatch");
                plain[i] = pl;
                return pl;
            };
            Func<long, int> blockOf = u =>
            {
                for (int i = 0; i < nBlocks; i++)
                    if (upos[i] <= u && u < upos[i] + usz[i]) return i;
                throw new Exception("offset beyond data");
            };
            Func<long, int, byte[]> readPlain = (start, n) =>
            {
                var outb = new byte[n];
                long u = start;
                int done = 0;
                while (done < n)
                {
                    int bi = blockOf(u);
                    byte[] pl = plainOf(bi);
                    int rel = (int)(u - upos[bi]);
                    int take = Math.Min(n - done, pl.Length - rel);
                    if (take <= 0) throw new Exception("bad node range");
                    Array.Copy(pl, rel, outb, done, take);
                    done += take; u += take;
                }
                return outb;
            };

            bool any = false;
            for (int i = 0; i < nNodes; i++)
            {
                if ((nodeFl[i] & 4) == 0) continue;            // serialized file only
                byte[] head = readPlain(nodeOff[i], (int)Math.Min(128, Math.Max(nodeSz[i], 0)));
                int poff; bool big; uint cur;
                SfPlatformOffset(head, out poff, out big, out cur);
                if (cur == AndroidPlatform) continue;
                for (int k = 0; k < 4; k++)
                {
                    byte val = big ? (byte)(AndroidPlatform >> (24 - 8 * k)) : (byte)(AndroidPlatform >> (8 * k));
                    long u = nodeOff[i] + poff + k;
                    int bi = blockOf(u);
                    byte[] pl = plainOf(bi);
                    pl[(int)(u - upos[bi])] = val;
                    dirty[bi] = true;
                    any = true;
                }
                DroidLog.Write("modassets: " + Path.GetFileName(path) + " '" + Encoding.UTF8.GetString(nodeName[i]) + "': platform " + cur + " -> 13");
            }
            if (!any) return false;

            var blockOut = new byte[nBlocks][];
            var newCsz = new uint[nBlocks];
            var newBfl = new ushort[nBlocks];
            for (int i = 0; i < nBlocks; i++)
            {
                if (dirty[i])
                {
                    blockOut[i] = plain[i];                    // store the patched block uncompressed
                    newCsz[i] = (uint)plain[i].Length;
                    newBfl[i] = (ushort)(bfl[i] & ~0x3f);
                }
                else
                {
                    blockOut[i] = Slice(file, (int)fpos[i], (int)csz[i]);
                    newCsz[i] = csz[i];
                    newBfl[i] = bfl[i];
                }
            }

            byte[] hash = Slice(info, 0, 16);
            uint newFlags = (uint)(flags & ~0x3fU);            // blocks info stored uncompressed
            var infoStream = new MemoryStream();
            infoStream.Write(hash, 0, 16);
            WriteU32BE(infoStream, (uint)nBlocks);
            for (int i = 0; i < nBlocks; i++)
            {
                WriteU32BE(infoStream, usz[i]);
                WriteU32BE(infoStream, newCsz[i]);
                WriteU16BE(infoStream, newBfl[i]);
            }
            WriteU32BE(infoStream, (uint)nNodes);
            for (int i = 0; i < nNodes; i++)
            {
                WriteU64BE(infoStream, (ulong)nodeOff[i]);
                WriteU64BE(infoStream, (ulong)nodeSz[i]);
                WriteU32BE(infoStream, nodeFl[i]);
                infoStream.Write(nodeName[i], 0, nodeName[i].Length);
                infoStream.WriteByte(0);
            }
            byte[] newInfo = infoStream.ToArray();

            using (var o = new MemoryStream())
            {
                o.Write(new byte[headerEnd], 0, headerEnd);
                if (!infoAtEnd)
                {
                    o.Write(newInfo, 0, newInfo.Length);
                    if ((flags & 0x200) != 0) while (o.Position % 16 != 0) o.WriteByte(0);
                }
                for (int i = 0; i < nBlocks; i++) o.Write(blockOut[i], 0, blockOut[i].Length);
                if (infoAtEnd) o.Write(newInfo, 0, newInfo.Length);
                long total = o.Position;
                byte[] head = Slice(file, 0, headerEnd);
                int hp = 8 + 4 + Encoding.UTF8.GetByteCount(uv) + 1 + Encoding.UTF8.GetByteCount(ur) + 1;
                PutU64BE(head, hp, (ulong)total);
                PutU32BE(head, hp + 8, (uint)newInfo.Length);  // ci_size
                PutU32BE(head, hp + 12, (uint)newInfo.Length); // ui_size
                PutU32BE(head, hp + 16, newFlags);
                o.Seek(0, SeekOrigin.Begin);
                o.Write(head, 0, headerEnd);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, o.ToArray());
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            DroidLog.Write("modassets: retargeted " + Path.GetFileName(path) + " to Android (" + nBlocks + " blocks, " + nNodes + " nodes)");
            return true;
        }
    }
}
