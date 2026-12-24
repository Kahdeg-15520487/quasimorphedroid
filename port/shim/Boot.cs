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
#if STEAM_LOGIN
                LaunchFlow.Begin();
                SteamAuth.Init();
#else
                SteamWorkshop.CheckAutoFile();
#endif
            }
            catch (Exception e)
            {
                DroidLog.Write(e);
            }
        }
    }
}
