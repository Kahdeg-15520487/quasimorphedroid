using System;
using Rewired.Platforms;
using Rewired.Platforms.Custom;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Called by the patched Rewired.InputManager component (Assembly-CSharp).
    ///
    /// <c>DetectPlatform</c> picks the Rewired platform at startup: a connected physical controller
    /// (AYN Thor, Odin, Bluetooth pad ...) means Android, and Rewired's own Android / Unity-Input
    /// source reads it with the game's normal controller support; the on-screen gamepad is off.
    /// With no controller the port registers its own on-screen gamepad through the custom platform.
    ///
    /// <c>GetCustomPlatformInitOptions</c> is only consulted on the custom-platform path.
    /// </summary>
    public static class DroidPlatform
    {
        static bool _overlayCreated;
        static bool _worldReady;
        static string _controllerSnapshot;
        static bool _controllerSnapshotSet;
        static float _nextControllerCheck;

        /// <summary>Non-empty when the physical controller set changes after startup; shown once
        /// until the player restarts, because Rewired chooses its platform only at launch.</summary>
        public static string ControllerNotice { get; private set; } = "";

        public static void TickControllerChange()
        {
            if (!_controllerSnapshotSet || !string.IsNullOrEmpty(ControllerNotice)) return;
            if (Time.unscaledTime < _nextControllerCheck) return;
            _nextControllerCheck = Time.unscaledTime + 1f;
            string names = PhysicalControllerNames();
            if (string.Equals(names, _controllerSnapshot, StringComparison.Ordinal)) return;
            ControllerNotice = names.Length > 0
                ? "Controller connected - restart the game to use it."
                : "Controller disconnected - restart the game to restore controls.";
            DroidLog.Write("platform: controller set changed; restart required: " + names);
        }

        /// <summary>True when the touch overlay's on-screen gamepad is the active controller.</summary>
        public static bool OnScreenGamepad { get; private set; } = true;

        /// <summary>The physical controllers UnityEngine sees, comma separated; empty when there are none.</summary>
        public static string PhysicalControllerNames()
        {
            try
            {
                var names = Input.GetJoystickNames();
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < names.Length; i++)
                {
                    var n = names[i];
                    if (string.IsNullOrEmpty(n)) continue;
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(n);
                }
                return sb.ToString();
            }
            catch (Exception e)
            {
                DroidLog.Write("platform: joystick probe failed: " + e.GetType().Name + ": " + e.Message);
                return string.Empty;
            }
        }

        /// <summary>
        /// Raw scan of InputHelper._allKeyCodes (Mouse0..Mouse6 included) with Input.GetKey.
        /// Kept separate from the auto-detect answer because physical controllers can inject
        /// keyboard-looking keys: Android/Unity reports some triggers (LT / LeftShoulder2) as a
        /// keyboard KeyCode too. If that reaches InputController.Update while Mode is Controller,
        /// its else-if branch flips the game to KeyboardAndMouse, so the trigger never reaches
        /// "Aim" and the game stops acting like a controller game.
        ///
        /// Touch is also mirrored as mouse button 0, so "mouse down" was true for any finger on the
        /// screen and holding an on-screen gamepad button flipped the input mode every frame.
        /// Only real keyboard keys are returned here; mouse reading itself stays on UnityEngine.Input.
        /// </summary>
        static bool RawKeyboardKeyPressed(bool skipMouse)
        {
            try
            {
                var codes = MGSC.InputHelper._allKeyCodes;
                for (int i = 0; i < codes.Length; i++)
                {
                    var k = codes[i];
                    if (skipMouse && k >= KeyCode.Mouse0 && k <= KeyCode.Mouse6) continue;
                    if (Input.GetKey(k)) return true;
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("keyboard probe failed: " + e.GetType().Name + ": " + e.Message);
            }
            return false;
        }

        /// <summary>
        /// Replacement for MGSC.InputController.AnyKeyboardOrMouseKeyPressed. On the physical
        /// controller path (Rewired's Android source), ignore keyboard auto-detection entirely:
        /// Android can report gamepad triggers as keyboard keys, which would flip the mode to
        /// KeyboardAndMouse mid-raid and break LT / target-mode (and other controller actions).
        /// The on-screen gamepad path still lets a real keyboard switch the mode; a keyboard or
        /// touch outside the pad also switches while no physical controller was detected.
        /// </summary>
        public static bool AnyKeyboardKeyPressed()
        {
#if STEAM_LOGIN
            if (LaunchFlow.GameBlocked) return false;      // launch screens / conflict dialog own the input
#endif
            if (!OnScreenGamepad) return false;             // physical controller owns auto-detect
            return RawKeyboardKeyPressed(true);
        }

        /// <summary>PressAnyKeyScreen.Update replacement: a real key or any touch dismisses the title.</summary>
        public static bool TitleInputPressed()
        {
#if STEAM_LOGIN
            if (LaunchFlow.GameBlocked) return false;          // not until the launch sequence is done / dialog closed
#endif
            return RawKeyboardKeyPressed(false) || Input.touchCount > 0;
        }

        /// <summary>Rewired.InputManager.DetectPlatform replacement.</summary>
        public static Platform DetectPlatform()
        {
            DoInit();
            string names = PhysicalControllerNames();
            bool physical = names.Length > 0;
            _controllerSnapshot = names;
            _controllerSnapshotSet = true;
            OnScreenGamepad = !physical;
            DroidLog.Write("platform: " + (physical
                ? "Android (physical controller: " + names + ") - on-screen gamepad off"
                : "Custom (no physical controller) - on-screen gamepad on"));
            return physical ? Platform.Android : Platform.Custom;
        }

        public static CustomPlatformInitOptions GetCustomPlatformInitOptions()
        {
            DroidLog.Write("GetCustomPlatformInitOptions called");
            DoInit();

            // Rewired scans the InputManager's components for ICustomPlatformInitializer and forces
            // Platform.Custom whenever this returns non-null - even if DetectPlatform picked Android.
            // With a physical controller we must step aside and let Rewired's own Android source run.
            if (!OnScreenGamepad)
            {
                DroidLog.Write("GetCustomPlatformInitOptions: physical controller, returning null (Rewired Android input source)");
                return null;
            }

            // No unified keyboard/mouse source: the game reads the keyboard and the pointer through
            // UnityEngine.Input (uGUI takes real touches), so Rewired only needs the gamepad. The
            // platform turns useNativeKeyboard/useNativeMouse off itself when no source is given.
            var configVars = new CustomPlatformConfigVars
            {
                ignoreInputWhenAppNotInFocus = false,
                useNativeKeyboard = false,
                useNativeMouse = false
            };

            var options = new CustomPlatformInitOptions
            {
                platformId = 0,
                platformIdentifierString = "Android",
                configVars = configVars,
                inputSource = new DroidInputSource(configVars),
                hardwareJoystickMapCustomPlatformMapProvider = new DroidJoystickMapProvider()
            };

            EnsureOverlay();
            return options;
        }

        /// <summary>
        /// Point MonoMod / Harmony at locations usable on Android. MonoMod asks
        /// Environment.GetFolderPath(LocalApplicationData) for its scratch directory (that is
        /// XDG_DATA_HOME on Unix; without it mono returns an empty / read-only path and the
        /// Harmony patcher fails with "Read-only file system"). And apps may only dlopen
        /// libraries from the APK's native library dir, so the native exception helper is
        /// shipped in lib/&lt;abi&gt;/libmm_exhelper.so and its path is handed over through
        /// MONOMOD_ANDROID_NEH_PATH (the MonoMod.Core AndroidSystem patch reads it).
        /// The same lib/&lt;abi&gt;/ tells MonoMod which architecture the managed code runs as:
        /// MONOMOD_FORCE_ARCH overrides uname(), which under a binary translator (the x86_64
        /// emulator's ndk_translation) reports the host x86_64 instead of the arm64 code.
        /// </summary>
        public static void SetupHarmonyEnvironment()
        {
            try
            {
                string dataDir = Application.persistentDataPath;
                if (!string.IsNullOrEmpty(dataDir))
                    Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataDir);
                string apk = Application.dataPath;
                if (!string.IsNullOrEmpty(apk))
                {
                    string baseDir = System.IO.Path.GetDirectoryName(apk) ?? string.Empty;
                    foreach (var abi in new[] { "arm64", "arm" })
                    {
                        string neh = System.IO.Path.Combine(baseDir, "lib", abi, "libmm_exhelper.so");
                        if (System.IO.File.Exists(neh))
                        {
                            Environment.SetEnvironmentVariable("MONOMOD_ANDROID_NEH_PATH", neh);
                            Environment.SetEnvironmentVariable("MONOMOD_FORCE_ARCH", abi == "arm64" ? "Arm64" : "Arm");
                            DroidLog.Write("harmony: NEH lib " + neh + " (" + abi + ")");
                            break;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                DroidLog.Write("harmony env: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// One-time port setup, whichever Rewired platform was picked: the first-run GameData
        /// unpack (Boot.Init is a RuntimeInitializeOnLoadMethod and UnityLinker strips it from
        /// the IL2CPP build, so the startup hook lives here), the bundled mods and the overlay.
        /// </summary>
        static void DoInit()
        {
            if (_worldReady) return;
            _worldReady = true;
            try
            {
                DroidLog.Write("port " + PortVersion.Text);
                WorldData.EnsureExtracted();
                PortMods.EnsureExtracted();
                AddressableBundles.Install();
                ApplyCompatDefaults();
                DroidSettings.Load();
            }
            catch (Exception e) { DroidLog.Write(e); }
            EnsureOverlay();
        }

        /// <summary>
        /// Defaults for mobile GLES: the game enables HDR rendering and chromatic aberration. HDR
        /// asks for half-float render targets, which is where "washed out / tinted" output usually
        /// comes from on GLES drivers; the aberration is tuned for a desktop-sized display and reads
        /// as colour fringing on a phone. Both stay switchable in Options -> Graphics: these are only
        /// written when the player has never set them.
        /// </summary>
        static void ApplyCompatDefaults()
        {
            try
            {
                bool changed = false;
                if (!PlayerPrefs.HasKey("SettingsManager.HDR")) { PlayerPrefs.SetInt("SettingsManager.HDR", 0); changed = true; }
                if (!PlayerPrefs.HasKey("SettingsManager.ChromaticAberration")) { PlayerPrefs.SetInt("SettingsManager.ChromaticAberration", 0); changed = true; }
                // High-density small phone displays make the desktop-sized UI text tiny; default to the
                // game's own expanded (Large Text) font preset. Once the player changes it in the game's
                // settings the key exists and this default no longer applies.
                if (!PlayerPrefs.HasKey("SettingsManager.LargeText")) { PlayerPrefs.SetInt("SettingsManager.LargeText", 1); changed = true; }
                if (changed) PlayerPrefs.Save();

                DroidLog.Write("graphics: " + SystemInfo.graphicsDeviceType + " | " + SystemInfo.graphicsDeviceName
                               + " | " + SystemInfo.graphicsDeviceVersion + " | shaderLevel " + SystemInfo.graphicsShaderLevel
                               + " | maxTex " + SystemInfo.maxTextureSize + " | quality " + QualitySettings.GetQualityLevel()
                               + " | dpi " + Screen.dpi + " | HDR pref " + PlayerPrefs.GetInt("SettingsManager.HDR", -1)
                               + " | largeText pref " + PlayerPrefs.GetInt("SettingsManager.LargeText", -1));
            }
            catch (Exception e) { DroidLog.Write(e); }
        }

        static void EnsureOverlay()
        {
            if (_overlayCreated) return;
            _overlayCreated = true;
            try
            {
                var go = new GameObject("QuasimorphDroid");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<DroidOverlay>();
                DroidLog.Write("overlay created");
            }
            catch (Exception e)
            {
                DroidLog.Write(e);
            }
        }
    }
}
