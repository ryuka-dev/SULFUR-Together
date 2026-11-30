using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using SULFURTogether.Networking;
using SULFURTogether.Networking.Gameplay;

namespace SULFURTogether.Patches
{
    /// <summary>
    /// Hooks for <see cref="CompanionSyncManager"/>: Dark Lamp companions (CMP-1/2) and Foul Fate allies (FFA-1/2).
    /// <list type="bullet">
    /// <item><c>Player.SpawnCompanion(UnitId)</c>: a client's own spawn goes to the host; the host's is bracketed.</item>
    /// <item><c>FoulFateHelper.SpawnTimedAlly</c>: host bracket, and whom the ally is for.</item>
    /// <item><c>GameManager.FoulFateExplode</c>: host, which corpse is bursting.</item>
    /// <item><c>FoulFateHelper.Explode</c>: host, the corpse bursts on every end (CG-1a message).</item>
    /// <item><c>Npc.ReceiveDamage</c>: host, who landed the last Foul Fate hit on a body.</item>
    /// <item><c>Npc.ApplyForcedCharmed</c>: host, a client-raised ally follows that client's stand-in.</item>
    /// </list>
    /// </summary>
    internal static class CompanionSyncPatches
    {
        private static bool IsHost => NetGameplaySyncBridge.BossMode == NetMode.Host;

        public static void Apply(Harmony harmony)
        {
            int patched = 0;
            patched += Patch(harmony, AccessTools.Method(typeof(Player), "SpawnCompanion", new[] { typeof(UnitId) }),
                nameof(SpawnCompanion_Pre), nameof(SpawnCompanion_Post), "Player.SpawnCompanion");

            MethodInfo? spawnTimedAlly = AccessTools.Method(typeof(FoulFateHelper), "SpawnTimedAlly");
            patched += Patch(harmony, spawnTimedAlly, nameof(SpawnTimedAlly_Pre), nameof(SpawnTimedAlly_Post), "FoulFateHelper.SpawnTimedAlly");

            MethodInfo? foulExplode = AccessTools.Method(typeof(GameManager), "FoulFateExplode");
            if (foulExplode != null)
            {
                harmony.Patch(foulExplode,
                    prefix: new HarmonyMethod(M(nameof(FoulFateExplode_Pre))),
                    finalizer: new HarmonyMethod(M(nameof(FoulFateExplode_Finalizer))));
                patched++;
            }
            else Plugin.Log.Warn("[Companion] GameManager.FoulFateExplode not found; a Foul Fate ally a client raised follows the host");

            patched += Patch(harmony, AccessTools.Method(typeof(FoulFateHelper), "Explode"),
                nameof(Explode_Pre), null, "FoulFateHelper.Explode");

            MethodInfo? receiveDamage = typeof(Npc).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .FirstOrDefault(m => m.Name == "ReceiveDamage" && m.ReturnType == typeof(bool) && m.GetParameters().Length == 4
                                     && m.GetParameters()[1].ParameterType == typeof(DamageSourceData));
            patched += Patch(harmony, receiveDamage, nameof(Npc_ReceiveDamage_Pre), null, "Npc.ReceiveDamage");

            patched += Patch(harmony, AccessTools.Method(typeof(Npc), "ApplyForcedCharmed", new[] { typeof(Unit), typeof(bool) }),
                nameof(ApplyForcedCharmed_Pre), null, "Npc.ApplyForcedCharmed");

            patched += Patch(harmony, AccessTools.Method(typeof(Npc), "MoveTowardsCharmOwner", new[] { typeof(Unit) }),
                nameof(MoveTowardsCharmOwner_Pre), null, "Npc.MoveTowardsCharmOwner");

            Plugin.Log.Info($"[Companion] Patched {patched}/7 companion and Foul Fate hooks.");
        }

        private static MethodInfo M(string name)
            => typeof(CompanionSyncPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

        private static int Patch(Harmony harmony, MethodInfo? target, string? prefix, string? postfix, string label)
        {
            if (target == null)
            {
                Plugin.Log.Warn($"[Companion] {label} not found; that part of companion sync is off");
                return 0;
            }
            harmony.Patch(target,
                prefix:  prefix  != null ? new HarmonyMethod(M(prefix))  : null,
                postfix: postfix != null ? new HarmonyMethod(M(postfix)) : null);
            return 1;
        }

        // ---------------------------------------------------------------- Dark Lamp (CMP-1/2)

        // Returning false on a linked client: the host spawns this companion instead. The postfix runs either way,
        // and only ever undoes the host's own increment.
        private static bool SpawnCompanion_Pre(Player __instance, UnitId unitId)
        {
            if (CompanionSyncManager.TryRouteClientCompanion(__instance, unitId)) return false;
            if (IsHost) CompanionSyncManager.HostPlayerCompanionDepth++;
            return true;
        }

        private static void SpawnCompanion_Post()
        {
            if (IsHost && CompanionSyncManager.HostPlayerCompanionDepth > 0) CompanionSyncManager.HostPlayerCompanionDepth--;
        }

        // ---------------------------------------------------------------- Foul Fate (FFA-1/2)

        private static void SpawnTimedAlly_Pre(UnitId unitID)
        {
            if (!IsHost) return;
            CompanionSyncManager.HostFoulFateAllyDepth++;
            CompanionSyncManager.NoteHostFoulAllySpawnStarting(unitID);
        }

        private static void SpawnTimedAlly_Post()
        {
            if (IsHost && CompanionSyncManager.HostFoulFateAllyDepth > 0) CompanionSyncManager.HostFoulFateAllyDepth--;
        }

        private static void FoulFateExplode_Pre(Npc owner)
        {
            if (IsHost) CompanionSyncManager.BeginHostFoulFateExplode(owner);
        }

        private static Exception? FoulFateExplode_Finalizer(Exception? __exception)
        {
            CompanionSyncManager.EndHostFoulFateExplode();
            return __exception;
        }

        // Prefix, not postfix: Explode kills the body before bursting it, and the burst message is addressed through the
        // body's host binding.
        private static void Explode_Pre(Npc owner)
        {
            if (IsHost) CorpseGibSyncManager.ReportHostCorpseGib(owner, wasFrozenSolid: false);
        }

        private static void Npc_ReceiveDamage_Pre(Npc __instance, DamageSourceData source)
        {
            if (!source.states.foulFateBounceExplosion || !IsHost) return;
            if (__instance == null || __instance.IsAlive) return;
            CompanionSyncManager.NoteHostFoulFateHit(__instance);
        }

        private static void ApplyForcedCharmed_Pre(Npc __instance, ref Unit charmingOwner)
        {
            if (IsHost) CompanionSyncManager.RedirectHostCharm(__instance, ref charmingOwner);
        }

        // A companion charmed to a client's stand-in follows that stand-in, and vanilla's follow step reads the owner's
        // Unit.capsuleCollider, which a stand-in does not set (GU102-8 keeps it unset on purpose: area attacks that
        // read it would hit a client twice). Every frame threw there. For such an owner the step is run here with the
        // radius of the capsule the stand-in does carry; any other owner keeps vanilla's own code.
        private static bool MoveTowardsCharmOwner_Pre(Npc __instance, Unit charmingUnit)
        {
            if (charmingUnit == null || charmingUnit.capsuleCollider != null) return true;
            CompanionSyncManager.MoveTowardsCapsulelessOwner(__instance, charmingUnit);
            return false;
        }
    }
}
