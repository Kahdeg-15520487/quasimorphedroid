using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;
using UnityEngine;

namespace Quasimorph.Companion
{
    public static class CompanionLayout
    {
        public const int CurrentVersion = 1;
        public const int MaxJsonBytes = 256 * 1024;
        public const int MaxScreens = 8;
        public const int MaxPanelDefinitions = 64;
        public const int MaxPlacementsPerScreen = 24;
        public const int MaxElementsPerPanel = 16;
        public const int MaxGrid = 8;

        public static LayoutDocument LoadBundled(out List<LayoutIssue> issues)
        {
            return LoadResource("companion-layout.json", out issues);
        }

        public static LayoutDocument LoadResource(string resourceName, out List<LayoutIssue> issues)
        {
            issues = new List<LayoutIssue>();
            try
            {
#if THOR_DEBUG
                // Dev/test fixture only: a layout file in app data overrides the embedded layout so
                // layout validation and element-error handling can be exercised without a rebuild.
                if (resourceName == "companion-layout.json")
                {
                    try
                    {
                        string testPath = Path.Combine(Application.persistentDataPath, "test-layout.json");
                        if (File.Exists(testPath))
                        {
                            string testJson = File.ReadAllText(testPath);
                            return ParseAndValidate(testJson, issues);
                        }
                    }
                    catch (Exception te)
                    {
                        issues.Add(new LayoutIssue
                        {
                            Phase = "load", JsonPath = "test-layout.json",
                            Actual = te.GetType().Name + ": " + te.Message,
                            Expected = "readable JSON file", Hint = "Check the test-layout.json fixture.",
                            Exception = te
                        });
                        return null;
                    }
                }
#endif
                var asm = typeof(CompanionLayout).Assembly;
                using (var stream = asm.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                    {
                        issues.Add(new LayoutIssue
                        {
                            Phase = "load",
                            JsonPath = "resource:" + resourceName,
                            Actual = "missing embedded resource",
                            Expected = "embedded " + resourceName,
                            Hint = "Check the EmbeddedResource LogicalName in the build."
                        });
                        return null;
                    }
                    using (var reader = new StreamReader(stream))
                    {
                        string json = reader.ReadToEnd();
                        return ParseAndValidate(json, issues);
                    }
                }
            }
            catch (Exception e)
            {
                issues.Add(new LayoutIssue
                {
                    Phase = "load",
                    JsonPath = "resource:" + resourceName,
                    Actual = e.GetType().Name + ": " + e.Message,
                    Expected = "valid embedded layout JSON",
                    Hint = "Check the embedded " + resourceName + " resource.",
                    Exception = e
                });
                return null;
            }
        }

        public static LayoutDocument ParseAndValidate(string json, List<LayoutIssue> issues)
        {
            if (issues == null) issues = new List<LayoutIssue>();
            if (json == null)
            {
                issues.Add(new LayoutIssue
                {
                    Phase = "parse", JsonPath = "(root)", Actual = "null", Expected = "JSON object",
                    Hint = "The layout is missing or empty."
                });
                return null;
            }
            if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxJsonBytes)
            {
                issues.Add(new LayoutIssue
                {
                    Phase = "parse", JsonPath = "(root)",
                    Actual = System.Text.Encoding.UTF8.GetByteCount(json) + " bytes",
                    Expected = "<= " + MaxJsonBytes + " bytes",
                    Hint = "Remove unnecessary whitespace or split the layout."
                });
                return null;
            }
            LayoutDocument doc;
            try
            {
                doc = JsonConvert.DeserializeObject<LayoutDocument>(json);
            }
            catch (Exception e)
            {
                issues.Add(new LayoutIssue
                {
                    Phase = "parse", JsonPath = "(root)",
                    Actual = e.GetType().Name + ": " + e.Message,
                    Expected = "valid JSON matching schema version 1",
                    Hint = "Check the JSON syntax and field types.",
                    Exception = e
                });
                return null;
            }
            if (doc == null)
            {
                issues.Add(new LayoutIssue
                {
                    Phase = "parse", JsonPath = "(root)", Actual = "null", Expected = "JSON object",
                    Hint = "The layout is empty."
                });
                return null;
            }
            Validate(doc, issues);
            return issues.Count == 0 ? doc : null;
        }

        public static void Validate(LayoutDocument doc, List<LayoutIssue> issues)
        {
            if (issues == null) issues = new List<LayoutIssue>();
            if (doc.Version != CurrentVersion)
            {
                issues.Add(new LayoutIssue
                {
                    Phase = "validate", JsonPath = "version",
                    Actual = doc.Version.ToString(), Expected = CurrentVersion.ToString(),
                    Hint = "Only layout schema version " + CurrentVersion + " is supported."
                });
            }
            if (doc.Canvas == null)
            {
                issues.Add(new LayoutIssue
                {
                    Phase = "validate", JsonPath = "canvas", Actual = "null", Expected = "object",
                    Hint = "Add canvas.width and canvas.height."
                });
            }
            else
            {
                if (!IsFinitePositive(doc.Canvas.Width) || doc.Canvas.Width > 4096f)
                    Add(issues, "validate", "canvas.width", doc.Canvas.Width, "0 < width <= 4096", "Use the design-surface width, normally 640.");
                if (!IsFinitePositive(doc.Canvas.Height) || doc.Canvas.Height > 4096f)
                    Add(issues, "validate", "canvas.height", doc.Canvas.Height, "0 < height <= 4096", "Use the design-surface height, normally 557.");
            }
            if (doc.Screens == null)
            {
                issues.Add(new LayoutIssue
                {
                    Phase = "validate", JsonPath = "screens", Actual = "null", Expected = "object with raid and space",
                    Hint = "Define screens.raid and screens.space."
                });
            }
            else
            {
                if (doc.Screens.Count > MaxScreens)
                    Add(issues, "validate", "screens", doc.Screens.Count, "<= " + MaxScreens, "Reduce the number of screens.");
                foreach (var kv in doc.Screens)
                {
                    string sp = "screens." + kv.Key;
                    var screen = kv.Value;
                    if (screen == null)
                    {
                        issues.Add(new LayoutIssue
                        {
                            Phase = "validate", JsonPath = sp, Actual = "null", Expected = "object",
                            Hint = "Add grid and panels for this screen."
                        });
                        continue;
                    }
                    if (screen.Grid == null)
                    {
                        issues.Add(new LayoutIssue
                        {
                            Phase = "validate", JsonPath = sp + ".grid", Actual = "null", Expected = "object",
                            Hint = "Add grid.cols and grid.rows."
                        });
                        continue;
                    }
                    var g = screen.Grid;
                    if (g.Cols < 1 || g.Cols > MaxGrid)
                        Add(issues, "validate", sp + ".grid.cols", g.Cols, "1.." + MaxGrid, "Set a grid column count in range.");
                    if (g.Rows < 1 || g.Rows > MaxGrid)
                        Add(issues, "validate", sp + ".grid.rows", g.Rows, "1.." + MaxGrid, "Set a grid row count in range.");
                    if (!IsFiniteNonNegative(g.Margin))
                        Add(issues, "validate", sp + ".grid.margin", g.Margin, ">= 0", "Use a non-negative outer margin.");
                    if (!IsFiniteNonNegative(g.Gap))
                        Add(issues, "validate", sp + ".grid.gap", g.Gap, ">= 0", "Use a non-negative gap.");
                    if (screen.Panels == null)
                    {
                        issues.Add(new LayoutIssue
                        {
                            Phase = "validate", JsonPath = sp + ".panels", Actual = "null", Expected = "array",
                            Hint = "Add at least one panel placement."
                        });
                        continue;
                    }
                    if (screen.Panels.Count > MaxPlacementsPerScreen)
                        Add(issues, "validate", sp + ".panels", screen.Panels.Count, "<= " + MaxPlacementsPerScreen, "Reduce the number of panel placements.");
                    for (int i = 0; i < screen.Panels.Count; i++)
                    {
                        var p = screen.Panels[i];
                        string pp = sp + ".panels[" + i + "]";
                        if (p == null)
                        {
                            issues.Add(new LayoutIssue
                            {
                                Phase = "validate", JsonPath = pp, Actual = "null", Expected = "placement object",
                                Hint = "Add panel, cell and optional slot."
                            });
                            continue;
                        }
                        if (string.IsNullOrEmpty(p.Slot))
                            p.Slot = "slot" + i;
                        if (string.IsNullOrEmpty(p.Panel) || doc.Panels == null || !doc.Panels.ContainsKey(p.Panel))
                        {
                            Add(issues, "validate", pp + ".panel", p.Panel == null ? "null" : p.Panel,
                                "defined panel id in panels", "Add the panel definition or fix the panel id.", panel: p.Panel);
                        }
                        var c = p.Cell;
                        if (c == null || c.Length != 4)
                        {
                            Add(issues, "validate", pp + ".cell", c == null ? "null" : c.Length + " numbers",
                                "[col, row, colSpan, rowSpan]", "Use a four-integer cell array.", panel: p.Panel);
                            continue;
                        }
                        if (c[0] < 0 || c[1] < 0 || c[2] < 1 || c[3] < 1)
                            Add(issues, "validate", pp + ".cell", "[" + c[0] + "," + c[1] + "," + c[2] + "," + c[3] + "]",
                                "col>=0 row>=0 colSpan>=1 rowSpan>=1", "Cell starts/spans must be non-negative and at least 1 cell.", panel: p.Panel);
                        if (g.Cols >= 1 && c[0] >= 0 && c[2] >= 1 && c[0] + c[2] > g.Cols)
                            Add(issues, "validate", pp + ".cell", "[" + c[0] + "," + c[1] + "," + c[2] + "," + c[3] + "]",
                                "col + colSpan <= grid.cols (" + g.Cols + ")",
                                "Fix the cell column/span or increase grid.cols.", panel: p.Panel);
                        if (g.Rows >= 1 && c[1] >= 0 && c[3] >= 1 && c[1] + c[3] > g.Rows)
                            Add(issues, "validate", pp + ".cell", "[" + c[0] + "," + c[1] + "," + c[2] + "," + c[3] + "]",
                                "row + rowSpan <= grid.rows (" + g.Rows + ")",
                                "Fix the cell row/span or increase grid.rows.", panel: p.Panel);
                    }
                }
            }
            if (doc.Modes != null)
            {
                foreach (var mode in doc.Modes)
                {
                    string mp = "modes." + mode.Key;
                    if (mode.Value == null || mode.Value.Count == 0)
                    {
                        Add(issues, "validate", mp, "empty/null", "non-empty array of screen ids",
                            "Add at least one page screen id for this mode.");
                        continue;
                    }
                    if (mode.Value.Count > 16)
                        Add(issues, "validate", mp, mode.Value.Count, "<= 16 pages", "Reduce the number of pages in this mode.");
                    for (int i = 0; i < mode.Value.Count; i++)
                    {
                        string sid = mode.Value[i];
                        if (string.IsNullOrEmpty(sid) || doc.Screens == null || !doc.Screens.ContainsKey(sid))
                            Add(issues, "validate", mp + "[" + i + "]", sid == null ? "null" : sid,
                                "screen id defined in screens", "Fix the mode page screen id.", screen: mode.Key);
                    }
                }
            }
            if (doc.Panels == null)
            {
                issues.Add(new LayoutIssue
                {
                    Phase = "validate", JsonPath = "panels", Actual = "null", Expected = "object",
                    Hint = "Define panel element lists."
                });
            }
            else
            {
                if (doc.Panels.Count > MaxPanelDefinitions)
                    Add(issues, "validate", "panels", doc.Panels.Count, "<= " + MaxPanelDefinitions, "Reduce the number of panel definitions.");
                foreach (var kv in doc.Panels)
                {
                    string pp = "panels." + kv.Key;
                    var panel = kv.Value;
                    if (panel == null || panel.Elements == null)
                    {
                        issues.Add(new LayoutIssue
                        {
                            Phase = "validate", JsonPath = pp + ".elements", Actual = "null", Expected = "array",
                            Hint = "Add at least one element definition.", Panel = kv.Key
                        });
                        continue;
                    }
                    if (panel.Elements.Count > MaxElementsPerPanel)
                        Add(issues, "validate", pp + ".elements", panel.Elements.Count, "<= " + MaxElementsPerPanel,
                            "Reduce the number of elements in this panel.", panel: kv.Key);
                    for (int i = 0; i < panel.Elements.Count; i++)
                    {
                        var el = panel.Elements[i];
                        string ep = pp + ".elements[" + i + "]";
                        if (el == null)
                        {
                            issues.Add(new LayoutIssue
                            {
                                Phase = "validate", JsonPath = ep, Actual = "null", Expected = "element object",
                                Hint = "Add an element id and rect.", Panel = kv.Key
                            });
                            continue;
                        }
                        if (string.IsNullOrEmpty(el.Id))
                            Add(issues, "validate", ep + ".id", "null", "registered element id",
                                "Set element.id to a registered element id.", panel: kv.Key);
                        var r = el.Rect;
                        if (r == null || r.Length != 4)
                        {
                            Add(issues, "validate", ep + ".rect", r == null ? "null" : r.Length + " numbers",
                                "[x, y, w, h]", "Use four normalized numbers from 0..1.", panel: kv.Key, element: el.Id);
                            continue;
                        }
                        bool ok = true;
                        for (int k = 0; k < 4; k++) if (float.IsNaN(r[k]) || float.IsInfinity(r[k])) ok = false;
                        if (!ok || r[0] < -0.0001f || r[1] < -0.0001f || r[2] <= 0f || r[3] <= 0f ||
                            r[0] + r[2] > 1.0001f || r[1] + r[3] > 1.0001f)
                        {
                            Add(issues, "validate", ep + ".rect", "[" + r[0] + "," + r[1] + "," + r[2] + "," + r[3] + "]",
                                "0 <= x, 0 <= y, w>0, h>0, x+w<=1, y+h<=1",
                                "Use normalized panel coordinates; w/h must be > 0.", panel: kv.Key, element: el.Id);
                        }
                        if (!string.IsNullOrEmpty(el.Fit) && el.Fit != "stretch")
                        {
                            // v1 only supports stretch; unknown fit is reported but doesn't crash.
                            Add(issues, "validate", ep + ".fit", el.Fit, "stretch (v1)",
                                "Use fit \"stretch\" in v1.", panel: kv.Key, element: el.Id);
                        }
                    }
                }
            }
        }

        public static LayoutDocument Fallback()
        {
            // Last-resort in-code defaults if even the embedded JSON is damaged.
            var doc = new LayoutDocument();
            doc.Version = 1;
            doc.Canvas = new CanvasSpec { Width = 640f, Height = 557f };
            doc.Screens["raid"] = new ScreenLayout
            {
                Grid = new GridSpec { Cols = 2, Rows = 2, Margin = 6f, Gap = 8f },
                Panels = new List<PlacementSpec>
                {
                    new PlacementSpec { Slot = "top-left", Panel = "health", Cell = new[] { 0, 0, 1, 1 } },
                    new PlacementSpec { Slot = "top-right", Panel = "minimap", Cell = new[] { 1, 0, 1, 1 } },
                    new PlacementSpec { Slot = "bottom-left", Panel = "objective", Cell = new[] { 0, 1, 1, 1 } },
                    new PlacementSpec { Slot = "bottom-right", Panel = "combatlog", Cell = new[] { 1, 1, 1, 1 } }
                }
            };
            doc.Screens["space"] = new ScreenLayout
            {
                Grid = new GridSpec { Cols = 2, Rows = 1, Margin = 6f, Gap = 8f },
                Panels = new List<PlacementSpec>
                {
                    new PlacementSpec { Slot = "left", Panel = "processes", Cell = new[] { 0, 0, 1, 1 } },
                    new PlacementSpec { Slot = "right", Panel = "mission", Cell = new[] { 1, 0, 1, 1 } }
                }
            };
            AddFallbackPanel(doc, "health", "health.monitor");
            AddFallbackPanel(doc, "minimap", "minimap.map");
            AddFallbackPanel(doc, "objective", "objective.text");
            AddFallbackPanel(doc, "combatlog", "combatlog.text");
            AddFallbackPanel(doc, "processes", "space.processes");
            AddFallbackPanel(doc, "mission", "space.mission");
            return doc;
        }

        static void AddFallbackPanel(LayoutDocument doc, string id, string elementId)
        {
            doc.Panels[id] = new PanelLayout
            {
                Elements = new List<ElementSpec>
                {
                    new ElementSpec { Id = elementId, Rect = new[] { 0f, 0f, 1f, 1f }, Fit = "stretch" }
                }
            };
        }

        static bool IsFinitePositive(float v) { return !float.IsNaN(v) && !float.IsInfinity(v) && v > 0f; }
        static bool IsFiniteNonNegative(float v) { return !float.IsNaN(v) && !float.IsInfinity(v) && v >= 0f; }

        static void Add(List<LayoutIssue> issues, string phase, string path, object actual, string expected, string hint,
            string screen = "", string slot = "", string panel = "", string element = "")
        {
            issues.Add(new LayoutIssue
            {
                Phase = phase, JsonPath = path, Actual = actual == null ? "null" : actual.ToString(),
                Expected = expected, Hint = hint, Screen = screen, Slot = slot, Panel = panel, Element = element
            });
        }
    }
}
