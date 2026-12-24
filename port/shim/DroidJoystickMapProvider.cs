using System;
using Rewired;
using Rewired.Data.Mapping;
using Rewired.Platforms.Custom;

namespace QuasimorphDroid
{
    /// <summary>
    /// Rewired's custom platform asks the joystick map provider for a hardware map whenever a
    /// controller of that platform is bridged - once per joystick map in the game's data, and again
    /// for the fallback map. Returning null leaves the joystick without any element definitions, so
    /// this always returns the virtual pad's map.
    ///
    /// The map declares the pad's elements: which source axis / button feeds which element
    /// identifier, and the element identifier ids that <see cref="DroidGamepadMap"/> then maps the
    /// game's actions onto. It matches on the device name, so only the virtual pad is recognised -
    /// a real Bluetooth controller on the same device still uses Rewired's own hardware maps.
    /// </summary>
    public sealed class DroidJoystickMapProvider : IHardwareJoystickMapCustomPlatformMapProvider
    {
        static HardwareJoystickMap.Platform _map;
        static bool _logged;

        public HardwareJoystickMap.Platform GetPlatformMap(int customPlatformId, Guid hardwareTypeGuid)
        {
            if (_map == null) _map = Build();
            if (!_logged)
            {
                _logged = true;
                DroidLog.Write("controller: platform map for customPlatformId " + customPlatformId
                               + " (asked for guid " + hardwareTypeGuid + ")");
            }
            return _map;
        }

        static HardwareJoystickMap.Platform Build()
        {
            var axes = new HardwareJoystickMapCustomPlatformMap.Axis[DroidVirtualGamepad.AxisCount];
            for (int i = 0; i < axes.Length; i++)
            {
                axes[i] = new HardwareJoystickMapCustomPlatformMap.Axis
                {
                    elementIdentifier = DroidVirtualGamepad.AxisElementIds[i],
                    sourceType = 1,                       // HardwareElementSourceTypeWithHat.Axis
                    sourceAxis = i,
                    sourceAxisRange = AxisRange.Full,
                    axisDeadZone = 0.12f,
                    calibrateAxis = BoolWithDefault.Default,
                    axisInfo = new HardwareAxisInfo()     // Rewired dereferences it even when uncalibrated
                };
            }

            var buttons = new HardwareJoystickMapCustomPlatformMap.Button[DroidVirtualGamepad.ButtonCount];
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i] = new HardwareJoystickMapCustomPlatformMap.Button
                {
                    elementIdentifier = DroidVirtualGamepad.ButtonElementIds[i],
                    sourceType = 0,                       // HardwareElementSourceTypeWithHat.Button
                    sourceButton = i
                };
            }

            return new HardwareJoystickMapCustomPlatformMapSimple
            {
                description = "Quasimorph on-screen gamepad",
                elements = new HardwareJoystickMapCustomPlatformMap.Elements
                {
                    axes = axes,
                    buttons = buttons
                },
                matchingCriteria = new HardwareJoystickMapCustomPlatformMapSimpleBase.MatchingCriteria
                {
                    axisCount = DroidVirtualGamepad.AxisCount,
                    buttonCount = DroidVirtualGamepad.ButtonCount,
                    name = new[] { DroidVirtualGamepad.DeviceName },
                    nameUseRegex = false
                }
            };
        }
    }
}
