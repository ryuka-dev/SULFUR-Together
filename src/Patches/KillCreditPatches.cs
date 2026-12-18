using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using SULFURTogether.Networking;
using SULFURTogether.Networking.Gameplay;
using UnityEngine;

namespace SULFURTogether.Patches
{
    /// <summary>
    /// GU111-10: whose kill an enemy's weapon XP is, on each end.
    /// <list type="bullet">
    /// <item>HOST, transpilers on the three writers of <c>Unit.damagedByPlayer</c>
    /// (<c>ReceiveDamage(float, DamageSourceData, Hitmesh.Data, Vector3?)</c>,
    /// <c>RegisterAppliedStatus(EntityAttribute, Unit)</c>, <c>RegisterReceivedDamage(DamageSourceData)</c>): each
    /// <c>damagedByPlayer = true</c> becomes <see cref="HostKillCredit.SetDamagedByPlayer"/> with the write's source
    /// unit, so a client's summon or status records a credit for that client instead of the host's flag. The call
    /// sits where vanilla writes, after all of vanilla's own conditions, so nothing else runs per hit.</item>
    /// <item>HOST, transpiler on <c>Unit.SpawnOnDeath</c>: the owner handed to a dying unit's <c>StatusExplosion</c>
    /// passes through <see cref="HostKillCredit.DeathCloudOwner"/>.</item>
    /// <item>HOST, <c>Npc.Die</c> finalizer: a unit that died drops its credits.</item>
    /// <item>CLIENT, <c>Npc.GiveExperience</c> prefix: a host-driven enemy copy whose death the host sent does not
    /// credit by vanilla's flag, which on a client is set by things that are not this player's kill (a mirrored
    /// summon's explosion status, for one). The weapon-XP credit for that death is <see cref="WeaponXpCreditManager"/>'s
    /// alone (WXP-1, GU102-5, GU111-10 part B).</item>
    /// </list>
    /// A target or pattern that is not found is logged once and left as it is, which is the behaviour before GU111-10.
    /// </summary>
    internal static class KillCreditPatches
    {
        // One bit per writer, so Harmony re-running a transpiler (a later patch on the same method) does not count twice.
        private const int WriterReceiveDamage = 1, WriterAppliedStatus = 2, WriterReceivedDamage = 4;
        private static int _writersRouted;
        private static int _cloudOwnersRouted;

        public static void Apply(Harmony harmony)
        {
            var receiveDamage = AccessTools.GetDeclaredMethods(typeof(Unit)).FirstOrDefault(m =>
            {
                if (m.Name != "ReceiveDamage" || m.ReturnType != typeof(bool)) return false;
                var p = m.GetParameters();
                return p.Length == 4 && p[0].ParameterType == typeof(float) && p[1].ParameterType == typeof(DamageSourceData)
                    && p[2].ParameterType == typeof(Hitmesh.Data) && p[3].ParameterType == typeof(Vector3?);
            });
            var applied  = AccessTools.DeclaredMethod(typeof(Unit), "RegisterAppliedStatus", new[] { typeof(EntityAttribute), typeof(Unit) });
            var received = AccessTools.DeclaredMethod(typeof(Unit), "RegisterReceivedDamage", new[] { typeof(DamageSourceData) });

            PatchWriter(harmony, receiveDamage,  "Unit.ReceiveDamage",                           nameof(ReceiveDamage_Transpiler));
            PatchWriter(harmony, applied,        "Unit.RegisterAppliedStatus(EntityAttribute, Unit)", nameof(RegisterAppliedStatus_Transpiler));
            PatchWriter(harmony, received,       "Unit.RegisterReceivedDamage",                  nameof(RegisterReceivedDamage_Transpiler));

            try
            {
                var spawnOnDeath = AccessTools.DeclaredMethod(typeof(Unit), "SpawnOnDeath", Type.EmptyTypes);
                if (spawnOnDeath != null) harmony.Patch(spawnOnDeath, transpiler: new HarmonyMethod(M(nameof(SpawnOnDeath_Transpiler))));
                else Plugin.Log.Error("[KillCredit] Unit.SpawnOnDeath not found — a dying enemy's status cloud keeps vanilla's owner even when a client's side made the kill");
            }
            catch (Exception ex) { Plugin.Log.Error($"[KillCredit] SpawnOnDeath hook failed: {ex.GetType().Name}: {ex.Message}"); }

            bool dieOk = false, giveOk = false;
            try
            {
                var npcDie = AccessTools.DeclaredMethod(typeof(Npc), "Die", Type.EmptyTypes);
                if (npcDie != null) { harmony.Patch(npcDie, finalizer: new HarmonyMethod(M(nameof(NpcDie_Finalizer)))); dieOk = true; }
                else Plugin.Log.Warn("[KillCredit] Npc.Die not found — kill credits are dropped only on level change");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[KillCredit] Npc.Die hook failed: {ex.GetType().Name}: {ex.Message}"); }

            try
            {
                var give = AccessTools.DeclaredMethod(typeof(Npc), "GiveExperience", Type.EmptyTypes);
                if (give != null) { harmony.Patch(give, prefix: new HarmonyMethod(M(nameof(GiveExperience_Pre)))); giveOk = true; }
                else Plugin.Log.Error("[KillCredit] Npc.GiveExperience not found — a client can be credited for kills that are not its own");
            }
            catch (Exception ex) { Plugin.Log.Error($"[KillCredit] Npc.GiveExperience hook failed: {ex.GetType().Name}: {ex.Message}"); }

            int writers = ((_writersRouted & WriterReceiveDamage) != 0 ? 1 : 0) + ((_writersRouted & WriterAppliedStatus) != 0 ? 1 : 0)
                        + ((_writersRouted & WriterReceivedDamage) != 0 ? 1 : 0);
            Plugin.Log.Info($"[KillCredit] Patched damagedByPlayer writers {writers}/3, death cloud owner {_cloudOwnersRouted}/2, Npc.Die={dieOk}, Npc.GiveExperience={giveOk} (GU111-10 kill credit).");
        }

        private static void PatchWriter(Harmony harmony, MethodInfo? target, string what, string transpiler)
        {
            try
            {
                if (target == null)
                {
                    Plugin.Log.Error($"[KillCredit] {what} not found — damage it records for a client's summon or status credits the host");
                    return;
                }
                harmony.Patch(target, transpiler: new HarmonyMethod(M(transpiler)));
            }
            catch (Exception ex) { Plugin.Log.Error($"[KillCredit] {what} hook failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // ---------------------------------------------------------------- the three damagedByPlayer writers (host)

        // The source is pushed the way vanilla itself reads the struct just before the write (ldarg; ldfld): the
        // arguments are fixed by the exact signatures Apply resolves.

        // ReceiveDamage(float damage, DamageSourceData sourceData, ...): sourceData is argument 2 (0 is this).
        private static IEnumerable<CodeInstruction> ReceiveDamage_Transpiler(IEnumerable<CodeInstruction> instructions)
            => RouteWriter(instructions, "Unit.ReceiveDamage", WriterReceiveDamage, sourceUnit => new[]
            {
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Ldfld, sourceUnit),
            });

        // RegisterAppliedStatus(EntityAttribute status, Unit owner): owner is argument 2.
        private static IEnumerable<CodeInstruction> RegisterAppliedStatus_Transpiler(IEnumerable<CodeInstruction> instructions)
            => RouteWriter(instructions, "Unit.RegisterAppliedStatus", WriterAppliedStatus, _ => new[]
            {
                new CodeInstruction(OpCodes.Ldarg_2),
            });

        // RegisterReceivedDamage(DamageSourceData sourceData): sourceData is argument 1.
        private static IEnumerable<CodeInstruction> RegisterReceivedDamage_Transpiler(IEnumerable<CodeInstruction> instructions)
            => RouteWriter(instructions, "Unit.RegisterReceivedDamage", WriterReceivedDamage, sourceUnit => new[]
            {
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldfld, sourceUnit),
            });

        /// <summary>The method's one <c>call Unit::set_damagedByPlayer(bool)</c> (stack: this, value) becomes
        /// <c>&lt;push source unit&gt;; call HostKillCredit.SetDamagedByPlayer(Unit, bool, Unit)</c>, which leaves the
        /// stack as vanilla's call does. Anything but exactly one such call leaves the method as it is.</summary>
        private static IEnumerable<CodeInstruction> RouteWriter(IEnumerable<CodeInstruction> instructions, string what, int writerBit,
            Func<FieldInfo, CodeInstruction[]> pushSource)
        {
            var list = instructions.ToList();
            var setter = AccessTools.PropertySetter(typeof(Unit), nameof(Unit.damagedByPlayer));
            var helper = AccessTools.Method(typeof(HostKillCredit), nameof(HostKillCredit.SetDamagedByPlayer));
            var sourceUnit = AccessTools.Field(typeof(DamageSourceData), nameof(DamageSourceData.sourceUnit));
            if (setter == null || helper == null || sourceUnit == null)
            {
                Plugin.Log.Error($"[KillCredit] {what}: damagedByPlayer setter, DamageSourceData.sourceUnit or helper not found — left as it is");
                return list;
            }

            int at = -1, count = 0;
            for (int i = 0; i < list.Count; i++)
                if (list[i].Calls(setter)) { at = i; count++; }
            if (count != 1)
            {
                Plugin.Log.Error($"[KillCredit] {what}: expected one damagedByPlayer write, found {count} — left as it is; a client's summon or status credits the host here");
                return list;
            }

            var push = pushSource(sourceUnit);
            var call = list[at];
            push[0].labels.AddRange(call.labels);
            push[0].blocks.AddRange(call.blocks);
            list[at] = new CodeInstruction(OpCodes.Call, helper);
            list.InsertRange(at, push);
            _writersRouted |= writerBit;
            return list;
        }

        // ---------------------------------------------------------------- death cloud owner (host)

        /// <summary>Each <c>callvirt StatusExplosion::SetOwner(Unit)</c> (stack: cloud, owner) becomes
        /// <c>ldarg.0; call SetDeathCloudOwner</c>. The <c>ldarg.0</c> takes over the call's labels: one branch of
        /// vanilla's owner choice jumps straight to it.</summary>
        private static IEnumerable<CodeInstruction> SpawnOnDeath_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            var setOwner = AccessTools.DeclaredMethod(typeof(StatusExplosion), nameof(StatusExplosion.SetOwner), new[] { typeof(Unit) });
            var helper = AccessTools.Method(typeof(KillCreditPatches), nameof(SetDeathCloudOwner));
            if (setOwner == null || helper == null)
            {
                Plugin.Log.Error("[KillCredit] Unit.SpawnOnDeath: StatusExplosion.SetOwner not found — left as it is");
                return list;
            }
            int routed = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (!list[i].Calls(setOwner)) continue;
                var self = new CodeInstruction(OpCodes.Ldarg_0);
                self.labels.AddRange(list[i].labels);
                self.blocks.AddRange(list[i].blocks);
                list[i] = self;
                list.Insert(i + 1, new CodeInstruction(OpCodes.Call, helper));
                i++;
                routed++;
            }
            if (routed == 0)
                Plugin.Log.Error("[KillCredit] Unit.SpawnOnDeath: no StatusExplosion.SetOwner call found — a dying enemy's status cloud keeps vanilla's owner even when a client's side made the kill");
            else if (routed != 2)
                Plugin.Log.Warn($"[KillCredit] Unit.SpawnOnDeath: {routed} StatusExplosion.SetOwner calls routed (expected 2)");
            _cloudOwnersRouted = routed;
            return list;
        }

        private static void SetDeathCloudOwner(StatusExplosion cloud, Unit owner, Unit dying)
            => cloud.SetOwner(HostKillCredit.DeathCloudOwner(dying, owner)!);

        // ---------------------------------------------------------------- credit lifetime (host)

        private static Exception? NpcDie_Finalizer(Npc __instance, Exception? __exception)
        {
            try { if (!ReferenceEquals(__instance, null) && !__instance.IsAlive) HostKillCredit.Forget(__instance); }
            catch { }
            return __exception;
        }

        // ---------------------------------------------------------------- client: a host-sent death never credits by vanilla

        /// <summary>Skips vanilla only while the host's death is applied to a host-driven copy
        /// (<see cref="NetGameplayProbeManager.IsApplyingHostDeath"/>): WXP has just credited that death from the copy's
        /// own record and the host's credit list, and vanilla's flag there can come from things that are not this
        /// player's kill. A copy that dies locally is left to vanilla: non-player damage on a copy is dropped
        /// (<c>ShouldIgnoreNonPlayerPuppetDamage</c>), so a local death comes from this player's own hit that was not
        /// forwarded (an unbound copy, a failed send), which vanilla's flag records and nothing else credits — the
        /// host's later death event finds the copy already dead and runs no WXP.</summary>
        private static bool GiveExperience_Pre(Npc __instance)
        {
            if (NetConfig.GetMode() != NetMode.Client) return true;
            if (!NetGameplayProbeManager.IsApplyingHostDeath) return true;
            if (!NetGameplayProbeManager.IsClientEnemyPuppetNpc(__instance)) return true;
            if (Plugin.Cfg.LogWeaponXpCredit.Value && __instance.damagedByPlayer)
                NetLogger.Info($"[WeaponXp] GU111-10 client: vanilla credit skipped for host-driven {SafeName(__instance)} (its weapon XP comes from the host's death event only)");
            return false;
        }

        private static string SafeName(UnityEngine.Object o)
        {
            try { return o != null ? o.name : "destroyed unit"; } catch { return "?"; }
        }

        private static MethodInfo M(string name) => typeof(KillCreditPatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;
    }
}
