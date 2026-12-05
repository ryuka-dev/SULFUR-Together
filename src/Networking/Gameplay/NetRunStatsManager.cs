using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// Host-authoritative live tracker for the current Run's per-player statistics (RS-1). The Host observes or
    /// computes every one of these events already (client-to-host-star topology — the Host is either the authority
    /// computing the real post-mitigation number, or the relay hub every peer's report passes through), so this
    /// accumulates incrementally during play rather than collecting a snapshot from clients at Run-end time.
    /// All public methods are no-ops on a Client.
    /// </summary>
    internal static class NetRunStatsManager
    {
        private static readonly Dictionary<string, NetRunStats> _live = new Dictionary<string, NetRunStats>();
        // Damage is summed unrounded and rounded once into the int the card shows: a status tick of 0.4 is real damage.
        private static readonly Dictionary<string, (float Dealt, float Taken)> _exact = new Dictionary<string, (float, float)>();
        // Destructibles credited this run, by level and spawn position: a crate both ends break in the same moment is
        // reported by both, and counts once (for whoever's report arrived first).
        private static readonly HashSet<string> _creditedBreaks = new HashSet<string>();

        // Kill attribution: last peer to damage a given entity, keyed by a stable runtime identity (EntityKey).
        private static readonly Dictionary<int, string> _lastDamager = new Dictionary<int, string>();
        // Dedup so a death reached via more than one Harmony hook (e.g. Npc.Die delegating into Unit.Die) never
        // double-counts a kill for the same entity.
        private static readonly HashSet<int> _killedKeys = new HashSet<int>();

        // Two-phase (Pre captures "before" HP, Post reads "after" HP) damage-dealt bookkeeping for hits the Host
        // applies to its OWN local player's targets directly (no client round trip involved).
        private static readonly Dictionary<int, (string PeerId, float BeforeHp)> _pendingHit =
            new Dictionary<int, (string PeerId, float BeforeHp)>();

        // This end's own player's health before the ReceiveDamage in progress (host: recorded; client: reported).
        private static float _localPlayerPendingBeforeHp = -1f;
        private static int _runSeq;

        // RS-8: a player who reconnected gets a new session peer id; its numbers stay on the card of the id it had first
        // in this hosting session (NetSessionManager knows which, by the player's persistent key). Later id → card id.
        // Belongs to the session, not the run.
        private static readonly Dictionary<string, string> _cardOf = new Dictionary<string, string>();

        // RS-8: how many reports a player's end can make count, per kind: shots and destructibles are the player's own
        // word, and so is a client's damage taken. Generous for real play (a fast gun, an explosion through a stack of
        // crates); the point is that a modified client cannot fill its card. The host's own events are not limited.
        private const int BudgetShots = 0, BudgetBreaks = 1, BudgetDamageTaken = 2;
        private static readonly (float Burst, float PerSecond)[] Budgets = { (60f, 30f), (40f, 20f), (60f, 30f) };
        private static readonly Dictionary<(string Card, int Kind), (float Tokens, float At)> _budget =
            new Dictionary<(string, int), (float, float)>();

        public static bool RunActive { get; private set; }

        private static bool IsHost => NetConfig.GetMode() == NetMode.Host;

        /// <summary>Stable per-instance identity for run-stats bookkeeping — Unity's own InstanceID when available,
        /// otherwise a runtime object hash. Deliberately independent of NetGameplayProbeManager's snapshot registry
        /// so this feature never has to reach into (or risk perturbing) that system's internals.</summary>
        public static int EntityKey(object entity)
        {
            if (entity is Object uo && uo != null) return uo.GetInstanceID();
            return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(entity);
        }

        public static void BeginRun()
        {
            if (!IsHost) return;
            if (RunActive) return; // already mid-run — do not reset counters (e.g. a stray non-hub transition inside the same run)
            ClearRun();
            RunActive = true;
            NetLogger.Info("[RunStats] Run begun");
        }

        /// <summary>The session ended. A run still going is dropped: the next session starts its own (the peer ids it
        /// hands out start again from client-1, so carried-over numbers would land on someone else's card).</summary>
        public static void ResetSession()
        {
            if (RunActive) NetLogger.Info("[RunStats] Session ended mid-run; its stats are dropped");
            ClearRun();
            RunActive = false;
            _cardOf.Clear();
        }

        /// <summary>RS-8, host: <paramref name="peerId"/> is the player who had <paramref name="firstPeerId"/> earlier in
        /// this hosting session. Its numbers go on that card from now on, including the ones of the run in progress.</summary>
        public static void ContinuePlayer(string peerId, string firstPeerId)
        {
            if (!IsHost || string.IsNullOrWhiteSpace(peerId) || string.IsNullOrWhiteSpace(firstPeerId)) return;
            if (peerId == firstPeerId) return;
            _cardOf[peerId] = firstPeerId;
        }

        private static string CardId(string peerId) => _cardOf.TryGetValue(peerId, out var card) ? card : peerId;

        /// <summary>RS-8: one more report of <paramref name="kind"/> from this player fits its budget. The host's own
        /// events always do.</summary>
        private static bool WithinBudget(string peerId, int kind)
        {
            if (peerId == NetSessionManager.HostPeerId) return true;
            string card = CardId(peerId);
            float now = Time.realtimeSinceStartup;
            var (burst, perSecond) = Budgets[kind];
            float tokens = _budget.TryGetValue((card, kind), out var b) ? Mathf.Min(burst, b.Tokens + (now - b.At) * perSecond) : burst;
            bool fits = tokens >= 1f;
            _budget[(card, kind)] = (fits ? tokens - 1f : tokens, now);
            return fits;
        }

        private static void ClearRun()
        {
            _live.Clear();
            _exact.Clear();
            _creditedBreaks.Clear();
            _lastDamager.Clear();
            _killedKeys.Clear();
            _pendingHit.Clear();
            _localPlayerPendingBeforeHp = -1f;
            _budget.Clear();
        }

        /// <summary>Builds the final, host-ordered snapshot (by session Slot) for broadcast/display, filling in a
        /// zero-stat entry for any connected peer that never triggered a tracked event, and clears Run state.</summary>
        public static NetRunStatsList FinalizeAndSnapshot()
        {
            if (!IsHost)
            {
                RunActive = false;
                return new NetRunStatsList { RunSeq = 0, Players = new List<NetRunStats>() };
            }

            var sessions = NetGameplaySyncBridge.GetSessionsSnapshot()
                .Where(s => s.State == NetConnectionState.Connected)
                .OrderBy(s => s.Slot)
                .ToList();

            var ordered = new List<NetRunStats>(sessions.Count);
            foreach (var session in sessions)
            {
                var stats = GetOrCreate(session.PeerId).Clone();
                stats.PeerId = session.PeerId; // RS-8: the card may be kept under the id the player had first
                stats.PlayerName = session.PlayerName;
                ordered.Add(stats);
            }

            RunActive = false;
            var result = new NetRunStatsList { RunSeq = ++_runSeq, Players = ordered };
            NetLogger.Info($"[RunStats] Finalized runSeq={result.RunSeq} {ordered.Count} player(s)");
            foreach (var s in ordered) NetLogger.Info($"[RunStats]   {s.ToCompactString()}");

            ClearRun();
            return result;
        }

        private static NetRunStats GetOrCreate(string peerId)
        {
            peerId = CardId(peerId);
            if (!_live.TryGetValue(peerId, out var stats))
            {
                stats = new NetRunStats { PeerId = peerId };
                _live[peerId] = stats;
            }
            return stats;
        }

        public static void RecordShotFired(string peerId)
        {
            if (!IsHost || !RunActive || string.IsNullOrWhiteSpace(peerId)) return;
            if (!WithinBudget(peerId, BudgetShots)) return;
            GetOrCreate(peerId).ShotsFired++;
        }

        /// <param name="breakKey">The breakable's identity in this run (level + spawn position), so two reports of the
        /// same break count once.</param>
        public static void RecordDestructibleDestroyed(string peerId, string breakKey)
        {
            if (!IsHost || !RunActive || string.IsNullOrWhiteSpace(peerId)) return;
            if (_creditedBreaks.Contains(breakKey) || !WithinBudget(peerId, BudgetBreaks)) return;
            _creditedBreaks.Add(breakKey);
            GetOrCreate(peerId).DestructiblesDestroyed++;
        }

        public static void RecordDowned(string peerId)
        {
            if (!IsHost || !RunActive || string.IsNullOrWhiteSpace(peerId)) return;
            GetOrCreate(peerId).TimesDowned++;
        }

        public static void RecordRescue(string rescuerPeerId)
        {
            if (!IsHost || !RunActive || string.IsNullOrWhiteSpace(rescuerPeerId)) return;
            GetOrCreate(rescuerPeerId).Rescues++;
        }

        /// <summary>Damage a player's own unit took. A client reports its own (<paramref name="actualAmount"/> comes off
        /// the wire), so it is checked like any hit input.</summary>
        public static void RecordDamageTaken(string peerId, float actualAmount)
        {
            if (!IsHost || !RunActive || string.IsNullOrWhiteSpace(peerId)) return;
            if (!RemoteHitResolver.IsFinite(actualAmount) || actualAmount <= 0f) return;
            actualAmount = Mathf.Min(actualAmount, RemoteHitResolver.MaxHitDamage);
            if (!WithinBudget(peerId, BudgetDamageTaken)) return;
            var stats = GetOrCreate(peerId);
            string card = CardId(peerId);
            _exact.TryGetValue(card, out var e);
            e.Taken += actualAmount;
            _exact[card] = e;
            stats.DamageTaken = Mathf.RoundToInt(e.Taken);
        }

        /// <summary>Record a fully-known damage-dealt delta (e.g. a boss hit, where before/after HP are already read
        /// within a single call) and note the peer as the entity's last damager for kill attribution.</summary>
        public static void RecordDamageDealtDelta(string peerId, int entityKey, float delta)
        {
            if (!IsHost || !RunActive || string.IsNullOrWhiteSpace(peerId)) return;
            if (!RemoteHitResolver.IsFinite(delta) || delta <= 0f) return;
            var stats = GetOrCreate(peerId);
            string card = CardId(peerId);
            _exact.TryGetValue(card, out var e);
            e.Dealt += delta;
            _exact[card] = e;
            stats.DamageDealt = Mathf.RoundToInt(e.Dealt);
            _lastDamager[entityKey] = peerId;
        }

        /// <summary>Pre-phase half of a two-phase hit the host's game settles by itself (not a client's request): cache
        /// the pre-damage HP so the Post-phase can compute the real, post-mitigation delta. A nested ReceiveDamage on
        /// the same unit (a Crusader proc inside the hit) keeps the outer entry: the inner Post then records the whole
        /// drop and the outer Post finds nothing left, instead of the inner call discarding the outer hit.</summary>
        public static void NotePendingLocalHit(int entityKey, string peerId, float beforeHp)
        {
            if (!IsHost || !RunActive || string.IsNullOrWhiteSpace(peerId)) return;
            if (_pendingHit.ContainsKey(entityKey)) return;
            _pendingHit[entityKey] = (peerId, beforeHp);
        }

        /// <summary>HOST: whose damage <paramref name="source"/> is, for damage the host's game deals by itself — the
        /// host player's own hit, its summons' hits, and a status tick, which carries the status's applier as its source
        /// unit (the host's player, or the stand-in of the client whose status ST-1 applied here). A client's hit being
        /// settled is not one: the settlement records it. False when it is nobody's (environment, enemies).</summary>
        public static bool TryGetHostSideDamagePeer(object? source, string hostPeerId, out string peerId)
        {
            peerId = "";
            if (!IsHost || !RunActive) return false;
            if (!(source is PerfectRandom.Sulfur.Core.Units.DamageSourceData sd)) return false;
            if (RemoteHitResolver.IsResolving) return false;
            var unit = sd.sourceUnit;
            // HR-13: a player's summon (alive or already destroyed, so before the Unity null check) counts for that player.
            if (SummonSyncManager.TryGetOwnerPeer(unit, out string? summoner)) { peerId = summoner ?? hostPeerId; return true; }
            // A client's stand-in is a player unit too (isPlayer is set on it, and an explosion or a proc copies it), so
            // whose stand-in it is comes before isPlayer.
            if (unit != null)
            {
                lock (RemotePlayerRegistryManager.GhostUnitsByPeer)
                    foreach (var kv in RemotePlayerRegistryManager.GhostUnitsByPeer)
                        if (ReferenceEquals(kv.Value, unit)) { peerId = kv.Key; return true; }
            }
            if (sd.isPlayer) { peerId = hostPeerId; return true; }
            if (unit == null) return false;
            try
            {
                var gm = PerfectRandom.Sulfur.Core.GameManager.Instance;
                if (gm != null && ReferenceEquals(unit, gm.PlayerUnit)) { peerId = hostPeerId; return true; }
            }
            catch { }
            return false;
        }

        /// <summary>Post-phase half of a two-phase local hit: read the real post-damage HP, compute the delta, and
        /// record it exactly like a fully-known delta.</summary>
        public static void ResolvePendingLocalHit(int entityKey, float afterHp)
        {
            if (!IsHost || !_pendingHit.TryGetValue(entityKey, out var pending)) return;
            _pendingHit.Remove(entityKey);
            RecordDamageDealtDelta(pending.PeerId, entityKey, pending.BeforeHp - afterHp);
        }

        // ---- this end's own player taking damage (host: recorded here; client: reported to the host) ----
        // Every ReceiveDamage on the local player is measured the same way on both ends, whatever dealt it — the host's
        // forwarded enemy hit, a local explosion, a fall, a hazard. A client used to report only the host-forwarded hits.

        public static void NoteLocalPlayerBeforeHp(float beforeHp)
        {
            if (IsHost ? !RunActive : NetConfig.GetMode() != NetMode.Client) return;
            _localPlayerPendingBeforeHp = beforeHp;
        }

        public static void ResolveLocalPlayerDamageTaken(float afterHp)
        {
            if (_localPlayerPendingBeforeHp < 0f) return;
            float before = _localPlayerPendingBeforeHp;
            _localPlayerPendingBeforeHp = -1f;
            RecordLocalPlayerDamageTaken(before - afterHp);
        }

        /// <summary>Called when a lethal hit on this end's own player is converted into the co-op "downed" state
        /// instead of a real death. By the time Unit.ReceiveDamage's postfix runs, the downed-state stabilization
        /// has already healed the unit back up (it runs synchronously inside the same native call, via the nested
        /// Unit.Die intercept), so the postfix's "after HP" no longer reflects the real lethal delta. Treat the
        /// pending pre-hit HP itself as the damage taken and clear it so the postfix's later resolve is a no-op.</summary>
        public static void ResolveLocalPlayerDowned()
        {
            if (_localPlayerPendingBeforeHp < 0f) return;
            float before = _localPlayerPendingBeforeHp;
            _localPlayerPendingBeforeHp = -1f;
            RecordLocalPlayerDamageTaken(before);
        }

        /// <summary>Damage this end's player took outside ReceiveDamage (a client's raw health write of a host hit).</summary>
        public static void RecordLocalPlayerDamageTaken(float amount)
        {
            if (!RemoteHitResolver.IsFinite(amount) || amount <= 0f) return;
            if (IsHost) RecordDamageTaken("host", amount);
            else if (NetConfig.GetMode() == NetMode.Client) NetPlayerLifeManager.ReportActualDamageTakenToHost(amount);
        }

        /// <summary>Attribute a kill to whoever last damaged this entity, deduped per entity. RS-8: with nothing recorded,
        /// the game's own record of the unit's last damage decides (<c>Unit.lastDamageDataRecieved</c>, read like any
        /// damage the host's game deals); a kill that is nobody's (a fall, an enemy's explosion, infighting) counts for
        /// no one. It used to count for the host.</summary>
        /// <param name="killerPeerId">HR-1: the peer whose hit the host is settling when the death happens inside that
        /// settlement (<c>RemoteHitResolver.RemotePeerId</c>). The death runs inside the game's ReceiveDamage, before the
        /// settlement records the damage, so <c>_lastDamager</c> would still name whoever hit the unit before.</param>
        public static void RecordKill(int entityKey, object? unit, string hostPeerId, string? killerPeerId = null)
        {
            if (!IsHost || !RunActive) return;
            if (!_killedKeys.Add(entityKey)) return; // already attributed (e.g. Npc.Die + Unit.Die both firing)

            // The host's own lethal hit is still pending here: the game calls Die inside ReceiveDamage, before the
            // postfix that records the hit, so _lastDamager would still name whoever hit the unit before.
            string peerId = !string.IsNullOrWhiteSpace(killerPeerId) ? killerPeerId!
                          : _pendingHit.TryGetValue(entityKey, out var pending) ? pending.PeerId
                          : _lastDamager.TryGetValue(entityKey, out var lastDamager) ? lastDamager
                          : LastDamageSourcePeer(unit, hostPeerId);
            _lastDamager.Remove(entityKey);
            if (string.IsNullOrWhiteSpace(peerId)) return;
            GetOrCreate(peerId).Kills++;
        }

        private static string? LastDamageSourcePeer(object? unit, string hostPeerId)
        {
            try
            {
                if (unit is PerfectRandom.Sulfur.Core.Units.Unit u && u != null
                    && TryGetHostSideDamagePeer(u.lastDamageDataRecieved, hostPeerId, out string peerId))
                    return peerId;
            }
            catch { }
            return null;
        }
    }
}
