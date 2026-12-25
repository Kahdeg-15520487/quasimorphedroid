using System;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Pre-game launch sequence of the steam build (drawn by DroidOverlay):
    ///
    ///   Splash -> Login (if not signed in) -> Steam Cloud save reconciliation -> subscribed
    ///   mods download progress -> game starts.
    ///
    /// The game is frozen and its clock is held at Time.timeScale = 0 for the whole sequence: the
    /// game's Bootstrap.InitMods waits for SteamWrapper.IsWorkshopItemsReceived while a Timer based
    /// on Time.time runs out after 10 s; with the clock stopped it waits indefinitely, and
    /// PortMods.Tick (which hands the PortMods folders to the loader) is only called once the mods
    /// have been synced. So the mods downloaded here are loaded in this same launch - no restart.
    /// </summary>
    public static class LaunchFlow
    {
        public enum Stage { Splash, Login, Cloud, Mods, Ready }

        public static volatile Stage Current = Stage.Splash;
        public static bool Active => Current != Stage.Ready || !RuntimeProfile.Ok;

        /// <summary>True while the game must stay frozen / take no input (pre-game screens, launch profile or conflict dialog).</summary>
        public static bool GameBlocked => Active || SteamCloud.HasConflict || !SteamAuth.ReadyForGame;

        const float SplashSeconds = 2.2f;
        const float CloudDonePause = 0.6f;
        const float CloudFailPause = 1.8f;
        const float ModsDonePause = 0.7f;

        static float _splashAt = -1f;
        static float _enterAt = -1f;
        static float _doneAt = -1f;
        static float _lastProbeAt = -1f;
        static bool _cloudStarted;
        static bool _modsStarted;

        /// <summary>True once the cloud sync of the launch sequence was started (for the overlay screen).</summary>
        public static bool CloudStarted => _cloudStarted;

        public static float EnteredAt => _enterAt;

        /// <summary>Called from Boot.Init before anything else: start at the splash screen, freeze the game clock.</summary>
        public static void Begin()
        {
            Current = Stage.Splash;
            _splashAt = -1f;
            _cloudStarted = false;
            _modsStarted = false;
            _doneAt = -1f;
            Time.timeScale = 0f;
            DroidLog.Write("launch: splash");
        }

        static void Enter(Stage st)
        {
            Current = st;
            _enterAt = Time.realtimeSinceStartup;
            _doneAt = -1f;
            if (st == Stage.Cloud) _cloudStarted = false;
            if (st == Stage.Mods) _modsStarted = false;
            DroidLog.Write("launch: " + st.ToString().ToLowerInvariant());
        }

        /// <summary>Main thread (DroidOverlay.Update): advance the launch sequence.</summary>
        public static void Tick()
        {
            float now = Time.realtimeSinceStartup;

            if (!RuntimeProfile.Ok)
            {
                if (Current != Stage.Login) Enter(Stage.Login);
                if (Time.timeScale != 0f) Time.timeScale = 0f;
                return;
            }

            if (Current == Stage.Ready)
            {
                // signed out / session revoked while the game was running -> back to the sign-in screen
                if (!SteamAuth.ReadyForGame)
                {
                    if (Time.timeScale != 0f) Time.timeScale = 0f;
                    Enter(Stage.Login);
                    return;
                }
                if (_lastProbeAt < 0f || now - _lastProbeAt >= 1.5f)
                {
                    _lastProbeAt = now;
                    if (!SteamAuth.ConfirmNativeReady())
                    {
                        if (Time.timeScale != 0f) Time.timeScale = 0f;
                        Enter(Stage.Login);
                    }
                }
                return;
            }

            // keep the game clock stopped while the pre-game screens are up (Bootstrap's 10 s
            // Workshop timer must not run out before the mods are in place)
            if (Time.timeScale != 0f) Time.timeScale = 0f;

            switch (Current)
            {
                case Stage.Splash:
                    if (_splashAt < 0f) _splashAt = now;
                    // A restored login is still being checked with Steam: stay on the splash
                    // instead of flashing the sign-in form (the game remains blocked).
                    if (SteamAuth.Verifying) break;
                    if (now - _splashAt >= SplashSeconds)
                        Enter(SteamAuth.ConfirmNativeReady() ? Stage.Cloud : Stage.Login);
                    break;

                case Stage.Login:
                    if (SteamAuth.ConfirmNativeReady()) Enter(Stage.Cloud);
                    break;

                case Stage.Cloud:
                    if (!SteamAuth.ReadyForGame) { if (!SteamAuth.LoggedIn) Enter(Stage.Login); break; }
                    if (!_cloudStarted)
                    {
                        _cloudStarted = true;
                        _doneAt = -1f;
                        _enterAt = now;
                        if (!SteamCloud.StartSync("launch") && !SteamCloud.Busy) _doneAt = now;
                    }
                    if (!SteamCloud.Busy)
                    {
                        if (_doneAt < 0f) _doneAt = now;
                        float pause = SteamCloud.LastOk ? CloudDonePause : CloudFailPause;
                        if (now - _doneAt >= pause) Enter(Stage.Mods);
                    }
                    break;

                case Stage.Mods:
                    if (!SteamAuth.ReadyForGame) { if (!SteamAuth.LoggedIn) Enter(Stage.Login); break; }
                    if (!_modsStarted)
                    {
                        _modsStarted = true;
                        _doneAt = -1f;
                        _enterAt = now;
                        SteamWorkshop.StartSubscriptionSync();
                    }
                    if (!SteamWorkshop.SyncBusy && SteamWorkshop.SyncResult != null)
                    {
                        if (!SteamWorkshop.SyncResultOk) break;   // wait for Retry / Continue anyway
                        if (_doneAt < 0f) _doneAt = now;
                        if (now - _doneAt >= ModsDonePause) EnterReady();
                    }
                    break;
            }
        }

        /// <summary>Mods screen: retry the subscription sync after a failure.</summary>
        public static void RetryMods()
        {
            if (Current != Stage.Mods || SteamWorkshop.SyncBusy) return;
            _doneAt = -1f;
            _modsStarted = true;
            SteamWorkshop.StartSubscriptionSync();
        }

        /// <summary>Mods screen: go on to the game even though the sync failed (offline play etc.).</summary>
        public static void ContinueMods()
        {
            if (Current != Stage.Mods || SteamWorkshop.SyncBusy || SteamWorkshop.SyncResult == null) return;
            EnterReady();
        }

        static void EnterReady()
        {
            if (!RuntimeProfile.Ok || !SteamAuth.ConfirmNativeReady())
            {
                Enter(Stage.Login);
                return;
            }
            _lastProbeAt = Time.realtimeSinceStartup;
            Current = Stage.Ready;
            Time.timeScale = 1f;       // let the game's Bootstrap continue and load the synced mods
            DroidLog.Write("launch: ready - releasing the game");
        }
    }
}
