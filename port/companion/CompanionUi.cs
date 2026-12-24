using System;
using System.IO;
using System.Reflection;
using MGSC;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Quasimorph.Companion
{
    /// <summary>Game-UI helpers shared by built-in elements and later mod elements.</summary>
    public static class CompanionUi
    {
        static GameObject _stash;
        static Transform _captionTemplate;
        static TextMeshProUGUI _textTemplate;
        static GameObject _errorTemplateWindow;

        internal static void Init(GameObject stash)
        {
            _stash = stash;
            _captionTemplate = null;
            _textTemplate = null;
            _errorTemplateWindow = null;
        }

        public static GameObject Stash { get { return _stash; } }

        public static GameObject ClonePrefab(string resourcePath)
        {
            try
            {
#if THOR_DEBUG
                try
                {
                    string faultPath = Path.Combine(Application.persistentDataPath, "fault_prefab.txt");
                    if (File.Exists(faultPath) && File.ReadAllText(faultPath).Trim() == resourcePath)
                        return null;
                }
                catch { }
#endif
                var prefab = CustomResources.Load(resourcePath) as GameObject;
                if (prefab == null) return null;
                return InstantiatePrefab(prefab);
            }
            catch { return null; }
        }

        public static GameObject InstantiatePrefab(GameObject prefab)
        {
            if (prefab == null) return null;
            bool was = prefab.activeSelf;
            if (was) prefab.SetActive(false);
            try
            {
                var clone = UnityEngine.Object.Instantiate(prefab, _stash != null ? _stash.transform : null, false);
                clone.name = prefab.name + "(Companion)";
                return clone;
            }
            finally
            {
                if (was) prefab.SetActive(true);
            }
        }

        public static Transform FindDeep(Transform root, string name)
        {
            if (root == null) return null;
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                var r = FindDeep(root.GetChild(i), name);
                if (r != null) return r;
            }
            return null;
        }

        public static Transform FindPath(Transform root, params string[] names)
        {
            Transform cur = root;
            for (int i = 0; i < names.Length && cur != null; i++) cur = FindDeep(cur, names[i]);
            return cur;
        }

        public static void HideDeep(Transform root, string name)
        {
            var t = FindDeep(root, name);
            if (t != null) t.gameObject.SetActive(false);
        }

        public static void Stretch(Transform t)
        {
            var rt = t as RectTransform;
            if (rt == null) return;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        public static void SetNormalizedRect(RectTransform rt, float[] r)
        {
            if (rt == null || r == null || r.Length != 4) return;
            float x = Mathf.Clamp01(r[0]), y = Mathf.Clamp01(r[1]);
            float w = Mathf.Clamp(r[2], 0.001f, 1f - x > 0f ? 1f - x : 1f);
            float h = Mathf.Clamp(r[3], 0.001f, 1f - y > 0f ? 1f - y : 1f);
            // normalized top-left rect inside parent
            rt.anchorMin = new Vector2(x, 1f - y - h);
            rt.anchorMax = new Vector2(x + w, 1f - y);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        public static T Field<T>(object obj, string name) where T : class
        {
            try
            {
                if (obj == null) return null;
                var f = obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return f == null ? null : f.GetValue(obj) as T;
            }
            catch { return null; }
        }

        public static object FieldValue(object obj, string name)
        {
            try
            {
                if (obj == null) return null;
                var f = obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return f == null ? null : f.GetValue(obj);
            }
            catch { return null; }
        }

        public static void SetField(object obj, string name, object value)
        {
            try
            {
                if (obj == null) return;
                var f = obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null) f.SetValue(obj, value);
            }
            catch { }
        }

        public static void SetLayerRecursive(GameObject go, int layer)
        {
            if (go == null) return;
            go.layer = layer;
            for (int i = 0; i < go.transform.childCount; i++)
                SetLayerRecursive(go.transform.GetChild(i).gameObject, layer);
        }

        public static void ApplyCaption(Transform captionBlock, string text)
        {
            if (captionBlock == null) return;
            var cap = FindDeep(captionBlock, "Caption");
            if (cap == null) return;
            var lbl = cap.GetComponent<LocalizableLabel>();
            if (lbl != null)
            {
                lbl.enabled = false;
                SetField(lbl, "_label", text);
            }
            var t = cap.GetComponent<TextMeshProUGUI>();
            if (t != null) t.text = text;
        }

        public static Transform CreateCaption(Transform parent, string title, float yOffset = 2f)
        {
            try
            {
                if (_captionTemplate == null)
                {
                    var root = ClonePrefab("UI/Dungeon/ManageRaidScreen");
                    if (root == null) return null;
                    var cb = FindDeep(root.transform, "CaptionBlock");
                    if (cb == null) { UnityEngine.Object.Destroy(root); return null; }
                    var holder = new GameObject("CaptionTemplate", typeof(RectTransform));
                    holder.transform.SetParent(_stash.transform, false);
                    holder.SetActive(false);
                    cb.SetParent(holder.transform, false);
                    _captionTemplate = cb;
                    UnityEngine.Object.Destroy(root);
                }
                var clone = UnityEngine.Object.Instantiate(_captionTemplate.gameObject, parent, false) as GameObject;
                if (clone == null) return null;
                var rt = (RectTransform)clone.transform;
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(0.5f, 1f);
                rt.anchoredPosition = new Vector2(-9f, yOffset);
                rt.sizeDelta = new Vector2(-18f, 18f);
                HideDeep(clone.transform, "CrossButton");
                ApplyCaption(clone.transform, title);
                clone.SetActive(true);
                return clone.transform;
            }
            catch { return null; }
        }

        static TextMeshProUGUI GetTextTemplate()
        {
            if (_textTemplate != null) return _textTemplate;
            try
            {
                var root = ClonePrefab("UI/Space/PrepareRaidScreen");
                if (root == null) return null;
                var t = FindDeep(root.transform, "Desc");
                if (t == null) t = FindDeep(root.transform, "Details");
                _textTemplate = t == null ? null : t.GetComponent<TextMeshProUGUI>();
                if (_textTemplate == null) { UnityEngine.Object.Destroy(root); return null; }
                // Keep the template clone under the inactive stash so its components stay alive.
                root.name = "TextTemplateSource";
                root.SetActive(false);
                return _textTemplate;
            }
            catch { return null; }
        }

        public static TextMeshProUGUI CreateText(Transform parent, string name, string text)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(TextMeshProUGUI));
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            var tmp = go.GetComponent<TextMeshProUGUI>();
            var tmpl = GetTextTemplate();
            if (tmpl != null)
            {
                tmp.font = tmpl.font;
                tmp.fontSharedMaterial = tmpl.fontSharedMaterial;
                tmp.fontSize = tmpl.fontSize;
                tmp.color = tmpl.color;
                tmp.alignment = tmpl.alignment;
                tmp.richText = tmpl.richText;
                tmp.textWrappingMode = TextWrappingModes.Normal;
                tmp.overflowMode = TextOverflowModes.Overflow;
            }
            else
            {
                tmp.fontSize = 14f;
                tmp.color = new Color(0.85f, 0.9f, 0.85f, 1f);
            }
            tmp.raycastTarget = false;
            tmp.text = text ?? string.Empty;
            return tmp;
        }

        public static GameObject CreateDiagnosticCard(Transform parent, DiagnosticRecord rec)
        {
            try
            {
                if (_errorTemplateWindow == null)
                {
                    var root = ClonePrefab("UI/Dungeon/ManageRaidScreen");
                    if (root == null) return null;
                    var win = FindDeep(root.transform, "Window");
                    if (win == null) { UnityEngine.Object.Destroy(root); return null; }
                    var holder = new GameObject("DiagnosticCardTemplate", typeof(RectTransform));
                    holder.transform.SetParent(_stash.transform, false);
                    holder.SetActive(false);
                    win.SetParent(holder.transform, false);
                    _errorTemplateWindow = win.gameObject;
                    UnityEngine.Object.Destroy(root);
                }
                var clone = UnityEngine.Object.Instantiate(_errorTemplateWindow, parent, false) as GameObject;
                if (clone == null) return null;
                clone.name = "DiagnosticCard";
                var rt = (RectTransform)clone.transform;
                Stretch(rt);
                HideDeep(clone.transform, "CrossButton");
                HideDeep(clone.transform, "AnimatedPortraitView");
                HideDeep(clone.transform, "PortraitBorder");
                HideDeep(clone.transform, "EvacuationButton");
                HideDeep(clone.transform, "CallCapsuleButton");
                HideDeep(clone.transform, "LeaveStationButton");
                HideDeep(clone.transform, "Scroll View");
                HideDeep(clone.transform, "CommonScrollBar");
                var bg = FindDeep(clone.transform, "Background") as RectTransform;
                if (bg != null) Stretch(bg);
                var cb = FindDeep(clone.transform, "CaptionBlock");
                if (cb != null)
                {
                    ApplyCaption(cb, string.IsNullOrEmpty(rec.Title) ? "COMPANION ERROR" : rec.Title);
                    var crt = (RectTransform)cb.transform;
                    crt.anchorMin = new Vector2(0f, 1f);
                    crt.anchorMax = new Vector2(1f, 1f);
                    crt.pivot = new Vector2(0.5f, 1f);
                    crt.anchoredPosition = new Vector2(-9f, 2f);
                    crt.sizeDelta = new Vector2(-18f, 18f);
                }
                var body = CreateText(clone.transform, "DiagnosticBody", CompanionDiagnostics.FormatPlain(rec));
                var brt = (RectTransform)body.transform;
                brt.anchorMin = Vector2.zero;
                brt.anchorMax = Vector2.one;
                brt.pivot = new Vector2(0.5f, 0.5f);
                brt.offsetMin = new Vector2(12f, 10f);
                brt.offsetMax = new Vector2(-12f, -26f);
                body.fontSize = Mathf.Min(body.fontSize, 16f);
                body.color = new Color(0.86f, 0.93f, 0.86f, 1f);
                body.alignment = TextAlignmentOptions.TopLeft;
                body.textWrappingMode = TextWrappingModes.Normal;
                body.richText = true;
                clone.SetActive(true);
                SetLayerRecursive(clone, 31);
                return clone;
            }
            catch (Exception e)
            {
                CompanionDiagnostics.Log("could not build diagnostic card: " + e.GetType().Name + ": " + e.Message);
                return null;
            }
        }
    }
}
