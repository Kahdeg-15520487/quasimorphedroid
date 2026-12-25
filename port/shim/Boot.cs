using System;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Very early entry point: sets up logging and screen behaviour. The Rewired custom
    /// platform itself is registered from DroidPlatform.GetCustomPlatformInitOptions().
    /// </summary>
    public static class Boot
    {
        public const string Version = "0.1.0";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Init()
        {
            // Freeze and gate before touching any packaged files. If later setup throws, the launch
            // sequence must still remain in front of the game and must not fall through.
            try { LaunchFlow.Begin(); } catch (Exception e) { DroidLog.Write(e); }
            try
            {
                DroidLog.Write("boot v" + Version + " | " + SystemInfo.deviceModel + " | " +
                               Screen.width + "x" + Screen.height + " | Unity " + Application.unityVersion);
                Screen.sleepTimeout = SleepTimeout.NeverSleep;
                Application.targetFrameRate = 60;
                DroidPlatform.SetupHarmonyEnvironment();
                // the game reads GameData/** as plain files relative to the working directory
                WorldData.EnsureExtracted();
                PortMods.EnsureExtracted();
            }
            catch (Exception e)
            {
                DroidLog.Write(e);
            }
            RuntimeProfile.Check();
            try { SteamAuth.Init(); }
            catch (Exception e)
            {
                DroidLog.Write(e);
                try { SteamAuth.Error = "Steam login failed to start: " + e.Message; } catch { }
            }
            if (!RuntimeProfile.Ok)
            {
                DroidLog.Write("profile: " + RuntimeProfile.Message);
                try { SteamAuth.Error = RuntimeProfile.Message; } catch { }
            }
        }
    }
}
