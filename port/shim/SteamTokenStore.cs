#if STEAM_LOGIN
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Storage for the Steam login (the refresh-token JWT that CM logon uses as `access_token`).
    ///
    /// Where: the app's PRIVATE internal storage, /data/user/0/com.quasimorph.droid/files/steam/, which
    /// is mode 700 and owned by the app uid. Application.persistentDataPath on Android is the *external*
    /// Android/data/com.quasimorph.droid/files directory - readable by file managers and adb - so the
    /// token is deliberately NOT stored there (and never in PlayerPrefs, the save files or logs).
    ///
    /// How: encrypted with AES-256-GCM under a non-exportable key held in the Android Keystore
    /// (alias "quasimorph_steam_login"). If the Keystore is unavailable the token is still encrypted
    /// (AES-256-CBC) with a random key file inside the same private directory, and that fact is logged.
    /// The plaintext (and ciphertext buffers) are zeroed after use, the token is never logged, and the
    /// file is replaced atomically on save.
    /// </summary>
    public static class SteamTokenStore
    {
        const string FolderName = "steam";
        const string FileName = "session.bin";
        const string FallbackKeyFile = "session.key";
        const string KeyAlias = "quasimorph_steam_login";

        const byte FormatKeystoreGcm = 1;     // [1][ivLen][iv][ciphertext+tag]
        const byte FormatPrivateKeyCbc = 2;   // [2][ivLen][iv][ciphertext]

        public sealed class Session
        {
            public string RefreshToken;
            public string AccountName;
            public ulong SteamId;
        }

        static string _privateDir;
        static bool _privateDirResolved;
        static bool _loggedWarning;

        // ------------------------------------------------------------------ paths

        static void Warn(string msg)
        {
            if (_loggedWarning) return;
            _loggedWarning = true;
            DroidLog.Write(msg);
        }

        /// <summary>The app-private files directory (getFilesDir), never the shared persistentDataPath.</summary>
        static string PrivateDir()
        {
            if (_privateDirResolved) return _privateDir;
            _privateDirResolved = true;
            _privateDir = ResolvePrivateDir();
            return _privateDir;
        }

        static string ResolvePrivateDir()
        {
            // Context.getFilesDir() through JNI: the canonical /data/user/<n>/<pkg>/files.
            try
            {
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                {
                    var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                    if (activity != null)
                    {
                        using (var files = activity.Call<AndroidJavaObject>("getFilesDir"))
                        {
                            string p = files != null ? files.Call<string>("getAbsolutePath") : null;
                            if (!string.IsNullOrEmpty(p) && p.StartsWith("/data/", StringComparison.Ordinal) && Writable(p))
                                return p;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: getFilesDir failed: " + e.GetType().Name + ": " + e.Message);
            }
            // Fallback: the well-known path (a symlink to the current user's private dir on Android).
            try
            {
                string pkg = Application.identifier;
                if (string.IsNullOrEmpty(pkg)) pkg = "com.quasimorph.droid";
                string p = "/data/data/" + pkg + "/files";
                if (Writable(p)) return p;
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: private path failed: " + e.GetType().Name + ": " + e.Message);
            }
            Warn("steam store: no app-private directory - the login will not be remembered");
            return null;
        }

        static bool Writable(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".w-" + Guid.NewGuid().ToString("N"));
                File.WriteAllBytes(probe, new byte[] { 1 });
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        static string StoreDir()
        {
            string root = PrivateDir();
            if (root == null) return null;
            try
            {
                string dir = Path.Combine(root, FolderName);
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: store dir: " + e.Message);
                return null;
            }
        }

        // ------------------------------------------------------------------ public API

        public static bool Save(Session s)
        {
            if (s == null || string.IsNullOrEmpty(s.RefreshToken)) return false;
            string dir = StoreDir();
            if (dir == null) return false;
            byte[] plain = null;
            try
            {
                var json = new JObject
                {
                    ["v"] = 1,
                    ["account"] = s.AccountName ?? "",
                    ["steamid"] = s.SteamId.ToString(),
                    ["refresh"] = s.RefreshToken,
                    ["saved"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                };
                plain = Encoding.UTF8.GetBytes(json.ToString(Newtonsoft.Json.Formatting.None));
                byte[] blob;
                if (!KeystoreEncrypt(plain, out blob))
                {
                    blob = FallbackEncrypt(plain, dir);
                    if (blob != null) Warn("steam store: Keystore unavailable - using app-private key file");
                }
                if (blob == null) return false;
                string path = Path.Combine(dir, FileName);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, blob);
                Array.Clear(blob, 0, blob.Length);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                return true;
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: save failed: " + e.GetType().Name + ": " + e.Message);
                return false;
            }
            finally
            {
                if (plain != null) Array.Clear(plain, 0, plain.Length);
            }
        }

        public static Session Load(out string reason)
        {
            reason = null;
            string dir = StoreDir();
            if (dir == null) { reason = "no private storage"; return null; }
            string path = Path.Combine(dir, FileName);
            if (!File.Exists(path)) { reason = "no saved login"; return null; }
            byte[] blob = null, plain = null;
            try
            {
                blob = File.ReadAllBytes(path);
                if (blob.Length < 3) { reason = "bad file"; return null; }
                plain = blob[0] == FormatKeystoreGcm ? KeystoreDecrypt(blob)
                      : blob[0] == FormatPrivateKeyCbc ? FallbackDecrypt(blob, dir)
                      : null;
                if (plain == null) { reason = "decrypt failed"; return null; }
                JObject j;
                try { j = JObject.Parse(Encoding.UTF8.GetString(plain)); }
                catch { reason = "bad payload"; return null; }
                var s = new Session
                {
                    RefreshToken = (string)j["refresh"] ?? "",
                    AccountName = (string)j["account"] ?? "",
                    SteamId = ParseU64(j["steamid"])
                };
                if (s.RefreshToken.Length == 0) { reason = "empty token"; return null; }
                ulong sid;
                string tokErr;
                if (!ValidateToken(s.RefreshToken, out sid, out tokErr)) { reason = tokErr; return null; }
                if (s.SteamId == 0) s.SteamId = sid;
                else if (sid != s.SteamId) { reason = "steamid mismatch"; return null; }
                return s;
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: load failed: " + e.GetType().Name + ": " + e.Message);
                reason = e.GetType().Name;
                return null;
            }
            finally
            {
                if (blob != null) Array.Clear(blob, 0, blob.Length);
                if (plain != null) Array.Clear(plain, 0, plain.Length);
            }
        }

        public static void Clear()
        {
            try
            {
                string dir = StoreDir();
                if (dir == null) return;
                foreach (var name in new[] { FileName, FileName + ".tmp", FallbackKeyFile })
                {
                    string p = Path.Combine(dir, name);
                    if (File.Exists(p)) File.Delete(p);
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: clear failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // ------------------------------------------------------------------ JWT check

        /// <summary>Checks that the token is a Steam JWT and returns its `sub` (the SteamID64).</summary>
        public static bool ValidateToken(string token, out ulong steamId, out string reason)
        {
            steamId = 0;
            reason = null;
            try
            {
                if (string.IsNullOrEmpty(token)) { reason = "empty"; return false; }
                var parts = token.Split('.');
                if (parts.Length != 3) { reason = "not a JWT"; return false; }
                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                while (payload.Length % 4 != 0) payload += "=";
                var json = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                if ((string)json["iss"] != "steam") { reason = "not a Steam token"; return false; }
                if (!ulong.TryParse((string)json["sub"] ?? "", out steamId) || steamId == 0) { reason = "bad sub"; return false; }
                var exp = json["exp"];
                if (exp != null && exp.Type == JTokenType.Integer)
                {
                    long expSec = (long)exp;
                    if (expSec > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= expSec) { reason = "expired"; return false; }
                }
                return true;
            }
            catch (Exception e)
            {
                reason = "jwt " + e.GetType().Name;
                return false;
            }
        }

        /// <summary>64-bit fields come back from Steam as strings (JSON loses precision above 2^53).</summary>
        public static ulong ParseU64(JToken t)
        {
            if (t == null) return 0;
            ulong v;
            if (t.Type == JTokenType.Integer) return (ulong)(long)t;
            return ulong.TryParse(t.ToString(), out v) ? v : 0;
        }

        // ------------------------------------------------------------------ Keystore (AES-GCM, non-exportable key)

        static AndroidJavaObject KeystoreKey(bool create)
        {
            using (var ksClass = new AndroidJavaClass("java.security.KeyStore"))
            {
                using (var ks = ksClass.CallStatic<AndroidJavaObject>("getInstance", "AndroidKeyStore"))
                {
                    ks.Call("load", new object[] { null });      // load(InputStream) with a null stream (explicit arg: a bare null is the no-arg overload)
                    var existing = ks.Call<AndroidJavaObject>("getKey", KeyAlias, null);
                    if (existing != null || !create) return existing;
                }
            }
            using (var kgClass = new AndroidJavaClass("javax.crypto.KeyGenerator"))
            using (var kg = kgClass.CallStatic<AndroidJavaObject>("getInstance", "AES", "AndroidKeyStore"))
            using (var builder = new AndroidJavaObject("android.security.keystore.KeyGenParameterSpec$Builder", KeyAlias, 3 /* ENCRYPT|DECRYPT */))
            {
                builder.Call<AndroidJavaObject>("setBlockModes", new object[] { new string[] { "GCM" } });
                builder.Call<AndroidJavaObject>("setEncryptionPaddings", new object[] { new string[] { "NoPadding" } });
                builder.Call<AndroidJavaObject>("setKeySize", 256);
                using (var spec = builder.Call<AndroidJavaObject>("build"))
                {
                    kg.Call("init", spec);
                    return kg.Call<AndroidJavaObject>("generateKey");
                }
            }
        }

        static bool KeystoreEncrypt(byte[] plain, out byte[] blob)
        {
            blob = null;
            AndroidJavaObject key = null, cipher = null;
            try
            {
                key = KeystoreKey(true);
                if (key == null) return false;
                using (var cipherClass = new AndroidJavaClass("javax.crypto.Cipher"))
                    cipher = cipherClass.CallStatic<AndroidJavaObject>("getInstance", "AES/GCM/NoPadding");
                cipher.Call("init", 1 /* ENCRYPT_MODE */, key);
                byte[] iv = cipher.Call<byte[]>("getIV");
                byte[] ct = cipher.Call<byte[]>("doFinal", new object[] { plain });
                if (iv == null || ct == null || iv.Length > 255) return false;
                blob = new byte[2 + iv.Length + ct.Length];
                blob[0] = FormatKeystoreGcm;
                blob[1] = (byte)iv.Length;
                Array.Copy(iv, 0, blob, 2, iv.Length);
                Array.Copy(ct, 0, blob, 2 + iv.Length, ct.Length);
                return true;
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: keystore encrypt failed: " + e.GetType().Name + ": " + e.Message);
                return false;
            }
            finally
            {
                try { cipher?.Dispose(); } catch { }
                try { key?.Dispose(); } catch { }
            }
        }

        static byte[] KeystoreDecrypt(byte[] blob)
        {
            AndroidJavaObject key = null, cipher = null, spec = null;
            try
            {
                int ivLen = blob[1];
                if (ivLen < 12 || ivLen > 16 || blob.Length < 2 + ivLen + 16) return null;
                byte[] iv = new byte[ivLen];
                byte[] ct = new byte[blob.Length - 2 - ivLen];
                Array.Copy(blob, 2, iv, 0, ivLen);
                Array.Copy(blob, 2 + ivLen, ct, 0, ct.Length);
                key = KeystoreKey(false);
                if (key == null) return null;
                using (var cipherClass = new AndroidJavaClass("javax.crypto.Cipher"))
                    cipher = cipherClass.CallStatic<AndroidJavaObject>("getInstance", "AES/GCM/NoPadding");
                spec = new AndroidJavaObject("javax.crypto.spec.GCMParameterSpec", 128, iv);
                cipher.Call("init", 2 /* DECRYPT_MODE */, key, spec);
                return cipher.Call<byte[]>("doFinal", new object[] { ct });
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: keystore decrypt failed: " + e.GetType().Name + ": " + e.Message);
                return null;
            }
            finally
            {
                try { spec?.Dispose(); } catch { }
                try { cipher?.Dispose(); } catch { }
                try { key?.Dispose(); } catch { }
            }
        }

        // ------------------------------------------------------------------ fallback (AES-CBC, key file in the private dir)

        static byte[] FallbackKey(string dir, bool create)
        {
            string keyPath = Path.Combine(dir, FallbackKeyFile);
            if (File.Exists(keyPath))
            {
                var k = File.ReadAllBytes(keyPath);
                if (k.Length == 32) return k;
            }
            if (!create) return null;
            var nk = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nk);
            File.WriteAllBytes(keyPath, nk);
            return nk;
        }

        static byte[] FallbackEncrypt(byte[] plain, string dir)
        {
            byte[] key = null;
            try
            {
                key = FallbackKey(dir, true);
                if (key == null) return null;
                using (var aes = Aes.Create())
                {
                    aes.Key = key;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.GenerateIV();
                    byte[] iv = aes.IV;
                    using (var enc = aes.CreateEncryptor())
                    {
                        byte[] ct = enc.TransformFinalBlock(plain, 0, plain.Length);
                        var blob = new byte[2 + iv.Length + ct.Length];
                        blob[0] = FormatPrivateKeyCbc;
                        blob[1] = (byte)iv.Length;
                        Array.Copy(iv, 0, blob, 2, iv.Length);
                        Array.Copy(ct, 0, blob, 2 + iv.Length, ct.Length);
                        return blob;
                    }
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: fallback encrypt: " + e.Message);
                return null;
            }
            finally { if (key != null) Array.Clear(key, 0, key.Length); }
        }

        static byte[] FallbackDecrypt(byte[] blob, string dir)
        {
            byte[] key = null;
            try
            {
                int ivLen = blob[1];
                if (ivLen != 16 || blob.Length < 2 + ivLen + 16) return null;
                key = FallbackKey(dir, false);
                if (key == null) return null;
                byte[] iv = new byte[ivLen];
                byte[] ct = new byte[blob.Length - 2 - ivLen];
                Array.Copy(blob, 2, iv, 0, ivLen);
                Array.Copy(blob, 2 + ivLen, ct, 0, ct.Length);
                using (var aes = Aes.Create())
                {
                    aes.Key = key;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.IV = iv;
                    using (var dec = aes.CreateDecryptor()) return dec.TransformFinalBlock(ct, 0, ct.Length);
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("steam store: fallback decrypt: " + e.Message);
                return null;
            }
            finally { if (key != null) Array.Clear(key, 0, key.Length); }
        }

        // ------------------------------------------------------------------ self test (never leaves a saved login)

        public static string SelfTest()
        {
            try
            {
                // A syntactically valid Steam JWT for a made-up account; clearly not a real token.
                string payload = "{\"iss\":\"steam\",\"sub\":\"76561190000000001\",\"exp\":4102444800,\"aud\":[\"client\"]}";
                string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                string fake = "eyJhbGciOiJub25lIn0." + b64 + ".c2VsZnRlc3Q";
                string dir = StoreDir();
                if (dir == null) return "no private storage";
                var s = new Session { RefreshToken = fake, AccountName = "selftest", SteamId = 76561190000000001UL };
                if (!Save(s)) return "save failed";
                string reason;
                var back = Load(out reason);
                Clear();
                var gone = Load(out reason);
                if (back == null) return "load failed: " + reason;
                if (back.RefreshToken != fake || back.SteamId != s.SteamId || back.AccountName != "selftest") return "roundtrip mismatch";
                if (gone != null) return "clear failed";
                bool ks = KeystoreKey(false) != null;
                return "ok (" + (ks ? "android keystore" : "app-private key file") + ", dir " + dir + ")";
            }
            catch (Exception e)
            {
                return "exception " + e.GetType().Name + ": " + e.Message;
            }
        }
    }
}
#endif
