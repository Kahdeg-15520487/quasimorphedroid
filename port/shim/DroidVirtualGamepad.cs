using MGSC;
using Rewired.Platforms.Custom;

namespace QuasimorphDroid
{
    /// <summary>
    /// The on-screen gamepad: one Rewired joystick inside the port's custom platform input source.
    ///
    /// The game reads its controller through <c>MGSC.InputController</c>, which polls
    /// <c>player.GetButton((int)ControllerAction)</c> / <c>GetAxis(...)</c> on player 0. Those action
    /// ids are Rewired action ids, so the only thing this pad has to provide is a joystick whose
    /// element identifiers are mapped onto the 27 actions by <see cref="DroidGamepadMap"/>.
    ///
    /// Layout: 4 stick axes (left/right stick X and Y) and 19 buttons - 6 face (BottomRow1-3,
    /// TopRow1-3), 4 shoulders, 3 center, 2 stick clicks and the 4-way d-pad. The touch overlay
    /// (<see cref="DroidOverlay"/>) pushes the finger state in through <see cref="SetAxis"/> and
    /// <see cref="SetButton"/>; Rewired samples it in the same frame because the overlay runs first.
    /// </summary>
    public sealed class DroidVirtualGamepad : CustomPlatformInputSource.Joystick
    {
        public const string DeviceName = "Quasimorph Touch Gamepad";

        public const int AxisCount = 4;
        public const int ButtonCount = 19;

        // source element indices; the hardware map's sourceAxis / sourceButton point at these
        public const int StickLeftX = 0;
        public const int StickLeftY = 1;
        public const int StickRightX = 2;
        public const int StickRightY = 3;

        /// <summary>
        /// Element identifier ids of the pad's elements. They live in the pad's own id space: the
        /// hardware map (<see cref="DroidJoystickMapProvider"/>) declares them and
        /// <see cref="DroidGamepadMap"/> maps the game's actions onto them.
        /// </summary>
        public static readonly int[] AxisElementIds = { 0, 1, 2, 3 };

        public static readonly int[] ButtonElementIds =
        {
            10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28
        };

        /// <summary>Button source index -> the game action it drives.</summary>
        public static readonly ControllerAction[] ButtonActions =
        {
            ControllerAction.ActionBottomRow1,
            ControllerAction.ActionBottomRow2,
            ControllerAction.ActionBottomRow3,
            ControllerAction.ActionTopRow1,
            ControllerAction.ActionTopRow2,
            ControllerAction.ActionTopRow3,
            ControllerAction.LeftShoulder1,
            ControllerAction.LeftShoulder2,
            ControllerAction.RightShoulder1,
            ControllerAction.RightShoulder2,
            ControllerAction.Center1,
            ControllerAction.Center2,
            ControllerAction.Center3,
            ControllerAction.LeftStickButton,
            ControllerAction.RightStickButton,
            ControllerAction.DPadUp,
            ControllerAction.DPadRight,
            ControllerAction.DPadDown,
            ControllerAction.DPadLeft
        };

        /// <summary>Stick axis index -> the pair of actions the game reads for it.</summary>
        public static readonly ControllerAction[] StickPositiveActions =
        {
            ControllerAction.LeftStickXPos,
            ControllerAction.LeftStickYPos,
            ControllerAction.RightStickXPos,
            ControllerAction.RightStickYPos
        };

        public static readonly ControllerAction[] StickNegativeActions =
        {
            ControllerAction.LeftStickXNeg,
            ControllerAction.LeftStickYNeg,
            ControllerAction.RightStickXNeg,
            ControllerAction.RightStickYNeg
        };

        /// <summary>The pad this input source owns; null until it is added.</summary>
        public static DroidVirtualGamepad Current;

        public DroidVirtualGamepad() : base(DeviceName, 0, AxisCount, ButtonCount)
        {
        }

        /// <summary>
        /// Rewired polls the source here. The overlay has already written the finger state with
        /// <see cref="SetAxis"/> / <see cref="SetButton"/>, so there is nothing to pull.
        /// </summary>
        public override void Update()
        {
        }

        public static void SetAxis(int axisIndex, float value)
        {
#if STEAM_LOGIN
            if (LaunchFlow.GameBlocked) value = 0f;   // frozen behind the launch screens / conflict dialog
#endif
            var pad = Current;
            if (pad != null) pad.SetAxisValue(axisIndex, value);
        }

        public static void SetButton(int buttonIndex, bool down)
        {
#if STEAM_LOGIN
            if (LaunchFlow.GameBlocked) down = false;
#endif
            var pad = Current;
            if (pad != null) pad.SetButtonValue(buttonIndex, down);
        }

        /// <summary>Drop every axis and button (used when the overlay loses all touches).</summary>
        public static void Release()
        {
            for (int i = 0; i < AxisCount; i++) SetAxis(i, 0f);
            for (int i = 0; i < ButtonCount; i++) SetButton(i, false);
        }
    }
}