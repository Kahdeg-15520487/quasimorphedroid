using MGSC;
using Rewired;

namespace QuasimorphDroid
{
    /// <summary>
    /// Builds the controller map that makes the virtual pad's elements reachable as the game's
    /// controller actions.
    ///
    /// Rewired only reports an action when a controller map assigned to one of the player's
    /// controllers maps that action id onto a controller element, and the game's own data has no
    /// map for a joystick it has never seen. So the map is created here at runtime and added to
    /// player 0 by <see cref="DroidInputSource"/>: every <see cref="ControllerAction"/> id the game
    /// polls gets one element map.
    ///
    /// The sticks are split: <c>...XPos</c> takes AxisRange.Positive and <c>...XNeg</c>
    /// AxisRange.Negative, so <c>GetAxis(pos) + GetAxis(neg)</c> - exactly what
    /// <c>InputController.Keymap.ReadKeys</c> does - reconstructs the signed axis value.
    /// </summary>
    public static class DroidGamepadMap
    {
        public static JoystickMap Create(Joystick joystick)
        {
            var map = new JoystickMap();
            int buttons = 0, axes = 0;

            for (int i = 0; i < DroidVirtualGamepad.ButtonActions.Length; i++)
            {
                if (map.CreateElementMap((int)DroidVirtualGamepad.ButtonActions[i], Pole.Positive,
                                         DroidVirtualGamepad.ButtonElementIds[i],
                                         ControllerElementType.Button, AxisRange.Full, false))
                {
                    buttons++;
                }
                else
                {
                    DroidLog.Write("controller: button map failed for " + DroidVirtualGamepad.ButtonActions[i]);
                }
            }

            for (int i = 0; i < DroidVirtualGamepad.AxisCount; i++)
            {
                int elementId = DroidVirtualGamepad.AxisElementIds[i];
                if (map.CreateElementMap((int)DroidVirtualGamepad.StickPositiveActions[i], Pole.Positive,
                                         elementId, ControllerElementType.Axis, AxisRange.Positive, false))
                {
                    axes++;
                }
                else
                {
                    DroidLog.Write("controller: axis map failed for " + DroidVirtualGamepad.StickPositiveActions[i]);
                }
                if (map.CreateElementMap((int)DroidVirtualGamepad.StickNegativeActions[i], Pole.Negative,
                                         elementId, ControllerElementType.Axis, AxisRange.Negative, false))
                {
                    axes++;
                }
                else
                {
                    DroidLog.Write("controller: axis map failed for " + DroidVirtualGamepad.StickNegativeActions[i]);
                }
            }

            DroidLog.Write("controller: map built - " + buttons + " button actions, " + axes
                           + " axis actions on joystick '" + joystick.name + "' (guid "
                           + joystick.hardwareTypeGuid + ")");
            return map;
        }

        /// <summary>
        /// Call after the map is added to the player. Adding a map resolves the controller element
        /// index of its button element maps only; an axis map keeps index -1 - and a -1 index makes
        /// <c>player.GetAxis(actionId)</c> return 0 - until one of its mapped properties is written.
        /// Re-setting the axis range re-resolves it against the joystick.
        /// </summary>
        public static void ResolveAxisMaps(JoystickMap map)
        {
            foreach (var elementMap in map.AllMaps)
            {
                if (elementMap.elementType != ControllerElementType.Axis) continue;

                var range = elementMap.axisRange;
                elementMap.axisRange = range == AxisRange.Positive ? AxisRange.Negative : AxisRange.Positive;
                elementMap.axisRange = range;

                DroidLog.Write("controller: axis " + (ControllerAction)elementMap.actionId + " -> element "
                               + elementMap.elementIdentifierId + " index " + elementMap.elementIndex);
            }
        }
    }
}
