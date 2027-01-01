using System;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using UnityEngine;
using SULFURTogether.Networking.Gameplay;
using SULFURTogether.PlayerInput;

namespace SULFURTogether.Patches
{
    /// <summary>
    /// PAD-1: a gamepad player can have a consumable as the selected slot, and the button that eats it is the one a co-op
    /// prompt asks them to hold (Interact). In the game the press itself eats, so holding to rescue a teammate would cost the
    /// item. While such a prompt is up the press waits: let go at once and the item is used as always, so a wounded player
    /// next to a downed teammate can still heal; keep holding and the hold belongs to the prompt alone.
    ///
    /// <para>If the hook cannot be applied the prompts still work and the press eats, as in the game.</para>
    /// </summary>
    internal static class PadConsumablePatches
    {
        private const float TapSeconds = 0.3f;

        private static InventoryItem? _waiting;
        private static float _pressedAt;

        public static void Apply(Harmony harmony)
        {
            try
            {
                var use = AccessTools.Method(typeof(InventoryItem), nameof(InventoryItem.Use), new[] { typeof(bool) });
                if (use == null)
                {
                    Plugin.Log.Warn("[PadConsumable] InventoryItem.Use(bool) not found; holding a co-op prompt uses a selected consumable.");
                    return;
                }
                harmony.Patch(use, prefix: new HarmonyMethod(typeof(PadConsumablePatches), nameof(Use_Pre)));
                Plugin.Log.Info("[PadConsumable] Patched InventoryItem.Use (a held co-op prompt does not use the selected consumable).");
            }
            catch (Exception ex)
            {
                Plugin.Log.Error($"[PadConsumable] Apply failed: {ex.Message}");
            }
        }

        private static bool Use_Pre(InventoryItem __instance)
        {
            try
            {
                if (!InteractButton.PadPressedThisFrame() || !ReferenceEquals(Selected(), __instance) || !PromptUp())
                    return true;
                _waiting = __instance;
                _pressedAt = Time.unscaledTime;
                return false;
            }
            catch { return true; }
        }

        public static void Tick()
        {
            if (ReferenceEquals(_waiting, null)) return;

            if (InteractButton.PadHeld())
            {
                if (Time.unscaledTime - _pressedAt > TapSeconds) _waiting = null; // a hold: the prompt's
                return;
            }

            InventoryItem item = _waiting;
            _waiting = null;
            // Only what the press would have done: a menu that opened meanwhile, another slot or going down cancels it.
            if (!InteractButton.Listening() || item == null || !ReferenceEquals(Selected(), item)
                || NetPlayerLifeManager.ShouldSuppressLocalPlayerControls())
                return;

            item.Use(); // the button is up, so the prefix lets this one through
        }

        private static bool PromptUp()
            => NetPlayerLifeManager.TryGetNearestDownedPeerHint(out _, out _, out _) || ArenaLockdownManager.EntryPromptUp;

        private static InventoryItem? Selected()
        {
            var gm = StaticInstance<GameManager>.Instance;
            EquipmentManager? equipment = gm != null ? gm.EquipmentManager : null;
            return equipment != null ? equipment.SelectedConsumable : null;
        }
    }
}
