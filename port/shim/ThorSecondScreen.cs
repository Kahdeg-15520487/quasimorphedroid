#if THOR_DUAL
using System;
using MGSC;
using Quasimorph.Companion;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// AYN Thor second-screen host. All companion layout/element/rendering code lives in
    /// port/companion (namespace Quasimorph.Companion); this class only owns the Android
    /// Presentation bridge, the secondary-display/preference lifecycle and the Options toggle.
    /// </summary>
    public static class ThorSecondScreen
    {
        public const string PrefKey = "ThorSecondScreen";
        const string JavaClass = "com.quasimorph.droid.ThorSecondScreen";

        static AndroidJavaClass _bridge;
        static bool _bridgeTried, _bridgeOk;
        static int _applied = -1;
        static bool _hasDisplay, _displayLogged;
        static float _nextTick, _nextDisplayCheck;
        static bool _optionsOpen;
        static float _optionsCheckAt;

        sealed class AndroidTransport : ICompanionTransport
        {
            public void Log(string message)
            {
                try { DroidLog.Write("companion: " + message); } catch { }
            }

            public bool SendFrame(byte[] rgba, int width, int height)
            {
                try
                {
                    if (_bridge == null) return false;
                    _bridge.CallStatic("update", rgba, width, height);
                    return true;
                }
                catch (Exception e)
                {
                    try { DroidLog.Write("companion: frame send failed: " + e.GetType().Name + ": " + e.Message); } catch { }
                    return false;
                }
            }
        }

        public static bool Enabled { get { return PlayerPrefs.GetInt(PrefKey, 1) == 1; } }
        public static bool HasDisplay { get { return _hasDisplay; } }
        public static int ErrorCount { get { try { return CompanionRuntime.ErrorCount; } catch { return 0; } } }
        public static string DiagnosticsSummary { get { try { return Quasimorph.Companion.CompanionDiagnostics.LastSummary(); } catch { return ""; } } }

        public static bool OptionsOpen
        {
            get
            {
                if (Time.unscaledTime < _optionsCheckAt) return _optionsOpen;
                _optionsCheckAt = Time.unscaledTime + 0.25f;
                try
                {
                    var s = Resources.FindObjectsOfTypeAll<MGSC.GameSettingsScreen>();
                    _optionsOpen = false;
                    for (int i = 0; i < s.Length; i++)
                        if (s[i] != null && s[i].gameObject.activeInHierarchy) { _optionsOpen = true; break; }
                }
                catch { _optionsOpen = false; }
                return _optionsOpen;
            }
        }

        public static void Toggle()
        {
            bool next = !Enabled;
            PlayerPrefs.SetInt(PrefKey, next ? 1 : 0);
            PlayerPrefs.Save();
            _nextTick = 0f;
            try { CompanionRuntime.ResetTransport(); } catch { }
            DroidLog.Write("thor: second screen " + (next ? "enabled" : "disabled"));
        }

        public static Rect OptionsToggleRect(float scale)
        {
            float w = 372f * scale, h = 38f * scale;
            return new Rect((Screen.width - w) * 0.5f, 8f * scale, w, h);
        }

        static bool EnsureBridge()
        {
            if (_bridgeTried) return _bridgeOk;
            _bridgeTried = true;
            try
            {
                _bridge = new AndroidJavaClass(JavaClass);
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                {
                    var act = player.GetStatic<AndroidJavaObject>("currentActivity");
                    if (act == null) throw new Exception("currentActivity is null");
                    _bridge.CallStatic("init", act);
                }
                CompanionRuntime.Install(new AndroidTransport());
                _bridgeOk = true;
                DroidLog.Write("thor: java companion bridge ready");
            }
            catch (Exception e)
            {
                _bridgeOk = false;
                DroidLog.Write("thor: java bridge unavailable: " + e.GetType().Name + ": " + e.Message);
            }
            return _bridgeOk;
        }

        static bool GameReady()
        {
#if STEAM_LOGIN
            try { if (LaunchFlow.Current != LaunchFlow.Stage.Ready) return false; } catch { }
#endif
            try { return MGSC.SingletonMonoBehaviour<MGSC.UI>.Instance != null; }
            catch { return false; }
        }

        public static void Tick()
        {
            if (Time.unscaledTime < _nextTick) return;
            _nextTick = Time.unscaledTime + 0.5f;
            try
            {
                if (!EnsureBridge()) return;
                if (Time.unscaledTime >= _nextDisplayCheck)
                {
                    _nextDisplayCheck = Time.unscaledTime + 1.25f;
                    int n = _bridge.CallStatic<int>("getSecondaryDisplayCount");
                    _hasDisplay = n > 0;
                    if (!_displayLogged)
                    {
                        _displayLogged = true;
                        DroidLog.Write("thor: secondary displays = " + n);
                    }
                }
                bool want = Enabled && _hasDisplay;
                if (_applied != (want ? 1 : 0))
                {
                    _applied = want ? 1 : 0;
                    _bridge.CallStatic("setEnabled", want);
                    try { CompanionRuntime.ResetTransport(); } catch { }
                    DroidLog.Write("thor: companion " + (want ? "on" : "off"));
                }
                if (!want) return;
                if (!GameReady()) return;
                try
                {
                    for (int guard = 0; guard < 8; guard++)
                    {
                        if (!_bridge.CallStatic<bool>("consumeTap")) break;
                        CompanionRuntime.HandleTap();
                    }
                }
                catch (Exception te)
                {
                    DroidLog.Write("thor: tap poll failed: " + te.GetType().Name + ": " + te.Message);
                }
                CompanionRuntime.Tick();
            }
            catch (Exception e)
            {
                DroidLog.Write("thor: host tick failed: " + e.GetType().Name + ": " + e.Message);
            }
        }
    }
}
#endif
