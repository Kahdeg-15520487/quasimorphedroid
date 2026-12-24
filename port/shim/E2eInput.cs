using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Scripted gamepad input for the E2E tutorial test (tools/e2e_tutorial.py).
    ///
    /// While persistentDataPath/.e2e-input exists, lines appended to it drive the virtual gamepad
    /// directly - the same hook the touch overlay writes (<see cref="DroidVirtualGamepad"/>):
    ///   down A        hold a button
    ///   up A          release it
    ///   tap A [ms]    press for ms (default 250)
    ///   hold A ms     press for ms (released by the scheduler)
    ///   axis L x y    left stick (-1..1, y up) ; axis R x y for the right stick
    ///   release       release everything
    /// Names: A B X Y UP DOWN LEFT RIGHT LT LB RT RB BACK START L3 R3.
    /// The overlay's touch handling is suspended while the file exists, so scripted presses and
    /// multi-touch combos (stick + button, e.g. the radial menu's direction + Confirm) don't fight
    /// with real touches.
    /// </summary>
    public static class E2eInput
    {
        static readonly Dictionary<string, int> Buttons = BuildMap();
        static readonly List<(int index, float until)> Releases = new List<(int, float)>();
        static string _path;
        static long _offset = -1;

        public static bool Active { get; private set; }

        static Dictionary<string, int> BuildMap()
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Add("A", MGSC.ControllerAction.ActionBottomRow1);
            Add("B", MGSC.ControllerAction.ActionBottomRow2);
            Add("X", MGSC.ControllerAction.ActionTopRow1);
            Add("Y", MGSC.ControllerAction.ActionTopRow2);
            Add("LT", MGSC.ControllerAction.LeftShoulder2);
            Add("LB", MGSC.ControllerAction.LeftShoulder1);
            Add("RT", MGSC.ControllerAction.RightShoulder2);
            Add("RB", MGSC.ControllerAction.RightShoulder1);
            Add("BACK", MGSC.ControllerAction.Center1);
            Add("START", MGSC.ControllerAction.Center2);
            Add("L3", MGSC.ControllerAction.LeftStickButton);
            Add("R3", MGSC.ControllerAction.RightStickButton);
            Add("UP", MGSC.ControllerAction.DPadUp);
            Add("DOWN", MGSC.ControllerAction.DPadDown);
            Add("LEFT", MGSC.ControllerAction.DPadLeft);
            Add("RIGHT", MGSC.ControllerAction.DPadRight);
            return d;

            void Add(string name, MGSC.ControllerAction act)
            {
                int i = Array.IndexOf(DroidVirtualGamepad.ButtonActions, act);
                if (i >= 0) d[name] = i;
            }
        }

        public static void Tick()
        {
            try
            {
                if (_path == null) _path = Path.Combine(Application.persistentDataPath, ".e2e-input");
                if (!File.Exists(_path))
                {
                    if (Active)
                    {
                        Active = false;
                        DroidVirtualGamepad.Release();
                        Releases.Clear();
                        _offset = -1;
                    }
                    return;
                }
                Active = true;
                if (_offset < 0) _offset = 0;
                long len = new FileInfo(_path).Length;
                if (len < _offset) _offset = 0;
                if (len > _offset)
                {
                    byte[] chunk;
                    using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        fs.Seek(_offset, SeekOrigin.Begin);
                        chunk = new byte[len - _offset];
                        int n = fs.Read(chunk, 0, chunk.Length);
                        if (n <= 0) return;
                        _offset += n;
                        string s = Encoding.UTF8.GetString(chunk, 0, n);
                        int start = 0;
                        for (int i = 0; i < s.Length; i++)
                        {
                            if (s[i] != '\n' && s[i] != '\r') continue;
                            if (i > start) Exec(s.Substring(start, i - start));
                            start = i + 1;
                        }
                        if (start < s.Length) _offset -= Encoding.UTF8.GetByteCount(s.Substring(start));
                    }
                }
                float now = Time.unscaledTime;
                for (int i = Releases.Count - 1; i >= 0; i--)
                {
                    if (now < Releases[i].until) continue;
                    DroidVirtualGamepad.SetButton(Releases[i].index, false);
                    Releases.RemoveAt(i);
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("e2einput: " + e.Message);
            }
        }

        static void Exec(string line)
        {
            var p = line.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0 || p[0].StartsWith("#")) return;
            string cmd = p[0].ToLowerInvariant();
            if (cmd == "release")
            {
                DroidVirtualGamepad.Release();
                Releases.Clear();
                return;
            }
            if (cmd == "axis" && p.Length >= 4)
            {
                bool left = p[1].Equals("L", StringComparison.OrdinalIgnoreCase);
                int ax = left ? DroidVirtualGamepad.StickLeftX : DroidVirtualGamepad.StickRightX;
                int ay = left ? DroidVirtualGamepad.StickLeftY : DroidVirtualGamepad.StickRightY;
                DroidVirtualGamepad.SetAxis(ax, float.Parse(p[2], CultureInfo.InvariantCulture));
                DroidVirtualGamepad.SetAxis(ay, float.Parse(p[3], CultureInfo.InvariantCulture));
                return;
            }
            if (p.Length >= 2 && Buttons.TryGetValue(p[1], out int idx))
            {
                if (cmd == "down") DroidVirtualGamepad.SetButton(idx, true);
                else if (cmd == "up") DroidVirtualGamepad.SetButton(idx, false);
                else if (cmd == "tap")
                {
                    float ms = p.Length > 2 ? float.Parse(p[2], CultureInfo.InvariantCulture) : 250f;
                    DroidVirtualGamepad.SetButton(idx, true);
                    Releases.Add((idx, Time.unscaledTime + ms / 1000f));
                }
                else if (cmd == "hold")
                {
                    float ms = p.Length > 2 ? float.Parse(p[2], CultureInfo.InvariantCulture) : 500f;
                    DroidVirtualGamepad.SetButton(idx, true);
                    Releases.Add((idx, Time.unscaledTime + ms / 1000f));
                }
            }
        }
    }
}
