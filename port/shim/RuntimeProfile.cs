using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Checks that the app build and the packaged data profile describe the same release.
    /// The profile file inside the OBB lists the expected managed payload hashes; this keeps an
    /// app update and an older extracted data tree from being mixed silently.
    /// </summary>
    public static class RuntimeProfile
    {
        public const string PackageName = "com.quasimorph.droid";
        public const string ObbGuid = "f2b8c5e1-9a47-4d3e-8c6a-5f1d0e2b7a93";
        public const int SteamAppId = 2059170;
        public const int Format = 1;
        public const string Kind = "quasimorph-data";

        const string ProfileEntry = "assets/quasimorph-runtime.json";
        const string ManagedRoot = "assets/bin/Data/Managed/";
        const int MaxProfileBytes = 64 * 1024;

        static int _checked;
        static volatile bool _ok;
        static volatile string _message = "";

        public static bool Ok
        {
            get { EnsureChecked(); return _ok; }
        }

        public static string Message
        {
            get { EnsureChecked(); return _message ?? ""; }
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
                string gotShim = HashEntry(zip, ManagedRoot + "QuasimorphDroid.dll");
                string gotHarmony = HashEntry(zip, ManagedRoot + "0Harmony.dll");
                string gotZstd = HashEntry(zip, ManagedRoot + "ZstdSharp.dll");
                if (!string.Equals(gotShim, wantShim, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("managed runtime hash mismatch");
                if (!string.Equals(gotHarmony, wantHarmony, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("managed support hash mismatch");
                if (!string.Equals(gotZstd, wantZstd, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("managed compression hash mismatch");

                RequireEntry(zip, ManagedRoot + "Assembly-CSharp.dll");
                RequireEntry(zip, "assets/GameData.zip");
                RequireEntry(zip, "assets/aa/catalog.bin");
            }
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

        static string HashEntry(ZipArchive zip, string name)
        {
            ZipArchiveEntry e = Find(zip, name);
            using (Stream s = e.Open())
            using (var sha = SHA256.Create())
            {
                byte[] buf = new byte[1 << 16];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0) sha.TransformBlock(buf, 0, n, null, 0);
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return Hex(sha.Hash);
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
