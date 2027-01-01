using System;
using PerfectRandom.Sulfur.Core;
using SULFURTogether.Networking;
using UnityEngine;

namespace SULFURTogether.UI.RunStatsOverlay
{
    /// <summary>
    /// RS-3: frees the mouse cursor while the run-stats cards are shown to a player who uses the mouse (RS-9), for
    /// hovering and scrolling. <see cref="Apply"/> is called every tick: the loading flow can lock the cursor again in
    /// the middle of the display.
    ///
    /// Giving the cursor back means asking the game to set it: the game knows which of its screens want one, and that can
    /// have changed while the cards were up. Outside a loaded save there is no such state to ask, and what was there before
    /// is put back.
    /// </summary>
    internal static class RunStatsCursorControl
    {
        private static bool _held;
        private static bool _savedVisible;
        private static CursorLockMode _savedLockState;

        public static void Apply(bool free)
        {
            if (!free) { Release(); return; }
            if (!_held)
            {
                _savedVisible = Cursor.visible;
                _savedLockState = Cursor.lockState;
                _held = true;
            }
            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;
        }

        /// <summary>Idempotent: safe to call even when not currently held.</summary>
        public static void Release()
        {
            if (!_held) return;
            _held = false;
            if (GiveBackToGame()) return;
            Cursor.visible = _savedVisible;
            Cursor.lockState = _savedLockState;
        }

        private static bool GiveBackToGame()
        {
            try
            {
                if (!LocalWorld.SaveLoaded) return false;
                var gm = StaticInstance<GameManager>.Instance;
                if (gm == null) return false;
                gm.UpdateCursorState();
                return true;
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[RunStatsOverlay] cursor not given back by the game: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }
    }
}
