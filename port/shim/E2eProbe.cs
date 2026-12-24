using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// E2E test probe: while persistentDataPath/.e2e-probe exists, logs one compact line every 0.75 s
    /// so tools/e2e_tutorial.py can drive the game from observable state instead of blind sleeps:
    ///   e2eprobe: views=[DungeonHudScreen] sel=- dialog="JANE|Let's remember..." pos=12,7 dir=Right
    /// views  = MGSC.UI.GetActiveViews() (the top showing view group - NarrativeTextScreen,
    ///          InventoryScreen, ManageRaidScreen, DifficultyScreen, IntroScreen, MainMenuScreen, ...)
    /// sel    = MGSC.UI.Navigation.Selected (gamepad selection) name and caption text
    /// dialog = active NarrativeTextScreen caption | first chars of its message
    /// pos/dir= dungeon player's grid position / facing when a dungeon is loaded (via UI._state)
    /// </summary>
    public static class E2eProbe
    {
        static float _next;
        static FieldInfo _stateField;
        static FieldInfo _captionField;
        static FieldInfo _messageField;
        static FieldInfo _captionTextField;

        public static void Tick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.75f;
            try
            {
                if (!File.Exists(Path.Combine(Application.persistentDataPath, ".e2e-probe"))) return;
                var ui = MGSC.SingletonMonoBehaviour<MGSC.UI>.Instance;
                if (ui == null) return;
                if (_stateField == null) _stateField = typeof(MGSC.UI).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic);
                var sb = new StringBuilder("e2eprobe:");
                var views = MGSC.UI.GetActiveViews();
                sb.Append(" views=[");
                for (int i = 0; i < views.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(views[i] == null ? "null" : views[i].GetType().Name);
                }
                sb.Append(']');
                var nav = MGSC.UI.Navigation;
                var sel = nav == null ? null : nav.Selected;
                sb.Append(" sel=").Append(sel == null ? "-" : sel.name);
                if (sel != null)
                {
                    string t = TextOf(Field(sel, "captionText"));
                    if (!string.IsNullOrEmpty(t)) sb.Append('"').Append(Short(t)).Append('"');
                }
                var nts = Resources.FindObjectsOfTypeAll<MGSC.NarrativeTextScreen>();
                for (int i = 0; i < nts.Length; i++)
                {
                    var n = nts[i];
                    if (n == null || !n.gameObject.activeInHierarchy) continue;
                    if (_captionField == null)
                    {
                        _captionField = typeof(MGSC.NarrativeTextScreen).GetField("_caption", BindingFlags.Instance | BindingFlags.NonPublic);
                        _messageField = typeof(MGSC.NarrativeTextScreen).GetField("_message", BindingFlags.Instance | BindingFlags.NonPublic);
                    }
                    string cap = TextOf(_captionField.GetValue(n));
                    string msg = _messageField.GetValue(n) as string;
                    // the message can contain localization tags/color markup: keep the start only
                    sb.Append(" dialog=\"").Append(Short(cap)).Append('|').Append(Short(msg)).Append('"');
                    break;
                }
                try
                {
                    var st = _stateField == null ? null : _stateField.GetValue(ui) as MGSC.State;
                    var cr = st == null ? null : st.Get(typeof(MGSC.Creatures)) as MGSC.Creatures;
                    if (cr != null && cr.Player != null && cr.Player.CreatureData != null)
                    {
                        var p = cr.Player.CreatureData.Position;
                        var d = cr.Player.CreatureData.LookDirection;
                        sb.Append(" pos=").Append(p.X).Append(',').Append(p.Y)
                          .Append(" dir=").Append(d);
                        var mo = st.Get(typeof(MGSC.MapObstacles)) as MGSC.MapObstacles;
                        if (mo != null && mo.Obstacles != null)
                        {
                            int fx = p.X, fy = p.Y;
                            MGSC.CellPosition.ChangePositionByDir(d, ref fx, ref fy);
                            string front = "-", elev = "-";
                            var near = new StringBuilder();
                            var stores = new StringBuilder();
                            foreach (var o in mo.Obstacles)
                            {
                                if (o == null) continue;
                                bool isNear = false, isFront = false;
                                bool any = false;
                                if (o.OccupiedCells != null)
                                {
                                    foreach (var c in o.OccupiedCells)
                                    {
                                        any = true;
                                        if (Math.Abs(c.X - p.X) <= 1 && Math.Abs(c.Y - p.Y) <= 1) isNear = true;
                                        if (c.X == fx && c.Y == fy) isFront = true;
                                    }
                                }
                                if (!any)
                                {
                                    var op = o.Position;
                                    if (Math.Abs(op.X - p.X) <= 1 && Math.Abs(op.Y - p.Y) <= 1) isNear = true;
                                    if (op.X == fx && op.Y == fy) isFront = true;
                                }
                                if (isFront) front = o.name;
                                if (isNear) near.Append(o.name).Append('@').Append(o.Position.X).Append(',').Append(o.Position.Y).Append(';');
                                if (elev == "-" && o.GetComponent<MGSC.InteractElevator>() != null)
                                    elev = o.Position.X + "," + o.Position.Y;
                                if (o.GetComponent<MGSC.Store>() != null)
                                    stores.Append(o.name).Append('@').Append(o.Position.X).Append(',').Append(o.Position.Y).Append(';');
                            }
                            sb.Append(" front=").Append(front).Append(" near=").Append(near).Append(" elev=").Append(elev)
                              .Append(" stores=").Append(stores);
                        }
                    }
                }
                catch { }
                DroidLog.Write(sb.ToString());

                // optional map dump (file .e2e-map): one line per row so the script can path-find
                if (File.Exists(Path.Combine(Application.persistentDataPath, ".e2e-map")) && _stateField != null)
                {
                    var st2 = _stateField.GetValue(ui) as MGSC.State;
                    var mg = st2 == null ? null : st2.Get(typeof(MGSC.MapGrid)) as MGSC.MapGrid;
                    var cr2 = st2 == null ? null : st2.Get(typeof(MGSC.Creatures)) as MGSC.Creatures;
                    if (mg != null && cr2 != null && cr2.Player != null && cr2.Player.CreatureData != null)
                    {
                        var mask = cr2.Player.DefaultPassMask | MGSC.ObstacleType.Unexplored;
                        var pp = cr2.Player.CreatureData.Position;
                        var doorCells = new HashSet<long>();
                        var mo2 = st2.Get(typeof(MGSC.MapObstacles)) as MGSC.MapObstacles;
                        if (mo2 != null && mo2.Obstacles != null)
                        {
                            foreach (var o in mo2.Obstacles)
                            {
                                if (o == null || o.GetComponent<MGSC.Door>() == null) continue;
                                if (o.OccupiedCells != null && o.OccupiedCells.Count > 0)
                                    foreach (var c in o.OccupiedCells) doorCells.Add(((long)c.X << 32) | (uint)c.Y);
                                else doorCells.Add(((long)o.Position.X << 32) | (uint)o.Position.Y);
                            }
                        }
                        DroidLog.Write("e2emap size " + mg.MaxWidth + "x" + mg.MaxHeight + " player " + pp.X + "," + pp.Y);
                        var row = new StringBuilder(mg.MaxWidth + 16);
                        for (int y = mg.MaxHeight - 1; y >= 0; y--)
                        {
                            row.Length = 0;
                            row.Append("e2emap ").Append(y).Append(' ');
                            for (int x = 0; x < mg.MaxWidth; x++)
                            {
                                MGSC.MapCell cell = null;
                                try { cell = mg.GetCell(x, y); } catch { }
                                char ch = '#';
                                if (cell != null)
                                {
                                    var t = cell.Type;
                                    if (t == MGSC.MapCellType.ClosedDoor) ch = 'D';
                                    else if (t == MGSC.MapCellType.OpenedDoor) ch = cell.IsPassable(mask) ? 'd' : '#';
                                    else if (t == MGSC.MapCellType.Floor || t == MGSC.MapCellType.LowGround) ch = cell.IsPassable(mask) ? '.' : '#';
                                }
                                if (doorCells.Contains(((long)x << 32) | (uint)y)) ch = 'D';
                                if (x == pp.X && y == pp.Y) ch = '@';
                                row.Append(ch);
                            }
                            DroidLog.Write(row.ToString());
                        }
                    }
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("e2eprobe err: " + e.Message);
            }
        }

        static object Field(object o, string name)
        {
            try
            {
                if (_captionTextField == null) _captionTextField = typeof(MGSC.CommonButton).GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return o == null ? null : _captionTextField?.GetValue(o);
            }
            catch { return null; }
        }

        static string TextOf(object tmp)
        {
            try
            {
                if (tmp == null) return null;
                var p = tmp.GetType().GetProperty("text");
                return p == null ? null : p.GetValue(tmp) as string;
            }
            catch { return null; }
        }

        static string Short(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Replace("\"", "'");
            return s.Length <= 80 ? s : s.Substring(0, 80) + "...";
        }
    }
}
