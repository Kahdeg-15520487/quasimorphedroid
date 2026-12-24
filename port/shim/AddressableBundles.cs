using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.ResourceLocations;

namespace QuasimorphDroid
{
    /// <summary>
    /// Addressables bundles live in the APK's assets/aa/ (StreamingAssets). On Android the catalog
    /// expands their path to jar:file:///.../base.apk!/assets/aa/StandaloneWindows64/x.bundle and
    /// Addressables' AssetBundleResource only loads a jar: path when the catalog entry has
    /// UseUnityWebRequestForLocalBundles set - the game's catalog (built for Windows) does not, so
    /// AssetBundle.LoadFromFileAsync(jar:...) fails with "Invalid path in AssetBundleProvider".
    /// That is the tutorial raid's ActorVisualData load ("Failed to load game ... UnexpectedError").
    ///
    /// The transform extracts the bundle out of the APK on first use (UnityWebRequest reads jar:
    /// fine - WorldData does the same for GameData.zip) and returns the real filesystem path:
    /// ResourceLocationUtil then picks LoadType.Local because the path contains no "://".
    /// </summary>
    public static class AddressableBundles
    {
        const string AssetMarker = "!/assets/";
        static readonly Dictionary<string, string> Known = new Dictionary<string, string>();
        static bool _installed;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                // The bundles are extracted into <files>/aa once per APK: reset the folder when the
                // app version changes (a new build can hold converted/repacked bundles).
                string root = Path.Combine(Application.persistentDataPath, "aa");
                string stamp = Path.Combine(root, ".version");
                string want = Application.version ?? string.Empty;
                if (!File.Exists(stamp) || File.ReadAllText(stamp) != want)
                {
                    try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
                    Directory.CreateDirectory(root);
                    File.WriteAllText(stamp, want);
                    DroidLog.Write("addressables: bundle cache reset for " + want);
                }
                Addressables.InternalIdTransformFunc = Transform;
                DroidLog.Write("addressables: bundle transform installed (version " + want + ")");
            }
            catch (Exception e)
            {
                DroidLog.Write("addressables: install failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        static string Transform(IResourceLocation location)
        {
            string id = location != null ? location.InternalId : null;
            if (string.IsNullOrEmpty(id)) return id;
            try
            {
                if (!id.StartsWith("jar:", StringComparison.Ordinal)) return id;
                int bang = id.IndexOf(AssetMarker, StringComparison.Ordinal);
                if (bang < 0) return id;

                string rel = id.Substring(bang + AssetMarker.Length);   // aa/StandaloneWindows64/x.bundle
                string target = Path.Combine(Application.persistentDataPath, rel);
                if (Known.TryGetValue(target, out var known) && File.Exists(known)) return known;
                if (!File.Exists(target))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    DroidLog.Write("addressables: extracting " + rel);
                    WorldData.Download(id, target);
                }
                Known[target] = target;
                return target;
            }
            catch (Exception e)
            {
                DroidLog.Write("addressables: transform failed for " + id + ": " + e.GetType().Name + ": " + e.Message);
                return id;
            }
        }
    }
}
