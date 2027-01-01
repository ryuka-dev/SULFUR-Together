using System;
using Steamworks;
using UnityEngine;

namespace SULFURTogether.Networking
{
    /// <summary>
    /// PAD-3: Steam's on-screen keyboard for a player without a real one. Steam shows it only in Big Picture and on the
    /// Steam Deck, over the game, and sends its keys to the game as ordinary typing; everywhere else the request is refused
    /// and nothing changes.
    /// </summary>
    internal static class SteamTextInput
    {
        private static Callback<FloatingGamepadTextInputDismissed_t>? _dismissedCallback;
        private static bool _dismissed;

        /// <summary>True once after the player put the keyboard away.</summary>
        public static bool TakeDismissed()
        {
            bool was = _dismissed;
            _dismissed = false;
            return was;
        }

        /// <summary>Ask for the keyboard. <paramref name="field"/> is the text field, in pixels from the top left of the
        /// window; Steam keeps the keyboard off it. False when Steam does not show one here.</summary>
        public static bool TryShow(RectInt field)
        {
            try
            {
                _dismissed = false;
                _dismissedCallback ??= Callback<FloatingGamepadTextInputDismissed_t>.Create(_ => _dismissed = true);
                bool shown = SteamUtils.ShowFloatingGamepadTextInput(
                    EFloatingGamepadTextInputMode.k_EFloatingGamepadTextInputModeModeSingleLine,
                    field.x, field.y, field.width, field.height);
                if (shown) Plugin.Log?.Info("[SteamTextInput] on-screen keyboard shown");
                return shown;
            }
            catch (Exception ex) { return Unavailable(ex); }
        }

        /// <summary>The game runs on a Steam Deck, where a field tapped or clicked with the trackpad needs the keyboard as
        /// much as one opened with a button.</summary>
        public static bool OnSteamDeck()
        {
            try { return SteamUtils.IsSteamRunningOnSteamDeck(); }
            catch (Exception ex) { return Unavailable(ex); }
        }

        // Steam not running, or not initialised by the game: once, and the field works as it does without Steam.
        private static bool _reported;
        private static bool Unavailable(Exception ex)
        {
            if (!_reported)
            {
                _reported = true;
                Plugin.Log?.Info($"[SteamTextInput] no on-screen keyboard: {ex.GetType().Name}: {ex.Message}");
            }
            return false;
        }
    }
}
