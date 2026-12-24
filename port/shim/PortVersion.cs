using System;
using UnityEngine;
using UnityEngine.Networking;

namespace QuasimorphDroid
{
    /// <summary>
    /// The build stamp of this APK, e.g. "2026.11.28-2215 arm64". port/build64.sh / build32.sh write
    /// it to assets/port-version.txt at packaging time (data, so a re-pack changes it without
    /// recompiling this shim or IL2CPP); the overlay draws it in a corner so every screenshot says
    /// which build it came from.
    /// </summary>
    public static class PortVersion
    {
        const string FileName = "port-version.txt";
        static string _text;

        public static string Text
        {
            get
            {
                if (_text == null) _text = Load();
                return _text;
            }
        }

        static string Load()
        {
            string url = Application.streamingAssetsPath + "/" + FileName;
            try
            {
                using (var request = UnityWebRequest.Get(url))
                {
                    request.SendWebRequest();
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!request.isDone && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(5);
                    if (request.isDone && request.result == UnityWebRequest.Result.Success)
                    {
                        var t = request.downloadHandler.text.Trim();
                        if (t.Length > 0 && t.Length < 80)
                        {
                            DroidLog.Write("port version " + t);
                            return t;
                        }
                    }
                    DroidLog.Write("port version: " + url + " unreadable (" + request.error + ")");
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("port version: " + e.Message);
            }
            return "unversioned";
        }
    }
}
