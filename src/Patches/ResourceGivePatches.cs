using System;
using System.Reflection;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using UnityEngine.EventSystems;
using SULFURTogether.UI;

namespace SULFURTogether.Patches
{
    /// <summary>
    /// GV-2 (#31): the inventory's ammo and money rows give in a session. Postfixes on <c>ResourceDisplayEntry</c>'s
    /// input handlers; every vanilla handler acts only while a stash allows resource management, and the gesture acts
    /// only when no service station is open, so the two never both act on one input. See
    /// <see cref="ResourceGiveGesture"/>.
    /// </summary>
    internal static class ResourceGivePatches
    {
        public static void Apply(Harmony harmony)
        {
            try
            {
                var t = typeof(ResourceDisplayEntry);
                int n = 0;
                n += Post(harmony, t, "OnPointerDown", new[] { typeof(PointerEventData) }, nameof(OnPointerDown_Post));
                n += Post(harmony, t, "OnPointerUp", new[] { typeof(PointerEventData) }, nameof(OnPointerUp_Post));
                n += Post(harmony, t, "OnPointerClick", new[] { typeof(PointerEventData) }, nameof(OnPointerClick_Post));
                n += Post(harmony, t, "OnNavigateUse", Type.EmptyTypes, nameof(OnNavigateUse_Post));
                n += Post(harmony, t, "OnNavigateUseEnd", Type.EmptyTypes, nameof(OnNavigateUseEnd_Post));
                n += Post(harmony, t, "OnNavigateUseAll", Type.EmptyTypes, nameof(OnNavigateUseAll_Post));
                n += Post(harmony, t, "OnDisable", Type.EmptyTypes, nameof(OnDisable_Post));
                n += Post(harmony, t, "Update", Type.EmptyTypes, nameof(Update_Post));
                n += Post(harmony, t, "ShowTooltip", new[] { typeof(bool) }, nameof(ShowTooltip_Post));
                Plugin.Log.Info($"[Give] Patched ResourceDisplayEntry ({n}/9 hooks; giving ammo and money from the inventory).");
            }
            catch (Exception ex)
            {
                Plugin.Log.Error($"[Give] Apply (inventory rows) failed: {ex.Message}");
            }
        }

        private static int Post(Harmony harmony, Type type, string method, Type[] args, string postfix)
        {
            var target = AccessTools.Method(type, method, args);
            if (target == null)
            {
                Plugin.Log.Warn($"[Give] ResourceDisplayEntry.{method} not found");
                return 0;
            }
            harmony.Patch(target, postfix: new HarmonyMethod(
                typeof(ResourceGivePatches).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic)));
            return 1;
        }

        // Left press takes a step and holds; release drops. A left click needs nothing more (its press already took
        // the step). Right click drops all.
        private static void OnPointerDown_Post(ResourceDisplayEntry __instance, PointerEventData eventData)
        {
            if (eventData != null && eventData.button == PointerEventData.InputButton.Left)
                ResourceGiveGesture.Press(__instance);
        }

        private static void OnPointerUp_Post(ResourceDisplayEntry __instance) => ResourceGiveGesture.Release(__instance);

        private static void OnPointerClick_Post(ResourceDisplayEntry __instance, PointerEventData eventData)
        {
            if (eventData != null && eventData.button == PointerEventData.InputButton.Right)
                ResourceGiveGesture.DropAll(__instance);
        }

        private static void OnNavigateUse_Post(ResourceDisplayEntry __instance) => ResourceGiveGesture.Press(__instance);
        private static void OnNavigateUseEnd_Post(ResourceDisplayEntry __instance) => ResourceGiveGesture.Release(__instance);
        private static void OnNavigateUseAll_Post(ResourceDisplayEntry __instance) => ResourceGiveGesture.DropAll(__instance);
        private static void OnDisable_Post(ResourceDisplayEntry __instance) => ResourceGiveGesture.Release(__instance);
        private static void Update_Post(ResourceDisplayEntry __instance) => ResourceGiveGesture.Hold(__instance);
        private static void ShowTooltip_Post(ResourceDisplayEntry __instance, bool state) => ResourceGiveGesture.AppendTooltip(__instance, state);
    }
}
