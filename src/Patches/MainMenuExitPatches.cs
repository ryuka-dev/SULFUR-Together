using System;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using SULFURTogether.Networking;

namespace SULFURTogether.Patches
{
    /// <summary>
    /// LK-2: going to the main menu leaves the co-op session. Every way there (the pause menu's exit, Save &amp; Exit, a
    /// Hardcore death) runs <c>GameManager.GoToMainMenu</c>, and the world the player shared is gone afterwards.
    ///
    /// A host's room closes at once: nobody can be led into, or wait in, a world its host has left.
    ///
    /// A client takes two steps, because the game takes half a second of fade before it takes the run apart:
    /// 1. At once, it stops following the host, so no level load starts under the fade, and a dialogue the game closes on
    ///    the way out cannot start a boss fight for everyone.
    /// 2. In <c>OnExitPlay</c>, after the game has rescued the player's insured drops, the session ends. Ending it
    ///    earlier would take the shared pickups away before that rescue. (On a host they stay as its own objects.)
    /// </summary>
    internal static class MainMenuExitPatches
    {
        public static void Apply(Harmony harmony)
        {
            try
            {
                var goToMainMenu = AccessTools.DeclaredMethod(typeof(GameManager), "GoToMainMenu", new[] { typeof(bool) });
                var onExitPlay = AccessTools.DeclaredMethod(typeof(GameManager), "OnExitPlay", new[] { typeof(bool) });
                if (goToMainMenu != null)
                    harmony.Patch(goToMainMenu, prefix: new HarmonyMethod(AccessTools.Method(typeof(MainMenuExitPatches), nameof(GoToMainMenu_Pre))));
                if (onExitPlay != null)
                    harmony.Patch(onExitPlay, postfix: new HarmonyMethod(AccessTools.Method(typeof(MainMenuExitPatches), nameof(OnExitPlay_Post))));
                if (goToMainMenu == null || onExitPlay == null)
                    Plugin.Log.Error($"[MainMenuExit] GoToMainMenu={goToMainMenu != null} OnExitPlay={onExitPlay != null} — going to the main menu does not leave the session");
                else
                    Plugin.Log.Info("[MainMenuExit] Patched GameManager.GoToMainMenu and OnExitPlay.");
            }
            catch (Exception ex) { Plugin.Log.Error($"[MainMenuExit] Apply failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static void GoToMainMenu_Pre()
        {
            try
            {
                if (CoopConnection.CurrentMode == NetMode.Client)
                    NetLinkState.SetClientLinked(false, "leaving-to-main-menu");
                else if (CoopConnection.CurrentMode == NetMode.Host)
                    CoopConnection.OnLeftToMainMenu();
            }
            catch (Exception ex) { Plugin.Log.Error($"[MainMenuExit] leaving failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // An exception here would end the game's own exit routine with the screen still black.
        private static void OnExitPlay_Post()
        {
            try { CoopConnection.OnLeftToMainMenu(); }
            catch (Exception ex) { Plugin.Log.Error($"[MainMenuExit] ending the session failed: {ex.GetType().Name}: {ex.Message}"); }
        }
    }
}
