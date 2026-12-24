using System;
using System.IO;
using System.IO.Compression;
using UnityEngine;
using UnityEngine.Networking;

namespace QuasimorphDroid
{
    /// <summary>
    /// The game reads plain files from its working directory: MGSC.FileManager.LoadTextFile does
    /// File.ReadAllText("GameData/Plans/&lt;folder&gt;/&lt;id&gt;.json") and the room art lives in
    /// GameData/RoomBinaries (10,199 files, 157 MB on the desktop install). None of that is a Unity
    /// asset, so nothing in assets/bin/Data carries it. On the phone the only writable, seekable
    /// place is Application.persistentDataPath: on first launch we unpack the GameData.zip that the
    /// build puts in StreamingAssets there, then chdir into it so the game's relative paths resolve.
    /// </summary>
    public static class WorldData
    {
        const string Folder = "GameData";
        const string ZipName = "GameData.zip";
        const string Marker = ".extracted-1";

        public static void EnsureExtracted()
        {
            string root = Application.persistentDataPath;
            string dataDir = Path.Combine(root, Folder);
            string marker = Path.Combine(dataDir, Marker);

            try
            {
                if (File.Exists(marker))
                {
                    Directory.SetCurrentDirectory(root);
                    DroidLog.Write("GameData present (" + CountFiles(dataDir) + " files); cwd=" + root);
                    return;
                }

                string url = Application.streamingAssetsPath + "/" + ZipName;
                string zipPath = Path.Combine(root, ZipName);
                DroidLog.Write("unpacking GameData from " + url);

                if (!File.Exists(zipPath) || new FileInfo(zipPath).Length < 1024)
                    Download(url, zipPath);

                using (var zip = ZipFile.OpenRead(zipPath))
                    Extract(zip, root);

                Directory.CreateDirectory(dataDir);
                File.WriteAllText(marker, DateTime.Now.ToString("o"));
                try { File.Delete(zipPath); } catch { }

                DroidLog.Write("GameData unpacked: " + CountFiles(dataDir) + " files -> " + dataDir);
            }
            catch (Exception e)
            {
                DroidLog.Write("GameData unpack FAILED: " + e);
            }

            try
            {
                Directory.SetCurrentDirectory(root);
                DroidLog.Write("cwd -> " + Directory.GetCurrentDirectory());
            }
            catch (Exception e)
            {
                DroidLog.Write("SetCurrentDirectory failed: " + e.Message);
            }
        }

        internal static void Download(string url, string destination)
        {
            using (var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET))
            {
                request.downloadHandler = new DownloadHandlerFile(destination);
                request.SendWebRequest();
                while (!request.isDone) System.Threading.Thread.Sleep(10);
                if (request.result != UnityWebRequest.Result.Success)
                    throw new IOException("download failed: " + request.error + " (" + url + ")");
            }
            DroidLog.Write("downloaded " + new FileInfo(destination).Length / 1048576 + " MB");
        }

        internal static void Extract(ZipArchive zip, string root)
        {
            int n = 0;
            foreach (var entry in zip.Entries)
            {
                string target = Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                if (string.IsNullOrEmpty(entry.Name))            // directory entry
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                if (File.Exists(target) && new FileInfo(target).Length == entry.Length) continue;
                entry.ExtractToFile(target, true);
                if (++n % 2000 == 0) DroidLog.Write("  extracted " + n + " files");
            }
        }

        static int CountFiles(string dir)
        {
            try { return Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length; }
            catch { return -1; }
        }
    }
}
