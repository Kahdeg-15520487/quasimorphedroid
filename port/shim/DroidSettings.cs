using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MGSC;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace QuasimorphDroid
{
    /// <summary>
    /// Player-facing screen scaling and input settings. Simple mode picks one of the five screen
    /// presets (auto-detected at each launch, or a manual preset saved in MCM). Advanced mode
    /// exposes Custom preset 6 with UI, text, gamepad and item-tooltip percentages. The keyboard
    /// and mouse auto-detect switch is off by default so physical controllers keep Controller
    /// input mode. MCM gets the page "Quasimorph Android"; without MCM a small Options-screen
    /// fallback changes the tooltip sizes.
    /// </summary>
    public static class DroidSettings
    {
        public const int TooltipMin = 100, TooltipMax = 150, TooltipDefault = 125;
        public const int ScaleMin = 50, ScaleMax = 200, ScaleDefault = 100;
        public const int CustomPreset = 6;

        const string ModeKey = "ScaleMode", PresetKey = "ScalePreset";
        const string KeyboardMouseKey = "KeyboardMouseEnabled";
        const string UiKey = "UiScalePercent", TextKey = "TextScalePercent", GamepadKey = "GamepadScalePercent";
        const string ArsenalKey = "ArsenalTooltipPercent", RaidKey = "RaidTooltipPercent";
        const string ModeSimple = "Simple", ModeAdvanced = "Advanced";

        static readonly string[] PresetLabels =
        {
            "Auto (detect)",
            "1 - Small (Moto G34 1600x720)",
            "2 - Medium (Poco X3 Pro 2400x1080)",
            "3 - Big (Galaxy S24 Ultra 3120x1440)",
            "4 - AYN Thor (1920x1080 + 1240x1080)",
            "5 - Retroid Pocket Duo (1920x1080 + 1280x960)",
            "6 - Custom (Advanced)"
        };

        static bool _mcmTried;
        static int _savedPreset = 0; // 0 = auto-detect, 1..5 = manual profile, 6 = custom
        static float _nextDetect;
        static float _warnAt;

        static int _customUi = ScaleDefault, _customText = ScaleDefault, _customGamepad = ScaleDefault;
        static int _customArsenal = TooltipDefault, _customRaid = TooltipDefault;
        static bool _keyboardMouse; // opt-in: allows keyboard/mouse auto-detect, off by default

        public static bool InMcm { get; private set; }
        public static string Mode { get; private set; } = ModeSimple;
        public static int DetectedPreset { get; private set; } = 1;
        public static int CurrentPreset { get; private set; } = 1;

        // Effective values for the current preset/mode. Used by the overlay partials.
        public static int UiPercent { get; private set; } = ScaleDefault;
        public static int TextPercent { get; private set; } = ScaleDefault;
        public static int GamepadPercent { get; private set; } = ScaleDefault;
        public static int ArsenalPercent { get; private set; } = TooltipDefault;
        public static int RaidPercent { get; private set; } = TooltipDefault;
        public static bool KeyboardMouseEnabled { get; private set; } = false;

        public static float UiScale => UiPercent / 100f;
        public static float TextScale => TextPercent / 100f;
        public static float GamepadScale => GamepadPercent / 100f;

        // Compatibility for the old fallback buttons and any other callers.
        public static int Arsenal => _customArsenal;
        public static int Raid => _customRaid;

        static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        static int ReadScale(string key) => Clamp(PlayerPrefs.GetInt(key, ScaleDefault), ScaleMin, ScaleMax);
        static int ReadTooltip(string key) => Clamp(PlayerPrefs.GetInt(key, TooltipDefault), TooltipMin, TooltipMax);

        /// <summary>The five screen profiles plus the manual Custom preset 6.</summary>
        public static int DetectPreset()
        {
            try
            {
                string model = (SystemInfo.deviceModel ?? "").ToLowerInvariant();
                if (model.Contains("thor")) return 4;
                if (model.Contains("retroid") || model.Contains("pocket duo") || model.Contains("duo")) return 5;
                int w = Screen.width, h = Screen.height;
                if (w >= 2800 || h >= 1400) return 3;
                if (w >= 2000) return 2;
                if (w <= 1700) return 1;
                if (w >= 1800)
                    return 4;
            }
            catch { }
            return 1;
        }

        public static void Load()
        {
            Mode = PlayerPrefs.GetString(ModeKey, ModeSimple);
            if (Mode != ModeAdvanced) Mode = ModeSimple;
            _customUi = ReadScale(UiKey);
            _customText = ReadScale(TextKey);
            _customGamepad = ReadScale(GamepadKey);
            _customArsenal = ReadTooltip(ArsenalKey);
            _customRaid = ReadTooltip(RaidKey);
            _keyboardMouse = PlayerPrefs.GetInt(KeyboardMouseKey, 0) != 0;
            DetectedPreset = DetectPreset();
            _savedPreset = Clamp(PlayerPrefs.GetInt(PresetKey, 0), 0, CustomPreset);
            if (Mode == ModeAdvanced) { _savedPreset = CustomPreset; CurrentPreset = CustomPreset; }
            else CurrentPreset = _savedPreset == 0 ? DetectedPreset : _savedPreset;
            Apply();
        }

        static void Apply()
        {
            if (Mode == ModeAdvanced || CurrentPreset == CustomPreset)
            {
                UiPercent = _customUi;
                TextPercent = _customText;
                GamepadPercent = _customGamepad;
                ArsenalPercent = _customArsenal;
                RaidPercent = _customRaid;
            }
            else
            {
                // The five display profiles use the port's baseline scaling. Their difference is
                // the auto-detected screen profile/layout they identify.
                UiPercent = ScaleDefault;
                TextPercent = ScaleDefault;
                GamepadPercent = ScaleDefault;
                ArsenalPercent = TooltipDefault;
                RaidPercent = TooltipDefault;
            }
            KeyboardMouseEnabled = _keyboardMouse;
            DroidOverlay.ArsenalTooltipScale = ArsenalPercent / 100f;
            DroidOverlay.RaidTooltipScale = RaidPercent / 100f;
        }

        static void SavePrefs()
        {
            if (Mode == ModeAdvanced) PlayerPrefs.SetString(ModeKey, ModeAdvanced);
            else PlayerPrefs.DeleteKey(ModeKey);
            if (_savedPreset == 0) PlayerPrefs.DeleteKey(PresetKey);
            else PlayerPrefs.SetInt(PresetKey, _savedPreset);
            WriteInt(UiKey, _customUi, ScaleDefault);
            WriteInt(TextKey, _customText, ScaleDefault);
            WriteInt(GamepadKey, _customGamepad, ScaleDefault);
            WriteInt(ArsenalKey, _customArsenal, TooltipDefault);
            WriteInt(RaidKey, _customRaid, TooltipDefault);
            if (_keyboardMouse) PlayerPrefs.SetInt(KeyboardMouseKey, 1);
            else PlayerPrefs.DeleteKey(KeyboardMouseKey);
            PlayerPrefs.Save();
        }

        static void WriteInt(string key, int value, int def)
        {
            if (value == def) PlayerPrefs.DeleteKey(key);
            else PlayerPrefs.SetInt(key, value);
        }

        /// <summary>Fallback buttons when MCM is not installed.</summary>
        public static void Set(int arsenal, int raid)
        {
            _customArsenal = Clamp(arsenal, TooltipMin, TooltipMax);
            _customRaid = Clamp(raid, TooltipMin, TooltipMax);
            ArsenalPercent = _customArsenal;
            RaidPercent = _customRaid;
            DroidOverlay.ArsenalTooltipScale = ArsenalPercent / 100f;
            DroidOverlay.RaidTooltipScale = RaidPercent / 100f;
            WriteInt(ArsenalKey, _customArsenal, TooltipDefault);
            WriteInt(RaidKey, _customRaid, TooltipDefault);
            PlayerPrefs.Save();
        }

        /// <summary>Applied by MCM's Save callback. Simple mode uses the chosen preset for this session;
        /// Advanced mode uses Custom preset 6 with the saved custom values.</summary>
        static void SaveFromMcm(string mode, int preset, int ui, int text, int gamepad, int arsenal, int raid, bool keyboardMouse)
        {
            Mode = mode == ModeAdvanced ? ModeAdvanced : ModeSimple;
            _keyboardMouse = keyboardMouse;
            _customUi = Clamp(ui, ScaleMin, ScaleMax);
            _customText = Clamp(text, ScaleMin, ScaleMax);
            _customGamepad = Clamp(gamepad, ScaleMin, ScaleMax);
            _customArsenal = Clamp(arsenal, TooltipMin, TooltipMax);
            _customRaid = Clamp(raid, TooltipMin, TooltipMax);
            if (Mode == ModeAdvanced)
            {
                _savedPreset = CustomPreset;
                CurrentPreset = CustomPreset;
            }
            else
            {
                _savedPreset = Clamp(preset, 0, CustomPreset);
                CurrentPreset = _savedPreset == 0 ? DetectedPreset : _savedPreset;
            }
            SavePrefs();
            Apply();
        }

        /// <summary>
        /// Adds the MCM page once MCM's assembly is available. MCM is optional, so all its types are
        /// reached through reflection (the same approach as the original page).
        /// </summary>
        public static void Tick()
        {
            if (!_mcmTried && SingletonMonoBehaviour<UI>.Instance != null)
            {
                _mcmTried = true;
                try
                {
                    InMcm = AddMcmPage();
                    DroidLog.Write("settings: page Quasimorph Android registered in MCM: " + InMcm
                                   + "; mode=" + Mode + ", preset=" + CurrentPreset
                                   + (Mode == ModeAdvanced
                                       ? (", custom ui=" + _customUi + "/text=" + _customText + "/pad=" + _customGamepad)
                                       : "")
                                   + ", arsenal=" + _customArsenal + "%, raid=" + _customRaid + "%"
                                   + ", keyboardMouse=" + KeyboardMouseEnabled);
                }
                catch (Exception e)
                {
                    DroidLog.Write("settings: MCM page failed: " + (e.InnerException ?? e));
                }
            }

            if (Time.unscaledTime >= _nextDetect)
            {
                _nextDetect = Time.unscaledTime + 1f;
                if (Mode == ModeSimple && _savedPreset == 0)
                {
                    int d = DetectPreset();
                    if (d != DetectedPreset)
                    {
                        DetectedPreset = d;
                        CurrentPreset = d;
                        Apply();
                    }
                }
            }
        }

        static bool AddMcmPage()
        {
            Assembly mcm = null;
            foreach (Type view in TypeCache.UiViews.Keys)
                if (view.FullName == "ModConfigMenu.ModConfigMenu") mcm = view.Assembly;
            if (mcm == null) return false;

            Type api = mcm.GetType("ModConfigMenu.ModConfigMenuAPI", true);
            Type row = mcm.GetType("ModConfigMenu.Objects.ConfigValue", true);
            Type drop = mcm.GetType("ModConfigMenu.Implementations.DropdownConfig", true);
            Type rowBase = mcm.GetType("ModConfigMenu.Contracts.IConfigValue", true);
            Type saved = api.GetNestedType("ConfigStoredDelegate");

            var rows = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowBase));

            object AddRange(string key, int value, string header, int def, string help, string label, int min, int max)
            {
                object o = Activator.CreateInstance(row, key, value, header, def, help, label, (float)min, (float)max);
                rows.Add(o);
                return o;
            }
            object AddDropdown(string key, string value, string header, string def, string help, string label, List<object> options)
            {
                object o = Activator.CreateInstance(drop, key, value, header, def, help, label, options);
                rows.Add(o);
                return o;
            }
            object AddToggle(string key, bool value, string header, bool def, string help, string label)
            {
                object o = Activator.CreateInstance(row, key, value, header, def, help, label);
                rows.Add(o);
                return o;
            }

            var modes = new List<object> { ModeSimple, ModeAdvanced };
            var presets = new List<object>();
            foreach (string s in PresetLabels) presets.Add(s);

            string presetValue = PresetLabels[Mode == ModeAdvanced || CurrentPreset == CustomPreset
                ? CustomPreset : Mathf.Clamp(_savedPreset, 0, CustomPreset)];
            string presetDefault = PresetLabels[0];

            AddDropdown(ModeKey, Mode, "SCREEN PROFILE", ModeSimple,
                "Simple selects one of the five screen presets; the matching screen is auto-detected at every launch. Advanced enables Custom preset 6 below.",
                "Scaling mode", modes);
            AddDropdown(PresetKey, presetValue, "SCREEN PROFILE", presetDefault,
                "Five screen presets. Auto (detect) follows the connected screen on each launch; a manual preset is saved in MCM and restored on the next launch. Custom 6 is used in Advanced mode.",
                "Screen preset", presets);

            AddToggle(KeyboardMouseKey, _keyboardMouse, "INPUT", false,
                "Allow a physical keyboard or mouse to switch the game to Keyboard and Mouse mode. Off by default so a controller (including its trigger buttons) always stays in Controller mode; turn on if you want keyboard/mouse controls alongside a controller.",
                "Enable keyboard and mouse");

            AddRange(UiKey, _customUi, "CUSTOM PRESET 6", ScaleDefault,
                "Scales game menus and HUD. Used by Custom preset 6 in Advanced mode.", "UI scale, %", ScaleMin, ScaleMax);
            AddRange(TextKey, _customText, "CUSTOM PRESET 6", ScaleDefault,
                "Scales fixed-size game text. Used by Custom preset 6 in Advanced mode.", "Text scale, %", ScaleMin, ScaleMax);
            AddRange(GamepadKey, _customGamepad, "CUSTOM PRESET 6", ScaleDefault,
                "Scales the on-screen gamepad buttons and sticks. Used by Custom preset 6 in Advanced mode.", "Gamepad scale, %", ScaleMin, ScaleMax);

            const string tooltipHelp = "The largest size of the item tooltip. It is drawn smaller when it would not fit.";
            AddRange(ArsenalKey, _customArsenal, "ITEM TOOLTIP", TooltipDefault, tooltipHelp,
                "Arsenal tooltip size, %", TooltipMin, TooltipMax);
            AddRange(RaidKey, _customRaid, "ITEM TOOLTIP", TooltipDefault, tooltipHelp,
                "Raid tooltip size, %", TooltipMin, TooltipMax);

            api.GetMethod("RegisterModConfig", new[] { typeof(string), rows.GetType(), saved })
                .Invoke(null, new object[] { "Quasimorph Android", rows,
                    Delegate.CreateDelegate(saved, typeof(DroidSettings), nameof(OnMcmSaved)) });
            return true;
        }

        static string GetString(Dictionary<string, object> values, string key, string fallback)
        {
            object v;
            return values != null && values.TryGetValue(key, out v) && v != null ? v.ToString() : fallback;
        }

        static int GetInt(Dictionary<string, object> values, string key, int fallback)
        {
            object v;
            if (values == null || !values.TryGetValue(key, out v) || v == null) return fallback;
            try { return Convert.ToInt32(v); } catch { return fallback; }
        }

        static bool GetBool(Dictionary<string, object> values, string key, bool fallback)
        {
            object v;
            if (values == null || !values.TryGetValue(key, out v) || v == null) return fallback;
            if (v is bool) return (bool)v;
            string s = v.ToString();
            if (bool.TryParse(s, out bool b)) return b;
            int n;
            if (int.TryParse(s, out n)) return n != 0;
            return fallback;
        }

        static int GetPresetIndex(string value, int fallback)
        {
            if (!string.IsNullOrEmpty(value))
            {
                for (int i = 0; i < PresetLabels.Length; i++)
                    if (string.Equals(value, PresetLabels[i], StringComparison.Ordinal)) return i;
                int n;
                if (int.TryParse(value, out n) && n >= 0 && n <= CustomPreset) return n;
            }
            return fallback;
        }

        static bool OnMcmSaved(Dictionary<string, object> values, out string message)
        {
            message = string.Empty;
            try
            {
                string mode = GetString(values, ModeKey, Mode);
                int preset = GetPresetIndex(GetString(values, PresetKey, PresetLabels[Mathf.Clamp(_savedPreset, 0, CustomPreset)]), _savedPreset);
                SaveFromMcm(mode,
                    preset,
                    GetInt(values, UiKey, _customUi),
                    GetInt(values, TextKey, _customText),
                    GetInt(values, GamepadKey, _customGamepad),
                    GetInt(values, ArsenalKey, _customArsenal),
                    GetInt(values, RaidKey, _customRaid),
                    GetBool(values, KeyboardMouseKey, KeyboardMouseEnabled));
                return true;
            }
            catch (Exception e)
            {
                message = "Could not save Quasimorph Android settings: " + e.Message;
                return false;
            }
        }
    }

    public sealed partial class DroidOverlay
    {
        GUIStyle _tooltipRowStyle;
        float _dsNextPoll;
        float _dsPadApplied = -1f;
        float _dsWarnAt;
        class DsFontSize { public float Baseline, Written; }
        readonly Dictionary<TMP_Text, DsFontSize> _dsFontSizes = new Dictionary<TMP_Text, DsFontSize>();
        readonly List<TMP_Text> _dsExpired = new List<TMP_Text>();

        /// <summary>UI scale is applied as a multiplier on the existing automatic canvas multiplier.</summary>
        partial void AdjustCanvasTarget(ref float target)
        {
            target *= DroidSettings.UiScale;
        }

        /// <summary>
        /// Applies the player UI/text/gamepad scaling. Text is kept at Text% relative to the
        /// baseline while the canvas carries UI%, so text% / ui% is applied to fixed TMP sizes
        /// (the same relationship the Scale Lab used). Runs from DroidOverlay.Update.
        /// </summary>
        partial void PollScaleLab()
        {
            if (Time.unscaledTime < _dsNextPoll) return;
            _dsNextPoll = Time.unscaledTime + .25f;
            try
            {
                float pad = DroidSettings.GamepadScale;
                if (!Mathf.Approximately(pad, _dsPadApplied))
                {
                    _dsPadApplied = pad;
                    BuildLayout();
                }

                Canvas c;
                try { c = UI.Canvas; } catch (NullReferenceException) { return; }
                if (c == null) return;

                float ui = DroidSettings.UiScale, text = DroidSettings.TextScale;
                float ratio = ui > 0f ? text / ui : 1f;

                _dsExpired.Clear();
                foreach (var key in _dsFontSizes.Keys) if (!key) _dsExpired.Add(key);
                foreach (var key in _dsExpired) _dsFontSizes.Remove(key);

                if (Mathf.Approximately(ratio, 1f))
                {
                    foreach (var entry in _dsFontSizes)
                    {
                        var label = entry.Key;
                        if (label == null) continue;
                        if (Mathf.Approximately(label.fontSize, entry.Value.Written))
                            label.fontSize = entry.Value.Baseline;
                    }
                    _dsFontSizes.Clear();
                    return;
                }

                foreach (var label in c.GetComponentsInChildren<TMP_Text>())
                {
                    if (!label.isActiveAndEnabled || label.enableAutoSizing) continue;
                    DsFontSize size;
                    if (!_dsFontSizes.TryGetValue(label, out size))
                        _dsFontSizes[label] = size = new DsFontSize { Baseline = label.fontSize, Written = label.fontSize };
                    else if (!Mathf.Approximately(label.fontSize, size.Written))
                        size.Baseline = label.fontSize;
                    size.Written = size.Baseline * ratio;
                    if (!Mathf.Approximately(label.fontSize, size.Written))
                        label.fontSize = size.Written;
                }
            }
            catch (Exception e)
            {
                if (Time.unscaledTime > _dsWarnAt)
                {
                    _dsWarnAt = Time.unscaledTime + 10f;
                    DroidLog.Write("settings: scaling failed: " + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        static int NextSize(int percent) =>
            percent >= DroidSettings.TooltipMax ? DroidSettings.TooltipMin : (percent / 5 + 1) * 5;

        /// <summary>The settings without MCM: one row in the free strip above the Options screen.</summary>
        void DrawTooltipSizeRow()
        {
            if (DroidSettings.InMcm || SingletonMonoBehaviour<UI>.Instance == null
                || !UI.IsShowing<GameSettingsScreen>()) return;
            if (_tooltipRowStyle == null)
                _tooltipRowStyle = new GUIStyle(GUI.skin.button) { fontSize = Mathf.RoundToInt(13f * _scale) };
            float w = 140f * _scale, step = 150f * _scale;
            var r = new Rect(_safe.center.x - w * .5f - step, Screen.height - _safe.yMax + 54f * _scale,
                w, 46f * _scale);
            int arsenal = DroidSettings.Arsenal, raid = DroidSettings.Raid;
            if (GUI.Button(r, "ARSENAL TOOLTIP\n" + arsenal + "%", _tooltipRowStyle))
                DroidSettings.Set(NextSize(arsenal), raid);
            r.x += step;
            if (GUI.Button(r, "RAID TOOLTIP\n" + raid + "%", _tooltipRowStyle))
                DroidSettings.Set(arsenal, NextSize(raid));
            r.x += step;
            if (GUI.Button(r, "RESET\nTOOLTIPS", _tooltipRowStyle))
                DroidSettings.Set(DroidSettings.TooltipDefault, DroidSettings.TooltipDefault);
        }
    }
}
