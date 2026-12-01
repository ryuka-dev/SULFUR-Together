using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Utilities;
using SULFURTogether.Networking.Gameplay.Boss;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// Allies a player summons: the Dark Lamp's companions (CMP-1/2) and the Foul Fate scroll's risen corpses (FFA-1/2).
    ///
    /// <para><b>The model.</b> An ally is a unit that fights, and every fighting unit is the host's: a client's enemies
    /// are puppets the host drives, so an ally that exists on one client only hits nothing and is seen by nobody, and one
    /// the host spawned for itself was never sent anywhere. Both kinds are therefore spawned on the host, by the game's
    /// own call, and reach every end through the runtime-spawn mirror (<see cref="RuntimeSpawnManager"/>), which already
    /// binds a host spawn to a puppet on each client. What the summoning player decides stays theirs: which companion the
    /// lamp picks comes from that player's own progress, and travels in the request.</para>
    ///
    /// <list type="bullet">
    /// <item><b>CMP-1</b> (host): <c>Player.SpawnCompanion</c> is bracketed so its spawn is classified
    /// <see cref="PlayerCompanionSource"/> and mirrored. That covers the host's own lamp and every companion the host
    /// spawns for a client.</item>
    /// <item><b>CMP-2</b> (client → host): the client's own <c>Player.SpawnCompanion</c> is replaced by a
    /// <see cref="NetCompanionSpawnRequest"/>. The host runs the same vanilla method on that client's stand-in player
    /// (the ghost <c>Player</c> in <c>GameManager.Players</c>), so the companion is placed beside the client and is
    /// charmed to the client's stand-in unit, which it then follows. The host only spawns units a lamp can produce,
    /// and when the stand-in is rebuilt (the client went down, went stale, or the host reloaded) the companions charmed
    /// to the old one are charmed to the new one.</item>
    /// <item><b>FFA-1</b> (host): <c>FoulFateHelper.SpawnTimedAlly</c> is bracketed (<see cref="FoulFateAllySource"/>),
    /// and the corpse it rose from bursts on every end through the CG-1a corpse-gib message. A Foul Fate ally carries no
    /// Charmed status, so in vanilla it follows nobody; whose shots raised it does not matter.</item>
    /// <item><b>FFA-2</b> (client → host): a Foul Fate hit on a body the host owns is forwarded like the CG-1b shatter
    /// hits (<see cref="CorpseGibSyncManager.TryForwardClientCorpseHit"/>), so the juggle count lives on the host
    /// corpse that will rise.</item>
    /// </list>
    /// </summary>
    internal static class CompanionSyncManager
    {
        public const string PlayerCompanionSource = "PlayerCompanion";
        public const string FoulFateAllySource    = "FoulFateAlly";

        private static bool LogOn { get { try { return Plugin.Cfg.LogRuntimeSpawnSync.Value; } catch { return false; } } }

        // ------------------------------------------------------------------ host brackets (RuntimeSpawnManager.ClassifyOwner)

        /// <summary>HOST: &gt;0 while inside <c>Player.SpawnCompanion</c>. The method is async void and calls
        /// <c>SpawnUnitAsync</c> before its first await, so the depth is set exactly when the spawn's owner is noted.
        /// </summary>
        internal static int HostPlayerCompanionDepth;

        /// <summary>HOST: &gt;0 while inside <c>FoulFateHelper.SpawnTimedAlly</c> (async void, same shape).</summary>
        internal static int HostFoulFateAllyDepth;

        // ------------------------------------------------------------------ counters (diagnostics only)

        private static int _clientRouted, _hostRequestsAccepted, _hostRequestsRejected, _hostSpawnedForPeer,
                           _hostSpawnedFallback, _hostRequestsExpired, _hostCompanionsRepointed;

        public static string FormatSummary()
            => $"clientRouted={_clientRouted} hostAccepted={_hostRequestsAccepted} hostRejected={_hostRequestsRejected} " +
               $"hostSpawnedForPeer={_hostSpawnedForPeer} hostSpawnedFallback={_hostSpawnedFallback} hostExpired={_hostRequestsExpired} " +
               $"hostRepointed={_hostCompanionsRepointed}";

        /// <summary>Nothing here is per level: a request that arrives while the host is still loading the level the
        /// client is already in waits for the host to get there, and companions of a level that ended are destroyed
        /// objects, pruned as they are met.</summary>
        public static void ResetSession()
        {
            _clientCompanions.Clear();
            _ownerRadius.Clear();
            _pendingRequests.Clear();
            _spawnedPerPeerLevel.Clear();
            _hostCompanions.Clear();
            _peerByStandIn.Clear();
            _nextRepointAt = 0f;
            HostPlayerCompanionDepth = 0;
            HostFoulFateAllyDepth = 0;
        }

        // ================================================================== CMP-2 client side

        /// <summary>
        /// CLIENT: the local player's <c>SpawnCompanion</c> is about to run. Returns true when the spawn was sent to the
        /// host and the local one must not run. False leaves vanilla alone: not a linked client, not the local player,
        /// or no level context to address the request with (a companion this end alone has beats none at all).
        /// </summary>
        public static bool TryRouteClientCompanion(Player player, UnitId unitId)
        {
            try
            {
                if (NetGameplaySyncBridge.BossMode != NetMode.Client || !NetLinkState.ClientLinked) return false;
                var gm = GameManager.Instance;
                if (gm == null || player == null || !ReferenceEquals(player, gm.PlayerScript)) return false;
                if (!unitId.IsValid) return false;
                if (!NetBossEncounterManager.TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) return false;

                var req = new NetCompanionSpawnRequest
                {
                    UnitIdValue = unitId.value, ChapterName = chap, LevelIndex = lvl, HasLevelSeed = hasSeed, LevelSeed = seed,
                };
                NetGameplaySyncBridge.SendCompanionSpawnRequest(req);
                _clientRouted++;
                if (LogOn) Plugin.Log.Info($"[Companion] CMP-2 client asked the host for a companion {req.ToCompact()}");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[Companion] CMP-2 route failed, spawning locally: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // ================================================================== CMP-2 host side

        private sealed class PendingRequest
        {
            public string PeerId = "";
            public NetCompanionSpawnRequest Request = null!;
            public float Deadline;
        }

        private static readonly List<PendingRequest> _pendingRequests = new List<PendingRequest>();

        // Companions spawned per (peer, host level). Keyed on the host's own level at the spawn, so a client cannot reset
        // its count by naming another level in its requests.
        private static readonly Dictionary<string, int> _spawnedPerPeerLevel = new Dictionary<string, int>();

        /// <summary>How long a request waits for the host to reach the client's level and for the client's stand-in to
        /// exist. A client summons as soon as its level is scanned, which can be before either.</summary>
        private const float RequestWaitSeconds = 20f;

        /// <summary>Upper bound per client per level. The lamp's value decodes to tens of dogs plus up to nine others
        /// (<c>Player.SpawnCompanionRoutine</c>); anything far past that is not a lamp.</summary>
        private const int MaxCompanionsPerPeerPerLevel = 24;

        private const int MaxPendingRequests = 64;

        public static void HostHandleRequest(string peerId, NetCompanionSpawnRequest req)
        {
            try
            {
                if (NetGameplaySyncBridge.BossMode != NetMode.Host || req == null || string.IsNullOrEmpty(peerId)) return;

                string? reason = null;
                if (!IsLampCompanion(req.UnitIdValue)) reason = "not a unit the lamp can summon";
                else if (_pendingRequests.Count >= MaxPendingRequests) reason = "queue full";
                else if (CountPending(peerId) >= MaxCompanionsPerPeerPerLevel) reason = "too many waiting";

                if (reason != null)
                {
                    _hostRequestsRejected++;
                    Plugin.Log.Warn($"[Companion] CMP-2 host refused a companion for peer={peerId} {req.ToCompact()}: {reason}");
                    return;
                }

                _hostRequestsAccepted++;
                _pendingRequests.Add(new PendingRequest
                {
                    PeerId = peerId, Request = req, Deadline = Time.realtimeSinceStartup + RequestWaitSeconds,
                });
                TickPendingRequests();
            }
            catch (Exception ex) { Plugin.Log.Warn($"[Companion] CMP-2 HostHandleRequest failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST: called every frame. Spawns each pending request once the host is in the requester's level and
        /// the requester's stand-in exists; past the wait, a request in the right level is spawned on the host's own
        /// player (it then follows the host, but it exists and fights), and one for another level is dropped. Also keeps
        /// clients' companions charmed to their current stand-ins.</summary>
        public static void Tick()
        {
            if (NetGameplaySyncBridge.BossMode != NetMode.Host)
            {
                _pendingRequests.Clear();
                return;
            }
            if (_pendingRequests.Count > 0) TickPendingRequests();
            if (_hostCompanions.Count > 0) TickRepoint();
        }

        private static void TickPendingRequests()
        {
            // Nothing is spawned while the host is loading: the level being built is not yet the one the run context
            // names, and a unit placed now lands in the level being torn down. Requests keep waiting, unexpired.
            if (!IsHostLevelLive()) return;

            float now = Time.realtimeSinceStartup;
            for (int i = _pendingRequests.Count - 1; i >= 0; i--)
            {
                var p = _pendingRequests[i];
                bool expired = now >= p.Deadline;
                if (!IsHostInLevel(p.Request, out string hostLevelKey))
                {
                    if (!expired) continue;
                    _pendingRequests.RemoveAt(i);
                    _hostRequestsExpired++;
                    Plugin.Log.Warn($"[Companion] CMP-2 dropped a companion for peer={p.PeerId} {p.Request.ToCompact()}: the host never reached that level");
                    continue;
                }

                Unit? standInUnit = FindStandIn(p.PeerId, out Player? standIn);
                Player? spawner = standIn;
                if (spawner == null)
                {
                    if (!expired) continue;
                    spawner = GameManager.Instance != null ? GameManager.Instance.PlayerScript : null;
                    if (spawner == null) continue; // the host has no player right now; try again next frame
                }

                _pendingRequests.RemoveAt(i);
                string countKey = p.PeerId + "|" + hostLevelKey;
                _spawnedPerPeerLevel.TryGetValue(countKey, out int already);
                if (already >= MaxCompanionsPerPeerPerLevel)
                {
                    _hostRequestsRejected++;
                    Plugin.Log.Warn($"[Companion] CMP-2 host refused a companion for peer={p.PeerId} {p.Request.ToCompact()}: per-level limit");
                    continue;
                }

                if (!InvokeSpawnCompanion(spawner, new UnitId((ushort)p.Request.UnitIdValue))) continue;
                if (_spawnedPerPeerLevel.Count > 256) _spawnedPerPeerLevel.Clear(); // old levels; never let this grow
                _spawnedPerPeerLevel[countKey] = already + 1;
                if (standInUnit != null)
                {
                    _hostSpawnedForPeer++;
                    NoteStandIn(standInUnit, p.PeerId);
                }
                else
                {
                    _hostSpawnedFallback++;
                    Plugin.Log.Warn($"[Companion] CMP-2 peer={p.PeerId} has no stand-in after {RequestWaitSeconds:F0} s; its companion follows the host");
                }
                if (LogOn) Plugin.Log.Info($"[Companion] CMP-2 host spawned a companion for peer={p.PeerId} {p.Request.ToCompact()} on={(standIn != null ? "stand-in" : "host player")}");
            }
        }

        private static int CountPending(string peerId)
        {
            int n = 0;
            for (int i = 0; i < _pendingRequests.Count; i++)
                if (string.Equals(_pendingRequests[i].PeerId, peerId, StringComparison.Ordinal)) n++;
            return n;
        }

        private static bool IsHostLevelLive()
        {
            var gm = GameManager.Instance;
            if (gm == null) return false;
            var state = gm.gameState;
            return state != GameState.Loading && state != GameState.Uninitialized;
        }

        /// <summary>Whether the host stands in the level the request names; the seed must agree as well, present or
        /// absent on both. <paramref name="hostLevelKey"/> is the host's own level, for counting.</summary>
        private static bool IsHostInLevel(NetCompanionSpawnRequest req, out string hostLevelKey)
        {
            hostLevelKey = "";
            if (!NetBossEncounterManager.TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) return false;
            if (!string.Equals(chap, req.ChapterName, StringComparison.Ordinal) || lvl != req.LevelIndex) return false;
            if (hasSeed != req.HasLevelSeed || (hasSeed && seed != req.LevelSeed)) return false;
            hostLevelKey = chap + ":" + lvl + ":" + (hasSeed ? seed : 0);
            return true;
        }

        // ------------------------------------------------------------------ what a lamp can summon

        // The units Player.SpawnCompanionRoutine draws from: Black Guild Dogs, and the enemies of the environments the
        // player has reached, less GameManager.impossibleCompanions. A client's progress is its own, so the host accepts
        // the enemies of every environment rather than of the ones it has reached itself.
        private static HashSet<ushort>? _lampCompanions;

        private static bool IsLampCompanion(int unitIdValue)
        {
            if (unitIdValue <= 0 || unitIdValue > ushort.MaxValue) return false;
            var set = _lampCompanions ??= BuildLampCompanions();
            if (set == null) return false;
            return set.Contains((ushort)unitIdValue);
        }

        private static HashSet<ushort>? BuildLampCompanions()
        {
            var gm = GameManager.Instance;
            var environments = gm != null ? gm.environmentsInOrder : null;
            if (gm == null || environments == null) return null; // not cached; asked again next request

            var set = new HashSet<ushort> { UnitIds.BlackGuildDog.value };
            foreach (WorldEnvironmentIds env in Enum.GetValues(typeof(WorldEnvironmentIds)))
            {
                UnitId[]? enemies = environments.GetMetadata(env).availableEnemiesReadOnly;
                if (enemies == null) continue;
                for (int i = 0; i < enemies.Length; i++) set.Add(enemies[i].value);
            }
            var impossible = gm.impossibleCompanions;
            if (impossible != null)
                for (int i = 0; i < impossible.Count; i++) set.Remove(impossible[i].value);
            // Belt and braces: a boss among an environment's enemies would never be a companion.
            set.RemoveWhere(v =>
            {
                UnitSO? so = new UnitId(v).GetAsset();
                return so == null || so.unitType.HasFlag(UnitType.Boss);
            });
            Plugin.Log.Info($"[Companion] CMP-2 a lamp can summon {set.Count} kinds of unit");
            return set;
        }

        // ------------------------------------------------------------------ stand-ins

        /// <summary>The ghost unit standing for this peer on the host, and the ghost <c>Player</c> on it.</summary>
        private static Unit? FindStandIn(string peerId, out Player? player)
        {
            player = null;
            object? ghost;
            lock (RemotePlayerRegistryManager.GhostUnitsByPeer)
                RemotePlayerRegistryManager.GhostUnitsByPeer.TryGetValue(peerId, out ghost);
            if (ghost is not Unit unit || unit == null) return null;
            var p = unit.GetComponent<Player>();
            if (p == null) return null;
            player = p;
            return unit;
        }

        // ------------------------------------------------------------------ keep following a rebuilt stand-in

        // The follow step reads whoever applied the companion's Charmed status. A stand-in is destroyed and built anew
        // when its client goes down, goes stale, or the host loads, and a companion charmed to the old one stands
        // still. So every stand-in a companion was charmed to is remembered, and a companion whose charmer is gone is
        // charmed to that peer's current stand-in the same way Player.SpawnCompanion did it. Remembered by reference:
        // a destroyed object's GetInstanceID() is 0 on this engine (it reads through the native object), and Unity's
        // Equals calls every destroyed object equal.
        private static readonly List<Unit> _hostCompanions = new List<Unit>();
        private static readonly Dictionary<Unit, string> _peerByStandIn = new Dictionary<Unit, string>(ByReference.Instance);
        private static float _nextRepointAt;
        private const float RepointInterval = 0.5f;
        private const float CharmForever = 1E+13f; // the value Player.SpawnCompanion sets

        private static void NoteStandIn(Unit standIn, string peerId)
        {
            if (_peerByStandIn.Count > 256) _peerByStandIn.Clear(); // a few per client per level; never let this grow
            _peerByStandIn[standIn] = peerId;
        }

        private sealed class ByReference : IEqualityComparer<Unit>
        {
            public static readonly ByReference Instance = new ByReference();
            public bool Equals(Unit? x, Unit? y) => ReferenceEquals(x, y);
            public int GetHashCode(Unit obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        /// <summary>HOST: a lamp companion was spawned (RuntimeSpawnManager.OnUnitSpawned). The host's own companions are
        /// listed too; their charmer is the host's player, which is never a remembered stand-in.</summary>
        public static void OnHostCompanionSpawned(object spawnedUnit)
        {
            if (spawnedUnit is not Unit unit || unit == null) return;
            if (_hostCompanions.Count > 128) _hostCompanions.RemoveAll(u => u == null);
            _hostCompanions.Add(unit);
        }

        private static void TickRepoint()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextRepointAt) return;
            _nextRepointAt = now + RepointInterval;
            if (!IsHostLevelLive()) return;

            for (int i = _hostCompanions.Count - 1; i >= 0; i--)
            {
                Unit companion = _hostCompanions[i];
                if (companion == null || companion.UnitState == UnitState.Dead) { _hostCompanions.RemoveAt(i); continue; }
                if (!companion.TryGetUnitThatAppliedStatus(EntityAttributes.NegativeEffect_Charmed, out Unit charmer)) continue;
                if (charmer != null || ReferenceEquals(charmer, null)) continue; // charmer alive, or never set
                if (!_peerByStandIn.TryGetValue(charmer, out string peerId)) continue;

                Unit? standIn = FindStandIn(peerId, out _);
                if (standIn == null) continue; // the client's stand-in is not back yet
                try
                {
                    companion.RegisterAppliedStatus(EntityAttributes.NegativeEffect_Charmed, standIn);
                    companion.Stats.SetStatus(EntityAttributes.NegativeEffect_Charmed, CharmForever);
                    NoteStandIn(standIn, peerId);
                    _hostCompanionsRepointed++;
                    if (LogOn) Plugin.Log.Info($"[Companion] CMP-2 {companion.name} follows peer={peerId}'s rebuilt stand-in");
                }
                catch (Exception ex) { Plugin.Log.Warn($"[Companion] CMP-2 re-charming {companion.name} failed: {ex.GetType().Name}: {ex.Message}"); }
            }
        }

        private static MethodInfo? _spawnCompanion; // Player.SpawnCompanion(UnitId) : void (private, async void)
        private static bool _spawnCompanionResolved;

        private static bool InvokeSpawnCompanion(Player player, UnitId unitId)
        {
            if (!_spawnCompanionResolved)
            {
                _spawnCompanionResolved = true;
                _spawnCompanion = AccessTools.Method(typeof(Player), "SpawnCompanion", new[] { typeof(UnitId) });
                if (_spawnCompanion == null) Plugin.Log.Warn("[Companion] Player.SpawnCompanion(UnitId) not found; a client's companion cannot be spawned");
            }
            if (_spawnCompanion == null) return false;
            try
            {
                _spawnCompanion.Invoke(player, new object[] { unitId });
                return true;
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                Plugin.Log.Warn($"[Companion] SpawnCompanion threw: {inner.GetType().Name}: {inner.Message}");
                return false;
            }
        }

        // ================================================================== client presentation of mirrored allies

        // Mirrored lamp companions on this client. Destroyed ones compare equal to null and are pruned; not cleared per
        // level, because the per-level reset can run after a mirror for the new level has already arrived.
        private static readonly HashSet<Npc> _clientCompanions = new HashSet<Npc>();

        /// <summary>CLIENT: whether this NPC is a mirrored lamp companion, which the game keeps out of its alive list.
        /// </summary>
        public static bool IsClientCompanion(Npc npc) => npc != null && _clientCompanions.Contains(npc);

        /// <summary>CLIENT: a mirrored companion. The puppet carries position, animation and health, not the charm, so
        /// the vanilla charmed look (heart, allied faction) is applied here; its AI is the host's, so who it is charmed
        /// to on this end only decides how it reads. The game takes a lamp companion out of the alive-enemy list, and
        /// so does this.</summary>
        public static void ApplyClientCompanionPresentation(object unit)
        {
            try
            {
                if (unit is not Npc npc || npc == null) return;
                var gm = GameManager.Instance;
                Unit? self = gm != null ? gm.PlayerUnit : null;
                if (self != null) npc.ApplyForcedCharmed(self, applyHeartSymbol: true);
                if (gm != null) gm.aliveNpcs.Remove(npc);
                // A mirror often arrives while this end is still loading the level, and the level's last loading step
                // lists every NPC as alive again; NetGameplayProbeManager.TickAliveNpcList takes it out once more.
                if (_clientCompanions.Count > 64) _clientCompanions.RemoveWhere(c => c == null);
                _clientCompanions.Add(npc);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[Companion] CMP-1 companion presentation failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT: a mirrored Foul Fate ally. Vanilla marks it a foul ally (so its own corpse can't be juggled
        /// again), charms it without a heart and lights the fate-soul shader; the status edge from ST-2 may do the same
        /// a moment later, which is harmless.</summary>
        public static void ApplyClientFoulAllyPresentation(object unit)
        {
            try
            {
                if (unit is not Npc npc || npc == null) return;
                npc.isFoulAlly = true;
                var gm = GameManager.Instance;
                Unit? self = gm != null ? gm.PlayerUnit : null;
                if (self != null) npc.ApplyForcedCharmed(self, applyHeartSymbol: false);
                npc.SetMaterialFloat("_Fate_Soul_Value", 1f);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[Companion] FFA-1 ally presentation failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // Stand-in capsule radius by unit instance id. Read once per stand-in, since the follow step runs every frame.
        private static readonly Dictionary<int, float> _ownerRadius = new Dictionary<int, float>();
        private const float DefaultOwnerRadius = 0.4f;

        /// <summary>
        /// Vanilla <c>Npc.MoveTowardsCharmOwner</c>, for an owner with no <c>Unit.capsuleCollider</c> (a client's
        /// stand-in): keep a 2 m gap from the owner, and walk back once more than 4 m past it. Same arithmetic, with the
        /// owner's radius read from the capsule its object carries.
        /// </summary>
        public static void MoveTowardsCapsulelessOwner(Npc npc, Unit owner)
        {
            if (npc == null || owner == null) return;
            var agent = npc.AiAgent;
            if (agent == null) return;

            int id = owner.GetInstanceID();
            if (!_ownerRadius.TryGetValue(id, out float ownerRadius))
            {
                var capsule = owner.GetComponent<CapsuleCollider>();
                ownerRadius = capsule != null ? capsule.radius : DefaultOwnerRadius;
                if (_ownerRadius.Count > 64) _ownerRadius.Clear();
                _ownerRadius[id] = ownerRadius;
            }
            float selfRadius = npc.capsuleCollider != null ? npc.capsuleCollider.radius : DefaultOwnerRadius;

            Vector3 ownerPos = owner.transform.position;
            Vector3 toOwner = ownerPos - npc.transform.position;
            toOwner.y = 0f;
            float distance = toOwner.magnitude;
            float near = ownerRadius + selfRadius + 2f;
            float far = near + 4f;
            if (distance < near)      agent.SetDestination(ownerPos - toOwner.normalized * near);
            else if (distance > far)  agent.SetDestination(ownerPos + toOwner.normalized * near);
        }
    }
}
