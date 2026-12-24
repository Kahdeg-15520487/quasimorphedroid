using System;
using MGSC;

namespace QuasimorphDroid
{
    /// <summary>
    /// Read-only probe of the game state the overlay labels itself with: whether a raid is running
    /// and whether one of the game's own screens is up (then uGUI owns the touches). Everything is
    /// wrapped in try/catch - a half-initialised view must never break the game.
    /// </summary>
    public static class GameProbe
    {
        public struct Snapshot
        {
            public bool InRaid;
            public bool ModalOpen;      // inventory / map / dialog / ... : uGUI handles the touches
        }

        static bool _probeWarned;

        public static Snapshot Sample()
        {
            var s = new Snapshot();
            try
            {
                var mode = DungeonGameMode.Instance;
                if (mode == null) return s;

                var creatures = mode.Get<Creatures>();
                if (creatures == null || creatures.Player == null) return s;

                s.InRaid = true;
                s.ModalOpen = SafeAnyShowing(creatures);
                return s;
            }
            catch (Exception e)
            {
                if (!_probeWarned)
                {
                    _probeWarned = true;
                    DroidLog.Write("GameProbe disabled: " + e.GetType().Name + ": " + e.Message);
                }
                return new Snapshot();
            }
        }

        static bool SafeAnyShowing(Creatures creatures)
        {
            try { return UI.IsAnyShowing(typeof(DungeonHudScreen), typeof(SelectShootTarget)); }
            catch { return false; }
        }
    }
}
