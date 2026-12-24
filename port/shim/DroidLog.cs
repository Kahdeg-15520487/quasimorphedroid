using System;
using System.IO;
using UnityEngine;

namespace QuasimorphDroid
{
    public static class DroidLog
    {
        static readonly object Gate = new object();
        static string _path;

        public static string Path
        {
            get
            {
                if (_path == null)
                {
                    try { _path = System.IO.Path.Combine(Application.persistentDataPath, "droid.log"); }
                    catch { _path = "/sdcard/droid.log"; }
                }
                return _path;
            }
        }

        public static void Write(string message)
        {
            var line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message;
            Debug.Log("[QuasimorphDroid] " + message);
            try
            {
                lock (Gate) File.AppendAllText(Path, line + Environment.NewLine);
            }
            catch { }
        }

        static bool _capturing;
        static bool _reentrant;

        /// <summary>
        /// Mirror the Unity player's own warnings, errors and exceptions into droid.log. Shader,
        /// render-target and GPU capability complaints only ever appear there, so this is what makes a
        /// remote device debuggable from an uploaded log.
        /// </summary>
        public static void CaptureUnityLog()
        {
            if (_capturing) return;
            _capturing = true;
            try
            {
                Application.logMessageReceived += (message, stack, type) =>
                {
                    if (_reentrant) return;
                    if (type != LogType.Warning && type != LogType.Error && type != LogType.Exception) return;
                    if (string.IsNullOrEmpty(message) || message.StartsWith("[QuasimorphDroid]")) return;
                    _reentrant = true;
                    try
                    {
                        var line = DateTime.Now.ToString("HH:mm:ss.fff") + "  [unity " + type + "] " + message;
                        lock (Gate) File.AppendAllText(Path, line + Environment.NewLine);
                    }
                    catch { }
                    finally { _reentrant = false; }
                };
            }
            catch { }
        }

        public static void Write(Exception e)
        {
            Write("EXCEPTION: " + e);
        }
    }
}
