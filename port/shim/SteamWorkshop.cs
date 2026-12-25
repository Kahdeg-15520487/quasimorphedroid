using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;
using ZstdSharp;

namespace QuasimorphDroid
{
    /// <summary>
    /// On-device Steam Workshop downloader for Quasimorph (app 2059170), anonymously.
    ///
    /// SteamCMD and WorkshopDL are desktop tools (x86/x64, Win32 or Linux); there is no Steam client
    /// on Android. This does the same download anonymously over HTTPS + a Steam CM WebSocket:
    ///   1. ISteamRemoteStorage/GetPublishedFileDetails (Web API, no key) -> hcontent_file (manifest id)
    ///   2. anonymous CM logon (CMsgClientLogon, EMsg 5514) on a websocket from GetCMListForConnect
    ///   3. CMsgClientGetDepotDecryptionKey (EMsg 5438) for the game's depot (= app id): AES-256 key
    ///   4. ContentServerDirectory.GetManifestRequestCode#1 (service RPC EMsg 151)
    ///   5. GET https://&lt;cdn&gt;/depot/&lt;depot&gt;/manifest/&lt;id&gt;/5/&lt;code&gt; (zipped ContentManifest)
    ///      and /depot/&lt;depot&gt;/chunk/&lt;sha1-hex&gt; chunks, AES-256-CBC decrypted, VZstd/VZip/ZIP
    ///      decompressed, Adler-32/SHA-1 verified, written to PortMods/&lt;item id&gt;/.
    /// Protocol notes: PyXiion/PxSteamDL (C++). Networking goes through DroidHttp (UnityWebRequest),
    /// because Mono's managed HTTP has no working TLS in the Unity Android player.
    /// </summary>
    public static class SteamWorkshop
    {
        /// <summary>Steam refused the logon (the token is not good any more). Carries the EResult.</summary>
        internal sealed class CmLogonRefusedException : Exception
        {
            public readonly int EResult;
            public CmLogonRefusedException(int er) : base("Steam logon refused (EResult " + er + ")") { EResult = er; }
        }

        public const int AppId = 2059170;
        const int EMsgServiceCall = 151, EMsgLogonResp = 751, EMsgLoggedOff = 757, EMsgGetDepotKey = 5438, EMsgLogon = 5514;
        const int EMsgGetAppOwnershipTicket = 857;   // -> 858 CMsgClientGetAppOwnershipTicketResponse { eresult 1, app_id 2, ticket 3 }
        const long NoJob = ~0L;

        // --- state the UI reads (written by the worker thread) ---
        public static volatile bool Busy;
        public static volatile string Status = "";
        public static volatile float Progress;
        public static volatile string Result;
        public static volatile bool ResultOk;
        public static long LastId;
        public static string LastTitle = "";

        /// <summary>Live title while busy (set once the item details arrived).</summary>
        public static volatile string ItemTitle = "";

        public static string PortModsDir => Path.Combine(Application.persistentDataPath, "PortMods");

        public static string ParseItemId(string input)
        {
            if (string.IsNullOrEmpty(input)) return null;
            var m = Regex.Match(input, @"[?&]id=(\d{4,20})");
            if (m.Success) return m.Groups[1].Value;
            m = Regex.Match(input, @"\d{4,20}");
            return m.Success ? m.Value : null;
        }

        /// <summary>Starts a download on a worker thread. Returns false when one is already running.</summary>
        public static bool Start(string input)
        {
            string id = ParseItemId(input);
            if (id == null)
            {
                ResultOk = false;
                Result = "No Workshop item id in '" + input + "' (paste a steamcommunity.com/sharedfiles/filedetails/?id=... link or the number).";
                return false;
            }
            if (Busy) return false;
            Busy = true;
            Result = null;
            Progress = 0f;
            Status = "Starting...";
            ItemTitle = "";
            LastId = long.Parse(id);
            var t = new Thread(() => Worker(id)) { IsBackground = true, Name = "workshop-download" };
            t.Start();
            return true;
        }

        /// <summary>
        /// Startup hook: if persistentDataPath/.mod-download exists, its first line is a link/id and the
        /// downloader starts it (handy with adb: echo 3780078201 &gt; .mod-download).
        /// </summary>
        public static void CheckAutoFile()
        {
            try
            {
                string p = Path.Combine(Application.persistentDataPath, ".mod-download");
                if (!File.Exists(p)) return;
                string text = File.ReadAllText(p).Trim();
                File.Delete(p);
                if (text.Length == 0) return;
                DroidLog.Write("workshop: .mod-download -> " + text);
                Start(text);
            }
            catch (Exception e) { DroidLog.Write("workshop: auto file: " + e.Message); }
        }

        static void SetStatus(string s) { Status = s; }

        // ------------------------------------------------------------------ item install core (manual + subscriptions)

        /// <summary>
        /// Only one CM session at a time: Steam logs the earlier connection off ("Steam logged us off")
        /// when the same token logs on twice from the same device/IP at once - the ownership check, the
        /// cloud sync and the subscription sync all open CM sessions, so they take turns.
        /// </summary>
        internal static readonly object CmLock = new object();

        internal sealed class ItemInfo
        {
            public long ItemId;
            public string Title = "";
            public ulong ManifestId;
            public string FileUrl = "";
            public string FileName = "";
            public uint FileSize;
            public long TimeUpdated;
        }

        /// <summary>Steam Web API GetPublishedFileDetails -> the mod's title, SteamPipe manifest id (hcontent_file) etc.</summary>
        internal static ItemInfo FetchItemInfo(long itemId)
        {
            string form = "itemcount=1&publishedfileids%5B0%5D=" + itemId;
            string details = DroidHttp.PostForm("https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/", form);
            var entry = JObject.Parse(details)["response"]?["publishedfiledetails"]?[0];
            if (entry == null) throw new Exception("Steam returned no details");
            long result = (long?)entry["result"] ?? 0;
            if (result != 1) throw new Exception("Steam rejected the item (result " + result + ") - deleted or hidden?");
            long appId = (long?)entry["consumer_app_id"] ?? AppId;
            if (appId != AppId)
                throw new Exception("This is a workshop item for app " + appId + ", not Quasimorph (" + AppId + ")");
            return new ItemInfo
            {
                ItemId = itemId,
                Title = (string)entry["title"] ?? itemId.ToString(),
                ManifestId = ulong.TryParse((string)entry["hcontent_file"] ?? "0", out var m) ? m : 0,
                FileUrl = (string)entry["file_url"] ?? "",
                FileName = (string)entry["filename"] ?? "",
                FileSize = (uint?)(entry["file_size"]) ?? 0,
                TimeUpdated = (long?)(entry["time_updated"]) ?? 0
            };
        }

        /// <summary>
        /// Downloads one Workshop item with the given CM session and installs it into PortMods/&lt;id&gt;
        /// (staging then move). Throws on any failure; never leaves a partial folder behind.
        /// Returns false (with bundledAs = the bundled folder) without installing when the item is
        /// already bundled in the APK: bundled mods (e.g. the port's fixed Crynano_ModConfigMenu) are
        /// never overwritten by a downloaded/Workshop copy.
        /// </summary>
        internal static bool InstallItem(CmSession cm, ItemInfo info, Action<string, float> report, out string bundledAs)
        {
            bundledAs = null;
            string id = info.ItemId.ToString();
            // a bundled folder is named by UniqueModName (listed in .bundle-list); never replace it
            if (Array.IndexOf(BundledFolderNames(), id) >= 0)
            {
                bundledAs = id;
                DroidLog.Write("workshop: item " + id + " '" + info.Title + "' is a bundled folder - keeping the bundled copy");
                return false;
            }
            DroidLog.Write("workshop: item " + id + " '" + info.Title + "' manifest " + info.ManifestId);
            string staging = Path.Combine(Application.persistentDataPath, "PortMods.dl-" + id);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            try
            {
                if (info.ManifestId == 0)
                {
                    if (string.IsNullOrEmpty(info.FileUrl)) throw new Exception("Item has neither SteamPipe manifest nor file URL");
                    report?.Invoke("Downloading " + info.Title + "...", 0f);
                    string error;
                    var bytes = DroidHttp.Get(info.FileUrl, 120000, out error);
                    if (error != null) throw new Exception(error);
                    string safe = Path.GetFileName(info.FileName.Replace('\\', '/'));
                    if (string.IsNullOrEmpty(safe)) safe = "item.zip";
                    File.WriteAllBytes(Path.Combine(staging, safe), bytes);
                }
                else
                {
                    DownloadSteamPipe(cm, AppId, info.ManifestId, staging, info.Title, report);
                }
                // Bundled mods win: if this item's modmanifest UniqueModName equals a bundled folder
                // (Crynano_ModConfigMenu, ItemIntelligence, simple_minimap ...), do not install a
                // second folder with the same unique name - keep the bundled (fixed) one.
                string stagedUnique = ReadUniqueModName(staging);
                if (!string.IsNullOrEmpty(stagedUnique))
                {
                    var bnames = BundledUniqueNames();
                    if (bnames.TryGetValue(stagedUnique, out string keptBundled))
                    {
                        bundledAs = keptBundled;
                        DroidLog.Write("workshop: item " + id + " '" + info.Title + "' (" + stagedUnique + ") is bundled as '" + keptBundled + "' - keeping the bundled copy, not installing the downloaded one");
                        try { Directory.Delete(staging, true); } catch { }
                        return false;
                    }
                }
                // mods ship Windows-built AssetBundles: retarget them to Android before installing
                // (Unity's Android player refuses BuildTarget 5 bundles - ModConfigMenu's assets broke
                // the main menu until this patch).
                int retargeted = ModRetarget.RetargetFolder(staging);
                string target = Path.Combine(PortModsDir, id);
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.CreateDirectory(PortModsDir);
                Directory.Move(staging, target);
                if (retargeted > 0) DroidLog.Write("workshop: retargeted " + retargeted + " mod bundle(s) for " + id);
                LastTitle = info.Title;
                DroidLog.Write("workshop: installed " + id + " -> " + target);
                return true;
            }
            catch
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                throw;
            }
        }

        static void Worker(string id)
        {
            try
            {
                long itemId = long.Parse(id);
                if (!SteamAuth.LoggedIn || string.IsNullOrEmpty(SteamAuth.RefreshToken))
                    throw new Exception("Sign in to Steam first (the workshop downloader is disabled in the mono arm64m steam build without a login).");
                SetStatus("Fetching item details...");
                var info = FetchItemInfo(itemId);
                ItemTitle = info.Title;

                lock (CmLock)
                {
                    using (var cm = OpenCm())
                    {
                        if (!InstallItem(cm, info, (s, p) =>
                        {
                            if (!string.IsNullOrEmpty(s)) SetStatus(s);
                            if (p >= 0f && p <= 1f) Progress = p;
                        }, out string keptBundled))
                        {
                            Progress = 1f;
                            ResultOk = true;
                            Result = "'" + info.Title + "' is bundled in the APK as '" + keptBundled + "' - the bundled (fixed) copy is kept and was not overwritten.";
                            DroidLog.Write("workshop: GET MODS " + id + " kept bundled '" + keptBundled + "'");
                            return;
                        }
                    }
                }
                Progress = 1f;
                ResultOk = true;
                Result = "Installed '" + info.Title + "' into PortMods/" + id + ". Restart the game to load it.";
            }
            catch (CmLogonRefusedException e)
            {
                ResultOk = false;
                Result = SteamAuth.IsRefusal(e.EResult)
                    ? "Steam refused the login (EResult " + e.EResult + "). Sign in again."
                    : "Steam could not check the login right now (EResult " + e.EResult + "). Try again.";
                SteamAuth.OnTokenRefused(e.EResult);
                DroidLog.Write("workshop: download failed: " + e);
            }
            catch (Exception e)
            {
                ResultOk = false;
                Result = e.Message;
                DroidLog.Write("workshop: download failed: " + e);
            }
            finally
            {
                Busy = false;
                SetStatus("");
            }
        }

        /// <summary>Opens the CM session for the current build: token logon in the steam build, anonymous otherwise.</summary>
        internal static CmSession OpenCm()
        {
            var cm = new CmSession();
            try
            {
                cm.ConnectWithToken(SteamAuth.RefreshToken, SteamAuth.AccountName, SteamAuth.SteamId);
                return cm;
            }
            catch
            {
                try { cm.Dispose(); } catch { }
                throw;
            }
        }

        static void DownloadSteamPipe(CmSession cm, long appId, ulong manifestId, string outDir, string title, Action<string, float> report)
        {
            if (report == null) report = (s, p) => { };
            uint depot = (uint)appId;

            report("Requesting depot key...", -1f);
            var kbody = cm.Request(EMsgGetDepotKey, Cat(EV(1, depot), EV(2, (ulong)appId)));
            var kf = Fields(kbody);
            if (GetU(kf, 1, 1) != 1) throw new Exception("depot key refused (EResult " + GetU(kf, 1) + ")");
            byte[] key = GetB(kf, 3);
            if (key == null || key.Length != 32) throw new Exception("depot key has unexpected length");

            report("Requesting manifest code...", -1f);
            var rcbody = cm.Request(EMsgServiceCall,
                Cat(EV(1, (ulong)appId), EV(2, depot), EV(3, (ulong)manifestId)),
                "ContentServerDirectory.GetManifestRequestCode#1");
            ulong code = GetU(Fields(rcbody), 1);
            if (code == 0) throw new Exception("manifest request code is zero");

            report("Getting CDN servers...", -1f);
            var hosts = FetchCdnHosts(depot);
            if (hosts.Count == 0) throw new Exception("no Steam CDN servers for this app");

            byte[] cdnGet(string path, int timeoutMs)
            {
                string last = null;
                int tries = Math.Min(hosts.Count, 6);
                for (int i = 0; i < tries; i++)
                {
                    string err;
                    var b = DroidHttp.Get("https://" + hosts[i] + path, timeoutMs, out err);
                    if (err == null && b != null) return b;
                    last = err;
                }
                throw new Exception("CDN failed: " + last);
            }

            report("Downloading manifest...", -1f);
            byte[] manzip = cdnGet("/depot/" + depot + "/manifest/" + manifestId + "/5/" + code, 60000);
            var files = ParseManifest(manzip, key, depot, manifestId);

            int totalChunks = 0;
            foreach (var fl in files) totalChunks += fl.Chunks.Count;
            int doneChunks = 0;
            int doneFiles = 0;

            foreach (var fl in files)
            {
                report("Downloading " + title + " (" + (doneFiles + 1) + "/" + files.Count + ")",
                    totalChunks > 0 ? (float)doneChunks / totalChunks : 0f);
                string target = Path.Combine(outDir, fl.Name.Replace('/', Path.DirectorySeparatorChar));
                string parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                byte[] data = new byte[fl.Size];
                foreach (var ch in fl.Chunks)
                {
                    string hex = Hex(ch.Sha);
                    byte[] raw = cdnGet("/depot/" + depot + "/chunk/" + hex, 120000);
                    if (raw.Length != ch.Comp) throw new Exception("chunk " + hex + ": size mismatch " + raw.Length + " != " + ch.Comp);
                    byte[] dec = DecodeChunk(raw, key, ch.Orig, ch.Checksum);
                    Array.Copy(dec, 0, data, (long)ch.Offset, dec.Length);
                    doneChunks++;
                    if (totalChunks > 0) report(null, (float)doneChunks / totalChunks);
                }
                if (fl.Sha != null && !Sha1(data).SequenceEqual(fl.Sha))
                    throw new Exception("file '" + fl.Name + "': SHA-1 mismatch");
                File.WriteAllBytes(target, data);
                doneFiles++;
            }
            report(null, 1f);
        }

        static List<string> FetchCdnHosts(uint depot)
        {
            var hosts = new List<string>();
            string json = DroidHttp.GetText("https://api.steampowered.com/IContentServerDirectoryService/GetServersForSteamPipe/v1/?cell_id=0&max_servers=20");
            var servers = JObject.Parse(json)["response"]?["servers"] as JArray;
            if (servers == null) return hosts;
            foreach (var s in servers)
            {
                string type = (string)s["type"] ?? "";
                string https = (string)s["https_support"] ?? "";
                if (type != "SteamCache" && type != "CDN") continue;
                if (https != "mandatory" && https != "preferred" && https != "optional") continue;
                string host = (string)s["host"] ?? "";
                if (host.Length == 0) continue;
                bool safe = true;
                foreach (char c in host)
                    if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '-'))
                        safe = false;
                if (!safe) continue;
                var allowed = s["allowed_app_ids"] as JArray;
                if (allowed != null && allowed.Count > 0)
                {
                    bool ok = false;
                    foreach (var a in allowed)
                        if (a.Type == JTokenType.Integer && (uint)a == depot) ok = true;
                    if (!ok) continue;
                }
                hosts.Add(host);
            }
            return hosts;
        }

        /// <summary>
        /// Logs on with a refresh token and asks Steam whether the account owns Quasimorph
        /// (CMsgClientGetAppOwnershipTicket, EMsg 857 -> 858; eresult 1 + ticket = owned).
        /// Returns 0 when the logon worked (ownership is in <paramref name="ownEresult"/>), &gt;0 when
        /// Steam refused the logon (that EResult), -1 when Steam could not be reached and -2 when the
        /// data pack/runtime profile is incompatible (never reported as an ownership failure).
        /// </summary>
        public static int LogonAndCheckOwnership(string token, string accountName, ulong steamid, out int ownEresult)
        {
            ownEresult = 0;
            if (!RuntimeProfile.Ok)
            {
                DroidLog.Write("workshop: ownership check skipped: " + RuntimeProfile.Message);
                return -2;
            }
            if (string.IsNullOrEmpty(token)) return 5;
            try
            {
                lock (CmLock)
                {
                    using (var cm = new CmSession())
                    {
                        try
                        {
                            cm.ConnectWithToken(token, accountName, steamid);
                        }
                        catch (CmLogonRefusedException r) { return r.EResult; }
                        var body = cm.Request(EMsgGetAppOwnershipTicket, EV(1, (ulong)AppId));
                        var f = Fields(body);
                        ownEresult = (int)GetU(f, 1, 2);
                        int respAppId = (int)GetU(f, 2, 0);
                        byte[] ticket = GetB(f, 3);
                        int ticketLen = ticket?.Length ?? 0;
                        DroidLog.Write("workshop: app ownership " + AppId + " -> EResult " + ownEresult + ", ticket " + ticketLen + " bytes");
                        if (respAppId != 0 && respAppId != AppId)
                        {
                            DroidLog.Write("workshop: ownership app mismatch (" + respAppId + ")");
                            ownEresult = 0;
                        }
                        if (ownEresult == 1 && ticketLen < 32)
                        {
                            DroidLog.Write("workshop: ownership ticket missing for app " + AppId);
                            ownEresult = 0;
                        }
                        if (ownEresult == 1 && !SteamAuth.CommitOwnership(ticket, steamid, AppId))
                        {
                            ownEresult = 0;
                        }
                        return 0;
                    }
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("workshop: ownership check: " + e.GetType().Name + ": " + e.Message);
                return -1;
            }
        }

        /// <summary>True when an ownership EResult means "this account does not own the app" (not a transient error).</summary>
        public static bool IsOwnershipRefusal(int ownEresult)
        {
            switch (ownEresult)
            {
                case 1: case 20: case 48: case 3: case 10: case 84: case 87: case 2:
                    return false;
                default:
                    return ownEresult > 0;
            }
        }

        // ------------------------------------------------------------------ bundled mod folders

        static string[] BundledFolderNames()
        {
            try
            {
                string list = Path.Combine(PortModsDir, ".bundle-list");
                if (!File.Exists(list)) return new string[0];
                return File.ReadAllLines(list);
            }
            catch { return new string[0]; }
        }

        static string ReadUniqueModName(string dir)
        {
            try
            {
                string mf = Path.Combine(dir, "modmanifest.json");
                if (!File.Exists(mf)) return null;
                var j = JObject.Parse(File.ReadAllText(mf));
                string name = (string)j["UniqueModName"];
                return string.IsNullOrEmpty(name) ? null : name.Trim();
            }
            catch { return null; }
        }

        /// <summary>UniqueModName -> bundled folder name for every folder in .bundle-list (the APK's mods.zip).</summary>
        static Dictionary<string, string> BundledUniqueNames()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in BundledFolderNames())
            {
                string n = b == null ? null : b.Trim();
                if (string.IsNullOrEmpty(n)) continue;
                string u = ReadUniqueModName(Path.Combine(PortModsDir, n)) ?? n;
                if (!d.ContainsKey(u)) d[u] = n;
            }
            return d;
        }

        // ------------------------------------------------------------------ subscribed items (steam build)

        public static volatile bool SyncBusy;
        public static volatile string SyncStatus = "";
        public static volatile float SyncProgress;
        public static volatile string SyncResult;       // full result text (panel / status line)
        public static volatile string SyncSummary;      // counts only, e.g. "Subscribed mods: 2 installed, 0 updated, 10 up to date"
        public static volatile bool SyncResultOk;

        const string SubscribedStateFile = ".subscribed.json";

        /// <summary>One-line subscribed-mods status for the overlay's mods panel.</summary>
        public static string SubscriptionStatusLine()
        {
            if (SyncBusy) return string.IsNullOrEmpty(SyncStatus) ? "syncing..." : SyncStatus;
            if (!string.IsNullOrEmpty(SyncResult)) return SyncResultOk ? "last sync ok - restart to load changes" : SyncResult;
            return "not synced yet";
        }

        static long NowUnix() { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }

        /// <summary>The account's subscribed Workshop items for Quasimorph (PublishedFile.GetUserFiles, type mysubscriptions).</summary>
        internal static List<ulong> FetchSubscribedIds(CmSession cm)
        {
            var ids = new List<ulong>();
            for (int page = 1; page <= 20; page++)
            {
                byte[] body = Cat(
                    EF64(1, SteamAuth.SteamId),
                    EV(2, (ulong)AppId),
                    EV(4, (ulong)page),          // page
                    EV(5, 100),                  // numperpage
                    ES(6, "mysubscriptions"));
                byte[] resp = cm.Request(EMsgServiceCall, body, "PublishedFile.GetUserFiles#1");
                var fs = Fields(resp);
                uint total = (uint)GetU(fs, 1);
                int foundOnPage = 0;
                foreach (var f in fs)
                {
                    if (f.F != 3 || f.W != 2) continue;      // publishedfiledetails
                    foundOnPage++;
                    ulong id = GetU(Fields(f.Bytes), 2);     // publishedfileid
                    if (id != 0 && !ids.Contains(id)) ids.Add(id);
                }
                if (foundOnPage == 0 || ids.Count >= total) break;
            }
            return ids;
        }

        /// <summary>
        /// Syncs the logged-in account's subscribed mods into PortMods/: downloads missing ones and
        /// updates ones changed since the last sync (state in PortMods/.subscribed.json), removes the
        /// folders it installed for items that were unsubscribed, and leaves bundled / hand-copied
        /// folders alone (an existing folder without state is adopted without re-downloading).
        /// </summary>
        public static bool StartSubscriptionSync()
        {
            if (!SteamAuth.LoggedIn || string.IsNullOrEmpty(SteamAuth.RefreshToken))
            {
                SyncResultOk = false;
                SyncResult = "Sign in to Steam first.";
                return false;
            }
            if (SyncBusy) return false;
            SyncBusy = true;
            SyncResult = null;
            SyncSummary = null;
            SyncProgress = 0f;
            SyncStatus = "Checking subscriptions...";
            var t = new Thread(SubscriptionWorker) { IsBackground = true, Name = "workshop-subs" };
            t.Start();
            return true;
        }

        static float _nextSubsSync;

        /// <summary>Main thread: retry the subscription sync (e.g. after an offline/failed start) until it succeeds once.</summary>
        public static void TickSubscriptions()
        {
            if (!SteamAuth.LoggedIn || SyncBusy || LaunchFlow.Active) return;
            if (SyncSummary != null && SyncResultOk) return;
            if (SyncResult != null && SyncResultOk) return;
            if (Time.realtimeSinceStartup < _nextSubsSync) return;
            _nextSubsSync = Time.realtimeSinceStartup + 90f;
            StartSubscriptionSync();
        }

        /// <summary>
        /// Bundled folders in the APK (mods.zip -> PortMods/&lt;UniqueModName&gt;, listed in
        /// .bundle-list) always win: they carry the port's fixes (the fixed Crynano_ModConfigMenu /
        /// MCM build) and are never overwritten or deleted by the subscribed-mods sync. The game
        /// refuses two folders with the same modmanifest UniqueModName ("duplicate unique mod name"),
        /// so a managed subscribed copy (PortMods/&lt;item id&gt;) whose UniqueModName equals a
        /// bundled folder's is removed and its state entry records {"bundled": true,
        /// "bundledAs": folder} so the next syncs skip it.
        /// </summary>
        static void DedupeBundledFolders(JObject items)
        {
            var bundled = BundledUniqueNames();
            if (bundled.Count == 0) return;
            var bundledFolders = new HashSet<string>(BundledFolderNames());
            var managed = new List<KeyValuePair<string, JObject>>();
            foreach (var p in items.Properties())
            {
                var e = p.Value as JObject;
                if (e == null || (bool?)e["adopted"] == true || (bool?)e["bundled"] == true) continue;
                managed.Add(new KeyValuePair<string, JObject>(p.Name, e));
            }
            foreach (var kv in managed)
            {
                string sid = kv.Key;
                if (bundledFolders.Contains(sid)) continue;      // never touch a bundled folder
                string dir = Path.Combine(PortModsDir, sid);
                string u = ReadUniqueModName(dir);
                if (string.IsNullOrEmpty(u) || !bundled.TryGetValue(u, out string kept)) continue;
                if (kept == sid) continue;
                try
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    kv.Value["bundled"] = true;
                    kv.Value["bundledAs"] = kept;
                    DroidLog.Write("workshop: dedupe - removed subscribed copy '" + sid + "' (" + u + "), keeping bundled folder '" + kept + "'");
                }
                catch (Exception ex) { DroidLog.Write("workshop: dedupe '" + sid + "': " + ex.Message); }
            }
        }

        static void SubscriptionWorker()
        {
            int installed = 0, updated = 0, upToDate = 0, adopted = 0, keptBundledCount = 0, removed = 0, failed = 0;
            try
            {
                string statePath = Path.Combine(PortModsDir, SubscribedStateFile);
                JObject items = null;
                try
                {
                    if (File.Exists(statePath))
                    {
                        var state = JObject.Parse(File.ReadAllText(statePath));
                        items = state["items"] as JObject;
                    }
                }
                catch (Exception e) { DroidLog.Write("workshop: subscribed state: " + e.Message); }
                if (items == null) items = new JObject();

                lock (CmLock)
                using (var cm = OpenCm())
                {
                    var ids = FetchSubscribedIds(cm);
                    DroidLog.Write("workshop: subscriptions: account has " + ids.Count + " subscribed item(s)");
                    var subscribed = new HashSet<ulong>(ids);
                    var bundledFolders = new HashSet<string>(BundledFolderNames());
                    var bundledNames = BundledUniqueNames();

                    for (int i = 0; i < ids.Count; i++)
                    {
                        ulong id = ids[i];
                        string sid = id.ToString();
                        SyncStatus = "Subscribed (" + (i + 1) + "/" + ids.Count + "): checking " + sid;
                        SyncProgress = ids.Count > 0 ? (float)i / ids.Count : 0f;
                        try
                        {
                            var info = FetchItemInfo((long)id);
                            var entry = items[sid] as JObject;
                            string knownManifest = (string)entry?["manifest"];
                            bool knownAdopted = entry != null && (bool?)entry["adopted"] == true;
                            bool knownBundled = entry != null && (bool?)entry["bundled"] == true;
                            string knownBundledAs = (string)entry?["bundledAs"];
                            // already resolved to a bundled mod that is still there: skip (never touch it)
                            if (knownBundled && !string.IsNullOrEmpty(knownBundledAs))
                            {
                                if (bundledFolders.Contains(knownBundledAs) || File.Exists(Path.Combine(PortModsDir, knownBundledAs, "modmanifest.json")))
                                {
                                    upToDate++;
                                    continue;
                                }
                            }
                            string dir = Path.Combine(PortModsDir, sid);
                            bool have = Directory.Exists(dir) && File.Exists(Path.Combine(dir, "modmanifest.json"));
                            if (have && !knownAdopted && !bundledFolders.Contains(sid))
                            {
                                // a managed subscribed copy that duplicates a bundled folder: bundled wins
                                string haveUnique = ReadUniqueModName(dir);
                                if (!string.IsNullOrEmpty(haveUnique) && bundledNames.TryGetValue(haveUnique, out string keptFolder) && keptFolder != sid)
                                {
                                    try
                                    {
                                        Directory.Delete(dir, true);
                                        DroidLog.Write("workshop: subscribed " + sid + " '" + info.Title + "' duplicates bundled '" + keptFolder + "' - removed subscribed copy, keeping bundled");
                                        items[sid] = new JObject
                                        {
                                            ["manifest"] = info.ManifestId.ToString(),
                                            ["title"] = info.Title,
                                            ["time"] = NowUnix(),
                                            ["bundled"] = true,
                                            ["bundledAs"] = keptFolder
                                        };
                                        keptBundledCount++;
                                        continue;
                                    }
                                    catch (Exception ex)
                                    {
                                        DroidLog.Write("workshop: subscribed " + sid + " duplicate bundled '" + keptFolder + "' remove failed: " + ex.Message);
                                        throw;
                                    }
                                }
                            }
                            if (have && knownManifest == info.ManifestId.ToString()) { upToDate++; continue; }
                            if (have && knownManifest == null)
                            {
                                // existing folder we did not download (bundled by the APK or copied in):
                                // adopt its current revision; never re-download or delete it
                                items[sid] = new JObject
                                {
                                    ["manifest"] = info.ManifestId.ToString(),
                                    ["title"] = info.Title,
                                    ["time"] = NowUnix(),
                                    ["adopted"] = true
                                };
                                adopted++;
                                DroidLog.Write("workshop: subscribed " + sid + " '" + info.Title + "' already present - adopted");
                                continue;
                            }
                            int idx = i;
                            bool installedNew = InstallItem(cm, info, (s, p) =>
                            {
                                if (!string.IsNullOrEmpty(s)) SyncStatus = "Subscribed (" + (idx + 1) + "/" + ids.Count + "): " + s;
                                if (p >= 0f && p <= 1f) SyncProgress = ids.Count > 0 ? ((float)idx + p) / ids.Count : 0f;
                            }, out string keptBundled);
                            if (!installedNew)
                            {
                                // the item is bundled in the APK under another name: bundled wins
                                items[sid] = new JObject
                                {
                                    ["manifest"] = info.ManifestId.ToString(),
                                    ["title"] = info.Title,
                                    ["time"] = NowUnix(),
                                    ["bundled"] = true,
                                    ["bundledAs"] = keptBundled
                                };
                                keptBundledCount++;
                                DroidLog.Write("workshop: subscribed " + sid + " '" + info.Title + "' is bundled as '" + keptBundled + "' - keeping bundled, not installing");
                                continue;
                            }
                            items[sid] = new JObject
                            {
                                ["manifest"] = info.ManifestId.ToString(),
                                ["title"] = info.Title,
                                ["time"] = NowUnix()
                            };
                            if (have) updated++; else installed++;
                            DroidLog.Write("workshop: subscribed " + sid + " '" + info.Title + "' " + (have ? "updated" : "installed"));
                        }
                        catch (CmLogonRefusedException) { throw; }
                        catch (Exception e)
                        {
                            failed++;
                            SyncStatus = "Subscribed " + sid + " failed: " + e.Message;
                            DroidLog.Write("workshop: subscribed " + sid + " failed: " + e);
                        }
                    }

                    // unsubscribed since the last sync: remove only folders this sync installed
                    var drop = new List<string>();
                    var bundled = new HashSet<string>(BundledFolderNames());
                    foreach (var p in items.Properties())
                    {
                        ulong id;
                        if (!ulong.TryParse(p.Name, out id) || subscribed.Contains(id)) continue;
                        var e = p.Value as JObject;
                        bool wasAdopted = e != null && (bool?)e["adopted"] == true;
                        drop.Add(p.Name);
                        if (wasAdopted) continue;                 // bundled / hand folder: leave it
                        if (bundled.Contains(p.Name)) continue;
                        string dir = Path.Combine(PortModsDir, p.Name);
                        try
                        {
                            if (Directory.Exists(dir))
                            {
                                Directory.Delete(dir, true);
                                removed++;
                                DroidLog.Write("workshop: unsubscribed " + p.Name + " - removed PortMods/" + p.Name);
                            }
                        }
                        catch (Exception ex) { DroidLog.Write("workshop: unsubscribed " + p.Name + " remove failed: " + ex.Message); }
                    }
                    foreach (var k in drop) items.Remove(k);
                }

                try { DedupeBundledFolders(items); } catch (Exception ex) { DroidLog.Write("workshop: dedupe: " + ex.Message); }
                Directory.CreateDirectory(PortModsDir);
                var outState = new JObject { ["items"] = items };
                File.WriteAllText(statePath, outState.ToString(Newtonsoft.Json.Formatting.Indented));
                SyncResultOk = failed == 0;
                SyncSummary = "Subscribed mods: " + installed + " installed, " + updated + " updated, " +
                              upToDate + " up to date" + (adopted > 0 ? ", " + adopted + " existing" : "") +
                              (keptBundledCount > 0 ? ", " + keptBundledCount + " bundled (bundled copy kept)" : "") +
                              (removed > 0 ? ", " + removed + " removed" : "") +
                              (failed > 0 ? ", " + failed + " failed" : "");
                SyncResult = SyncSummary + ". Restart the game to load changes.";
                DroidLog.Write("workshop: subscriptions sync done: " + SyncResult);
            }
            catch (CmLogonRefusedException e)
            {
                SyncResultOk = false;
                SyncResult = SteamAuth.IsRefusal(e.EResult)
                    ? "Steam refused the login (EResult " + e.EResult + ")."
                    : "Steam could not check the login right now (EResult " + e.EResult + ").";
                DroidLog.Write("workshop: subscriptions: " + e);
                SteamAuth.OnTokenRefused(e.EResult);
            }
            catch (Exception e)
            {
                SyncResultOk = false;
                SyncResult = "Subscription sync failed: " + e.Message;
                DroidLog.Write("workshop: subscriptions failed: " + e);
            }
            finally
            {
                SyncBusy = false;
                SyncStatus = "";
            }
        }

        // ------------------------------------------------------------------ CM session

        internal sealed class CmSession : IDisposable
        {
            ClientWebSocket _ws;
            readonly MemoryStream _acc = new MemoryStream();
            readonly byte[] _buf = new byte[65536];
            long _steamId;
            int _sessionId;
            long _nextJob = 1;


            /// <summary>Authenticated CM logon carrying the Steam refresh token as access_token.</summary>
            /// Authenticated CM logon carrying the Steam refresh token as CMsgClientLogon.access_token
            /// (reference: DroidDeck's Rust stores/src/steam/cm_client.rs build_logon_with_refresh_token:
            /// access_token, account_name, client_supplied_steam_id, machine_id, protocol_version 65580,
            /// client_os_type 16, supports_rate_limit_response, random client_instance_id; header
            /// steamid 0x0110000100000000).
            /// </summary>
            public void ConnectWithToken(string token, string accountName, ulong steamid)
            {
                var eps = FetchEndpoints();
                var rnd = new byte[8];
                using (var r = System.Security.Cryptography.RandomNumberGenerator.Create()) r.GetBytes(rnd);
                ulong clientInstance = BitConverter.ToUInt64(rnd, 0);
                if (clientInstance == 0) clientInstance = 1;
                byte[] body = Cat(
                    EV(1, 65580),                     // protocol_version
                    ES(6, "english"),                 // client_language
                    EV(7, 16),                        // client_os_type
                    EF64(22, steamid),                // client_supplied_steam_id
                    ES(30, "Quasimorph-Android"),     // machine_id
                    ES(50, accountName ?? ""),        // account_name
                    EV(100, clientInstance),          // client_instance_id
                    EV(102, 1),                       // supports_rate_limit_response
                    ES(108, token ?? ""));            // access_token (the refresh token)
                Logon(eps, body, 0x0110000100000000UL, "workshop: authenticated logon ok");
            }

            List<string> FetchEndpoints()
            {
                string json = DroidHttp.GetText("https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/?cellid=0");
                var eps = new List<string>();
                var list = JObject.Parse(json)["response"]?["serverlist"] as JArray;
                if (list != null)
                    foreach (var s in list)
                        if ((string)s["type"] == "websockets" && ((string)s["endpoint"] ?? "").Length > 0)
                            eps.Add((string)s["endpoint"]);
                return eps;
            }

            void Logon(List<string> eps, byte[] body, ulong headerSteamId, string okLog)
            {
                if (eps.Count == 0) throw new Exception("Steam returned no CM endpoints");
                Exception last = null;
                int tries = Math.Min(eps.Count, 5);
                for (int i = 0; i < tries; i++)
                {
                    try
                    {
                        _ws = new ClientWebSocket();
                        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                        if (!_ws.ConnectAsync(new Uri("wss://" + eps[i] + "/cmsocket/"), CancellationToken.None)
                                .Wait(15000))
                            throw new Exception("connect timeout");
                        DroidLog.Write("workshop: CM " + eps[i]);
                        Send(LogonPacket(EMsgLogon, EF64(1, headerSteamId), body));
                        var deadline = DateTime.UtcNow.AddSeconds(15);
                        while (DateTime.UtcNow < deadline)
                        {
                            foreach (var p in RecvMessage())
                            {
                                if (p.EMsg != EMsgLogonResp) continue;
                                foreach (var f in p.Hdr)
                                {
                                    if (f.F == 1) _steamId = (long)f.Num;
                                    else if (f.F == 2) _sessionId = (int)f.Num;
                                }
                                var bf = Fields(p.Body);
                                ulong er = GetU(bf, 1, 0);
                                if (er != 1)
                                {
                                    // 20 ServiceUnavailable / 48 TryAnotherCM / 3 NoConnection: another CM may work
                                    if (er == 20 || er == 48 || er == 3)
                                        throw new Exception("Steam CM unavailable (EResult " + er + ")");
                                    throw new CmLogonRefusedException((int)er);
                                }
                                if (!string.IsNullOrEmpty(okLog)) DroidLog.Write(okLog);
                                return;
                            }
                        }
                        throw new Exception("no logon response");
                    }
                    catch (CmLogonRefusedException)
                    {
                        try { _ws?.Dispose(); } catch { }
                        _ws = null;
                        throw;
                    }
                    catch (Exception e)
                    {
                        last = e;
                        DroidLog.Write("workshop: CM attempt failed: " + e);
                        try { _ws?.Dispose(); } catch { }
                        _ws = null;
                    }
                }
                throw new Exception("failed to reach Steam CM: " + last?.Message);
            }

            public byte[] Request(int emsg, byte[] body, string target = null)
            {
                long job = _nextJob++;
                var hdr = new List<byte>();
                hdr.AddRange(EF64(1, (ulong)_steamId));
                hdr.AddRange(EV(2, (uint)_sessionId));
                hdr.AddRange(EF64(10, (ulong)job));
                if (!string.IsNullOrEmpty(target)) hdr.AddRange(ES(12, target));
                Send(LogonPacket(emsg, hdr.ToArray(), body));
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < deadline)
                {
                    foreach (var p in RecvMessage())
                    {
                        if (p.EMsg == EMsgLoggedOff) throw new Exception("Steam logged us off");
                        if (p.JobTarget == job) return p.Body;
                    }
                }
                throw new Exception("Steam CM request timed out (EMsg " + emsg + ")");
            }

            void Send(byte[] packet)
            {
                if (!_ws.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Binary, true,
                        CancellationToken.None).Wait(15000))
                    throw new Exception("CM send timeout");
            }

            List<Pkt> RecvMessage()
            {
                _acc.SetLength(0);
                while (true)
                {
                    var t = _ws.ReceiveAsync(new ArraySegment<byte>(_buf), CancellationToken.None);
                    if (!t.Wait(30000)) throw new Exception("CM receive timeout");
                    var r = t.Result;
                    if (r.MessageType == WebSocketMessageType.Close) throw new Exception("Steam closed the connection");
                    _acc.Write(_buf, 0, r.Count);
                    if (r.EndOfMessage) break;
                }
                return ParseMessage(_acc.ToArray());
            }

            public void Dispose()
            {
                try { _ws?.Dispose(); } catch { }
                _ws = null;
            }
        }

        // ------------------------------------------------------------------ wire format

        internal sealed class Pkt
        {
            public int EMsg;
            public List<Field> Hdr;
            public byte[] Body;
            public long JobTarget = NoJob;
        }

        internal struct Field
        {
            public int F, W;
            public ulong Num;
            public byte[] Bytes;
        }

        static byte[] LogonPacket(int emsg, byte[] header, byte[] body)
        {
            var outp = new byte[8 + header.Length + body.Length];
            BitConverter.GetBytes((uint)(emsg | unchecked((int)0x80000000))).CopyTo(outp, 0);
            BitConverter.GetBytes((uint)header.Length).CopyTo(outp, 4);
            header.CopyTo(outp, 8);
            body.CopyTo(outp, 8 + header.Length);
            return outp;
        }

        static List<Pkt> ParseMessage(byte[] msg)
        {
            var outl = new List<Pkt>();
            if (msg.Length < 4) return outl;
            uint raw = BitConverter.ToUInt32(msg, 0);
            int emsg = (int)(raw & 0x7fffffff);
            if (emsg == 1)
            {
                // CMsgMulti: field 1 = uncompressed size, field 2 = gzip payload of length-prefixed packets
                if (msg.Length < 8) return outl;
                int mh = (int)BitConverter.ToUInt32(msg, 4);
                if (8 + mh > msg.Length) return outl;
                var mf = Fields(msg, 8 + mh, msg.Length);
                ulong unz = GetU(mf, 1);
                byte[] payload = GetB(mf, 2) ?? new byte[0];
                if (unz > 0)
                {
                    using (var gz = new GZipStream(new MemoryStream(payload), CompressionMode.Decompress))
                    using (var ms = new MemoryStream())
                    {
                        gz.CopyTo(ms);
                        payload = ms.ToArray();
                    }
                }
                int o = 0;
                while (o + 4 <= payload.Length)
                {
                    int sz = (int)BitConverter.ToUInt32(payload, o);
                    o += 4;
                    if (sz <= 0 || sz > payload.Length - o) break;
                    var sub = new byte[sz];
                    Array.Copy(payload, o, sub, 0, sz);
                    o += sz;
                    outl.AddRange(ParseMessage(sub));
                }
                return outl;
            }
            if ((raw & 0x80000000) == 0)
            {
                // non-protobuf (struct) client message: ExtendedClientMsgHdr
                // [emsg(4)][headerSize(1)][headerVersion(2)][targetJob(8)][sourceJob(8)][canary(1)][steamid(8)][sessionId(4)]
                if (msg.Length < 36) return outl;
                int hsz = msg[4];
                if (hsz < 36 || hsz > msg.Length) return outl;
                ulong srcJob = BitConverter.ToUInt64(msg, 15);
                var sp = new Pkt { EMsg = emsg, Hdr = new List<Field>(), Body = Slice(msg, hsz, msg.Length - hsz) };
                if (srcJob != ulong.MaxValue) sp.JobTarget = (long)srcJob;
                outl.Add(sp);
                return outl;
            }
            // protobuf message: [emsg|0x80000000(4)][headerLen(4)][protobuf header][body]
            if (msg.Length < 8) return outl;
            int hlen = (int)BitConverter.ToUInt32(msg, 4);
            if (hlen < 0 || 8 + hlen > msg.Length)
            {
                DroidLog.Write("cm pkt: malformed (len " + msg.Length + ", emsg " + emsg + ", hlen " + hlen + ") - skipped");
                return outl;
            }
            var hdr = Fields(msg, 8, 8 + hlen);
            var p = new Pkt { EMsg = emsg, Hdr = hdr, Body = Slice(msg, 8 + hlen, msg.Length - 8 - hlen) };
            foreach (var f in hdr) if (f.F == 11 && f.W == 1) p.JobTarget = (long)f.Num;
            outl.Add(p);
            return outl;
        }

        internal static byte[] Slice(byte[] d, int off, int len)
        {
            var r = new byte[len];
            Array.Copy(d, off, r, 0, len);
            return r;
        }

        internal static List<Field> Fields(byte[] d) { return Fields(d, 0, d.Length); }

        internal static List<Field> Fields(byte[] d, int off, int end)
        {
            var r = new List<Field>();
            while (off < end)
            {
                ulong key = ReadVarint(d, ref off);
                int f = (int)(key >> 3), w = (int)(key & 7);
                var fl = new Field { F = f, W = w };
                switch (w)
                {
                    case 0: fl.Num = ReadVarint(d, ref off); break;
                    case 1: fl.Num = BitConverter.ToUInt64(d, off); off += 8; break;
                    case 2:
                    {
                        int n = (int)ReadVarint(d, ref off);
                        fl.Bytes = Slice(d, off, n);
                        off += n;
                        break;
                    }
                    case 5: fl.Num = BitConverter.ToUInt32(d, off); off += 4; break;
                    default: throw new Exception("bad protobuf wire type " + w);
                }
                r.Add(fl);
            }
            return r;
        }

        static ulong ReadVarint(byte[] d, ref int off)
        {
            ulong v = 0;
            int shift = 0;
            while (true)
            {
                if (off >= d.Length) throw new Exception("protobuf: truncated varint");
                byte b = d[off++];
                v |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) return v;
                shift += 7;
                if (shift > 64) throw new Exception("protobuf: varint too long");
            }
        }

        internal static ulong GetU(List<Field> fs, int f, ulong def = 0)
        {
            foreach (var x in fs) if (x.F == f && x.W == 0) return x.Num;
            return def;
        }

        internal static byte[] GetB(List<Field> fs, int f)
        {
            foreach (var x in fs) if (x.F == f && x.W == 2) return x.Bytes;
            return null;
        }

        // encoders
        static void PutVarint(List<byte> b, ulong v)
        {
            while (v >= 0x80) { b.Add((byte)((v & 0x7f) | 0x80)); v >>= 7; }
            b.Add((byte)v);
        }
        static byte[] Tag(int f, int w)
        {
            var l = new List<byte>();
            PutVarint(l, (ulong)((f << 3) | w));
            return l.ToArray();
        }
        internal static byte[] EV(int f, ulong v)
        {
            var l = new List<byte>();
            l.AddRange(Tag(f, 0));
            PutVarint(l, v);
            return l.ToArray();
        }
        internal static byte[] EF64(int f, ulong v)
        {
            var l = new List<byte>();
            l.AddRange(Tag(f, 1));
            l.AddRange(BitConverter.GetBytes(v));
            return l.ToArray();
        }
        internal static byte[] ES(int f, string s) { return EB(f, Encoding.UTF8.GetBytes(s)); }
        internal static byte[] EB(int f, byte[] d)
        {
            var l = new List<byte>();
            l.AddRange(Tag(f, 2));
            PutVarint(l, (ulong)d.Length);
            l.AddRange(d);
            return l.ToArray();
        }
        internal static byte[] Cat(params byte[][] parts)
        {
            var l = new List<byte>();
            foreach (var p in parts) l.AddRange(p);
            return l.ToArray();
        }

        // ------------------------------------------------------------------ manifest & chunks

        sealed class Chunk
        {
            public byte[] Sha;
            public uint Checksum, Orig, Comp;
            public ulong Offset;
        }

        sealed class FileEnt
        {
            public string Name, Link;
            public ulong Size;
            public uint Flags;
            public byte[] Sha;
            public List<Chunk> Chunks = new List<Chunk>();
        }

        static readonly byte[] EmptyIv = new byte[16];

        static byte[] AesDecrypt(byte[] data, byte[] key)
        {
            if (data.Length < 32 || data.Length % 16 != 0) throw new Exception("AES: bad ciphertext length " + data.Length);
            byte[] iv;
            using (var aes = Aes.Create())
            {
                aes.Key = key;
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                using (var dec = aes.CreateDecryptor()) iv = dec.TransformFinalBlock(data, 0, 16);
            }
            byte[] plain;
            using (var aes = Aes.Create())
            {
                aes.Key = key;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.None;
                aes.IV = iv;
                using (var dec = aes.CreateDecryptor()) plain = dec.TransformFinalBlock(data, 16, data.Length - 16);
            }
            int pad = plain[plain.Length - 1];
            if (pad == 0 || pad > 16) throw new Exception("AES: bad padding");
            for (int i = plain.Length - pad; i < plain.Length; i++) if (plain[i] != pad) throw new Exception("AES: bad padding bytes");
            var r = new byte[plain.Length - pad];
            Array.Copy(plain, r, r.Length);
            return r;
        }

        static uint Adler32(byte[] d)
        {
            uint a = 0, b = 0;
            int i = 0;
            while (i < d.Length)
            {
                int n = Math.Min(5552, d.Length - i);
                for (int k = 0; k < n; k++) { a += d[i + k]; b += a; }
                i += n;
                a %= 65521;
                b %= 65521;
            }
            return (b << 16) | a;
        }

        static byte[] Sha1(byte[] d)
        {
            using (var s = SHA1.Create()) return s.ComputeHash(d);
        }

        static string Hex(byte[] d)
        {
            var sb = new StringBuilder(d.Length * 2);
            foreach (byte b in d) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        static byte[] ZipSingle(byte[] zip)
        {
            using (var ms = new MemoryStream(zip))
            using (var za = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                if (za.Entries.Count == 0) throw new Exception("zip: no entries");
                var e = za.Entries[0];
                using (var s = e.Open())
                using (var o = new MemoryStream())
                {
                    s.CopyTo(o);
                    return o.ToArray();
                }
            }
        }

        static byte[] DecodeChunk(byte[] enc, byte[] key, uint orig, uint checksum)
        {
            byte[] plain = AesDecrypt(enc, key);
            byte[] result;
            if (plain.Length >= 23 && plain[0] == 'V' && plain[1] == 'S' && plain[2] == 'Z' && plain[3] == 'a')
            {
                // VZstd: "VSZa" crc32(4), zstd frame, crc32(4), original size(4), reserved(4), "zsv"
                uint sz = BitConverter.ToUInt32(plain, plain.Length - 11);
                if (sz != orig) throw new Exception("VZstd: size field mismatch");
                var frame = new byte[plain.Length - 8 - 15];
                Array.Copy(plain, 8, frame, 0, frame.Length);
                using (var dec = new Decompressor())
                    result = dec.Unwrap(frame).ToArray();
            }
            else if (plain.Length >= 22 && plain[0] == 'V' && plain[1] == 'Z' && plain[2] == 'a')
            {
                // VZip: "VZa" timestamp(4), LZMA properties(5), LZMA data, CRC32(4), original size(4), "zv"
                uint sz = BitConverter.ToUInt32(plain, plain.Length - 6);
                if (sz != orig) throw new Exception("VZip: size field mismatch");
                var props = new byte[5];
                Array.Copy(plain, 7, props, 0, 5);
                int packedLen = plain.Length - 12 - 10;
                using (var ms = new MemoryStream(plain, 12, packedLen))
                using (var os = new MemoryStream((int)orig))
                {
                    var lzma = new SevenZip.Compression.LZMA.Decoder();
                    lzma.SetDecoderProperties(props);
                    lzma.Code(ms, os, packedLen, orig, null);
                    result = os.ToArray();
                }
            }
            else if (plain.Length >= 4 && plain[0] == 'P' && plain[1] == 'K' && plain[2] == 3 && plain[3] == 4)
            {
                result = ZipSingle(plain);
            }
            else
            {
                throw new Exception("unknown chunk compression format");
            }
            if (result.Length != orig) throw new Exception("chunk: decoded size " + result.Length + " != " + orig);
            if (Adler32(result) != checksum) throw new Exception("chunk: Adler-32 mismatch");
            return result;
        }

        static string DecryptName(string b64, byte[] key)
        {
            var sb = new StringBuilder();
            foreach (char c in b64) if (c != '\r' && c != '\n' && c != ' ' && c != '\t') sb.Append(c);
            byte[] enc = Convert.FromBase64String(sb.ToString());
            byte[] plain = AesDecrypt(enc, key);
            int n = plain.Length;
            while (n > 0 && plain[n - 1] == 0) n--;
            return Encoding.UTF8.GetString(plain, 0, n);
        }

        static string NormPath(string p)
        {
            p = p.Replace('\\', '/');
            if (p.Length == 0 || p[0] == '/' || p[p.Length - 1] == '/' || p.IndexOf('\0') >= 0)
                throw new Exception("manifest: unsafe path '" + p + "'");
            foreach (var seg in p.Split('/'))
                if (seg.Length == 0 || seg == "." || seg == "..")
                    throw new Exception("manifest: unsafe path '" + p + "'");
            return p;
        }

        static List<FileEnt> ParseManifest(byte[] zip, byte[] key, uint depot, ulong manifestId)
        {
            byte[] bin = ZipSingle(zip);
            var files = new List<FileEnt>();
            uint mdepot = 0;
            ulong mman = 0;
            bool enc = false;
            bool haveP = false, haveM = false, haveS = false, haveE = false;
            int off = 0;
            while (off < bin.Length)
            {
                if (off + 4 > bin.Length) throw new Exception("manifest: truncated section magic");
                uint magic = BitConverter.ToUInt32(bin, off);
                off += 4;
                if (magic == 0x32c415ab) { haveE = off == bin.Length; break; }
                if (off + 4 > bin.Length) throw new Exception("manifest: truncated section size");
                uint size = BitConverter.ToUInt32(bin, off);
                off += 4;
                if (size > bin.Length - off) throw new Exception("manifest: truncated section");
                var sec = Slice(bin, off, (int)size);
                off += (int)size;
                if (magic == 0x71f617d0 && !haveP)
                {
                    haveP = true;
                    foreach (var f in Fields(sec))
                    {
                        if (f.F != 1 || f.W != 2) continue;
                        var fl = new FileEnt();
                        foreach (var x in Fields(f.Bytes))
                        {
                            if (x.F == 1) fl.Name = Encoding.UTF8.GetString(x.Bytes);
                            else if (x.F == 2) fl.Size = x.Num;
                            else if (x.F == 3) fl.Flags = (uint)x.Num;
                            else if (x.F == 5) fl.Sha = x.Bytes;
                            else if (x.F == 7) fl.Link = Encoding.UTF8.GetString(x.Bytes);
                            else if (x.F == 6)
                            {
                                var ch = new Chunk();
                                foreach (var y in Fields(x.Bytes))
                                {
                                    if (y.F == 1) ch.Sha = y.Bytes;
                                    else if (y.F == 2) ch.Checksum = (uint)y.Num;
                                    else if (y.F == 3) ch.Offset = y.Num;
                                    else if (y.F == 4) ch.Orig = (uint)y.Num;
                                    else if (y.F == 5) ch.Comp = (uint)y.Num;
                                }
                                if (ch.Sha == null || ch.Sha.Length != 20 || ch.Comp < 32)
                                    throw new Exception("manifest: invalid chunk");
                                fl.Chunks.Add(ch);
                            }
                        }
                        files.Add(fl);
                    }
                }
                else if (magic == 0x1f4812be && !haveM)
                {
                    haveM = true;
                    foreach (var f in Fields(sec))
                    {
                        if (f.F == 1) mdepot = (uint)f.Num;
                        else if (f.F == 2) mman = f.Num;
                        else if (f.F == 4) enc = f.Num != 0;
                    }
                }
                else if (magic == 0x1b81b817 && !haveS)
                {
                    haveS = true;
                    Fields(sec);
                }
                else throw new Exception("manifest: bad section 0x" + magic.ToString("x"));
            }
            if (!haveP || !haveM || !haveS || !haveE || mdepot != depot || mman != manifestId)
                throw new Exception("manifest: incomplete or wrong depot/manifest id");

            var kept = new List<FileEnt>();
            foreach (var fl in files)
            {
                if (enc)
                {
                    fl.Name = DecryptName(fl.Name, key);
                    if (!string.IsNullOrEmpty(fl.Link)) fl.Link = DecryptName(fl.Link, key);
                }
                fl.Name = NormPath(fl.Name);
                ulong total = 0;
                if ((fl.Flags & 0x40) != 0) continue;  // directory
                if ((fl.Flags & 0x200) != 0) throw new Exception("manifest: symlinks are not supported ('" + fl.Name + "')");
                fl.Chunks.Sort((a, b) => a.Offset.CompareTo(b.Offset));
                foreach (var c in fl.Chunks)
                {
                    if (c.Offset != total) throw new Exception("manifest: chunk gap in '" + fl.Name + "'");
                    total += c.Orig;
                }
                if (total != fl.Size) throw new Exception("manifest: chunk coverage mismatch in '" + fl.Name + "'");
                if (fl.Sha == null || fl.Sha.Length != 20) throw new Exception("manifest: missing file SHA-1");
                kept.Add(fl);
            }
            if (kept.Count == 0) throw new Exception("manifest: no files");
            return kept;
        }
    }
}
