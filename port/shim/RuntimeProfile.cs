using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Checks that the app build and the packaged data profile describe the same release.
    /// Verifies the mounted OBB payload hashes both against the embedded profile and against
    /// the native APK bridge anchors so a mismatched or substituted data pack cannot run.
    /// </summary>
    public static class RuntimeProfile
    {
        public const string PackageName = "com.quasimorph.droid";
        public const string ObbGuid = "f2b8c5e1-9a47-4d3e-8c6a-5f1d0e2b7a93";
        public const int SteamAppId = 2059170;
        public const int Format = 1;
        public const string Kind = "quasimorph-data";

        const string GuidEntry = "unity_obb_guid";
        const string ProfileEntry = "assets/quasimorph-runtime.json";
        const string ManagedRoot = "assets/bin/Data/Managed/";
        const int MaxProfileBytes = 64 * 1024;

        static int _checked;
        static volatile bool _ok;
        static volatile string _message = "";
        static volatile byte[] _shimDigest;

        [MethodImpl(MethodImplOptions.InternalCall)]
        static extern uint NativeVerifyAnchor(IntPtr shim32, IntPtr harmony32, IntPtr zstd32, uint nonce);

        public static bool Ok
        {
            get { EnsureChecked(); return _ok; }
        }

        public static string Message
        {
            get { EnsureChecked(); return _message ?? ""; }
        }

        internal static byte[] ShimDigest
        {
            get { EnsureChecked(); return _shimDigest; }
        }

        static void EnsureChecked()
        {
            if (Volatile.Read(ref _checked) == 0) Check();
        }

        /// <summary>Run once during boot. Any exception is kept local and blocks the game launch.</summary>
        public static void Check()
        {
            if (Interlocked.Exchange(ref _checked, 1) != 0) return;
            try
            {
                Validate();
                _ok = true;
                _message = "";
                DroidLog.Write("profile: managed payload matches build");
            }
            catch (Exception e)
            {
                _ok = false;
                _shimDigest = null;
                _message = "This Quasimorph data pack is not compatible with this app build. "
                         + "Create a new pack with the matching Docker image and import it again.";
                DroidLog.Write("profile: " + e.GetType().Name + ": " + e.Message);
            }
        }

        public static void Require()
        {
            Check();
            if (!_ok) throw new InvalidOperationException(_message);
        }

        static void Validate()
        {
            if (!string.Equals(Application.identifier, PackageName, StringComparison.Ordinal))
                throw new InvalidDataException("unexpected package identifier " + Application.identifier);

            string streaming = Application.streamingAssetsPath ?? "";
            if (!streaming.StartsWith("jar:file:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("streaming assets are not mounted from an archive");
            int bang = streaming.IndexOf("!/", StringComparison.Ordinal);
            if (bang < 0) throw new InvalidDataException("archive path has no mounted asset root");
            string uriText = streaming.Substring(4, bang - 4);       // drop "jar:"
            if (!uriText.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("unsupported archive path");
            string path = new Uri(uriText).LocalPath;
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".obb", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("game payload is not an OBB mount");
            if (!File.Exists(path)) throw new InvalidDataException("OBB not found at " + path);

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, false))
            {
                string obbGuid = ReadEntry(zip, GuidEntry, 256).Trim();
                if (!string.Equals(obbGuid, ObbGuid, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("archive guid mismatch");

                string profileText = ReadEntry(zip, ProfileEntry, MaxProfileBytes);
                JObject p = JObject.Parse(profileText);
                if ((int)p["format"] != Format || (string)p["kind"] != Kind)
                    throw new InvalidDataException("profile format/kind mismatch");
                if (!string.Equals((string)p["package"], PackageName, StringComparison.Ordinal))
                    throw new InvalidDataException("profile package mismatch");
                if (!string.Equals((string)p["obb_guid"], ObbGuid, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("profile guid mismatch");
                if ((int)p["steam_appid"] != SteamAppId)
                    throw new InvalidDataException("profile app id mismatch");

                string wantShim = Sha(p["shim_sha256"]);
                string wantHarmony = Sha(p["harmony_sha256"]);
                string wantZstd = Sha(p["zstd_sha256"]);
                byte[] gotShimBytes = HashEntryBytes(zip, ManagedRoot + "QuasimorphDroid.dll");
                byte[] gotHarmonyBytes = HashEntryBytes(zip, ManagedRoot + "0Harmony.dll");
                byte[] gotZstdBytes = HashEntryBytes(zip, ManagedRoot + "ZstdSharp.dll");
                string gotShim = Hex(gotShimBytes);
                string gotHarmony = Hex(gotHarmonyBytes);
                string gotZstd = Hex(gotZstdBytes);
                if (!string.Equals(gotShim, wantShim, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("managed runtime hash mismatch");
                if (!string.Equals(gotHarmony, wantHarmony, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("managed support hash mismatch");
                if (!string.Equals(gotZstd, wantZstd, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("managed compression hash mismatch");

                RequireEntry(zip, ManagedRoot + "Assembly-CSharp.dll");
                RequireEntry(zip, "assets/GameData.zip");
                RequireEntry(zip, "assets/aa/catalog.bin");

                VerifyWithNativeBridge(gotShimBytes, gotHarmonyBytes, gotZstdBytes);
                _shimDigest = (byte[])gotShimBytes.Clone();
            }
        }

        static void VerifyWithNativeBridge(byte[] shim32, byte[] harmony32, byte[] zstd32)
        {
            uint nonce = NextRandomNonce();
            uint expected = MixAnchorResponse(nonce, shim32, harmony32, zstd32);
            GCHandle hs = default(GCHandle), hh = default(GCHandle), hz = default(GCHandle);
            try
            {
                hs = GCHandle.Alloc(shim32, GCHandleType.Pinned);
                hh = GCHandle.Alloc(harmony32, GCHandleType.Pinned);
                hz = GCHandle.Alloc(zstd32, GCHandleType.Pinned);
                uint got = NativeVerifyAnchor(
                    hs.AddrOfPinnedObject(),
                    hh.AddrOfPinnedObject(),
                    hz.AddrOfPinnedObject(),
                    nonce);
                if (got == 0u || got != expected)
                    throw new InvalidDataException("native build anchor mismatch");
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception e)
            {
                throw new InvalidDataException("native build anchor unavailable: " + e.GetType().Name, e);
            }
            finally
            {
                if (hs.IsAllocated) hs.Free();
                if (hh.IsAllocated) hh.Free();
                if (hz.IsAllocated) hz.Free();
            }
        }

        internal static uint NextRandomNonce()
        {
            byte[] b = new byte[4];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            uint n = ReadLe32(b, 0);
            return n == 0u ? 0x51a7c39du : n;
        }

        internal static uint MixAnchorResponse(uint nonce, byte[] shim32, byte[] harmony32, byte[] zstd32)
        {
            byte[] input = new byte[104];
            WriteLe32(input, 0, nonce);
            WriteLe32(input, 4, (uint)SteamAppId);
            Buffer.BlockCopy(shim32, 0, input, 8, 32);
            Buffer.BlockCopy(harmony32, 0, input, 40, 32);
            Buffer.BlockCopy(zstd32, 0, input, 72, 32);
            using (var sha = SHA256.Create())
            {
                byte[] d = sha.ComputeHash(input);
                uint r = ReadLe32(d, 0) ^ ReadLe32(d, 16);
                return r == 0u ? 1u : r;
            }
        }

        internal static uint MixSessionResponse(uint nonce, byte[] session32, byte[] shim32)
        {
            byte[] input = new byte[72];
            WriteLe32(input, 0, nonce);
            WriteLe32(input, 4, (uint)SteamAppId);
            Buffer.BlockCopy(session32, 0, input, 8, 32);
            Buffer.BlockCopy(shim32, 0, input, 40, 32);
            using (var sha = SHA256.Create())
            {
                byte[] d = sha.ComputeHash(input);
                uint r = ReadLe32(d, 0) ^ ReadLe32(d, 20);
                return r == 0u ? 1u : r;
            }
        }

        internal static void WriteLe32(byte[] dst, int offset, uint v)
        {
            dst[offset] = (byte)(v & 0xffu);
            dst[offset + 1] = (byte)((v >> 8) & 0xffu);
            dst[offset + 2] = (byte)((v >> 16) & 0xffu);
            dst[offset + 3] = (byte)((v >> 24) & 0xffu);
        }

        internal static void WriteLe64(byte[] dst, int offset, ulong v)
        {
            for (int i = 0; i < 8; i++) dst[offset + i] = (byte)((v >> (i * 8)) & 0xffUL);
        }

        internal static uint ReadLe32(byte[] src, int offset)
        {
            return (uint)src[offset]
                 | ((uint)src[offset + 1] << 8)
                 | ((uint)src[offset + 2] << 16)
                 | ((uint)src[offset + 3] << 24);
        }

        static string Sha(JToken token)
        {
            string s = (token == null ? "" : (string)token).Trim().ToLowerInvariant();
            if (s.Length != 64) throw new InvalidDataException("profile hash field is malformed");
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    throw new InvalidDataException("profile hash field is not hex");
            }
            return s;
        }

        static ZipArchiveEntry Find(ZipArchive zip, string name)
        {
            ZipArchiveEntry e = zip.GetEntry(name);
            if (e == null || e.Length <= 0) throw new InvalidDataException("missing archive entry " + name);
            return e;
        }

        static void RequireEntry(ZipArchive zip, string name)
        {
            Find(zip, name);
        }

        static string ReadEntry(ZipArchive zip, string name, int limit)
        {
            ZipArchiveEntry e = Find(zip, name);
            if (e.Length > limit) throw new InvalidDataException("archive entry too large: " + name);
            using (Stream s = e.Open())
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > limit) throw new InvalidDataException("archive entry too large: " + name);
                    ms.Write(buf, 0, n);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static byte[] HashEntryBytes(ZipArchive zip, string name)
        {
            ZipArchiveEntry e = Find(zip, name);
            using (Stream s = e.Open())
            using (var sha = SHA256.Create())
            {
                byte[] buf = new byte[1 << 16];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0) sha.TransformBlock(buf, 0, n, null, 0);
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return sha.Hash;
            }
        }

        static string Hex(byte[] bytes)
        {
            const string digits = "0123456789abcdef";
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
            {
                sb.Append(digits[bytes[i] >> 4]);
                sb.Append(digits[bytes[i] & 0x0f]);
            }
            return sb.ToString();
        }
    }
}
