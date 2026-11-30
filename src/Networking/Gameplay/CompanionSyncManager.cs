using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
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
    /// charmed to the client's stand-in unit, which it then follows.</item>
    /// <item><b>FFA-1</b> (host): <c>FoulFateHelper.SpawnTimedAlly</c> is bracketed (<see cref="FoulFateAllySource"/>);
    /// the corpse it rose from bursts on every end through the CG-1a corpse-gib message; and when a client's shots
    /// raised it, it is charmed to that client's stand-in instead of the host's player.</item>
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
                           _hostSpawnedFallback, _hostRequestsExpired, _foulAlliesRedirected;

        public static string FormatSummary()
            => $"clientRouted={_clientRouted} hostAccepted={_hostRequestsAccepted} hostRejected={_hostRequestsRejected} " +
               $"hostSpawnedForPeer={_hostSpawnedForPeer} hostSpawnedFallback={_hostSpawnedFallback} hostExpired={_hostRequestsExpired} " +
               $"foulAlliesRedirected={_foulAlliesRedirected}";

        /// <summary>Per-level state. The pending requests survive: a request that arrives while the host is still
        /// loading the level the client is already in waits for the host to get there.</summary>
        public static void Reset()
        {
            _foulHitterByCorpse.Clear();
            _pendingFoulCharm.Clear();
            _charmRedirect.Clear();
            _explodingCorpsePeer = null;
        }

        public static void ResetSession()
        {
            Reset();
            _clientCompanions.Clear();
            _ownerRadius.Clear();
            _pendingRequests.Clear();
            _acceptedPerPeerLevel.Clear();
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
        private static readonly Dictionary<string, int> _acceptedPerPeerLevel = new Dictionary<string, int>();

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

                UnitSO? unitSO = new UnitId((ushort)req.UnitIdValue).GetAsset();
                string? reason = null;
                if (unitSO == null) reason = "unknown unit";
                else if (unitSO.unitType.HasFlag(UnitType.Boss)) reason = "boss";
                else if (IsImpossibleCompanion(unitSO.id)) reason = "not a companion";
                else if (_pendingRequests.Count >= MaxPendingRequests) reason = "queue full";

                string levelKey = peerId + "|" + req.ChapterName + ":" + req.LevelIndex + ":" + (req.HasLevelSeed ? req.LevelSeed : 0);
                _acceptedPerPeerLevel.TryGetValue(levelKey, out int already);
                if (reason == null && already >= MaxCompanionsPerPeerPerLevel) reason = "per-level limit";

                if (reason != null)
                {
                    _hostRequestsRejected++;
                    Plugin.Log.Warn($"[Companion] CMP-2 host refused a companion for peer={peerId} {req.ToCompact()}: {reason}");
                    return;
                }

                _acceptedPerPeerLevel[levelKey] = already + 1;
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
        /// player (it then follows the host, but it exists and fights), and one for another level is dropped.</summary>
        public static void Tick()
        {
            if (_pendingRequests.Count == 0) return;
            if (NetGameplaySyncBridge.BossMode != NetMode.Host) { _pendingRequests.Clear(); return; }
            TickPendingRequests();
        }

        private static void TickPendingRequests()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = _pendingRequests.Count - 1; i >= 0; i--)
            {
                var p = _pendingRequests[i];
                bool expired = now >= p.Deadline;
                bool sameLevel = IsHostInLevel(p.Request);
                if (!sameLevel)
                {
                    if (!expired) continue;
                    _pendingRequests.RemoveAt(i);
                    _hostRequestsExpired++;
                    Plugin.Log.Warn($"[Companion] CMP-2 dropped a companion for peer={p.PeerId} {p.Request.ToCompact()}: the host never reached that level");
                    continue;
                }

                Player? standIn = FindStandInPlayer(p.PeerId);
                Player? spawner = standIn;
                if (spawner == null)
                {
                    if (!expired) continue;
                    spawner = GameManager.Instance != null ? GameManager.Instance.PlayerScript : null;
                    if (spawner == null) continue; // the host has no player right now; try again next frame
                }

                _pendingRequests.RemoveAt(i);
                if (!InvokeSpawnCompanion(spawner, new UnitId((ushort)p.Request.UnitIdValue))) continue;
                if (standIn != null) _hostSpawnedForPeer++;
                else
                {
                    _hostSpawnedFallback++;
                    Plugin.Log.Warn($"[Companion] CMP-2 peer={p.PeerId} has no stand-in after {RequestWaitSeconds:F0} s; its companion follows the host");
                }
                if (LogOn) Plugin.Log.Info($"[Companion] CMP-2 host spawned a companion for peer={p.PeerId} {p.Request.ToCompact()} on={(standIn != null ? "stand-in" : "host player")}");
            }
        }

        private static bool IsHostInLevel(NetCompanionSpawnRequest req)
        {
            if (!NetBossEncounterManager.TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) return false;
            if (!string.Equals(chap, req.ChapterName, StringComparison.Ordinal) || lvl != req.LevelIndex) return false;
            if (hasSeed && req.HasLevelSeed && seed != req.LevelSeed) return false;
            return true;
        }

        private static bool IsImpossibleCompanion(UnitId id)
        {
            var list = GameManager.Instance != null ? GameManager.Instance.impossibleCompanions : null;
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
                if (list[i] == id) return true;
            return false;
        }

        /// <summary>The ghost <c>Player</c> standing for this peer on the host.</summary>
        private static Player? FindStandInPlayer(string peerId)
        {
            object? unit;
            lock (RemotePlayerRegistryManager.GhostUnitsByPeer)
                RemotePlayerRegistryManager.GhostUnitsByPeer.TryGetValue(peerId, out unit);
            if (unit is not Component c || c == null) return null;
            var player = c.GetComponent<Player>();
            return player != null ? player : null;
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

        // ================================================================== FFA-1 host: who raised this ally

        // The juggle that raises a Foul Fate ally is counted on the corpse across many hits, from any player, and the
        // ally rises later from Npc.Update. The last Foul Fate hit decides whom it follows: a client's hit is settled
        // inside RemoteHitResolver, which names the client; any other hit is the host's own.
        private static readonly Dictionary<int, string> _foulHitterByCorpse = new Dictionary<int, string>();

        private sealed class PendingFoulCharm { public ushort UnitIdValue; public string PeerId = ""; public float At; }
        private static readonly List<PendingFoulCharm> _pendingFoulCharm = new List<PendingFoulCharm>();
        private const float PendingFoulCharmTtl = 10f;

        // Ally instance id → the stand-in unit its charm points at.
        private static readonly Dictionary<int, Unit> _charmRedirect = new Dictionary<int, Unit>();

        private static string? _explodingCorpsePeer;

        /// <summary>HOST: a Foul Fate hit landed on a dead unit.</summary>
        public static void NoteHostFoulFateHit(Npc corpse)
        {
            if (corpse == null) return;
            if (_foulHitterByCorpse.Count > 512) _foulHitterByCorpse.Clear(); // bodies are collected; never let this grow
            _foulHitterByCorpse[corpse.GetInstanceID()] = RemoteHitResolver.RemotePeerId ?? "";
        }

        /// <summary>HOST: a corpse is about to burst into an ally (GameManager.FoulFateExplode prefix).</summary>
        public static void BeginHostFoulFateExplode(Npc corpse)
        {
            _explodingCorpsePeer = null;
            if (corpse != null && _foulHitterByCorpse.TryGetValue(corpse.GetInstanceID(), out var peer))
            {
                _foulHitterByCorpse.Remove(corpse.GetInstanceID());
                _explodingCorpsePeer = peer;
            }
        }

        public static void EndHostFoulFateExplode() => _explodingCorpsePeer = null;

        /// <summary>HOST: SpawnTimedAlly is starting the ally's spawn. Remembers whom it is for until the unit exists.
        /// </summary>
        public static void NoteHostFoulAllySpawnStarting(UnitId unitId)
        {
            string peer = _explodingCorpsePeer ?? "";
            if (string.IsNullOrEmpty(peer)) return; // the host's own: vanilla's charm is already right
            float now = Time.realtimeSinceStartup;
            _pendingFoulCharm.RemoveAll(e => now - e.At > PendingFoulCharmTtl);
            _pendingFoulCharm.Add(new PendingFoulCharm { UnitIdValue = unitId.value, PeerId = peer, At = now });
        }

        /// <summary>HOST: the ally unit exists (RuntimeSpawnManager.OnUnitSpawned, inside SpawnUnit — before
        /// SpawnTimedAlly's continuation applies the Foul Fate status, whose effect charms it).</summary>
        public static void OnHostFoulAllySpawned(object spawnedUnit, object unitSO)
        {
            try
            {
                if (spawnedUnit is not Unit unit || unit == null || unitSO is not UnitSO so) return;
                float now = Time.realtimeSinceStartup;
                for (int i = 0; i < _pendingFoulCharm.Count; i++)
                {
                    var e = _pendingFoulCharm[i];
                    if (e.UnitIdValue != so.id.value || now - e.At > PendingFoulCharmTtl) continue;
                    _pendingFoulCharm.RemoveAt(i);
                    Unit? standIn = RemoteHitResolver.ResolvePeerUnit(e.PeerId);
                    if (standIn != null)
                    {
                        _charmRedirect[unit.GetInstanceID()] = standIn;
                        _foulAlliesRedirected++;
                        if (LogOn) Plugin.Log.Info($"[Companion] FFA-1 ally {unit.name} was raised by peer={e.PeerId}; it follows that player");
                    }
                    return;
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[Companion] FFA-1 OnHostFoulAllySpawned failed: {ex.GetType().Name}: {ex.Message}"); }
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

        /// <summary>HOST: Npc.ApplyForcedCharmed prefix. Swaps the charm owner of a client-raised ally to that client's
        /// stand-in. Kept for the ally's life, since the effect re-applies the charm.</summary>
        public static void RedirectHostCharm(Npc npc, ref Unit charmingOwner)
        {
            if (_charmRedirect.Count == 0 || npc == null) return;
            if (!_charmRedirect.TryGetValue(npc.GetInstanceID(), out var standIn)) return;
            if (standIn == null) { _charmRedirect.Remove(npc.GetInstanceID()); return; }
            charmingOwner = standIn;
        }
    }
}
