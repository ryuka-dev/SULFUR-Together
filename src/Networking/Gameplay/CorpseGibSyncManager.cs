using System;
using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Utilities;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// CG-1a: mirror a corpse bursting. See <see cref="NetHostCorpseGib"/> for what travels and why loot does not.
    ///
    /// <para><b>The identity problem this had to solve first.</b> ST forgets a corpse the moment it dies — the host
    /// death mirror releases the puppet and drops the roster binding both ways, which is correct for a unit that is
    /// gone but leaves the body with no cross-end name. That is the real reason no corpse interaction has ever been
    /// syncable. The binding tombstone the release already writes still carries the local key, so the body is
    /// reachable through it for as long as the tombstone lives, and that is what this uses rather than adding a second
    /// registry alongside it.</para>
    /// </summary>
    internal static class CorpseGibSyncManager
    {
        private static int _hostSeq;
        private static int _hostGibsSent;
        private static int _clientGibsApplied;
        private static int _clientGibsNoCorpse;
        private static int _clientGibsDuplicate;

        /// <summary>Spawn indices already burst on this end, so a re-delivered event cannot gib a body twice (or gib a
        /// fresh unit that later reuses the index — cleared with the rest of the per-level state).</summary>
        private static readonly HashSet<int> _gibbedSpawnIndices = new HashSet<int>();

        public static void Reset()
        {
            _gibbedSpawnIndices.Clear();
        }

        // ----------------------------------------------------------------
        // Host: the dead-unit branch burst a body
        // ----------------------------------------------------------------

        /// <summary>
        /// Host: <c>Npc.ReceiveDamage</c> returned true for a unit that was already dead. That return is exact — the
        /// dead-unit section returns true from its four gib branches and false from every other path — so it is the
        /// canonical "this corpse just burst" signal, and it does not require predicting which branch will fire or
        /// reproducing the <c>frozenDamageInstances</c> counting vanilla does for ranged hits.
        /// </summary>
        public static void ReportHostCorpseGib(object? unit, bool wasFrozenSolid)
        {
            try
            {
                if (NetConfig.GetMode() != NetMode.Host) return;
                if (unit is not Npc npc || npc == null) return;

                if (!NetGameplayProbeManager.TryGetHostEntityBinding(npc, out int spawnIndex, out string unitIdentifier))
                    return; // untracked body — no client has anything bound to it
                if (!_gibbedSpawnIndices.Add(spawnIndex)) return;
                if (!NetRunStateBridge.TryGetLocalRunState(out var state) || !state.HasLevel) return;

                NetGameplaySyncBridge.BroadcastHostCorpseGib(new NetHostCorpseGib
                {
                    ChapterName    = state.ChapterName,
                    LevelIndex     = state.LevelIndex,
                    HasLevelSeed   = state.HasLevelSeed,
                    LevelSeed      = state.LevelSeed,
                    HostSpawnIndex = spawnIndex,
                    UnitIdentifier = unitIdentifier,
                    FrozenSolid    = wasFrozenSolid,
                    Sequence       = ++_hostSeq,
                    SentAt         = Time.realtimeSinceStartup,
                });
                _hostGibsSent++;

                if (Plugin.Cfg.LogCorpseGibSync.Value)
                    NetLogger.Info($"[CorpseGib] host→clients seq={_hostSeq} idx={spawnIndex} unit={unitIdentifier} frozen={wasFrozenSolid}");
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[CorpseGib] ReportHostCorpseGib failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ----------------------------------------------------------------
        // Client: burst the matching body, and nothing else
        // ----------------------------------------------------------------

        public static void ApplyHostCorpseGib(NetHostCorpseGib msg)
        {
            if (msg == null) return;
            try
            {
                if (NetConfig.GetMode() != NetMode.Client) return;
                if (!NetRunStateBridge.TryGetLocalRunState(out var state) || !msg.MatchesScene(state)) return;

                if (!_gibbedSpawnIndices.Add(msg.HostSpawnIndex))
                {
                    _clientGibsDuplicate++;
                    return;
                }

                if (!NetGameplayProbeManager.TryGetClientCorpse(msg.HostSpawnIndex, out Npc? corpse, out string lookupDetail) || corpse == null)
                {
                    _clientGibsNoCorpse++;
                    // Logged unconditionally with the reason: Log24 left 4 of these unexplained, and "no local body"
                    // covers three quite different situations — never bound, tombstoned but the entity is gone, or the
                    // body already collected by the game.
                    NetLogger.Info($"[CorpseGib] client NO BODY {msg.ToCompact()} reason={lookupDetail}");
                    return;
                }

                // Vanilla's frozen branches force ice gibs; its explosive branch passes nothing and lets the unit's own
                // state pick. Reproduced exactly, with the flavour taken from the host rather than re-derived here.
                bool? frozen = msg.FrozenSolid ? true : (bool?)null;
                corpse.SpawnGibExplosion(null, null, setSubPartEffects: true, isFrozenSolid: frozen);
                _clientGibsApplied++;

                if (Plugin.Cfg.LogCorpseGibSync.Value)
                    NetLogger.Info($"[CorpseGib] client applied {msg.ToCompact()} unit={corpse.name}");
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[CorpseGib] ApplyHostCorpseGib failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ----------------------------------------------------------------
        // CG-1b — client → host: a hit on a body the host owns
        // ----------------------------------------------------------------

        private static int _clientCorpseHitsSent;
        private static int _hostCorpseHitsRecv;
        private static int _hostCorpseHitsSettled;
        private static int _hostCorpseHitsRateLimited;   // split out: Log23 could not tell a full budget from a bad packet
        // Rejections split by reason for the same lesson twice over — Log23 hid 647 throws behind one number, and
        // Log24 then hid a perfectly normal outcome (hits arriving after the body already burst) behind another.
        private static int _hostRejGone;      // body already burst or despawned — the expected post-burst tail
        private static int _hostRejType;
        private static int _hostRejAlive;

        /// <summary>Per-peer arrival budget. Sized off what a multi-pellet weapon actually produces, not off "five
        /// hits": vanilla counts every pellet as its own <c>frozenDamageInstances</c>, so one shotgun blast is already
        /// several arrivals and a dropped one silently stalls a burst at four. Still bounded — a body disappears within
        /// a handful of hits, so a peer sustaining this rate is malformed or hostile either way.</summary>
        private const int MaxCorpseHitsPerPeerPerSecond = 60;
        private static readonly Dictionary<string, (float WindowStart, int Count)> _hostPeerBudget = new Dictionary<string, (float, int)>();

        /// <summary>
        /// Client: the local player damaged a body the host owns. Returns true when the caller must SKIP the vanilla
        /// application — always, when this claims the hit: letting it run would burst this end's copy alone, which is
        /// the desync being fixed.
        /// </summary>
        public static bool TryForwardClientCorpseHit(object? npc, float damage, int damageTypeInt, object[]? args)
        {
            try
            {
                if (NetConfig.GetMode() != NetMode.Client) return false;
                if (npc is not Npc corpse || corpse == null) return false;
                if (corpse.IsAlive) return false;                       // living units keep the ordinary hit path
                if (float.IsNaN(damage) || float.IsInfinity(damage)) return false;

                // Only hits that could actually burst the body. Vanilla's dead-unit section can only reach a gib from
                // a frozen-solid corpse (melee, the fifth ranged hit, or a type that explodes corpses) or from
                // Explosive above 75 on any corpse; everything else falls through to local impact effects and returns
                // false. Claiming those too would forward a packet per shot AND silence the feedback on four of the
                // five it takes to shatter a statue, which is a worse experience than the desync being fixed. The
                // frozen test is trustworthy on a client now — ST-3c is what made it so.
                bool couldBurst = corpse.IsFrozenSolid
                               || (damageTypeInt == (int)DamageTypes.Explosive && damage > 75f);
                // FFA-2: a Foul Fate hit juggles the body towards rising as an ally. The count has to live on the host's
                // body, the one that rises; counted here it would raise an ally on this end alone.
                if (!couldBurst && !IsFoulFateJuggle(corpse, args)) return false;

                // Only a body the host owns. A client-only corpse is this end's business and vanilla is right for it.
                if (!NetGameplayProbeManager.TryGetClientCorpseSpawnIndex(corpse, out int hostIdx, out string unitIdentifier))
                    return false;

                // Already burst as far as this end knows. Log24 spent 105 of 201 forwarded hits on bodies the host had
                // finished with — shots that kept landing during the round trip and after it. Still claimed, so the
                // local copy cannot burst on its own, but not sent.
                if (_gibbedSpawnIndices.Contains(hostIdx)) return true;

                // HR-1b: a ClientHitRequest (Corpse) carrying the full hit input — melee flag, hitbox and position
                // included, which vanilla's dead-unit section reads. Claimed even when unsendable: the local copy
                // must not burst on its own.
                if (!NetGameplayProbeManager.SendTargetedHit(NetHitTargetKind.Corpse, corpse, damage, args,
                        r => { r.TargetHostSpawnIndex = hostIdx; r.TargetUnitIdentifier = unitIdentifier; }))
                    return true;
                _clientCorpseHitsSent++;

                if (Plugin.Cfg.LogCorpseGibSync.Value)
                    NetLogger.Info($"[CorpseGib] client→host idx={hostIdx} dmg={damage:F1} type={damageTypeInt}");

                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[CorpseGib] TryForwardClientCorpseHit failed: {ex.GetType().Name}: {ex.Message}");
                return false; // never swallow a hit because OUR code threw
            }
        }

        /// <summary>FFA-2: vanilla's dead-unit section counts a hit towards Foul Fate only when its attack carries the
        /// Foul Fate state, on a body that is not a boss, not protected and not itself a risen ally.</summary>
        private static bool IsFoulFateJuggle(Npc corpse, object[]? args)
        {
            if (args == null || args.Length < 2 || args[1] is not DamageSourceData source) return false;
            if (!source.states.foulFateBounceExplosion) return false;
            // A weapon that also explodes corpses: vanilla's dead-unit section takes the corpse-explosion branch first
            // and never reaches Foul Fate, and the host settle strips that flag, so forwarding would turn this end's
            // corpse explosion into a Foul Fate ally on the host. Left to vanilla, as before FFA-2.
            if (source.states.corpseBounceExplosion) return false;
            if (corpse.isFoulAlly || corpse.IsProtectedNpc) return false;
            return corpse.unitSO == null || corpse.unitSO.unitType != UnitType.Boss;
        }

        /// <summary>
        /// HR-1b (HOST): settle a client's corpse hit through the REAL <c>Npc.ReceiveDamage</c> (via
        /// <see cref="RemoteHitResolver"/>), so vanilla's dead-unit section gets to make the decision with its own
        /// <c>frozenDamageInstances</c> counter, its own loot roll and its own burst. If it bursts, the CG-1a postfix on
        /// that same call mirrors it back out to every end. The result is always TargetDead — a body has no health to take.
        /// </summary>
        public static NetHostHitResult SettleClientCorpseHit(NetClientHitRequest req, NetHitInput hit, string peerId)
        {
            var rejected = NetGameplayProbeManager.RejectedResult(req);
            try
            {
                _hostCorpseHitsRecv++;

                if (!ConsumePeerBudget(peerId)) { _hostCorpseHitsRateLimited++; return rejected; }

                if (!NetGameplayProbeManager.TryGetRuntimeObjectForSpawnIndex(req.TargetHostSpawnIndex, out object? runtimeObject)
                    || runtimeObject is not Npc corpse || corpse == null)
                { _hostRejGone++; return rejected; }

                // Type guard, same shape as every other addressed-by-index channel here.
                if (!string.IsNullOrEmpty(req.TargetUnitIdentifier)
                    && NetGameplayProbeManager.TryGetHostEntityBinding(corpse, out _, out string hostUnitId)
                    && !string.IsNullOrEmpty(hostUnitId)
                    && !string.Equals(hostUnitId, req.TargetUnitIdentifier, StringComparison.Ordinal))
                { _hostRejType++; return rejected; }

                // The whole point is the dead-unit section. A living unit reached through this channel would take
                // real damage outside the roster path's checks, so it is refused rather than settled.
                if (corpse.IsAlive) { _hostRejAlive++; return rejected; }

                // The corpse-explosion state would ARM a delayed bounce explosion in vanilla's dead-unit section, which
                // then fires from Npc.Update — outside ReceiveDamage, so the CG-1a gib mirror never sees it and the
                // client's body would stay forever. Corpse hits never carried it before HR-1b; they still do not.
                // Foul Fate does travel since FFA-2: its burst is mirrored from FoulFateHelper.Explode, and the ally it
                // raises from the runtime-spawn mirror (CompanionSyncManager).
                hit.StateFlags &= unchecked((ushort)~NetHitStateFlags.CorpseBounceExplosion);
                var result = RemoteHitResolver.Resolve(corpse, hit, peerId, req.RequestSeq);
                _hostCorpseHitsSettled++;

                if (Plugin.Cfg.LogCorpseGibSync.Value)
                    NetLogger.Info($"[CorpseGib] host settled peer={peerId} {req.ToCompact()} unit={corpse.name} {result.ToCompact()}");
                return result;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[CorpseGib] SettleClientCorpseHit failed: {ex.GetType().Name}: {ex.Message}");
                return rejected;
            }
        }

        private static bool ConsumePeerBudget(string peerId)
        {
            string key = peerId ?? "";
            float now = Time.realtimeSinceStartup;
            _hostPeerBudget.TryGetValue(key, out var slot);
            if (now - slot.WindowStart >= 1f) slot = (now, 0);
            if (slot.Count >= MaxCorpseHitsPerPeerPerSecond) { _hostPeerBudget[key] = slot; return false; }
            _hostPeerBudget[key] = (slot.WindowStart, slot.Count + 1);
            return true;
        }

        public static string FormatSummary()
            => $"hostGibsSent={_hostGibsSent} clientGibsApplied={_clientGibsApplied} " +
               $"clientGibsNoCorpse={_clientGibsNoCorpse} clientGibsDuplicate={_clientGibsDuplicate} " +
               $"clientCorpseHitsSent={_clientCorpseHitsSent} hostCorpseHitsRecv={_hostCorpseHitsRecv} " +
               $"hostCorpseHitsSettled={_hostCorpseHitsSettled} hostCorpseHitsRateLimited={_hostCorpseHitsRateLimited} " +
               $"rejGone={_hostRejGone} rejType={_hostRejType} rejAlive={_hostRejAlive}";
    }
}
