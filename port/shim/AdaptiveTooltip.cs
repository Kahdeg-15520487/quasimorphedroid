using System.Reflection;
using MGSC;
using UnityEngine;
using UnityEngine.UI;

namespace QuasimorphDroid
{
    public sealed partial class DroidOverlay
    {
        // Absolute multiplier relative to the 480-high canvas, not the inventory scale.
        public static float ArsenalTooltipScale { get; set; } = 1.25f;

        public static float RaidTooltipScale { get; set; } = 1.25f;
        bool _raidPanel, _raidHealth;

        // BaseTooltip has no public accessor for the movable panel or compare column.
        static readonly FieldInfo TipPanel = TooltipField(typeof(BaseTooltip), "_dragTarget");
        static readonly FieldInfo TipCompare = TooltipField(typeof(BaseTooltip), "_additionalWidth");
        static readonly FieldInfo TipHint = TooltipField(typeof(BaseTooltip), "_additionalHeight");
        static readonly FieldInfo TipHeader = TooltipField(typeof(PropertiesTooltip), "_headerBg");
        static FieldInfo TooltipField(System.Type type, string name) => type.GetField(name,
            BindingFlags.Instance | BindingFlags.NonPublic);

        PropertiesTooltip _trackedTip;
        RectTransform _tipRect;
        Vector3 _tipScale;
        bool _tipFailed;

        // The game reuses one tooltip and hides it on empty slots. Stay subscribed while it is
        // hidden, or the next item would first appear beside its slot and then jump.
        void TrackTooltip(bool enabled)
        {
            if (_tipFailed) return;
            if (TipPanel == null || TipCompare == null || TipHint == null)
            {
                _tipFailed = true;
                DroidLog.Write("adaptive tooltip: off, the game has renamed its tooltip fields");
                return;
            }
            if (enabled && _trackedTip != null) return;
            ReleaseTooltip();
            var factory = enabled ? SingletonMonoBehaviour<TooltipFactory>.Instance : null;
            if (factory == null) return;
            var tip = factory.GetComponentInChildren<PropertiesTooltip>(true);
            _tipRect = tip == null ? null : TipPanel.GetValue(tip) as RectTransform;
            if (_tipRect == null) return;
            _trackedTip = tip;
            _tipScale = _tipRect.localScale;
            Canvas.preWillRenderCanvases += PlaceTooltip;
        }

        void ReleaseTooltip()
        {
            if (ReferenceEquals(_trackedTip, null)) return;
            Canvas.preWillRenderCanvases -= PlaceTooltip;
            if (_tipRect != null) _tipRect.localScale = _tipScale;
            _tipRect = null;
            _trackedTip = null;
        }

        /// <summary>How far the title bar reaches above the movable panel, in tooltip units.</summary>
        float HeaderHeight()
        {
            var header = TipHeader == null ? null : TipHeader.GetValue(_trackedTip) as Image;
            if (header == null) return 0f;
            var bar = header.rectTransform;
            float top = _tipRect.InverseTransformPoint(bar.TransformPoint(0f, bar.rect.yMax, 0f)).y;
            return Mathf.Max(0f, top - _tipRect.rect.yMax);
        }

        // The game rebuilds rows and positions the tooltip in LateUpdate. Place the finished panel
        // before Unity computes the clipping of the compare column, clear of the selected cell and
        // of the on-screen controls.
        void PlaceTooltip()
        {
            try
            {
                if (_tipRect == null || _trackedTip == null)
                {
                    ReleaseTooltip();
                    return;
                }
                if (!_trackedTip.isActiveAndEnabled)
                {
                    _tipRect.localScale = _tipScale;
                    return;
                }
                float width = _tipRect.rect.width + (float)TipCompare.GetValue(_trackedTip);
                float header = HeaderHeight();
                float height = _tipRect.rect.height + (float)TipHint.GetValue(_trackedTip);
                float parentScale = _tipRect.parent.lossyScale.x;
                if (width <= 0f || height <= 0f || parentScale <= 0f) return;

                // Dock opposite the focused cell, not the mouse, so that the cell stays visible.
                RectTransform cell = _trackedTip.Anchor;
                var nav = UI.Navigation;
                if (cell == null && nav != null && nav.Selected != null)
                    cell = nav.Selected.transform as RectTransform;
                bool pad = DroidPlatform.OnScreenGamepad;

                if (!_arsenalOpen && !_raidPanel)
                {
                    // Stations, missions, ship upgrades and all other screens: the game's own size and
                    // place, but the on-screen buttons count as the edge of the display.
                    _tipRect.localScale = _tipScale;
                    if (!pad) return;
                    Vector3 place = _tipRect.position;
                    float shown = width * parentScale * _tipScale.x, limit = _safe.xMax - 340f * _scale;
                    if (UI.IsShowing<SpaceObjectDescriptionWindow>())
                        // The game can leave a station's card open above the planet's description, and
                        // from here it would cover the text. Keep it off the display meanwhile.
                        place.x = Screen.width;
                    else if (cell != null && place.x + shown > limit)
                    {
                        // Left of the cell. If the left stick is there, only slide the card to the
                        // limit: it hangs below its cell. If the lower edge pushed it up, it stands
                        // level with the cell and must stay beside it, where the pad hides less of it.
                        float title = header * parentScale * _tipScale.y;
                        float beside = Mathf.Min(limit, cell.TransformPoint(cell.rect.min).x) - shown;
                        float slid = limit - shown;
                        if (place.y + title >= cell.TransformPoint(cell.rect.center).y)
                            slid = Mathf.Max(slid, cell.TransformPoint(cell.rect.max).x);
                        bool toLeft = beside >= _safe.x
                            && slid + shown - limit >= _safe.x + SpaceInset + 250f * _scale - beside;
                        place.x = toLeft ? beside : slid;
                        // Beside the cell a tall card would reach under L3 of the usual pad.
                        if (toLeft && !_spaceControls && beside < _safe.x + 340f * _scale)
                            place.y = Mathf.Max(place.y, Mathf.Min(_safe.yMax - title,
                                _safe.y + 130f * _scale + height * parentScale * _tipScale.y));
                    }
                    _tipRect.position = place;
                    return;
                }

                float unit = Mathf.Min(Screen.width / 640f, Screen.height / 480f);
                float scale = Mathf.Clamp(_raidPanel ? RaidTooltipScale : ArsenalTooltipScale, 1f, 1.5f) * unit;
                float need = width * scale;

                // The space between the controls; nearly the whole screen with a physical gamepad.
                float start = _safe.x + (!pad ? 8f : _raidPanel ? 24f : 265f) * _scale;
                float edge = _safe.xMax - (pad ? 295f : 8f) * _scale;
                float top = _safe.yMax - (pad ? 68f : 8f) * _scale;           // below the shoulder row
                float bottom = _safe.y + (_raidPanel ? 94f : 76f) * _scale;    // above the d-pad row
                float gap = 25f * _scale;
                float middle = (top + bottom) * .5f;
                float half = Mathf.Min((header + height) * scale, top - bottom) * .5f;

                float leftEnd = edge, rightStart = start;
                if (cell != null)
                {
                    Vector3 min = cell.TransformPoint(cell.rect.min), max = cell.TransformPoint(cell.rect.max);
                    // Clear the whole grid of an item cell, or the panel would hide its neighbours and
                    // change sides while the player browses the grid. Not where a plain card has no room
                    // on either side of it, on 3:2 and 4:3 displays.
                    var grid = cell.GetComponentInParent<ItemGrid>();
                    if (grid != null)
                    {
                        var area = (RectTransform)grid.transform;
                        Vector3 first = area.TransformPoint(area.rect.min);
                        Vector3 last = area.TransformPoint(area.rect.max);
                        if (Mathf.Max(first.x - start, edge - last.x) - gap >= 225f * unit)
                        {
                            min = Vector3.Min(min, first);
                            max = Vector3.Max(max, last);
                        }
                    }
                    // Only when the panel would reach that far: status icons are far above it.
                    if (max.y > middle - half && min.y < middle + half)
                    {
                        leftEnd = Mathf.Min(edge, min.x - gap);
                        rightStart = Mathf.Max(start, max.x + gap);
                    }
                }

                float left, right;
                bool high = false;
                if (_arsenalOpen)
                {
                    // Beside the cargo grid, unless that hides the mercenary's own selected slot.
                    left = start;
                    right = Mathf.Min(leftEnd, _safe.center.x + _safe.width * .025f);
                    if (right - left < need && edge - rightStart > right - left)
                    {
                        left = rightStart;
                        right = edge;
                    }
                }
                else if (edge - rightStart >= (_raidHealth ? 225f : 260f) * unit
                         || edge - rightStart >= leftEnd - start)
                {
                    // Room for a plain card, or for a comparison at nearly full size. A fixed width
                    // keeps both on one side, also while LT hides the comparison.
                    left = rightStart;
                    right = edge;
                }
                else
                {
                    // Over the equipment window, as high as possible to stay clear of the left stick.
                    left = start;
                    right = Mathf.Min(leftEnd, start + need);
                    high = true;
                }

                scale = Mathf.Min(scale, (right - left) / width, (top - bottom) / (header + height));
                if (scale <= 0f)
                {
                    _tipRect.localScale = _tipScale;
                    return;
                }
                _tipRect.localScale = new Vector3(scale / parentScale, scale / parentScale, _tipScale.z);
                // The same top-left pivot and overlay canvas as BaseTooltip.RecalculatePosition.
                _tipRect.position = new Vector3(right - width * scale,
                    high ? top - header * scale : middle + (height - header) * scale * .5f, _tipRect.position.z);
            }
            catch (System.Exception ex)
            {
                _tipFailed = true;
                ReleaseTooltip();
                DroidLog.Write("adaptive tooltip: " + ex);
            }
        }
    }
}
