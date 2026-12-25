using System;
using System.Collections.Generic;
using System.IO;
using System.IO;
using System.Reflection;
using MGSC;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace Quasimorph.Companion
{
    /// <summary>
    /// Portable companion layout/render engine. No Android/shim references live here;
    /// the platform host only supplies an ICompanionTransport and calls Install/Tick.
    /// </summary>
    public static class CompanionRuntime
    {
        public const int FrameWidth = 620;
        public const int FrameHeight = 540;

        static ICompanionTransport _transport;
        static bool _initialized;
        static bool _initFailed;
        static LayoutDocument _layout;

        static GameObject _canvasGo, _stash;
        static RenderTexture _rt;
        static Texture2D _readTex;
        static byte[] _send;
        static Camera _cam;
        static Canvas _canvas;
        static RectTransform _screensRoot;

        static readonly Dictionary<string, ScreenRuntime> _screens = new Dictionary<string, ScreenRuntime>();
        static ScreenRuntime _activeScreen;
        static string _activeScreenId;
        static bool _layoutErrorsReported;
        static List<LayoutIssue> _startupIssues;
        static int _pushFailures;
        static int _renderFailures;
        static bool _transportDisabled;
        static FieldInfo _stateField;
        static bool _builtinsRegistered;
        static string _modeId;
        static List<string> _currentPages;
        static int _pageIndex;
        static TextMeshProUGUI _pageHint;
#if THOR_DEBUG
        static string _dbgMode = string.Empty;
#endif

        sealed class ScreenRuntime
        {
            public string Id;
            public RectTransform Root;
            public ScreenLayout Layout;
            public readonly List<PanelRuntime> Panels = new List<PanelRuntime>();
            public bool Activated;
        }

        sealed class PanelRuntime
        {
            public PlacementSpec Placement;
            public RectTransform Holder;
            public readonly List<ElementRuntime> Elements = new List<ElementRuntime>();
        }

        sealed class ElementRuntime
        {
            public ElementSpec Spec;
            public int Index;
            public PanelRuntime Panel;
            public ICompanionElement Adapter;
            public RectTransform Root;
            public RectTransform CardRoot;
            public TextMeshProUGUI CardBody;
            public int Failures;
            public bool Quarantined;
            public bool Built;
            public bool Active;
        }

        public static int ErrorCount { get { return CompanionDiagnostics.Count; } }
        public static bool IsInitialized { get { return _initialized; } }

        public static void Install(ICompanionTransport transport)
        {
            if (_initialized) return;
            try
            {
                _transport = transport;
                CompanionDiagnostics.AttachTransport(transport);
                RegisterBuiltins();
                _initialized = true;
            }
            catch (Exception e)
            {
                _initFailed = true;
                CompanionDiagnostics.Report("init", e,
                    "Companion engine could not initialize; the game continues without the companion.",
                    title: "COMPANION INIT ERROR");
            }
        }

        public static void ResetTransport()
        {
            _pushFailures = 0;
            _renderFailures = 0;
            _transportDisabled = false;
        }

        static void RegisterBuiltins()
        {
            if (_builtinsRegistered) return;
            _builtinsRegistered = true;
            CompanionRegistry.Register("health.monitor", () => new HealthMonitorElement());
            CompanionRegistry.Register("minimap.map", () => new MinimapMapElement());
            CompanionRegistry.Register("objective.text", () => new ObjectiveTextElement());
            CompanionRegistry.Register("combatlog.text", () => new CombatLogTextElement());
            CompanionRegistry.Register("space.processes", () => new SpaceProcessesElement());
            CompanionRegistry.Register("space.mission", () => new SpaceMissionElement());
        }

        static MGSC.State GetState()
        {
            try
            {
                var ui = MGSC.SingletonMonoBehaviour<MGSC.UI>.Instance;
                if (ui == null) return null;
                if (_stateField == null)
                    _stateField = typeof(MGSC.UI).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic);
                return _stateField == null ? null : _stateField.GetValue(ui) as MGSC.State;
            }
            catch { return null; }
        }

        static bool IsRaid()
        {
            try { return MGSC.DungeonGameMode.Instance != null; } catch { return false; }
        }

        static bool IsSpace()
        {
            try { return MGSC.SpaceGameMode.Instance != null; } catch { return false; }
        }

        static void HideActiveScreen()
        {
            if (_activeScreen != null)
            {
                foreach (var p in _activeScreen.Panels)
                    foreach (var el in p.Elements)
                        DeactivateElement(el);
                if (_activeScreen.Root != null) _activeScreen.Root.gameObject.SetActive(false);
                _activeScreen.Activated = false;
            }
            _activeScreen = null;
            _activeScreenId = null;
        }

        public static void Tick()
        {
            if (!_initialized || _initFailed) return;
            try
            {
                if (!EnsureInitialized()) return;
#if THOR_DEBUG
                try
                {
                    string tapFile = Path.Combine(Application.persistentDataPath, "companion_tap.txt");
                    if (File.Exists(tapFile)) { File.Delete(tapFile); HandleTap(); }
                }
                catch { }
#endif

                bool raid = IsRaid();
                bool space = !raid && IsSpace();
#if THOR_DEBUG
                string modeDbg = "mode raid=" + raid + " space=" + space;
                if (modeDbg != _dbgMode) { _dbgMode = modeDbg; CompanionDiagnostics.Log(modeDbg); }
#endif
                if (!raid && !space)
                {
                    _modeId = null; _currentPages = null; _pageIndex = 0;
                    UpdatePageHint();
                    HideActiveScreen();
                    PushFrame();
                    return;
                }
                string mode = raid ? "raid" : "space";
                List<string> pages = null;
                if (_layout.Modes == null || !_layout.Modes.TryGetValue(mode, out pages) || pages == null || pages.Count == 0)
                    pages = new List<string> { mode };
                if (_modeId != mode) { _modeId = mode; _pageIndex = 0; }
                _currentPages = pages;
                if (_pageIndex < 0 || _pageIndex >= pages.Count) _pageIndex = 0;
                string wantScreen = pages[_pageIndex];
                var st = GetState();
                var ctx = new CompanionContext { State = st, IsRaid = raid, Time = Time.unscaledTime, ScreenId = wantScreen };

                if (_activeScreenId != wantScreen || _activeScreen == null)
                    SwitchScreen(wantScreen, ctx);

                UpdatePageHint();
                if (_activeScreen == null) { PushFrame(); return; }

                UpdateScreen(_activeScreen, ctx);
                PushFrame();
            }
            catch (Exception e)
            {
                CompanionDiagnostics.Report("tick", e,
                    "Companion update failed; the game continues and the companion will retry/was disabled.",
                    title: "COMPANION UPDATE ERROR");
                // Keep the game safe: stop pushing frames after repeated tick failures.
                _renderFailures++;
                if (_renderFailures >= 3) _transportDisabled = true;
            }
        }

        public static void HandleTap()
        {
            if (!_initialized) return;
            try
            {
#if THOR_DEBUG
                CompanionDiagnostics.Log("tap: screen=" + _activeScreenId + " page=" + (_pageIndex + 1) + "/" + (_currentPages != null ? _currentPages.Count : 0));
#endif
                if (_activeScreen != null)
                {
                    foreach (var p in _activeScreen.Panels)
                    {
                        foreach (var el in p.Elements)
                        {
                            if (el == null || el.Quarantined || el.Adapter == null) continue;
                            var tt = el.Adapter as ICompanionTapTarget;
                            if (tt != null && tt.HandleTap()) { UpdatePageHint(); return; }
                        }
                    }
                }
                if (_currentPages != null && _currentPages.Count > 1)
                {
                    _pageIndex = (_pageIndex + 1) % _currentPages.Count;
#if THOR_DEBUG
                    CompanionDiagnostics.Log("tap: switched to page " + (_pageIndex + 1) + "/" + _currentPages.Count + " (" + _currentPages[_pageIndex] + ")");
#endif
                    UpdatePageHint();
                }
            }
            catch (Exception e)
            {
                CompanionDiagnostics.Report("tap", e,
                    "Companion tap handling failed; the game is unaffected. " + CompanionDiagnostics.GetExportHint(),
                    title: "COMPANION TAP ERROR");
            }
        }

        static void UpdatePageHint()
        {
            if (_pageHint == null) return;
            try
            {
                string label = null;
                if (_activeScreen != null)
                {
                    foreach (var p in _activeScreen.Panels)
                    {
                        foreach (var el in p.Elements)
                        {
                            if (el == null || el.Quarantined || el.Adapter == null) continue;
                            var th = el.Adapter as ICompanionTapHint;
                            if (th != null)
                            {
                                var h = th.TapHint;
                                if (!string.IsNullOrEmpty(h)) { label = h; break; }
                            }
                        }
                        if (label != null) break;
                    }
                }
                if (label == null && _currentPages != null && _currentPages.Count > 1)
                    label = "PAGE " + (_pageIndex + 1) + "/" + _currentPages.Count + "  -  TAP TO SWITCH";
                if (label != null)
                {
                    if (!_pageHint.gameObject.activeSelf) _pageHint.gameObject.SetActive(true);
                    _pageHint.text = label;
                }
                else if (_pageHint.gameObject.activeSelf)
                {
                    _pageHint.gameObject.SetActive(false);
                }
            }
            catch { }
        }

        static bool EnsureInitialized()
        {
            if (_readyCanvas) return true;
            if (_layout == null)
            {
                var issues = new List<LayoutIssue>();
                bool readable = true;
                try { readable = PlayerPrefs.GetInt("ThorCompanionReadable", 1) == 1; } catch { }
                if (readable)
                {
                    _layout = CompanionLayout.LoadResource("companion-layout-readable.json", out issues);
                    if (_layout == null || issues.Count > 0)
                    {
                        if (issues.Count > 0)
                        {
                            for (int i = 0; i < issues.Count; i++)
                                CompanionDiagnostics.ReportIssue(issues[i]);
                        }
                        else
                        {
                            CompanionDiagnostics.Report("load", null,
                                "Readable companion layout was invalid; falling back to the compact layout. " + CompanionDiagnostics.GetExportHint(),
                                jsonPath: "companion-layout-readable.json", actual: "invalid", expected: "valid readable layout",
                                title: "LAYOUT ERROR");
                        }
                        issues.Clear();
                        _layout = null;
                    }
                }
                if (_layout == null)
                    _layout = CompanionLayout.LoadBundled(out issues);
                if (_layout == null || issues.Count > 0)
                {
                    _layoutErrorsReported = true;
                    _startupIssues = new List<LayoutIssue>(issues);
                    _layout = CompanionLayout.Fallback();
                }
            }
            if (_layout == null) return false;
            BuildCanvas();
            _readyCanvas = true;
            if (_startupIssues != null && _startupIssues.Count > 0)
            {
                ShowStartupLayoutIssues(_startupIssues);
                _startupIssues = null;
            }
            return true;
        }

        static void ShowStartupLayoutIssues(List<LayoutIssue> issues)
        {
            try
            {
                DiagnosticRecord first = null;
                var body = new System.Text.StringBuilder();
                int n = Mathf.Min(issues.Count, 6);
                for (int i = 0; i < n; i++)
                {
                    var rec = CompanionDiagnostics.ReportIssue(issues[i]);
                    if (first == null) first = rec;
                    if (i > 0) body.Append("\n\n");
                    body.Append(CompanionDiagnostics.FormatPlain(rec));
                }
                if (issues.Count > n) body.Append("\n\n... " + (issues.Count - n) + " more errors in companion-errors.txt");
                if (first == null) return;
                var card = CompanionUi.CreateDiagnosticCard(_canvasGo.transform, first);
                if (card == null) return;
                CompanionUi.Stretch(card.transform);
                CompanionUi.SetLayerRecursive(card, 31);
                var bodyTxt = CompanionUi.FindDeep(card.transform, "DiagnosticBody");
                if (bodyTxt != null) { var tmp = bodyTxt.GetComponent<TextMeshProUGUI>(); if (tmp != null) tmp.text = body.ToString(); }
                card.SetActive(true);
            }
            catch { }
        }

        static bool _readyCanvas;

        static void BuildCanvas()
        {
            _rt = new RenderTexture(FrameWidth, FrameHeight, 0, RenderTextureFormat.ARGB32);
            _rt.filterMode = FilterMode.Point;
            _rt.Create();
            _readTex = new Texture2D(FrameWidth, FrameHeight, TextureFormat.RGBA32, false);
            _send = new byte[FrameWidth * FrameHeight * 4];

            var camGo = new GameObject("CompanionCamera");
            UnityEngine.Object.DontDestroyOnLoad(camGo);
            _cam = camGo.AddComponent<Camera>();
            _cam.clearFlags = CameraClearFlags.SolidColor;
            _cam.backgroundColor = new Color(0.012f, 0.016f, 0.020f, 1f);
            _cam.cullingMask = 1 << 31;
            _cam.orthographic = false;
            _cam.fieldOfView = 60f;
            _cam.nearClipPlane = 0.3f;
            _cam.farClipPlane = 1000f;
            _cam.depth = -100f;
            _cam.allowHDR = false;
            _cam.allowMSAA = false;
            _cam.targetTexture = _rt;
            _cam.enabled = false;

            _canvasGo = new GameObject("CompanionCanvas");
            _canvasGo.layer = 31;
            UnityEngine.Object.DontDestroyOnLoad(_canvasGo);
            _canvas = _canvasGo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceCamera;
            _canvas.worldCamera = _cam;
            _canvas.planeDistance = 100f;
            _canvas.sortingOrder = 32767;
            var scaler = _canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            float designW = _layout != null && _layout.Canvas != null && _layout.Canvas.Width > 10f ? _layout.Canvas.Width : 640f;
            scaler.referenceResolution = new Vector2(designW, 557f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0f;
            scaler.referencePixelsPerUnit = 1f;

            var bgGo = new GameObject("Background", typeof(RectTransform), typeof(Image));
            bgGo.layer = 31;
            var bgRt = (RectTransform)bgGo.transform;
            bgRt.SetParent(_canvasGo.transform, false);
            bgRt.anchorMin = Vector2.zero;
            bgRt.anchorMax = Vector2.one;
            bgRt.offsetMin = bgRt.offsetMax = Vector2.zero;
            var bg = bgGo.GetComponent<Image>();
            bg.color = new Color(0.012f, 0.016f, 0.020f, 1f);
            bg.raycastTarget = false;

            var srGo = new GameObject("Screens", typeof(RectTransform));
            srGo.layer = 31;
            _screensRoot = (RectTransform)srGo.transform;
            _screensRoot.SetParent(_canvasGo.transform, false);
            _screensRoot.anchorMin = Vector2.zero;
            _screensRoot.anchorMax = Vector2.one;
            _screensRoot.offsetMin = _screensRoot.offsetMax = Vector2.zero;

            var stashGo = new GameObject("CompanionPrefabStash");
            stashGo.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(stashGo);
            _stash = stashGo;
            CompanionUi.Init(_stash);
            try
            {
                _pageHint = CompanionUi.CreateText(_canvasGo.transform, "PageHint", "");
                var prt = (RectTransform)_pageHint.transform;
                prt.anchorMin = prt.anchorMax = new Vector2(0.5f, 0f);
                prt.pivot = new Vector2(0.5f, 0f);
                prt.anchoredPosition = new Vector2(0f, 4f);
                prt.sizeDelta = new Vector2(260f, 18f);
                _pageHint.alignment = TextAlignmentOptions.Center;
                _pageHint.fontSize = 12f;
                _pageHint.color = new Color(0.55f, 0.78f, 0.62f, 0.85f);
                _pageHint.raycastTarget = false;
                CompanionUi.SetLayerRecursive(_pageHint.gameObject, 31);
                _pageHint.gameObject.SetActive(false);
            }
            catch { }
        }

        static ScreenRuntime GetOrBuildScreen(string id, CompanionContext ctx)
        {
            ScreenRuntime rt;
            if (_screens.TryGetValue(id, out rt)) return rt;
            ScreenLayout sl;
            if (!_layout.Screens.TryGetValue(id, out sl) || sl == null || sl.Grid == null)
            {
                CompanionDiagnostics.Report("layout", null,
                    "Screen '" + id + "' is missing from the layout. Check screens." + id + " or reset the layout.",
                    screen: id, jsonPath: "screens." + id, actual: "missing", expected: "screen object with grid and panels",
                    title: "LAYOUT ERROR");
                return null;
            }
            rt = new ScreenRuntime { Id = id, Layout = sl };
            try
            {
                var go = new GameObject("Screen_" + id, typeof(RectTransform));
                go.layer = 31;
                rt.Root = (RectTransform)go.transform;
                rt.Root.SetParent(_screensRoot, false);
                rt.Root.anchorMin = Vector2.zero;
                rt.Root.anchorMax = Vector2.one;
                rt.Root.offsetMin = rt.Root.offsetMax = Vector2.zero;
                go.SetActive(false);
                BuildPanels(rt, ctx);
                _screens[id] = rt;
                CompanionDiagnostics.Log("screen built: " + id + " (" + rt.Panels.Count + " panels)");
                return rt;
            }
            catch (Exception e)
            {
                CompanionDiagnostics.Report("build screen", e,
                    "Screen '" + id + "' could not be built; the game continues.",
                    screen: id, title: "LAYOUT ERROR");
                if (rt.Root != null) UnityEngine.Object.Destroy(rt.Root.gameObject);
                return null;
            }
        }

        static void BuildPanels(ScreenRuntime screen, CompanionContext ctx)
        {
            var g = screen.Layout.Grid;
            float cw = (_layout.Canvas.Width - 2f * g.Margin - (g.Cols - 1) * g.Gap) / g.Cols;
            float ch = (_layout.Canvas.Height - 2f * g.Margin - (g.Rows - 1) * g.Gap) / g.Rows;
            if (screen.Layout.Panels == null) return;
            int pi = 0;
            foreach (var placement in screen.Layout.Panels)
            {
                pi++;
                if (placement == null) continue;
                PanelLayout def;
                if (string.IsNullOrEmpty(placement.Panel) || !_layout.Panels.TryGetValue(placement.Panel, out def) || def == null)
                {
                    CompanionDiagnostics.Report("layout", null,
                        "Panel '" + (placement.Panel ?? "null") + "' is not defined in panels. Add the panel definition or fix the placement id.",
                        screen: screen.Id, slot: placement.Slot, panel: placement.Panel,
                        jsonPath: "screens." + screen.Id + ".panels[" + (pi - 1) + "].panel",
                        actual: placement.Panel, expected: "defined panel id", title: "LAYOUT ERROR");
                    continue;
                }
                var pr = new PanelRuntime { Placement = placement };
                try
                {
                    int[] c = placement.Cell;
                    float x = g.Margin + c[0] * (cw + g.Gap);
                    float y = g.Margin + c[1] * (ch + g.Gap);
                    float w = c[2] * cw + (c[2] - 1) * g.Gap;
                    float h = c[3] * ch + (c[3] - 1) * g.Gap;
                    var go = new GameObject("Panel_" + placement.Panel + "_" + placement.Slot, typeof(RectTransform));
                    go.layer = 31;
                    var holder = (RectTransform)go.transform;
                    holder.SetParent(screen.Root, false);
                    holder.anchorMin = holder.anchorMax = new Vector2(0f, 1f);
                    holder.pivot = new Vector2(0f, 1f);
                    holder.anchoredPosition = new Vector2(x, -y);
                    holder.sizeDelta = new Vector2(w, h);
                    pr.Holder = holder;
                    screen.Panels.Add(pr);
                    if (def.Elements == null) continue;
                    for (int ei = 0; ei < def.Elements.Count; ei++)
                    {
                        var spec = def.Elements[ei];
                        if (spec == null) continue;
                        var er = new ElementRuntime { Spec = spec, Index = ei, Panel = pr };
                        pr.Elements.Add(er);
                        BuildElement(er, pr.Holder, new Vector2(w, h), ctx, screen.Id);
                    }
                }
                catch (Exception e)
                {
                    CompanionDiagnostics.Report("build panel", e,
                        "Panel '" + placement.Panel + "' could not be built; the rest of the screen continues.",
                        screen: screen.Id, slot: placement.Slot, panel: placement.Panel, title: "PANEL ERROR");
                    if (pr.Holder != null) ShowPanelError(pr, screen.Id, e);
                }
            }
        }

        static void ShowPanelError(PanelRuntime pr, string screenId, Exception e)
        {
            try
            {
                var rec = CompanionDiagnostics.Report("build panel", e,
                    "Panel '" + pr.Placement.Panel + "' in screen '" + screenId + "' failed to build. Check the prefab/state or log " + CompanionDiagnostics.GetExportHint(),
                    screen: screenId, slot: pr.Placement.Slot, panel: pr.Placement.Panel, title: "PANEL ERROR");
                var card = CompanionUi.CreateDiagnosticCard(pr.Holder, rec);
                if (card != null)
                {
                    var rt = (RectTransform)card.transform;
                    CompanionUi.Stretch(rt);
                    CompanionUi.SetLayerRecursive(card, 31);
                }
            }
            catch { }
        }

        static void BuildElement(ElementRuntime er, RectTransform holder, Vector2 panelSize, CompanionContext ctx, string screenId)
        {
            if (!CompanionRegistry.Contains(er.Spec.Id))
            {
                var rec = CompanionDiagnostics.Report("resolve element", null,
                    "Is the element registered? Check the id spelling and that its adapter/mod is loaded before the companion builds.",
                    screen: screenId, panel: er.Panel.Placement.Panel, element: er.Spec.Id,
                    jsonPath: "panels." + er.Panel.Placement.Panel + ".elements[" + er.Index + "].id",
                    actual: er.Spec.Id, expected: "registered element id", title: "UNKNOWN ELEMENT");
                ShowElementCard(er, rec);
                er.Quarantined = true;
                return;
            }
            try
            {
                er.Adapter = CompanionRegistry.Create(er.Spec.Id);
                if (er.Adapter == null) throw new Exception("Element factory returned null");
                float[] r = er.Spec.Rect ?? new[] { 0f, 0f, 1f, 1f };
                Vector2 elemSize = new Vector2(Mathf.Max(1f, panelSize.x * r[2]), Mathf.Max(1f, panelSize.y * r[3]));
                var root = er.Adapter.Build(holder, elemSize);
                if (root == null) throw new Exception("Element Build returned null RectTransform");
                er.Root = root;
                root.SetParent(holder, false);
                CompanionUi.SetNormalizedRect(root, r);
                CompanionUi.SetLayerRecursive(root.gameObject, 31);
                er.Built = true;
            }
            catch (Exception e)
            {
                var rec = CompanionDiagnostics.Report("build element", e,
                    "Element '" + er.Spec.Id + "' failed to build in panel '" + er.Panel.Placement.Panel + "'. Check the prefab and state; " + CompanionDiagnostics.GetExportHint(),
                    screen: screenId, slot: er.Panel.Placement.Slot, panel: er.Panel.Placement.Panel,
                    element: er.Spec.Id, title: "ELEMENT ERROR");
                ShowElementCard(er, rec);
                er.Failures = 3;
                er.Quarantined = true;
                try { er.Adapter?.Dispose(); } catch { }
                er.Adapter = null;
            }
        }

        static void ShowElementCard(ElementRuntime er, DiagnosticRecord rec)
        {
            try
            {
                if (er.CardRoot == null)
                {
                    var card = CompanionUi.CreateDiagnosticCard(er.Panel.Holder, rec);
                    if (card == null) return;
                    er.CardRoot = (RectTransform)card.transform;
                    er.CardBody = CompanionUi.FindDeep(card.transform, "DiagnosticBody")?.GetComponent<TextMeshProUGUI>();
                    CompanionUi.SetNormalizedRect(er.CardRoot, er.Spec.Rect ?? new[] { 0f, 0f, 1f, 1f });
                    CompanionUi.SetLayerRecursive(card, 31);
                    card.SetActive(true);
                }
                else
                {
                    er.CardRoot.gameObject.SetActive(true);
                    if (er.CardBody != null) er.CardBody.text = CompanionDiagnostics.FormatPlain(rec);
                }
            }
            catch { }
        }

        static void SwitchScreen(string screenId, CompanionContext ctx)
        {
            if (_activeScreen != null)
            {
                foreach (var p in _activeScreen.Panels)
                    foreach (var el in p.Elements)
                        DeactivateElement(el);
                if (_activeScreen.Root != null) _activeScreen.Root.gameObject.SetActive(false);
                _activeScreen.Activated = false;
            }
            var next = GetOrBuildScreen(screenId, ctx);
            _activeScreen = next;
            _activeScreenId = screenId;
            if (next == null) return;
            try
            {
                foreach (var p in next.Panels)
                {
                    foreach (var el in p.Elements)
                    {
                        if (el.Quarantined || el.Adapter == null || !el.Built) continue;
                        try
                        {
                            el.Adapter.Activate(ctx);
                            el.Active = true;
                        }
                        catch (Exception e)
                        {
                            el.Failures++;
                            var rec = CompanionDiagnostics.Report("activate element", e,
                                "Element '" + el.Spec.Id + "' failed to activate. Check the game state/prefab; " + CompanionDiagnostics.GetExportHint(),
                                screen: screenId, slot: el.Panel.Placement.Slot, panel: el.Panel.Placement.Panel,
                                element: el.Spec.Id, title: "ELEMENT ERROR");
                            ShowElementCard(el, rec);
                            if (el.Failures >= 3) { el.Quarantined = true; try { el.Adapter.Deactivate(); } catch { } }
                        }
                    }
                }
                next.Root.gameObject.SetActive(true);
                next.Activated = true;
            }
            catch (Exception e)
            {
                CompanionDiagnostics.Report("activate screen", e,
                    "Screen '" + screenId + "' failed to activate; the game continues.",
                    screen: screenId, title: "COMPANION ERROR");
            }
        }

        static void DeactivateElement(ElementRuntime el)
        {
            if (el == null || !el.Active) return;
            try { el.Adapter?.Deactivate(); }
            catch (Exception e) { CompanionDiagnostics.Log("deactivate " + el.Spec.Id + ": " + e.GetType().Name + ": " + e.Message); }
            el.Active = false;
        }

#if THOR_DEBUG
        static bool DebugFaultMatches(string fileName, string value)
        {
            try
            {
                string p = Path.Combine(Application.persistentDataPath, fileName);
                if (!File.Exists(p)) return false;
                string want = File.ReadAllText(p).Trim();
                if (string.IsNullOrEmpty(want) || want == "*") return true;
                return want == value;
            }
            catch { return false; }
        }
#endif

        static void UpdateScreen(ScreenRuntime screen, CompanionContext ctx)
        {
            foreach (var p in screen.Panels)
            {
                foreach (var el in p.Elements)
                {
                    if (el.Quarantined || el.Adapter == null || !el.Built) continue;
                    try
                    {
                        if (!el.Active)
                        {
                            el.Adapter.Activate(ctx);
                            el.Active = true;
                        }
#if THOR_DEBUG
                        if (DebugFaultMatches("fault_update.txt", el.Spec.Id))
                            throw new InvalidOperationException("Injected element update failure (test fixture) for '" + el.Spec.Id + "'.");
#endif
                        el.Adapter.Update(ctx);
                        if (el.Failures > 0)
                        {
                            el.Failures = 0;
                            if (el.Root != null) el.Root.gameObject.SetActive(true);
                            if (el.CardRoot != null) el.CardRoot.gameObject.SetActive(false);
                        }
                    }
                    catch (Exception e)
                    {
                        el.Failures++;
                        var rec = CompanionDiagnostics.Report("update element", e,
                            "Element '" + el.Spec.Id + "' failed while updating; " + CompanionDiagnostics.GetExportHint(),
                            screen: screen.Id, slot: p.Placement.Slot, panel: p.Placement.Panel, element: el.Spec.Id,
                            title: "ELEMENT ERROR");
                        ShowElementCard(el, rec);
                        if (el.Root != null) el.Root.gameObject.SetActive(false);
                        if (el.Failures >= 3) el.Quarantined = true;
                    }
                }
            }
        }

        // ------------------------------------------------------------------ frame push

        static void PushFrame()
        {
            if (_transportDisabled || _transport == null) return;
            try
            {
                Canvas.ForceUpdateCanvases();
                var savedPipe = GraphicsSettings.defaultRenderPipeline;
                try
                {
                    GraphicsSettings.defaultRenderPipeline = null;
#if THOR_DEBUG
                    if (DebugFaultMatches("fault_render.txt", "1"))
                        throw new InvalidOperationException("Injected render failure (test fixture) in PushFrame.");
#endif
                    _cam.enabled = true;
                    _cam.Render();
                }
                finally
                {
                    try { _cam.enabled = false; } catch { }
                    try { GraphicsSettings.defaultRenderPipeline = savedPipe; } catch { }
                }
                var prev = RenderTexture.active;
                RenderTexture.active = _rt;
                _readTex.ReadPixels(new Rect(0, 0, FrameWidth, FrameHeight), 0, 0, false);
                _readTex.Apply(false);
                RenderTexture.active = prev;

                byte[] raw = _readTex.GetRawTextureData();
                int row = FrameWidth * 4;
                for (int y = 0; y < FrameHeight / 2; y++)
                {
                    int a = y * row, b = (FrameHeight - 1 - y) * row;
                    for (int x = 0; x < row; x++)
                    {
                        byte t = raw[a + x]; raw[a + x] = raw[b + x]; raw[b + x] = t;
                    }
                }
                Buffer.BlockCopy(raw, 0, _send, 0, raw.Length);
#if THOR_DEBUG
                try
                {
                    string marker = Path.Combine(Application.persistentDataPath, "dump_frame.txt");
                    if (File.Exists(marker))
                    {
                        File.Delete(marker);
                        var dump = new Texture2D(FrameWidth, FrameHeight, TextureFormat.RGBA32, false);
                        dump.LoadRawTextureData(raw);
                        dump.Apply(false);
                        File.WriteAllBytes(Path.Combine(Application.persistentDataPath, "companion-frame.png"), dump.EncodeToPNG());
                        UnityEngine.Object.Destroy(dump);
                    }
                }
                catch (Exception de)
                {
                    CompanionDiagnostics.Log("frame dump failed: " + de.GetType().Name + ": " + de.Message);
                }
#endif
                bool ok = false;
                try { ok = _transport.SendFrame(_send, FrameWidth, FrameHeight); }
                catch (Exception e)
                {
                    CompanionDiagnostics.Report("transport", e,
                        "The Android companion transport threw while sending a frame; the game is unaffected. " + CompanionDiagnostics.GetExportHint(),
                        title: "COMPANION DISPLAY ERROR");
                }
                if (!ok)
                {
                    _pushFailures++;
                    if (_pushFailures >= 3)
                    {
                        _transportDisabled = true;
                        CompanionDiagnostics.Report("transport", null,
                            "Frame push failed 3 times; companion output disabled for this session. Toggling the companion or reconnecting the display retries. " + CompanionDiagnostics.GetExportHint(),
                            title: "COMPANION DISPLAY ERROR");
                    }
                }
                else
                {
                    _pushFailures = 0;
                }
            }
            catch (Exception e)
            {
                _renderFailures++;
                CompanionDiagnostics.Report("render", e,
                    "Companion rendering failed; the game continues. After 3 failures companion output is disabled for this session. " + CompanionDiagnostics.GetExportHint(),
                    title: "COMPANION RENDER ERROR");
                if (_renderFailures >= 3) _transportDisabled = true;
            }
        }
    }
}
