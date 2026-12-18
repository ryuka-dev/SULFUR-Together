using System;
using System.Reflection;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using SULFURTogether.Networking.Gameplay;

namespace SULFURTogether.Patches
{
    /// <summary>
    /// GU111-9: the seams of <c>EnemyAmbushSpawner</c> (game 1.1) for <see cref="AmbushSyncManager"/>.
    /// <list type="bullet">
    /// <item><c>SetIsSpawning</c> prefix + postfix: a linked client asks the host instead of setting the spawner off;
    /// the host reports a spawner that was just set off.</item>
    /// <item><c>SpawnEnemyNEW</c> prefix + postfix: a linked client never releases; the host reports each release.
    /// The method is async void, but the body for a preloaded spawner has no await, so it has run to its end when the
    /// postfix runs (an exception in it is handed to the sync context, the postfix still runs).</item>
    /// <item>Door coroutine <c>MoveNext</c> prefix (host): its first step opens the door. The coroutine's own method is a
    /// few IL bytes and may be inlined into <c>Update</c>, so its state machine is patched instead.</item>
    /// </list>
    /// Outside a session every patch returns to vanilla at once. The debug chapter's playground door stays vanilla.
    /// If a member the feature needs is missing on a game build, nothing is patched and ambushes stay per end.
    /// </summary>
    // Executes on: Host (capture) and Client (block + request)
    internal static class AmbushPatches
    {
        public static void Apply(Harmony harmony)
        {
            try
            {
                var t = typeof(EnemyAmbushSpawner);
                var setIsSpawning = AccessTools.DeclaredMethod(t, "SetIsSpawning", Type.EmptyTypes);
                var spawnEnemy = AccessTools.DeclaredMethod(t, "SpawnEnemyNEW", Type.EmptyTypes);
                var door = AccessTools.DeclaredMethod(t, "SpawnWithDoorAnimation", Type.EmptyTypes);
                MethodInfo? doorMoveNext = null;
                try { doorMoveNext = door == null ? null : AccessTools.EnumeratorMoveNext(door); } catch { doorMoveNext = null; }

                bool membersOk = AmbushSyncManager.ResolveMembers(doorMoveNext, out string missingCore, out string missingOptional);
                if (setIsSpawning == null || spawnEnemy == null || !membersOk)
                {
                    Plugin.Log.Error($"[Ambush] EnemyAmbushSpawner members not found (SetIsSpawning={setIsSpawning != null}, SpawnEnemyNEW={spawnEnemy != null}, "
                        + $"missing=[{missingCore}]) — ambush spawners stay per end on this game build");
                    return;
                }

                harmony.Patch(setIsSpawning,
                    prefix:  new HarmonyMethod(typeof(AmbushPatches).GetMethod(nameof(SetIsSpawning_Pre), BindingFlags.Static | BindingFlags.NonPublic)),
                    postfix: new HarmonyMethod(typeof(AmbushPatches).GetMethod(nameof(SetIsSpawning_Post), BindingFlags.Static | BindingFlags.NonPublic)));
                harmony.Patch(spawnEnemy,
                    prefix:  new HarmonyMethod(typeof(AmbushPatches).GetMethod(nameof(SpawnEnemyNEW_Pre), BindingFlags.Static | BindingFlags.NonPublic)),
                    postfix: new HarmonyMethod(typeof(AmbushPatches).GetMethod(nameof(SpawnEnemyNEW_Post), BindingFlags.Static | BindingFlags.NonPublic)));
                AmbushSyncManager.MarkReady();

                if (doorMoveNext != null && AmbushSyncManager.HasDoorCapture)
                    harmony.Patch(doorMoveNext,
                        prefix: new HarmonyMethod(typeof(AmbushPatches).GetMethod(nameof(DoorMoveNext_Pre), BindingFlags.Static | BindingFlags.NonPublic)));

                if (missingOptional.Length > 0)
                    Plugin.Log.Warn($"[Ambush] EnemyAmbushSpawner members not found: {missingOptional} — that part (door / sound / particles / catch-up / timed shortcut) is skipped");
                Plugin.Log.Info($"[Ambush] Patched EnemyAmbushSpawner.SetIsSpawning / SpawnEnemyNEW{(doorMoveNext != null && AmbushSyncManager.HasDoorCapture ? " / door coroutine" : "")} (host-authoritative ambushes).");
            }
            catch (Exception ex)
            {
                Plugin.Log.Error($"[Ambush] Apply failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // __state: true when the postfix has nothing to report.
        private static bool SetIsSpawning_Pre(EnemyAmbushSpawner __instance, out bool __state)
            => AmbushSyncManager.OnSetIsSpawning(__instance, out __state);

        private static void SetIsSpawning_Post(EnemyAmbushSpawner __instance, bool __state)
        {
            if (__state) return;
            AmbushSyncManager.OnHostTripped(__instance);
        }

        // __state: the unit vanilla is about to release. Read on every end that releases (in a session or not), so the
        // place of each release is known when this end hosts later in the same level.
        private static bool SpawnEnemyNEW_Pre(EnemyAmbushSpawner __instance, out Unit? __state)
        {
            __state = null;
            if (__instance == null || AmbushSyncManager.IsPlayground(__instance)) return true;
            if (AmbushSyncManager.IsLinkedClient) return AmbushSyncManager.OnClientReleaseBlocked(__instance);
            __state = AmbushSyncManager.PeekRelease(__instance);
            return true;
        }

        private static void SpawnEnemyNEW_Post(EnemyAmbushSpawner __instance, Unit? __state)
        {
            if (__state == null || __instance == null) return;
            AmbushSyncManager.OnReleased(__instance, __state);
        }

        private static void DoorMoveNext_Pre(object __instance)
        {
            if (!AmbushSyncManager.IsHosting) return;
            AmbushSyncManager.OnHostDoorStep(__instance);
        }
    }
}
