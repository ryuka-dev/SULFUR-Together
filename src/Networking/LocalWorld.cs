using System;
using PerfectRandom.Sulfur.Core;
using UnityEngine.SceneManagement;

namespace SULFURTogether.Networking
{
    /// <summary>INV-1: what this machine's own game is doing, as far as starting a co-op session is concerned. Reads the
    /// game's state; owns none.</summary>
    internal static class LocalWorld
    {
        /// <summary>
        /// A save is loaded, or being loaded: the game is not on the title screen. SULFUR runs the hub and every level
        /// inside one Unity scene, <c>GameScene</c>; the title screen is its own scene. (The loading mode does not tell:
        /// a save loaded into the hub uses Menu, as the title backdrop does. Nor does the player unit: the backdrop has
        /// one too.)
        /// </summary>
        public static bool SaveLoaded => ActiveSceneIs("GameScene");

        /// <summary>The title screen is up. False while the game is still starting: nothing said then is read, and the
        /// player's language is not known yet.</summary>
        public static bool OnTitleScreen => ActiveSceneIs("MainMenu");

        private static bool ActiveSceneIs(string name)
        {
            try { return string.Equals(SceneManager.GetActiveScene().name, name, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        /// <summary>
        /// The player stands in the loaded world and nothing is about to replace it. A client that joins earlier hands the
        /// host the load its own save is still making, and the host leads its whole team into that save's level.
        /// </summary>
        public static bool PlayerIsInIt
        {
            get
            {
                try
                {
                    if (!SaveLoaded || NetLocalTransition.InFlight || Gameplay.NetGameplayProbeManager.IsLeavingToMainMenu) return false;
                    var gm = StaticInstance<GameManager>.Instance;
                    if (gm == null || gm.awaitingStartLevel) return false;
                    switch (gm.gameState)
                    {
                        case GameState.Running:
                        case GameState.Paused:
                        case GameState.Inventory:
                        case GameState.Dialog:
                            return gm.PlayerUnit != null && gm.PlayerUnit.IsAlive;
                        default:
                            return false;
                    }
                }
                catch { return false; }
            }
        }
    }
}
