using System;
using System.Reflection;
using HarmonyLib;
using PerfectRandom.Sulfur.Core.Items;
using SULFURTogether.Networking.Gameplay;

namespace SULFURTogether.Patches
{
    /// <summary>
    /// GV-1 (#31): a resource parcel pays its exact amount. <c>ItemGrid.AddItem</c> is where every pickup reaches the
    /// bag (<c>InteractionManager.ExecutePickup</c> calls it, so does a granted world-drop take), and the only place
    /// the pickup's <c>InventoryData</c> sits next to the auto-consume: vanilla passes on only the item definition and
    /// credits its fixed amount. For a parcel on the player's own grid the prefix credits the parcel instead and
    /// reports the item taken. See <see cref="ResourceParcels"/>.
    /// </summary>
    internal static class ResourceParcelPatches
    {
        public static void Apply(Harmony harmony)
        {
            try
            {
                var addItem = AccessTools.Method(typeof(ItemGrid), "AddItem",
                    new[] { typeof(ItemDefinition), typeof(bool), typeof(bool), typeof(InventoryData) });
                if (addItem == null)
                {
                    Plugin.Log.Warn("[Give] ItemGrid.AddItem(ItemDefinition, bool, bool, InventoryData) not found; a parcel pays a box's fixed amount.");
                    return;
                }
                harmony.Patch(addItem, prefix: new HarmonyMethod(
                    typeof(ResourceParcelPatches).GetMethod(nameof(AddItem_Pre), BindingFlags.Static | BindingFlags.NonPublic)));
                Plugin.Log.Info("[Give] Patched ItemGrid.AddItem (resource parcels).");
            }
            catch (Exception ex)
            {
                Plugin.Log.Error($"[Give] Apply failed: {ex.Message}");
            }
        }

        private static bool AddItem_Pre(ItemGrid __instance, ItemDefinition itemSO, bool announce, InventoryData attachedData,
            ref bool __result)
        {
            if (!ResourceParcels.IsParcel(attachedData)) return true;
            if (itemSO == null || !itemSO.automaticConsume || !__instance.IsOwnedByPlayer) return true;
            if (!itemSO.AllowedInGame) return true; // vanilla refuses it first

            ResourceParcels.Receive(__instance, itemSO, attachedData, announce);
            __result = true; // taken: vanilla's ExecutePickup removes it from the world
            return false;
        }
    }
}
