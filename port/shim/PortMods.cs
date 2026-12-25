using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using MGSC;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Mods without Steam.
    ///
    /// Quasimorph discovers two kinds of mod:
    ///
    ///  * **Workshop mods** - SteamWrapper queries SteamUGC for the account's subscribed items and
    ///    Bootstrap hands the results to UserModSystem.LoadWorkshopModifications, which loads each
    ///    folder's "modmanifest.json" and every assembly it lists (Assembly.LoadFrom). With no Steam
    ///    client SteamManager.FailedToInitialize is set, SteamWrapper never fills WorkshopItems and
    ///    never sets IsWorkshopItemsReceived - so Bootstrap also spins its full 10 second
    ///    "Awaiting Steam Workshop response" loop on every launch.
    ///  * **Local presets** - Application.persistentDataPath/LocalUserPresets, every subdirectory,
    ///    loaded with containsRoomPresets = true. Nothing to do here: that path works on Android.
    ///
    /// So we stand in for the Workshop: <see cref="EnsureExtracted"/> unpacks mods.zip (bundled into
    /// the APK by port/mods.sh + build64/build32) into persistentDataPath/PortMods, and
    /// <see cref="Tick"/> offers those folders to SteamWrapper as if they were subscribed Workshop
    /// items - the game then loads them through its own code, keeping titles, ordering, the Mods
    /// screen and modprefs.json (enable/disable survives restarts) intact.
    ///
    /// Mods can also be dropped in by hand - everything else holds: Tick() offers *every* subdirectory
    /// of PortMods that contains a modmanifest.json, not just the ones the bundle installed, and only
    /// the bundle's own folders are ever removed when a new build unpacks (see .bundle-list). The
    /// game reads them at startup, so a new folder needs a restart, not a rebuild.
    ///
    /// What this cannot do: a mod whose manifest lists assemblies needs a runtime that can JIT them
    /// (Assembly.LoadFrom). The arm64 IL2CPP APK cannot load any managed assembly at run time, so
    /// assembly mods only work on the two Mono APKs (arm64m, armv7); content-only mods work on all three.
    /// </summary>
    public static class PortMods
    {
        public const string Folder = "PortMods";      // persistentDataPath/PortMods/<Mod>/...
        const string ZipName = "mods.zip";
        const string Manifest = "modmanifest.json";

        public static bool Injected { get; private set; }
        public static int Offered { get; private set; }

        static string Root
        {
            get { return Path.Combine(Application.persistentDataPath, Folder); }
        }

        /// <summary>
        /// Unpacks mods.zip from StreamingAssets once per build stamp. No bundle is fine (MODS=none).
        /// The folders a previous build installed are removed first, so what the APK ships is what is
        /// there - but folders the user copied in by hand (anything not in .bundle-list) stay.
        /// </summary>
        public static void EnsureExtracted()
        {
            string dir;
            string stampFile, listFile;
            try
            {
                dir = Root;
                Directory.CreateDirectory(dir);
                stampFile = Path.Combine(dir, ".bundle-stamp");
                listFile = Path.Combine(dir, ".bundle-list");

                string stamp = PortVersion.Text;
                if (File.Exists(stampFile))
                {
                    string previous = null;
                    try { previous = File.ReadAllText(stampFile).Trim(); } catch { }
                    if (previous == stamp) return;          // same build: nothing to do
                }

                // a different build: drop the folders the previous bundle installed (only those),
                // and mark this build as handled before anything can fail - a broken archive must not
                // make the next launch start over.
                int removed = RemoveInstalled(dir, listFile);
                File.WriteAllLines(listFile, new string[0]);
                File.WriteAllText(stampFile, stamp);
                DroidLog.Write("mods: build " + stamp + " - removed " + removed + " folder(s) of the old bundle");
            }
            catch (Exception e)
            {
                DroidLog.Write("mods: reset failed: " + e);
                return;
            }

            try
            {
                string zipPath = Path.Combine(Application.persistentDataPath, ZipName);
                if (!IsArchive(zipPath))
                {
                    try { File.Delete(zipPath); } catch { }
                    try { WorldData.Download(Application.streamingAssetsPath + "/" + ZipName, zipPath); }
                    catch { /* this APK ships no mods */ }
                }
                if (!IsArchive(zipPath))
                {
                    try { File.Delete(zipPath); } catch { }
                    DroidLog.Write("mods: none bundled in this APK (port/mods.sh --list to select some)");
                    return;
                }

                var installed = new List<string>();
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    foreach (var entry in zip.Entries)
                    {
                        string name = entry.FullName.Trim('/');
                        if (name.Length == 0) continue;
                        int slash = name.IndexOf('/');
                        string top = slash < 0 ? name : name.Substring(0, slash);
                        if (top.Length > 0 && !installed.Contains(top)) installed.Add(top);
                    }
                    WorldData.Extract(zip, dir);
                }
                try { File.Delete(zipPath); } catch { }
                File.WriteAllLines(listFile, installed.ToArray());
                DroidLog.Write("mods: unpacked " + ZipName + " -> " + dir + " (" + installed.Count + " mod folder(s))");
            }
            catch (Exception e)
            {
                DroidLog.Write("mods: unpack failed: " + e);
            }
        }

        static int RemoveInstalled(string dir, string listFile)
        {
            int removed = 0;
            if (!File.Exists(listFile)) return removed;
            string[] names;
            try { names = File.ReadAllLines(listFile); } catch { return removed; }
            foreach (var raw in names)
            {
                string name = raw.Trim();
                if (name.Length == 0) continue;
                try
                {
                    string victim = Path.Combine(dir, name);
                    if (Directory.Exists(victim)) { Directory.Delete(victim, true); removed++; }
                }
                catch (Exception e) { DroidLog.Write("mods: could not remove " + name + ": " + e.Message); }
            }
            return removed;
        }

        static bool IsArchive(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.Length < 22) return false;                 // smaller than an empty zip
                using (var f = File.OpenRead(path))
                {
                    int a = f.ReadByte(), b = f.ReadByte();
                    return a == 'P' && b == 'K';                    // local file header
                }
            }
            catch { return false; }
        }

        /// <summary>
        /// One-shot: hand the bundled mod folders to SteamWrapper as Workshop items. Called from
        /// DroidOverlay.Update until the wrapper exists; harmless when there are no mods (it still
        /// ends Bootstrap's 10 s Steam wait immediately).
        /// </summary>
        public static void Tick()
        {
            if (Injected) return;
            if (!RuntimeProfile.Ok || !SteamAuth.ConfirmNativeReady()) return;
            SteamWrapper wrapper;
            try { wrapper = SteamWrapper.Instance; }
            catch { return; }                     // singleton not created yet
            if (wrapper == null) return;          // ... not yet

            try
            {
                var items = new Dictionary<ulong, WorkshopItem>();
                var dirs = new List<string>();
                try { dirs.AddRange(Directory.GetDirectories(Root)); } catch { }
                dirs.Sort(StringComparer.Ordinal);
                int n = 0;
                foreach (var dir in dirs)
                {
                    if (!File.Exists(Path.Combine(dir, Manifest))) continue;
                    FixMcmBundle(dir);
                    n++;
                    items[0x51000000UL + (ulong)n] = new WorkshopItem
                    {
                        Title = SafeName(dir),
                        ContentPath = dir,
                    };
                }

                SetField(wrapper, "<WorkshopItems>k__BackingField", items);
                SetField(wrapper, "<IsWorkshopItemsReceived>k__BackingField", true);
                Offered = items.Count;
                Injected = true;
                DroidLog.Write("mods: " + Offered + " local mod(s) offered to the workshop loader" +
                               (Offered == 0 ? " (ends Bootstrap's 10 s Steam wait)" : ""));
            }
            catch (Exception e)
            {
                Injected = true;
                DroidLog.Write("mods: injection failed: " + e);
            }
        }

        /// <summary>
        /// Mod Config Menu loads its Unity 2022 bundle when the game version contains "1.0", and our
        /// date stamp does on 1-9 January and 1-9 November. The font shader in that bundle is Direct3D
        /// only, so parts of the menu would have no text. Give it the Unity 6 bundle under both names.
        /// </summary>
        static void FixMcmBundle(string dir)
        {
            try
            {
                string old = Path.Combine(dir, "mcmassets"), unity6 = Path.Combine(dir, "mcmassets6");
                if (!File.Exists(old) || !File.Exists(unity6)
                    || new FileInfo(old).Length == new FileInfo(unity6).Length) return;
                File.Copy(unity6, old, true);
                DroidLog.Write("mods: MCM uses its Unity 6 bundle in every build");
            }
            catch (Exception e) { DroidLog.Write("mods: MCM bundle: " + e.Message); }
        }

        /// <summary>
        /// One-shot diagnostic for a device we cannot attach a debugger to: what is in PortMods, and
        /// what the game recorded in modprefs.json (the mods it discovered, with enable/disable).
        /// </summary>
        public static bool LogState()
        {
            try
            {
                var names = new List<string>();
                try
                {
                    foreach (var d in Directory.GetDirectories(Root))
                        names.Add(Path.GetFileName(d) + (File.Exists(Path.Combine(d, Manifest)) ? "" : "(no manifest)"));
                }
                catch { }
                DroidLog.Write("mods: PortMods has " + names.Count + ": " + string.Join(", ", names.ToArray()));

                // the game's own entry in the main menu (MainMenuScreen._installedModsPanel): does it
                // exist, is it active, and where is it? FindObjectsOfTypeAll also sees inactive objects
                var panels = Resources.FindObjectsOfTypeAll<InstalledModsPanel>();
                DroidLog.Write("mods: InstalledModsPanel instances=" + panels.Length);
                bool shown = false;
                foreach (var p0 in panels) if (p0.gameObject.activeInHierarchy) shown = true;
                if (panels.Length == 0 || !shown) return false;   // the main menu is not up yet
                foreach (var panel in panels)
                {
                    var go = panel.gameObject;
                    var rt = panel.transform as RectTransform;
                    // Screen Space Overlay: the canvas has no camera, pass null to the rect helper
                    Vector2 px = rt != null ? RectTransformUtility.WorldToScreenPoint(null, rt.position) : Vector2.zero;
                    DroidLog.Write(string.Format(
                        "mods: panel '{0}' activeSelf={1} inHierarchy={2} screen={3} anchored={4} sizeDelta={5} parent='{6}'",
                        go.name, go.activeSelf, go.activeInHierarchy,
                        px.ToString("F0"),
                        rt != null ? rt.anchoredPosition.ToString("F0") : "?",
                        rt != null ? (rt.rect.size * rt.lossyScale.x).ToString("F0") : "?",
                        panel.transform.parent != null ? panel.transform.parent.name : "-"));
                    var chain = new List<string>();
                    for (var t2 = panel.transform; t2 != null && chain.Count < 10; t2 = t2.parent)
                        chain.Add(t2.name + (t2.gameObject.activeSelf ? "" : "[OFF]"));
                    DroidLog.Write("mods:   chain " + string.Join(" < ", chain.ToArray()) +
                                   " | scene='" + go.scene.name + "'");
                }

                string prefs = Path.Combine(Application.persistentDataPath, "modprefs.json");
                if (File.Exists(prefs))
                {
                    string text = File.ReadAllText(prefs).Replace("\n", " ").Replace("\r", " ");
                    while (text.Contains("  ")) text = text.Replace("  ", " ");
                    if (text.Length > 400) text = text.Substring(0, 400) + "...";
                    DroidLog.Write("mods: modprefs " + text.Trim());
                }
                else DroidLog.Write("mods: no modprefs.json yet (the game did not get to the mod scan)");
            }
            catch (Exception e) { DroidLog.Write("mods: state log failed: " + e); }
            return true;
        }

        static string SafeName(string dir)
        {
            try
            {
                string manifest = Path.Combine(dir, Manifest);
                string text = File.ReadAllText(manifest);
                int i = text.IndexOf("\"UniqueModName\"", StringComparison.Ordinal);
                if (i >= 0)
                {
                    int colon = text.IndexOf(':', i);
                    int open = colon >= 0 ? text.IndexOf('"', colon) : -1;
                    int close = open >= 0 ? text.IndexOf('"', open + 1) : -1;
                    if (open >= 0 && close > open) return text.Substring(open + 1, close - open - 1);
                }
            }
            catch { }
            try { return Path.GetFileName(dir); } catch { return "mod"; }
        }

        static void SetField(object target, string name, object value)
        {
            var field = target.GetType().GetField(name,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);
            if (field == null) throw new MissingFieldException(target.GetType().Name, name);
            field.SetValue(target, value);
        }
    }
}
