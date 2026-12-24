#if STEAM_LOGIN
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Steam Cloud save sync for Quasimorph (app 2059170).
    ///
    /// Steam's Auto-Cloud for this game syncs the game's save files (slot_*) under the cloud root
    /// "%WinAppDataLocalLow%Magnum Scriptum Ltd/Quasimorph/" - on Android those are the same
    /// files in Application.persistentDataPath (slot_N_session.dat / _space.dat / _header.dat /
    /// _metadata.dat / _thumbnail.png / _dung_*.dat ...).
    ///
    /// Wire protocol (Cloud service, EMsg 151 service RPCs on the token-authenticated CM session,
    /// same mechanism as the ownership ticket / manifest code):
    ///   Cloud.EnumerateUserFiles#1    { appid, extended_details=1, count }
    ///        -> files { filename, file_size, timestamp, file_sha (SHA-1 as hex text), url }
    ///   GET url                       -> file bytes from the CDN (no auth header needed)
    ///   Cloud.ClientBeginFileUpload#1 { appid, file_size, raw_file_size, file_sha (20 raw bytes),
    ///                                   time_stamp, filename, platforms_to_sync=1, can_encrypt=0,
    ///                                   is_shared_file=0, upload_batch_id=0 }
    ///        -> block_requests [{ url_host, url_path, use_https, http_method, request_headers,
    ///                             block_offset, block_length, explicit_body_data }]
    ///   PUT url (+ headers)           -> block bytes
    ///   Cloud.ClientCommitFileUpload#1 { transfer_succeeded=1, appid, file_sha, filename }
    ///        -> file_committed
    ///   Cloud.Delete#1                { filename, appid }
    ///
    /// Sync: bidirectional; per-account state file persistentDataPath/cloud_&lt;steamid&gt;.json
    /// remembers the last synced SHA-1 (+ local mtime/size);
    ///   same sha -> nothing; only one side changed -> that side wins;
    ///   both changed -> newer timestamp wins; cloud file missing locally -> download (unless it
    ///   was deleted locally and unchanged in the cloud -> delete in cloud); local file missing in
    ///   cloud -> upload. Only slot_* files (or names already in the cloud list) are touched.
    /// Downloads are written to a temp file then renamed; uploads are verified by Steam's commit.
    /// </summary>
    public static class SteamCloud
    {
        public const string CloudPrefix = "%WinAppDataLocalLow%Magnum Scriptum Ltd/Quasimorph/";
        const int AppId = SteamWorkshop.AppId;
        const int EMsgServiceCall = 151;
        const string SlotPrefix = "slot_";
        const int PlatformsToSyncWindows = 1;      // the cloud root is the Windows Auto-Cloud root (root 12)

        public static volatile bool Busy;
        public static volatile string Status = "";
        public static volatile float Progress;        // 0..1 for the current sync (0 = indeterminate)
        public static volatile string LastResult = "";
        public static volatile bool LastOk;
        public static long LastSyncUnix;

        sealed class CloudFile
        {
            public string Rel, Full;
            public long Size, Time;
            public string Sha;      // SHA-1 hex (lowercase)
            public string Url;
        }

        sealed class LocalFile
        {
            public string Path;
            public long Size, Time;
            public string Sha;
        }

        // --- conflict dialog state (the overlay draws the "Cloud Conflict" screen while ConflictPending)
        public static volatile bool ConflictPending;
        public static volatile int ConflictFileCount;
        public static long ConflictCloudTime;
        public static long ConflictLocalTime;
        public static bool HasConflict => ConflictPending;

        static readonly ManualResetEventSlim _conflictEvent = new ManualResetEventSlim(false);
        static int _decision = -1;                 // 0 = keep cloud, 1 = keep local, 2 = cancel
        static volatile bool _muteAuto;            // cancel → no automatic retries until a manual sync / next launch

        /// <summary>Player chose "Cloud Save" in the conflict dialog.</summary>
        public static void ResolveConflictCloud() { Interlocked.Exchange(ref _decision, 0); _conflictEvent.Set(); }
        /// <summary>Player chose "Local Save" in the conflict dialog.</summary>
        public static void ResolveConflictLocal() { Interlocked.Exchange(ref _decision, 1); _conflictEvent.Set(); }
        /// <summary>Player pressed Cancel: this sync is skipped, nothing is overwritten.</summary>
        public static void CancelConflict() { Interlocked.Exchange(ref _decision, 2); _conflictEvent.Set(); }
        /// <summary>Sign-out / session revoked: wake a waiting conflict dialog with "cancel".</summary>
        public static void Abandon()
        {
            Interlocked.Exchange(ref _decision, 2);
            ConflictPending = false;
            _conflictEvent.Set();
        }

        static readonly object _lock = new object();
        static float _nextPeriodic;

        static string LocalDir => Application.persistentDataPath;
        static string StateFile(ulong steamid) => Path.Combine(LocalDir, "cloud_" + steamid + ".json");

        static string Sha1Hex(byte[] data)
        {
            using (var sha = SHA1.Create())
            {
                var h = sha.ComputeHash(data);
                var sb = new StringBuilder(40);
                foreach (var b in h) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        static string Utf8(byte[] b) { return b == null ? "" : Encoding.UTF8.GetString(b); }

        /// <summary>file_sha in EnumerateUserFiles can be hex text of the 20 raw bytes (or the raw bytes).</summary>
        static string NormalizeSha(byte[] b)
        {
            if (b == null || b.Length == 0) return "";
            if (b.Length == 20) return Sha1Hex(b);
            var s = Encoding.ASCII.GetString(b).Trim().ToLowerInvariant();
            return s;
        }

        static bool SameSha(string a, string b)
        {
            return !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        static string HexToRaw(string hex, out byte[] raw)
        {
            raw = null;
            if (string.IsNullOrEmpty(hex) || hex.Length != 40) return null;
            raw = new byte[20];
            for (int i = 0; i < 20; i++)
            {
                try { raw[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16); } catch { raw = null; return null; }
            }
            return hex;
        }

        // ------------------------------------------------------------------ triggers / status

        public static string StatusLine()
        {
            if (Busy) return string.IsNullOrEmpty(Status) ? "syncing..." : Status;
            if (!LastOk && !string.IsNullOrEmpty(LastResult)) return LastResult;
            if (LastSyncUnix > 0)
            {
                var t = DateTimeOffset.FromUnixTimeSeconds(LastSyncUnix).ToLocalTime();
                return "synced " + t.ToString("HH:mm");
            }
            return "not synced yet";
        }

        /// <summary>Main thread tick (DroidOverlay.Update): periodic background sync while logged in.</summary>
        public static void Tick()
        {
            if (!SteamAuth.LoggedIn) return;
            if (LaunchFlow.Active) return;              // the launch sequence drives the first sync
            if (Busy || _muteAuto) return;
            if (Time.realtimeSinceStartup < _nextPeriodic) return;
            _nextPeriodic = Time.realtimeSinceStartup + 25f;
            StartSync("periodic");
        }

        /// <summary>Starts a background sync unless one is already running.</summary>
        public static bool StartSync(string why)
        {
            if (string.IsNullOrEmpty(SteamAuth.RefreshToken)) return false;
            _muteAuto = false;
            lock (_lock)
            {
                if (Busy) return false;
                Busy = true;
            }
            Status = "starting...";
            var t = new Thread(() =>
            {
                try { RunSync(why); }
                catch (Exception e) { DroidLog.Write("cloud: sync crash: " + e); }
                finally { Busy = false; Status = ""; }
            }) { IsBackground = true, Name = "steam-cloud" };
            t.Start();
            return true;
        }

        /// <summary>
        /// Runs a sync on the calling thread (FinishLogin: pull/push saves before the gate lifts).
        /// Never throws; a cloud problem must not keep the player out of the game.
        /// </summary>
        public static void SyncBlocking(string why)
        {
            if (string.IsNullOrEmpty(SteamAuth.RefreshToken)) return;
            try
            {
                lock (_lock)
                {
                    if (Busy) return;
                    Busy = true;
                }
                RunSync(why);
            }
            catch (Exception e) { DroidLog.Write("cloud: sync: " + e); }
            finally { Busy = false; Status = ""; }
        }

        // ------------------------------------------------------------------ sync core

        enum Act { None, Download, Upload, Delete }

        static void RunSync(string why)
        {
            int up = 0, down = 0, deleted = 0, failed = 0;
            if (string.IsNullOrEmpty(SteamAuth.RefreshToken)) return;
            ulong sid = SteamAuth.SteamId;
            string statePath = StateFile(sid);
            var last = new Dictionary<string, JObject>();
            try
            {
                if (File.Exists(statePath))
                {
                    var st = JObject.Parse(File.ReadAllText(statePath));
                    if (st["files"] is JObject jf)
                        foreach (var p in jf.Properties())
                            if (p.Value is JObject o) last[p.Name] = o;
                }
            }
            catch (Exception e) { DroidLog.Write("cloud: state read: " + e.Message); }

            var newState = new JObject();
            try
            {
                // ---- phase 1: list the cloud files (one short CM session; not held while waiting for the player)
                Progress = 0f;
                Status = "Contacting Steam...";
                Dictionary<string, CloudFile> cloud;
                lock (SteamWorkshop.CmLock)
                using (var cm = SteamWorkshop.OpenCm())
                    cloud = EnumerateCloud(cm);

                Status = "Comparing saved games...";
                var local = ScanLocal(cloud);
                foreach (var kv in local)
                {
                    var lf = kv.Value;
                    JObject lj;
                    last.TryGetValue(kv.Key, out lj);
                    if (lj != null && (long?)lj["mtime"] == lf.Time && (long?)lj["size"] == lf.Size)
                        lf.Sha = (string)lj["sha"];
                    if (string.IsNullOrEmpty(lf.Sha))
                    {
                        try { lf.Sha = Sha1Hex(File.ReadAllBytes(lf.Path)); }
                        catch (Exception e) { DroidLog.Write("cloud: read " + kv.Key + ": " + e.Message); }
                    }
                }

                var names = new HashSet<string>(cloud.Keys);
                names.UnionWith(local.Keys);
                var plan = new Dictionary<string, Act>();
                var conflicts = new List<string>();
                foreach (var rel in names)
                {
                    CloudFile cf; cloud.TryGetValue(rel, out cf);
                    LocalFile lf; local.TryGetValue(rel, out lf);
                    JObject lj; last.TryGetValue(rel, out lj);
                    string lastSha = lj != null ? (string)lj["sha"] : null;
                    Act a = Act.None;
                    if (cf != null && lf != null)
                    {
                        if (SameSha(cf.Sha, lf.Sha)) a = Act.None;
                        else if (string.IsNullOrEmpty(lf.Sha)) a = Act.None;                 // unreadable local file: leave both alone
                        else if (lastSha == null) conflicts.Add(rel);                        // never synced on this device: ask the player
                        else
                        {
                            bool localChanged = !SameSha(lastSha, lf.Sha);
                            bool cloudChanged = !SameSha(lastSha, cf.Sha);
                            if (localChanged && !cloudChanged) a = Act.Upload;
                            else if (!localChanged && cloudChanged) a = Act.Download;
                            else conflicts.Add(rel);                                         // both sides moved: ask the player
                        }
                    }
                    else if (cf != null)
                    {
                        // local missing: deleted here since the last sync (cloud unchanged) -> delete cloud; otherwise restore
                        if (lastSha != null && SameSha(lastSha, cf.Sha)) a = Act.Delete;
                        else a = Act.Download;
                    }
                    else if (lf != null && !string.IsNullOrEmpty(lf.Sha)) a = Act.Upload;
                    plan[rel] = a;
                }

                if (conflicts.Count > 0)
                {
                    long cMax = 0, lMax = 0;
                    foreach (var rel in conflicts)
                    {
                        cMax = Math.Max(cMax, cloud[rel].Time);
                        lMax = Math.Max(lMax, local[rel].Time);
                    }
                    ConflictFileCount = conflicts.Count;
                    ConflictCloudTime = cMax;
                    ConflictLocalTime = lMax;
                    Interlocked.Exchange(ref _decision, -1);
                    _conflictEvent.Reset();
                    ConflictPending = true;
                    DroidLog.Write("cloud: conflict on " + conflicts.Count + " file(s) (" +
                                   string.Join(", ", conflicts.GetRange(0, Math.Min(6, conflicts.Count)).ToArray()) +
                                   (conflicts.Count > 6 ? "..." : "") + ") - waiting for the player's choice");
                    _conflictEvent.Wait();
                    int d = Interlocked.Exchange(ref _decision, -1);
                    ConflictPending = false;
                    if (d != 0 && d != 1)
                    {
                        _muteAuto = true;
                        LastOk = false;
                        LastSyncUnix = 0;
                        LastResult = "cloud sync cancelled (conflict not resolved)";
                        DroidLog.Write("cloud: conflict cancelled by the player - sync skipped");
                        return;
                    }
                    _muteAuto = false;
                    DroidLog.Write("cloud: conflict resolved - keeping " + (d == 0 ? "Cloud Save" : "Local Save"));
                    foreach (var rel in conflicts)
                        plan[rel] = d == 0 ? Act.Download : Act.Upload;
                }

                // ---- phase 2: carry out the plan (CM session for uploads / deletes)
                int totalOps = 0;
                foreach (var rel in names) if (plan[rel] != Act.None) totalOps++;
                int doneOps = 0;
                Progress = totalOps == 0 ? 1f : 0f;
                lock (SteamWorkshop.CmLock)
                using (var cm = SteamWorkshop.OpenCm())
                {
                    foreach (var rel in names)
                    {
                        Act a = plan[rel];
                        CloudFile cf; cloud.TryGetValue(rel, out cf);
                        LocalFile lf; local.TryGetValue(rel, out lf);
                        if (a == Act.None)
                        {
                            if (cf != null && lf != null && SameSha(cf.Sha, lf.Sha))
                                newState[rel] = Entry(lf.Sha, lf.Time, lf.Size);
                            continue;
                        }
                        if (a == Act.Download)
                        {
                            Status = "Downloading " + rel;
                            if (cf != null && Download(cf, ref failed))
                            {
                                down++;
                                var nl = StatLocal(rel);
                                if (nl != null) newState[rel] = Entry(nl.Sha ?? cf.Sha, nl.Time, nl.Size);
                            }
                            Progress = (float)(++doneOps) / totalOps;
                            continue;
                        }
                        if (a == Act.Upload)
                        {
                            Status = "Uploading " + rel;
                            if (lf != null && Upload(cm, CloudPrefix + rel, lf, ref failed))
                            {
                                up++;
                                var n2 = StatLocal(rel);
                                if (n2 != null) newState[rel] = Entry(n2.Sha ?? lf.Sha, n2.Time, n2.Size);
                            }
                            Progress = (float)(++doneOps) / totalOps;
                            continue;
                        }
                        if (a == Act.Delete)
                        {
                            Status = "Deleting " + rel;
                            if (cf != null && DeleteCloud(cm, cf.Full, ref failed)) deleted++;
                            Progress = (float)(++doneOps) / totalOps;
                            continue;
                        }
                    }
                }

                try
                {
                    Directory.CreateDirectory(LocalDir);
                    var state = new JObject { ["files"] = newState, ["saved"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
                    string tmp = statePath + ".tmp";
                    File.WriteAllText(tmp, state.ToString(Newtonsoft.Json.Formatting.None));
                    if (File.Exists(statePath)) File.Delete(statePath);
                    File.Move(tmp, statePath);
                }
                catch (Exception e) { DroidLog.Write("cloud: state write: " + e.Message); }

                LastOk = failed == 0;
                LastSyncUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                LastResult = LastOk ? "" : (failed + " cloud operation(s) failed - will retry");
                DroidLog.Write("cloud: sync (" + why + "): up " + up + ", down " + down + ", deleted " + deleted + ", failed " + failed);
            }
            catch (SteamWorkshop.CmLogonRefusedException e)
            {
                failed++;
                LastOk = false;
                LastResult = "Steam refused the login - sign in again";
                DroidLog.Write("cloud: " + e);
                SteamAuth.OnTokenRefused(e.EResult);
            }
            catch (Exception e)
            {
                failed++;
                LastOk = false;
                LastResult = "sync failed: " + e.Message;
                DroidLog.Write("cloud: sync failed: " + e);
            }
        }

        static JObject Entry(string sha, long mtime, long size)
        {
            return new JObject { ["sha"] = sha, ["mtime"] = mtime, ["size"] = size };
        }

        static Dictionary<string, CloudFile> EnumerateCloud(SteamWorkshop.CmSession cm)
        {
            var cloud = new Dictionary<string, CloudFile>();
            uint start = 0;
            for (int page = 0; page < 10; page++)
            {
                byte[] body = SteamWorkshop.Cat(
                    SteamWorkshop.EV(1, (ulong)AppId),
                    SteamWorkshop.EV(2, 1),                 // extended_details -> url, file_sha
                    SteamWorkshop.EV(3, 100),               // count
                    SteamWorkshop.EV(4, (ulong)start));     // start_index
                byte[] resp = cm.Request(EMsgServiceCall, body, "Cloud.EnumerateUserFiles#1");
                var fs = SteamWorkshop.Fields(resp);
                int got = 0;
                foreach (var f in fs)
                {
                    if (f.F != 1 || f.W != 2) continue;      // files
                    var lf = SteamWorkshop.Fields(f.Bytes);
                    string name = Utf8(SteamWorkshop.GetB(lf, 3));
                    if (!name.StartsWith(CloudPrefix, StringComparison.Ordinal)) continue;
                    string rel = name.Substring(CloudPrefix.Length);
                    if (rel.Length == 0 || rel.IndexOf('/') >= 0 || rel.IndexOf('\\') >= 0 || rel == "." || rel == "..") continue;
                    got++;
                    cloud[rel] = new CloudFile
                    {
                        Rel = rel,
                        Full = name,
                        Size = (long)SteamWorkshop.GetU(lf, 5),
                        Time = (long)SteamWorkshop.GetU(lf, 4),
                        Sha = NormalizeSha(SteamWorkshop.GetB(lf, 10)),
                        Url = Utf8(SteamWorkshop.GetB(lf, 6))
                    };
                }
                uint total = (uint)SteamWorkshop.GetU(fs, 2);
                start += (uint)Math.Max(1, got);
                if (got == 0 || start >= total) break;
            }
            return cloud;
        }

        static Dictionary<string, LocalFile> ScanLocal(Dictionary<string, CloudFile> cloud)
        {
            var local = new Dictionary<string, LocalFile>();
            try
            {
                foreach (var path in Directory.GetFiles(LocalDir))
                {
                    string name = Path.GetFileName(path);
                    if (!name.StartsWith(SlotPrefix, StringComparison.Ordinal) && !cloud.ContainsKey(name)) continue;
                    var fi = new FileInfo(path);
                    if (fi.Length == 0 && !cloud.ContainsKey(name) && !name.StartsWith(SlotPrefix, StringComparison.Ordinal)) continue;
                    local[name] = new LocalFile
                    {
                        Path = path,
                        Size = fi.Length,
                        Time = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds()
                    };
                }
            }
            catch (Exception e) { DroidLog.Write("cloud: scan local: " + e.Message); }
            return local;
        }

        static LocalFile StatLocal(string rel)
        {
            try
            {
                string path = Path.Combine(LocalDir, rel);
                if (!File.Exists(path)) return null;
                var fi = new FileInfo(path);
                return new LocalFile
                {
                    Path = path,
                    Size = fi.Length,
                    Time = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds(),
                    Sha = Sha1Hex(File.ReadAllBytes(path))
                };
            }
            catch { return null; }
        }

        static bool Download(CloudFile cf, ref int failed)
        {
            try
            {
                Status = "downloading " + cf.Rel + "...";
                if (string.IsNullOrEmpty(cf.Url)) { DroidLog.Write("cloud: download " + cf.Rel + ": no url"); failed++; return false; }
                string err;
                byte[] data = DroidHttp.Get(cf.Url, 180000, out err);
                if (err != null || data == null) { DroidLog.Write("cloud: download " + cf.Rel + ": " + err); failed++; return false; }
                if (cf.Size > 0 && data.Length != cf.Size) { DroidLog.Write("cloud: download " + cf.Rel + ": size " + data.Length + " != " + cf.Size); failed++; return false; }
                string sha = Sha1Hex(data);
                if (!string.IsNullOrEmpty(cf.Sha) && !SameSha(sha, cf.Sha)) { DroidLog.Write("cloud: download " + cf.Rel + ": sha mismatch"); failed++; return false; }
                string target = Path.Combine(LocalDir, cf.Rel);
                string tmp = target + ".steamtmp";
                File.WriteAllBytes(tmp, data);
                if (File.Exists(target)) File.Delete(target);
                File.Move(tmp, target);
                try { File.SetLastWriteTimeUtc(target, DateTimeOffset.FromUnixTimeSeconds(cf.Time).UtcDateTime); } catch { }
                DroidLog.Write("cloud: downloaded " + cf.Rel + " (" + data.Length + " B)");
                return true;
            }
            catch (Exception e)
            {
                failed++;
                DroidLog.Write("cloud: download " + cf.Rel + " failed: " + e.Message);
                return false;
            }
        }

        static bool Upload(SteamWorkshop.CmSession cm, string fullName, LocalFile lf, ref int failed)
        {
            try
            {
                string rel = Path.GetFileName(lf.Path);
                Status = "uploading " + rel + "...";
                byte[] data;
                // read; if the game changed the file while we read it, re-read once
                for (int attempt = 0; ; attempt++)
                {
                    data = File.ReadAllBytes(lf.Path);
                    var fi = new FileInfo(lf.Path);
                    long mt = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds();
                    if (attempt >= 1 || (fi.Length == data.Length && Math.Abs(mt - lf.Time) <= 1)) break;
                    lf.Size = fi.Length;
                    lf.Time = mt;
                }
                string sha = Sha1Hex(data);
                byte[] shaRaw;
                if (HexToRaw(sha, out shaRaw) == null) { failed++; return false; }

                byte[] req = SteamWorkshop.Cat(
                    SteamWorkshop.EV(1, (ulong)AppId),
                    SteamWorkshop.EV(2, (ulong)data.Length),     // file_size
                    SteamWorkshop.EV(3, (ulong)data.Length),     // raw_file_size
                    SteamWorkshop.EB(4, shaRaw),                 // file_sha (20 bytes)
                    SteamWorkshop.EV(5, (ulong)lf.Time),         // time_stamp
                    SteamWorkshop.ES(6, fullName),               // filename
                    SteamWorkshop.EV(7, PlatformsToSyncWindows), // platforms_to_sync
                    SteamWorkshop.EV(10, 0),                     // can_encrypt
                    SteamWorkshop.EV(11, 0),                     // is_shared_file
                    SteamWorkshop.EV(13, 0));                    // upload_batch_id
                byte[] resp = cm.Request(EMsgServiceCall, req, "Cloud.ClientBeginFileUpload#1");
                var fs = SteamWorkshop.Fields(resp);
                int blocks = 0, ok = 0;
                foreach (var f in fs)
                {
                    if (f.F != 2 || f.W != 2) continue;      // block_requests
                    blocks++;
                    var bf = SteamWorkshop.Fields(f.Bytes);
                    string host = Utf8(SteamWorkshop.GetB(bf, 1));
                    string path = Utf8(SteamWorkshop.GetB(bf, 2));
                    bool https = SteamWorkshop.GetU(bf, 3) != 0;
                    long off = (long)SteamWorkshop.GetU(bf, 6);
                    long len = (long)SteamWorkshop.GetU(bf, 7);
                    byte[] explicitData = SteamWorkshop.GetB(bf, 8);
                    var headers = new Dictionary<string, string>();
                    foreach (var h in bf)
                    {
                        if (h.F != 5 || h.W != 2) continue;  // request_headers { name 1, value 2 }
                        var hf = SteamWorkshop.Fields(h.Bytes);
                        string hn = Utf8(SteamWorkshop.GetB(hf, 1)), hv = Utf8(SteamWorkshop.GetB(hf, 2));
                        if (hn.Length > 0) headers[hn] = hv;
                    }
                    byte[] blockData;
                    if (explicitData != null) blockData = explicitData;
                    else
                    {
                        if (off < 0 || len < 0 || off + len > data.Length) { DroidLog.Write("cloud: upload " + rel + ": bad block"); continue; }
                        blockData = new byte[len];
                        Array.Copy(data, (int)off, blockData, 0, (int)len);
                    }
                    string url = (https ? "https://" : "http://") + host + path;
                    var r = DroidHttp.Put(url, blockData, headers, 180000);
                    if (r.Error == null && r.StatusCode >= 200 && r.StatusCode < 300) ok++;
                    else DroidLog.Write("cloud: upload " + rel + " block: " + (r.Error ?? ("http " + r.StatusCode)));
                }
                if (blocks == 0 || ok != blocks) { failed++; DroidLog.Write("cloud: upload " + rel + ": " + ok + "/" + blocks + " block(s) ok"); return false; }

                byte[] creq = SteamWorkshop.Cat(
                    SteamWorkshop.EV(1, 1),                      // transfer_succeeded
                    SteamWorkshop.EV(2, (ulong)AppId),
                    SteamWorkshop.EB(3, shaRaw),
                    SteamWorkshop.ES(4, fullName));
                byte[] cresp = cm.Request(EMsgServiceCall, creq, "Cloud.ClientCommitFileUpload#1");
                bool committed = SteamWorkshop.GetU(SteamWorkshop.Fields(cresp), 1) != 0;
                if (!committed) { failed++; DroidLog.Write("cloud: upload " + rel + ": commit refused"); return false; }
                DroidLog.Write("cloud: uploaded " + rel + " (" + data.Length + " B)");
                // record the new local sha/time so the state file matches
                lf.Sha = sha;
                try { File.SetLastWriteTimeUtc(lf.Path, DateTimeOffset.FromUnixTimeSeconds(lf.Time).UtcDateTime); } catch { }
                return true;
            }
            catch (Exception e)
            {
                failed++;
                DroidLog.Write("cloud: upload " + fullName + " failed: " + e.Message);
                return false;
            }
        }

        static bool DeleteCloud(SteamWorkshop.CmSession cm, string fullName, ref int failed)
        {
            try
            {
                Status = "deleting " + Path.GetFileName(fullName) + "...";
                byte[] req = SteamWorkshop.Cat(
                    SteamWorkshop.ES(1, fullName),
                    SteamWorkshop.EV(2, (ulong)AppId));
                cm.Request(EMsgServiceCall, req, "Cloud.Delete#1");
                DroidLog.Write("cloud: deleted " + fullName);
                return true;
            }
            catch (Exception e)
            {
                failed++;
                DroidLog.Write("cloud: delete " + fullName + " failed: " + e.Message);
                return false;
            }
        }
    }
}
#endif
