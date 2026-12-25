using System;
using System.Collections.Generic;
using System.Numerics;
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
    /// Steam account login for the "mono arm64m steam" build.
    ///
    /// The user signs in either by scanning a QR code with the Steam mobile app (default) or with
    /// their Steam account name + password (+ Steam Guard email / mobile authenticator code). Both
    /// use Steam's IAuthenticationService over HTTPS (the same calls SteamKit2's Authentication
    /// handler makes):
    ///   GetPasswordRSAPublicKey (GET)  -> RSA public key, PKCS#1 v1.5 encrypted password
    ///   BeginAuthSessionViaQR / BeginAuthSessionViaCredentials (POST input_json)
    ///   UpdateAuthSessionWithSteamGuardCode (POST) for the email / authenticator code
    ///   PollAuthSessionStatus (POST) every interval seconds until refresh_token arrives
    /// The result is a Steam refresh-token JWT. It is stored (encrypted, app-private; see
    /// SteamTokenStore) and handed to CmSession.ConnectWithToken as CMsgClientLogon.access_token,
    /// the way DroidDeck's Rust Steam store logs on with the Steam client's saved refresh token.
    ///
    /// The login gates the whole app: while not signed in the overlay draws only the login screen
    /// and the game is frozen (DroidOverlay + DroidPlatform / DroidVirtualGamepad).
    /// </summary>
    public static class SteamAuth
    {
        public enum LoginStage { Idle = 0, Qr = 1, Password = 2, Code = 3, Confirming = 4 }

        /// <summary>An immutable QR image (size x size modules, '1' = dark) for the overlay to draw.</summary>
        public sealed class QrData
        {
            public int Size;
            public string Bits;
        }

        sealed class CodeSubmission
        {
            public string Code;
            public int Kind;         // EAuthSessionGuardType: 2 = email code, 3 = device code
        }

        const string ApiBase = "https://api.steampowered.com/IAuthenticationService/";

        // --- state the UI reads (volatile writes from the worker) ---
        public static volatile bool Initialized;
        public static volatile bool LoggedIn;
        /// <summary>The login and game ownership were confirmed by Steam in this session.</summary>
        public static volatile bool Verified;
        /// <summary>Set only after a positive CMsgClientGetAppOwnershipTicket result with a ticket.</summary>
        internal static volatile bool OwnershipConfirmed;
        public static volatile bool Busy;
        public static bool Checking => Busy && Stage == LoginStage.Confirming;
        /// <summary>True while a restored saved login is being checked with Steam (the UI must not
        /// show the sign-in form yet; the game stays blocked either way).</summary>
        public static volatile bool Verifying;
        public static volatile LoginStage Stage = LoginStage.Idle;
        public static volatile string Status = "";
        public static volatile string Error = "";
        public static volatile string AccountName = "";
        public static ulong SteamId;
        public static volatile QrData Qr;
        public static volatile string QrUrl = "";
        public static volatile bool NeedCode;
        public static volatile bool CodeIsEmail;
        public static volatile string CodeHint = "";

        /// <summary>"Remember me" on the sign-in screen: save the refresh token for the next launch.</summary>
        public static volatile bool RememberMe = true;

        /// <summary>True while the game must stay frozen and the login screen must be shown.</summary>
        public static bool Blocked => !ReadyForGame;

        /// <summary>The session has a live token, a verified login and a confirmed ownership ticket.</summary>
        public static bool ReadyForGame => LoggedIn && Verified && OwnershipConfirmed && !string.IsNullOrEmpty(_token) && _sessionHash != null;

        [MethodImpl(MethodImplOptions.InternalCall)]
        static extern uint NativeCommitOwnership(IntPtr ticket, int ticketLen, ulong steamId, uint appId, uint nonce);

        [MethodImpl(MethodImplOptions.InternalCall)]
        static extern void NativeRevokeOwnership();

        [MethodImpl(MethodImplOptions.InternalCall)]
        static extern uint NativeGateProbe(uint nonce);

        static string _token;                       // the refresh token (never logged)
        static volatile byte[] _sessionHash;        // SHA-256(ticket || steamId || appId) bound to native bridge
        static int _probeSeq;
        static readonly uint _probeSalt = RuntimeProfile.NextRandomNonce();
        static int _op;                             // current operation; bumping it stops the poll loop
        static ulong _sessionSteamId;
        static CodeSubmission _pendingCode;
        static SteamTokenStore.Session _pendingSave;
        static int _pendingClear;

        // ------------------------------------------------------------------ startup

        /// <summary>Called from Boot.Init (main thread). Restores a saved login or starts the QR login.</summary>
        public static void Init()
        {
            if (Initialized) return;
            Initialized = true;
            OwnershipConfirmed = false;
            _sessionHash = null;
            try { NativeRevokeOwnership(); } catch { }
            Verified = false;
            LoggedIn = false;
            Stage = LoginStage.Idle;
            Verifying = false;
            try
            {
                string reason;
                var saved = SteamTokenStore.Load(out reason);
                if (saved != null)
                {
                    _token = saved.RefreshToken;
                    AccountName = saved.AccountName;
                    SteamId = saved.SteamId;
                    Verified = false;
                    LoggedIn = true;
                    Status = "Signed in as " + AccountName;
                    if (!RuntimeProfile.Ok)
                    {
                        // Incompatible pack: keep the saved login untouched and show the profile
                        // message instead of running an ownership check that cannot succeed.
                        Error = RuntimeProfile.Message;
                        DroidLog.Write("steam: saved login kept; data pack not compatible with this app build");
                        return;
                    }
                    DroidLog.Write("steam: restored saved login (" + AccountName + ", " + SteamId + ")");
                    Verifying = true;
                    StartThread("steam-verify", VerifySavedSession);
                }
                else
                {
                    DroidLog.Write("steam: no saved login" + (string.IsNullOrEmpty(reason) ? "" : " (" + reason + ")"));
                    if (!RuntimeProfile.Ok)
                    {
                        Error = RuntimeProfile.Message;
                        DroidLog.Write("steam: login blocked; data pack not compatible with this app build");
                        return;
                    }
                    StartQr();
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("steam: init failed: " + e.GetType().Name + ": " + e.Message);
                Error = "Steam login failed to start: " + e.Message;
                Verifying = false;
                if (RuntimeProfile.Ok) StartQr();
            }
        }

        /// <summary>Main thread, every frame: applies pending token-store writes (JNI/Keystore live here).</summary>
        public static void PumpMainThread()
        {
            if (Interlocked.Exchange(ref _pendingClear, 0) != 0)
            {
                SteamTokenStore.Clear();
            }
            var s = Interlocked.Exchange(ref _pendingSave, null);
            if (s != null)
            {
                bool ok = SteamTokenStore.Save(s);
                DroidLog.Write("steam: login " + (ok ? "saved (encrypted, private storage)" : "NOT saved - storage failed"));
            }
        }

        // ------------------------------------------------------------------ user actions

        public static void StartQr()
        {
            if (!RuntimeProfile.Ok)
            {
                Error = RuntimeProfile.Message;
                DroidLog.Write("steam: login blocked; data pack not compatible with this app build");
                return;
            }
            int op = Interlocked.Increment(ref _op);
            Interlocked.Exchange(ref _pendingCode, null);
            Busy = true;
            Error = "";
            NeedCode = false;
            CodeHint = "";
            Qr = null;
            QrUrl = "";
            Stage = LoginStage.Qr;
            Status = "Contacting Steam...";
            StartThread("steam-qr", () => QrWorker(op));
        }

        public static void StartPassword(string account, string password)
        {
            if (!RuntimeProfile.Ok)
            {
                Error = RuntimeProfile.Message;
                DroidLog.Write("steam: sign-in blocked; data pack not compatible with this app build");
                return;
            }
            if (string.IsNullOrEmpty(account) || string.IsNullOrEmpty(password))
            {
                Error = "Enter your Steam account name and password.";
                return;
            }
            int op = Interlocked.Increment(ref _op);
            Interlocked.Exchange(ref _pendingCode, null);
            Busy = true;
            Error = "";
            NeedCode = false;
            CodeHint = "";
            Qr = null;
            QrUrl = "";
            Stage = LoginStage.Password;
            Status = "Signing in...";
            string acct = account.Trim();
            StartThread("steam-pw", () => PasswordWorker(op, acct, password));
        }

        public static void SwitchToPassword()
        {
            Interlocked.Increment(ref _op);       // stops a QR poll if one is running
            Interlocked.Exchange(ref _pendingCode, null);
            Qr = null;
            QrUrl = "";
            Busy = false;
            Error = "";
            NeedCode = false;
            CodeHint = "";
            Stage = LoginStage.Password;
            Status = "";
        }

        public static void SwitchToQr()
        {
            if (LoggedIn) return;
            StartQr();
        }

        /// <summary>Submits the Steam Guard code (email or mobile authenticator). Kind comes from the session.</summary>
        public static void SubmitGuardCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return;
            var cs = new CodeSubmission { Code = code.Trim(), Kind = CodeIsEmail ? 2 : 3 };
            Interlocked.Exchange(ref _pendingCode, cs);
            Error = "";
            Status = "Sending Steam Guard code...";
        }

        public static void SignOut()
        {
            try { SteamCloud.Abandon(); } catch { }
            Interlocked.Increment(ref _op);       // stops any running poll/verify
            Interlocked.Exchange(ref _pendingCode, null);
            Interlocked.Exchange(ref _pendingSave, null);
            Interlocked.Exchange(ref _pendingClear, 1);
            _token = null;
            AccountName = "";
            SteamId = 0;
            Verified = false;
            OwnershipConfirmed = false;
            _sessionHash = null;
            Verifying = false;
            try { NativeRevokeOwnership(); } catch { }
            LoggedIn = false;
            Busy = false;
            NeedCode = false;
            CodeHint = "";
            Qr = null;
            QrUrl = "";
            Error = "";
            Status = "";
            Stage = LoginStage.Idle;
            DroidLog.Write("steam: signed out");
            StartQr();
        }

        // ------------------------------------------------------------------ saved-session verification

        static void VerifySavedSession()
        {
            string token = _token;
            int op = Volatile.Read(ref _op);
            try
            {
                if (!RuntimeProfile.Ok)
                {
                    Error = RuntimeProfile.Message;
                    DroidLog.Write("steam: saved login kept; data pack not compatible with this app build");
                    return;
                }
                if (string.IsNullOrEmpty(token)) return;
                int own;
                int er = SteamWorkshop.LogonAndCheckOwnership(token, AccountName, SteamId, out own);
                if (!IsCurrent(op)) return;
                if (er == -2)
                {
                    Error = RuntimeProfile.Message;
                    DroidLog.Write("steam: saved login kept; data pack not compatible with this app build");
                    return;
                }
                if (er < 0)
                {
                    // Offline / Steam unreachable: keep the saved token so the next launch can retry;
                    // the game stays blocked because ownership was not confirmed.
                    DroidLog.Write("steam: saved login could not be verified (Steam unreachable)");
                    KeepSessionUnverified("Could not verify your Steam login and Quasimorph ownership without a connection to Steam. Check the connection and try again.");
                }
                else if (er > 0)
                {
                    DroidLog.Write("steam: saved login verification failed (EResult " + er + ")");
                    OnTokenRefused(er);
                }
                else if (own != 1 || !OwnershipConfirmed || _sessionHash == null)
                {
                    if (!SteamWorkshop.IsOwnershipRefusal(own))
                    {
                        // Busy/service errors: keep the saved login, do not release the game.
                        DroidLog.Write("steam: saved login ownership not confirmed (ownership EResult " + own + ")");
                        KeepSessionUnverified(OwnershipMessage(AccountName, own));
                        return;
                    }
                    DroidLog.Write("steam: saved login does not own Quasimorph (ownership EResult " + own + ")");
                    RevokeSession(OwnershipMessage(AccountName, own));
                }
                else
                {
                    DroidLog.Write("steam: saved login accepted by Steam, game owned");
                    Status = "Signed in as " + AccountName;
                    Verified = true;   // LaunchFlow takes it from here: cloud saves, then mods
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("steam: verify: " + e.GetType().Name + ": " + e.Message);
            }
            finally
            {
                if (IsCurrent(op)) Verifying = false;
            }
        }

        internal static bool CommitOwnership(byte[] ticket, ulong steamId, int appId)
        {
            if (ticket == null || ticket.Length < 32 || ticket.Length > 65536) return false;
            if (appId != RuntimeProfile.SteamAppId) return false;
            if (!RuntimeProfile.Ok) return false;
            byte[] shimDigest = RuntimeProfile.ShimDigest;
            if (shimDigest == null || shimDigest.Length != 32) return false;

            byte[] payload = new byte[ticket.Length + 12];
            Buffer.BlockCopy(ticket, 0, payload, 0, ticket.Length);
            RuntimeProfile.WriteLe64(payload, ticket.Length, steamId);
            RuntimeProfile.WriteLe32(payload, ticket.Length + 8, (uint)appId);
            byte[] sessionHash;
            using (var sha = SHA256.Create()) sessionHash = sha.ComputeHash(payload);

            uint nonce = RuntimeProfile.NextRandomNonce();
            uint expected = RuntimeProfile.MixSessionResponse(nonce, sessionHash, shimDigest);
            GCHandle ht = default(GCHandle);
            try
            {
                ht = GCHandle.Alloc(ticket, GCHandleType.Pinned);
                uint got = NativeCommitOwnership(ht.AddrOfPinnedObject(), ticket.Length, steamId, (uint)appId, nonce);
                if (got == 0u || got != expected)
                {
                    DroidLog.Write("steam: native ownership verification rejected");
                    _sessionHash = null;
                    OwnershipConfirmed = false;
                    try { NativeRevokeOwnership(); } catch { }
                    return false;
                }
                _sessionHash = sessionHash;
                OwnershipConfirmed = true;
                return true;
            }
            catch (Exception e)
            {
                DroidLog.Write("steam: native ownership check failed: " + e.GetType().Name);
                _sessionHash = null;
                OwnershipConfirmed = false;
                return false;
            }
            finally
            {
                if (ht.IsAllocated) ht.Free();
            }
        }

        /// <summary>Live challenge-response probe against the signed native APK bridge.</summary>
        public static bool ConfirmNativeReady()
        {
            if (!ReadyForGame || !RuntimeProfile.Ok) return false;
            byte[] sh = _sessionHash;
            byte[] sd = RuntimeProfile.ShimDigest;
            if (sh == null || sh.Length != 32 || sd == null || sd.Length != 32) return false;
            try
            {
                uint seq = unchecked((uint)Interlocked.Increment(ref _probeSeq));
                uint nonce = unchecked(seq * 0x9e3779b9u ^ _probeSalt);
                if (nonce == 0u) nonce = 0x7f4a7c15u;
                uint expected = RuntimeProfile.MixSessionResponse(nonce, sh, sd);
                uint got = NativeGateProbe(nonce);
                return got != 0u && got == expected;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Message for a failed ownership check (CMsgClientGetAppOwnershipTicket eresult).</summary>
        public static string OwnershipMessage(string account, int ownEresult)
        {
            if (SteamWorkshop.IsOwnershipRefusal(ownEresult))
                return "This Steam account (" + (account ?? "").Trim() + ") does not own Quasimorph (Steam app " +
                       SteamWorkshop.AppId + "). A Steam account that owns the game is required to play.";
            return "Steam could not confirm game ownership (EResult " + ownEresult + "). Try signing in again.";
        }

        /// <summary>Drops the session and returns to the login screen with a message.</summary>
        static void RevokeSession(string message)
        {
            try { SteamCloud.Abandon(); } catch { }
            Interlocked.Increment(ref _op);
            Interlocked.Exchange(ref _pendingSave, null);
            Interlocked.Exchange(ref _pendingClear, 1);
            _token = null;
            AccountName = "";
            SteamId = 0;
            Verified = false;
            OwnershipConfirmed = false;
            _sessionHash = null;
            Verifying = false;
            try { NativeRevokeOwnership(); } catch { }
            LoggedIn = false;
            Busy = false;
            DroidLog.Write("steam: session rejected - showing login: " + message);
            StartQr();
            Error = message;
        }

        /// <summary>EResults that mean the stored token is no longer good.</summary>
        public static bool IsRefusal(int er)
        {
            switch (er)
            {
                case 20: case 48: case 3: case 10: case 84: case 87: case 2: // transient
                    return false;
                default:
                    return er > 0;
            }
        }

        /// <summary>Keeps the saved token for a later attempt but leaves the session unverified, so the
        /// ownership gate continues to block the game (offline or temporary Steam error).</summary>
        static void KeepSessionUnverified(string message)
        {
            Verified = false;
            OwnershipConfirmed = false;
            _sessionHash = null;
            try { NativeRevokeOwnership(); } catch { }
            LoggedIn = !string.IsNullOrEmpty(_token);
            Error = message;
            if (LoggedIn) Status = "Signed in as " + AccountName;
            DroidLog.Write("steam: saved login kept, not verified: " + message);
        }

        /// <summary>Called when Steam refuses the stored refresh token: forget it and show the login screen.
        /// Transient/busy EResults only drop the verified state and keep the saved token.</summary>
        public static void OnTokenRefused(int er)
        {
            if (!IsRefusal(er))
            {
                DroidLog.Write("steam: logon temporarily refused (EResult " + er + ")");
                if (!Verified)
                    KeepSessionUnverified("Steam could not check your saved login right now (EResult " + er + "). Check the connection and try again.");
                return;
            }
            RevokeSession("Steam refused the saved login (EResult " + er + "). Sign in again.");
        }

        // ------------------------------------------------------------------ availability

        public static string RefreshToken => _token;

        static void StartThread(string name, ThreadStart fn)
        {
            var t = new Thread(fn) { IsBackground = true, Name = name };
            t.Start();
        }

        static bool IsCurrent(int op) => Volatile.Read(ref _op) == op;

        static void Fail(int op, Exception e)
        {
            if (!IsCurrent(op)) return;
            Busy = false;
            NeedCode = false;
            Qr = null;
            Error = e.Message;
            Status = "";
            DroidLog.Write("steam: login failed: " + e.Message);
        }

        // ------------------------------------------------------------------ QR login

        static void QrWorker(int op)
        {
            try
            {
                var req = new JObject
                {
                    ["device_friendly_name"] = "Quasimorph Android",
                    ["platform_type"] = 1,          // SteamClient
                    ["website_id"] = "Client"
                };
                var res = ApiPost("BeginAuthSessionViaQR", req);
                if (!IsCurrent(op)) return;
                CheckResult(res, "QR login");
                var r = res.Response;
                ulong clientId = SteamTokenStore.ParseU64(r["client_id"]);
                string requestId = (string)r["request_id"] ?? "";
                float interval = (float?)r["interval"] ?? 5f;
                if (clientId == 0 || requestId.Length == 0) throw new Exception("Steam returned no QR session");
                SetQr((string)r["challenge_url"]);
                Stage = LoginStage.Qr;
                Status = "Scan the QR code with the Steam mobile app";
                DroidLog.Write("steam: QR session started");
                PollLoop(op, clientId, requestId, Math.Max(2f, interval));
            }
            catch (Exception e) { Fail(op, e); }
        }

        static void SetQr(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            QrUrl = url;
            try
            {
                using (var gen = new QRCoder.QRCodeGenerator())
                {
                    var data = gen.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.L);
                    int n = data.ModuleMatrix.Count;
                    var sb = new StringBuilder(n * n);
                    for (int y = 0; y < n; y++)
                        for (int x = 0; x < n; x++)
                            sb.Append(data.ModuleMatrix[y][x] ? '1' : '0');
                    Qr = new QrData { Size = n, Bits = sb.ToString() };
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("steam: QR encode failed: " + e.Message);
            }
        }

        // ------------------------------------------------------------------ username + password login

        static void PasswordWorker(int op, string account, string password)
        {
            try
            {
                // 1. RSA public key for the account (this one call is GET only)
                var keyRes = DroidHttp.GetEx(ApiBase + "GetPasswordRSAPublicKey/v1/?account_name=" + Uri.EscapeDataString(account));
                if (!IsCurrent(op)) return;
                if (keyRes.Error != null) throw new Exception("Steam unreachable: " + keyRes.Error);
                if (keyRes.EResultCode != 1 && keyRes.EResultCode != 0)
                    throw new Exception(EResultText(keyRes.EResultCode, "RSA key"));
                var k = ParseResponse(keyRes);
                string modHex = (string)k["publickey_mod"] ?? "";
                string expHex = (string)k["publickey_exp"] ?? "";
                string ts = k["timestamp"] != null ? k["timestamp"].ToString() : "0";
                if (modHex.Length == 0 || expHex.Length == 0) throw new Exception("Steam returned no password key");
                byte[] enc = RsaPkcs1Encrypt(Encoding.UTF8.GetBytes(password), modHex, expHex);
                string encB64 = Convert.ToBase64String(enc);
                Array.Clear(enc, 0, enc.Length);

                // 2. credentials session
                var req = new JObject
                {
                    ["account_name"] = account,
                    ["encrypted_password"] = encB64,
                    ["encryption_timestamp"] = ts,
                    ["remember_login"] = true,
                    ["platform_type"] = 1,
                    ["persistence"] = 2,                 // Persistent
                    ["website_id"] = "Client",
                    ["device_details"] = new JObject
                    {
                        ["device_friendly_name"] = "Quasimorph Android",
                        ["platform_type"] = 1,
                        ["os_type"] = 16,
                        ["gaming_device_type"] = 1
                    }
                };
                var res = ApiPost("BeginAuthSessionViaCredentials", req);
                if (!IsCurrent(op)) return;
                if (res.Error == null && res.EResultCode != 1)
                {
                    Fail(op, new Exception(EResultText(res.EResultCode, "sign in")));
                    return;
                }
                CheckResult(res, "Sign in");
                var r = res.Response;
                ulong clientId = SteamTokenStore.ParseU64(r["client_id"]);
                string requestId = (string)r["request_id"] ?? "";
                _sessionSteamId = SteamTokenStore.ParseU64(r["steamid"]);
                float interval = (float?)r["interval"] ?? 5f;
                if (clientId == 0 || requestId.Length == 0) throw new Exception("Steam returned no auth session");

                var allowed = new List<int>();
                string emailMsg = "", deviceMsg = "";
                if (r["allowed_confirmations"] is JArray arr)
                {
                    foreach (var c in arr)
                    {
                        int t = (int?)c["confirmation_type"] ?? 0;
                        allowed.Add(t);
                        if (t == 2) emailMsg = (string)c["associated_message"] ?? "";
                        if (t == 3) deviceMsg = (string)c["associated_message"] ?? "";
                    }
                }
                DroidLog.Write("steam: credentials accepted; confirmations [" + string.Join(",", allowed) + "]");
                bool hasNone = allowed.Contains(1), email = allowed.Contains(2), device = allowed.Contains(3), confirm = allowed.Contains(4);
                NeedCode = email || device;
                CodeIsEmail = email && !device;
                if (NeedCode)
                {
                    CodeHint = CodeIsEmail
                        ? (emailMsg.Length > 0 ? "Enter the code Steam sent to " + emailMsg : "Enter the code Steam emailed you")
                        : "Enter the code shown in your Steam mobile app";
                    Stage = LoginStage.Code;
                    Status = CodeIsEmail ? "Steam Guard: enter the code from your email" : "Steam Guard: enter the code from your mobile app";
                }
                else if (confirm)
                {
                    Stage = LoginStage.Confirming;
                    Status = "Confirm the sign-in prompt in your Steam mobile app";
                }
                else if (hasNone)
                {
                    Status = "Signing in...";
                }
                PollLoop(op, clientId, requestId, Math.Max(2f, interval));
            }
            catch (Exception e) { Fail(op, e); }
        }

        /// <summary>RSA PKCS#1 v1.5 encryption with the raw modulus/exponent Steam hands out (hex).</summary>
        static byte[] RsaPkcs1Encrypt(byte[] message, string modHex, string expHex)
        {
            byte[] mod = HexToBytes(modHex), exp = HexToBytes(expHex);
            var n = new BigInteger(mod, isUnsigned: true, isBigEndian: true);
            var e = new BigInteger(exp, isUnsigned: true, isBigEndian: true);
            int k = mod.Length;
            if (message.Length > k - 11) throw new Exception("password too long");
            int psLen = k - 3 - message.Length;
            var em = new byte[k];
            em[0] = 0; em[1] = 2;
            var rng = new byte[psLen];
            using (var r = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                r.GetBytes(rng);
                for (int i = 0; i < psLen; i++)
                {
                    while (rng[i] == 0) r.GetBytes(rng, i, 1);
                    em[2 + i] = rng[i];
                }
            }
            em[2 + psLen] = 0;
            Array.Copy(message, 0, em, 3 + psLen, message.Length);
            var m = new BigInteger(em, isUnsigned: true, isBigEndian: true);
            var c = BigInteger.ModPow(m, e, n);
            var cb = c.ToByteArray(isUnsigned: true, isBigEndian: true);
            var result = new byte[k];
            Array.Copy(cb, 0, result, k - cb.Length, cb.Length);
            return result;
        }

        static byte[] HexToBytes(string hex)
        {
            hex = hex.Trim();
            if (hex.Length % 2 != 0) hex = "0" + hex;
            var b = new byte[hex.Length / 2];
            for (int i = 0; i < b.Length; i++)
                b[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return b;
        }

        // ------------------------------------------------------------------ polling (shared by QR / credentials)

        static void PollLoop(int op, ulong clientId, string requestId, float interval)
        {
            var started = DateTime.UtcNow;
            int polls = 0;
            while (IsCurrent(op))
            {
                if (DateTime.UtcNow - started > TimeSpan.FromMinutes(10))
                {
                    Fail(op, new Exception("Sign-in timed out. Try again."));
                    return;
                }

                // submit a Steam Guard code if the user entered one
                var cs = Interlocked.Exchange(ref _pendingCode, null);
                if (cs != null)
                {
                    try
                    {
                        var creq = new JObject
                        {
                            ["client_id"] = clientId.ToString(),
                            ["steamid"] = _sessionSteamId.ToString(),
                            ["code"] = cs.Code,
                            ["code_type"] = cs.Kind
                        };
                        var cres = ApiPost("UpdateAuthSessionWithSteamGuardCode", creq);
                        if (!IsCurrent(op)) return;
                        if (cres.Error != null)
                        {
                            Error = "Steam unreachable: " + cres.Error;
                        }
                        else if (cres.EResultCode == 1 || cres.EResultCode == 29 /*DuplicateRequest*/)
                        {
                            Error = "";
                            Status = "Code accepted, finishing sign-in...";
                            DroidLog.Write("steam: guard code accepted");
                        }
                        else
                        {
                            Error = EResultText(cres.EResultCode, "Steam Guard code");
                            DroidLog.Write("steam: guard code refused (EResult " + cres.EResultCode + ")");
                        }
                    }
                    catch (Exception e)
                    {
                        if (IsCurrent(op)) Error = e.Message;
                    }
                }

                // poll status
                var preq = new JObject
                {
                    ["client_id"] = clientId.ToString(),
                    ["request_id"] = requestId
                };
                var res = ApiPost("PollAuthSessionStatus", preq);
                if (!IsCurrent(op)) return;
                polls++;
                if (res.Error != null)
                {
                    if (polls % 6 == 1) DroidLog.Write("steam: poll network error: " + res.Error);
                }
                else if (res.EResultCode == 1 || res.EResultCode == 0)
                {
                    var r = res.Response;
                    string refresh = (string)r["refresh_token"] ?? "";
                    if (refresh.Length > 0)
                    {
                        FinishLogin(op, refresh, (string)r["access_token"] ?? "", (string)r["account_name"] ?? "");
                        return;
                    }
                    ulong nid = SteamTokenStore.ParseU64(r["new_client_id"]);
                    if (nid != 0 && nid != clientId) clientId = nid;
                    string nurl = (string)r["new_challenge_url"] ?? "";
                    if (nurl.Length > 0) SetQr(nurl);
                    if (polls % 12 == 1) DroidLog.Write("steam: waiting for confirmation (poll " + polls + ")");
                }
                else if (res.EResultCode == 27 || res.EResultCode == 9 || res.EResultCode == 71)
                {
                    Fail(op, new Exception(EResultText(res.EResultCode, "sign-in request")));
                    return;
                }
                else
                {
                    if (polls % 6 == 1) DroidLog.Write("steam: poll EResult " + res.EResultCode);
                }

                var until = DateTime.UtcNow.AddSeconds(interval);
                while (DateTime.UtcNow < until && IsCurrent(op)) Thread.Sleep(200);
            }
        }

        static void FinishLogin(int op, string refreshToken, string accessToken, string accountName)
        {
            try
            {
                string token = refreshToken.Length > 0 ? refreshToken : accessToken;
                ulong sid;
                string err;
                if (!SteamTokenStore.ValidateToken(token, out sid, out err))
                    throw new Exception("Steam returned an unusable token (" + err + ")");
                if (string.IsNullOrEmpty(accountName)) accountName = "Steam account";
                if (!RuntimeProfile.Ok) throw new Exception(RuntimeProfile.Message);
                // Ownership gate: only an account that owns Quasimorph (app 2059170) may play.
                // CMsgClientGetAppOwnershipTicket on the CM session the token just logged on.
                int own;
                int lr = SteamWorkshop.LogonAndCheckOwnership(token, accountName, sid, out own);
                if (lr == -2) throw new Exception(RuntimeProfile.Message);
                if (lr < 0)
                    throw new Exception("Could not verify the login with Steam (unreachable). Try again.");
                if (lr > 0)
                    throw new Exception("Steam refused the login (EResult " + lr + "). Try again.");
                if (own != 1 || !OwnershipConfirmed || _sessionHash == null)
                {
                    DroidLog.Write("steam: account does not own Quasimorph (ownership EResult " + own + ")");
                    throw new Exception(OwnershipMessage(accountName, own));
                }
                _token = token;
                AccountName = accountName;
                SteamId = sid;
                var session = new SteamTokenStore.Session { RefreshToken = token, AccountName = accountName, SteamId = sid };
                if (RememberMe) Interlocked.Exchange(ref _pendingSave, session);
                else Interlocked.Exchange(ref _pendingClear, 1);
                Busy = false;
                NeedCode = false;
                Qr = null;
                QrUrl = "";
                Error = "";
                Verified = true;
                LoggedIn = true;       // LaunchFlow continues with the cloud + mods screens
                Stage = LoginStage.Idle;
                Status = "Signed in as " + accountName;
                DroidLog.Write("steam: signed in (" + accountName + ", " + sid + ")");
            }
            catch (Exception e) { Fail(op, e); }
        }

        // ------------------------------------------------------------------ Steam Web API helpers

        sealed class ApiResult
        {
            public string Error;         // transport error
            public int EResultCode;      // x-eresult header (0 when absent)
            public JObject Response;     // the "response" object
        }

        static ApiResult ApiPost(string method, JObject input)
        {
            string body = "input_json=" + Uri.EscapeDataString(input.ToString(Newtonsoft.Json.Formatting.None));
            var http = DroidHttp.PostFormEx(ApiBase + method + "/v1/", body, 30000);
            return ToResult(http);
        }

        static ApiResult ToResult(DroidHttp.Result http)
        {
            var res = new ApiResult { Error = http.Error, EResultCode = http.EResultCode };
            if (http.Error == null && http.Text != null)
            {
                try
                {
                    var outer = JObject.Parse(http.Text);
                    res.Response = outer["response"] as JObject ?? new JObject();
                }
                catch (Exception)
                {
                    if (http.EResultCode == 0) res.Error = "Steam returned an unexpected response";
                }
            }
            return res;
        }

        static void CheckResult(ApiResult res, string what)
        {
            if (res.Error != null) throw new Exception(what + ": " + res.Error);
            if (res.EResultCode != 1 && res.EResultCode != 0) throw new Exception(EResultText(res.EResultCode, what));
        }

        static JObject ParseResponse(DroidHttp.Result http)
        {
            if (http.Error != null) throw new Exception(http.Error);
            try
            {
                var outer = JObject.Parse(http.Text ?? "{}");
                return outer["response"] as JObject ?? new JObject();
            }
            catch { return new JObject(); }
        }

        public static string EResultText(int er, string what)
        {
            switch (er)
            {
                case 5: return "Wrong Steam account name or password.";
                case 18: return "Steam account not found.";
                case 15: return "Steam denied access to this account.";
                case 84: return "Too many sign-in attempts - Steam rate limited the login. Wait a few minutes.";
                case 87: return "Sign-in throttled by Steam. Wait a few minutes.";
                case 65: return "Wrong Steam Guard code. Check the code and try again.";
                case 88: return "Wrong Steam mobile authenticator code. Try again.";
                case 63: case 66: case 74: return "Steam Guard code required.";
                case 85: return "Steam mobile authenticator code required.";
                case 27: case 71: return "The sign-in request expired. Try again.";
                case 29: return "The request was already handled.";
                case 20: case 3: case 10: return "Steam is busy or unreachable. Try again.";
                default: return "Steam returned EResult " + er + " (" + what + ").";
            }
        }
    }
}
