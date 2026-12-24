using System;
using System.Collections.Generic;
using System.Reflection;
using MGSC;
using UnityEngine;
using UnityEngine.UI;

namespace QuasimorphDroid
{
    /// <summary>
    /// Navigable for one Mod Config Menu mod-list entry (the left list of Toggle items that switches
    /// the mod). MCM never wrapped those Toggle items, so with a gamepad they could not be reached
    /// at all; this focuses them with the game's highlight overlay and confirms by turning the
    /// Toggle on (which fires MCM's SwitchToMod listener).
    /// </summary>
    public sealed class McmModNav : Navigable
    {
        public Toggle toggle;
        public Image hover;

        public override bool IsInteractable
        {
            get { return toggle != null && toggle.IsInteractable(); }
        }

        public override void Select()
        {
            if (hover != null) hover.gameObject.SetActive(true);
        }

        public override void Diselect()
        {
            if (hover != null) hover.gameObject.SetActive(false);
        }

        public override void EvaluateConfirm()
        {
            if (toggle == null || !toggle.IsInteractable()) return;
            McmCompat.PlayClick();
            if (!toggle.isOn) toggle.isOn = true;
        }
    }

    /// <summary>
    /// Navigable for the plain UnityEngine.UI.Button controls MCM builds (colour swatch rows,
    /// Save / Default, confirmation dialog buttons, colour picker buttons): focus highlight +
    /// Confirm invokes the Button's onClick.
    /// </summary>
    public sealed class McmButtonNav : Navigable
    {
        public Button button;
        public Image hover;

        public override bool IsInteractable
        {
            get { return button != null && button.IsInteractable(); }
        }

        public override void Select()
        {
            if (hover != null) hover.gameObject.SetActive(true);
        }

        public override void Diselect()
        {
            if (hover != null) hover.gameObject.SetActive(false);
        }

        public override void EvaluateConfirm()
        {
            if (button == null || !button.IsInteractable()) return;
            McmCompat.PlayClick();
            button.onClick.Invoke();
        }
    }

    /// <summary>
    /// Makes Mod Config Menu (Crynano_ModConfigMenu) usable with a gamepad / the on-screen gamepad.
    ///
    /// MCM is programmed for mouse + keyboard: of all its controls only the bool row got a game
    /// navigable (MGSC.ToggleWrapper with its private _toggle left null), the range rows got a
    /// SliderWrapper with its private _border null (SliderWrapper.Select throws NullReferenceException
    /// -> UI.Process aborts) and step 0 (d-pad does nothing), and the dropdown, the mod list, the
    /// colour buttons, Save / Default, the unsaved-changes confirmation and the colour picker
    /// buttons had no Navigable at all. On top of that nothing scrolled the lists when the
    /// selected element moved out of view.
    ///
    /// McmCompat.Tick (DroidOverlay.Update, every frame):
    ///   * fixes the prefab templates and live rows: ToggleWrapper._toggle/_border, SliderWrapper._border
    ///     and _sliderStep (1 for whole-number sliders, 1% of the range otherwise), adds
    ///     MGSC.DropdownWrapper to TMP_Dropdown rows (MCM's dropdown sits at a different child index
    ///     than the game's), adds McmModNav to mod-list Toggles and McmButtonNav to plain Buttons;
    ///   * selects a sensible element when an MCM view (main / confirmation / colour picker) opens
    ///     or the input mode returns to the gamepad;
    ///   * keeps the focused element visible in its ScrollRect (the MCM ScrollRects have no
    ///     VerticalScrollRectWrapper).
    /// </summary>
    public static class McmCompat
    {
        const int KindNone = -1, KindMcm = 0, KindDialog = 1, KindPicker = 2;

        static readonly FieldInfo ToggleField =
            typeof(ToggleWrapper).GetField("_toggle", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo ToggleBorderField =
            typeof(ToggleWrapper).GetField("_border", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo SliderBorderField =
            typeof(SliderWrapper).GetField("_border", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo SliderStepField =
            typeof(SliderWrapper).GetField("_sliderStep", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo DropdownField =
            typeof(DropdownWrapper).GetField("_dropdown", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo DropdownBorderField =
            typeof(DropdownWrapper).GetField("_border", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo DropdownIndexField =
            typeof(DropdownWrapper).GetField("_runtimeDropdownChildIndex", BindingFlags.Instance | BindingFlags.NonPublic);

        static Transform _view;
        static Transform _mcmView;
        static int _kind = KindNone;
        static int _lastMode = -1;
        static bool _pendingFocus;
        static float _focusAt, _focusDeadline;
        static float _nextScan;
        static Navigable _lastSelected;
        static bool _templatesFixed;
        static float _lastErrLog, _lastScrollErrLog;
        static int _fixedToggles, _fixedSliders, _addedModNavs, _addedBtnNavs, _addedDropdowns;
        static Sprite _focusSprite;
        static Texture2D _focusTex;

        internal static void PlayClick()
        {
            try
            {
                var sc = SingletonMonoBehaviour<SoundController>.Instance;
                var ss = SingletonMonoBehaviour<SoundsStorage>.Instance;
                if (sc != null && ss != null && ss.ButtonClick != null) sc.PlayUiSound(ss.ButtonClick);
            }
            catch { }
        }

        public static void Tick()
        {
            try
            {
                TickInner();
            }
            catch (Exception e)
            {
                if (Time.unscaledTime - _lastErrLog > 5f)
                {
                    _lastErrLog = Time.unscaledTime;
                    DroidLog.Write("mcm compat: " + e);
                }
            }
        }

        static void ResetView()
        {
            _view = null;
            _kind = KindNone;
            _pendingFocus = false;
            _lastSelected = null;
        }

        static void TickInner()
        {
            if (SingletonMonoBehaviour<UI>.Instance == null) return;
            var active = UI.GetActiveViews();
            if (active == null || active.Count == 0) { ResetView(); return; }
            MonoBehaviour top = active[0];
            if (top == null) { ResetView(); return; }
            string tn = top.GetType().Name;
            int kind = tn == "ModConfigMenu" ? KindMcm
                     : tn == "ChangeModConfirmationPanel" ? KindDialog
                     : tn == "ColorPickerController" ? KindPicker : KindNone;
            if (kind == KindNone) { ResetView(); return; }

            var ic = SingletonMonoBehaviour<InputController>.Instance;
            int mode = ic != null ? (int)ic.Mode : -1;
            bool navMode = mode == (int)InputController.InputMode.Controller ||
                           mode == (int)InputController.InputMode.KeyboardOnly;
            float now = Time.unscaledTime;
            Transform tv = top.transform;

            if (_view != tv || _kind != kind)
            {
                _view = tv;
                _kind = kind;
                if (kind == KindMcm) _mcmView = tv;
                _pendingFocus = true;
                _focusAt = now + 0.08f;
                _focusDeadline = now + 3f;
                _nextScan = 0f;
                _lastSelected = null;
                _templatesFixed = false;
                DroidLog.Write("mcm: view '" + tn + "'");
            }
            if (_lastMode != mode)
            {
                _lastMode = mode;
                if (navMode)
                {
                    _pendingFocus = true;
                    _focusAt = now + 0.05f;
                    _focusDeadline = now + 1.5f;
                    _nextScan = 0f;
                }
            }

            if (now >= _nextScan)
            {
                _nextScan = now + (_templatesFixed && kind == KindMcm ? 0.35f : 0.1f);
                if (kind == KindMcm) ScanMcm(tv);
                else ScanButtons(tv);
            }

            if (kind == KindMcm) TrackSelection(tv);
            if (_pendingFocus && navMode && now >= _focusAt) DoFocus(tv, kind, now);
        }

        // ------------------------------------------------------------------ focus visuals

        static Sprite EnsureBorderSprite()
        {
            if (_focusSprite != null) return _focusSprite;
            int n = 24;
            _focusTex = new Texture2D(n, n, TextureFormat.RGBA32, false);
            var px = new Color32[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    bool edge = x < 3 || y < 3 || x >= n - 3 || y >= n - 3;
                    px[y * n + x] = edge ? new Color32(255, 255, 255, 255) : new Color32(255, 255, 255, 0);
                }
            _focusTex.SetPixels32(px);
            _focusTex.Apply();
            _focusTex.filterMode = FilterMode.Bilinear;
            _focusTex.hideFlags = HideFlags.HideAndDontSave;
            _focusTex.name = "McmBorderTex";
            _focusSprite = Sprite.Create(_focusTex, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f, 0,
                                         SpriteMeshType.FullRect, new Vector4(4, 4, 4, 4));
            _focusSprite.hideFlags = HideFlags.HideAndDontSave;
            return _focusSprite;
        }

        /// <summary>The row's own "Hover" Image if it has one (the game highlight sprite), else a
        /// created overlay child "McmFocus" stretched over the host (inactive until focused).</summary>
        static Image _hoverTemplate;

        /// <summary>Stretch an existing UI Image (the MCM row Hover or our clone of it) over host.</summary>
        static void StretchOver(Image image, Transform host)
        {
            var rt = image.transform as RectTransform;
            if (rt == null) return;
            try { image.gameObject.layer = host.gameObject.layer; } catch { }
            rt.SetParent(host, false);
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(1f, 1f);
            rt.offsetMax = new Vector2(-1f, -1f);
            rt.localScale = Vector3.one;
            rt.localRotation = Quaternion.identity;
            image.raycastTarget = false;
        }

        static Image FindOrCreateHover(Transform host)
        {
            if (host == null) return null;
            Transform existing = host.Find("Hover");
            if (existing != null)
            {
                var img = existing.GetComponent<Image>();
                if (img != null) return img;
            }
            existing = host.Find("McmFocus");
            if (existing != null)
            {
                var img = existing.GetComponent<Image>();
                if (img != null) return img;
            }
            Image image = null;
            if (_hoverTemplate != null)
            {
                // clone the mod's own row Hover (the game highlight sprite) so the overlay looks and
                // renders exactly like the prefab's hover images
                var clone = UnityEngine.Object.Instantiate(_hoverTemplate, host, false);
                clone.name = "McmFocus";
                image = clone;
            }
            else
            {
                var go = new GameObject("McmFocus", typeof(RectTransform));
                image = go.AddComponent<Image>();
                image.sprite = EnsureBorderSprite();
                image.type = Image.Type.Sliced;
                image.color = new Color(1f, 0.92f, 0.35f, 1f);
            }
            StretchOver(image, host);
            image.gameObject.SetActive(false);
            DroidLog.Write("mcm: + focus overlay under '" + host.name + "' (template=" + (_hoverTemplate != null) + ")");
            return image;
        }

        static bool IsOwnHover(Image h, Transform host)
        {
            return h != null && host != null && h.transform.IsChildOf(host);
        }

        // ------------------------------------------------------------------ MCM view scanning

        static void ScanMcm(Transform view)
        {
            if (!_templatesFixed) { FixTemplates(view); _templatesFixed = true; }

            // left mod list: Toggle entries made navigable
            Transform modsContent = view.Find("ModList/ModsScroll/Viewport/Content");
            if (modsContent != null)
            {
                for (int i = 0; i < modsContent.childCount; i++)
                {
                    Transform item = modsContent.GetChild(i);
                    if (item == null || !item.gameObject.activeInHierarchy) continue;
                    Toggle tg = item.GetComponent<Toggle>();
                    if (tg == null) continue;
                    var nav = item.GetComponent<McmModNav>();
                    if (nav == null)
                    {
                        nav = item.gameObject.AddComponent<McmModNav>();
                        _addedModNavs++;
                        DroidLog.Write("mcm: + mod entry nav '" + item.name + "' [" + _addedModNavs + "]");
                    }
                    nav.toggle = tg;
                    if (!IsOwnHover(nav.hover, item))
                    {
                        nav.hover = FindOrCreateHover(item);
                        // distinct from the mod's own yellow "Selected" border (which marks the active
                        // mod): orange = keyboard/gamepad focus
                        if (nav.hover != null && nav.hover.sprite != null) nav.hover.color = new Color(1f, 0.55f, 0.35f, 1f);
                    }
                }
            }

            // right config area: rows of the active mod root (and any other active roots)
            Transform contentRoot = view.Find("ConfigArea/ContentRoot");
            if (contentRoot != null)
            {
                for (int i = 0; i < contentRoot.childCount; i++)
                {
                    Transform modRoot = contentRoot.GetChild(i);
                    if (modRoot == null || !modRoot.gameObject.activeInHierarchy) continue;
                    ScrollRect sr = modRoot.GetComponent<ScrollRect>();
                    Transform rows = sr != null && sr.content != null ? (Transform)sr.content : modRoot.Find("Viewport/Content");
                    if (rows == null) continue;
                    for (int r = 0; r < rows.childCount; r++)
                    {
                        Transform row = rows.GetChild(r);
                        if (row != null && row.gameObject.activeInHierarchy) ScanRow(row, view);
                    }
                }
            }

            EnsureButtonNav(view.Find("ConfigArea/SaveButton"), view);
            EnsureButtonNav(view.Find("ConfigArea/DefaultButton"), view);
        }

        static void FixTemplates(Transform view)
        {
            if (_hoverTemplate == null)
            {
                Transform ho = view.Find("ConfigArea/Prefabs/BoolConfig/Toggle/Hover");
                if (ho == null) ho = view.Find("ConfigArea/Prefabs/RangeConfig/Slider/RangeComponent/Hover");
                if (ho != null) _hoverTemplate = ho.GetComponent<Image>();
            }
            Transform pre = view.Find("ConfigArea/Prefabs");
            if (pre == null) return;
            var tws = pre.GetComponentsInChildren<ToggleWrapper>(true);
            for (int i = 0; i < tws.Length; i++) FixToggleWrapper(tws[i], view);
            var sws = pre.GetComponentsInChildren<SliderWrapper>(true);
            for (int i = 0; i < sws.Length; i++) FixSliderWrapper(sws[i], view);
            var mbs = pre.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < mbs.Length; i++)
            {
                var mb = mbs[i];
                if (mb != null && mb.GetType().FullName == "TMPro.TMP_Dropdown") EnsureDropdownWrapper(mb, view);
            }
        }

        static void ScanRow(Transform row, Transform view)
        {
            var tws = row.GetComponentsInChildren<ToggleWrapper>(true);
            for (int i = 0; i < tws.Length; i++) FixToggleWrapper(tws[i], view);
            var sws = row.GetComponentsInChildren<SliderWrapper>(true);
            for (int i = 0; i < sws.Length; i++) FixSliderWrapper(sws[i], view);
            var mbs = row.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < mbs.Length; i++)
            {
                var mb = mbs[i];
                if (mb != null && mb.GetType().FullName == "TMPro.TMP_Dropdown") EnsureDropdownWrapper(mb, view);
            }
            var btns = row.GetComponentsInChildren<Button>(true);
            for (int i = 0; i < btns.Length; i++)
            {
                var b = btns[i];
                if (b == null || b.GetComponent<Navigable>() != null) continue;
                EnsureButtonNav(b.transform, view);
            }
        }

        static void FixToggleWrapper(ToggleWrapper tw, Transform view)
        {
            if (tw == null) return;
            if (ToggleField.GetValue(tw) == null)
            {
                Toggle tg = tw.GetComponent<Toggle>();
                if (tg == null) tg = tw.GetComponentInChildren<Toggle>(true);
                if (tg != null)
                {
                    ToggleField.SetValue(tw, tg);
                    _fixedToggles++;
                    DroidLog.Write("mcm: fixed ToggleWrapper '" + tw.name + "' _toggle [" + _fixedToggles + "]");
                }
            }
            var border = ToggleBorderField.GetValue(tw) as Image;
            if (!IsOwnHover(border, tw.transform))
            {
                Image h = FindOrCreateHover(tw.transform);
                if (h != null)
                {
                    ToggleBorderField.SetValue(tw, h);
                    if (!_templatesFixed && h.gameObject.activeSelf) h.gameObject.SetActive(false);
                }
            }
        }

        static void FixSliderWrapper(SliderWrapper sw, Transform view)
        {
            if (sw == null) return;
            var border = SliderBorderField.GetValue(sw) as Image;
            if (!IsOwnHover(border, sw.transform))
            {
                Image h = FindOrCreateHover(sw.transform);
                if (h != null)
                {
                    SliderBorderField.SetValue(sw, h);
                    if (!_templatesFixed && h.gameObject.activeSelf) h.gameObject.SetActive(false);
                }
            }
            Slider sl = sw.GetComponent<Slider>();
            if (sl == null) sl = sw.GetComponentInChildren<Slider>(true);
            if (sl != null)
            {
                float step = sl.wholeNumbers ? 1f : Mathf.Max(0.01f, (sl.maxValue - sl.minValue) / 100f);
                object cur = SliderStepField.GetValue(sw);
                float curF = cur is float f ? f : 0f;
                if (Mathf.Abs(curF - step) > 1e-5f)
                {
                    sw.SetSliderStep(step);
                    _fixedSliders++;
                    DroidLog.Write("mcm: SliderWrapper '" + sw.name + "' step " + step.ToString("0.####") + " [" + _fixedSliders + "]");
                }
            }
        }

        static void EnsureDropdownWrapper(MonoBehaviour dd, Transform view)
        {
            if (dd == null) return;
            GameObject go = dd.gameObject;
            Transform row = go.transform.parent != null ? go.transform.parent : go.transform;
            var dw = go.GetComponent<DropdownWrapper>();
            if (dw == null)
            {
                bool wasActive = go.activeSelf;
                if (wasActive) go.SetActive(false);      // defer Awake until _dropdown/_border are set
                dw = go.AddComponent<DropdownWrapper>();
                _addedDropdowns++;
                DropdownField.SetValue(dw, dd);
                Image h = FindOrCreateHover(row);
                if (h != null) DropdownBorderField.SetValue(dw, h);
                // TMP_Dropdown.Show appends the expanded list clone as the last child of the dropdown GO
                int idx = go.transform.childCount;
                DropdownIndexField.SetValue(dw, idx);
                if (wasActive) go.SetActive(true);
                DroidLog.Write("mcm: + DropdownWrapper '" + go.name + "' listIndex=" + idx + " [" + _addedDropdowns + "]");
                return;
            }
            if (DropdownField.GetValue(dw) == null) DropdownField.SetValue(dw, dd);
            var border = DropdownBorderField.GetValue(dw) as Image;
            if (border == null || border.transform.parent != row)
            {
                Image h = FindOrCreateHover(row);
                if (h != null) DropdownBorderField.SetValue(dw, h);
            }
        }

        static void EnsureButtonNav(Transform tr, Transform view)
        {
            if (tr == null) return;
            Button b = tr.GetComponent<Button>();
            if (b == null) b = tr.GetComponentInChildren<Button>(true);
            if (b == null) return;
            if (b.GetComponent<Navigable>() != null) return;       // already a game button (CommonButton etc.)
            var nav = b.GetComponent<McmButtonNav>();
            if (nav == null)
            {
                nav = b.gameObject.AddComponent<McmButtonNav>();
                _addedBtnNavs++;
                DroidLog.Write("mcm: + button nav '" + b.name + "' [" + _addedBtnNavs + "]");
            }
            nav.button = b;
            if (!IsOwnHover(nav.hover, b.transform))
            {
                nav.hover = FindOrCreateHover(b.transform);
                if (nav.hover != null) nav.hover.gameObject.SetActive(false);
            }
        }

        static void ScanButtons(Transform view)
        {
            var btns = view.GetComponentsInChildren<Button>(true);
            for (int i = 0; i < btns.Length; i++)
            {
                var b = btns[i];
                if (b == null || b.GetComponent<Navigable>() != null) continue;
                EnsureButtonNav(b.transform, view);
            }
        }

        // ------------------------------------------------------------------ selection, scrolling, default focus

        static void TrackSelection(Transform view)
        {
            var navigation = UI.Navigation;
            Navigable sel = navigation != null ? navigation.Selected : null;
            if (sel == _lastSelected) return;
            _lastSelected = sel;
            if (sel == null) return;
            Transform t = sel.transform;
            if (!t.IsChildOf(view)) return;
            try
            {
                for (Transform p = t; p != null && p != view; p = p.parent)
                {
                    ScrollRect sr = p.GetComponent<ScrollRect>();
                    if (sr == null || sr.content == null || sr.viewport == null) continue;
                    if (!t.IsChildOf(sr.content)) continue;
                    Transform direct;
                    if (!t.IsSubChildOf(sr.content, out direct) || direct == null) direct = t;
                    var contentRt = sr.content as RectTransform;
                    var selRt = direct as RectTransform;
                    if (contentRt == null || selRt == null) continue;
                    LayoutRebuilder.ForceRebuildLayoutImmediate(contentRt);
                    sr.RefreshScrollRectPositionY(contentRt, selRt);
                }
            }
            catch (Exception e)
            {
                if (Time.unscaledTime - _lastScrollErrLog > 5f)
                {
                    _lastScrollErrLog = Time.unscaledTime;
                    DroidLog.Write("mcm scroll: " + e);
                }
            }
        }

        static Navigable FirstUsableNavigable(Transform root)
        {
            if (root == null) return null;
            var navs = root.GetComponentsInChildren<Navigable>(false);
            for (int i = 0; i < navs.Length; i++)
            {
                var n = navs[i];
                if (n == null || !n.NavigationEnabled || !n.isActiveAndEnabled || !n.gameObject.activeInHierarchy) continue;
                bool ok;
                try { ok = n.IsInteractable; } catch { ok = false; }
                if (ok) return n;
            }
            return null;
        }

        static Navigable PickDefault(Transform view, int kind)
        {
            if (kind == KindMcm)
            {
                // current mod entry in the left list first, then the active mod's first setting
                Transform modsContent = view.Find("ModList/ModsScroll/Viewport/Content");
                if (modsContent != null)
                {
                    Transform first = null;
                    for (int i = 0; i < modsContent.childCount; i++)
                    {
                        Transform item = modsContent.GetChild(i);
                        if (item == null || !item.gameObject.activeInHierarchy) continue;
                        Toggle tg = item.GetComponent<Toggle>();
                        if (tg == null) continue;
                        if (first == null) first = item;
                        if (tg.isOn)
                        {
                            var nav = item.GetComponent<McmModNav>();
                            if (nav != null) return nav;
                        }
                    }
                    if (first != null)
                    {
                        var nav = first.GetComponent<McmModNav>();
                        if (nav != null) return nav;
                    }
                }
                Transform contentRoot = view.Find("ConfigArea/ContentRoot");
                if (contentRoot != null)
                {
                    for (int i = 0; i < contentRoot.childCount; i++)
                    {
                        Transform mr = contentRoot.GetChild(i);
                        if (mr == null || !mr.gameObject.activeInHierarchy) continue;
                        var n = FirstUsableNavigable(mr);
                        if (n != null) return n;
                    }
                }
                Transform back = view.Find("BackButton");
                if (back != null)
                {
                    var n = back.GetComponentInChildren<Navigable>(true);
                    if (n != null) return n;
                }
                return FirstUsableNavigable(view);
            }
            if (kind == KindDialog)
            {
                Transform t = view.Find("Panel/Buttons/AcceptButton");
                if (t != null)
                {
                    var n = t.GetComponent<McmButtonNav>();
                    if (n != null && n.isActiveAndEnabled) return n;
                }
                return FirstUsableNavigable(view);
            }
            if (kind == KindPicker)
            {
                Transform t = view.Find("BottomButtons/Accept");
                if (t != null)
                {
                    var n = t.GetComponent<McmButtonNav>();
                    if (n != null && n.isActiveAndEnabled) return n;
                }
                return FirstUsableNavigable(view);
            }
            return FirstUsableNavigable(view);
        }

        static void DoFocus(Transform view, int kind, float now)
        {
            if (now > _focusDeadline) { _pendingFocus = false; return; }
            var nav = UI.Navigation;
            if (nav == null) { _pendingFocus = false; return; }
            Navigable target = PickDefault(view, kind);
            if (target == null) return;
            nav.Select(target);
            if (nav.Selected != null && nav.Selected.transform.IsChildOf(view))
            {
                _pendingFocus = false;
                _lastSelected = nav.Selected;
                return;
            }
            nav.Select(target.transform.GetCenterPosition());
            if (nav.Selected != null && nav.Selected.transform.IsChildOf(view))
            {
                _pendingFocus = false;
                _lastSelected = nav.Selected;
            }
        }
    }
}
