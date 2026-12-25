using System;
using System.Reflection;
using MGSC;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Quasimorph.Companion
{
    internal static class CompanionErrors
    {
        public static string Hint()
        {
            return "See Options > Companion diagnostics or companion-errors.txt for details.";
        }
    }

    // ------------------------------------------------------------------ health.monitor

    public sealed class HealthMonitorElement : ICompanionElement
    {
        GameObject _source;
        HealthScreen _screen;
        RectTransform _win;
        Image _charImage, _charLines;
        PlayerHealthBar _healthBar;
        MethodInfo _refreshWounds;
        FieldInfo _charImageField, _charLinesField;
        string _actorId;

        public RectTransform Build(Transform parent, Vector2 size)
        {
            _source = CompanionUi.ClonePrefab("UI/Dungeon/HealthScreen");
            if (_source == null) throw new Exception("Prefab resource 'UI/Dungeon/HealthScreen' was not found.");
            _screen = _source.GetComponent<HealthScreen>();
            if (_screen == null) throw new Exception("HealthScreen component missing on prefab clone.");
            _screen.enabled = false;
            var win = CompanionUi.FindDeep(_source.transform, "HealthMonitorWindow");
            if (win == null) throw new Exception("HealthMonitorWindow child missing in HealthScreen prefab.");
            _win = (RectTransform)win;
            _win.SetParent(parent, false);
            CompanionUi.Stretch(_win);
            CompanionUi.HideDeep(_win, "CrossButton");
            CompanionUi.HideDeep(_win, "HealSupplyWindow");
            CompanionUi.HideDeep(_win, "PainThresholdBlock");
            CompanionUi.HideDeep(_win, "StarvationBlock");
            CompanionUi.HideDeep(_win, "AirBlock");
            CompanionUi.HideDeep(_win, "InfectionBlock");
            CompanionUi.HideDeep(_win, "PoisoningBlock");
            // The prefab is authored for a 314x167 window. Center its bottom-left content in the
            // larger companion cell by moving each bottom-left anchored child of Background.
            float dx = (size.x - 314f) * 0.5f;
            float dy = (size.y - 167f) * 0.5f;
            if (Mathf.Abs(dx) > 0.01f || Mathf.Abs(dy) > 0.01f)
            {
                var bg = CompanionUi.FindDeep(_win, "Background") as RectTransform;
                if (bg != null)
                {
                    for (int i = 0; i < bg.childCount; i++)
                    {
                        var ch = bg.GetChild(i) as RectTransform;
                        if (ch == null) continue;
                        if (ch.anchorMin.x < 0.25f && ch.anchorMax.x < 0.25f &&
                            ch.anchorMin.y < 0.25f && ch.anchorMax.y < 0.25f)
                            ch.anchoredPosition = new Vector2(ch.anchoredPosition.x + dx, ch.anchoredPosition.y + dy);
                    }
                }
            }
            _healthBar = _win.GetComponentInChildren<PlayerHealthBar>(true);
            _charImageField = typeof(HealthScreen).GetField("_characterImage", BindingFlags.Instance | BindingFlags.NonPublic);
            _charLinesField = typeof(HealthScreen).GetField("_characterLinesImage", BindingFlags.Instance | BindingFlags.NonPublic);
            _refreshWounds = typeof(HealthScreen).GetMethod("RefreshWoundSlots", BindingFlags.Instance | BindingFlags.NonPublic);
            _charImage = _charImageField == null ? null : _charImageField.GetValue(_screen) as Image;
            _charLines = _charLinesField == null ? null : _charLinesField.GetValue(_screen) as Image;
            if (_healthBar == null) throw new Exception("PlayerHealthBar missing in HealthMonitorWindow prefab.");
            if (_refreshWounds == null) throw new Exception("HealthScreen.RefreshWoundSlots not found (game assembly changed?).");
            return _win;
        }

        public void Activate(CompanionContext ctx) { }

        public void Update(CompanionContext ctx)
        {
            var creatures = ctx.Get<Creatures>();
            var player = creatures == null ? null : creatures.Player;
            var cd = player == null ? null : player.CreatureData;
            if (cd == null) return;
            if (cd.Health != null) _healthBar.Refresh(cd.Health);
            if (!string.Equals(_actorId, cd.ActorId))
            {
                _actorId = cd.ActorId;
                var rec = MGSC.Data.Actors.GetRecord(cd.ActorId);
                var desc = rec == null ? null : rec.ContentDescriptor as ActorDescriptor;
                if (desc != null)
                {
                    if (_charImage != null && desc.InventoryDummySprite != null)
                    {
                        _charImage.sprite = desc.InventoryDummySprite;
                        _charImage.SetNativeSize();
                    }
                    if (_charLines != null && desc.InventoryDummyLinesSprite != null)
                    {
                        _charLines.sprite = desc.InventoryDummyLinesSprite;
                        _charLines.SetNativeSize();
                    }
                }
            }
            _refreshWounds.Invoke(_screen, new object[] { cd });
        }

        public void Deactivate() { }

        public void Dispose()
        {
            if (_win != null) UnityEngine.Object.Destroy(_win.gameObject);
            if (_source != null) UnityEngine.Object.Destroy(_source);
            _win = null; _source = null;
        }
    }

    // ------------------------------------------------------------------ minimap.map

    public sealed class MinimapMapElement : ICompanionElement
    {
        GameObject _source;
        MinimapScreen _screen;
        Minimap _minimap;
        RawImage _raw;
        ScrollRect _scroll;
        RectTransform _playerIcon;
        Image _selectedTile;
        TextMeshProUGUI _stageName;
        RectTransform _content;
        RectTransform _viewport;
        RectTransform _workspace;
        GameObject _signalLost;

        public RectTransform Build(Transform parent, Vector2 size)
        {
            _source = CompanionUi.ClonePrefab("UI/Dungeon/MinimapScreen");
            if (_source == null) throw new Exception("Prefab resource 'UI/Dungeon/MinimapScreen' was not found.");
            _screen = _source.GetComponent<MinimapScreen>();
            if (_screen == null) throw new Exception("MinimapScreen component missing on prefab clone.");
            _screen.enabled = false;
            var content = CompanionUi.FindDeep(_source.transform, "Content");
            if (content == null) throw new Exception("MinimapScreen Content child missing.");
            _content = (RectTransform)content;
            _content.SetParent(parent, false);
            CompanionUi.Stretch(_content);
            _workspace = CompanionUi.FindDeep(_content, "MinimapWorkspace") as RectTransform;
            if (_workspace != null)
            {
                _workspace.anchorMin = _workspace.anchorMax = new Vector2(0.5f, 0.5f);
                _workspace.pivot = new Vector2(0.5f, 0.5f);
                _workspace.anchoredPosition = new Vector2(0f, -8f);
                _workspace.sizeDelta = new Vector2(Mathf.Max(1f, size.x - 16f), Mathf.Max(1f, size.y - 40f));
            }
            _viewport = CompanionUi.FindDeep(_content, "Viewport") as RectTransform;
            if (_viewport != null && _viewport.GetComponent<RectMask2D>() == null)
            {
                var rm = _viewport.gameObject.AddComponent<RectMask2D>();
                rm.padding = Vector4.zero;
                rm.softness = Vector2Int.zero;
            }
            CompanionUi.HideDeep(_content, "CrossButton");
            var signalLost = CompanionUi.FindDeep(_content, "SignalLost");
            _signalLost = signalLost != null ? signalLost.gameObject : null;
            if (_signalLost != null) _signalLost.SetActive(false);
            CompanionUi.HideDeep(_content, "MapNavigationButtons");
            CompanionUi.HideDeep(_content, "CellUnderCursorLabel");
            _minimap = _content.GetComponentInChildren<Minimap>(true);
            if (_minimap == null) throw new Exception("Minimap component missing in MinimapScreen Content.");
            _minimap.enabled = false;
            _raw = _minimap.rawMinimap;
            _scroll = CompanionUi.Field<ScrollRect>(_screen, "_scrollRect");
            if (_scroll == null) _scroll = _content.GetComponentInChildren<ScrollRect>(true);
            _playerIcon = CompanionUi.Field<RectTransform>(_screen, "_playerIcon");
            if (_playerIcon == null)
            {
                var pi = CompanionUi.FindDeep(_content, "PlayerIcon");
                if (pi != null) _playerIcon = pi as RectTransform;
            }
            _selectedTile = CompanionUi.Field<Image>(_screen, "_selectedTileImage");
            if (_selectedTile == null)
            {
                var st = CompanionUi.FindDeep(_content, "SelectedTileImage");
                if (st != null) _selectedTile = st.GetComponent<Image>();
            }
            if (_selectedTile != null) _selectedTile.gameObject.SetActive(false);
            _stageName = CompanionUi.Field<TextMeshProUGUI>(_screen, "_stageName");
            if (_raw == null) throw new Exception("Minimap.rawMinimap is missing.");
            return _content;
        }

        public void Activate(CompanionContext ctx) { }

        public void Update(CompanionContext ctx)
        {
            var map = ctx.Get<MapGrid>();
            var fog = ctx.Get<FogOfWar>();
            var loc = ctx.Get<LocationMetadata>();
            // Same three checks as the game's MinimapScreen.OnEnable: the signal is lost when the
            // location metadata is missing or none of its scan channels (monsters/items/exit) work.
            bool signalLost = loc == null
                || (!loc.ScanMonsters && !loc.ScanItems && !loc.ScanExit)
                || map == null || fog == null || fog.MapTexture == null;
            SetSignalLost(signalLost);
            if (signalLost) return;
            try
            {
                fog.RefreshMinimap(loc.ScanMonsters, loc.ScanItems, loc.ScanExit);
            }
            catch { }
            _raw.texture = fog.MapTexture;
            float scale = _minimap.minimapScale > 0f ? _minimap.minimapScale : 4f;
            float w = map.MaxWidth * scale, h = map.MaxHeight * scale;
            _raw.rectTransform.sizeDelta = new Vector2(w, h);
            if (_minimap.minimapRect != null) _minimap.minimapRect.sizeDelta = new Vector2(w, h);
            var creatures = ctx.Get<Creatures>();
            var player = creatures == null ? null : creatures.Player;
            var cd = player == null ? null : player.CreatureData;
            if (cd == null) return;
            int px0 = cd.Position.X, py0 = cd.Position.Y;
            var rt = _minimap.transform as RectTransform;
            if (rt != null)
            {
                float vw = 294f, vh = 130f;
                if (_viewport != null)
                {
                    if (_viewport.rect.width > 10f) vw = _viewport.rect.width;
                    if (_viewport.rect.height > 10f) vh = _viewport.rect.height;
                }
                rt.sizeDelta = new Vector2(w, h);
                rt.anchorMin = rt.anchorMax = new Vector2(0f, 0f);
                rt.pivot = new Vector2(0f, 0f);
                rt.localScale = Vector3.one;
                rt.anchoredPosition = new Vector2(vw * 0.5f - px0 * scale, vh * 0.5f - py0 * scale);
            }
            if (_minimap.layoutElement != null)
            {
                _minimap.layoutElement.preferredWidth = w;
                _minimap.layoutElement.preferredHeight = h;
            }
            if (_scroll != null) _scroll.enabled = false;
            if (_playerIcon != null)
            {
                _playerIcon.gameObject.SetActive(true);
                _playerIcon.anchorMin = _playerIcon.anchorMax = new Vector2(0f, 0f);
                _playerIcon.anchoredPosition = new Vector2(px0 * scale, py0 * scale);
            }
            if (_stageName != null)
            {
                string locName = "RAID";
                try
                {
                    var meta = ctx.Get<RaidMetadata>();
                    if (meta != null && !string.IsNullOrEmpty(meta.StationId))
                    {
                        string k = "station." + meta.StationId + ".name";
                        string s = MGSC.Localization.Get(k, false);
                        locName = !string.IsNullOrEmpty(s) && s != k ? s : meta.StationId;
                    }
                }
                catch { }
                _stageName.text = locName;
            }
        }

        void SetSignalLost(bool lost)
        {
            if (_signalLost != null && _signalLost.activeSelf != lost) _signalLost.SetActive(lost);
            if (_workspace != null && _workspace.gameObject.activeSelf != !lost) _workspace.gameObject.SetActive(!lost);
        }

        public void Deactivate() { }

        public void Dispose()
        {
            if (_content != null) UnityEngine.Object.Destroy(_content.gameObject);
            if (_source != null) UnityEngine.Object.Destroy(_source);
            _content = null; _source = null;
        }
    }

    // ------------------------------------------------------------------ objective.text

    public sealed class ObjectiveTextElement : ICompanionElement
    {
        GameObject _source;
        ManageRaidScreen _raidScreen;
        RectTransform _win;
        TextBlob _blob;
        TextMeshProUGUI _body;
        TextMeshProUGUI _caption;
        LocalizableLabel _captionLabel;
        MethodInfo _refresh;
        bool _injected;
        MGSC.State _injectedState;

        public RectTransform Build(Transform parent, Vector2 size)
        {
            _source = CompanionUi.ClonePrefab("UI/Dungeon/ManageRaidScreen");
            if (_source == null) throw new Exception("Prefab resource 'UI/Dungeon/ManageRaidScreen' was not found.");
            _raidScreen = _source.GetComponent<ManageRaidScreen>();
            if (_raidScreen == null) throw new Exception("ManageRaidScreen component missing on prefab clone.");
            _raidScreen.enabled = false;
            var win = CompanionUi.FindDeep(_source.transform, "Window");
            if (win == null) throw new Exception("ManageRaidScreen Window child missing.");
            _win = (RectTransform)win;
            _win.SetParent(parent, false);
            CompanionUi.Stretch(_win);
            CompanionUi.HideDeep(_win, "CrossButton");
            CompanionUi.HideDeep(_win, "AnimatedPortraitView");
            CompanionUi.HideDeep(_win, "PortraitBorder");
            CompanionUi.HideDeep(_win, "EvacuationButton");
            CompanionUi.HideDeep(_win, "CallCapsuleButton");
            CompanionUi.HideDeep(_win, "LeaveStationButton");
            var bg = CompanionUi.FindDeep(_win, "Background") as RectTransform;
            if (bg != null) CompanionUi.Stretch(bg);
            var sv = CompanionUi.FindDeep(_win, "Scroll View") as RectTransform;
            if (sv != null)
            {
                sv.anchorMin = Vector2.zero;
                sv.anchorMax = Vector2.one;
                sv.pivot = new Vector2(0.5f, 0.5f);
                sv.offsetMin = new Vector2(10f, 8f);
                sv.offsetMax = new Vector2(-12f, -24f);
            }
            _blob = CompanionUi.Field<TextBlob>(_raidScreen, "_text");
            if (_blob == null) _blob = _win.GetComponentInChildren<TextBlob>(true);
            if (_blob != null)
            {
                var f = typeof(TextBlob).GetField("_messageBody", BindingFlags.Instance | BindingFlags.NonPublic);
                _body = f == null ? null : f.GetValue(_blob) as TextMeshProUGUI;
            }
            _refresh = typeof(ManageRaidScreen).GetMethod("RefreshText", BindingFlags.Instance | BindingFlags.NonPublic);
            var cb = CompanionUi.FindDeep(_win, "CaptionBlock");
            var cap = cb != null ? CompanionUi.FindDeep(cb, "Caption") : null;
            if (cap != null)
            {
                _caption = cap.GetComponent<TextMeshProUGUI>();
                _captionLabel = cap.GetComponent<LocalizableLabel>();
                if (_captionLabel != null)
                {
                    _captionLabel.enabled = false;
                    CompanionUi.SetField(_captionLabel, "_label", "OBJECTIVE");
                }
                if (_caption != null) _caption.text = "OBJECTIVE";
            }
            if (_body == null && _blob == null) throw new Exception("Objective TextBlob/Text component missing in ManageRaidScreen prefab.");
            return _win;
        }

        public void Activate(CompanionContext ctx) { _injected = false; _injectedState = null; }

        public void Update(CompanionContext ctx)
        {
            if (_body == null && _blob == null) throw new Exception("Objective text components missing.");
            if (!ctx.IsRaid)
            {
                ShowFallback("NO ACTIVE RAID\n\nBODY HEALTH, LIMB INJURIES AND THE MAP APPEAR DURING A RAID.");
                return;
            }
            if ((!_injected || _injectedState != ctx.State) && ctx.State != null)
            {
                _injectedState = ctx.State;
                ctx.State.Resolve(_raidScreen);
                _injected = true;
            }
            if (_refresh != null && _injected)
            {
                _refresh.Invoke(_raidScreen, null);
                if (_blob != null)
                {
                    _blob.ForceShow();
                    var f = typeof(TextBlob).GetField("_messageBody", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (f != null) _body = f.GetValue(_blob) as TextMeshProUGUI;
                }
                return;
            }
            var meta = ctx.Get<RaidMetadata>();
            string text = "OBJECTIVE";
            if (meta != null) text += "\n\n" + meta.WinCondition.WinCondition;
            ShowFallback(text);
        }

        void ShowFallback(string text)
        {
            if (_body != null)
            {
                _body.text = text;
                _body.maxVisibleCharacters = 999999;
            }
            else if (_blob != null)
            {
                try { _blob.Show(text, false); _blob.ForceShow(); } catch { }
            }
        }

        public void Deactivate() { _injected = false; _injectedState = null; }

        public void Dispose()
        {
            if (_win != null) UnityEngine.Object.Destroy(_win.gameObject);
            if (_source != null) UnityEngine.Object.Destroy(_source);
            _win = null; _source = null;
        }
    }

    // ------------------------------------------------------------------ combatlog.text

    public sealed class CombatLogTextElement : ICompanionElement
    {
        GameObject _root;
        CombatLogView _view;
        TextMeshProUGUI _text;
        bool _injected;
        MGSC.State _injectedState;

        public RectTransform Build(Transform parent, Vector2 size)
        {
            _root = CompanionUi.ClonePrefab("UI/Dungeon/CombatLogView");
            if (_root == null) throw new Exception("Prefab resource 'UI/Dungeon/CombatLogView' was not found.");
            _view = _root.GetComponent<CombatLogView>();
            if (_view == null) throw new Exception("CombatLogView component missing on prefab clone.");
            _view.enabled = false;
            var rootRt = _root.transform as RectTransform;
            if (rootRt == null) throw new Exception("CombatLogView root has no RectTransform.");
            rootRt.SetParent(parent, false);
            CompanionUi.Stretch(rootRt);
            var bg = CompanionUi.FindDeep(_root.transform, "Bg") as RectTransform;
            if (bg != null) CompanionUi.Stretch(bg);
            CompanionUi.HideDeep(_root.transform, "SelectionBorder");
            CompanionUi.HideDeep(_root.transform, "CommonScrollBar");
            var sv = CompanionUi.FindDeep(_root.transform, "Scroll View") as RectTransform;
            if (sv != null)
            {
                sv.anchorMin = Vector2.zero;
                sv.anchorMax = Vector2.one;
                sv.pivot = new Vector2(0.5f, 0.5f);
                sv.offsetMin = new Vector2(8f, 8f);
                sv.offsetMax = new Vector2(-8f, -26f);
            }
            CompanionUi.SetField(_view, "_isCompactedMode", false);
            _text = CompanionUi.Field<TextMeshProUGUI>(_view, "_text");
            if (_text == null)
            {
                var tx = CompanionUi.FindDeep(_root.transform, "Text");
                if (tx != null) _text = tx.GetComponent<TextMeshProUGUI>();
            }
            CompanionUi.CreateCaption(_root.transform, "COMBAT LOG");
            if (_text == null) throw new Exception("CombatLogView Text component missing in prefab.");
            _root.SetActive(false);
            return rootRt;
        }

        void TryInject(CompanionContext ctx)
        {
            if (_view == null || ctx == null || ctx.State == null) return;
            if (_injected && _injectedState == ctx.State) return;
            if (_injectedState != ctx.State)
            {
                _injected = false;
                _injectedState = ctx.State;
            }
            ctx.State.Resolve(_view);
            var f = typeof(CombatLogView).GetField("_combatLog", BindingFlags.Instance | BindingFlags.NonPublic);
            var log = f == null ? null : f.GetValue(_view) as CombatLog;
            if (log != null) _injected = true;
        }

        public void Activate(CompanionContext ctx)
        {
            _root.SetActive(false);
            TryInject(ctx);
            if (_injected)
            {
                _view.enabled = true;
                _root.SetActive(true);
            }
            else
            {
                _view.enabled = false;
                _root.SetActive(true);
                if (_text != null && string.IsNullOrEmpty(_text.text)) _text.text = "NO COMBAT LOG ENTRIES YET.";
            }
        }

        public void Update(CompanionContext ctx)
        {
            if (!_injected)
            {
                TryInject(ctx);
                if (_injected)
                {
                    _root.SetActive(false);
                    _view.enabled = true;
                    _root.SetActive(true);
                    return;
                }
                if (!string.IsNullOrEmpty(_text.text)) return;
                _text.text = "NO COMBAT LOG ENTRIES YET.";
                return;
            }
            var log = ctx.Get<CombatLog>();
            if ((log == null || log.Values == null || log.Values.Count == 0) &&
                string.IsNullOrEmpty(_text.text))
            {
                _text.text = "NO COMBAT LOG ENTRIES YET.";
            }
        }

        public void Deactivate()
        {
            _injected = false;
            _injectedState = null;
            if (_root != null) _root.SetActive(false);
            if (_view != null) _view.enabled = false;
        }

        public void Dispose()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
        }
    }
}
