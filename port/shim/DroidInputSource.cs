using System.Collections.Generic;
using Rewired;
using Rewired.Platforms.Custom;
using UnityEngine;

namespace QuasimorphDroid
{
    /// <summary>
    /// Rewired custom platform input source. Rewired's Core accepts a CustomInputSource via
    /// CustomPlatformInitOptions; everything else (action mapping, UI navigation, calibration)
    /// stays inside Rewired.
    ///
    /// It contributes exactly one controller: the on-screen gamepad. There is no unified
    /// keyboard/mouse source - the game reads those through UnityEngine.Input, and on a phone the
    /// only pointer that matters is uGUI's own touch handling.
    /// </summary>
    public sealed class DroidInputSource : CustomPlatformInputSource
    {
        bool _initialized;
        bool _mapAdded;
        float _nextRetryLog;

        public override bool isReady { get { return _initialized; } }

        public DroidInputSource(CustomPlatformConfigVars configVars)
            : base(configVars, new InitOptions())
        {
        }

        protected override void OnInitialize()
        {
            base.OnInitialize();
            _initialized = true;

            var gamepad = new DroidVirtualGamepad();
            AddJoystick(gamepad);
            DroidVirtualGamepad.Current = gamepad;
            DroidLog.Write("controller: joystick added, axes " + gamepad.axisCount + " buttons "
                           + gamepad.buttonCount + " connected " + gamepad.isConnected);
        }

        public override void Update()
        {
            EnsureMapOnPlayer();
        }

        /// <summary>
        /// The game polls player 0, so the pad's actions only exist once a controller map is enabled
        /// for a joystick assigned to that player. Rewired auto-assigns the joystick on connect; this
        /// adds the map as soon as both are true, and forces the assignment if it has not happened.
        /// </summary>
        void EnsureMapOnPlayer()
        {
            if (_mapAdded || !ReInput.isReady) return;

            var player = ReInput.players.GetPlayer(0);
            if (player == null)
            {
                LogRetry("player 0 does not exist yet");
                return;
            }

            var joystick = FindPad(player.controllers.Joysticks);
            if (joystick == null)
            {
                // auto-assign has not run (or refused): put the pad on player 0 ourselves
                var all = FindPad(ReInput.controllers.Joysticks);
                if (all == null)
                {
                    LogRetry("joysticks " + ReInput.controllers.joystickCount + ", player 0 has "
                               + player.controllers.joystickCount);
                    return;
                }
                player.controllers.AddController(all, true);
                DroidLog.Write("controller: assigned '" + all.name + "' to player 0 (auto-assign had not run)");
                joystick = FindPad(player.controllers.Joysticks);
                if (joystick == null) return;
            }

            var map = DroidGamepadMap.Create(joystick);
            player.controllers.maps.AddMap(joystick, map, true);
            DroidGamepadMap.ResolveAxisMaps(map);
            _mapAdded = true;
            DroidLog.Write("controller: map added - player 0 joysticks " + player.controllers.joystickCount
                           + ", anyButton " + player.GetAnyButton() + ", anyNegativeButton "
                           + player.GetAnyNegativeButton() + ", autoDetect " + SafeAutoDetect());
        }

        /// <summary>The virtual pad among the connected joysticks; a lone joystick counts as it.</summary>
        static Rewired.Joystick FindPad(IList<Rewired.Joystick> joysticks)
        {
            for (int i = 0; i < joysticks.Count; i++)
            {
                if (joysticks[i].hardwareName == DroidVirtualGamepad.DeviceName) return joysticks[i];
            }
            return joysticks.Count == 1 ? joysticks[0] : null;
        }

        void LogRetry(string why)
        {
            float now = Time.unscaledTime;
            if (now < _nextRetryLog) return;
            _nextRetryLog = now + 5f;
            DroidLog.Write("controller: waiting - " + why);
        }

        static string SafeAutoDetect()
        {
            try { return MGSC.SingletonMonoBehaviour<MGSC.GameSettings>.Instance.AutoDetectControlsMode.ToString(); }
            catch { return "?"; }
        }

        protected override void Dispose(bool disposing)
        {
            _initialized = false;
            _mapAdded = false;
            if (DroidVirtualGamepad.Current != null) DroidVirtualGamepad.Current = null;
            base.Dispose(disposing);
        }
    }
}
