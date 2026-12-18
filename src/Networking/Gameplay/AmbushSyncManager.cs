using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.LevelGeneration;
using PerfectRandom.Sulfur.Core.Units;
using Sonity;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// GU111-9: enemy ambush spawners (<c>EnemyAmbushSpawner</c>, new in game 1.1) are the host's.
    ///
    /// <para>The level generator preloads each spawner's ambushers: spawned, switched off, kept out of the NPC lists and
    /// held in the spawner's list. A spawner is set off by the local player only (<c>SetIsSpawning</c>, from its own
    /// <c>Update</c> for the proximity / enter / exit / timed kinds, or from the entrance door trigger for a locked
    /// room), and then releases the units one by one from the end of that list (<c>SpawnEnemyNEW</c>: switch on, add to
    /// the NPC lists, jump out). Each end therefore ran its own ambushes for its own player only.</para>
    ///
    /// <para>Here, as for TS-2 trigger spawns:</para>
    /// <list type="bullet">
    /// <item><b>Trigger.</b> A linked client never sets a spawner off. Its blocked <c>SetIsSpawning</c> asks the host
    /// (<see cref="NetClientAmbushTrip"/>). A request the host has not answered is asked again from the client tick, with
    /// a growing interval (2, 4, 8, then every 10 s), while the player is still near the spawner, until the host reports
    /// anything for that spawner. The host checks the request and sets off its own spawner the vanilla way: a locked room
    /// fires the whole entrance trigger event (the door slams on the host too, as for its own player); any other kind
    /// calls <c>SetIsSpawning</c>, a timed one without waiting out the host's own countdown. The spawner is switched on
    /// once so its <c>Update</c> runs the release while the host player is elsewhere; vanilla never switches off a
    /// spawner that is spawning and switches it off itself when it is done. The client stops asking once the host
    /// reports the spawner running its release or done (a trip event with <see cref="NetHostAmbushEvent.FlagRunning"/>,
    /// or a release): a spawner set off on the host but switched off there (a locked room's trigger sets off every
    /// spawner of the room; only a player in it switches them on) is not an answer, and a request for it switches it on
    /// when the requester's stand-in is there. The host's own player sets spawners off exactly
    /// as in single player.</item>
    /// <item><b>Release.</b> The host's real release is the event (<c>SpawnEnemyNEW</c> prefix / postfix, and the first
    /// step of the door coroutine). Each one is sent (<see cref="NetHostAmbushEvent"/>); the client switches on its own
    /// copy of the same unit, the one at the same place in the spawner's generated list, binds it to the host unit when
    /// the roster paired them differently, and plays the vanilla presentation. The copy is a puppet: no AI start and no
    /// jump here, the host's snapshots and animator states move it. Each release's place in the list is recorded on any
    /// end, in a session or not, so a client that arrives later gets it even for releases made before hosting.</item>
    /// <item><b>State, not history.</b> Which units the host released is kept for the level and applied whenever the
    /// copy is found (on the event, when the copy is bound, on a late arrival's catch-up, when the client links
    /// again). A copy that is switched on already is left alone.</item>
    /// </list>
    ///
    /// <para>Out of scope: the debug chapter's playground door (spawns fresh units; vanilla on each end). The entrance
    /// door slam of a locked room stays per end (DB-1 keeps trap doors per end; sending it would lock a player who is
    /// still outside out of the room): any end whose own player did not cross the trigger keeps its door open — every
    /// client when the host or another client set the room off, also with two players.</para>
    /// </summary>
    internal static class AmbushSyncManager
    {
        private const float KeyMatchRadius = 1f;      // spawners come from the same seed; positions agree exactly
        private const float FirstRetry = 2f;          // client: first ask again after this, then doubled ...
        private const float MaxRetry = 10f;           // ... up to this
        private const float NearRadius = 20f;         // client: still near the spawner (besides being in its room)
        private const float NearTriggerRadius = 10f;  // client: still near a locked room's entrance trigger
        private const float ClientTickInterval = 0.5f;
        private const float HostTripMinInterval = 1f; // host: requests per peer and spawner faster than this are dropped
        private const float FreshWindow = 2f;         // play the release sound only this soon after the host's release
        private const float StandInRadius = 60f;      // a requester's stand-in must be this close (or in the room)
        private const float HookRetryInterval = 0.5f;
        private const float DefaultDoorReplaySeconds = 3f;

        private static bool LogOn { get { try { return Plugin.Cfg.LogAmbushSync.Value; } catch { return false; } } }

        // ------------------------------------------------------------------ game members (resolved once by AmbushPatches)

        private static AccessTools.FieldRef<EnemyAmbushSpawner, List<Unit>>? _preloaded;
        private static AccessTools.FieldRef<EnemyAmbushSpawner, bool>? _isPlayground;
        private static AccessTools.FieldRef<EnemyAmbushSpawner, List<Unit>>? _spawned;
        private static AccessTools.FieldRef<EnemyAmbushSpawner, float>? _spawnDelayTimer, _openDoorTimer, _closeDoorTimer;
        private static AccessTools.FieldRef<EnemyAmbushSpawner, SoundEvent>? _spawnSound;
        private static AccessTools.FieldRef<EnemyAmbushSpawner, Transform>? _startPoint;
        private static FieldInfo? _ambushType;                       // private enum AmbushSpawnerType { Static, Door }
        private static Action<EnemyAmbushSpawner>? _spawnParticles;
        private static Func<EnemyAmbushSpawner, IEnumerator>? _doorRoutine;
        private static FieldInfo? _doorIteratorOwner;

        /// <summary>True once the members the feature cannot work without are resolved and its patches applied.</summary>
        internal static bool Ready { get; private set; }

        /// <summary>Resolves the spawner's members. Returns false (and names them) when one the feature needs is missing;
        /// the optional ones (presentation, catch-up, timed trips) are reported and that part is skipped.</summary>
        internal static bool ResolveMembers(MethodInfo? doorMoveNext, out string missingCore, out string missingOptional)
        {
            var core = new List<string>();
            var optional = new List<string>();
            _preloaded = Ref<List<Unit>>("preloadedEnemies", core);
            _isPlayground = Ref<bool>("isPlaygroundDoor", core);
            _spawned = Ref<List<Unit>>("spawnedEnemies", optional);
            _spawnDelayTimer = Ref<float>("spawnDelayTimer", optional);
            _openDoorTimer = Ref<float>("openDoorAnimationTimer", optional);
            _closeDoorTimer = Ref<float>("closeDoorAnimationTimer", optional);
            _spawnSound = Ref<SoundEvent>("spawnSoundEvent", optional);
            _startPoint = Ref<Transform>("startPoint", optional);
            _ambushType = AccessTools.DeclaredField(typeof(EnemyAmbushSpawner), "ambushType");
            if (_ambushType == null || !_ambushType.FieldType.IsEnum) { _ambushType = null; optional.Add("ambushType"); }
            try
            {
                var particles = AccessTools.DeclaredMethod(typeof(EnemyAmbushSpawner), "SpawnParticles", Type.EmptyTypes);
                _spawnParticles = particles == null ? null : AccessTools.MethodDelegate<Action<EnemyAmbushSpawner>>(particles);
            }
            catch { _spawnParticles = null; }
            if (_spawnParticles == null) optional.Add("SpawnParticles");
            try
            {
                var door = AccessTools.DeclaredMethod(typeof(EnemyAmbushSpawner), "SpawnWithDoorAnimation", Type.EmptyTypes);
                _doorRoutine = door == null || !typeof(IEnumerator).IsAssignableFrom(door.ReturnType)
                    ? null : AccessTools.MethodDelegate<Func<EnemyAmbushSpawner, IEnumerator>>(door);
            }
            catch { _doorRoutine = null; }
            if (_doorRoutine == null) optional.Add("SpawnWithDoorAnimation");
            // The door coroutine's spawner, found by its type rather than by the compiler's field name.
            _doorIteratorOwner = null;
            if (doorMoveNext?.DeclaringType != null)
                foreach (var f in AccessTools.GetDeclaredFields(doorMoveNext.DeclaringType))
                    if (!f.IsStatic && f.FieldType == typeof(EnemyAmbushSpawner)) { _doorIteratorOwner = f; break; }
            if (_doorIteratorOwner == null) optional.Add("door coroutine owner");
            missingCore = string.Join(", ", core);
            missingOptional = string.Join(", ", optional);
            return core.Count == 0;
        }

        private static AccessTools.FieldRef<EnemyAmbushSpawner, F>? Ref<F>(string name, List<string> missing)
        {
            try
            {
                var f = AccessTools.DeclaredField(typeof(EnemyAmbushSpawner), name);
                if (f != null && f.FieldType == typeof(F) && !f.IsStatic) return AccessTools.FieldRefAccess<EnemyAmbushSpawner, F>(f);
            }
            catch { }
            missing.Add(name);
            return null;
        }

        internal static void MarkReady() => Ready = true;
        internal static bool HasDoorCapture => _doorIteratorOwner != null;

        // ------------------------------------------------------------------ roles

        /// <summary>A client linked to a host: its ambushes are the host's. An unlinked client plays its own run.</summary>
        internal static bool IsLinkedClient
            => Ready && NetGameplaySyncBridge.BossMode == NetMode.Client && NetLinkState.ClientLinked;

        /// <summary>A client in a session, linked or not: it keeps the host's ambush state for when it links.</summary>
        private static bool IsClientRole => Ready && NetGameplaySyncBridge.BossMode == NetMode.Client;

        internal static bool IsHosting
            => Ready && NetGameplaySyncBridge.BossMode == NetMode.Host && NetGameplaySyncBridge.IsSessionActive;

        internal static bool IsPlayground(EnemyAmbushSpawner s) => _isPlayground != null && _isPlayground(s);

        // ------------------------------------------------------------------ diagnostics

        public static int ClientTripsSent, ClientTripRetries, ClientReleasesBlocked, ClientStrayLoopsStopped;
        public static int HostTripsAccepted, HostTripsAcceptedInactive, HostTripsDuplicate, HostTripsRejected, HostTripsThrottled, HostTripsWaiting;
        public static int HostEventsSent, HostReleasesUnbound;
        public static int ClientEventsDropped, ClientSpawnersUnresolved, ClientActivated, ClientDeactivated, ClientBindingsAsserted,
            ClientOrdinalRefused, ClientDoorsReplayed;

        /// <summary>One line for the periodic probe summary.</summary>
        public static string FormatSummary()
            => $"tripsSent={ClientTripsSent} retries={ClientTripRetries} accepted={HostTripsAccepted} acceptedInactive={HostTripsAcceptedInactive} "
             + $"dup={HostTripsDuplicate} waiting={HostTripsWaiting} rejected={HostTripsRejected} throttled={HostTripsThrottled} eventsSent={HostEventsSent} unbound={HostReleasesUnbound} "
             + $"activated={ClientActivated} deactivated={ClientDeactivated} asserted={ClientBindingsAsserted} ordinalRefused={ClientOrdinalRefused} "
             + $"doors={ClientDoorsReplayed} unresolved={ClientSpawnersUnresolved} dropped={ClientEventsDropped} releasesBlocked={ClientReleasesBlocked}";

        // Log-once keys (lines that could otherwise repeat).
        private static readonly HashSet<string> _loggedOnce = new HashSet<string>();
        private static bool FirstTime(string key)
        {
            if (_loggedOnce.Count > 512) return false;
            return _loggedOnce.Add(key);
        }

        // ------------------------------------------------------------------ state

        private sealed class RefEq<T> : IEqualityComparer<T> where T : class
        {
            public static readonly RefEq<T> Instance = new RefEq<T>();
            public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
            public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private sealed class ClientTrip
        {
            public bool Asked;        // this end's player set the spawner off and a request went out
            public bool HostSeen;     // the host reported something for this spawner: stop asking
            public float NextSendAt;
            public float Interval;
            public int Sends;
        }

        private sealed class ReleasedUnit
        {
            public int HostIdx;
            public string UnitId = "";
            public int Ordinal = -1;
            public EnemyAmbushSpawner? Spawner;
            public Npc? Copy;
            public float ReceivedAt;
            public bool Fresh;
            public bool PlayParticles;
            public float NextHookEvalAt;
        }

        // CLIENT (session): spawners its own player set off, by reference (a destroyed object's instance id reads 0).
        private static readonly Dictionary<EnemyAmbushSpawner, ClientTrip> _clientTrips =
            new Dictionary<EnemyAmbushSpawner, ClientTrip>(RefEq<EnemyAmbushSpawner>.Instance);
        private static int _unansweredTrips;
        // CLIENT (session): the units the host released, by host spawn index, for the whole level.
        private static readonly Dictionary<int, ReleasedUnit> _released = new Dictionary<int, ReleasedUnit>();
        // CLIENT (session): copies this manager switched on, so one it has to give back can be switched off again.
        private static readonly HashSet<Npc> _switchedOnHere = new HashSet<Npc>(RefEq<Npc>.Instance);
        // CLIENT (session): until when a door replay of a spawner is still running.
        private static readonly Dictionary<EnemyAmbushSpawner, float> _doorReplayUntil =
            new Dictionary<EnemyAmbushSpawner, float>(RefEq<EnemyAmbushSpawner>.Instance);
        private static float _nextClientTickAt;
        private static bool _wasLinked;
        // CLIENT (level): each spawner's generated list, captured before this end takes anything out of it.
        private static readonly Dictionary<EnemyAmbushSpawner, Unit[]> _generatedOrder =
            new Dictionary<EnemyAmbushSpawner, Unit[]>(RefEq<EnemyAmbushSpawner>.Instance);
        private static bool _ordersCaptured;
        // HOST (session): door coroutines already reported (their first step is the door opening).
        private static readonly HashSet<object> _doorIteratorsSeen = new HashSet<object>(RefEq<object>.Instance);
        // HOST (session): when each peer last asked about each spawner.
        private static readonly Dictionary<string, float> _tripLastAt = new Dictionary<string, float>();
        // ANY END (level): the generated place of each unit this end released, recorded in a session or not.
        private static readonly Dictionary<Unit, int> _releaseOrdinals = new Dictionary<Unit, int>(RefEq<Unit>.Instance);

        /// <summary>Level change, both ends: everything.</summary>
        public static void ClearLevel()
        {
            ResetSession();
            _generatedOrder.Clear();
            _ordersCaptured = false;
            _releaseOrdinals.Clear();
        }

        /// <summary>Session end, both ends: what belongs to the session. The level's own record (release places,
        /// generated lists) stays: the level goes on, and a session started again in it still needs them.</summary>
        public static void ResetSession()
        {
            _clientTrips.Clear();
            _unansweredTrips = 0;
            _released.Clear();
            _switchedOnHere.Clear();
            _doorReplayUntil.Clear();
            _nextClientTickAt = 0f;
            _wasLinked = false;
            _doorIteratorsSeen.Clear();
            _tripLastAt.Clear();
            _loggedOnce.Clear();
        }

        // ------------------------------------------------------------------ spawner lookup (position key)

        /// <summary>The level's rooms, or null while the level is not built (the getter reads the generation context).</summary>
        private static List<Room>? Rooms()
        {
            try
            {
                var gm = GameManager.Instance;
                return gm != null ? gm.orderedRooms : null;
            }
            catch { return null; }
        }

        /// <summary>The live (not deactivated) spawner of this level nearest to <paramref name="pos"/>, within 1 m.</summary>
        private static EnemyAmbushSpawner? FindSpawner(Vector3 pos, out float bestDist)
        {
            bestDist = float.MaxValue;
            EnemyAmbushSpawner? best = null;
            var rooms = Rooms();
            if (rooms == null) return null;
            for (int i = 0; i < rooms.Count; i++)
            {
                Room room = rooms[i];
                if (room == null) continue;
                var spawners = room.GetEnemyAmbushSpawners();
                if (spawners == null) continue;
                for (int j = 0; j < spawners.Length; j++)
                {
                    var s = spawners[j];
                    if (s == null || s.isDeactivated) continue;
                    float d = Vector3.Distance(s.transform.position, pos);
                    if (d < bestDist) { bestDist = d; best = s; }
                }
            }
            return best != null && bestDist <= KeyMatchRadius ? best : null;
        }

        private static string KeyText(Vector3 p) => $"{p.x:F1},{p.y:F1},{p.z:F1}";

        // ================================================================== CLIENT: trigger → request

        /// <summary><c>SetIsSpawning</c> prefix. Returns false to keep the vanilla body from running. <paramref name="hostWasTripped"/>
        /// tells the postfix whether there is anything to report (only on the host, only for the first trip).</summary>
        internal static bool OnSetIsSpawning(EnemyAmbushSpawner s, out bool hostWasTripped)
        {
            hostWasTripped = true;
            if (s == null || !Ready || IsPlayground(s)) return true;
            if (IsLinkedClient)
            {
                try { ClientTripBlocked(s); }
                catch (Exception ex) { if (FirstTime("trip-fail")) NetLogger.Warn($"[Ambush] client trip failed: {ex.GetType().Name}: {ex.Message}"); }
                return false;   // the host sets spawners off; this end only shows what the host released
            }
            if (IsHosting) hostWasTripped = s.trySpawning;
            return true;
        }

        private static void ClientTripBlocked(EnemyAmbushSpawner s)
        {
            if (s.isDeactivated || s.hasBeenUsed) return;
            if (!_clientTrips.TryGetValue(s, out var trip)) { trip = new ClientTrip(); _clientTrips[s] = trip; }
            if (trip.HostSeen) return;
            if (!trip.Asked)
            {
                trip.Asked = true;
                trip.Interval = FirstRetry;
                _unansweredTrips++;
            }
            if (Time.unscaledTime < trip.NextSendAt) return;
            SendTrip(s, trip);
        }

        private static void SendTrip(EnemyAmbushSpawner s, ClientTrip trip)
        {
            if (!NetRunStateBridge.TryGetLocalRunState(out var run) || run == null || !run.HasLevel) return;
            var msg = new NetClientAmbushTrip
            {
                ChapterName = run.ChapterName ?? "",
                LevelIndex = run.LevelIndex,
                HasLevelSeed = run.HasLevelSeed,
                LevelSeed = run.HasLevelSeed ? run.LevelSeed : 0,
                SpawnerPosition = s.transform.position,
                ActivationType = (byte)s.activationType,
            };
            NetGameplaySyncBridge.SendClientAmbushTrip(msg);
            trip.Sends++;
            trip.NextSendAt = Time.unscaledTime + trip.Interval;
            trip.Interval = Mathf.Min(trip.Interval * 2f, MaxRetry);
            if (trip.Sends == 1) ClientTripsSent++; else ClientTripRetries++;
            if (!LogOn) return;
            if (trip.Sends == 1)
                NetLogger.Info($"[Ambush] client set off a spawner, asking the host: {msg.ToCompact()}");
            else if (trip.Sends == 2)   // once per spawner: further retries are counted, not logged
                NetLogger.Info($"[Ambush] client: the host has not answered for spawner {KeyText(s.transform.position)}; asking again while near it (2, 4, 8, then every 10 s)");
        }

        /// <summary>CLIENT: the host reported something for this spawner, so it has it: stop asking.</summary>
        private static void MarkHostSeen(EnemyAmbushSpawner s)
        {
            if (!_clientTrips.TryGetValue(s, out var trip)) { trip = new ClientTrip(); _clientTrips[s] = trip; }
            if (trip.HostSeen) return;
            if (trip.Asked && _unansweredTrips > 0) _unansweredTrips--;
            trip.HostSeen = true;
        }

        /// <summary>CLIENT tick (NetService, client mode). Every 0.5 s: when the client links again, apply what the host
        /// released meanwhile; capture the generated lists once the level runs; ask again for unanswered trips while
        /// the player is still near the spawner. Allocation-free when there is nothing to do.</summary>
        public static void TickClient()
        {
            if (!IsClientRole) return;
            float now = Time.unscaledTime;
            if (now < _nextClientTickAt) return;
            _nextClientTickAt = now + ClientTickInterval;

            bool linked = NetLinkState.ClientLinked;
            if (linked && !_wasLinked) ApplyAfterLink();
            _wasLinked = linked;

            if (!_ordersCaptured) CaptureGeneratedOrders();
            if (!linked || _unansweredTrips <= 0) return;

            foreach (var kv in _clientTrips)
            {
                var trip = kv.Value;
                if (!trip.Asked || trip.HostSeen || now < trip.NextSendAt) continue;
                var s = kv.Key;
                if (s == null || s.isDeactivated || s.hasBeenUsed) continue;
                if (!PlayerNear(s)) continue;
                SendTrip(s, trip);
            }
        }

        private static bool PlayerNear(EnemyAmbushSpawner s)
        {
            var gm = GameManager.Instance;
            var player = gm != null ? gm.PlayerUnit : null;
            if (player == null) return false;
            if (player.currentRoom != null && player.currentRoom == s.currentRoom) return true;
            Vector3 p = player.transform.position;
            if ((p - s.JumpEnd).sqrMagnitude <= NearRadius * NearRadius) return true;
            var triggers = s.doorTriggers;
            if (triggers != null)
                for (int i = 0; i < triggers.Count; i++)
                    if (triggers[i] != null && (p - triggers[i].transform.position).sqrMagnitude <= NearTriggerRadius * NearTriggerRadius)
                        return true;
            return false;
        }

        /// <summary>CLIENT: the client linked (again). The host's events were recorded while it was unlinked but not
        /// applied; apply them now as catch-up (no presentation). The host has no signal for a client's link, which is a
        /// client-side toggle, so the client keeps the host's state itself instead of asking for a catch-up.</summary>
        private static void ApplyAfterLink()
        {
            if (_released.Count == 0) return;
            int n = 0;
            foreach (var rec in _released.Values)
            {
                rec.Fresh = false;
                try { Evaluate(rec, "on link"); n++; }
                catch (Exception ex) { if (FirstTime("link-fail")) NetLogger.Warn($"[Ambush] client link catch-up failed: {ex.GetType().Name}: {ex.Message}"); }
            }
            if (LogOn) NetLogger.Info($"[Ambush] client linked: re-applied {n} ambusher(s) the host released");
        }

        /// <summary>CLIENT: record every spawner's generated list once the level runs, before anything on this end
        /// (an unlinked run, a stray release) takes units out of it.</summary>
        private static void CaptureGeneratedOrders()
        {
            var gm = GameManager.Instance;
            if (gm == null || gm.gameState != GameState.Running) return;
            var rooms = Rooms();
            if (rooms == null) return;
            int captured = 0;
            for (int i = 0; i < rooms.Count; i++)
            {
                var spawners = rooms[i] != null ? rooms[i].GetEnemyAmbushSpawners() : null;
                if (spawners == null) continue;
                foreach (var s in spawners)
                {
                    if (s == null || s.isDeactivated || IsPlayground(s)) continue;
                    if (GeneratedOrder(s) != null) captured++;
                }
            }
            // A level without ambush spawners is scanned again later; that is a few rooms every half second.
            if (captured > 0)
            {
                _ordersCaptured = true;
                if (LogOn) NetLogger.Info($"[Ambush] client recorded the generated lists of {captured} ambush spawner(s)");
            }
        }

        /// <summary><c>SpawnEnemyNEW</c> prefix on a linked client: never release here. Also stops a release loop the
        /// spawner may have been left in from before this end was linked (vanilla would call the blocked release and
        /// its particles every frame).</summary>
        internal static bool OnClientReleaseBlocked(EnemyAmbushSpawner s)
        {
            ClientReleasesBlocked++;
            if (s != null && s.trySpawning)
            {
                s.trySpawning = false;
                ClientStrayLoopsStopped++;
                if (LogOn) NetLogger.Info($"[Ambush] client stopped a local release loop at {KeyText(s.transform.position)}");
            }
            return false;
        }

        // ================================================================== HOST: request → vanilla trigger

        /// <summary>HOST: a client's player set off a spawner on its end.</summary>
        public static void HostHandleTrip(string peerId, NetClientAmbushTrip msg)
        {
            try
            {
                if (msg == null || string.IsNullOrEmpty(peerId) || !IsHosting) return;

                // At most one request per peer and spawner a second (the client itself backs off from 2 s).
                string rateKey = peerId + "|" + KeyText(msg.SpawnerPosition);
                float now = Time.unscaledTime;
                if (_tripLastAt.TryGetValue(rateKey, out float last) && now - last < HostTripMinInterval) { HostTripsThrottled++; return; }
                if (_tripLastAt.Count > 1024) _tripLastAt.Clear();
                _tripLastAt[rateKey] = now;

                if (!NetRunStateBridge.TryGetLocalRunState(out var local) || !msg.MatchesScene(local))
                {
                    Reject(peerId, msg, "level", "another level");
                    return;
                }
                var s = FindSpawner(msg.SpawnerPosition, out float dist);
                if (s == null) { Reject(peerId, msg, "spawner", dist < float.MaxValue ? $"no spawner within {KeyMatchRadius} m (nearest {dist:F1} m)" : "no spawner"); return; }
                if (IsPlayground(s)) { Reject(peerId, msg, "playground", "playground door"); return; }
                if ((byte)s.activationType != msg.ActivationType)
                {
                    Reject(peerId, msg, "type", $"activation type {s.activationType} here");
                    return;
                }
                if (s.trySpawning || s.hasBeenUsed)
                {
                    HostTripsDuplicate++;
                    // Set off but not running (a locked room's trigger sets off every spawner of the room; only a player
                    // in the room switches them on): the requester is that player here.
                    string standIn = "";
                    bool run = s.trySpawning && !s.hasBeenUsed && !s.enabled && StandInNear(peerId, s, out standIn);
                    if (run) s.enabled = true;
                    // Answered once it runs or is done, so the requester stops asking; while it waits switched off (or
                    // in a room switched off here) the requester keeps asking.
                    if (!RunsOnHost(s))
                    {
                        HostTripsWaiting++;
                        if (LogOn && FirstTime("wait:" + rateKey))
                            NetLogger.Info($"[Ambush] host: spawner at {KeyText(s.transform.position)} is set off but not running here "
                                + $"(peer={peerId}{(standIn.Length > 0 ? ", " + standIn : "")}); the peer keeps asking");
                        return;
                    }
                    AnswerTrip(peerId, s);
                    if (LogOn && (run || FirstTime("dup:" + rateKey)))
                        NetLogger.Info($"[Ambush] host: spawner at {KeyText(s.transform.position)} already set off (peer={peerId}){(run ? ", switched on" : "")}; told the peer");
                    return;
                }
                if (s.activationType == EnemyAmbushSpawner.AmbushActivationType.Timed && _spawnDelayTimer == null)
                {
                    // Without the countdown the host's own timer would set it off a second time mid-release.
                    Reject(peerId, msg, "timed", "timed spawner countdown not readable on this game build");
                    return;
                }
                if (!StandInNear(peerId, s, out string where)) { Reject(peerId, msg, "standin", where); return; }

                bool active = s.gameObject.activeInHierarchy;
                HostTripsAccepted++;
                if (!active) HostTripsAcceptedInactive++;
                if (LogOn)
                    NetLogger.Info($"[Ambush] host accepted a trip from peer={peerId} spawner={KeyText(s.transform.position)} type={s.activationType} "
                        + $"activeInHierarchy={active} amount={s.amountToSpawn} ({where})");

                TripVanilla(s);
                // Run the release while the host player is elsewhere. Switched on once: vanilla never switches off a
                // spawner that is spawning and switches it off itself when it is done.
                if (s.trySpawning && !s.enabled) s.enabled = true;
                // The trip broadcast went out from SetIsSpawning, before the spawner was switched on.
                if (RunsOnHost(s)) AnswerTrip(peerId, s);
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] host trip from {peerId} failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static void TripVanilla(EnemyAmbushSpawner s)
        {
            if (s.activationType == EnemyAmbushSpawner.AmbushActivationType.LockedDoors)
            {
                // The locked room's entrance trigger: the door slam and every locked-room spawner's SetIsSpawning are
                // listeners of this one event, so the host's room closes as it does for its own player.
                var triggers = s.doorTriggers;
                if (triggers != null)
                    for (int i = 0; i < triggers.Count; i++)
                    {
                        var t = triggers[i];
                        if (t == null || t.onTriggerEvents == null) continue;
                        t.onTriggerEvents.Invoke();
                        break;
                    }
                if (!s.trySpawning) s.SetIsSpawning();   // the trigger did not carry this spawner's listener
                // The other locked-room spawners of the room were set off by the same event; run them too.
                var mates = s.currentRoom != null ? s.currentRoom.GetEnemyAmbushSpawners() : null;
                if (mates != null)
                    foreach (var m in mates)
                        if (m != null && m != s && !m.isDeactivated && m.trySpawning && !m.hasBeenUsed && !m.enabled) m.enabled = true;
                return;
            }
            if (s.activationType == EnemyAmbushSpawner.AmbushActivationType.Timed && _spawnDelayTimer != null
                && _spawnDelayTimer(s) > 0f)
                _spawnDelayTimer(s) = -1f;   // the client's countdown ran out; Update would otherwise restart the trip after the host's
            s.SetIsSpawning();
        }

        private static bool StandInNear(string peerId, EnemyAmbushSpawner s, out string where)
        {
            object? ghost;
            lock (RemotePlayerRegistryManager.GhostUnitsByPeer)
                RemotePlayerRegistryManager.GhostUnitsByPeer.TryGetValue(peerId, out ghost);
            if (!(ghost is Unit unit) || unit == null) { where = "no live stand-in (down, away or loading)"; return false; }
            Vector3 p = unit.transform.position;
            float d = Mathf.Min(Vector3.Distance(p, s.JumpEnd), Vector3.Distance(p, s.transform.position));
            if (d <= StandInRadius) { where = $"stand-in {d:F1} m away"; return true; }
            Room? room = null;
            try { room = Room.FindClosestRoom(p + new Vector3(0f, 0.1f, 0f), null, 50f); } catch { }
            if (room != null && room == s.currentRoom) { where = $"stand-in in the room, {d:F1} m away"; return true; }
            where = $"stand-in {d:F1} m away and not in the room";
            return false;
        }

        /// <summary>Counted always; logged once per peer, spawner and reason.</summary>
        private static void Reject(string peerId, NetClientAmbushTrip msg, string reason, string detail)
        {
            HostTripsRejected++;
            if (LogOn && FirstTime("rej:" + peerId + "|" + KeyText(msg.SpawnerPosition) + "|" + reason))
                NetLogger.Info($"[Ambush] host rejected a trip from peer={peerId}: {detail} ({msg.ToCompact()}); further rejections of it are counted only");
        }

        // ================================================================== HOST: release capture

        /// <summary><c>SetIsSpawning</c> postfix on the host: the spawner was set off (by any player).</summary>
        internal static void OnHostTripped(EnemyAmbushSpawner s)
        {
            try
            {
                if (s == null || !IsHosting || !s.trySpawning || s.isDeactivated || IsPlayground(s)) return;
                var evt = NewEvent(NetHostAmbushEvent.KindTripped, s);
                if (evt == null) return;
                if (RunsOnHost(s)) evt.Flags = NetHostAmbushEvent.FlagRunning;
                Send(evt);
                if (LogOn) NetLogger.Info($"[Ambush] host spawner set off at {KeyText(s.transform.position)} type={s.activationType} amount={s.amountToSpawn}");
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] host trip capture failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary><c>SpawnEnemyNEW</c> prefix (any end that releases): the unit vanilla is about to take (the list's last).</summary>
        internal static Unit? PeekRelease(EnemyAmbushSpawner s)
        {
            if (s == null || _preloaded == null || IsPlayground(s)) return null;
            var list = _preloaded(s);
            return list != null && list.Count > 0 ? list[list.Count - 1] : null;
        }

        /// <summary><c>SpawnEnemyNEW</c> postfix. The non-playground body runs to its end inside the call. The unit's place
        /// in the generated list is recorded on any end, in a session or not (a client arriving later still needs it);
        /// the release is sent only while hosting.</summary>
        internal static void OnReleased(EnemyAmbushSpawner s, Unit unit)
        {
            try
            {
                var list = _preloaded!(s);
                if (list != null && list.Count > 0 && ReferenceEquals(list[list.Count - 1], unit)) return; // nothing was taken
                int ordinal = list?.Count ?? -1;   // taken from the end: its place in the generated list
                if (_releaseOrdinals.Count > 4096) _releaseOrdinals.Clear();   // a level holds a few dozen
                _releaseOrdinals[unit] = ordinal;
                if (!IsHosting || !(unit is Npc)) return;
                if (!NetGameplayProbeManager.TryGetHostEntityBinding(unit, out int idx, out string uid))
                {
                    HostReleasesUnbound++;
                    if (FirstTime("unbound")) NetLogger.Warn($"[Ambush] host released an ambusher that is not in the roster ({unit.name}) — clients do not see it");
                    return;
                }
                var evt = NewEvent(NetHostAmbushEvent.KindReleased, s);
                if (evt == null) return;
                evt.HostSpawnIndex = idx;
                evt.UnitIdentifier = uid;
                evt.Ordinal = ordinal;
                evt.Flags = (byte)(NetHostAmbushEvent.FlagPresentation | (IsStatic(s) ? NetHostAmbushEvent.FlagPlayParticles : 0));
                Send(evt);
                if (LogOn) NetLogger.Info($"[Ambush] host released host#{idx} {uid} ord={ordinal} at {KeyText(s.transform.position)} remaining={list?.Count ?? -1}");
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] release capture failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>Door coroutine <c>MoveNext</c> prefix on the host. Its first step opens the door.</summary>
        internal static void OnHostDoorStep(object iterator)
        {
            try
            {
                if (iterator == null || _doorIteratorOwner == null || !IsHosting) return;
                if (_doorIteratorsSeen.Contains(iterator)) return;
                if (_doorIteratorsSeen.Count > 256) _doorIteratorsSeen.Clear();   // a few per level; never let it grow
                _doorIteratorsSeen.Add(iterator);
                if (!(_doorIteratorOwner.GetValue(iterator) is EnemyAmbushSpawner s) || s == null || IsPlayground(s)) return;
                var evt = NewEvent(NetHostAmbushEvent.KindDoorOpened, s);
                if (evt == null) return;
                evt.Flags = NetHostAmbushEvent.FlagPresentation;
                Send(evt);
                if (LogOn) NetLogger.Info($"[Ambush] host door opened at {KeyText(s.transform.position)}");
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] host door capture failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static bool IsStatic(EnemyAmbushSpawner s)
        {
            try { return _ambushType != null && Convert.ToInt32(_ambushType.GetValue(s)) == 0; }
            catch { return false; }
        }

        /// <summary>An ambusher of this level's generated lists that its spawner still holds back (vanilla marks it
        /// <c>excludeFromNpcLOD</c> until the release, and a copy switched off again here is marked the same way). Its
        /// AI comes from its spawner only. Scans the recorded lists: called on a stale puppet only.</summary>
        internal static bool IsHeldBackBySpawner(object? unit)
        {
            try
            {
                if (!(unit is Npc npc) || npc == null || !npc.excludeFromNpcLOD) return false;
                foreach (var order in _generatedOrder.Values)
                    if (order != null && Array.IndexOf(order, npc) >= 0) return true;
                return false;
            }
            catch { return false; }
        }

        /// <summary>HOST: the spawner runs its release here, or is done.</summary>
        private static bool RunsOnHost(EnemyAmbushSpawner s) => s.hasBeenUsed || s.isActiveAndEnabled;

        /// <summary>HOST: tell one client that the spawner runs (or is done), so it stops asking.</summary>
        private static void AnswerTrip(string peerId, EnemyAmbushSpawner s)
        {
            var answer = NewEvent(NetHostAmbushEvent.KindTripped, s);
            if (answer == null) return;
            answer.Flags = NetHostAmbushEvent.FlagCatchUp | NetHostAmbushEvent.FlagRunning;
            NetGameplaySyncBridge.SendHostAmbushEventTo(peerId, answer);
        }

        private static NetHostAmbushEvent? NewEvent(byte kind, EnemyAmbushSpawner s)
        {
            if (!NetRunStateBridge.TryGetLocalRunState(out var run) || run == null || !run.HasLevel) return null;
            return new NetHostAmbushEvent
            {
                ChapterName = run.ChapterName ?? "",
                LevelIndex = run.LevelIndex,
                HasLevelSeed = run.HasLevelSeed,
                LevelSeed = run.HasLevelSeed ? run.LevelSeed : 0,
                Kind = kind,
                SpawnerPosition = s.transform.position,
            };
        }

        private static void Send(NetHostAmbushEvent evt)
        {
            NetGameplaySyncBridge.ReportHostAmbushEvent(evt);
            HostEventsSent++;
        }

        // ================================================================== HOST: catch-up for a late arrival

        /// <summary>HOST: every spawner set off so far and every ambusher released and still alive, as events with the
        /// catch-up flag (state, no presentation). The run fields are filled by the sender.</summary>
        public static List<NetHostAmbushEvent> BuildCatchUp()
        {
            var result = new List<NetHostAmbushEvent>();
            if (!IsHosting) return result;
            var rooms = Rooms();
            if (rooms == null) return result;
            for (int i = 0; i < rooms.Count; i++)
            {
                var spawners = rooms[i] != null ? rooms[i].GetEnemyAmbushSpawners() : null;
                if (spawners == null) continue;
                foreach (var s in spawners)
                {
                    if (s == null || s.isDeactivated || IsPlayground(s)) continue;
                    if (!s.trySpawning && !s.hasBeenUsed) continue;
                    var pos = s.transform.position;
                    byte flags = NetHostAmbushEvent.FlagCatchUp;
                    if (RunsOnHost(s)) flags |= NetHostAmbushEvent.FlagRunning;
                    result.Add(new NetHostAmbushEvent { Kind = NetHostAmbushEvent.KindTripped, SpawnerPosition = pos, Flags = flags });
                    var spawned = _spawned != null ? _spawned(s) : null;   // vanilla: released and not dead
                    if (spawned == null) continue;
                    foreach (var u in spawned)
                    {
                        if (u == null || !(u is Npc) || u.unitState == UnitState.Dead) continue;
                        if (!NetGameplayProbeManager.TryGetHostEntityBinding(u, out int idx, out string uid)) continue;
                        result.Add(new NetHostAmbushEvent
                        {
                            Kind = NetHostAmbushEvent.KindReleased,
                            SpawnerPosition = pos,
                            HostSpawnIndex = idx,
                            UnitIdentifier = uid,
                            Ordinal = _releaseOrdinals.TryGetValue(u, out int ord) ? ord : -1,
                            Flags = NetHostAmbushEvent.FlagCatchUp,
                        });
                    }
                }
            }
            return result;
        }

        // ================================================================== CLIENT: apply the host's events

        /// <summary>CLIENT: one host event (live or catch-up). Recorded whenever this end is a client in the host's level;
        /// acted on (copies switched on, the door replayed) only while linked — see <see cref="ApplyAfterLink"/>.</summary>
        public static void ClientApply(NetHostAmbushEvent evt)
        {
            try
            {
                if (evt == null || !IsClientRole) return;
                if (!NetRunStateBridge.TryGetLocalRunState(out var local) || !evt.MatchesScene(local))
                {
                    ClientEventsDropped++;
                    if (LogOn && FirstTime("drop:" + evt.ChapterName + ":" + evt.LevelIndex))
                        NetLogger.Info($"[Ambush] client dropped events for another level: {evt.ToCompact()}");
                    return;
                }
                bool linked = NetLinkState.ClientLinked;
                var s = FindSpawner(evt.SpawnerPosition, out float dist);
                if (s == null)
                {
                    ClientSpawnersUnresolved++;
                    if (FirstTime("spawner:" + KeyText(evt.SpawnerPosition)))
                        NetLogger.Warn($"[Ambush] client has no spawner at {KeyText(evt.SpawnerPosition)} (nearest {(dist < float.MaxValue ? dist.ToString("F1") : "-")} m) — {evt.ToCompact()}");
                }
                else if (evt.Kind != NetHostAmbushEvent.KindTripped || evt.Has(NetHostAmbushEvent.FlagRunning)) MarkHostSeen(s);

                bool catchUp = evt.Has(NetHostAmbushEvent.FlagCatchUp);
                switch (evt.Kind)
                {
                    case NetHostAmbushEvent.KindTripped:
                        if (LogOn && (!catchUp || FirstTime("tripped:" + KeyText(evt.SpawnerPosition))))
                            NetLogger.Info($"[Ambush] client: host set off spawner {KeyText(evt.SpawnerPosition)}{(catchUp ? " (state)" : "")}");
                        break;
                    case NetHostAmbushEvent.KindDoorOpened:
                        if (linked && s != null && evt.Has(NetHostAmbushEvent.FlagPresentation) && !catchUp) ReplayDoor(s);
                        break;
                    case NetHostAmbushEvent.KindReleased:
                        OnReleasedByHost(evt, s, catchUp, linked);
                        break;
                }
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] client apply failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static void OnReleasedByHost(NetHostAmbushEvent evt, EnemyAmbushSpawner? s, bool catchUp, bool linked)
        {
            if (!_released.TryGetValue(evt.HostSpawnIndex, out var rec))
            {
                rec = new ReleasedUnit { HostIdx = evt.HostSpawnIndex };
                _released[evt.HostSpawnIndex] = rec;
                rec.ReceivedAt = Time.unscaledTime;
                rec.Fresh = !catchUp && linked && evt.Has(NetHostAmbushEvent.FlagPresentation);
                rec.PlayParticles = evt.Has(NetHostAmbushEvent.FlagPlayParticles);
            }
            if (s != null) rec.Spawner = s;
            if (evt.Ordinal >= 0) rec.Ordinal = evt.Ordinal;
            if (!string.IsNullOrEmpty(evt.UnitIdentifier)) rec.UnitId = evt.UnitIdentifier;
            if (LogOn) NetLogger.Info($"[Ambush] client: host released host#{rec.HostIdx} {rec.UnitId} ord={rec.Ordinal}{(catchUp ? " (catch-up)" : "")}{(linked ? "" : " (unlinked: kept for later)")}");
            if (linked) Evaluate(rec, catchUp ? "on catch-up" : "on event");
        }

        /// <summary>CLIENT: called for each snapshot applied to a bound copy (EnsureClientEnemyPuppetMode). Cheap unless
        /// the copy is one the host released and this end has not switched on yet.</summary>
        public static void OnClientPuppetBound(int hostIdx, object npc)
        {
            if (_released.Count == 0 || !_released.TryGetValue(hostIdx, out var rec)) return;
            var copy = rec.Copy;
            if (copy != null && copy && !copy.excludeFromNpcLOD && IsSameUnit(copy, npc)) return;   // done
            if (!IsLinkedClient) return;
            float now = Time.unscaledTime;
            if (now < rec.NextHookEvalAt) return;
            rec.NextHookEvalAt = now + HookRetryInterval;
            try { Evaluate(rec, "on bind"); }
            catch (Exception ex) { if (FirstTime("bind-fail")) NetLogger.Warn($"[Ambush] client bind check failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static bool IsSameUnit(Npc copy, object npc)
        {
            if (ReferenceEquals(copy, npc)) return true;
            return npc is Component c && c != null && c.gameObject == copy.gameObject;
        }

        /// <summary>CLIENT: find this end's copy of a released host unit and switch it on if it is still held back.</summary>
        private static void Evaluate(ReleasedUnit rec, string when)
        {
            if (NetGameplayProbeManager.IsClientDeadOrDying(rec.HostIdx)) return;

            Npc? copy = null;
            // 1) The unit at the same place in the spawner's generated list — the same unit as the host's.
            Npc? generated = GeneratedCopy(rec);
            if (generated != null)
            {
                if (NetGameplayProbeManager.TryAssertClientHostBinding(rec.HostIdx, generated, rec.UnitId, out bool changed, out string detail))
                {
                    copy = generated;
                    if (changed)
                    {
                        ClientBindingsAsserted++;
                        if (LogOn && FirstTime("bound:" + rec.HostIdx))
                            NetLogger.Info($"[Ambush] client bound host#{rec.HostIdx} to its generated copy ord={rec.Ordinal} ({detail})");
                    }
                }
                else
                {
                    ClientOrdinalRefused++;
                    if (FirstTime("ord:" + rec.HostIdx))
                        NetLogger.Info($"[Ambush] client kept the roster's copy for host#{rec.HostIdx}: generated copy ord={rec.Ordinal} refused ({detail})");
                }
            }
            // 2) Otherwise whatever the roster bound to the host unit.
            if (copy == null && NetGameplayProbeManager.TryGetHostBoundRuntimeObject(rec.HostIdx, out var bound))
                copy = NpcOf(bound);
            if (copy == null)
            {
                if (LogOn && FirstTime("pending:" + rec.HostIdx))
                    NetLogger.Info($"[Ambush] client has no copy of host#{rec.HostIdx} yet ({when}); switched on when it is bound");
                return;
            }

            // The roster's copy was switched on earlier and the generated copy has now taken the binding: give the
            // earlier one back, or it would stand there switched on and driven by nothing. It is not put back in the
            // spawner's list: list and amountToSpawn were lowered together, and when its own host unit is released it is
            // switched on again through its place in the list (only a solo run after the session never releases it).
            var previous = rec.Copy;
            if (previous != null && previous && !ReferenceEquals(previous, copy) && _switchedOnHere.Contains(previous) && !IsCopyOfAnother(rec, previous))
                SwitchOff(rec, previous);

            rec.Copy = copy;
            if (copy.excludeFromNpcLOD) Activate(rec, copy, when);
        }

        private static bool IsCopyOfAnother(ReleasedUnit rec, Npc npc)
        {
            foreach (var other in _released.Values)
                if (!ReferenceEquals(other, rec) && ReferenceEquals(other.Copy, npc)) return true;
            return false;
        }

        private static Npc? GeneratedCopy(ReleasedUnit rec)
        {
            var s = rec.Spawner;
            if (s == null || !s || rec.Ordinal < 0) return null;
            var order = GeneratedOrder(s);
            if (order == null) return null;
            if (rec.Ordinal >= order.Length)
            {
                if (FirstTime("ordlen:" + rec.HostIdx))
                    NetLogger.Warn($"[Ambush] client: host#{rec.HostIdx} has place {rec.Ordinal} in its spawner but this end generated {order.Length} unit(s) there");
                return null;
            }
            var u = order[rec.Ordinal] as Npc;
            return u != null && u ? u : null;
        }

        private static Unit[]? GeneratedOrder(EnemyAmbushSpawner s)
        {
            if (_generatedOrder.TryGetValue(s, out var order)) return order;
            var list = _preloaded != null ? _preloaded(s) : null;
            if (list == null) return null;
            order = list.ToArray();
            _generatedOrder[s] = order;
            return order;
        }

        private static Npc? NpcOf(object? o)
        {
            if (o is Npc n) return n != null ? n : null;
            if (o is Component c && c != null) { var npc = c.GetComponent<Npc>(); return npc != null ? npc : null; }
            if (o is GameObject go && go != null) { var npc = go.GetComponent<Npc>(); return npc != null ? npc : null; }
            return null;
        }

        /// <summary>CLIENT: the vanilla release minus what the host drives (AI start, the jump): switch the copy on, put it
        /// in the NPC lists the client's raycasts, projectiles and sprite facing use, take it out of the spawner's list.</summary>
        private static void Activate(ReleasedUnit rec, Npc copy, string when)
        {
            try
            {
                copy.excludeFromNpcLOD = false;
                if (!copy.gameObject.activeSelf) copy.gameObject.SetActive(true);
                var gm = GameManager.Instance;
                if (gm != null && !gm.npcs.Contains(copy))
                {
                    gm.AddNpc(copy);
                    var raycasts = BatchedNPCRaycasts.Instance;
                    if (raycasts != null) raycasts.SetupNpcList();
                    var projectiles = ProjectileSystem.Instance;
                    if (projectiles != null) projectiles.SetupNpcList();
                }
                _switchedOnHere.Add(copy);

                var s = rec.Spawner != null && rec.Spawner ? rec.Spawner : null;
                if (s != null)
                {
                    GeneratedOrder(s);   // capture before the first removal
                    var list = _preloaded != null ? _preloaded(s) : null;
                    if (list != null)
                        for (int i = list.Count - 1; i >= 0; i--)
                            if (ReferenceEquals(list[i], copy))
                            {
                                list.RemoveAt(i);
                                // Keep the count in step, so a solo run after the session does not release past the list.
                                if (s.amountToSpawn > 0) s.amountToSpawn--;
                                break;
                            }
                }

                bool fresh = rec.Fresh && Time.unscaledTime - rec.ReceivedAt <= FreshWindow;
                if (fresh && s != null)
                {
                    var sound = _spawnSound != null ? _spawnSound(s) : null;
                    var at = _startPoint != null ? _startPoint(s) : null;
                    if (sound != null && at != null) sound.Play(at);
                    if (rec.PlayParticles && _spawnParticles != null) _spawnParticles(s);
                }
                ClientActivated++;
                if (LogOn) NetLogger.Info($"[Ambush] client switched on host#{rec.HostIdx} {rec.UnitId} ord={rec.Ordinal} ({when}{(fresh ? ", with sound" : "")})");
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] client switch-on of host#{rec.HostIdx} failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT: undo <see cref="Activate"/> for a copy that turned out not to be the host unit's.</summary>
        private static void SwitchOff(ReleasedUnit rec, Npc npc)
        {
            try
            {
                npc.excludeFromNpcLOD = true;
                NetGameplayProbeManager.ReleaseClientPuppetHeld(npc, $"GU111-9: switched off again (host#{rec.HostIdx} is another copy)");
                var gm = GameManager.Instance;
                if (gm != null) gm.RemoveNpc(npc);   // also refreshes the raycast and projectile lists
                if (npc.gameObject.activeSelf) npc.gameObject.SetActive(false);
                _switchedOnHere.Remove(npc);
                ClientDeactivated++;
                NetLogger.Info($"[Ambush] client switched the roster's copy for host#{rec.HostIdx} off again: the generated copy ord={rec.Ordinal} is the host's unit");
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] client switch-off for host#{rec.HostIdx} failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT: run the vanilla door coroutine (door objects, particles, sounds, timings). Its own release
        /// call is blocked on a linked client, so this is presentation only.</summary>
        private static void ReplayDoor(EnemyAmbushSpawner s)
        {
            if (_doorRoutine == null) return;
            if (!s.gameObject.activeInHierarchy)
            {
                if (LogOn) NetLogger.Info($"[Ambush] client door at {KeyText(s.transform.position)} is switched off here; not replayed");
                return;
            }
            float now = Time.unscaledTime;
            if (_doorReplayUntil.TryGetValue(s, out float until) && now < until) return;   // one replay at a time
            float length = DefaultDoorReplaySeconds;
            if (_openDoorTimer != null && _closeDoorTimer != null) length = Mathf.Max(0.1f, _openDoorTimer(s) + _closeDoorTimer(s));
            _doorReplayUntil[s] = now + length;
            s.StartCoroutine(_doorRoutine(s));
            ClientDoorsReplayed++;
            if (LogOn) NetLogger.Info($"[Ambush] client door replay at {KeyText(s.transform.position)} ({length:F1} s)");
        }
    }
}
