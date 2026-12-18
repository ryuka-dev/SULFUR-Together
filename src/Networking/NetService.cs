using LiteNetLib;
using LiteNetLib.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using SULFURTogether.Networking.Gameplay;
using SULFURTogether.Logging;

namespace SULFURTogether.Networking
{
    /// <summary>
    /// Network service for connection, handshake, session metadata, scene/run metadata,
    /// visual proxy packets, and explicitly enabled experimental Phase 4 gameplay probes.
    /// Only alive while a session is running (CoopConnection.CurrentMode != Off).
    /// Call Tick() from Plugin.Update() (Unity main thread).
    /// </summary>
    public class NetService
    {
        private NetManager?            _net;
        private EventBasedNetListener? _listener;
        private NetMode                _mode;
        private float                  _lastPingTime;
        private float                  _lastStatusTime;
        private float                  _lastRunStateSendTime;
        private float                  _nextClientReconnectTime;
        private int                    _clientReconnectAttempts;
        private bool                   _clientConnectInProgress;
        private NetPeer?               _hostPeer; // client: connection to host

        private readonly List<NetPeer> _clients = new List<NetPeer>(); // host: connected clients
        private readonly Dictionary<NetPeer, string> _peerIds = new Dictionary<NetPeer, string>();
        private readonly NetSessionManager _sessions = new NetSessionManager();
        private readonly NetRunStateManager _runStates = new NetRunStateManager();
        private readonly NetSceneRequestManager _sceneRequests = new NetSceneRequestManager();
        private readonly NetLocalPlayerTracker _localPlayer = new NetLocalPlayerTracker();
        private readonly NetRemotePlayerProxyManager _visualProxies = new NetRemotePlayerProxyManager();
        private readonly RemotePlayerTargetProxyManager _targetProxies = new RemotePlayerTargetProxyManager(); // P3-A2: host-only enemy-targetable proxies
        private readonly Gameplay.ClientPlayerHitProxyManager _ffHitProxies = new Gameplay.ClientPlayerHitProxyManager(); // FF-1: client-only friendly-fire hit proxies
        internal static readonly Gameplay.RemotePlayerRegistryManager PlayerRegistry = new Gameplay.RemotePlayerRegistryManager(); // Plan B: host-only headless Player registry + activation
        private readonly System.Collections.Generic.List<UnityEngine.Vector3> _remoteInterestScratch = new System.Collections.Generic.List<UnityEngine.Vector3>(); // P1: reused per snapshot tick
        private readonly HashSet<string> _receivedEnemyDeathEvents = new HashSet<string>();
        private readonly HashSet<string> _receivedClientEnemyDeathClaims = new HashSet<string>();
        private float _lastPlayerVisualSendTime;
        private float _lastLevelSeedPollTime;
        private float _lastEnemyStateSnapshotSendTime;
        private float _lastEnemyStateSnapshotSendErrorLogTime;
        private float _lastInterestFeedLogAt; // RB4 diag throttle
        private bool _enemyStateSnapshotPacketClampWarningShown;
        private int   _playerVisualSequence;
        private int   _enemyStateSnapshotSequence;
        private bool  _manualFollowKeyWarningShown;
        // Item ids per peer link (Session.NetItemIdSeam): a peer has a policy from its handshake until it leaves.
        private readonly Session.NetItemIdSeam _itemIds = new Session.NetItemIdSeam();
        // SR-3: what each compared peer's content looked like next to this machine's (host: per client; client: the host
        // under Session.NetItemIdSeam.HostLink). Present exactly as long as that peer's item-id policy.
        private readonly Dictionary<string, Session.SessionContentComparison> _contentComparisons = new Dictionary<string, Session.SessionContentComparison>();
        // SR-3 (client): the requirements this machine presented in the handshake request of the current connection.
        // The host's answer is compared against these same entries, so both ends judge one and the same exchange.
        private Session.SessionRequirementEntry[] _presentedRequirements = Array.Empty<Session.SessionRequirementEntry>();
        // SR-4 (client): the host's player name from the handshake, for the message shown once the player decided to join.
        private string _hostDisplayName = "";
        // SR-3 (client): the join is being given up. Nothing more is processed from the host; CoopConnection stops this
        // service on its next tick (never from inside the network poll that noticed the reason).
        private bool _abortingJoin;
        // Phase 4.4.0-O3-B: Host world roster
        private float _lastWorldRosterSendTime;
        private int   _lastWorldRosterSentRevision = -1;

        public void Start(NetMode mode)
        {
            _mode = mode;
            NetClientLoadGate.SetMode(mode);
            _sessions.Clear();
            _runStates.Clear();
            _sceneRequests.Clear();
            _localPlayer.Clear();
            _visualProxies.Clear();
            Gameplay.PlayerHeldWeaponManager.Reset();
            Gameplay.RemoteShotSound.ResetLoops();
            _targetProxies.Clear();
            PlayerRegistry.Clear();
            _receivedEnemyDeathEvents.Clear();
            _receivedClientEnemyDeathClaims.Clear();
            _peerIds.Clear();
            _itemIds.ClearAll();
            _contentComparisons.Clear();
            _presentedRequirements = Array.Empty<Session.SessionRequirementEntry>();
            _abortingJoin = false;
            _clients.Clear();
            _hostPeer = null;
            _lastPingTime = 0f;
            _lastStatusTime = 0f;
            _lastRunStateSendTime = 0f;
            _nextClientReconnectTime = 0f;
            _clientReconnectAttempts = 0;
            _clientConnectInProgress = false;
            _lastPlayerVisualSendTime = 0f;
            _lastLevelSeedPollTime = 0f;
            _lastEnemyStateSnapshotSendTime = 0f;
            _lastEnemyStateSnapshotSendErrorLogTime = 0f;
            _enemyStateSnapshotPacketClampWarningShown = false;
            _playerVisualSequence = 0;
            _enemyStateSnapshotSequence = 0;
            _snapshotChunkBytesMax = 0;
            _snapshotChunkSplit = 0;
            _snapshotChunkTooLargeRejected = 0;
            _snapshotChunkSendFailed = 0;
            _manualFollowKeyWarningShown = false;
            NetLoadBarrier.Reset();
            NetClientJoinFlow.Reset();
            Vote.CoopVoteManager.Reset(); // VOTE-1: no stale vote carries into a fresh session
            NetLinkState.InitFromConfig();
            Gameplay.Boss.NetBossEncounterManager.Reset();
            Gameplay.Boss.BossDynamicSpawnManifest.Reset();
            Gameplay.TeamMarks.TeamMarkManager.Reset();

            _listener = new EventBasedNetListener();
            _listener.ConnectionRequestEvent += OnConnectionRequest;
            _listener.PeerConnectedEvent     += OnPeerConnected;
            _listener.NetworkReceiveEvent    += OnNetworkReceive;
            _listener.PeerDisconnectedEvent  += OnPeerDisconnected;

            _net = new NetManager(_listener) { AutoRecycle = true, ChannelsCount = ChannelCount };

            if (mode == NetMode.Host)
            {
                _sessions.RegisterLocalHost(Plugin.Cfg.PlayerName.Value, ModInfo.Version, Now(), LocalPlayerKey.Value);
                _runStates.SetLocalIdentity("host", Plugin.Cfg.PlayerName.Value);
                CoopDevAuthority.OnHostStarted(); // DEV-1: mod owns dev mode from room creation
                _net.Start(Plugin.Cfg.HostPort.Value);
                NetLogger.Info($"[Net] Host started on port {Plugin.Cfg.HostPort.Value}");
                NetLogger.Info($"[Session] Host session ready: {_sessions.FormatStatus()}");
                if (Plugin.Cfg.EnableHostSceneAuthority.Value)
                    NetLogger.Info("[SceneAuthority] Host scene authority enabled (metadata-only, warning-only).");
                if (Plugin.Cfg.EnableHostSceneRequestProtocol.Value)
                    NetLogger.Info("[SceneRequest] HostSceneRequest protocol enabled (request/ack/refused only; no auto-load).");
                if (Plugin.Cfg.EnableLevelSeedAuthority.Value)
                    NetLogger.Info("[LevelSeed] Host level seed authority enabled (metadata/probe based).");
                if (Plugin.Cfg.EnableRemotePlayerVisualProxy.Value)
                    NetLogger.Info("[RemotePlayer] Visual proxy enabled (local-only GameObjects, no gameplay sync).");
                if (Plugin.Cfg.EnableHostEnemyDeathEventMirror.Value)
                    NetLogger.Info("[EnemyDeathMirror] Host enemy death event mirror enabled (host sends NPC death events).");
                if (Plugin.Cfg.EnableClientEnemyDeathClaim.Value)
                    NetLogger.Info($"[ClientDeathClaim] Host client enemy death claim receive enabled (apply={Plugin.Cfg.ApplyReceivedClientEnemyDeathClaimsOnHost.Value}).");
                if (Plugin.Cfg.EnableHostEnemyStateSnapshotMirror.Value)
                    NetLogger.Info($"[EnemyStateMirror] Host enemy state snapshot mirror enabled (rate={Plugin.Cfg.EnemyStateSnapshotSendRateHz.Value}Hz, apply={Plugin.Cfg.ApplyReceivedEnemyStateSnapshots.Value}).");
                if (Plugin.Cfg.EnableCoopPlayerDownedRevive.Value)
                    NetLogger.Info($"[PlayerLife] Host co-op downed/revive enabled (timeout={Plugin.Cfg.PlayerDownedRescueTimeoutSeconds.Value}s, reviveHold={Plugin.Cfg.PlayerReviveHoldSeconds.Value}s, reviveDistance={Plugin.Cfg.PlayerReviveDistance.Value}m).");
            }
            else
            {
                _runStates.SetLocalIdentity("client-local", Plugin.Cfg.PlayerName.Value);
                _net.Start();
                if (Plugin.Cfg.EnableHostSceneAuthority.Value)
                    NetLogger.Info("[SceneAuthority] Client will treat host scene metadata as authoritative (warning-only).");
                if (Plugin.Cfg.EnableHostSceneRequestProtocol.Value)
                    NetLogger.Info("[SceneRequest] ClientSceneAck/Refused protocol enabled (reply-only; no auto-load).");
                if (Plugin.Cfg.EnableManualClientSceneFollow.Value)
                    NetLogger.Info($"[SceneFollow] Manual client scene follow enabled. Press {Plugin.Cfg.ManualClientSceneFollowKey.Value} after HostSceneRequest.");
                if (Plugin.Cfg.EnableLevelSeedAuthority.Value)
                    NetLogger.Info("[LevelSeed] Client will compare host level seed when known.");
                if (Plugin.Cfg.EnableRemotePlayerVisualProxy.Value)
                    NetLogger.Info("[RemotePlayer] Visual proxy enabled (local-only GameObjects, no gameplay sync).");
                if (Plugin.Cfg.EnableHostEnemyDeathEventMirror.Value)
                    NetLogger.Info($"[EnemyDeathMirror] Client enemy death event mirror receive enabled (apply={Plugin.Cfg.ApplyReceivedEnemyDeathEvents.Value}).");
                if (Plugin.Cfg.EnableClientEnemyDeathClaim.Value)
                    NetLogger.Info("[ClientDeathClaim] Client enemy death claim send enabled (local NPC deaths are reported to Host for safe authoritative apply).");
                if (Plugin.Cfg.EnableHostEnemyStateSnapshotMirror.Value)
                    NetLogger.Info($"[EnemyStateMirror] Client enemy state snapshot mirror receive enabled (apply={Plugin.Cfg.ApplyReceivedEnemyStateSnapshots.Value}).");
                if (Plugin.Cfg.EnableCoopPlayerDownedRevive.Value)
                    NetLogger.Info($"[PlayerLife] Client co-op downed/revive enabled (timeout={Plugin.Cfg.PlayerDownedRescueTimeoutSeconds.Value}s, reviveHold={Plugin.Cfg.PlayerReviveHoldSeconds.Value}s, reviveDistance={Plugin.Cfg.PlayerReviveDistance.Value}m).");
                ConnectToHost(initial: true);
            }
        }

        /// <summary>One-line human-readable connection state for the connect UI.</summary>
        public string GetConnectionSummary()
        {
            if (_mode == NetMode.Host)
            {
                string steamSuffix = CoopConnection.SteamHostingEnabled
                    ? UI.CoopLoc.Get("connect.summary.steamSuffix", " (Steam invites open)") : "";
                return UI.CoopLoc.Format("connect.summary.hosting",
                    "Hosting on port {port}{steam} — {n} player(s) connected",
                    ("port", Plugin.Cfg.HostPort.Value.ToString()),
                    ("steam", steamSuffix),
                    ("n", _sessions.RemoteConnectedCount.ToString()));
            }
            if (_mode == NetMode.Client)
            {
                string label = _connectTargetOverride?.Label ?? $"{Plugin.Cfg.HostAddress.Value}:{Plugin.Cfg.HostPort.Value}";
                return _hostPeer != null
                    ? UI.CoopLoc.Format("connect.summary.connectedHost", "Connected to host {label}", ("label", label))
                    : UI.CoopLoc.Format("connect.summary.connecting", "Connecting to {label}…", ("label", label));
            }
            return UI.CoopLoc.Get("connect.summary.off", "Off");
        }

        /// <summary>UI-3c: one display line per known session (name + slot + state) for the connect page's live
        /// player list, host first. Empty when off. Read-only — per-player ping and kick are deferred (see
        /// CoopUiPlan §7).</summary>
        public IReadOnlyList<string> GetPlayerRows()
        {
            var rows = new List<string>();
            if (_mode == NetMode.Off) return rows;
            foreach (var s in _sessions.Sessions.OrderBy(s => s.Slot))
            {
                string who = string.IsNullOrWhiteSpace(s.PlayerName) ? s.PeerId : s.PlayerName;
                string you = s.IsLocal ? " (you)" : "";
                rows.Add($"{who}{you} — slot {s.Slot} — {s.State}");
            }
            return rows;
        }

        public void Stop()
        {
            // WID-6: before anything of the session goes (the local peer id lives in _runStates): the synced pickups go
            // back to being single objects of this world (host) or leave it (client).
            if (_mode == NetMode.Host) Gameplay.WorldPickupManager.OnHostingEnded(LocalPeerId);
            else if (_mode == NetMode.Client) Gameplay.WorldPickupManager.OnHostLinkEnded(LocalPeerId);
            _net?.Stop();
            _net      = null;
            _listener = null;
            _hostPeer = null;
            NetClientLoadGate.SetMode(NetMode.Off);
            // Deliberately NOT cleared: NetGenerationInputCapture. Its snapshots are derived purely from LOCAL
            // generation events (GoToLevel/SwitchLevelRoutine/ResetContext) and describe the level that is STILL
            // loaded — their lifecycle follows the level, not the networking session, and each new generation
            // supersedes them. Clearing here was the Log469 wedge: a host who had started+stopped any networking
            // (a join attempt, a re-created room) while sitting in the hub lost the hub's finalized snapshot,
            // could never re-finalize without a level load, and then every hub scene request deferred forever
            // (missing-finalized-hub-seed, autoLoad=False) — joining clients were never pulled in.
            NetLoadBarrier.Reset();
            NetClientJoinFlow.LeaveSession("networking stopped");
            NetClientJoinFlow.Reset();
            NetLinkState.ResetClient("networking stopped");
            NetHostTransitionGuard.Reset();
            Gameplay.Boss.NetBossEncounterManager.Reset();
            Gameplay.Boss.BossDynamicSpawnManifest.Reset();
            Gameplay.TeamMarks.TeamMarkManager.Reset();
            NetGameplayProbeManager.DropDeferredHostLevelData(); // LA-1
            _clientConnectInProgress = false;
            _nextClientReconnectTime = 0f;
            _clientReconnectAttempts = 0;
            _lastEnemyStateSnapshotSendTime = 0f;
            _lastEnemyStateSnapshotSendErrorLogTime = 0f;
            _enemyStateSnapshotPacketClampWarningShown = false;
            _enemyStateSnapshotSequence = 0;
            _manualFollowKeyWarningShown = false;
            _lastWorldRosterSendTime = 0f;
            _lastWorldRosterSentRevision = -1;
            _clients.Clear();
            _peerIds.Clear();
            _itemIds.ClearAll();
            _contentComparisons.Clear();
            _sessions.Clear();
            _runStates.Clear();
            _sceneRequests.Clear();
            _localPlayer.Clear();
            _visualProxies.Clear();
            Gameplay.PlayerHeldWeaponManager.Reset();
            Gameplay.RemoteShotSound.ResetLoops();
            _targetProxies.Clear();
            PlayerRegistry.Clear();
            _receivedEnemyDeathEvents.Clear();
            _receivedClientEnemyDeathClaims.Clear();
            NetSessionSettings.ResetSession();
            Gameplay.ClientHitTracker.Reset();       // HR-2: every outstanding hit resolves (Lost) before the session goes
            Gameplay.RemoteHitResolver.ResetSession();
            Gameplay.HostKillCredit.ResetSession();       // GU111-10: kill credits belong to this session's units
            Gameplay.NetRunStatsManager.ResetSession(); // RS-7: a run left unfinished is not carried into the next session
            NetRunStatsClientCache.ResetSequence();
            Gameplay.CompanionSyncManager.ResetSession(); // CMP-2: queued companion requests belong to this session
            Gameplay.SummonSyncManager.ResetSession();    // HR-13: summon owners and request budgets belong to this session
            Gameplay.AmbushSyncManager.ResetSession();    // GU111-9: released ambushers and pending trips belong to this session
            Vote.CoopVoteManager.Reset(); // VOTE-1: clear any in-flight vote
            CoopDevAuthority.OnSessionEnded("networking stopped"); // DEV-1: back to solo → follow local entitlement
            Gameplay.NetPlayerLifeManager.OnSessionEnded("networking stopped"); // DR-8: a downed player stands up
            _ffHitProxies.Clear();
            _arrivalCatchUpSent.Clear(); // WID-7, RJ-2
            _sessionSettingsRevision = 0;
        }

        /// <summary>Must be called every frame from Plugin.Update().</summary>
        public void Tick()
        {
            _net?.PollEvents();
            CoopDevAuthority.TickReassert(Now()); // DEV-1: keep GameManager.DeveloperMode pinned to the session decision
            Vote.CoopVoteManager.HostTick(Now());  // VOTE-1: drive the tally clock (host) ...
            Vote.CoopVoteManager.TickInput(Now()); // ... and read Y/N casts (both roles)
            NetClientLoadGate.UpdateNetState(_mode, _hostPeer != null);
            NetClientLoadGate.Tick();
            HandleClientLoadGateRequestTimer();
            HandleClientReconnectTimer();
            HandleManualClientSceneFollowInput();
            HandlePingTimer();
            HandleLevelSeedPollTimer();
            HandleRunStateTimer();
            HandleRemotePlayerVisualProxyTimer();
            HandleEnemyStateSnapshotTimer();
            HandleWorldRosterTimer();
            if (_mode == NetMode.Host) NetLoadBarrier.Tick();
            _visualProxies.Tick(
                UnityEngine.Time.deltaTime,
                Now(),
                Plugin.Cfg.RemotePlayerVisualTimeoutSeconds.Value,
                Plugin.Cfg.RemotePlayerVisualInterpolationSpeed.Value,
                Plugin.Cfg.RemotePlayerVisualSnapDistance.Value);
            // P3-A2: host maintains enemy-targetable Unit proxies at each remote player (so enemies aggro clients).
            if (_mode == NetMode.Host)
                _targetProxies.Tick(_visualProxies, Now(), Plugin.Cfg.RemotePlayerVisualTimeoutSeconds.Value);

            // Plan B: host registers each remote player in GameManager.Players (native detection) and feeds the
            // remote-position buffer the NpcUpdateManager.LateUpdate activation postfix reads.
            if (_mode == NetMode.Host)
                PlayerRegistry.Tick(_visualProxies, Now(), Plugin.Cfg.RemotePlayerVisualTimeoutSeconds.Value);
            // Symmetric activation: the CLIENT feeds the same buffer from its remote-player proxies (host + other clients)
            // so enemies near them wake on the client too (no ghost registry — its enemies are host-driven puppets).
            else if (_mode == NetMode.Client)
                Gameplay.RemotePlayerRegistryManager.RefreshActivationBuffer(_visualProxies, Now(), Plugin.Cfg.RemotePlayerVisualTimeoutSeconds.Value);

            // FF-1: client-only friendly-fire hit proxies. Called unconditionally — it self-gates on mode + the
            // session FF setting, so it also tears down when the host flips the toggle off or the mode changes.
            _ffHitProxies.Tick(_visualProxies, Now(), Plugin.Cfg.RemotePlayerVisualTimeoutSeconds.Value);

            // GU111-2: the feature ticks below run through TickGuard, so one that throws (or cannot JIT on a new game
            // build) no longer skips the ones after it in this frame. Order and conditions are unchanged.
            // WS-2: broadcast local held weapon on change + rebuild/attach remote weapon models.
            if (_mode != NetMode.Off)
            {
                try { Gameplay.PlayerHeldWeaponManager.Tick(_visualProxies); }
                catch (Exception ex) { TickGuard.Report("PlayerHeldWeapon", ex); }
            }
            // WS-SND-2: stop a teammate's beam loop once their proxy is no longer shown here.
            TickGuard.Run("RemoteShotSound.Loops", Gameplay.RemoteShotSound.TickLoops);

            // World item-drop sync: drain queued pickup removals (AddItem + remove-from-world) on the main thread.
            if (_mode != NetMode.Off)
                TickGuard.Run("WorldPickup", Gameplay.WorldPickupManager.Tick);

            // CMP-2: host spawns the companions clients asked for once it and the client's stand-in are in that level.
            if (_mode == NetMode.Host)
                TickGuard.Run("CompanionSync", Gameplay.CompanionSyncManager.Tick);

            // GU111-9: client asks again for ambush trips the host has not answered, and applies the host's ambushes
            // when it links (again).
            if (_mode == NetMode.Client)
                TickGuard.Run("AmbushSync.Client", Gameplay.AmbushSyncManager.TickClient);

            // TD-1: ship each target dummy's coalesced damage batch once its window elapses (bounds the rate under
            // high fire-rate weapons).
            if (_mode != NetMode.Off)
                TickGuard.Run("TargetDummySync", Gameplay.TargetDummySyncManager.Tick);

            // EM-3: host broadcasts the Endless wave/XP/stage state (self-gates to Host + an active Endless run).
            if (_mode != NetMode.Off)
            {
                TickGuard.Run("Endless.HostTick", Gameplay.EndlessSyncManager.HostTick);
                TickGuard.Run("EndlessCard.HostTick", Gameplay.EndlessCardManager.HostTick);     // EM-6b: broadcast the host-rolled shared card set when the panel opens
                TickGuard.Run("EndlessCard.ClientTick", Gameplay.EndlessCardManager.ClientTick); // EM-6b-2: verify the client's replayed roll against the manifest
                TickGuard.Run("EndlessCardVote.HostTick", Gameplay.EndlessCardVoteManager.HostTick);   // EM-6b-3a: drive the shared card-vote timeout/keepalive/end
                TickGuard.Run("EndlessCardVote.FrameTick", Gameplay.EndlessCardVoteManager.FrameTick); // EM-6b-3a: advance the tie-break raffle + apply the winner (both ends)
            }

            // EM-5b: detect the local player reaching a shared XP pickup and request its collection (both roles).
            if (_mode != NetMode.Off)
            {
                TickGuard.Run("Endless.PickupTick", Gameplay.EndlessSyncManager.PickupTick);
                TickGuard.Run("Endless.ForceCollectTick", Gameplay.EndlessSyncManager.ForceCollectTick); // EM-5c: home Independent-mode award orbs to the local player
            }

            // WS-3: give remote proxies a billboard body (visual only). Priest sprite body takes priority; NPC-prefab body
            // is the fallback (only used if the sprite body is disabled/unavailable).
            if (_mode != NetMode.Off)
            {
                try
                {
                    if (Plugin.Cfg.EnableRemotePlayerSpriteBody.Value)
                        Gameplay.RemotePlayerSpriteBody.SyncProxyBodies(_visualProxies);
                    else if (Plugin.Cfg.EnableRemotePlayerNpcBody.Value)
                        Gameplay.RemotePlayerBodyManager.SyncProxyBodies(_visualProxies);
                }
                catch (Exception ex) { TickGuard.Report("RemotePlayerBody", ex); }
            }

            // PK-3: the safe-teleport guard needs the local player's live position to know when a teleported enemy may
            // become solid again. Unconditional and cheap — a field write, no allocation.
            if (_localPlayer.HasTransform && _localPlayer.LocalTransform != null)
                Gameplay.NetGameplayProbeManager.SetLocalPlayerWorldPosition(_localPlayer.LocalTransform.position);

            HandleStatusTimer();
        }

        /// <summary>Physics-step update. Soft player-vs-player collision nudges the local player's RIGIDBODY out of
        /// overlap here (FixedUpdate) so it doesn't fight/desync the Rigidbody-based CMF controller (which caused the
        /// twitching when we moved the transform in Update).</summary>
        public void FixedTick()
        {
            if (Plugin.Cfg.EnableRemotePlayerProxyCollision.Value && Plugin.Cfg.RemotePlayerCollisionSoft.Value
                && _localPlayer.HasTransform && _localPlayer.LocalTransform != null)
            {
                _visualProxies.ApplySoftCollision(
                    _localPlayer.LocalTransform,
                    Plugin.Cfg.RemotePlayerSoftCollisionRadius.Value,
                    Plugin.Cfg.RemotePlayerSoftCollisionPushSpeed.Value,
                    UnityEngine.Time.fixedDeltaTime);
            }
        }

        // ---- item-id seam ----

        /// <summary>The name the item-id seam knows a transport peer by: its session peer id on the host, the host
        /// link on a client. Null for a peer that has not completed the handshake, which the seam treats as unknown.</summary>
        private string? ItemIdPeerKey(NetPeer? peer)
        {
            if (peer == null) return null;
            if (_mode == NetMode.Host) return _peerIds.TryGetValue(peer, out var id) ? id : null;
            // A client knows the host as a session peer from HandshakeAccepted on; that registration is the one
            // record of "the handshake completed" on this side.
            return peer == _hostPeer && _peerIds.ContainsKey(peer) ? Session.NetItemIdSeam.HostLink : null;
        }

        /// <summary>Whether a pickup of this item is one the session can mirror at all. The host keeps every pickup
        /// and decides per peer when it sends. A client's only link is to the host: without a completed handshake
        /// nothing it drops can be shared, whatever the item, and with one the seam decides whether this item can
        /// leave over that link. A pickup that cannot be shared exists on the client's machine alone.</summary>
        internal bool CanMirrorItemId(int itemId)
        {
            if (_mode != NetMode.Client) return true;
            string? link = ItemIdPeerKey(_hostPeer);
            return link != null && _itemIds.CanLeaveOver(link, itemId);
        }

        // ---- client reconnect timer ----

        // STEAM-2: when set, ConnectToHost/GetConnectionSummary target this instead of the configured Direct-IP
        // HostAddress/HostPort — used for a Steam join, where the real destination is a local SteamRelayBridge
        // loopback port. Null (the default) preserves today's Direct-IP behavior exactly.
        private (string Address, int Port, string Label, bool SteamRelay)? _connectTargetOverride;

        /// <summary>Must be called (if at all) before <see cref="Start"/> for a Client session. See
        /// <see cref="_connectTargetOverride"/>. <paramref name="steamRelay"/> marks the target as a local
        /// SteamRelayBridge loopback port, which widens the LiteNetLib connect window (see
        /// <see cref="ConnectToHost"/>).</summary>
        public void SetConnectTarget(string address, int port, string displayLabel, bool steamRelay = false)
            => _connectTargetOverride = (address, port, displayLabel, steamRelay);

        private void ConnectToHost(bool initial)
        {
            if (_net == null || _mode != NetMode.Client) return;
            if (_hostPeer != null || _clientConnectInProgress) return;

            _clientConnectInProgress = true;
            _clientReconnectAttempts++;

            string address = _connectTargetOverride?.Address ?? Plugin.Cfg.HostAddress.Value;
            int port = _connectTargetOverride?.Port ?? Plugin.Cfg.HostPort.Value;

            // A Steam join's first datagram is what triggers the underlying P2P session negotiation (NAT punch /
            // SDR relay), which can take several seconds cold — longer than LiteNetLib's default connect window
            // (10 attempts × 0.5s). The first attempt then died mid-negotiation and the 5s reconnect backoff made
            // even a healthy Steam join take ~10s (Log464). Widen the window for a Steam target so the same
            // connect request simply rides through the negotiation and completes the moment the tunnel opens.
            // Direct IP keeps the default (a dead LAN target should fail fast).
            _net.MaxConnectAttempts = (_connectTargetOverride?.SteamRelay ?? false) ? 30 : 10;

            _net.Connect(address, port, Plugin.Cfg.ConnectionKey.Value);

            if (initial)
                NetLogger.Info($"[Net] Client connecting to {address}:{port}");
            else
                NetLogger.Info($"[Net] Client reconnecting to {address}:{port} attempt={_clientReconnectAttempts}");
        }

        private void HandleClientReconnectTimer()
        {
            if (_mode != NetMode.Client || _net == null) return;
            if (_abortingJoin) return; // the service is about to be stopped
            if (_hostPeer != null || _clientConnectInProgress) return;

            float now = Now();
            if (now < _nextClientReconnectTime) return;

            _nextClientReconnectTime = now + 5f;
            ConnectToHost(initial: false);
        }

        // ---- ping timer ----

        private void HandlePingTimer()
        {
            if (_mode == NetMode.Off || _net == null) return;
            float now = Now();
            if (now - _lastPingTime < Plugin.Cfg.SendPingIntervalSeconds.Value) return;
            _lastPingTime = now;
            SendPingToAll();
        }

        private void SendPingToAll()
        {
            var w = NetMessage.For(NetMessageType.Ping);
            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients) peer.Send(w, DeliveryMethod.Unreliable);
            }
            else if (_hostPeer != null)
            {
                _hostPeer.Send(w, DeliveryMethod.Unreliable);
            }
        }

        private void HandleStatusTimer()
        {
            if (_mode == NetMode.Off || _net == null) return;
            float now = Now();
            if (now - _lastStatusTime < 30f) return;
            _lastStatusTime = now;

            string authority = Plugin.Cfg.EnableHostSceneAuthority.Value ? $" {_runStates.FormatAuthorityStatus(_mode)}" : "";
            string sceneReq = Plugin.Cfg.EnableHostSceneRequestProtocol.Value ? $" {_sceneRequests.FormatStatus()}" : "";
            string visual = Plugin.Cfg.EnableRemotePlayerVisualProxy.Value ? $" {_localPlayer.FormatStatus()} {_visualProxies.FormatStatus()}" : "";

            string chunkStats = _mode == NetMode.Host
                ? $" snapshotChunkBytesMax={_snapshotChunkBytesMax} snapshotChunkSplit={_snapshotChunkSplit} snapshotChunkTooLarge={_snapshotChunkTooLargeRejected} snapshotChunkSendFailed={_snapshotChunkSendFailed}"
                : "";
            if (_mode == NetMode.Host)
                NetLogger.Info($"[Net] Status: mode=Host peers={_clients.Count} {NetLinkState.FormatStatus()} {_sessions.FormatStatus()} {_runStates.FormatStatus()}{authority}{sceneReq}{visual}{chunkStats} runStateSync[{NetGenerationInputCapture.FormatRunStateSyncCounters()}] {NetLoadBarrier.FormatStatus()} loadBarrier[{NetLoadBarrier.FormatCounters()}] hubReturn[{NetSceneFollowDiag.FormatHubReturn()}] transition[{NetGenerationInputCapture.FormatTransitionCounters()}] graphId[{NetSceneFollowDiag.FormatGraphIdentity()}] boss[{Gameplay.Boss.NetBossEncounterManager.FormatCounters()}] bossSpawn[{Gameplay.Boss.BossDynamicSpawnManifest.FormatCounters()}]");
            else
            {
                string latestHostTarget = _sceneRequests.HasLastHostRequestTarget(out var lastReq) ? lastReq.TargetSceneKey() : "";
                NetLogger.Info($"[Net] Status: mode=Client connected={(_hostPeer != null)} {NetLinkState.FormatStatus()} {_sessions.FormatStatus()} {_runStates.FormatStatus()}{authority}{sceneReq}{visual} runStateSync[{NetGenerationInputCapture.FormatRunStateSyncCounters()}] {NetClientJoinFlow.FormatStatus(latestHostTarget)} joinFlow[{NetClientJoinFlow.FormatCounters()}] SessionReturn[{NetClientLoadGate.FormatSessionReturnCounters()}] hubReturn[{NetSceneFollowDiag.FormatHubReturn()}] transition[{NetGenerationInputCapture.FormatTransitionCounters()}] graphId[{NetSceneFollowDiag.FormatGraphIdentity()}] boss[{Gameplay.Boss.NetBossEncounterManager.FormatCounters()}] bossSpawn[{Gameplay.Boss.BossDynamicSpawnManifest.FormatCounters()}] loadGate[{NetClientLoadGate.FormatCounters()}]");
            }
        }

        // ---- run/scene state metadata ----

        public void ReportLocalGoToLevel(string chapterName, int levelIndex, string loadingMode, string spawnIdentifier)
        {
            if (!Plugin.Cfg.EnableRunStateNegotiation.Value) return;
            _localPlayer.Clear();
            _visualProxies.Clear();
            Gameplay.PlayerHeldWeaponManager.Reset();
            Gameplay.RemoteShotSound.ResetLoops();
            _targetProxies.Clear();
            PlayerRegistry.Clear();
            _receivedEnemyDeathEvents.Clear();
            _receivedClientEnemyDeathClaims.Clear();
            _enemyStateSnapshotSequence = 0;
            _lastEnemyStateSnapshotSendTime = 0f;
            _lastEnemyStateSnapshotSendErrorLogTime = 0f;
            _playerVisualSequence = 0;

            var state = _runStates.UpdateLocalGoToLevel(chapterName, levelIndex, loadingMode, spawnIdentifier, Now());
            // 5.4-E: clear boss registry/dedup on level change. fullSession:false preserves per-encounter state keyed by
            // chapter:level:seed (room membership / fight-committed) so a same-level GoToLevel churn doesn't drop it
            // (Log134); a genuine level change still clears it via OnLevelChanged's runScope comparison.
            Gameplay.Boss.NetBossEncounterManager.Reset(fullSession: false);
            Gameplay.Boss.BossDynamicSpawnManifest.Reset(); // 5.4-E4: clear dynamic spawn manifest on level change
            NetLogger.Info($"[RunState] Local GoToLevel: {state.ToCompactString()} mode={loadingMode} spawn={spawnIdentifier}");
            SendLocalRunStateToConnectedPeers();
            TrySendClientSceneAckForLastHostRequest("local GoToLevel");
        }

        public void ReportLocalGameState(string gameState)
        {
            if (!Plugin.Cfg.EnableRunStateNegotiation.Value) return;
            var state = _runStates.UpdateLocalGameState(gameState, Now());
            if (Plugin.Cfg.EnableDebugLog.Value)
                NetLogger.Debug($"[RunState] Local GameState: {state.ToCompactString()}");
            SendLocalRunStateToConnectedPeers();
            TrySendClientSceneAckForLastHostRequest("local GameState");
        }

        public void ReportLocalClearLevel()
        {
            if (!Plugin.Cfg.EnableRunStateNegotiation.Value) return;
            _runStates.UpdateLocalClearLevel(Now());
            _localPlayer.Clear();
            _visualProxies.Clear();
            Gameplay.PlayerHeldWeaponManager.Reset();
            Gameplay.RemoteShotSound.ResetLoops();
            _targetProxies.Clear();
            PlayerRegistry.Clear();
            _receivedEnemyDeathEvents.Clear();
            _receivedClientEnemyDeathClaims.Clear();
            _enemyStateSnapshotSequence = 0;
            _lastEnemyStateSnapshotSendTime = 0f;
            _lastEnemyStateSnapshotSendErrorLogTime = 0f;
            if (Plugin.Cfg.EnableDebugLog.Value)
                NetLogger.Debug("[RunState] Local ClearLevel observed; local player/proxies cleared");
            SendLocalRunStateToConnectedPeers();
        }

        public void ReportLocalLevelSeed(int seed, string generatorName)
        {
            if (!Plugin.Cfg.EnableRunStateNegotiation.Value) return;
            if (!Plugin.Cfg.EnableLevelSeedAuthority.Value) return;
            if (_runStates.LocalState.HasLevelSeed && _runStates.LocalState.LevelSeed == seed) return;

            var state = _runStates.UpdateLocalLevelSeed(seed, generatorName, Now());
            _visualProxies.HideAll();
            NetLogger.Info($"[LevelSeed] Local level seed captured: generator={generatorName} seed={seed} state={state.ToCompactString()}");
            SendLocalRunStateToConnectedPeers();
            SendHostSceneRequestsForDriftedClients();
            TrySendClientSceneAckForLastHostRequest("local LevelSeed");
        }

        public void ReportLocalPlayerObject(object player)
        {
            if (!Plugin.Cfg.EnableRemotePlayerVisualProxy.Value) return;
            if (_localPlayer.TrySetLocalPlayerObject(player, out var description))
                NetLogger.Info($"[RemotePlayer] Local player transform captured: {description}");
            else if (Plugin.Cfg.EnableDebugLog.Value)
                NetLogger.Debug("[RemotePlayer] Local player transform capture failed");
        }

        public NetRunState GetLocalRunStateSnapshot()
        {
            return _runStates.LocalState.Clone();
        }

        /// <summary>Phase PF-0: local-vs-remote scene+seed convergence summary for the boss pre-fight probe.</summary>
        public string FormatBossConvergence(out bool allConverged)
        {
            return _runStates.FormatBossConvergence(out allConverged, out _, out _);
        }

        /// <summary>Phase 5.4-E: current network role, used by the Boss encounter manager.</summary>
        public NetMode Mode => _mode;

        // ---- Phase 5.4-E Boss encounter authority ----

        internal void SendClientBossStartRequest(Gameplay.Boss.NetClientBossStartRequest req)
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (req == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientBossStartRequest);
                Gameplay.Boss.NetBossEncounterCodec.WriteRequest(w, req);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[BossEncounter] failed to send ClientBossStartRequest: {ex.Message}");
            }
        }

        internal void BroadcastHostBossEncounterStart(Gameplay.Boss.NetBossEncounterState state)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (state == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostBossEncounterStart);
                    Gameplay.Boss.NetBossEncounterCodec.WriteState(w, state);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex)
                {
                    NetLogger.Warn($"[BossEncounter] failed to send HostBossEncounterStart: {ex.Message}");
                }
            }
        }

        private void HandleClientBossStartRequest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadRequest(reader, out var req))
            {
                NetLogger.Warn("[BossEncounter] malformed ClientBossStartRequest packet");
                return;
            }
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            req.ClientPeerId = peerId;
            Gameplay.Boss.NetBossEncounterManager.HandleClientBossStartRequest(req, peerId);
        }

        private void HandleHostBossEncounterStart(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadState(reader, out var state))
            {
                NetLogger.Warn("[BossEncounter] malformed HostBossEncounterStart packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostBossEncounterStart(state);
        }

        // ---- Phase 5.4-E3 Boss dialog commit + boss state ----

        internal void SendClientBossDialogCommitRequest(Gameplay.Boss.NetBossDialogCommit msg)
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientBossDialogCommitRequest);
                Gameplay.Boss.NetBossEncounterCodec.WriteDialogCommit(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[BossDialogCommit] failed to send request: {ex.Message}"); }
        }

        internal void BroadcastHostBossDialogCommit(Gameplay.Boss.NetBossDialogCommit msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostBossDialogCommit);
                    Gameplay.Boss.NetBossEncounterCodec.WriteDialogCommit(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[BossDialogCommit] failed to broadcast: {ex.Message}"); }
            }
        }

        internal void BroadcastHostBossState(Gameplay.Boss.NetBossState msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostBossState);
                    Gameplay.Boss.NetBossEncounterCodec.WriteBossState(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[BossState] failed to broadcast: {ex.Message}"); }
            }
        }

        // EMP-3a: stream the Emperor phase-1 worm head to clients (high-rate, unreliable — latest-wins).
        internal void BroadcastEmperorWormHead(float x, float y, float z, float rotY, float tailHp, int seq)
        {
            if (_mode != NetMode.Host || _net == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostEmperorWormHead);
                    w.Put(x); w.Put(y); w.Put(z); w.Put(rotY); w.Put(tailHp); w.Put(seq);
                    peer.Send(w, DeliveryMethod.Unreliable);
                }
                catch (Exception ex) { NetLogger.Warn($"[EmperorWormHead] broadcast failed: {ex.Message}"); }
            }
        }

        private void HandleEmperorWormHead(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            try
            {
                float x = reader.GetFloat(); float y = reader.GetFloat(); float z = reader.GetFloat();
                float rotY = reader.GetFloat(); float tailHp = reader.GetFloat(); int seq = reader.GetInt();
                Gameplay.Boss.NetEmperorWormSync.OnHeadReceived(new UnityEngine.Vector3(x, y, z), rotY, tailHp, seq);
            }
            catch (Exception ex) { NetLogger.Warn($"[EmperorWormHead] malformed packet: {ex.Message}"); }
        }

        // EMP-3b: discrete, reliable — a section was destroyed on the host worm; the client mirrors it exactly once.
        internal void BroadcastEmperorWormSectionDestroy(int seq)
        {
            if (_mode != NetMode.Host || _net == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostEmperorWormSectionDestroy);
                    w.Put(seq);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[EmperorWorm] section-destroy broadcast failed: {ex.Message}"); }
            }
        }

        private void HandleEmperorWormSectionDestroy(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            try
            {
                int seq = reader.GetInt();
                Gameplay.Boss.NetEmperorWormSync.OnSectionDestroyReceived(seq);
            }
            catch (Exception ex) { NetLogger.Warn($"[EmperorWorm] malformed section-destroy packet: {ex.Message}"); }
        }

        // EMP-3c: one-shot terminal death — the client mirrors the real DeathAnimation coroutine (which itself
        // drives the phase-1 -> phase-2 handoff via EmperorBossFightHelper.StartPhase2()).
        internal void BroadcastEmperorWormDeath(int seq)
        {
            if (_mode != NetMode.Host || _net == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostEmperorWormDeath);
                    w.Put(seq);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[EmperorWorm] death broadcast failed: {ex.Message}"); }
            }
        }

        private void HandleEmperorWormDeath(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            try
            {
                int seq = reader.GetInt();
                Gameplay.Boss.NetEmperorWormSync.OnDeathReceived(seq);
            }
            catch (Exception ex) { NetLogger.Warn($"[EmperorWorm] malformed death packet: {ex.Message}"); }
        }

        // EMP-4: client → host "my player picked the Emperor fight-start option". Host commits authoritatively.
        internal void SendClientEmperorFightStart()
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientEmperorFightStart);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[EmperorWorm] failed to send fight-start request: {ex.Message}"); }
        }

        private void HandleClientEmperorFightStart(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            try { Gameplay.Boss.NetEmperorWormSync.HostOnClientFightStartRequest(); }
            catch (Exception ex) { NetLogger.Warn($"[EmperorWorm] fight-start request handling failed: {ex.Message}"); }
        }

        // EMP-4: host → clients "commit — start the worm now". Every client starts its local worm in step.
        internal void BroadcastEmperorFightStart()
        {
            if (_mode != NetMode.Host || _net == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostEmperorFightStart);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[EmperorWorm] fight-start broadcast failed: {ex.Message}"); }
            }
        }

        private void HandleEmperorFightStart(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            try { Gameplay.Boss.NetEmperorWormSync.OnFightStartCommitReceived(); }
            catch (Exception ex) { NetLogger.Warn($"[EmperorWorm] fight-start commit handling failed: {ex.Message}"); }
        }

        // ================================================================ EMP-6b: Emperor phase-2 spider

        // EMP-6b: stream the spider body transform (+ waypoint indices) to clients (high-rate, unreliable).
        internal void BroadcastEmperorSpiderTransform(float x, float y, float z, float rotY, int wp, int tgt, float hp, int seq)
        {
            if (_mode != NetMode.Host || _net == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostEmperorSpiderTransform);
                    w.Put(x); w.Put(y); w.Put(z); w.Put(rotY); w.Put(wp); w.Put(tgt); w.Put(hp); w.Put(seq);
                    peer.Send(w, DeliveryMethod.Unreliable);
                }
                catch (Exception ex) { NetLogger.Warn($"[EmperorSpider] transform broadcast failed: {ex.Message}"); }
            }
        }

        private void HandleEmperorSpiderTransform(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            try
            {
                float x = reader.GetFloat(); float y = reader.GetFloat(); float z = reader.GetFloat();
                float rotY = reader.GetFloat(); int wp = reader.GetInt(); int tgt = reader.GetInt();
                float hp = reader.GetFloat(); int seq = reader.GetInt();
                Gameplay.Boss.NetEmperorSpiderSync.OnTransformReceived(new UnityEngine.Vector3(x, y, z), rotY, wp, tgt, hp, seq);
            }
            catch (Exception ex) { NetLogger.Warn($"[EmperorSpider] malformed transform packet: {ex.Message}"); }
        }

        // EMP-6b fight-start (dialog) gate — client requests, host commits + broadcasts.
        internal void SendClientEmperorSpiderFightStart()
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientEmperorSpiderFightStart);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[EmperorSpider] failed to send fight-start request: {ex.Message}"); }
        }

        private void HandleClientEmperorSpiderFightStart(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            // EMP-6g: the requesting client is the P2 fight-starter — resolve its peerId so late arrivals can be pulled to it.
            string requesterPeerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            try { Gameplay.Boss.NetEmperorSpiderSync.HostOnClientFightStartRequest(requesterPeerId); }
            catch (Exception ex) { NetLogger.Warn($"[EmperorSpider] fight-start request handling failed: {ex.Message}"); }
        }

        internal void BroadcastEmperorSpiderFightStart(string starterPeerId)
        {
            if (_mode != NetMode.Host || _net == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostEmperorSpiderFightStart);
                    w.Put(starterPeerId ?? ""); // EMP-6g: who started the fight (late-arrival teleport target)
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[EmperorSpider] fight-start broadcast failed: {ex.Message}"); }
            }
        }

        private void HandleEmperorSpiderFightStart(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            try
            {
                string starterPeerId = reader.GetString(); // EMP-6g
                Gameplay.Boss.NetEmperorSpiderSync.OnFightStartCommitReceived(starterPeerId);
            }
            catch (Exception ex) { NetLogger.Warn($"[EmperorSpider] fight-start commit handling failed: {ex.Message}"); }
        }

        // EMP-6b: discrete mechanic / death event — client replays the native method exactly once.
        internal void BroadcastEmperorSpiderEvent(int eventCode, int seq)
        {
            if (_mode != NetMode.Host || _net == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostEmperorSpiderEvent);
                    w.Put(eventCode); w.Put(seq);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[EmperorSpider] event broadcast failed: {ex.Message}"); }
            }
        }

        private void HandleEmperorSpiderEvent(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            try
            {
                int eventCode = reader.GetInt(); int seq = reader.GetInt();
                Gameplay.Boss.NetEmperorSpiderSync.OnEventReceived(eventCode, seq);
            }
            catch (Exception ex) { NetLogger.Warn($"[EmperorSpider] malformed event packet: {ex.Message}"); }
        }

        private void HandleClientBossDialogCommitRequest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadDialogCommit(reader, out var msg))
            {
                NetLogger.Warn("[BossDialogCommit] malformed ClientBossDialogCommitRequest packet");
                return;
            }
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            Gameplay.Boss.NetBossEncounterManager.HandleClientBossDialogCommitRequest(msg, peerId);
        }

        private void HandleHostBossDialogCommit(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadDialogCommit(reader, out var msg))
            {
                NetLogger.Warn("[BossDialogCommit] malformed HostBossDialogCommit packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostBossDialogCommit(msg);
        }

        private void HandleHostBossState(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadBossState(reader, out var msg))
            {
                NetLogger.Warn("[BossState] malformed HostBossState packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostBossState(msg);
        }

        // ---- Phase RM: room-membership substrate ----
        internal void SendClientRoomEnter(Gameplay.Boss.NetClientRoomEnter msg)
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientRoomEnter);
                Gameplay.Boss.NetBossEncounterCodec.WriteRoomEnter(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[RoomMembership] failed to send ClientRoomEnter: {ex.Message}"); }
        }

        internal void BroadcastHostRoomMembership(Gameplay.Boss.NetHostRoomMembership msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostRoomMembership);
                    Gameplay.Boss.NetBossEncounterCodec.WriteRoomMembership(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[RoomMembership] failed to broadcast: {ex.Message}"); }
            }
        }

        private void HandleClientRoomEnter(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadRoomEnter(reader, out var msg))
            {
                NetLogger.Warn("[RoomMembership] malformed ClientRoomEnter packet");
                return;
            }
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            Gameplay.Boss.NetBossEncounterManager.HandleClientRoomEnter(msg, peerId);
        }

        private void HandleHostRoomMembership(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadRoomMembership(reader, out var msg))
            {
                NetLogger.Warn("[RoomMembership] malformed HostRoomMembership packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostRoomMembership(msg);
        }

        // Phase RT3-Cousin-arms: enumerate every in-scene remote player's world position (recent, same-scene). Used
        // client-side to spawn visual-only arm mud balls toward team-mates (the client has no ghost Units for them).
        internal void ForEachRemotePlayerPosition(System.Action<UnityEngine.Vector3> action)
        {
            if (action == null) return;
            _visualProxies.ForEachInScenePlayer((peerId, pos) => action(pos), Now(), Plugin.Cfg.RemotePlayerVisualTimeoutSeconds.Value);
        }

        // Phase RT3-Cousin-arms-Room: same enumeration but carrying each remote player's peerId, so the arm group-attack
        // can skip out-of-room players (room membership is keyed by peerId).
        internal void ForEachRemotePlayerPositionWithPeer(System.Action<string, UnityEngine.Vector3> action)
        {
            if (action == null) return;
            _visualProxies.ForEachInScenePlayer(action, Now(), Plugin.Cfg.RemotePlayerVisualTimeoutSeconds.Value);
        }

        // F4-MISSILE D2: same enumeration but handing each remote player's visual TRANSFORM — a live target for
        // the boss's ghost visual missiles (tracks what this end sees of that player). Works on BOTH ends (the host shows
        // client proxies too).
        internal void ForEachRemotePlayerTransform(System.Action<string, UnityEngine.Transform> action)
        {
            if (action == null) return;
            _visualProxies.ForEachInScenePlayerTransform(action, Now(), Plugin.Cfg.RemotePlayerVisualTimeoutSeconds.Value);
        }

        internal void BroadcastHostBossDynamicSpawn(Gameplay.Boss.NetBossDynamicSpawn msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostBossDynamicSpawn);
                    Gameplay.Boss.NetBossEncounterCodec.WriteDynamicSpawn(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[BossSpawn] failed to broadcast: {ex.Message}"); }
            }
        }

        private void HandleHostBossDynamicSpawn(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadDynamicSpawn(reader, out var msg))
            {
                NetLogger.Warn("[BossSpawn] malformed HostBossDynamicSpawn packet");
                return;
            }
            Gameplay.Boss.BossDynamicSpawnManifest.HandleHostBossDynamicSpawn(msg);
        }

        internal void SendClientBossHitRequest(Gameplay.Boss.NetClientBossHitRequest req)
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || req == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientBossHitRequest);
                Gameplay.Boss.NetBossEncounterCodec.WriteBossHit(w, req);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[BossDamage] failed to send ClientBossHitRequest: {ex.Message}"); }
        }

        private void HandleClientBossHitRequest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadBossHit(reader, out var req))
            {
                NetLogger.Warn("[BossDamage] malformed ClientBossHitRequest packet");
                return;
            }
            // Only a registered session peer: this report re-fires projectiles at players.
            if (!_peerIds.TryGetValue(peer, out var peerId)) return;
            Gameplay.Boss.NetBossEncounterManager.HandleClientBossHitRequest(req, peerId);
        }

        internal void BroadcastHostBossHitVisual(Gameplay.Boss.NetHostBossHitVisual msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostBossHitVisual);
                    Gameplay.Boss.NetBossEncounterCodec.WriteBossHitVisual(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[BossDamage] failed to broadcast hit visual: {ex.Message}"); }
            }
        }

        private void HandleHostBossHitVisual(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadBossHitVisual(reader, out var msg))
            {
                NetLogger.Warn("[BossDamage] malformed HostBossHitVisual packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostBossHitVisual(msg);
        }

        internal void BroadcastHostBossDiscreteEvent(Gameplay.Boss.NetBossDiscreteEvent msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostBossDiscreteEvent);
                    Gameplay.Boss.NetBossEncounterCodec.WriteDiscreteEvent(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[CousinPool] failed to broadcast discrete event: {ex.Message}"); }
            }
        }

        private void HandleHostBossDiscreteEvent(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadDiscreteEvent(reader, out var msg))
            {
                NetLogger.Warn("[CousinPool] malformed HostBossDiscreteEvent packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostBossDiscreteEvent(msg);
        }

        // ST-1: client→host on-hit status modifiers (weapon enchantment) against a host-bound puppet enemy.
        internal void SendClientUnitStatusRequest(Gameplay.NetClientUnitStatusRequest req)
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null || req == null || !HostAcceptedUs) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientUnitStatusRequest);
                Gameplay.NetUnitStatusCodec.WriteClientRequest(w, req);
                _hostPeer.Send(w, CombatChannel, DeliveryMethod.ReliableOrdered); // HR-6: same channel as the hit it precedes
            }
            catch (Exception ex) { NetLogger.Warn($"[UnitStatus] failed to send ClientUnitStatusRequest: {ex.Message}"); }
        }

        private void HandleClientUnitStatusRequest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetUnitStatusCodec.TryReadClientRequest(reader, out var req))
            {
                NetLogger.Warn("[UnitStatus] malformed ClientUnitStatusRequest packet");
                return;
            }
            // HR-6: refuse a peer that has not completed the handshake (on its own channel a status request can now
            // overtake the HandshakeRequest); the applier must be that peer's stand-in, never a guess.
            if (!_peerIds.TryGetValue(peer, out var peerId))
            {
                NetLogger.Warn($"[UnitStatus] Ignoring status request from unregistered peer {peer.Address}");
                return;
            }
            Gameplay.UnitStatusSyncManager.HandleClientStatusRequest(req, peerId);
        }

        // ST-2: host→all clients status start/end edge on a roster-bound enemy.
        internal void BroadcastHostUnitStatus(Gameplay.NetHostUnitStatusState state)
        {
            if (_mode != NetMode.Host || _net == null || state == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostUnitStatusState);
                    Gameplay.NetUnitStatusCodec.WriteHostState(w, state);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[UnitStatus] failed to send HostUnitStatusState: {ex.Message}"); }
            }
        }

        private void HandleHostUnitStatusState(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetUnitStatusCodec.TryReadHostState(reader, out var state))
            {
                NetLogger.Warn("[UnitStatus] malformed HostUnitStatusState packet");
                return;
            }
            Gameplay.UnitStatusSyncManager.ApplyHostUnitStatus(state);
        }

        // CG-1a: host→all corpse gib mirror.
        internal void BroadcastHostCorpseGib(Gameplay.NetHostCorpseGib msg)
        {
            if (_mode != NetMode.Host || _net == null || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostCorpseGib);
                    Gameplay.NetHostCorpseGibCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[CorpseGib] failed to send HostCorpseGib: {ex.Message}"); }
            }
        }

        private void HandleHostCorpseGib(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetHostCorpseGibCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[CorpseGib] malformed HostCorpseGib packet");
                return;
            }
            Gameplay.CorpseGibSyncManager.ApplyHostCorpseGib(msg);
        }

        // PK-2: client→host desert-pike ambush request (the host has no camera rig for a remote player, see NetClientPikeJump).
        internal void SendClientPikeJump(Gameplay.Boss.NetClientPikeJump msg)
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientPikeJump);
                Gameplay.Boss.NetBossEncounterCodec.WriteClientPikeJump(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[PikeJumpSync] failed to send ClientPikeJump: {ex.Message}"); }
        }

        private void HandleClientPikeJump(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadClientPikeJump(reader, out var msg))
            {
                NetLogger.Warn("[PikeJumpSync] malformed ClientPikeJump packet");
                return;
            }
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            Gameplay.Boss.NetBossEncounterManager.HandleClientPikeJumpRequest(msg, peerId);
        }

        // Phase 5.4-F5: Lucia eye defeat authority.
        internal void SendClientLuciaEyeReport(Gameplay.Boss.NetLuciaEyeReport req)
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || req == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientLuciaEyeReport);
                Gameplay.Boss.NetBossEncounterCodec.WriteLuciaEyeReport(w, req);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[LuciaEye] failed to send ClientLuciaEyeReport: {ex.Message}"); }
        }

        private void HandleClientLuciaEyeReport(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadLuciaEyeReport(reader, out var req))
            {
                NetLogger.Warn("[LuciaEye] malformed ClientLuciaEyeReport packet");
                return;
            }
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            Gameplay.Boss.NetBossEncounterManager.HandleClientLuciaEyeReport(req, peerId);
        }

        internal void BroadcastHostLuciaEyeState(Gameplay.Boss.NetLuciaEyeState msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostLuciaEyeState);
                    Gameplay.Boss.NetBossEncounterCodec.WriteLuciaEyeState(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[LuciaEye] failed to broadcast eye state: {ex.Message}"); }
            }
        }

        private void HandleHostLuciaEyeState(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadLuciaEyeState(reader, out var msg))
            {
                NetLogger.Warn("[LuciaEye] malformed HostLuciaEyeState packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostLuciaEyeState(msg);
        }

        // Phase 5.4-F6: Lucia terminal death authority.
        internal void BroadcastHostLuciaDeath(Gameplay.Boss.NetLuciaDeath msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostLuciaDeath);
                    Gameplay.Boss.NetBossEncounterCodec.WriteLuciaDeath(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[LuciaDeath] failed to broadcast death: {ex.Message}"); }
            }
        }

        private void HandleHostLuciaDeath(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadLuciaDeath(reader, out var msg))
            {
                NetLogger.Warn("[LuciaDeath] malformed HostLuciaDeath packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostLuciaDeath(msg);
        }

        // Phase 5.4-G2: Witch phase revision authority.
        internal void BroadcastHostWitchPhase(Gameplay.Boss.NetWitchPhase msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostWitchPhase);
                    Gameplay.Boss.NetBossEncounterCodec.WriteWitchPhase(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[WitchPhase] failed to broadcast phase: {ex.Message}"); }
            }
        }

        private void HandleHostWitchPhase(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadWitchPhase(reader, out var msg))
            {
                NetLogger.Warn("[WitchPhase] malformed HostWitchPhase packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostWitchPhase(msg);
        }

        // Phase 5.4-G5: Witch Phase 2 dome manifest + hit result.
        internal void BroadcastHostWitchP2Manifest(Gameplay.Boss.NetWitchP2Manifest msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostWitchP2Manifest);
                    Gameplay.Boss.NetBossEncounterCodec.WriteWitchP2Manifest(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[WitchP2] failed to broadcast manifest: {ex.Message}"); }
            }
        }

        private void HandleHostWitchP2Manifest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadWitchP2Manifest(reader, out var msg))
            {
                NetLogger.Warn("[WitchP2] malformed HostWitchP2Manifest packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostWitchP2Manifest(msg);
        }

        internal void BroadcastHostWitchP2Result(Gameplay.Boss.NetWitchP2Result msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostWitchP2Result);
                    Gameplay.Boss.NetBossEncounterCodec.WriteWitchP2Result(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[WitchP2] failed to broadcast result: {ex.Message}"); }
            }
        }

        private void HandleHostWitchP2Result(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableBossEncounterSync.Value) return;
            if (!Gameplay.Boss.NetBossEncounterCodec.TryReadWitchP2Result(reader, out var msg))
            {
                NetLogger.Warn("[WitchP2] malformed HostWitchP2Result packet");
                return;
            }
            Gameplay.Boss.NetBossEncounterManager.HandleHostWitchP2Result(msg);
        }

        // Phase 5.5-RT1: runtime spawn sync.
        internal void BroadcastHostRuntimeSpawn(Gameplay.NetRuntimeSpawn msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostRuntimeSpawn);
                    Gameplay.NetRuntimeSpawnCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[RuntimeSpawn] failed to broadcast: {ex.Message}"); }
            }
        }

        private void HandleHostRuntimeSpawn(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetRuntimeSpawnCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[RuntimeSpawn] malformed HostRuntimeSpawn packet");
                return;
            }
            Gameplay.RuntimeSpawnManager.HandleHostRuntimeSpawn(msg);
        }

        // Phase EM-3: Endless wave/XP/stage state sync (host → all clients).
        internal void BroadcastHostEndlessWaveState(Gameplay.NetEndlessWaveState msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.EndlessWaveState);
                    Gameplay.NetEndlessWaveStateCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[Endless] failed to broadcast wave state: {ex.Message}"); }
            }
        }

        private void HandleHostEndlessWaveState(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetEndlessWaveStateCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessWaveState packet");
                return;
            }
            Gameplay.EndlessSyncManager.ApplyHostWaveState(msg);
        }

        // Phase EM-5: Endless XP drop (host → all clients).
        internal void BroadcastHostEndlessXpDrop(Gameplay.NetEndlessXpDrop msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.EndlessXpDrop);
                    Gameplay.NetEndlessXpDropCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[Endless] failed to broadcast xp drop: {ex.Message}"); }
            }
        }

        private void HandleHostEndlessXpDrop(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetEndlessXpDropCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessXpDrop packet");
                return;
            }
            Gameplay.EndlessSyncManager.ApplyDrop(msg);
        }

        // EM-5b: client → host, "my player reached pickup DropId — award it" (first-collector-wins).
        internal void SendEndlessXpCollectRequest(int dropId)
        {
            if (_mode != NetMode.Client || _hostPeer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.EndlessXpCollectRequest);
                Gameplay.NetEndlessXpCollectCodec.Write(w, new Gameplay.NetEndlessXpCollect { DropId = dropId });
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[Endless] failed to send xp collect request: {ex.Message}"); }
        }

        private void HandleEndlessXpCollectRequest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetEndlessXpCollectCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessXpCollectRequest packet");
                return;
            }
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            Gameplay.EndlessSyncManager.HostHandleCollectRequest(msg.DropId, peerId);
        }

        // EM-5b: host → all, "pickup DropId was collected by CollectorPeerId" (remove orbs + apply reward).
        internal void BroadcastHostEndlessXpCollected(Gameplay.NetEndlessXpCollect msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.EndlessXpCollected);
                    Gameplay.NetEndlessXpCollectCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[Endless] failed to broadcast xp collected: {ex.Message}"); }
            }
        }

        private void HandleEndlessXpCollected(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetEndlessXpCollectCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessXpCollected packet");
                return;
            }
            Gameplay.EndlessSyncManager.ApplyCollected(msg);
        }

        // EM req 2: client → host, "I entered/left Independent-mode card selection" (host suppresses my ghost as a target).
        internal void SendEndlessCardSelect(bool selecting)
        {
            if (_mode != NetMode.Client || _hostPeer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.EndlessCardSelect);
                Gameplay.NetEndlessCardSelectCodec.Write(w, new Gameplay.NetEndlessCardSelect { Selecting = selecting });
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[Endless] failed to send card-select state: {ex.Message}"); }
        }

        private void HandleEndlessCardSelect(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetEndlessCardSelectCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessCardSelect packet");
                return;
            }
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            Gameplay.EndlessSyncManager.SetPeerCardSelectInvuln(peerId, msg.Selecting);
        }

        // EM-6b: host → all, the N cards the host rolled for one shared card-select event.
        internal void BroadcastHostEndlessCardManifest(Gameplay.NetEndlessCardManifest msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.EndlessCardManifest);
                    Gameplay.NetEndlessCardManifestCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[Endless] failed to broadcast card manifest: {ex.Message}"); }
            }
        }

        private void HandleEndlessCardManifest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetEndlessCardManifestCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessCardManifest packet");
                return;
            }
            Gameplay.EndlessCardManager.ApplyManifest(msg);
        }

        // EM-7e: host → all, one card-spawned non-unit interactable (chest / storage / service station) to mirror.
        internal void BroadcastHostEndlessInteractable(Gameplay.NetEndlessInteractable msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Outbound(ItemIdPeerKey(peer)));
                if (routed == null) continue; // its fixed item does not cross to this peer
                try
                {
                    var w = NetMessage.For(NetMessageType.EndlessInteractable);
                    Gameplay.NetEndlessInteractableCodec.Write(w, routed);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[Endless] failed to broadcast interactable: {ex.Message}"); }
            }
        }

        private void HandleEndlessInteractable(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetEndlessInteractableCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessInteractable packet");
                return;
            }
            var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
            if (routed == null) return;
            Gameplay.EndlessInteractableManager.ApplyMirror(routed);
        }

        // IND-1: client → host, route a locally-picked Independent-mode companion to the host.
        internal void SendEndlessWorldCard(Gameplay.NetEndlessWorldCard msg)
        {
            if (_mode != NetMode.Client || _hostPeer == null || msg == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.EndlessWorldCard);
                Gameplay.NetEndlessWorldCardCodec.Write(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[Endless] failed to send world card: {ex.Message}"); }
        }

        // CMP-2: client → host, the local player's Dark Lamp companion.
        internal void SendCompanionSpawnRequest(Gameplay.NetCompanionSpawnRequest msg)
        {
            if (_mode != NetMode.Client || _hostPeer == null || msg == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.CompanionSpawnRequest);
                Gameplay.NetCompanionSpawnRequestCodec.Write(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[Companion] failed to send companion request: {ex.Message}"); }
        }

        private void HandleCompanionSpawnRequest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetCompanionSpawnRequestCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Companion] malformed CompanionSpawnRequest packet");
                return;
            }
            // Only a peer that finished the handshake has a session id; a request from anything else is not a player's.
            if (!_peerIds.TryGetValue(peer, out var peerId) || string.IsNullOrEmpty(peerId)) return;
            Gameplay.CompanionSyncManager.HostHandleRequest(peerId, msg);
        }

        // HR-13: client → host, the local player's Cryo Snakes or Teslacold.
        internal void SendSummonSpawnRequest(Gameplay.NetSummonSpawnRequest msg)
        {
            if (_mode != NetMode.Client || _hostPeer == null || msg == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.SummonSpawnRequest);
                Gameplay.NetSummonSpawnRequestCodec.Write(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[Summons] failed to send summon request: {ex.Message}"); }
        }

        private void HandleSummonSpawnRequest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetSummonSpawnRequestCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Summons] malformed SummonSpawnRequest packet");
                return;
            }
            // Only a peer that finished the handshake has a session id; a request from anything else is not a player's.
            if (!_peerIds.TryGetValue(peer, out var peerId) || string.IsNullOrEmpty(peerId)) return;
            Gameplay.SummonSyncManager.HostHandleRequest(peerId, msg);
        }

        private void HandleEndlessWorldCard(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetEndlessWorldCardCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessWorldCard packet");
                return;
            }
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            Gameplay.EndlessWorldCardManager.HostHandleWorldCard(peerId, msg);
        }

        // EM-6b-2: host → all, the pre-roll card RNG + selection state so the client reproduces identical 3D cards.
        internal void BroadcastHostEndlessCardRoll(Gameplay.NetEndlessCardRoll msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.EndlessCardRoll);
                    Gameplay.NetEndlessCardRollCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[Endless] failed to broadcast card roll: {ex.Message}"); }
            }
        }

        private void HandleEndlessCardRoll(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetEndlessCardRollCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessCardRoll packet");
                return;
            }
            Gameplay.EndlessCardManager.ApplyCardRoll(msg);
        }

        // EM-6b-3a: host → all, the authoritative shared card-vote snapshot (tally + resolved index).
        internal void BroadcastHostEndlessCardVoteState(Gameplay.NetEndlessCardVoteState msg)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.EndlessCardVoteState);
                    Gameplay.NetEndlessCardVoteStateCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[Endless] failed to broadcast card vote state: {ex.Message}"); }
            }
        }

        private void HandleEndlessCardVoteState(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetEndlessCardVoteStateCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessCardVoteState packet");
                return;
            }
            Gameplay.EndlessCardVoteManager.ClientApplySnapshot(msg);
        }

        // EM-6b-3a: client → host, "my player cast a vote for this ordinary card index".
        internal void SendEndlessCardVoteCast(int cardEventId, int votedIndex, byte kind)
        {
            if (_mode != NetMode.Client || _hostPeer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.EndlessCardVoteCast);
                Gameplay.NetEndlessCardVoteCastCodec.Write(w, new Gameplay.NetEndlessCardVoteCast { CardEventId = cardEventId, VotedIndex = votedIndex, Kind = kind });
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[Endless] failed to send card vote cast: {ex.Message}"); }
        }

        private void HandleEndlessCardVoteCast(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetEndlessCardVoteCastCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Endless] malformed EndlessCardVoteCast packet");
                return;
            }
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            if (msg.Kind == 1)
                Gameplay.EndlessCardVoteManager.HostHandleBanishCast(peerId, msg.CardEventId, msg.VotedIndex);
            else
                Gameplay.EndlessCardVoteManager.HostHandleCast(peerId, msg.CardEventId, msg.VotedIndex);
        }

        // ----------------------------------------------------------------- Phase 5.6-WS player weapon bullet sync

        // Called on the FIRING peer (via NetGameplaySyncBridge). Stamps identity + scene context, then routes the event
        // (Client → Host; Host → all clients). The firing peer never replays locally — it already has the real bullets.
        internal void BroadcastLocalPlayerWeaponFire(Gameplay.NetPlayerWeaponFire msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnablePlayerWeaponSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            // RS-1: this fires on the FIRING peer — when that peer is the Host itself, this is the Host's own shot.
            // A sound-only trigger pull (WS-SND-1, Count 0) fired no bullets and was never counted as a shot.
            if (msg.Count > 0) Gameplay.NetRunStatsManager.RecordShotFired(msg.PeerId);

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendPlayerWeaponFire(peer, msg, _itemIds.Outbound(ItemIdPeerKey(peer)));
            }
            else if (_hostPeer != null)
            {
                SendPlayerWeaponFire(_hostPeer, msg, _itemIds.Outbound(ItemIdPeerKey(_hostPeer)));
            }
        }

        private void SendPlayerWeaponFire(NetPeer peer, Gameplay.NetPlayerWeaponFire msg, Session.ItemIdRoute route)
        {
            var routed = Session.ItemIdMessageFilter.Apply(msg, route);
            if (routed == null) return; // the item it is about does not cross to this peer
            try
            {
                var w = NetMessage.For(NetMessageType.PlayerWeaponFire);
                Gameplay.NetPlayerWeaponFireCodec.Write(w, routed);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[PlayerWeaponFire] failed to send: {ex.Message}");
            }
        }

        private void HandlePlayerWeaponFire(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnablePlayerWeaponSync.Value) return;
            if (!Gameplay.NetPlayerWeaponFireCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[PlayerWeaponFire] malformed PlayerWeaponFire packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[PlayerWeaponFire] ignoring fire from unregistered peer {peer.Address}");
                    return;
                }
                msg.PeerId = peerId;
                // RS-8: a shot from another level is not this run's (the same check as a destructible's).
                if (msg.Count > 0 && msg.MatchesScene(_runStates.LocalState)) Gameplay.NetRunStatsManager.RecordShotFired(peerId);

                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                    Gameplay.PlayerWeaponFireManager.Replay(routed);

                RelayPlayerWeaponFireToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never replay my own barrage
                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                    Gameplay.PlayerWeaponFireManager.Replay(routed);
            }
        }

        private void RelayPlayerWeaponFireToOtherClients(NetPeer sourcePeer, Gameplay.NetPlayerWeaponFire msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendPlayerWeaponFire(client, msg, _itemIds.Relay(ItemIdPeerKey(sourcePeer), ItemIdPeerKey(client)));
            }
        }

        // ---------------------------------------------------------------- Phase 5.7-BR destructible (Breakable) break
        // Same topology as PlayerWeaponFire: the peer that broke a destructible reports it; the Host stamps the PeerId,
        // mirrors it locally (if in the same scene) and relays to all other clients. The firing peer never mirrors its own.

        internal void BroadcastLocalBreakableBreak(Gameplay.NetBreakableBreak msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableBreakableSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            // RS-1: this fires on the peer that broke it — when that's the Host itself, this is the Host's own break.
            // RS-7: only a break the player caused counts (not an enemy's explosion or a rolling barrel).
            if (msg.ByPlayer) Gameplay.NetRunStatsManager.RecordDestructibleDestroyed(msg.PeerId, msg.StatsKey);

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendBreakableBreak(peer, msg);
            }
            else if (_hostPeer != null)
            {
                SendBreakableBreak(_hostPeer, msg);
            }
        }

        private void SendBreakableBreak(NetPeer peer, Gameplay.NetBreakableBreak msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.BreakableBreak);
                Gameplay.NetBreakableBreakCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[BreakableBreak] failed to send: {ex.Message}");
            }
        }

        private void HandleBreakableBreak(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableBreakableSync.Value) return;
            if (!Gameplay.NetBreakableBreakCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[BreakableBreak] malformed BreakableBreak packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[BreakableBreak] ignoring break from unregistered peer {peer.Address}");
                    return;
                }
                msg.PeerId = peerId;

                if (msg.MatchesScene(_runStates.LocalState))
                {
                    // RS-7: a break from another level is not this run's; one the player didn't cause is nobody's.
                    if (msg.ByPlayer) Gameplay.NetRunStatsManager.RecordDestructibleDestroyed(peerId, msg.StatsKey);
                    Gameplay.BreakableBreakManager.ApplyRemoteBreak(msg);
                }

                RelayBreakableBreakToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never mirror my own break
                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.BreakableBreakManager.ApplyRemoteBreak(msg);
            }
        }

        private void RelayBreakableBreakToOtherClients(NetPeer sourcePeer, Gameplay.NetBreakableBreak msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendBreakableBreak(client, msg);
            }
        }

        // ---------------------------------------------------------------- HZ-2 throwable-effect sync
        // Same topology as BreakableBreak: the peer that threw + broke a throwable reports it; the Host stamps the PeerId,
        // mirrors it locally (same scene) and relays to all other clients. The throwing peer never mirrors its own.

        internal void BroadcastLocalThrowableEffect(Gameplay.NetThrowableEffect msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableThrowableEffectSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendThrowableEffect(peer, msg, _itemIds.Outbound(ItemIdPeerKey(peer)));
            }
            else if (_hostPeer != null)
            {
                SendThrowableEffect(_hostPeer, msg, _itemIds.Outbound(ItemIdPeerKey(_hostPeer)));
            }
        }

        private void SendThrowableEffect(NetPeer peer, Gameplay.NetThrowableEffect msg, Session.ItemIdRoute route)
        {
            var routed = Session.ItemIdMessageFilter.Apply(msg, route);
            if (routed == null) return; // the item it is about does not cross to this peer
            try
            {
                var w = NetMessage.For(NetMessageType.ThrowableEffect);
                Gameplay.NetThrowableEffectCodec.Write(w, routed);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ThrowableEffect] failed to send: {ex.Message}");
            }
        }

        private void HandleThrowableEffect(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableThrowableEffectSync.Value) return;
            if (!Gameplay.NetThrowableEffectCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[ThrowableEffect] malformed ThrowableEffect packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[ThrowableEffect] ignoring throw from unregistered peer {peer.Address}");
                    return;
                }
                msg.PeerId = peerId;

                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                    Gameplay.ThrowableEffectManager.ApplyRemoteThrowableEffect(routed);

                RelayThrowableEffectToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never mirror my own throw
                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                    Gameplay.ThrowableEffectManager.ApplyRemoteThrowableEffect(routed);
            }
        }

        private void RelayThrowableEffectToOtherClients(NetPeer sourcePeer, Gameplay.NetThrowableEffect msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendThrowableEffect(client, msg, _itemIds.Relay(ItemIdPeerKey(sourcePeer), ItemIdPeerKey(client)));
            }
        }

        // ---------------------------------------------------------------- HZ-3 throwable in-flight body sync
        // Same topology as ThrowableEffect; broadcast at release so peers render the flight arc (visual only).

        internal void BroadcastLocalThrowableFlight(Gameplay.NetThrowableFlight msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableThrowableEffectSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendThrowableFlight(peer, msg, _itemIds.Outbound(ItemIdPeerKey(peer)));
            }
            else if (_hostPeer != null)
            {
                SendThrowableFlight(_hostPeer, msg, _itemIds.Outbound(ItemIdPeerKey(_hostPeer)));
            }
        }

        private void SendThrowableFlight(NetPeer peer, Gameplay.NetThrowableFlight msg, Session.ItemIdRoute route)
        {
            var routed = Session.ItemIdMessageFilter.Apply(msg, route);
            if (routed == null) return; // the item it is about does not cross to this peer
            try
            {
                var w = NetMessage.For(NetMessageType.ThrowableFlight);
                Gameplay.NetThrowableFlightCodec.Write(w, routed);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ThrowableEffect] flight failed to send: {ex.Message}");
            }
        }

        private void HandleThrowableFlight(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableThrowableEffectSync.Value) return;
            if (!Gameplay.NetThrowableFlightCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[ThrowableEffect] malformed ThrowableFlight packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId)) return;
                msg.PeerId = peerId;

                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                    Gameplay.ThrowableEffectManager.ApplyRemoteThrowFlight(routed);

                RelayThrowableFlightToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never render my own flight
                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                    Gameplay.ThrowableEffectManager.ApplyRemoteThrowFlight(routed);
            }
        }

        private void RelayThrowableFlightToOtherClients(NetPeer sourcePeer, Gameplay.NetThrowableFlight msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendThrowableFlight(client, msg, _itemIds.Relay(ItemIdPeerKey(sourcePeer), ItemIdPeerKey(client)));
            }
        }

        // ---------------------------------------------------------------- K-1 projectile-path throwable (ThrowingKnives)
        // Same topology as PlayerWeaponFire / ThrowableFlight: throwing peer never replays its own; Client→Host→relay.
        internal void BroadcastLocalThrowableProjectile(Gameplay.NetThrowableProjectile msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnablePlayerThrowableProjectileSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendThrowableProjectile(peer, msg, _itemIds.Outbound(ItemIdPeerKey(peer)));
            }
            else if (_hostPeer != null)
            {
                SendThrowableProjectile(_hostPeer, msg, _itemIds.Outbound(ItemIdPeerKey(_hostPeer)));
            }
        }

        private void SendThrowableProjectile(NetPeer peer, Gameplay.NetThrowableProjectile msg, Session.ItemIdRoute route)
        {
            var routed = Session.ItemIdMessageFilter.Apply(msg, route);
            if (routed == null) return; // the item it is about does not cross to this peer
            try
            {
                var w = NetMessage.For(NetMessageType.ThrowableProjectile);
                Gameplay.NetThrowableProjectileCodec.Write(w, routed);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ThrowableProjectile] failed to send: {ex.Message}");
            }
        }

        private void HandleThrowableProjectile(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnablePlayerThrowableProjectileSync.Value) return;
            if (!Gameplay.NetThrowableProjectileCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[ThrowableProjectile] malformed ThrowableProjectile packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId)) return;
                msg.PeerId = peerId;

                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                    Gameplay.ThrowableProjectileManager.ApplyRemoteThrow(routed);

                RelayThrowableProjectileToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never replay my own knife
                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                    Gameplay.ThrowableProjectileManager.ApplyRemoteThrow(routed);
            }
        }

        private void RelayThrowableProjectileToOtherClients(NetPeer sourcePeer, Gameplay.NetThrowableProjectile msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendThrowableProjectile(client, msg, _itemIds.Relay(ItemIdPeerKey(sourcePeer), ItemIdPeerKey(client)));
            }
        }

        // ---------------------------------------------------------------- SL-2 shared-loot chest (host-authoritative)
        // ChestOpenRequest is client→host only; ChestOpened is host→all clients only.
        internal void SendChestOpenRequest(Gameplay.NetChestOpen msg)
        {
            if (_net == null || msg == null) return;
            if (_mode != NetMode.Client || _hostPeer == null) return; // only a client requests; the host opens locally

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            SendChest(_hostPeer, NetMessageType.ChestOpenRequest, msg);
        }

        internal void BroadcastChestOpened(Gameplay.NetChestOpen msg)
        {
            if (_net == null || msg == null) return;
            if (_mode != NetMode.Host) return; // only the host broadcasts an opened chest

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            foreach (var peer in _clients.ToArray())
                SendChest(peer, NetMessageType.ChestOpened, msg);
        }

        private void SendChest(NetPeer peer, NetMessageType type, Gameplay.NetChestOpen msg)
        {
            try
            {
                var w = NetMessage.For(type);
                Gameplay.NetChestOpenCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ChestSync] failed to send {type}: {ex.Message}");
            }
        }

        private void HandleChestOpenRequest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return; // only the host services requests
            if (!Gameplay.NetChestOpenCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[ChestSync] malformed ChestOpenRequest packet");
                return;
            }
            if (!_peerIds.TryGetValue(peer, out var peerId)) return;
            msg.PeerId = peerId;

            if (msg.MatchesScene(_runStates.LocalState))
                Gameplay.ChestSyncManager.HandleOpenRequest(msg);
        }

        private void HandleChestOpened(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return; // only clients mirror the host's opened chest
            if (!Gameplay.NetChestOpenCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[ChestSync] malformed ChestOpened packet");
                return;
            }
            if (msg.PeerId == _runStates.LocalState.PeerId) return; // the opener already saw it (won't happen host→client, but safe)
            if (msg.MatchesScene(_runStates.LocalState))
                Gameplay.ChestSyncManager.ApplyRemoteOpened(msg);
        }

        // ---------------------------------------------------------------- SL-2b LootableObject (food/material/register)
        internal void SendLootableRequest(Gameplay.NetChestOpen msg)
        {
            if (_net == null || msg == null) return;
            if (_mode != NetMode.Client || _hostPeer == null) return; // only a client requests

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId; msg.ChapterName = local.ChapterName; msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed; msg.LevelSeed = local.LevelSeed; msg.SentAt = Now();

            SendChest(_hostPeer, NetMessageType.LootableTriggerRequest, msg);
        }

        internal void BroadcastLootableTriggered(Gameplay.NetChestOpen msg)
        {
            if (_net == null || msg == null) return;
            if (_mode != NetMode.Host) return; // only the host broadcasts

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId; msg.ChapterName = local.ChapterName; msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed; msg.LevelSeed = local.LevelSeed; msg.SentAt = Now();

            foreach (var peer in _clients.ToArray())
                SendChest(peer, NetMessageType.LootableTriggered, msg);
        }

        private void HandleLootableRequest(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetChestOpenCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[LootableSync] malformed LootableTriggerRequest packet");
                return;
            }
            if (!_peerIds.TryGetValue(peer, out var peerId)) return;
            msg.PeerId = peerId;
            if (msg.MatchesScene(_runStates.LocalState))
                Gameplay.LootableSyncManager.HandleRequest(msg);
        }

        private void HandleLootableTriggered(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Gameplay.NetChestOpenCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[LootableSync] malformed LootableTriggered packet");
                return;
            }
            if (msg.PeerId == _runStates.LocalState.PeerId) return;
            if (msg.MatchesScene(_runStates.LocalState))
                Gameplay.LootableSyncManager.ApplyTriggered(msg);
        }

        // ---------------------------------------------------------------- TD-1 shared target-dummy damage numbers
        // Same topology as BreakableBreak: the peer that hit the dummy reports a coalesced batch; the Host stamps the
        // PeerId, mirrors it locally (same scene) and relays to all other clients. The hitting peer never mirrors its
        // own — it already showed the numbers per-hit locally.

        internal void BroadcastLocalTargetDummyDamage(Gameplay.NetTargetDummyDamage msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableTargetDummySync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendTargetDummyDamage(peer, msg);
            }
            else if (_hostPeer != null)
            {
                SendTargetDummyDamage(_hostPeer, msg);
            }
        }

        private void SendTargetDummyDamage(NetPeer peer, Gameplay.NetTargetDummyDamage msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.TargetDummyDamage);
                Gameplay.NetTargetDummyDamageCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[TargetDummy] failed to send: {ex.Message}");
            }
        }

        private void HandleTargetDummyDamage(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableTargetDummySync.Value) return;
            if (!Gameplay.NetTargetDummyDamageCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[TargetDummy] malformed TargetDummyDamage packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[TargetDummy] ignoring hit from unregistered peer {peer.Address}");
                    return;
                }
                msg.PeerId = peerId;

                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.TargetDummySyncManager.ApplyRemote(msg);

                RelayTargetDummyDamageToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never replay my own hit
                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.TargetDummySyncManager.ApplyRemote(msg);
            }
        }

        private void RelayTargetDummyDamageToOtherClients(NetPeer sourcePeer, Gameplay.NetTargetDummyDamage msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendTargetDummyDamage(client, msg);
            }
        }

        // ---------------------------------------------------------------- Phase LD-1 combat-room gate (MetalGate) sync
        // Same topology as BreakableBreak: the peer that opened/closed a gate reports it; the Host stamps the PeerId,
        // mirrors it locally (same scene) and relays to all other clients. The firing peer never mirrors its own.

        internal void BroadcastLocalGateState(Gameplay.NetGateState msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableGateSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendGateState(peer, msg);
            }
            else if (_hostPeer != null)
            {
                SendGateState(_hostPeer, msg);
            }
        }

        private void SendGateState(NetPeer peer, Gameplay.NetGateState msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.GateState);
                Gameplay.NetGateStateCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[GateSync] failed to send: {ex.Message}");
            }
        }

        private void HandleGateState(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableGateSync.Value) return;
            if (!Gameplay.NetGateStateCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[GateSync] malformed GateState packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[GateSync] ignoring gate from unregistered peer {peer.Address}");
                    return;
                }
                msg.PeerId = peerId;

                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.GateSyncManager.ApplyRemoteGate(msg);

                RelayGateStateToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never mirror my own change
                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.GateSyncManager.ApplyRemoteGate(msg);
            }
        }

        private void RelayGateStateToOtherClients(NetPeer sourcePeer, Gameplay.NetGateState msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendGateState(client, msg);
            }
        }

        // ---------------------------------------------------------------- Phase DB-1 inter-chunk door (DoorBlocker) sync
        // Same topology as GateState: the peer that opened a door reports it; the Host stamps the PeerId, mirrors it
        // locally (same scene) and relays to all other clients. The opening peer never mirrors its own.

        internal void BroadcastLocalDoorBlockerOpen(Gameplay.NetDoorBlockerOpen msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableDoorBlockerSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendDoorBlockerOpen(peer, msg);
            }
            else if (_hostPeer != null)
            {
                SendDoorBlockerOpen(_hostPeer, msg);
            }
        }

        private void SendDoorBlockerOpen(NetPeer peer, Gameplay.NetDoorBlockerOpen msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.DoorBlockerOpen);
                Gameplay.NetDoorBlockerOpenCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ChunkDoor] failed to send: {ex.Message}");
            }
        }

        private void HandleDoorBlockerOpen(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableDoorBlockerSync.Value) return;
            if (!Gameplay.NetDoorBlockerOpenCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[ChunkDoor] malformed DoorBlockerOpen packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[ChunkDoor] ignoring door from unregistered peer {peer.Address}");
                    return;
                }
                msg.PeerId = peerId;

                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.DoorBlockerSyncManager.ApplyRemoteOpen(msg);

                RelayDoorBlockerOpenToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never mirror my own open
                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.DoorBlockerSyncManager.ApplyRemoteOpen(msg);
            }
        }

        private void RelayDoorBlockerOpenToOtherClients(NetPeer sourcePeer, Gameplay.NetDoorBlockerOpen msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendDoorBlockerOpen(client, msg);
            }
        }

        // ---------------------------------------------------------------- Phase KD (crypt sync) locked OpenableDoor open

        internal void BroadcastLocalOpenableDoorOpen(Gameplay.NetOpenableDoorOpen msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableOpenableDoorSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendOpenableDoorOpen(peer, msg);
            }
            else if (_hostPeer != null)
            {
                SendOpenableDoorOpen(_hostPeer, msg);
            }
        }

        private void SendOpenableDoorOpen(NetPeer peer, Gameplay.NetOpenableDoorOpen msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.OpenableDoorOpen);
                Gameplay.NetOpenableDoorOpenCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[KeyDoor] failed to send: {ex.Message}");
            }
        }

        private void HandleOpenableDoorOpen(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableOpenableDoorSync.Value) return;
            if (!Gameplay.NetOpenableDoorOpenCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[KeyDoor] malformed OpenableDoorOpen packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[KeyDoor] ignoring door from unregistered peer {peer.Address}");
                    return;
                }
                msg.PeerId = peerId;

                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.OpenableDoorSyncManager.ApplyRemoteOpen(msg);

                RelayOpenableDoorOpenToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never mirror my own open
                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.OpenableDoorSyncManager.ApplyRemoteOpen(msg);
            }
        }

        private void RelayOpenableDoorOpenToOtherClients(NetPeer sourcePeer, Gameplay.NetOpenableDoorOpen msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendOpenableDoorOpen(client, msg);
            }
        }

        // ---------------------------------------------------------------- Phase AC (crypt sync) host-authoritative outcome + UI

        internal void BroadcastLocalCryptChallengeState(Gameplay.NetCryptChallengeState msg)
        {
            if (_net == null || _mode != NetMode.Host || msg == null) return; // host-authoritative: only the host sends
            if (!Plugin.Cfg.EnableCryptSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            foreach (var peer in _clients.ToArray())
                SendCryptChallengeState(peer, msg);
        }

        private void SendCryptChallengeState(NetPeer peer, Gameplay.NetCryptChallengeState msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.CryptChallengeState);
                Gameplay.NetCryptChallengeStateCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[CryptChallenge] failed to send: {ex.Message}");
            }
        }

        private void HandleCryptChallengeState(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableCryptSync.Value) return;
            if (!Gameplay.NetCryptChallengeStateCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[CryptChallenge] malformed CryptChallengeState packet");
                return;
            }
            if (_mode != NetMode.Client) return; // host-authoritative Host → clients only
            if (msg.MatchesScene(_runStates.LocalState))
                Gameplay.CryptChallengeSyncManager.ApplyRemote(msg);
        }

        // ---------------------------------------------------------------- Phase BGC Black Guild Cardinal fight authority

        // One channel, two directions, routed by kind: a client only ever sends the start REQUEST (its player crossed
        // the scene-wired trigger); the host sends the commit and the teleport events. Anything else is dropped at the
        // sender so a bug cannot turn a client into a second authority.
        internal void BroadcastLocalCardinalFightEvent(Gameplay.NetCardinalFightEvent msg)
        {
            if (_net == null || msg == null) return;
            if (!Plugin.Cfg.EnableCardinalSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (msg.Kind == Gameplay.NetCardinalFightEvent.KindFightStartRequest)
            {
                if (_mode != NetMode.Client || _hostPeer == null) return;
                SendCardinalFightEvent(_hostPeer, msg);
                return;
            }

            if (_mode != NetMode.Host) return;
            foreach (var peer in _clients.ToArray())
                SendCardinalFightEvent(peer, msg);
        }

        private void SendCardinalFightEvent(NetPeer peer, Gameplay.NetCardinalFightEvent msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.CardinalFightEvent);
                Gameplay.NetCardinalFightEventCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[Cardinal] failed to send: {ex.Message}");
            }
        }

        private void HandleCardinalFightEvent(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableCardinalSync.Value) return;
            if (!Gameplay.NetCardinalFightEventCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Cardinal] malformed CardinalFightEvent packet");
                return;
            }
            if (!msg.MatchesScene(_runStates.LocalState)) return;

            if (msg.Kind == Gameplay.NetCardinalFightEvent.KindFightStartRequest)
            {
                if (_mode != NetMode.Host) return;                       // only the host serves requests
                Gameplay.CardinalFightSyncManager.HandleClientStartRequest(msg);
                return;
            }
            if (_mode != NetMode.Client) return;                          // commits/teleports are host → clients only
            Gameplay.CardinalFightSyncManager.ApplyRemote(msg);
        }

        // ---------------------------------------------------------------- Phase LD-1b combat-room door (SetActive) sync

        internal void BroadcastLocalTriggerDoors(Gameplay.NetTriggerDoors msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableTriggerDoorSync.Value) return;

            var local = _runStates.LocalState;
            msg.PeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendTriggerDoors(peer, msg);
            }
            else if (_hostPeer != null)
            {
                SendTriggerDoors(_hostPeer, msg);
            }
        }

        private void SendTriggerDoors(NetPeer peer, Gameplay.NetTriggerDoors msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.TriggerDoors);
                Gameplay.NetTriggerDoorsCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[DoorSync] failed to send: {ex.Message}");
            }
        }

        private void HandleTriggerDoors(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableTriggerDoorSync.Value) return;
            if (!Gameplay.NetTriggerDoorsCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[DoorSync] malformed TriggerDoors packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[DoorSync] ignoring doors from unregistered peer {peer.Address}");
                    return;
                }
                msg.PeerId = peerId;

                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.TriggerDoorSyncManager.ApplyRemote(msg);

                RelayTriggerDoorsToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return; // never mirror my own
                if (msg.MatchesScene(_runStates.LocalState))
                    Gameplay.TriggerDoorSyncManager.ApplyRemote(msg);
            }
        }

        private void RelayTriggerDoorsToOtherClients(NetPeer sourcePeer, Gameplay.NetTriggerDoors msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendTriggerDoors(client, msg);
            }
        }

        // ---------------------------------------------------------------- Phase LD-2a arena lockdown (membership feed)

        internal void SendClientArenaEnter(Gameplay.NetClientArenaEnter msg)
        {
            if (_net == null || _mode != NetMode.Client || _hostPeer == null || msg == null) return;
            if (!Plugin.Cfg.EnableArenaLockdown.Value) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientArenaEnter);
                Gameplay.NetClientArenaEnterCodec.Write(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[ArenaLockdown] failed to send ClientArenaEnter: {ex.Message}"); }
        }

        private void HandleClientArenaEnter(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Plugin.Cfg.EnableArenaLockdown.Value) return;
            if (!Gameplay.NetClientArenaEnterCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[ArenaLockdown] malformed ClientArenaEnter packet");
                return;
            }
            if (!_peerIds.TryGetValue(peer, out var peerId)) return;
            Gameplay.ArenaLockdownManager.HandleClientArenaEnter(msg, peerId);
        }

        /// <summary>LD-2b/c (host): broadcast an arena-lockdown command to all clients. The host applies its own
        /// ("host") target locally before calling this; each client self-filters on its peer id.</summary>
        internal void BroadcastArenaCommand(Gameplay.NetArenaCommand msg)
        {
            if (_mode != NetMode.Host || _net == null || msg == null) return;
            if (!Plugin.Cfg.EnableArenaLockdown.Value || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.ArenaCommand);
                    Gameplay.NetArenaCommandCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[ArenaLockdown] failed to broadcast ArenaCommand: {ex.Message}"); }
            }
        }

        private void HandleArenaCommand(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Plugin.Cfg.EnableArenaLockdown.Value) return;
            if (!Gameplay.NetArenaCommandCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[ArenaLockdown] malformed ArenaCommand packet");
                return;
            }
            Gameplay.ArenaLockdownManager.HandleArenaCommand(msg, LocalPeerId);
        }

        /// <summary>LD-2a: the local end's current level (host's own run state).</summary>
        internal bool TryGetLocalScene(out string chapter, out int level, out bool hasSeed, out int seed)
        {
            var ls = _runStates.LocalState;
            chapter = ls.ChapterName; level = ls.LevelIndex; hasSeed = ls.HasLevelSeed; seed = ls.LevelSeed;
            return ls.HasLevel;
        }

        /// <summary>LD-2a (host): every end (host + connected clients) currently in the given level. PeerId per end
        /// ("host" for the local host state). Used to compute the non-in-room lockdown targets.</summary>
        /// <summary>#26: the host plus every connected client whose run is on <paramref name="fromChapter"/>:<paramref name="fromLevel"/>
        /// (the level the host is leaving) or on the target level — the players playing this run with the host, not
        /// clients sitting in their own hub.</summary>
        internal int CountPlayersWithHost(string fromChapter, int fromLevel, string toChapter, int toLevel)
        {
            int n = 1;
            foreach (var rs in _runStates.RemoteStates)
            {
                if (rs == null || !rs.HasLevel) continue;
                if (!_sessions.Sessions.Any(s => s.IsConnected && !s.IsLocal && s.PeerId == rs.PeerId)) continue;
                bool onFrom = string.Equals(rs.ChapterName, fromChapter, StringComparison.Ordinal) && rs.LevelIndex == fromLevel;
                bool onTo = string.Equals(rs.ChapterName, toChapter, StringComparison.Ordinal) && rs.LevelIndex == toLevel;
                if (onFrom || onTo) n++;
            }
            return n;
        }

        internal List<string> GetPeerIdsInLevel(string chapter, int level, bool hasSeed, int seed)
        {
            var result = new List<string>();
            bool seedAuth = Plugin.Cfg.EnableLevelSeedAuthority.Value;
            if (SceneMatch(_runStates.LocalState, chapter, level, hasSeed, seed, seedAuth)) result.Add(_runStates.LocalState.PeerId);
            foreach (var rs in _runStates.RemoteStates)
                if (SceneMatch(rs, chapter, level, hasSeed, seed, seedAuth)) result.Add(rs.PeerId);
            return result;
        }

        private static bool SceneMatch(NetRunState s, string chapter, int level, bool hasSeed, int seed, bool seedAuth)
        {
            if (s == null || !s.HasLevel) return false;
            if (!string.Equals(s.ChapterName, chapter, StringComparison.Ordinal)) return false;
            if (s.LevelIndex != level) return false;
            if (seedAuth) { if (!hasSeed || !s.HasLevelSeed) return false; if (s.LevelSeed != seed) return false; }
            return true;
        }

        // ---------------------------------------------------------------- World item-drop sync (player drops first)
        // Spawn: optimistic + peer-authoritative — the dropping peer broadcasts (Client→Host→relay to other Clients;
        // the dropper never mirrors its own). Take: host-authoritative — a Client requests, the Host grants exactly one
        // and broadcasts the removal (Host→all Clients). See WorldPickupManager.

        // Local identity (the dropper stamps the world-pickup owner id; also used by the take/grant logic).
        internal string LocalPeerId => _runStates?.LocalState.PeerId ?? "";

        internal void BroadcastLocalWorldPickupSpawn(Gameplay.NetWorldPickupSpawn msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableWorldItemDropSync.Value) return;

            var local = _runStates.LocalState;
            msg.OwnerPeerId = local.PeerId;
            msg.ChapterName = local.ChapterName;
            msg.LevelIndex = local.LevelIndex;
            msg.HasLevelSeed = local.HasLevelSeed;
            msg.LevelSeed = local.LevelSeed;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendWorldPickupSpawn(peer, msg, _itemIds.Outbound(ItemIdPeerKey(peer)));
            }
            else if (_hostPeer != null)
            {
                SendWorldPickupSpawn(_hostPeer, msg, _itemIds.Outbound(ItemIdPeerKey(_hostPeer)));
            }
        }

        private void SendWorldPickupSpawn(NetPeer peer, Gameplay.NetWorldPickupSpawn msg, Session.ItemIdRoute route)
        {
            var routed = Session.ItemIdMessageFilter.Apply(msg, route);
            if (routed == null) return; // the item it is about does not cross to this peer
            try
            {
                var w = NetMessage.For(NetMessageType.WorldPickupSpawn);
                Gameplay.NetWorldPickupCodec.WriteSpawn(w, routed);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                // Not a debug detail: a drop that fails to send exists on this machine only.
                NetLogger.Warn($"[WorldPickup] spawn send failed key={msg.Key}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // WID-7: a client that arrives in the host's level gets every synced pickup the host still holds there, RJ-2
        // every destructible broken there so far, RJ-3 every runtime-spawned unit, Sapper mine, Endless interactable and
        // shared XP drop still there, and RJ-4 the doors, gates, crypt completions and looted containers, once per level
        // instance. Each part checks its own feature switch. Arrived = both ends report the same level (and
        // seed, when the seed decides) and neither is loading; the run-state reports are the canonical source of where a
        // peer is.
        private readonly Dictionary<string, string> _arrivalCatchUpSent = new Dictionary<string, string>();

        private void TryLevelArrivalCatchUp(string peerId)
        {
            if (_mode != NetMode.Host || _net == null) return;
            bool pickups = Plugin.Cfg.EnableWorldItemDropSync.Value;
            bool breakables = Plugin.Cfg.EnableBreakableSync.Value;
            bool runtimeUnits = Plugin.Cfg.EnableRuntimeSpawnSync.Value;
            if (string.IsNullOrEmpty(peerId)) return;
            try
            {
                var local = _runStates.LocalState;
                if (!local.HasLevel || !local.IsStableGameState) return;
                if (!_runStates.TryGetRemote(peerId, out var remote) || remote == null) return;
                bool requireSeed = Plugin.Cfg.EnableLevelSeedAuthority.Value; // as MatchesScene on the client
                if (!remote.IsStableGameState || !local.SameLevelInstanceAs(remote, requireSeed))
                {
                    // Away from this level, or loading: its copies may be gone (a level load clears them), so the next
                    // arrival - into this same level instance too - gets a catch-up again. One it does not need is
                    // harmless: the client skips pickup keys it already mirrors and finds no destructible to remove.
                    _arrivalCatchUpSent.Remove(peerId);
                    return;
                }

                string level = $"{local.ChapterName}|{local.LevelIndex}|{(local.HasLevelSeed ? local.LevelSeed.ToString() : "?")}";
                if (_arrivalCatchUpSent.TryGetValue(peerId, out var sent) && sent == level) return;

                NetPeer? peer = null;
                foreach (var kv in _peerIds)
                    if (kv.Value == peerId && _clients.Contains(kv.Key)) { peer = kv.Key; break; }
                if (peer == null) return;
                _arrivalCatchUpSent[peerId] = level;

                if (pickups) SendWorldPickupCatchUp(peer, peerId, local, level);
                if (breakables) SendBreakableCatchUp(peer, peerId, local, level);
                if (runtimeUnits) SendRuntimeSpawnCatchUp(peer, peerId, level);
                SendAmbushCatchUp(peer, peerId, local, level);
                SendEndlessCatchUp(peer, peerId, level);
                SendWorldStateCatchUp(peer, peerId, local, level);
            }
            catch (Exception ex) { NetLogger.Warn($"[CatchUp] level arrival catch-up to {peerId} failed: {ex.Message}"); }
        }

        private void SendWorldPickupCatchUp(NetPeer peer, string peerId, NetRunState local, string level)
        {
            try
            {
                var pickups = Gameplay.WorldPickupManager.BuildCatchUp();
                var route = _itemIds.Outbound(ItemIdPeerKey(peer));
                float now = Now();
                foreach (var msg in pickups)
                {
                    msg.ChapterName = local.ChapterName;
                    msg.LevelIndex = local.LevelIndex;
                    msg.HasLevelSeed = local.HasLevelSeed;
                    msg.LevelSeed = local.LevelSeed;
                    msg.SentAt = now;
                    SendWorldPickupSpawn(peer, msg, route);
                }
                if (Plugin.Cfg.LogWorldItemDropSync.Value)
                    NetLogger.Info($"[WorldPickup] catch-up to {peerId}: {pickups.Count} synced pickup(s) in {level}");
            }
            catch (Exception ex) { NetLogger.Warn($"[WorldPickup] catch-up to {peerId} failed: {ex.Message}"); }
        }

        private void SendBreakableCatchUp(NetPeer peer, string peerId, NetRunState local, string level)
        {
            try
            {
                var msg = new Gameplay.NetBreakableCatchUp
                {
                    ChapterName = local.ChapterName,
                    LevelIndex = local.LevelIndex,
                    HasLevelSeed = local.HasLevelSeed,
                    LevelSeed = local.LevelSeed,
                    Positions = Gameplay.BreakableBreakManager.BuildCatchUp(),
                };
                if (msg.Positions.Count == 0) return;
                var w = NetMessage.For(NetMessageType.BreakableCatchUp);
                Gameplay.NetBreakableCatchUpCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
                NetLogger.Info($"[BreakableBreak] catch-up to {peerId}: {msg.Positions.Count} broken destructible(s) in {level}");
            }
            catch (Exception ex) { NetLogger.Warn($"[BreakableBreak] catch-up to {peerId} failed: {ex.Message}"); }
        }

        // RJ-3: the runtime spawns this client missed, sent as the spawns they are; the client skips any unit it has a
        // bound copy of already.
        private void SendRuntimeSpawnCatchUp(NetPeer peer, string peerId, string level)
        {
            try
            {
                var spawns = Gameplay.NetGameplayProbeManager.BuildRuntimeSpawnCatchUp();
                if (spawns.Count == 0) return;
                foreach (var msg in spawns)
                {
                    var w = NetMessage.For(NetMessageType.HostRuntimeSpawn);
                    Gameplay.NetRuntimeSpawnCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                NetLogger.Info($"[RuntimeSpawn] catch-up to {peerId}: {spawns.Count} live runtime unit(s) in {level}");
            }
            catch (Exception ex) { NetLogger.Warn($"[RuntimeSpawn] catch-up to {peerId} failed: {ex.Message}"); }
        }

        // GU111-9: the ambush spawners set off and the ambushers released (and still alive) before this client arrived,
        // as the events they are, flagged as catch-up (state, no presentation).
        private void SendAmbushCatchUp(NetPeer peer, string peerId, NetRunState local, string level)
        {
            try
            {
                var events = Gameplay.AmbushSyncManager.BuildCatchUp();
                if (events.Count == 0) return;
                int released = 0;
                foreach (var evt in events)
                {
                    evt.ChapterName = local.ChapterName;
                    evt.LevelIndex = local.LevelIndex;
                    evt.HasLevelSeed = local.HasLevelSeed;
                    evt.LevelSeed = local.HasLevelSeed ? local.LevelSeed : 0;
                    var w = NetMessage.For(NetMessageType.HostAmbushEvent);
                    Gameplay.NetHostAmbushEventCodec.Write(w, evt);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                    if (evt.Kind == Gameplay.NetHostAmbushEvent.KindReleased) released++;
                }
                NetLogger.Info($"[Ambush] catch-up to {peerId}: {events.Count - released} spawner(s) set off, {released} live ambusher(s) in {level}");
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] catch-up to {peerId} failed: {ex.Message}"); }
        }

        // GU111-9: host → every client, reliable-ordered (after the roster/state traffic that binds the units).
        internal void ReportHostAmbushEvent(Gameplay.NetHostAmbushEvent evt)
        {
            if (_mode != NetMode.Host || _net == null || evt == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostAmbushEvent);
                    Gameplay.NetHostAmbushEventCodec.Write(w, evt);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[Ambush] failed to send: {ex.Message}"); }
            }
        }

        // GU111-9: host → one client: the answer to a trip for a spawner that is set off already.
        internal void SendHostAmbushEventTo(string peerId, Gameplay.NetHostAmbushEvent evt)
        {
            if (_mode != NetMode.Host || _net == null || evt == null || string.IsNullOrEmpty(peerId)) return;
            var peer = FindPeerById(peerId);
            if (peer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.HostAmbushEvent);
                Gameplay.NetHostAmbushEventCodec.Write(w, evt);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] failed to answer {peerId}: {ex.Message}"); }
        }

        private void HandleHostAmbushEvent(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client || peer != _hostPeer) return; // only the host decides
            if (!Gameplay.NetHostAmbushEventCodec.TryRead(reader, out var evt))
            {
                NetLogger.Warn("[Ambush] malformed HostAmbushEvent packet");
                return;
            }
            Gameplay.AmbushSyncManager.ClientApply(evt);
        }

        // GU111-9: client → host, an ambush spawner the client's own player set off.
        internal void SendClientAmbushTrip(Gameplay.NetClientAmbushTrip msg)
        {
            if (_mode != NetMode.Client || _hostPeer == null || msg == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientAmbushTrip);
                Gameplay.NetClientAmbushTripCodec.Write(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[Ambush] failed to send a trip: {ex.Message}"); }
        }

        private void HandleClientAmbushTrip(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetClientAmbushTripCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[Ambush] malformed ClientAmbushTrip packet");
                return;
            }
            // Only a peer that finished the handshake has a session id; a request from anything else is not a player's.
            if (!_peerIds.TryGetValue(peer, out var peerId) || string.IsNullOrEmpty(peerId)) return;
            Gameplay.AmbushSyncManager.HostHandleTrip(peerId, msg);
        }

        // RJ-3: Endless mode's card-spawned interactables and uncollected shared XP drops, as the messages they are; the
        // client skips the ones it has.
        private void SendEndlessCatchUp(NetPeer peer, string peerId, string level)
        {
            try
            {
                var interactables = Gameplay.EndlessInteractableManager.BuildCatchUp();
                int sent = 0;
                foreach (var msg in interactables)
                {
                    var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Outbound(ItemIdPeerKey(peer)));
                    if (routed == null) continue; // its fixed item does not cross to this peer
                    var w = NetMessage.For(NetMessageType.EndlessInteractable);
                    Gameplay.NetEndlessInteractableCodec.Write(w, routed);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                    sent++;
                }
                var drops = Gameplay.EndlessSyncManager.BuildXpCatchUp();
                foreach (var msg in drops)
                {
                    var w = NetMessage.For(NetMessageType.EndlessXpDrop);
                    Gameplay.NetEndlessXpDropCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                if (sent + drops.Count > 0)
                    NetLogger.Info($"[Endless] catch-up to {peerId}: {sent} interactable(s), {drops.Count} XP drop(s) in {level}");
            }
            catch (Exception ex) { NetLogger.Warn($"[Endless] catch-up to {peerId} failed: {ex.Message}"); }
        }

        // RJ-4: the level's own objects as the host has them.
        private void SendWorldStateCatchUp(NetPeer peer, string peerId, NetRunState local, string level)
        {
            try
            {
                var msg = Gameplay.WorldStateCatchUp.Build();
                if (msg.Entries.Count == 0) return;
                msg.ChapterName = local.ChapterName;
                msg.LevelIndex = local.LevelIndex;
                msg.HasLevelSeed = local.HasLevelSeed;
                msg.LevelSeed = local.LevelSeed;
                var w = NetMessage.For(NetMessageType.WorldStateCatchUp);
                Gameplay.NetWorldStateCatchUpCodec.Write(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
                NetLogger.Info($"[CatchUp] world state to {peerId}: {msg.Entries.Count} change(s) ({Gameplay.WorldStateCatchUp.Describe(msg)}) in {level}");
            }
            catch (Exception ex) { NetLogger.Warn($"[CatchUp] world state to {peerId} failed: {ex.Message}"); }
        }

        private void HandleWorldStateCatchUp(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client || peer != _hostPeer) return; // only the host's level has an authority on it
            if (!Gameplay.NetWorldStateCatchUpCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[CatchUp] malformed WorldStateCatchUp packet");
                return;
            }
            if (!msg.MatchesScene(_runStates.LocalState))
            {
                NetLogger.Info($"[CatchUp] world state for {msg.ChapterName}:{msg.LevelIndex} ignored: this end is in another level");
                return;
            }
            Gameplay.WorldStateCatchUp.Apply(msg);
        }

        private void HandleBreakableCatchUp(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client || peer != _hostPeer) return; // only the host's level has an authority on it
            if (!Gameplay.NetBreakableCatchUpCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[BreakableBreak] malformed BreakableCatchUp packet");
                return;
            }
            if (!msg.MatchesScene(_runStates.LocalState))
            {
                NetLogger.Info($"[BreakableBreak] catch-up for {msg.ChapterName}:{msg.LevelIndex} ignored: this end is in another level");
                return;
            }
            Gameplay.BreakableBreakManager.ApplyCatchUp(msg);
        }

        private void TryLevelArrivalCatchUpAll()
        {
            if (_mode != NetMode.Host) return;
            foreach (var peerId in _peerIds.Values.ToArray())
                TryLevelArrivalCatchUp(peerId);
        }

        private void HandleWorldPickupSpawn(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableWorldItemDropSync.Value) return;
            if (!Gameplay.NetWorldPickupCodec.TryReadSpawn(reader, out var msg))
            {
                NetLogger.Warn("[WorldPickup] malformed WorldPickupSpawn packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[WorldPickup] spawn from unregistered peer {peer.Address}");
                    return;
                }
                msg.OwnerPeerId = peerId; // stamp the dropper's authoritative identity

                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                {
                    Gameplay.WorldPickupManager.ApplyRemoteSpawn(routed);
                    // WID-8: tell the dropper this world now holds the drop; without it, it stays the dropper's alone.
                    if (Gameplay.WorldPickupManager.IsTracked(routed.Key))
                        SendWorldPickupHeld(peer, new Gameplay.NetWorldPickupHeld { OwnerPeerId = peerId, Seq = msg.Seq });
                }

                RelayWorldPickupSpawnToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.OwnerPeerId == _runStates.LocalState.PeerId) return; // never mirror my own drop
                var routed = Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer)));
                if (routed != null && routed.MatchesScene(_runStates.LocalState))
                    Gameplay.WorldPickupManager.ApplyRemoteSpawn(routed);
            }
        }

        private void RelayWorldPickupSpawnToOtherClients(NetPeer sourcePeer, Gameplay.NetWorldPickupSpawn msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendWorldPickupSpawn(client, msg, _itemIds.Relay(ItemIdPeerKey(sourcePeer), ItemIdPeerKey(client)));
            }
        }

        internal void SendWorldPickupTakeRequest(string ownerPeerId, ushort seq)
        {
            if (_mode != NetMode.Client || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableWorldItemDropSync.Value) return;
            try
            {
                var msg = new Gameplay.NetWorldPickupTake { OwnerPeerId = ownerPeerId, Seq = seq, SentAt = Now() };
                var w = NetMessage.For(NetMessageType.WorldPickupTakeRequest);
                Gameplay.NetWorldPickupCodec.WriteTake(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[WorldPickup] take request send failed: {ex.Message}");
            }
        }

        private void HandleWorldPickupTakeRequest(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableWorldItemDropSync.Value) return;
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetWorldPickupCodec.TryReadTake(reader, out var msg))
            {
                NetLogger.Warn("[WorldPickup] malformed WorldPickupTakeRequest packet");
                return;
            }
            if (!_peerIds.TryGetValue(peer, out var requesterPeerId))
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[WorldPickup] take request from unregistered peer {peer.Address}");
                return;
            }
            Gameplay.WorldPickupManager.HostHandleTakeRequest(msg, requesterPeerId);
        }

        internal void BroadcastWorldPickupRemoved(Gameplay.NetWorldPickupRemoved msg)
        {
            if (_net == null || _mode != NetMode.Host || msg == null) return;
            if (!Plugin.Cfg.EnableWorldItemDropSync.Value) return;
            msg.SentAt = Now();
            foreach (var peer in _clients.ToArray())
                SendWorldPickupRemoved(peer, msg);
        }

        private void SendWorldPickupRemoved(NetPeer peer, Gameplay.NetWorldPickupRemoved msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.WorldPickupRemoved);
                Gameplay.NetWorldPickupCodec.WriteRemoved(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[WorldPickup] removed send failed: {ex.Message}");
            }
        }

        private void HandleWorldPickupRemoved(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableWorldItemDropSync.Value) return;
            if (_mode != NetMode.Client) return; // only the Host originates removals
            if (!Gameplay.NetWorldPickupCodec.TryReadRemoved(reader, out var msg))
            {
                NetLogger.Warn("[WorldPickup] malformed WorldPickupRemoved packet");
                return;
            }
            Gameplay.WorldPickupManager.ApplyRemoved(msg.Key, msg.TakenByPeerId);
        }

        private void SendWorldPickupHeld(NetPeer peer, Gameplay.NetWorldPickupHeld msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.WorldPickupHeld);
                Gameplay.NetWorldPickupCodec.WriteHeld(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[WorldPickup] held send failed key={msg.Key}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void HandleWorldPickupHeld(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client || peer != _hostPeer) return; // only the host vouches for its world
            if (!Plugin.Cfg.EnableWorldItemDropSync.Value) return;
            if (!Gameplay.NetWorldPickupCodec.TryReadHeld(reader, out var msg))
            {
                NetLogger.Warn("[WorldPickup] malformed WorldPickupHeld packet");
                return;
            }
            if (msg.OwnerPeerId != _runStates.LocalState.PeerId) return; // about a drop of an earlier peer id
            Gameplay.WorldPickupManager.ApplyHeld(msg.Key);
        }

        // WID-2: the owning peer's pickup came to rest — broadcast its authoritative position (same owner→Host→relay
        // shape as the spawn). Only the pickup's owner sends this for its own keys.
        internal void BroadcastLocalWorldPickupSettle(Gameplay.NetWorldPickupSettle msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableWorldItemDropSync.Value) return;

            msg.OwnerPeerId = _runStates.LocalState.PeerId;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendWorldPickupSettle(peer, msg);
            }
            else if (_hostPeer != null)
            {
                SendWorldPickupSettle(_hostPeer, msg);
            }
        }

        private void SendWorldPickupSettle(NetPeer peer, Gameplay.NetWorldPickupSettle msg)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.WorldPickupSettle);
                Gameplay.NetWorldPickupCodec.WriteSettle(w, msg);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[WorldPickup] settle send failed: {ex.Message}");
            }
        }

        private void HandleWorldPickupSettle(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableWorldItemDropSync.Value) return;
            if (!Gameplay.NetWorldPickupCodec.TryReadSettle(reader, out var msg))
            {
                NetLogger.Warn("[WorldPickup] malformed WorldPickupSettle packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[WorldPickup] settle from unregistered peer {peer.Address}");
                    return;
                }
                if (msg.OwnerPeerId != peerId) return;     // a peer may only settle the pickups it dropped

                Gameplay.WorldPickupManager.ApplySettle(msg.Key, msg.Position);
                RelayWorldPickupSettleToOtherClients(peer, msg);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.OwnerPeerId == _runStates.LocalState.PeerId) return; // never re-apply my own settle
                Gameplay.WorldPickupManager.ApplySettle(msg.Key, msg.Position);
            }
        }

        private void RelayWorldPickupSettleToOtherClients(NetPeer sourcePeer, Gameplay.NetWorldPickupSettle msg)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendWorldPickupSettle(client, msg);
            }
        }

        // ----------------------------------------------------------------- Phase 5.6-WS-2 remote held weapon model

        internal void BroadcastLocalHeldWeapon(Gameplay.NetPlayerHeldWeapon msg)
        {
            if (_net == null || _mode == NetMode.Off || msg == null) return;
            if (!Plugin.Cfg.EnableRemoteWeaponModel.Value) return;

            msg.PeerId = _runStates.LocalState.PeerId;
            msg.SentAt = Now();

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendPlayerHeldWeapon(peer, msg, _itemIds.Outbound(ItemIdPeerKey(peer)));
            }
            else if (_hostPeer != null)
            {
                SendPlayerHeldWeapon(_hostPeer, msg, _itemIds.Outbound(ItemIdPeerKey(_hostPeer)));
            }
        }

        private void SendPlayerHeldWeapon(NetPeer peer, Gameplay.NetPlayerHeldWeapon msg, Session.ItemIdRoute route)
        {
            var routed = Session.ItemIdMessageFilter.Apply(msg, route);
            try
            {
                var w = NetMessage.For(NetMessageType.PlayerHeldWeapon);
                Gameplay.NetPlayerHeldWeaponCodec.Write(w, routed);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[HeldWeapon] failed to send: {ex.Message}");
            }
        }

        private void HandlePlayerHeldWeapon(NetPeer peer, NetDataReader reader)
        {
            if (!Plugin.Cfg.EnableRemoteWeaponModel.Value) return;
            if (!Gameplay.NetPlayerHeldWeaponCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[HeldWeapon] malformed PlayerHeldWeapon packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                    return;
                msg.PeerId = peerId;

                Gameplay.PlayerHeldWeaponManager.Apply(Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer))));

                foreach (var client in _clients.ToArray())
                {
                    if (client == peer) continue;
                    SendPlayerHeldWeapon(client, msg, _itemIds.Relay(ItemIdPeerKey(peer), ItemIdPeerKey(client)));
                }
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (msg.PeerId == _runStates.LocalState.PeerId) return;
                Gameplay.PlayerHeldWeaponManager.Apply(Session.ItemIdMessageFilter.Apply(msg, _itemIds.Inbound(ItemIdPeerKey(peer))));
            }
        }

        /// <summary>
        /// Phase 5.3-M P0-A/B/D: apply a FINALIZED generation-input snapshot to the local run state.
        /// On the Host this corrects the stale GoToLevel sub-level (Act_01_Caves:0) to the real generated
        /// cave (Act_01_Caves:1 graph=Caves2) so the published run state, manifest header, scene match and
        /// enemy snapshot run key all stop using level=0. On the Client it reinforces the host-driven load.
        /// </summary>
        public void ApplyFinalizedGenerationSnapshot(NetGenerationInputSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.Finalized) return;
            if (_mode == NetMode.Off || _net == null) return;
            if (!Plugin.Cfg.EnableRunStateNegotiation.Value) return;
            if (snapshot.LevelIndex < 0) return;

            bool changed = _runStates.ApplyFinalizedGenerationSnapshot(
                snapshot.Chapter,
                snapshot.LevelIndex,
                snapshot.HasSeed,
                snapshot.Seed,
                snapshot.GraphName,
                Now(),
                out bool levelCorrected,
                out var updated);

            if (_mode == NetMode.Host) NetGenerationInputCapture.RunStateSnapshotAppliedHost++;
            else NetGenerationInputCapture.RunStateSnapshotAppliedClient++;
            if (levelCorrected) NetGenerationInputCapture.RunStateSnapshotOverrideUsed++;

            if (!changed) return;

            NetGenerationInputCapture.RunStateSnapshotRevisionBumped++;
            NetLogger.Info($"[RunStateSync] applied finalized snapshot role={_mode} chapter={updated.ChapterName} level={updated.LevelIndex} graph={(string.IsNullOrEmpty(snapshot.GraphName) ? "?" : snapshot.GraphName)} seed={(updated.HasLevelSeed ? updated.LevelSeed.ToString() : "?")} revision={updated.Revision}");

            // Phase 5.6-LK-P2 (Type B): the host reached the new level — clear the transition latch so client
            // relays may lead again (the next one to a DIFFERENT target).
            if (_mode == NetMode.Host) NetHostTransitionGuard.End("finalized-snapshot");

            // Republish the corrected run state immediately and refresh scene requests for drifted clients
            // (host-gated inside) so the remote side sees the new level without waiting for the next timer.
            SendLocalRunStateToConnectedPeers();
            SendHostSceneRequestsForDriftedClients();
        }

        internal void ReportLocalEnemyDeathEvent(NetGameplayDeathEvent deathEvent)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableHostEnemyDeathEventMirror.Value) return;
            if (deathEvent == null) return;
            if (_clients.Count == 0) return;

            foreach (var peer in _clients.ToArray())
                SendHostEnemyDeathEvent(peer, deathEvent);
        }

        internal void ReportClientEnemyDeathClaim(NetGameplayDeathEvent deathEvent)
        {
            if (_mode != NetMode.Client || _net == null) return;
            if (!Plugin.Cfg.EnableClientEnemyDeathClaim.Value) return;
            if (deathEvent == null) return;
            if (_hostPeer == null) return;

            SendClientEnemyDeathClaim(_hostPeer, deathEvent);
        }

        internal void ReportPlayerLifeState(NetPlayerLifeState state)
        {
            if (_mode == NetMode.Off || _net == null) return;
            if (!Plugin.Cfg.EnableCoopPlayerDownedRevive.Value) return;
            if (state == null) return;

            if (_mode == NetMode.Host)
            {
                if (string.IsNullOrWhiteSpace(state.SourcePeerId)) state.SourcePeerId = "host";
                SendPlayerLifeStateToClients(state, except: null);
            }
            else if (_mode == NetMode.Client && _hostPeer != null)
            {
                SendPlayerLifeState(_hostPeer, state);
            }
        }

        internal void ReportHostPlayerLifeStateToAll(NetPlayerLifeState state)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableCoopPlayerDownedRevive.Value) return;
            if (state == null) return;
            if (string.IsNullOrWhiteSpace(state.SourcePeerId)) state.SourcePeerId = "host";
            SendPlayerLifeStateToClients(state, except: null);
        }

        // RS-1: run-stats card ordering/display needs the full session roster (slot, name), not just peer ids.
        internal IReadOnlyCollection<NetPeerSession> GetSessionsSnapshot() => _sessions.Sessions;

        // RS-2: Host→AllClients, one-shot per Run — broadcast the finalized end-of-Run statistics.
        internal void BroadcastRunStatsFinalized(Gameplay.NetRunStatsList list)
        {
            if (_net == null || _mode != NetMode.Host || list == null) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.RunStatsFinalized);
                    Gameplay.NetRunStatsListCodec.Write(w, list);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex)
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[RunStats] failed to send finalized list: {ex.Message}");
                }
            }
        }

        private void HandleRunStatsFinalized(NetPeer peer, NetPacketReader reader)
        {
            if (_mode != NetMode.Client) return; // Host is the sender; this only ever arrives on a Client
            if (!Gameplay.NetRunStatsListCodec.TryRead(reader, out var list))
            {
                NetLogger.Warn("[RunStats] malformed RunStatsFinalized packet");
                return;
            }
            NetRunStatsClientCache.ApplyReceivedBroadcast(list);
        }

        // ------------------------------------------------------------------------ FF-1 session settings (msg 70)
        // Host→Clients: the host-authoritative session settings snapshot (friendly fire). Broadcast on toggle change
        // (connect page) and pushed once per newly accepted peer right after the handshake. Monotonic revision.

        private int _sessionSettingsRevision;

        private NetSessionSettingsState BuildSessionSettingsState()
        {
            return new NetSessionSettingsState
            {
                Revision = ++_sessionSettingsRevision,
                FriendlyFire = Plugin.Cfg.FriendlyFire.Value,
                DeveloperMode = CoopDevAuthority.HostSessionDevEnabled,
                SharedLoot = Plugin.Cfg.ShareAllLoot.Value,
                SharedEndlessProgress = Plugin.Cfg.SharedEndlessProgress.Value,
                EndlessXpFirstDamage = Plugin.Cfg.EndlessXpFirstDamage.Value,
                TeamMarks = Plugin.Cfg.TeamMarks.Value,
                EnemyHealthBoost = Plugin.Cfg.EnemyHealthBoost.Value,
                EnemyMutationBoost = Plugin.Cfg.EnemyMutationBoost.Value,
            };
        }

        internal void BroadcastSessionSettings(string reason)
        {
            if (_net == null || _mode != NetMode.Host) return;
            var state = BuildSessionSettingsState();
            foreach (var peer in _clients.ToArray())
                SendSessionSettings(peer, state);
            if (Plugin.Cfg.LogFriendlyFire.Value)
                NetLogger.Info($"[FF] session settings broadcast: friendlyFire={state.FriendlyFire} rev={state.Revision} reason={reason}");
        }

        private void SendSessionSettingsToPeer(NetPeer peer)
        {
            if (_mode != NetMode.Host) return;
            SendSessionSettings(peer, BuildSessionSettingsState());
        }

        private void SendSessionSettings(NetPeer peer, NetSessionSettingsState state)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.SessionSettings);
                NetSessionSettingsCodec.Write(w, state);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[FF] failed to send session settings: {ex.Message}");
            }
        }

        private void HandleSessionSettings(NetPeer peer, NetPacketReader reader)
        {
            if (_mode != NetMode.Client) return; // host-authoritative; only ever applied on a Client
            if (!NetSessionSettingsCodec.TryRead(reader, out var state))
            {
                NetLogger.Warn("[FF] malformed SessionSettings packet");
                return;
            }
            // SS-Toast: a live host-side change (not the join-time sync) is announced to this player too — per field.
            var change = NetSessionSettings.ApplyReceived(state);
            if (change.FriendlyFire)
                UI.CoopToasts.NotifySessionSetting(UI.CoopLoc.Get("session.friendlyFire.label", "Friendly fire"), state.FriendlyFire);
            if (change.SharedLoot)
                UI.CoopToasts.NotifySessionSetting(UI.CoopLoc.Get("session.sharedLoot.label", "Shared loot"), state.SharedLoot);
            if (change.SharedEndlessProgress)
                UI.CoopToasts.NotifySessionSetting(UI.CoopLoc.Get("session.sharedEndless.label", "Shared endless progress"), state.SharedEndlessProgress);
            if (change.EndlessXpFirstDamage)
                UI.CoopToasts.NotifySessionSetting(UI.CoopLoc.Get("session.xpFirstDamage.label", "Endless XP: first-damage (Independent mode)"), state.EndlessXpFirstDamage);
            if (change.TeamMarks)
                UI.CoopToasts.NotifySessionSetting(UI.BalanceSettings.TeamMarks.Label, state.TeamMarks);
            if (change.EnemyHealthBoost)
                UI.CoopToasts.NotifySessionSetting(UI.BalanceSettings.EnemyHealth.Label, state.EnemyHealthBoost);
            if (change.EnemyMutationBoost)
                UI.CoopToasts.NotifySessionSetting(UI.BalanceSettings.EnemyMutations.Label, state.EnemyMutationBoost);
            if (change.DeveloperMode)
                UI.CoopToasts.NotifyDeveloperMode(state.DeveloperMode);
            // DEV-1: re-assert the local GameManager.DeveloperMode flag to the received session value. Runs even on
            // the silent join-time sync (change flags are false there) so the first snapshot takes effect at once.
            CoopDevAuthority.OnClientSessionSettingsApplied();
        }

        // ------------------------------------------------------------------------ VOTE-1 session votes (msg 76-78)
        // Client→Host: propose a vote / cast. Host→all: the authoritative vote snapshot. The host owns the tally and
        // the clock (CoopVoteManager); clients only display and forward. See Docs (issue #8) for the design.

        internal void SendVoteStart(Vote.VoteKind kind)
        {
            if (_mode != NetMode.Client || _hostPeer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientVoteStart);
                Vote.NetVoteCodec.WriteStart(w, kind);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { if (Plugin.Cfg.EnableDebugLog.Value) NetLogger.Debug($"[Vote] send start failed: {ex.Message}"); }
        }

        internal void SendVoteCast(Vote.VoteKind kind, Vote.VoteChoice choice)
        {
            if (_mode != NetMode.Client || _hostPeer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientVoteCast);
                Vote.NetVoteCodec.WriteCast(w, kind, choice);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { if (Plugin.Cfg.EnableDebugLog.Value) NetLogger.Debug($"[Vote] send cast failed: {ex.Message}"); }
        }

        internal void BroadcastVoteState(Vote.VoteStateSnapshot snap)
        {
            if (_net == null || _mode != NetMode.Host || snap == null) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostVoteState);
                    Vote.NetVoteCodec.WriteState(w, snap);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { if (Plugin.Cfg.EnableDebugLog.Value) NetLogger.Debug($"[Vote] broadcast failed: {ex.Message}"); }
            }
        }

        private void HandleClientVoteStart(NetPeer peer, NetPacketReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Vote.NetVoteCodec.TryReadStart(reader, out var kind)) { NetLogger.Warn("[Vote] malformed ClientVoteStart"); return; }
            if (!_peerIds.TryGetValue(peer, out var peerId)) return; // stamp the initiator from the authenticated connection
            Vote.CoopVoteManager.HostHandleClientStart(peerId, kind, Now());
        }

        private void HandleClientVoteCast(NetPeer peer, NetPacketReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Vote.NetVoteCodec.TryReadCast(reader, out var kind, out var choice)) { NetLogger.Warn("[Vote] malformed ClientVoteCast"); return; }
            if (!_peerIds.TryGetValue(peer, out var peerId)) return; // never trust a wire-supplied voter id
            Vote.CoopVoteManager.HostHandleCast(peerId, kind, choice, Now());
        }

        private void HandleHostVoteState(NetPeer peer, NetPacketReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (!Vote.NetVoteCodec.TryReadState(reader, out var snap)) { NetLogger.Warn("[Vote] malformed HostVoteState"); return; }
            Vote.CoopVoteManager.ClientApplySnapshot(snap);
        }

        // ------------------------------------------------------------------- FF-1 friendly-fire hit (msg 69)
        // Client→Host: "my player's shot hit player X for D". The host re-validates (FF setting, sender identity,
        // damage sanity, victim state, scene) and owns the result — apply to itself or relay via HostDamageRequest.

        internal void SendFriendlyFireHit(Gameplay.NetFriendlyFireHit msg)
        {
            if (_mode != NetMode.Client || _hostPeer == null || msg == null) return;
            try
            {
                msg.SentAt = Now();
                var w = NetMessage.For(NetMessageType.PlayerFriendlyFireHit);
                Gameplay.NetFriendlyFireHitCodec.Write(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[FF] failed to send hit request: {ex.Message}");
            }
        }

        private void HandleFriendlyFireHit(NetPeer peer, NetPacketReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Gameplay.NetFriendlyFireHitCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[FF] malformed PlayerFriendlyFireHit packet");
                return;
            }

            // Stamp the source from the authenticated connection — never trust the wire value.
            if (!_peerIds.TryGetValue(peer, out var sourcePeerId))
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[FF] ignoring hit request from unregistered peer {peer.Address}");
                return;
            }
            msg.SourcePeerId = sourcePeerId;

            // Authoritative gate: the host's own config is the session truth.
            if (!Plugin.Cfg.FriendlyFire.Value) return;
            float damage = Mathf.Clamp(msg.Damage, 0f, 1000f);
            if (damage <= 0f) return;
            if (string.IsNullOrWhiteSpace(msg.VictimPeerId)) return;
            if (msg.VictimPeerId == sourcePeerId) return; // no self-hits through this channel
            if (Gameplay.NetPlayerLifeManager.IsPeerDownOrDead(msg.VictimPeerId)) return;
            if (!msg.MatchesScene(_runStates.LocalState)) return;

            if (Plugin.Cfg.LogFriendlyFire.Value)
                NetLogger.Info($"[FF] hit request: source={sourcePeerId} victim={msg.VictimPeerId} dmg={damage:F1} type={msg.DamageTypeInt} seq={msg.Seq}");

            if (msg.VictimPeerId == _runStates.LocalState.PeerId)
            {
                Gameplay.NetPlayerLifeManager.ApplyFriendlyFireDamageToLocalHost(
                    damage, msg.DamageTypeInt, msg.HasPosition ? msg.Position : Vector3.zero,
                    $"player friendly fire ({sourcePeerId})");
            }
            else
            {
                Gameplay.NetPlayerLifeManager.ReportHostAuthoritativeEnemyDamage(
                    msg.VictimPeerId, damage, "player friendly fire",
                    msg.HasPosition ? msg.Position : Vector3.zero, msg.DamageTypeInt);
            }
        }

        internal IReadOnlyCollection<string> GetKnownPlayerLifePeerIds()
        {
            var ids = _sessions.Sessions
                .Where(s => s.State == NetConnectionState.Connected)
                .Select(s => s.PeerId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct()
                .ToList();

            if (ids.Count == 0 && !string.IsNullOrWhiteSpace(_runStates.LocalState.PeerId))
                ids.Add(_runStates.LocalState.PeerId);

            return ids.AsReadOnly();
        }

        private void HandleEnemyStateSnapshotTimer()
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableHostEnemyStateSnapshotMirror.Value) return;
            if (_clients.Count == 0) return;

            float hz = Plugin.Cfg.EnemyStateSnapshotSendRateHz.Value;
            if (hz <= 0f) return;
            float interval = 1f / hz;

            float now = Now();
            if (now - _lastEnemyStateSnapshotSendTime < interval) return;
            _lastEnemyStateSnapshotSendTime = now;

            // Phase 5.5-P1: refresh remote-player (client) interest positions so CollectHostEnemyStateSnapshots' interest
            // management treats enemies near a client — not just near the Host — as "near" (full snapshot rate).
            _remoteInterestScratch.Clear();
            _visualProxies.CollectInterestPositions(_remoteInterestScratch, now,
                Plugin.Cfg.RemotePlayerVisualTimeoutSeconds.Value);
            NetGameplayProbeManager.SetRemotePlayerInterestPositions(_remoteInterestScratch);

            // Phase 5.7-RB4 diag: measure the remote-interest feed directly — collected client position(s) vs the host
            // player position. LogOutput106 showed distRemoteMin == distHost exactly, i.e. the "remote" position equals
            // the host's. Dump real coordinates (time-throttled) to locate why the proxy reports the host position.
            if (Plugin.Cfg.LogEnemyInterestDiag.Value && now - _lastInterestFeedLogAt > 1f)
            {
                _lastInterestFeedLogAt = now;
                var ht = _localPlayer.LocalTransform;
                string hostPos = ht != null ? ht.position.ToString("F1") : "<none>";
                string firstRemote = _remoteInterestScratch.Count > 0 ? _remoteInterestScratch[0].ToString("F1") : "none";
                NetLogger.Info($"[InterestFeed] collectedRemote={_remoteInterestScratch.Count} firstRemote={firstRemote} hostPlayer={hostPos} visibleProxies={_visualProxies.VisibleCount} totalProxies={_visualProxies.ProxyCount}");
            }

            int maxPerPacket = GetEnemyStateSnapshotMaxPerPacket();
            var snapshots = NetGameplayProbeManager.CollectHostEnemyStateSnapshots(
                _runStates.LocalState,
                Plugin.Cfg.OnlySendAliveEnemyStateSnapshots.Value,
                256,
                ref _enemyStateSnapshotSequence);

            if (snapshots.Count == 0) return;

            foreach (var peer in _clients.ToArray())
                SendHostEnemyStateSnapshots(peer, snapshots, maxPerPacket);
        }

        private void HandleWorldRosterTimer()
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (_clients.Count == 0) return;
            if (!Plugin.Cfg.EnableHostEnemyStateSnapshotMirror.Value) return;

            var state = _runStates.LocalState;
            if (!state.HasLevel) return;

            float now = Now();
            bool revisionChanged = state.Revision != _lastWorldRosterSentRevision;
            bool periodicResend = now - _lastWorldRosterSendTime >= 30f;
            if (!revisionChanged && !periodicResend) return;
            if (now - _lastWorldRosterSendTime < 3f) return; // debounce after revision change

            _lastWorldRosterSendTime = now;
            _lastWorldRosterSentRevision = state.Revision;

            var records = NetGameplayProbeManager.BuildHostWorldRoster();
            if (records.Count == 0) return;

            foreach (var peer in _clients.ToArray())
                SendHostWorldRoster(peer, records, state.Revision);

            // Phase 5.3-E: alongside the roster, send the semantic level manifest so the client
            // can diff its provisional world and reconcile before runtime sync.
            if (Plugin.Cfg.EnableHostLevelManifest.Value)
            {
                var manifest = NetGameplayProbeManager.BuildLevelManifest("Host");
                if (manifest != null) SendHostLevelManifest(manifest);
            }
        }

        private void SendHostWorldRoster(NetPeer peer, List<NetWorldEntityRecord> records, int revision)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.HostWorldRoster);
                w.Put(revision);
                NetWorldEntityRosterCodec.Write(w, records);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
                NetLogger.Info($"[WorldRoster] Host sent roster peer={peer.Address} count={records.Count} revision={revision}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[WorldRoster] Host failed to send roster: {ex.Message}");
            }
        }

        private void HandleHostWorldRoster(NetPeer peer, NetDataReader reader)
        {
            try
            {
                if (_mode != NetMode.Client) return;
                int revision = reader.GetInt();
                var records = NetWorldEntityRosterCodec.Read(reader);
                NetGameplayProbeManager.ProcessHostWorldRoster(records, revision);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[WorldRoster] Client failed to process roster: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------ Phase 5.0 attack phase event

        internal void ReportHostAttackPhaseEvent(NetHostAttackPhaseEvent evt)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableHostAttackPhaseEvents.Value) return;
            if (!Plugin.Cfg.EnableHostDrivenEnemyProxy.Value) return;
            if (evt == null) return;
            if (_clients.Count == 0) return;

            foreach (var peer in _clients.ToArray())
                SendHostAttackPhaseEvent(peer, evt);
        }

        private void SendHostAttackPhaseEvent(NetPeer peer, NetHostAttackPhaseEvent evt)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.HostAttackPhaseEvent);
                NetHostAttackPhaseEventCodec.Write(w, evt);
                peer.Send(w, DeliveryMethod.ReliableUnordered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[AttackPhase] Failed to send: {ex.Message}");
            }
        }

        private void HandleHostAttackPhaseEvent(NetPeer peer, NetDataReader reader)
        {
            try
            {
                if (_mode != NetMode.Client) return;
                if (!Plugin.Cfg.EnableHostDrivenEnemyProxy.Value) return;
                if (!Plugin.Cfg.EnableHostAttackPhaseEvents.Value) return;

                if (!NetHostAttackPhaseEventCodec.TryRead(reader, out var evt))
                {
                    NetLogger.Warn("[AttackPhase] Malformed HostAttackPhaseEvent packet");
                    return;
                }

                NetGameplayProbeManager.ProcessHostAttackPhaseEvent(evt);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[AttackPhase] Receive error: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------ Phase 5.0 projectile visual spawn (P2)

        internal void ReportHostProjectileVisualSpawn(NetHostProjectileVisualSpawn evt)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableHostProjectileVisualSpawnEvent.Value) return;
            if (!Plugin.Cfg.EnableHostDrivenEnemyProxy.Value) return;
            if (evt == null) return;
            if (_clients.Count == 0) return;

            foreach (var peer in _clients.ToArray())
                SendHostProjectileVisualSpawn(peer, evt);
        }

        private void SendHostProjectileVisualSpawn(NetPeer peer, NetHostProjectileVisualSpawn evt)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.HostProjectileVisualSpawn);
                NetHostProjectileVisualSpawnCodec.Write(w, evt);
                peer.Send(w, DeliveryMethod.ReliableUnordered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ProjectileVisual] Failed to send: {ex.Message}");
            }
        }

        private void HandleHostProjectileVisualSpawn(NetPeer peer, NetDataReader reader)
        {
            try
            {
                if (_mode != NetMode.Client) return;
                if (!Plugin.Cfg.EnableHostProjectileVisualSpawnEvent.Value) return;

                if (!NetHostProjectileVisualSpawnCodec.TryRead(reader, out var evt))
                {
                    NetLogger.Warn("[ProjectileVisual] Malformed HostProjectileVisualSpawn packet");
                    return;
                }

                if (!NetRunStateBridge.TryGetLocalRunState(out var localState)) return;
                if (!evt.MatchesScene(localState)) return;

                // P2 TODO: spawn a visual-only no-damage proxy GameObject here.
                // For now this path is disabled (EnableHostProjectileVisualSpawnEvent=false, hardcoded).
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ProjectileVisual] Receive error: {ex.Message}");
            }
        }

        // ----------------------------------------------------------------
        // Phase 5.1: Host-authoritative enemy health sync
        // ----------------------------------------------------------------

        internal void ReportHostEnemyDamageEvent(NetHostEnemyDamageEvent evt)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableHostEnemyDamageEventSync.Value) return;
            if (evt == null) return;
            if (_clients.Count == 0) return;

            foreach (var peer in _clients.ToArray())
                SendHostEnemyDamageEvent(peer, evt);
        }

        private void SendHostEnemyDamageEvent(NetPeer peer, NetHostEnemyDamageEvent evt)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.HostEnemyDamageEvent);
                NetHostEnemyDamageEventCodec.Write(w, evt);
                peer.Send(w, DeliveryMethod.ReliableUnordered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[EnemyDamage] Failed to send: {ex.Message}");
            }
        }

        private void HandleHostEnemyDamageEvent(NetPeer peer, NetDataReader reader)
        {
            try
            {
                if (_mode != NetMode.Client) return;

                if (!NetHostEnemyDamageEventCodec.TryRead(reader, out var evt))
                {
                    NetLogger.Warn("[EnemyDamage] Malformed HostEnemyDamageEvent packet");
                    return;
                }

                NetGameplayProbeManager.ProcessHostEnemyDamageEvent(evt);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[EnemyDamage] Receive error: {ex.Message}");
            }
        }

        internal void ReportHostEnemyHealthState(NetHostEnemyHealthState state)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableHostEnemyHealthStateSync.Value) return;
            if (state == null) return;
            if (_clients.Count == 0) return;

            foreach (var peer in _clients.ToArray())
                SendHostEnemyHealthState(peer, state);
        }

        private void SendHostEnemyHealthState(NetPeer peer, NetHostEnemyHealthState state)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.HostEnemyHealthState);
                NetHostEnemyHealthStateCodec.Write(w, state);
                peer.Send(w, DeliveryMethod.ReliableUnordered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[EnemyHealth] Failed to send: {ex.Message}");
            }
        }

        private void HandleHostEnemyHealthState(NetPeer peer, NetDataReader reader)
        {
            try
            {
                if (_mode != NetMode.Client) return;

                if (!NetHostEnemyHealthStateCodec.TryRead(reader, out var state))
                {
                    NetLogger.Warn("[EnemyHealth] Malformed HostEnemyHealthState packet");
                    return;
                }

                NetGameplayProbeManager.ProcessHostEnemyHealthState(state);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[EnemyHealth] Receive error: {ex.Message}");
            }
        }

        // ----------------------------------------------------------------
        // Phase 5.3-B: Client → Host hit request
        // ----------------------------------------------------------------

        // HR-6: LiteNetLib keeps one reliable-ordered queue per channel, so one lost datagram holds up everything sent
        // after it on that channel until it is resent. The client's hit traffic (hit requests, ST-1 status requests and
        // the host's results) is the bulk of what a client sends in a fight; on its own channel a loss there no longer
        // delays deaths, boss events or level traffic on channel 0, and vice versa. The three stay on ONE channel
        // together: an on-hit status must reach the host before the hit it came with, and results keep request order.
        // Both ends must use the same count — a peer on another protocol version (41+) is refused at the handshake.
        // Results and deaths now travel separately, so a client may see the killing hit's result before or after the
        // host's death event (ClientHitTracker handles both). The client sends on this channel only once the host has
        // accepted its handshake: before that the host does not know the peer.
        private const byte ChannelCount = 2;
        private const byte CombatChannel = 1;

        /// <summary>Client: the host has accepted our handshake (it maps the host peer to its session id then).</summary>
        private bool HostAcceptedUs => _hostPeer != null && _peerIds.ContainsKey(_hostPeer);

        internal void SendClientHitRequest(NetClientHitRequest request)
        {
            if (_mode != NetMode.Client || _net == null) return;
            if (!Plugin.Cfg.EnableClientHitRequest.Value) return;
            if (request == null) return;
            if (_hostPeer == null || !HostAcceptedUs) return;

            try
            {
                var w = NetMessage.For(NetMessageType.ClientHitRequest);
                NetClientHitRequestCodec.Write(w, request);
                // HR-1: ordered, on the channel ST-1's status request uses — vanilla applies an on-hit status before the
                // damage, so the host must see the status (e.g. Crusader) before it settles the hit, and results come
                // back in request order. HR-6: that is the combat channel.
                _hostPeer.Send(w, CombatChannel, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ClientHit] Failed to send: {ex.Message}");
            }
        }

        private void HandleClientHitRequest(NetPeer peer, NetDataReader reader)
        {
            try
            {
                if (_mode != NetMode.Host) return;
                if (!Plugin.Cfg.EnableClientHitRequest.Value) return;

                if (!NetClientHitRequestCodec.TryRead(reader, out var request))
                {
                    NetLogger.Warn("[ClientHit] Malformed ClientHitRequest packet");
                    return;
                }

                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    NetLogger.Warn($"[ClientHit] Ignoring hit request from unregistered peer {peer.Address}");
                    return;
                }

                request.ClientPeerId = peerId;
                NetGameplayProbeManager.ProcessClientHitRequest(request, peerId);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[ClientHit] Receive error: {ex.Message}");
            }
        }

        // HR-1: host → the requesting client only. Never broadcast: the result is that peer's own hit.
        internal void SendHostHitResult(string peerId, NetHostHitResult result)
        {
            if (_mode != NetMode.Host || _net == null || result == null || string.IsNullOrEmpty(peerId)) return;
            var peer = FindPeerById(peerId);
            if (peer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.HostHitResult);
                NetHostHitResultCodec.Write(w, result);
                peer.Send(w, CombatChannel, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { NetLogger.Warn($"[ClientHit] failed to send HostHitResult to {peerId}: {ex.Message}"); }
        }

        private void HandleHostHitResult(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (peer != _hostPeer) return; // only the host settles hits
            if (!NetHostHitResultCodec.TryRead(reader, out var result))
            {
                NetLogger.Warn("[ClientHit] malformed HostHitResult packet");
                return;
            }
            NetGameplayProbeManager.ProcessHostHitResult(result);
        }

        // ---- Issue #5: client asks the host to run a one-shot TriggerSpawner ambush (host-authoritative) ----
        internal void SendClientTriggerSpawn(Gameplay.NetTriggerSpawn msg)
        {
            if (_mode != NetMode.Client || _net == null) return;
            if (!Plugin.Cfg.EnableTriggerSpawnSync.Value) return;
            if (msg == null || _hostPeer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientTriggerSpawn);
                Gameplay.NetTriggerSpawnCodec.Write(w, msg);
                _hostPeer.Send(w, DeliveryMethod.ReliableUnordered);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[TriggerSpawn] failed to send: {ex.Message}");
            }
        }

        private void HandleClientTriggerSpawn(NetPeer peer, NetDataReader reader)
        {
            try
            {
                if (_mode != NetMode.Host) return;
                if (!Plugin.Cfg.EnableTriggerSpawnSync.Value) return;
                if (!Gameplay.NetTriggerSpawnCodec.TryRead(reader, out var msg))
                {
                    NetLogger.Warn("[TriggerSpawn] malformed ClientTriggerSpawn packet");
                    return;
                }
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    NetLogger.Warn($"[TriggerSpawn] ignoring request from unregistered peer {peer.Address}");
                    return;
                }
                Gameplay.TriggerSpawnSyncManager.HandleClientTriggerRequest(msg, peerId);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[TriggerSpawn] receive error: {ex.Message}");
            }
        }

        // ----------------------------------------------------------------
        // Phase 5.3-E: Host-authoritative level manifest
        // ----------------------------------------------------------------

        internal void SendHostLevelManifest(NetLevelManifest manifest)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableHostLevelManifest.Value) return;
            if (manifest == null) return;
            if (_clients.Count == 0) return;

            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostLevelManifest);
                    NetLevelManifestCodec.Write(w, manifest);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex)
                {
                    NetLogger.Warn($"[LevelManifest] Host failed to send manifest: {ex.Message}");
                }
            }
            NetLogger.Info($"[LevelManifest] Host sent manifest peers={_clients.Count} rooms={manifest.Header.RoomCount} units={manifest.Header.UnitCount} combat={manifest.Header.CombatEnemyCount} specials={manifest.Header.SpecialEventCount} genHash={manifest.Header.GenerationHash} runtimeHash={manifest.Header.RuntimeHash}");
        }

        private void HandleHostLevelManifest(NetPeer peer, NetDataReader reader)
        {
            try
            {
                if (_mode != NetMode.Client) return;
                if (!Plugin.Cfg.EnableHostLevelManifest.Value) return;

                if (!NetLevelManifestCodec.TryRead(reader, out var manifest))
                {
                    NetLogger.Warn("[LevelManifest] Malformed HostLevelManifest packet");
                    return;
                }

                NetGameplayProbeManager.ProcessHostLevelManifest(manifest);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[LevelManifest] Receive error: {ex.Message}");
            }
        }

        // ----------------------------------------------------------------
        // Phase 5.3-F: Host → Client hit visual event
        // ----------------------------------------------------------------

        internal void ReportHostHitVisualEvent(NetHostHitVisualEvent evt)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableClientHitVisual.Value) return;
            if (evt == null || _clients.Count == 0) return;

            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostHitVisualEvent);
                    NetHostHitVisualEventCodec.Write(w, evt);
                    peer.Send(w, DeliveryMethod.ReliableUnordered);
                }
                catch (Exception ex)
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[HitVisual] Failed to send: {ex.Message}");
                }
            }
        }

        // HR-8: host → every client, reliable-ordered on channel 0 after the roster/state traffic that binds the unit.
        internal void ReportHostEnemyVisualState(Gameplay.NetHostEnemyVisualState evt)
        {
            if (_mode != NetMode.Host || _net == null || evt == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostEnemyVisualState);
                    Gameplay.NetHostEnemyVisualStateCodec.Write(w, evt);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[EnemyVisual] failed to send: {ex.Message}"); }
            }
        }

        // Team marks (issue #26): host → every client, reliable-ordered on channel 0.
        internal void BroadcastHostTeamMarks(Gameplay.TeamMarks.NetHostTeamMarks msg)
        {
            if (_mode != NetMode.Host || _net == null || msg == null || _clients.Count == 0) return;
            foreach (var peer in _clients.ToArray())
            {
                try
                {
                    var w = NetMessage.For(NetMessageType.HostTeamMarks);
                    Gameplay.TeamMarks.NetHostTeamMarksCodec.Write(w, msg);
                    peer.Send(w, DeliveryMethod.ReliableOrdered);
                }
                catch (Exception ex) { NetLogger.Warn($"[TeamMark] failed to send: {ex.Message}"); }
            }
        }

        private void HandleHostTeamMarks(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (peer != _hostPeer) return; // only the host decides
            if (!Gameplay.TeamMarks.NetHostTeamMarksCodec.TryRead(reader, out var msg))
            {
                NetLogger.Warn("[TeamMark] malformed HostTeamMarks packet");
                return;
            }
            Gameplay.TeamMarks.TeamMarkManager.Process(msg);
        }

        private void HandleHostEnemyVisualState(NetPeer peer, NetDataReader reader)
        {
            if (_mode != NetMode.Client) return;
            if (peer != _hostPeer) return; // only the host decides
            if (!Gameplay.NetHostEnemyVisualStateCodec.TryRead(reader, out var evt))
            {
                NetLogger.Warn("[EnemyVisual] malformed HostEnemyVisualState packet");
                return;
            }
            Gameplay.EnemyVisualStateSync.Process(evt);
        }

        private void HandleHostHitVisualEvent(NetPeer peer, NetDataReader reader)
        {
            try
            {
                if (_mode != NetMode.Client) return;
                if (!Plugin.Cfg.EnableClientHitVisual.Value) return;

                if (!NetHostHitVisualEventCodec.TryRead(reader, out var evt))
                {
                    NetLogger.Warn("[HitVisual] Malformed HostHitVisualEvent packet");
                    return;
                }

                NetGameplayProbeManager.ProcessHostHitVisualEvent(evt);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[HitVisual] Receive error: {ex.Message}");
            }
        }

        private void HandleLevelSeedPollTimer()
        {
            if (_mode == NetMode.Off || _net == null) return;
            if (!Plugin.Cfg.EnableLevelSeedAuthority.Value) return;

            float now = Now();
            if (now - _lastLevelSeedPollTime < 0.5f) return;
            _lastLevelSeedPollTime = now;

            NetLevelSeed.ReportObservedGameManagerSeed("NetService.LevelSeedPoll");
        }

        private void HandleRunStateTimer()
        {
            if (_mode == NetMode.Off || _net == null) return;
            if (!Plugin.Cfg.EnableRunStateNegotiation.Value) return;
            float interval = Plugin.Cfg.RunStateBroadcastIntervalSeconds.Value;
            if (interval < 1f) interval = 1f;

            float now = Now();
            if (now - _lastRunStateSendTime < interval) return;
            _lastRunStateSendTime = now;
            SendLocalRunStateToConnectedPeers();
            SendHostSceneRequestsForDriftedClients();
            TryLevelArrivalCatchUpAll(); // WID-7, RJ-2: also when the host is the one that finished loading last
        }

        private void SendLocalRunStateToConnectedPeers()
        {
            if (_net == null || _mode == NetMode.Off) return;
            if (!Plugin.Cfg.EnableRunStateNegotiation.Value) return;

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendRunState(peer, _runStates.LocalState);
            }
            else if (_hostPeer != null)
            {
                SendRunState(_hostPeer, _runStates.LocalState);
            }
        }

        private void SendRunState(NetPeer peer, NetRunState state)
        {
            try
            {
                if (state.Revision <= 0) return;
                var w = NetMessage.For(NetMessageType.RunStateUpdate);
                NetRunStateCodec.Write(w, state);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[RunState] Failed to send run state: {ex.Message}");
            }
        }

        // ---- LiteNetLib event handlers ----

        private void OnConnectionRequest(ConnectionRequest request)
        {
            if (_mode != NetMode.Host) { request.Reject(); return; }

            // MP-Cap: no player-count gate. This is a private session over direct IP or the Steam relay, not a
            // public server — the real ceiling is per-client bandwidth/CPU, not a hard-coded number.
            // Basic accept. Full key + version validation happens in HandshakeRequest message.
            request.Accept();
        }

        private void OnPeerConnected(NetPeer peer)
        {
            if (_mode == NetMode.Host)
            {
                if (!_clients.Contains(peer)) _clients.Add(peer);
                NetLogger.Info($"[Net] Peer connected from {peer.Address} — awaiting HandshakeRequest");
            }
            else
            {
                _hostPeer = peer;
                _clientConnectInProgress = false;
                _nextClientReconnectTime = 0f;
                NetLogger.Info($"[Net] Connected to host at {peer.Address} — sending HandshakeRequest");
                // SR-3: one snapshot per connection. The digests are taken now and the same entries are compared with
                // the host's answer.
                _presentedRequirements = Session.SessionRequirementRegistry.Snapshot();
                var w = NetMessage.For(NetMessageType.HandshakeRequest);
                NetHandshake.WriteRequest(w, Plugin.Cfg.PlayerName.Value,
                    Session.SessionRequirementBlockCodec.Encode(_presentedRequirements));
                peer.Send(w, DeliveryMethod.ReliableOrdered);
            }
        }

        private void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
        {
            if (_abortingJoin) return; // SR-3: this join was given up; whatever else the host sent is not acted on
            try
            {
                TouchPeer(peer);

                var msgType = (NetMessageType)reader.GetByte();
                switch (msgType)
                {
                    case NetMessageType.HandshakeRequest:
                        HandleHandshakeRequest(peer, reader);
                        break;

                    case NetMessageType.HandshakeAccepted:
                        HandleHandshakeAccepted(peer, reader);
                        break;

                    case NetMessageType.HandshakeRejected:
                        string rejectReason = reader.GetString();
                        NetLogger.Info($"[Net] Handshake rejected: {rejectReason}");
                        NetConnectFeedback.ReportError(UI.CoopLoc.Format("connect.error.hostRejected", "Host rejected: {reason}", ("reason", rejectReason)));
                        peer.Disconnect();
                        break;

                    case NetMessageType.Ping:
                        HandlePing(peer);
                        break;

                    case NetMessageType.Pong:
                        TouchPeer(peer);
                        if (Plugin.Cfg.EnableDebugLog.Value)
                            NetLogger.Debug("[Net] Pong received");
                        break;

                    case NetMessageType.RunStateUpdate:
                        HandleRunStateUpdate(peer, reader);
                        break;

                    case NetMessageType.HostSceneRequest:
                        HandleHostSceneRequest(peer, reader);
                        break;

                    case NetMessageType.ClientSceneAck:
                        HandleClientSceneResponse(peer, reader, accepted: true);
                        break;

                    case NetMessageType.ClientSceneRefused:
                        HandleClientSceneResponse(peer, reader, accepted: false);
                        break;

                    case NetMessageType.ClientHostGenerationInputRequest:
                        HandleClientHostGenerationInputRequest(peer, reader);
                        break;

                    case NetMessageType.ClientTransitionRequest:
                        HandleClientTransitionRequest(peer, reader);
                        break;

                    case NetMessageType.PlayerTransformVisual:
                        HandlePlayerTransformVisual(peer, reader);
                        break;

                    case NetMessageType.HostEnemyDeathEvent:
                        HandleHostEnemyDeathEvent(peer, reader);
                        break;

                    case NetMessageType.HostEnemyStateSnapshot:
                        HandleHostEnemyStateSnapshot(peer, reader);
                        break;

                    case NetMessageType.ClientEnemyDeathClaim:
                        HandleClientEnemyDeathClaim(peer, reader);
                        break;

                    case NetMessageType.PlayerLifeState:
                        HandlePlayerLifeState(peer, reader);
                        break;

                    case NetMessageType.HostWorldRoster:
                        HandleHostWorldRoster(peer, reader);
                        break;

                    case NetMessageType.HostAttackPhaseEvent:
                        HandleHostAttackPhaseEvent(peer, reader);
                        break;

                    case NetMessageType.HostProjectileVisualSpawn:
                        HandleHostProjectileVisualSpawn(peer, reader);
                        break;

                    case NetMessageType.HostEnemyDamageEvent:
                        HandleHostEnemyDamageEvent(peer, reader);
                        break;

                    case NetMessageType.HostEnemyHealthState:
                        HandleHostEnemyHealthState(peer, reader);
                        break;

                    case NetMessageType.ClientHitRequest:
                        HandleClientHitRequest(peer, reader);
                        break;

                    case NetMessageType.HostHitResult:
                        HandleHostHitResult(peer, reader);
                        break;

                    case NetMessageType.ClientTriggerSpawn:
                        HandleClientTriggerSpawn(peer, reader);
                        break;

                    case NetMessageType.ExternalModPayload:
                        HandleExternalModPayload(peer, reader);
                        break;

                    case NetMessageType.HostLevelManifest:
                        HandleHostLevelManifest(peer, reader);
                        break;

                    case NetMessageType.HostHitVisualEvent:
                        HandleHostHitVisualEvent(peer, reader);
                        break;

                    case NetMessageType.HostEnemyVisualState:
                        HandleHostEnemyVisualState(peer, reader);
                        break;

                    case NetMessageType.HostTeamMarks:
                        HandleHostTeamMarks(peer, reader);
                        break;

                    case NetMessageType.ClientBossStartRequest:
                        HandleClientBossStartRequest(peer, reader);
                        break;

                    case NetMessageType.HostBossEncounterStart:
                        HandleHostBossEncounterStart(peer, reader);
                        break;

                    case NetMessageType.ClientBossDialogCommitRequest:
                        HandleClientBossDialogCommitRequest(peer, reader);
                        break;

                    case NetMessageType.HostBossDialogCommit:
                        HandleHostBossDialogCommit(peer, reader);
                        break;

                    case NetMessageType.HostBossState:
                        HandleHostBossState(peer, reader);
                        break;

                    case NetMessageType.HostEmperorWormHead:
                        HandleEmperorWormHead(peer, reader);
                        break;

                    case NetMessageType.HostEmperorWormSectionDestroy:
                        HandleEmperorWormSectionDestroy(peer, reader);
                        break;

                    case NetMessageType.HostEmperorWormDeath:
                        HandleEmperorWormDeath(peer, reader);
                        break;

                    case NetMessageType.ClientEmperorFightStart:
                        HandleClientEmperorFightStart(peer, reader);
                        break;

                    case NetMessageType.HostEmperorFightStart:
                        HandleEmperorFightStart(peer, reader);
                        break;
                    case NetMessageType.HostEmperorSpiderTransform:
                        HandleEmperorSpiderTransform(peer, reader);
                        break;
                    case NetMessageType.ClientEmperorSpiderFightStart:
                        HandleClientEmperorSpiderFightStart(peer, reader);
                        break;
                    case NetMessageType.HostEmperorSpiderFightStart:
                        HandleEmperorSpiderFightStart(peer, reader);
                        break;
                    case NetMessageType.HostEmperorSpiderEvent:
                        HandleEmperorSpiderEvent(peer, reader);
                        break;

                    case NetMessageType.HostBossDynamicSpawn:
                        HandleHostBossDynamicSpawn(peer, reader);
                        break;

                    case NetMessageType.ClientBossHitRequest:
                        HandleClientBossHitRequest(peer, reader);
                        break;

                    case NetMessageType.HostBossHitVisual:
                        HandleHostBossHitVisual(peer, reader);
                        break;

                    case NetMessageType.HostBossDiscreteEvent:
                        HandleHostBossDiscreteEvent(peer, reader);
                        break;

                    case NetMessageType.ClientPikeJump:
                        HandleClientPikeJump(peer, reader);
                        break;

                    case NetMessageType.ClientUnitStatusRequest:
                        HandleClientUnitStatusRequest(peer, reader);
                        break;

                    case NetMessageType.HostCorpseGib:
                        HandleHostCorpseGib(peer, reader);
                        break;
                    case NetMessageType.HostUnitStatusState:
                        HandleHostUnitStatusState(peer, reader);
                        break;

                    case NetMessageType.ClientLuciaEyeReport:
                        HandleClientLuciaEyeReport(peer, reader);
                        break;

                    case NetMessageType.HostLuciaEyeState:
                        HandleHostLuciaEyeState(peer, reader);
                        break;

                    case NetMessageType.HostLuciaDeath:
                        HandleHostLuciaDeath(peer, reader);
                        break;

                    case NetMessageType.HostWitchPhase:
                        HandleHostWitchPhase(peer, reader);
                        break;

                    case NetMessageType.HostWitchP2Manifest:
                        HandleHostWitchP2Manifest(peer, reader);
                        break;

                    case NetMessageType.HostWitchP2Result:
                        HandleHostWitchP2Result(peer, reader);
                        break;

                    case NetMessageType.EndlessWaveState:
                        HandleHostEndlessWaveState(peer, reader);
                        break;
                    case NetMessageType.EndlessXpDrop:
                        HandleHostEndlessXpDrop(peer, reader);
                        break;
                    case NetMessageType.EndlessXpCollectRequest:
                        HandleEndlessXpCollectRequest(peer, reader);
                        break;
                    case NetMessageType.EndlessCardSelect:
                        HandleEndlessCardSelect(peer, reader);
                        break;
                    case NetMessageType.EndlessInteractable:
                        HandleEndlessInteractable(peer, reader);
                        break;
                    case NetMessageType.EndlessWorldCard:
                        HandleEndlessWorldCard(peer, reader);
                        break;
                    case NetMessageType.CompanionSpawnRequest:
                        HandleCompanionSpawnRequest(peer, reader);
                        break;
                    case NetMessageType.SummonSpawnRequest:
                        HandleSummonSpawnRequest(peer, reader);
                        break;
                    case NetMessageType.BreakableCatchUp:
                        HandleBreakableCatchUp(peer, reader);
                        break;
                    case NetMessageType.WorldStateCatchUp:
                        HandleWorldStateCatchUp(peer, reader);
                        break;
                    case NetMessageType.HostAmbushEvent:
                        HandleHostAmbushEvent(peer, reader);
                        break;
                    case NetMessageType.ClientAmbushTrip:
                        HandleClientAmbushTrip(peer, reader);
                        break;
                    case NetMessageType.EndlessCardManifest:
                        HandleEndlessCardManifest(peer, reader);
                        break;
                    case NetMessageType.EndlessCardRoll:
                        HandleEndlessCardRoll(peer, reader);
                        break;
                    case NetMessageType.EndlessCardVoteState:
                        HandleEndlessCardVoteState(peer, reader);
                        break;
                    case NetMessageType.EndlessCardVoteCast:
                        HandleEndlessCardVoteCast(peer, reader);
                        break;
                    case NetMessageType.EndlessXpCollected:
                        HandleEndlessXpCollected(peer, reader);
                        break;
                    case NetMessageType.HostRuntimeSpawn:
                        HandleHostRuntimeSpawn(peer, reader);
                        break;

                    case NetMessageType.PlayerWeaponFire:
                        HandlePlayerWeaponFire(peer, reader);
                        break;

                    case NetMessageType.PlayerHeldWeapon:
                        HandlePlayerHeldWeapon(peer, reader);
                        break;

                    case NetMessageType.DoorBlockerOpen:
                        HandleDoorBlockerOpen(peer, reader);
                        break;

                    case NetMessageType.OpenableDoorOpen:
                        HandleOpenableDoorOpen(peer, reader);
                        break;

                    case NetMessageType.CryptChallengeState:
                        HandleCryptChallengeState(peer, reader);
                        break;

                    case NetMessageType.CardinalFightEvent:
                        HandleCardinalFightEvent(peer, reader);
                        break;

                    case NetMessageType.GateState:
                        HandleGateState(peer, reader);
                        break;
                    case NetMessageType.TriggerDoors:
                        HandleTriggerDoors(peer, reader);
                        break;
                    case NetMessageType.ClientArenaEnter:
                        HandleClientArenaEnter(peer, reader);
                        break;
                    case NetMessageType.ArenaCommand:
                        HandleArenaCommand(peer, reader);
                        break;
                    case NetMessageType.BreakableBreak:
                        HandleBreakableBreak(peer, reader);
                        break;

                    case NetMessageType.ThrowableEffect:
                        HandleThrowableEffect(peer, reader);
                        break;

                    case NetMessageType.ThrowableProjectile:
                        HandleThrowableProjectile(peer, reader);
                        break;
                    case NetMessageType.ChestOpenRequest:
                        HandleChestOpenRequest(peer, reader);
                        break;
                    case NetMessageType.ChestOpened:
                        HandleChestOpened(peer, reader);
                        break;
                    case NetMessageType.LootableTriggerRequest:
                        HandleLootableRequest(peer, reader);
                        break;
                    case NetMessageType.LootableTriggered:
                        HandleLootableTriggered(peer, reader);
                        break;
                    case NetMessageType.TargetDummyDamage:
                        HandleTargetDummyDamage(peer, reader);
                        break;
                    case NetMessageType.ThrowableFlight:
                        HandleThrowableFlight(peer, reader);
                        break;

                    case NetMessageType.WorldPickupSpawn:
                        HandleWorldPickupSpawn(peer, reader);
                        break;

                    case NetMessageType.WorldPickupTakeRequest:
                        HandleWorldPickupTakeRequest(peer, reader);
                        break;

                    case NetMessageType.WorldPickupSettle:
                        HandleWorldPickupSettle(peer, reader);
                        break;

                    case NetMessageType.WorldPickupHeld:
                        HandleWorldPickupHeld(peer, reader);
                        break;

                    case NetMessageType.WorldPickupRemoved:
                        HandleWorldPickupRemoved(peer, reader);
                        break;

                    case NetMessageType.ClientRoomEnter:
                        HandleClientRoomEnter(peer, reader);
                        break;

                    case NetMessageType.HostRoomMembership:
                        HandleHostRoomMembership(peer, reader);
                        break;

                    case NetMessageType.RunStatsFinalized:
                        HandleRunStatsFinalized(peer, reader);
                        break;

                    case NetMessageType.PlayerFriendlyFireHit:
                        HandleFriendlyFireHit(peer, reader);
                        break;

                    case NetMessageType.SessionSettings:
                        HandleSessionSettings(peer, reader);
                        break;
                    case NetMessageType.ClientVoteStart:
                        HandleClientVoteStart(peer, reader);
                        break;
                    case NetMessageType.ClientVoteCast:
                        HandleClientVoteCast(peer, reader);
                        break;
                    case NetMessageType.HostVoteState:
                        HandleHostVoteState(peer, reader);
                        break;

                    case NetMessageType.Disconnect:
                        string disconnMsg = reader.GetString();
                        NetLogger.Info($"[Net] Disconnect: {disconnMsg}");
                        break;

                    case NetMessageType.SessionSnapshot:
                    case NetMessageType.PeerJoined:
                    case NetMessageType.PeerLeft:
                        NetLogger.Warn($"[Net] Session message type {(byte)msgType} is reserved but not implemented yet");
                        break;

                    default:
                        NetLogger.Warn($"[Net] Unknown message type: {(byte)msgType}");
                        break;
                }
            }
            catch (Exception ex)
            {
                NetLogger.Error($"[Net] Receive error: {ex.Message}");
            }
        }

        private void HandleHandshakeRequest(NetPeer peer, NetPacketReader reader)
        {
            if (_mode != NetMode.Host) return;

            // SR-3: a peer is compared once, when it joins. A second request from a peer that is already a session
            // member would let it replace what it presented, so it is not read at all.
            if (_peerIds.TryGetValue(peer, out var knownPeerId))
            {
                NetLogger.Warn($"[Net] Ignoring a repeated HandshakeRequest from peer {knownPeerId}");
                return;
            }

            if (!NetHandshake.TryReadRequest(reader, out var data))
            {
                RejectPeer(peer, "Malformed handshake packet");
                return;
            }
            if (data.Magic != NetHandshake.ProtocolMagic)
            {
                RejectPeer(peer, $"Wrong protocol magic: '{data.Magic}'");
                return;
            }
            if (data.ProtocolVersion != NetHandshake.ProtocolVersion)
            {
                RejectPeer(peer, $"Protocol version mismatch: client={data.ProtocolVersion} host={NetHandshake.ProtocolVersion}");
                return;
            }
            if (data.ConnectionKey != Plugin.Cfg.ConnectionKey.Value)
            {
                RejectPeer(peer, "Wrong connection key");
                return;
            }
            if (Plugin.Cfg.RequireSameModVersion.Value && data.ModVersion != ModInfo.Version)
            {
                RejectPeer(peer, $"Mod version mismatch: client={data.ModVersion} host={ModInfo.Version}");
                return;
            }
            // GU102-3: the same switch also requires the same game build — builds reuse enum values on the wire.
            if (Plugin.Cfg.RequireSameModVersion.Value && data.GameVersion != NetHandshake.LocalGameVersion)
            {
                RejectPeer(peer, $"Game version mismatch: client={data.GameVersion} host={NetHandshake.LocalGameVersion}");
                return;
            }

            // SR-3: only now, for a peer that passed every check above, is its requirement block decoded and are this
            // machine's digest callbacks run. On this protocol the block is always present.
            if (!Session.SessionRequirementBlockCodec.TryDecode(data.RequirementBlock, out var clientRequirements))
            {
                RejectPeer(peer, "Malformed handshake packet");
                return;
            }
            Session.SessionRequirementEntry[] hostRequirements = Session.SessionRequirementRegistry.Snapshot();
            var comparison = Session.SessionContentComparison.Compare(hostRequirements, clientRequirements, Session.VanillaItemIds.Ceiling);

            float now = Now();
            var session = _sessions.RegisterRemoteClient(
                data.PlayerName,
                data.ModVersion,
                peer.Address.ToString(),
                now,
                data.PlayerKey,
                out string? continuesPeerId);
            // The policy first, then the peer id: no message may find a peer that has an id and no policy.
            _itemIds.SetPolicy(session.PeerId, comparison.CreatePolicy());
            _contentComparisons[session.PeerId] = comparison;
            _peerIds[peer] = session.PeerId;
            session.DevEntitlement = data.DevEntitlement;
            // RS-8: a player who reconnected keeps the run-stats card it had.
            if (continuesPeerId != null)
            {
                Gameplay.NetRunStatsManager.ContinuePlayer(session.PeerId, continuesPeerId);
                NetLogger.Info($"[Session] {session.PeerId} is the player who was {continuesPeerId} (reconnected)");
            }
            // DEV-1: fold the newcomer's dev entitlement into the session decision (may auto-enable/fail-closed).
            CoopDevAuthority.HostPeerJoined(session.PeerId, data.DevEntitlement);
            Vote.CoopVoteManager.HostOnMembershipChanged(Now()); // VOTE-1: a live vote's consensus is now void

            NetLogger.Info($"[Net] Handshake OK — player='{session.PlayerName}' v={data.ModVersion} game={data.GameVersion} devAccess={data.DevEntitlement}");
            NetLogger.Info($"[Session] Peer joined: id={session.PeerId} slot={session.Slot} name='{session.PlayerName}' endpoint={session.EndPoint}");
            UI.CoopToasts.Notify(UI.CoopLoc.Format("toast.playerJoined", "{name} joined", ("name", session.PlayerName)));
            if (!comparison.IsMatch)
            {
                // A host never turns a player away for content. It is told, and that player's link withholds the ids
                // the differing content occupies.
                NetLogger.Info($"[SessionReq] content of peer {session.PeerId} differs: {Session.SessionDifferenceText.ForLog(comparison)}");
                // {list} is filled before {name}: the list is sanitised text, the name is the peer's own and must not
                // be able to bring a placeholder for a later replacement.
                UI.CoopToasts.NotifyImportant(UI.CoopLoc.Format("toast.contentDiffersPeer",
                    "{name} has different content ({list}). Items from it are not shared between you.",
                    ("list", Session.SessionDifferenceText.ForPlayer(comparison)), ("name", session.PlayerName)));
            }

            var w = NetMessage.For(NetMessageType.HandshakeAccepted);
            NetHandshake.WriteAccepted(
                w,
                session.PeerId,
                session.Slot,
                "host",
                Plugin.Cfg.PlayerName.Value,
                Session.HostRoomToken.Value,
                Session.SessionRequirementBlockCodec.Encode(hostRequirements));
            peer.Send(w, DeliveryMethod.ReliableOrdered);
            SendRunState(peer, _runStates.LocalState);
            // FF-1: push the host-authoritative session settings so a (re)joining client knows the friendly-fire
            // state immediately — it defaults to OFF until told otherwise.
            SendSessionSettingsToPeer(peer);

            // Phase 5.3-K P0-3: proactively push the latest host generation input so a Client whose load
            // gate is waiting does not depend on a keypress or drift detection.
            if (Plugin.Cfg.EnableHostSceneRequestProtocol.Value)
                SendCurrentHostSceneRequestToPeer(peer, "handshake");
        }

        private void HandleHandshakeAccepted(NetPeer peer, NetPacketReader reader)
        {
            if (_mode != NetMode.Client) return;

            // SR-3: the host is compared once per connection. A second HandshakeAccepted, or one from anyone but the
            // host this client connected to, would replace what was compared, so it is not read at all.
            if (peer != _hostPeer || _peerIds.ContainsKey(peer))
            {
                NetLogger.Warn("[Net] Ignoring an unexpected HandshakeAccepted");
                return;
            }

            // On this protocol a host sends the whole message, with a room token and a requirement block that decode.
            // Anything less cannot be compared, and a host that cannot be compared is not joined.
            if (!NetHandshake.TryReadAccepted(reader, out var data)
                || !Session.HostRoomToken.IsValid(data.RoomToken)
                || !Session.SessionRequirementBlockCodec.TryDecode(data.RequirementBlock, out var hostRequirements))
            {
                AbortClientJoin(peer, "bad-session-data", UI.CoopLoc.Get("connect.error.badSessionData",
                    "Not joined: the host sent session data this version cannot read."));
                return;
            }
            var comparison = Session.SessionContentComparison.Compare(_presentedRequirements, hostRequirements, Session.VanillaItemIds.Ceiling);

            // SR-4: a host whose content differs is joined only on the player's own decision. One already given in
            // this process for this room and these exact differences stands (a reconnect does not ask again). Otherwise
            // the connect page asks; with no page open there is nowhere to ask and the join is given up. Decided before
            // anything of the session is registered: a join that is given up leaves no session behind.
            bool awaitDecision = false;
            if (!comparison.IsMatch)
            {
                NetLogger.Info($"[SessionReq] content of the host differs: {Session.SessionDifferenceText.ForLog(comparison)}");
                if (Session.NetContentConsent.HasConsent(data.RoomToken, comparison))
                    NetLogger.Info("[SessionReq] the player already accepted these differences with this room");
                else if (Session.NetContentConsent.CanPrompt)
                    awaitDecision = true;
                else
                {
                    AbortClientJoin(peer, "content-differs-no-prompt", UI.CoopLoc.Format("connect.error.contentDiffers",
                        "Not joined: your content differs from the host's ({list}). Open the SULFUR Together page and join from there to see the differences and decide.",
                        ("list", Session.SessionDifferenceText.ForPlayer(comparison))));
                    return;
                }
            }

            float now = Now();
            {
                var local = _sessions.RegisterLocalClient(
                    data.AssignedPeerId,
                    data.AssignedSlot,
                    Plugin.Cfg.PlayerName.Value,
                    ModInfo.Version,
                    now);
                _sessions.RegisterRemoteHost(
                    data.HostPeerId,
                    data.HostPlayerName,
                    data.HostModVersion,
                    peer.Address.ToString(),
                    now);
                // The policy first, then the peer id (see ItemIdPeerKey): from here on the link to the host is compared.
                _itemIds.SetPolicy(Session.NetItemIdSeam.HostLink, comparison.CreatePolicy());
                _contentComparisons[Session.NetItemIdSeam.HostLink] = comparison;
                _peerIds[peer] = data.HostPeerId;
                _runStates.SetLocalIdentity(local.PeerId, local.PlayerName);

                NetLogger.Info("[Net] Handshake accepted by host — session established");
                NetLogger.Info($"[Session] Local session assigned: id={local.PeerId} slot={local.Slot} name='{local.PlayerName}'");
                NetLogger.Info($"[Session] Host session known: id={data.HostPeerId} name='{data.HostPlayerName}'");

                _hostDisplayName = data.HostPlayerName;
                if (awaitDecision)
                {
                    // Connected and not linked, exactly like a player who has not pressed the link key: the client stays
                    // in its own world and the link to the host already withholds the differing content's ids. The join
                    // is neither reported as connected nor announced until the player decides.
                    NetLinkState.SetClientLinked(false, "content-consent", announce: false);
                    Session.NetContentConsent.Begin(this, data.RoomToken, data.HostPlayerName, comparison, Now());
                    NetLogger.Info("[SessionReq] waiting for the player's decision on the connect page");
                }
                else
                {
                    UI.CoopToasts.Notify(UI.CoopLoc.Format("toast.connectedTo", "Connected to {host}", ("host", data.HostPlayerName)));
                    NetConnectFeedback.ReportConnected();
                }
                SendRunState(peer, _runStates.LocalState);
            }
            // DEV-1: mod now owns dev mode for this client; the host will push the session value right after.
            CoopDevAuthority.OnClientConnected();
        }

        /// <summary>
        /// SR-4 (client): the player chose to join the host although its content differs. Called by
        /// <see cref="CoopConnection"/> outside the network poll. The client links and asks the host for its current
        /// scene request; the answer goes through the same automatic follow a join with matching content takes, with
        /// the host's state as it is now rather than as it was when the question was put.
        /// </summary>
        internal void OnContentConsentAccepted()
        {
            if (_mode != NetMode.Client || _abortingJoin) return;
            if (_hostPeer == null || !_peerIds.ContainsKey(_hostPeer))
            {
                AbortClientJoin(_hostPeer, "consent-link-lost", UI.CoopLoc.Get("connect.error.consentLinkLost",
                    "Not joined: the connection closed before you decided."));
                return;
            }
            NetLogger.Info("[SessionReq] the player chose to join; linking and asking the host for its scene");
            // Not announced as a link change: "Connected to" below is the one message for a completed join.
            NetLinkState.SetClientLinked(true, "content-consent-accepted", announce: false);
            UI.CoopToasts.Notify(UI.CoopLoc.Format("toast.connectedTo", "Connected to {host}", ("host", _hostDisplayName)));
            NetConnectFeedback.ReportConnected();
            SendClientHostGenerationInputRequest(0);
        }

        /// <summary>
        /// SR-3 (client): give up joining this host. The link is closed at once, so the host sees the player leave, and
        /// nothing more from it is acted on. Stopping the service itself is left to <see cref="CoopConnection"/> on its
        /// next tick: this runs inside the network poll, which must not tear down the socket it is reading.
        /// <paramref name="playerMessage"/> is what the connect page and a toast tell the player.
        /// </summary>
        private void AbortClientJoin(NetPeer? peer, string reason, string playerMessage)
        {
            if (_mode != NetMode.Client || _abortingJoin) return;
            _abortingJoin = true;
            NetLogger.Info($"[Net] Join aborted (reason={reason})");
            try { peer?.Disconnect(); }
            catch (Exception ex) { NetLogger.Warn($"[Net] disconnect on abort failed: {ex.Message}"); }
            CoopConnection.RequestStop(this, reason, playerMessage);
        }

        private void HandleRunStateUpdate(NetPeer peer, NetPacketReader reader)
        {
            if (!Plugin.Cfg.EnableRunStateNegotiation.Value) return;

            if (!NetRunStateCodec.TryRead(reader, out var state))
            {
                NetLogger.Warn("[RunState] Malformed RunStateUpdate packet");
                return;
            }

            string peerId;
            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out peerId))
                {
                    NetLogger.Warn($"[RunState] Ignoring state from unregistered peer {peer.Address}");
                    return;
                }
            }
            else
            {
                peerId = string.IsNullOrWhiteSpace(state.PeerId) ? "host" : state.PeerId;
            }

            _runStates.UpdateRemote(peerId, state, Now());
            if (Plugin.Cfg.EnableDebugLog.Value)
                NetLogger.Debug($"[RunState] Remote update: {state.ToCompactString()}");

            ReportRunStateDiagnostics(peerId);
            TrySendHostSceneRequest(peerId);
            TryLevelArrivalCatchUp(peerId); // WID-7, RJ-2: a client that has just arrived in the host's level
        }

        private void ReportRunStateDiagnostics(string peerId)
        {
            if (Plugin.Cfg.EnableHostSceneAuthority.Value && Plugin.Cfg.WarnOnClientSceneDrift.Value)
            {
                if (_mode == NetMode.Client && peerId == "host")
                {
                    if (_runStates.TryBuildHostAuthorityWarning(out var authorityWarning))
                        NetLogger.Warn(authorityWarning);
                    return;
                }

                if (_mode == NetMode.Host)
                {
                    if (_runStates.TryBuildClientSceneDriftWarning(peerId, out var driftWarning))
                        NetLogger.Warn(driftWarning);
                    return;
                }
            }

            if (Plugin.Cfg.WarnOnRunStateMismatch.Value && _runStates.TryBuildMismatchWarning(peerId, out var warning))
            {
                NetLogger.Warn(warning);
                return;
            }

            if (Plugin.Cfg.EnableDebugLog.Value && _runStates.TryBuildStateDifferenceNotice(peerId, out var stateNotice))
                NetLogger.Debug(stateNotice);
        }

        // ---- Phase 2.6 manual client scene follow ----

        private void HandleManualClientSceneFollowInput()
        {
            if (_net == null) return;
            if (!Plugin.Cfg.EnableHostSceneRequestProtocol.Value) return;

            // Phase 5.6-LK: Host toggles its 联机状态 (mod multiplayer on/off).
            if (_mode == NetMode.Host)
            {
                try
                {
                    var hk = Plugin.Cfg.HostLinkToggleKey.Value;
                    if (!IsUnsafeManualFollowKey(hk.MainKey) && hk.IsDown())
                        NetLinkState.ToggleHost("host key");
                }
                catch (Exception ex) { NetLogger.Warn($"[LinkState] host toggle key check failed: {ex.Message}"); }
                return;
            }

            if (_mode != NetMode.Client || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableManualClientSceneFollow.Value) return;

            // Phase 5.6-LK: PageUp UNLINKS — leave 联机状态 and play the local run independently.
            try
            {
                var uk = Plugin.Cfg.ClientUnlinkKey.Value;
                if (!IsUnsafeManualFollowKey(uk.MainKey) && uk.IsDown())
                {
                    NetLinkState.SetClientLinked(false, "user-unlink-key");
                    return;
                }
            }
            catch (Exception ex) { NetLogger.Warn($"[LinkState] unlink key check failed: {ex.Message}"); }

            try
            {
                var shortcut = Plugin.Cfg.ManualClientSceneFollowKey.Value;
                if (IsUnsafeManualFollowKey(shortcut.MainKey))
                {
                    if (!_manualFollowKeyWarningShown)
                    {
                        _manualFollowKeyWarningShown = true;
                        NetLogger.Warn($"[SceneFollow] Manual follow key '{shortcut}' is reserved by SULFUR DevTools/F-key bindings and is ignored to avoid toggling invulnerability. Change NetworkSceneAuthority.ManualClientSceneFollowKey to PageDown or another non-F-key.");
                    }
                    return;
                }

                if (!shortcut.IsDown()) return;
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[SceneFollow] Manual follow key check failed: {ex.Message}");
                return;
            }

            // SR-4: while the join waits for the player's decision about differing content, the link key does nothing.
            // The manual follow below does not check the link state when a host request is cached, so it is stopped here.
            if (Session.NetContentConsent.IsPending)
            {
                NetLogger.Info("[SceneFollow] link key ignored: the join waits for a decision on the connect page");
                return;
            }

            // Phase 5.6-LK: PageDown LINKS — enter 联机状态 then follow the host.
            NetLinkState.SetClientLinked(true, "user-link-key");
            AttemptManualClientSceneFollow();
        }

        private static bool IsUnsafeManualFollowKey(KeyCode key)
        {
            // SULFUR binds several F-keys to DevTools features. F6 was observed toggling
            // Player invulnerability / GodMode, which then caused infinite ammo and no-damage behavior.
            // Treat all F-keys as reserved for this early co-op prototype.
            return key >= KeyCode.F1 && key <= KeyCode.F15;
        }

        private void AttemptManualClientSceneFollow()
        {
            if (_mode != NetMode.Client || _hostPeer == null) return;

            if (!_sceneRequests.HasLastHostRequestTarget(out var request))
            {
                // Phase 5.6-LK-P5: the host only broadcasts a HostSceneRequest on scene-NAME drift, so when both
                // players sit in the SAME-named hub (ChurchHub) with different instance seeds it never sends one,
                // and the client could never join from a safe zone. A LINKED client has explicitly asked to join,
                // so fall back to the host's RUN STATE (which carries the host's hub scene + seed) directly even
                // when ManualClientSceneFollowRequiresHostRequest is set.
                if (Plugin.Cfg.ManualClientSceneFollowRequiresHostRequest.Value && !NetLinkState.ClientLinked)
                {
                    NetLogger.Info("[SceneFollow] Manual follow ignored: no HostSceneRequest has been received yet.");
                    return;
                }

                if (!_runStates.TryGetRemote("host", out var hostState) || !hostState.HasLevel)
                {
                    NetLogger.Info("[SceneFollow] Manual follow ignored: no host run state target is known.");
                    return;
                }

                NetLogger.Info($"[SceneFollow] Manual follow using host run state (no HostSceneRequest; linked={NetLinkState.ClientLinked}) target={hostState.ChapterName}:{hostState.LevelIndex} seed={(hostState.HasLevelSeed ? hostState.LevelSeed.ToString() : "?")}");

                request = new NetHostSceneRequest
                {
                    RequestId       = "manual-host-state-" + (int)(Now() * 1000f),
                    HostPeerId      = string.IsNullOrWhiteSpace(hostState.PeerId) ? "host" : hostState.PeerId,
                    HostPlayerName  = hostState.PlayerName,
                    ChapterName     = hostState.ChapterName,
                    LevelIndex      = hostState.LevelIndex,
                    LoadingMode     = hostState.LoadingMode,
                    SpawnIdentifier = hostState.SpawnIdentifier,
                    HostGameState   = hostState.GameState,
                    HasLevelSeed    = hostState.HasLevelSeed,
                    LevelSeed       = hostState.LevelSeed,
                    LevelGenerator  = hostState.LevelGenerator,
                    HostRevision    = hostState.Revision,
                    Reason          = "ManualFollowHostRunState",
                    AutoLoadAllowed = false,
                };
            }

            // Phase 5.6-DL P2: refuse a STALE manual follow. After an all-players-down the host returns to the
            // hub, but the client may still have the PRE-DEATH combat request cached as its "last host request".
            // Following it on a key press double-loads (combat level then hub) and corrupts the player spawn —
            // the player unit unbinds and only the camera is controllable. If the host's CURRENT known run state
            // has moved away from the cached request's scene, the cached request is stale: refuse and let the hub
            // session-return auto-follow bring the client to the host's actual location.
            if (request.HasTargetScene
                && _runStates.TryGetRemote("host", out var currentHostState) && currentHostState.HasLevel
                && !NetSceneName.SameScene(currentHostState.ChapterName, currentHostState.LevelIndex, request.ChapterName, request.LevelIndex))
            {
                NetLogger.Info($"[SceneFollow] Manual follow refused: cached host request target={request.TargetSceneKey()} is stale (host now at {currentHostState.ChapterName}:{currentHostState.LevelIndex}); auto-follow will reconcile.");
                return;
            }

            if (_runStates.LocalState.HasLevel
                && request.HasTargetScene
                && NetSceneName.SameScene(_runStates.LocalState.ChapterName, _runStates.LocalState.LevelIndex, request.ChapterName, request.LevelIndex)
                && (!Plugin.Cfg.RequireSameLevelSeedForSceneMatch.Value || (request.HasLevelSeed && _runStates.LocalState.HasLevelSeed && request.LevelSeed == _runStates.LocalState.LevelSeed)))
            {
                var already = _sceneRequests.BuildClientResponse(
                    request,
                    _runStates.LocalState,
                    _runStates.LocalState.PeerId,
                    Plugin.Cfg.PlayerName.Value,
                    "Manual follow skipped; client is already in requested host scene.",
                    "Arrived");
                SendClientSceneResponse(_hostPeer, already, ack: true);
                return;
            }

            _sceneRequests.RecordManualFollowAttempt(request);
            NetLogger.Info($"[SceneFollow] Manual follow requested by user: {request.ToCompactString()}");

            if (NetManualSceneFollower.TryFollow(request, out var result))
            {
                NetLogger.Info($"[SceneFollow] {result}");
                // Phase 5.4-A P0-D: manual follow is an explicit user action — never blocked by ClientJoinMode.
                // The session is marked joined when the resulting local GoToLevel confirms the target scene.
                NetLogger.Info($"[JoinFlow] manual follow confirmed target={request.TargetSceneKey()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} preserving-local-run=false");

                var response = _sceneRequests.BuildClientResponse(
                    request,
                    _runStates.LocalState,
                    _runStates.LocalState.PeerId,
                    Plugin.Cfg.PlayerName.Value,
                    "Manual scene follow invoked; waiting for local GoToLevel/RunState update.",
                    "FollowInvoked");
                SendClientSceneResponse(_hostPeer, response, ack: response.IsInTargetScene);
            }
            else
            {
                NetLogger.Warn($"[SceneFollow] Manual follow failed: {result}");

                var response = _sceneRequests.BuildClientResponse(
                    request,
                    _runStates.LocalState,
                    _runStates.LocalState.PeerId,
                    Plugin.Cfg.PlayerName.Value,
                    "Manual scene follow failed: " + result,
                    "Refused");
                SendClientSceneResponse(_hostPeer, response, ack: false);
            }
        }

        // ---- Phase 2.5 host-scene request protocol skeleton ----

        private void SendHostSceneRequestsForDriftedClients()
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableHostSceneAuthority.Value) return;
            if (!Plugin.Cfg.EnableHostSceneRequestProtocol.Value) return;
            if (!Plugin.Cfg.AutoSendHostSceneRequestOnDrift.Value) return;
            if (!_runStates.LocalState.HasLevel) return;

            foreach (var kv in _peerIds)
                TrySendHostSceneRequest(kv.Value);
        }

        private void TrySendHostSceneRequest(string peerId)
        {
            if (_mode != NetMode.Host || _net == null) return;
            if (!Plugin.Cfg.EnableHostSceneAuthority.Value) return;
            if (!Plugin.Cfg.EnableHostSceneRequestProtocol.Value) return;
            if (!Plugin.Cfg.AutoSendHostSceneRequestOnDrift.Value) return;
            if (string.IsNullOrWhiteSpace(peerId)) return;
            if (!_runStates.TryGetRemote(peerId, out var clientState)) return;

            var peer = FindPeerById(peerId);
            if (peer == null) return;

            if (!_sceneRequests.TryCreateHostSceneRequest(
                peerId,
                Plugin.Cfg.PlayerName.Value,
                _runStates.LocalState,
                clientState,
                Now(),
                Plugin.Cfg.HostSceneRequestIntervalSeconds.Value,
                out var request))
            {
                return;
            }

            SendHostSceneRequest(peer, request);
        }

        private void SendHostSceneRequest(NetPeer peer, NetHostSceneRequest request)
        {
            // Phase 5.6-LK: when the host's 联机状态 is off it acts single-player — broadcast no scene changes.
            if (_mode == NetMode.Host && !NetLinkState.HostLinked) return;
            try
            {
                // Classify the request's target using BOTH chapter and graph. Hubs/safezones (ChurchHub,
                // ChurchHub_Xmas, ...) are MakerGraph-generated and DO need a seed; only a pure menu may be seedless.
                var snap = NetGenerationInputCapture.LastFinalizedSnapshot;
                bool hubTarget = request.HasTargetScene
                    && (NetSceneClassify.IsHubOrSafeZoneChapter(request.ChapterName)
                        || NetSceneClassify.IsHubOrSafeZoneGraph(request.GraphName)
                        || NetClientLoadGate.IsHubOrMenuTarget(request.ChapterName, request.LoadingMode, request.LevelIndex));
                bool combatTarget = request.HasTargetScene && !hubTarget
                    && NetClientLoadGate.IsCombatTarget(request.ChapterName, request.LoadingMode, request.LevelIndex);
                bool snapIsHub = snap != null && snap.Finalized && NetSceneClassify.IsHubOrSafeZoneGraph(snap.GraphName);
                bool deferHubReturn = false;

                // Phase LK-UnknownFollow: several chapter families match no combat keyword and classify as Unknown —
                // DebugChapter (DevTools), DLC_01_RobotHeaven_* (the DLC), EndlessMode, ChallengeEnvironments,
                // Onboarding. They are still seeded MakerGraph levels the client must follow the host into, exactly
                // like combat. Any finalized, seeded, NON-hub target that isn't a menu is therefore treated as a
                // combat-like target so it reuses the combat seed + used-sets pipeline (fills seed/usedSets from the
                // finalized snapshot below and gets AutoLoadAllowed). Menus have no generated seed and hubs are
                // matched first, so neither is captured here.
                bool menuTarget = request.HasTargetScene && !hubTarget
                    && NetClientLoadGate.IsHubOrMenuTarget(request.ChapterName, request.LoadingMode, request.LevelIndex);
                // Require the finalized snapshot to actually describe THIS target scene, so a stale combat snapshot
                // from a previous level can never hijack an Unknown target's chapter/seed (falls back to request-only).
                bool snapMatchesTarget = snap != null && snap.Finalized
                    && NetSceneName.SameScene(snap.Chapter, snap.LevelIndex, request.ChapterName, request.LevelIndex);
                if (!combatTarget && !hubTarget && !menuTarget
                    && snapMatchesTarget && !snapIsHub && snap!.HasSeed)
                {
                    combatTarget = true;
                    NetLogger.Info($"[HostSceneRequestBuild] unknown-but-seeded target treated as combat-like target={request.TargetSceneKey()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)}");
                }

                // Phase 5.6-DL: while the host is dead and respawning back to the hub, do NOT advertise the combat
                // level it is abandoning. The host's stale autoLoad combat request (sent just before its own
                // GoToLevel(mode=Death) on an all-players-down) was what dragged the client through a wasteful
                // combat load before the hub — producing the doubled inventory. The hub-return request still goes.
                if (combatTarget && NetPlayerLifeManager.IsLocalDeathRespawnInProgress)
                {
                    NetLogger.Info($"[HostSceneRequest] suppress combat advertisement during death-respawn target={request.TargetSceneKey()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)}");
                    return;
                }

                // Phase 5.3-L P0-B: for a COMBAT target the chapter/level/seed/graph/usedSets must come from the
                // finalized GenerationInputSnapshot (the host's real current generation), NOT the stale LocalState.
                if (combatTarget && snap != null && snap.Finalized && !snapIsHub)
                {
                    if (!string.IsNullOrWhiteSpace(snap.Chapter) && snap.Chapter != "<unknown>")
                        request.ChapterName = snap.Chapter;
                    request.LevelIndex      = snap.LevelIndex;
                    request.HasLevelSeed    = snap.HasSeed;
                    request.LevelSeed       = snap.Seed;
                    request.GraphName       = snap.GraphName;
                    request.GenerationRunId = snap.RunId;
                    if (!string.IsNullOrWhiteSpace(snap.LoadingMode)) request.LoadingMode = snap.LoadingMode;
                    if (!string.IsNullOrWhiteSpace(snap.SpawnIdentifier)) request.SpawnIdentifier = snap.SpawnIdentifier;
                    request.SetUsedSets(snap.UsedSets);
                    NetGenerationInputCapture.MatchedOnSend++;
                    NetSceneFollowDiag.IncCaptured();
                    NetSceneFollowDiag.IncSent();
                    NetLogger.Info($"[HostSceneRequestBuild] source={(snap.FromTransition ? "finalizedTransition" : "finalizedSnapshot")} target={request.TargetSceneKey()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} seed={(request.HasLevelSeed ? request.LevelSeed.ToString() : "?")} usedChunks={request.UsedChunksThisRun.Count}");
                }
                else if (combatTarget)
                {
                    var fallback = NetGameManagerUsedSets.LastLocalSnapshot;
                    if (fallback != null)
                    {
                        request.SetUsedSets(fallback);
                        NetSceneFollowDiag.IncSent();
                    }
                    else request.HasUsedSets = false;
                    NetGenerationInputCapture.FallbackOnSend++;
                    NetLogger.Warn($"[HostSceneRequestBuild] source=LocalStateFallback WARNING may be stale target={request.TargetSceneKey()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} seed={(request.HasLevelSeed ? request.LevelSeed.ToString() : "?")}");
                }
                else if (hubTarget && snapIsHub && snap!.HasSeed)
                {
                    // Phase 5.4-D-0 P0-C: hub/safezone return ALSO uses the finalized snapshot (corrected hub
                    // identity + real graph seed) so the client reproduces the SAME ChurchHub the host generated.
                    if (!string.IsNullOrWhiteSpace(snap.Chapter) && snap.Chapter != "<unknown>")
                        request.ChapterName = snap.Chapter;
                    request.LevelIndex      = snap.LevelIndex;
                    request.HasLevelSeed    = snap.HasSeed;
                    request.LevelSeed       = snap.Seed;
                    request.GraphName       = snap.GraphName;
                    request.GenerationRunId = snap.RunId;
                    request.HasUsedSets     = false;
                    NetSceneFollowDiag.HubReturnFinalizedRequestSent++;
                    NetLogger.Info($"[HostSceneRequestBuild] source={(snap.FromTransition ? "finalizedTransition" : "finalizedSnapshot")} target={request.TargetSceneKey()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} seed={(request.HasLevelSeed ? request.LevelSeed.ToString() : "?")} autoLoad=True reason=session-return-finalized");
                }
                else if (hubTarget)
                {
                    // Phase 5.4-D-0 P0-B: the host is heading to a hub but the finalized hub seed is not ready yet.
                    // Send a PRELIMINARY request only (AutoLoadAllowed=false) so the client records the target but
                    // does NOT GoToLevel with a missing seed (which would generate a divergent local hub). The
                    // finalized request follows once GenerationInputSnapshot finalizes the hub graph+seed.
                    deferHubReturn = true;
                    request.HasUsedSets = false;
                    NetSceneFollowDiag.HubReturnDeferredMissingSeed++;
                    NetSceneFollowDiag.HubReturnPreliminaryRequestSent++;
                    NetLogger.Info($"[HostSceneRequestBuild] defer hub return until finalized target={request.TargetSceneKey()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} seed={(request.HasLevelSeed ? request.LevelSeed.ToString() : "?")} reason=missing-finalized-hub-seed");
                }
                else
                {
                    // Pure menu / unknown — the target comes straight from LocalState; no generation seed/used sets.
                    request.HasUsedSets = false;
                    NetLogger.Info($"[HostSceneRequestBuild] source=localState target={request.TargetSceneKey()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} seed={(request.HasLevelSeed ? request.LevelSeed.ToString() : "?")} reason=non-combat");
                }

                // Phase 5.4-D-0 P1: unified hub-return classification diagnostic so special/new safe zones can be
                // understood from the log without guessing.
                if (hubTarget)
                    NetLogger.Info($"[HubReturnDiag] localStateTarget={request.TargetSceneKey()} finalizedGraph={(snap?.GraphName ?? "?")} finalizedChapter={(snap?.Chapter ?? "?")} snapIsHub={snapIsHub} snapSeed={(snap != null && snap.HasSeed ? snap.Seed.ToString() : "?")} reqGraph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} reqSeed={(request.HasLevelSeed ? request.LevelSeed.ToString() : "?")} action={(deferHubReturn ? "defer" : "finalized")}");

                // Authorize auto-load for combat targets and for FINALIZED hub/safezone returns. A deferred (not
                // finalized) hub return stays AutoLoadAllowed=false. The Client additionally gates hub auto-load on
                // SessionJoinedHost, so an unjoined player in their own hub is never pulled away.
                bool autoFollowCfg = false;
                try { autoFollowCfg = Plugin.Cfg.EnableAutoFollowHostSceneRequest.Value; } catch { }
                request.AutoLoadAllowed = autoFollowCfg && (combatTarget || (hubTarget && !deferHubReturn));

                // Phase 5.3-M P0-B: normalize the request id to the true target (graph+level+seed) instead of a
                // stale Act_01_Caves-0, so it is not mistaken for a level-0 request in diagnostics.
                string graphTag = string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName;
                string seedTag = request.HasLevelSeed ? request.LevelSeed.ToString() : "noseed";
                request.RequestId = $"hsr-{PeerIdOrAddress(peer)}-{request.TargetSceneKey().Replace(':', '-')}-{graphTag}-seed{seedTag}";

                // Phase 5.3-M/5.4-B/5.4-D-0 P1-G: register the lightweight load barrier for combat + finalized
                // hub-return auto-loads.
                if (request.AutoLoadAllowed)
                    NetLoadBarrier.MarkPending(
                        PeerIdOrAddress(peer),
                        NetLoadBarrier.RunKeyFor(request.ChapterName, request.LevelIndex, request.HasLevelSeed, request.LevelSeed, request.GraphName),
                        request.GraphName,
                        hubTarget ? "session-return-finalized" : "combat");

                // #26: the request describes the level the host generated; these are the factors it generated it with.
                Gameplay.TeamMarks.CoopBalance.GetFactorsFor(request.ChapterName, request.LevelIndex, out float hf, out float mf);
                request.EnemyHealthFactor   = hf;
                request.EnemyMutationFactor = mf;

                var w = NetMessage.For(NetMessageType.HostSceneRequest);
                NetSceneRequestCodec.WriteHostRequest(w, request);
                peer.Send(w, DeliveryMethod.ReliableOrdered);
                NetLogger.Info($"[SceneRequest] HostSceneRequest sent to {PeerIdOrAddress(peer)}: {request.ToCompactString()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} usedSets={(request.HasUsedSets ? $"chunks={request.UsedChunksThisRun.Count},eventsRun={request.UsedEventsThisRun.Count},eventsEnv={request.UsedEventsThisEnvironment.Count}" : "none")} action={(request.AutoLoadAllowed ? "auto-load" : "request-only")}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[SceneRequest] Failed to send HostSceneRequest: {ex.Message}");
            }
        }

        // ---- Phase 5.3-K: client actively pulls host generation input while its load gate waits ----

        private void HandleClientLoadGateRequestTimer()
        {
            if (_mode != NetMode.Client || _net == null || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableHostSceneRequestProtocol.Value) return;
            if (NetClientLoadGate.TryConsumeHostInputRequestDue(out int attempt))
                SendClientHostGenerationInputRequest(attempt);

            // Phase 5.6-DL-Q2: also relay the client's intended transition target so the host LEADS there.
            if (NetClientLoadGate.TryConsumeTransitionRelayDue(out var chapter, out int level, out var mode, out var spawn, out int relayAttempt))
                SendClientTransitionRequest(chapter, level, mode, spawn, relayAttempt);
        }

        private void SendClientTransitionRequest(string chapter, int level, string mode, string spawn, int attempt)
        {
            if (_hostPeer == null) return;
            try
            {
                NetRunStateBridge.TryGetLocalRunState(out var local);
                var w = NetMessage.For(NetMessageType.ClientTransitionRequest);
                w.Put(chapter ?? "");
                w.Put(level);
                w.Put(mode ?? "");
                w.Put(spawn ?? "");
                w.Put(local.ChapterName ?? "");   // client's CURRENT scene, for the host's same-level validation
                w.Put(local.LevelIndex);
                w.Put(attempt);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
                if (attempt <= 1)
                    NetLogger.Info($"[TransitionRelay] client requesting host lead transition target={chapter}:{level} mode={mode} spawn={spawn} from={local.ChapterName}:{local.LevelIndex}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[TransitionRelay] failed to send client transition request: {ex.Message}");
            }
        }

        private void SendClientHostGenerationInputRequest(int attempt)
        {
            if (_hostPeer == null) return;
            try
            {
                var w = NetMessage.For(NetMessageType.ClientHostGenerationInputRequest);
                w.Put("gate-wait");
                w.Put(attempt);
                _hostPeer.Send(w, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[ClientLoadGate] failed to send host generation input request: {ex.Message}");
            }
        }

        private void HandleClientHostGenerationInputRequest(NetPeer peer, NetPacketReader reader)
        {
            if (_mode != NetMode.Host) return;
            if (!Plugin.Cfg.EnableHostSceneRequestProtocol.Value) return;

            string reason = "request";
            int attempt = 0;
            try { if (reader.AvailableBytes > 0) reason = reader.GetString(); } catch { }
            try { if (reader.AvailableBytes >= 4) attempt = reader.GetInt(); } catch { }

            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            NetLogger.Info($"[HostGenerationInput] pull request from peer={peerId} reason={reason} attempt={attempt}");
            SendCurrentHostSceneRequestToPeer(peer, "request");
        }

        // Phase 5.6-DL-Q2: dedup the same client-requested transition target within a short window (the client
        // retries until it observes the host move).
        private string _lastClientTransitionKey = "";
        private float  _lastClientTransitionTime;

        // Phase 5.6-DL-Q2: a joined client walked into an exit and asked the host to LEAD the transition. The host
        // validates (client is in the host's scene, host not already there / not loading), then performs the
        // transition itself with NO forced seed — it generates authoritatively. The existing finalized broadcast
        // then brings the gated client along. Host stays the single source of truth for generation.
        private void HandleClientTransitionRequest(NetPeer peer, NetPacketReader reader)
        {
            string chapter = "", mode = "", spawn = "", clientChapter = "";
            int level = -1, clientLevel = -1, attempt = 0;
            try
            {
                chapter       = reader.GetString();
                level         = reader.GetInt();
                mode          = reader.GetString();
                spawn         = reader.GetString();
                clientChapter = reader.GetString();
                clientLevel   = reader.GetInt();
                if (reader.AvailableBytes >= 4) attempt = reader.GetInt();
            }
            catch (Exception ex) { NetLogger.Warn($"[TransitionRelay] malformed client transition request: {ex.Message}"); return; }

            if (_mode != NetMode.Host) return;
            if (!Plugin.Cfg.EnableClientTransitionRelay.Value) return;
            if (!Plugin.Cfg.EnableHostSceneRequestProtocol.Value) return;

            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();

            // Phase 5.6-LK: the host honors client relays only while its own 联机状态 is on (mod multiplayer active).
            if (!NetLinkState.HostLinked)
            {
                NetLogger.Info($"[TransitionRelay] ignore from {peerId}: host multiplayer (联机状态) is off");
                return;
            }

            if (string.IsNullOrWhiteSpace(chapter) || level < 0)
            {
                NetLogger.Warn($"[TransitionRelay] reject from {peerId}: bad target {chapter}:{level}");
                return;
            }

            var host = _runStates.LocalState;
            if (!host.HasLevel)
            {
                NetLogger.Info($"[TransitionRelay] reject from {peerId}: host has no level yet");
                return;
            }

            // Phase 5.6-LK: NO same-scene guard anymore. A relay only ever comes from a LINKED client (its gate
            // relays only while 联机状态 is on), and a linked client explicitly leads the host wherever it goes —
            // including F3 jumps, returning to a safe zone, or a scene the host is not currently in. Just note it.
            bool clientInHostScene = NetSceneName.SameScene(host.ChapterName, host.LevelIndex, clientChapter, clientLevel);
            if (!clientInHostScene)
                NetLogger.Info($"[TransitionRelay] cross-scene lead from {peerId}: client={clientChapter}:{clientLevel} host={host.ChapterName}:{host.LevelIndex} target={chapter}:{level}");

            bool hostAtTarget = NetSceneName.SameScene(host.ChapterName, host.LevelIndex, chapter, level);

            // A relay targeting the host's CURRENT scene from a client that is NOT in it is a LAGGING client whose
            // exit trigger fired after the host already made this transition (its CompleteLevel raced the follow).
            // It is NOT a reload request — re-leading would re-generate, with a fresh seed, the level everyone else
            // is already playing. Answer with the current finalized scene request so the client follows normally.
            if (hostAtTarget && !clientInHostScene)
            {
                NetLogger.Info($"[TransitionRelay] catch-up from {peerId}: host already at target {chapter}:{level}; resending current scene request");
                SendCurrentHostSceneRequestToPeer(peer, "relay-catch-up");
                return;
            }

            // Phase F3-Reload: a same-scene relay from a linked client IN the host's scene is an explicit
            // RELOAD-IN-PLACE (F3 to the level both ends are already in). The client's gate now relays + waits for
            // us to RE-LEAD instead of self-reloading off our stale "I'm here" request (which diverged into its own
            // fresh instance — Log147). Lead the reload so BOTH regenerate the level together (resets an in-progress
            // fight, by design — the user's chosen behaviour).
            bool reloadInPlace = hostAtTarget && clientInHostScene;
            bool reloadInPlaceEnabled; try { reloadInPlaceEnabled = Plugin.Cfg.EnableClientReloadInPlaceRelay.Value; } catch { reloadInPlaceEnabled = false; }
            if (reloadInPlace && !reloadInPlaceEnabled)
            {
                // Legacy: the in-flight / finalized broadcast already brings the client; do nothing.
                NetLogger.Info($"[TransitionRelay] ignore from {peerId}: host already at target {chapter}:{level} (reload-in-place off)");
                return;
            }

            // AWAIT-2: GameState==Loading covers two situations that must not be treated alike.
            //   - Genuinely mid-generation: defer, the in-flight transition settles and the client follows it.
            //   - Parked on the press-to-continue screen: the level is already GENERATED and the host is waiting
            //     on a keypress that may never come. Deferring here stalled every relay for as long as the host
            //     stood there, until the client's own timeout fired and it advanced locally — generating a
            //     divergent instance (the "different maps" desync).
            // A parked host has not entered the level yet (timeScale 0, enemies inactive, nothing to lose), so
            // leading it away is free. The client leads; both generate the same next level from the host's seed.
            bool hostParkedAtStartPrompt = NetAwaitStartLevel.IsLocalAwaitingStartLevel;
            if (!hostParkedAtStartPrompt
                && !string.IsNullOrEmpty(host.GameState) && host.GameState.ToLowerInvariant().Contains("load"))
            {
                NetLogger.Info($"[TransitionRelay] defer from {peerId}: host is loading (state={host.GameState})");
                return;
            }
            if (hostParkedAtStartPrompt)
                NetLogger.Info($"[TransitionRelay] host parked at press-to-continue (state={host.GameState}); leading anyway target={chapter}:{level}");

            // Phase 5.6-LK-P2 (Type B): the host is mid its OWN transition (the Cinematic window before GameState
            // flips to Loading, where run state still reads the old level). Defer so we never double-generate the
            // same next level. The client keeps retrying; once the host arrives it sees "already at target".
            if (NetHostTransitionGuard.IsActive)
            {
                NetLogger.Info($"[TransitionRelay] defer from {peerId}: host mid-transition (guard active) target={chapter}:{level}");
                return;
            }

            string key = chapter + ":" + level;
            float now = Now();
            if (key == _lastClientTransitionKey && now - _lastClientTransitionTime < 5f)
                return;
            _lastClientTransitionKey = key;
            _lastClientTransitionTime = now;

            if (reloadInPlace)
                NetLogger.Info($"[TransitionRelay] reload-in-place lead from {peerId}: host re-generating current level {chapter}:{level}");
            NetLogger.Info($"[TransitionRelay] host LEADING client-requested transition target={chapter}:{level} mode={mode} spawn={spawn} requestedBy={peerId} attempt={attempt}");

            var req = new NetHostSceneRequest
            {
                ChapterName     = chapter,
                LevelIndex      = level,
                LoadingMode     = mode ?? "",
                SpawnIdentifier = spawn ?? "",
                HasLevelSeed    = false,   // host generates authoritatively
                AutoLoadAllowed = false,
            };

            bool ok; string result;
            try { ok = NetManualSceneFollower.TryFollow(req, out result); }
            catch (Exception ex) { ok = false; result = ex.GetType().Name + ": " + ex.Message; }

            if (ok) NetLogger.Info($"[TransitionRelay] host transition invoked: {result}");
            else NetLogger.Warn($"[TransitionRelay] host transition failed: {result}");
        }

        // Build a HostSceneRequest from the Host's CURRENT run state and send it (with the matching
        // StartLevelRoutineGraph snapshot's used sets) to a specific peer. Used on handshake and on pull.
        private void SendCurrentHostSceneRequestToPeer(NetPeer peer, string reason)
        {
            if (_mode != NetMode.Host) return;
            bool onHandshake = reason == "handshake";
            string peerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();

            var hostState = _runStates.LocalState;
            bool haveFinalized = NetGenerationInputCapture.LastFinalizedSnapshot != null;
            if (!hostState.HasLevel && !haveFinalized)
            {
                if (onHandshake) NetSceneFollowDiag.HostGenerationInputNoSnapshotOnHandshake++;
                else NetSceneFollowDiag.HostGenerationInputNoSnapshotOnRequest++;
                NetLogger.Warn($"[HostGenerationInput] no latest snapshot to send reason={reason} peer={peerId} (host not in a level yet)");
                return;
            }

            var request = new NetHostSceneRequest
            {
                RequestId       = $"hgi-{peerId}-{hostState.LevelInstanceKey().Replace(':', '-').Replace('#', '-').Replace('=', '-')}-r{hostState.Revision}-{(int)(Now() * 1000f)}",
                HostPeerId      = string.IsNullOrWhiteSpace(hostState.PeerId) ? "host" : hostState.PeerId,
                HostPlayerName  = Plugin.Cfg.PlayerName.Value,
                ChapterName     = hostState.ChapterName,
                LevelIndex      = hostState.LevelIndex,
                LoadingMode     = hostState.LoadingMode,
                SpawnIdentifier = hostState.SpawnIdentifier,
                HostGameState   = hostState.GameState,
                HasLevelSeed    = hostState.HasLevelSeed,
                LevelSeed       = hostState.LevelSeed,
                LevelGenerator  = hostState.LevelGenerator,
                GraphName       = hostState.LevelGenerator, // 5.4-D-0: lets the send path classify hub vs combat
                HostRevision    = hostState.Revision,
                Reason          = onHandshake ? "HostGenerationInputHandshake" : "HostGenerationInputRequest",
                AutoLoadAllowed = false,
            };

            // SendHostSceneRequest attaches the matching snapshot's used sets + graph name and logs.
            SendHostSceneRequest(peer, request);

            if (onHandshake) NetSceneFollowDiag.HostGenerationInputSentOnHandshake++;
            else NetSceneFollowDiag.HostGenerationInputSentOnRequest++;
            int chunks = request.HasUsedSets ? request.UsedChunksThisRun.Count : 0;
            NetLogger.Info($"[HostGenerationInput] sending latest snapshot to peer={peerId} reason={reason} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} seed={(request.HasLevelSeed ? request.LevelSeed.ToString() : "?")} usedChunks={chunks}");
        }

        private void HandleHostSceneRequest(NetPeer peer, NetPacketReader reader)
        {
            if (!Plugin.Cfg.EnableHostSceneRequestProtocol.Value) return;

            if (_mode != NetMode.Client)
            {
                NetLogger.Warn("[SceneRequest] Ignoring HostSceneRequest because this instance is not a Client");
                return;
            }

            if (!NetSceneRequestCodec.TryReadHostRequest(reader, out var request))
            {
                NetLogger.Warn("[SceneRequest] Malformed HostSceneRequest packet");
                return;
            }

            _sceneRequests.RecordHostRequest(request);

            // Phase 5.4-E3 P2: diagnostic only — if a host scene request arrives while we are already loading /
            // following, record the context (current vs target, load-in-progress, auto-follow state). Does NOT change
            // any transition behavior (HostLevelTransitionDescriptor / JoinFlow untouched).
            try
            {
                if (Plugin.Cfg.LogBossTransitionDiagnostics.Value)
                {
                    bool loadInProgress = NetClientLoadGate.IsHostDrivenLoadInProgress;
                    string currentScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                    string target = request.TargetSceneKey();
                    if (loadInProgress || !string.Equals(currentScene, target, StringComparison.Ordinal))
                    {
                        NetLogger.Info($"[TransitionDiag] HostSceneRequest while busy: current={currentScene} target={target} loadInProgress={loadInProgress} autoLoadAllowed={request.AutoLoadAllowed} autoFollowStarted={NetClientLoadGate.AutoFollowStarted} autoFollowAlreadyMatching={NetClientLoadGate.AutoFollowSkippedAlreadyMatching} hostDrivenLoadsStarted={NetClientLoadGate.ClientLoadGateStartedHostDrivenLoad}");
                    }
                }
            }
            catch { }

            if (request.HasUsedSets) NetSceneFollowDiag.IncReceived();
            // Phase 5.3-L G: explicit received line with target/graph/seed/usedChunks for Host vs Client verification.
            NetLogger.Info($"[HostSceneRequest] received target={request.TargetSceneKey()} graph={(string.IsNullOrEmpty(request.GraphName) ? "?" : request.GraphName)} seed={(request.HasLevelSeed ? request.LevelSeed.ToString() : "?")} usedChunks={(request.HasUsedSets ? request.UsedChunksThisRun.Count : 0)}");
            // Phase 5.3-J/M: feed the load gate so a waiting Client can start the host-driven load, and
            // (5.3-M P1-F) auto-follow when the Host authorized AutoLoadAllowed for a combat target.
            NetClientLoadGate.OnHostGenerationInput(request);
            NetLogger.Info($"[SceneRequest] HostSceneRequest received: {request.ToCompactString()} usedSets={(request.HasUsedSets ? $"chunks={request.UsedChunksThisRun.Count},eventsRun={request.UsedEventsThisRun.Count},eventsEnv={request.UsedEventsThisEnvironment.Count}" : "none")} action={(request.AutoLoadAllowed ? "auto-load" : "no-auto-load")}");

            // Phase 5.4-A P1: a non-combat (request-only) host request while the client sits in a hub means the
            // host has not started combat yet — note hub readiness once instead of auto-loading anything.
            if (!request.AutoLoadAllowed) NetClientJoinFlow.NoteHubJoinReady();

            var response = _sceneRequests.BuildClientResponse(
                request,
                _runStates.LocalState,
                _runStates.LocalState.PeerId,
                Plugin.Cfg.PlayerName.Value);

            SendClientSceneResponse(peer, response, response.IsInTargetScene);
        }

        private void SendClientSceneResponse(NetPeer peer, NetClientSceneResponse response, bool ack)
        {
            if (!_sceneRequests.TryRecordSentClientResponse(response, out var duplicateReason))
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[SceneRequest] Client response skipped: {duplicateReason}");
                return;
            }

            var w = NetMessage.For(ack ? NetMessageType.ClientSceneAck : NetMessageType.ClientSceneRefused);
            NetSceneRequestCodec.WriteClientResponse(w, response);
            peer.Send(w, DeliveryMethod.ReliableOrdered);

            if (ack)
            {
                NetLogger.Info($"[SceneRequest] ClientSceneAck sent: {response.ToCompactString()}");
                if (response.IsInTargetScene)
                {
                    NetSceneFollowDiag.ClientLoadedAckSent++;
                    NetLogger.Info($"[LoadBarrier] client loaded (ack sent) graph={(string.IsNullOrEmpty(response.LevelGenerator) ? "?" : response.LevelGenerator)} seed={(response.HasLevelSeed ? response.LevelSeed.ToString() : "?")} level={response.LevelIndex}");
                    // Phase 5.4-A P0-C: the client confirmed it is in the host's target scene → session joined.
                    NetClientJoinFlow.MarkJoinedHost(
                        response.SceneKey(),
                        response.LevelGenerator,
                        response.HasLevelSeed ? response.LevelSeed.ToString() : "");
                }
            }
            else
                NetLogger.Info($"[SceneRequest] ClientSceneRefused sent: {response.ToCompactString()}");
        }

        private void TrySendClientSceneAckForLastHostRequest(string source)
        {
            if (_mode != NetMode.Client || _hostPeer == null) return;
            if (!Plugin.Cfg.EnableHostSceneRequestProtocol.Value) return;
            if (!_sceneRequests.HasLastHostRequestTarget(out var request)) return;

            var response = _sceneRequests.BuildClientResponse(
                request,
                _runStates.LocalState,
                _runStates.LocalState.PeerId,
                Plugin.Cfg.PlayerName.Value,
                "Client arrived in requested host scene after " + source + ".",
                "Arrived");

            if (!response.IsInTargetScene) return;

            SendClientSceneResponse(_hostPeer, response, ack: true);
        }

        private void HandleClientSceneResponse(NetPeer peer, NetPacketReader reader, bool accepted)
        {
            if (!Plugin.Cfg.EnableHostSceneRequestProtocol.Value) return;

            if (_mode != NetMode.Host)
            {
                NetLogger.Warn("[SceneRequest] Ignoring ClientScene response because this instance is not a Host");
                return;
            }

            if (!NetSceneRequestCodec.TryReadClientResponse(reader, out var response))
            {
                NetLogger.Warn("[SceneRequest] Malformed ClientScene response packet");
                return;
            }

            string peerId = response.ClientPeerId;
            if (_peerIds.TryGetValue(peer, out var mappedPeerId))
                peerId = mappedPeerId;

            _sceneRequests.RecordClientResponse(peerId, response);

            string kind = accepted ? "ClientSceneAck" : "ClientSceneRefused";
            NetLogger.Info($"[SceneRequest] {kind} from {peerId}: {response.ToCompactString()}");

            // Phase 5.3-J P1: lightweight load barrier — note when a client reports it reached the scene.
            if (accepted && response.IsInTargetScene)
            {
                NetSceneFollowDiag.HostClientLoadedAckReceived++;
                // Phase 5.3-M P1-G/H: feed the lightweight load barrier with the run the client confirmed.
                NetLoadBarrier.MarkLoaded(
                    peerId,
                    NetLoadBarrier.RunKeyFor(response.ChapterName, response.LevelIndex, response.HasLevelSeed, response.LevelSeed, response.LevelGenerator),
                    response.LevelGenerator);
            }
        }

        private NetPeer? FindPeerById(string peerId)
        {
            foreach (var kv in _peerIds)
            {
                if (kv.Value == peerId)
                    return kv.Key;
            }
            return null;
        }

        private string PeerIdOrAddress(NetPeer peer)
        {
            if (_peerIds.TryGetValue(peer, out var peerId))
                return peerId;
            return peer.Address.ToString();
        }


        // ---- Phase 3.0 remote player visual proxy ----

        private void HandleRemotePlayerVisualProxyTimer()
        {
            if (_mode == NetMode.Off || _net == null) return;
            if (!Plugin.Cfg.EnableRemotePlayerVisualProxy.Value) return;
            if (!_runStates.LocalState.HasLevel) return;

            float rate = Plugin.Cfg.RemotePlayerTransformSendRateHz.Value;
            if (rate < 1f) rate = 1f;
            if (rate > 30f) rate = 30f;
            float interval = 1f / rate;

            float now = Now();
            if (now - _lastPlayerVisualSendTime < interval) return;
            _lastPlayerVisualSendTime = now;

            if (!_localPlayer.TryBuildState(
                _runStates.LocalState.PeerId,
                Plugin.Cfg.PlayerName.Value,
                _runStates.LocalState,
                ++_playerVisualSequence,
                now,
                out var state))
            {
                return;
            }

            // Phase 5.0 P2: update interest management position hint for host-side rate reduction.
            if (_mode == NetMode.Host && Plugin.Cfg.EnableEnemyInterestManagement.Value)
                NetGameplayProbeManager.SetLocalPlayerPositionHint(state.Position);

            SendPlayerTransformToConnectedPeers(state);
        }

        private void SendPlayerTransformToConnectedPeers(NetPlayerTransformState state)
        {
            if (_net == null || _mode == NetMode.Off) return;

            if (_mode == NetMode.Host)
            {
                foreach (var peer in _clients.ToArray())
                    SendPlayerTransform(peer, state);
            }
            else if (_hostPeer != null)
            {
                SendPlayerTransform(_hostPeer, state);
            }
        }

        private void SendPlayerTransform(NetPeer peer, NetPlayerTransformState state)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.PlayerTransformVisual);
                NetPlayerTransformCodec.Write(w, state);
                peer.Send(w, DeliveryMethod.Unreliable);
            }
            catch (Exception ex)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[RemotePlayer] Failed to send visual transform: {ex.Message}");
            }
        }

        private void HandlePlayerTransformVisual(NetPeer peer, NetPacketReader reader)
        {
            if (!Plugin.Cfg.EnableRemotePlayerVisualProxy.Value) return;

            if (!NetPlayerTransformCodec.TryRead(reader, out var state))
            {
                NetLogger.Warn("[RemotePlayer] Malformed PlayerTransformVisual packet");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    if (Plugin.Cfg.EnableDebugLog.Value)
                        NetLogger.Debug($"[RemotePlayer] Ignoring visual transform from unregistered peer {peer.Address}");
                    return;
                }

                state.PeerId = peerId;
                if (_runStates.TryGetRemote(peerId, out var remoteState) && !string.IsNullOrWhiteSpace(remoteState.PlayerName))
                    state.PlayerName = remoteState.PlayerName;

                ApplyRemotePlayerVisual(state);
                RelayPlayerTransformToOtherClients(peer, state);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (state.PeerId == _runStates.LocalState.PeerId)
                    return;
                ApplyRemotePlayerVisual(state);
            }
        }

        private void ApplyRemotePlayerVisual(NetPlayerTransformState state)
        {
            if (string.IsNullOrWhiteSpace(state.PeerId)) return;
            if (state.PeerId == _runStates.LocalState.PeerId) return;
            NetPlayerLifeManager.ReportRemotePlayerTransform(state);
            _visualProxies.Apply(state, _runStates.LocalState, Now(), Plugin.Cfg.HideRemoteVisualWhenLevelSeedMismatch.Value);
        }

        private void RelayPlayerTransformToOtherClients(NetPeer sourcePeer, NetPlayerTransformState state)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (client == sourcePeer) continue;
                SendPlayerTransform(client, state);
            }
        }

        // ---- Phase 4 gameplay enemy event/state mirror experiments ----

        private void SendHostEnemyDeathEvent(NetPeer peer, NetGameplayDeathEvent deathEvent)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.HostEnemyDeathEvent);
                NetGameplayDeathEventCodec.Write(w, deathEvent);
                peer.Send(w, DeliveryMethod.ReliableOrdered);

                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[EnemyDeathMirror] Sent to {PeerIdOrAddress(peer)}: {deathEvent.ToCompactString()}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[EnemyDeathMirror] Failed to send host enemy death event: {ex.Message}");
            }
        }

        private void HandleHostEnemyDeathEvent(NetPeer peer, NetPacketReader reader)
        {
            if (!NetGameplayDeathEventCodec.TryRead(reader, out var deathEvent))
            {
                NetLogger.Warn("[EnemyDeathMirror] Malformed HostEnemyDeathEvent packet");
                return;
            }

            if (_mode != NetMode.Client)
            {
                NetLogger.Warn("[EnemyDeathMirror] Ignoring HostEnemyDeathEvent because this instance is not a Client");
                return;
            }

            if (!Plugin.Cfg.EnableHostEnemyDeathEventMirror.Value)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug("[EnemyDeathMirror] Ignoring HostEnemyDeathEvent because EnableHostEnemyDeathEventMirror=false");
                return;
            }

            string eventKey = string.IsNullOrWhiteSpace(deathEvent.EventId)
                ? $"{deathEvent.SourcePeerId}:{deathEvent.SceneKey}:{deathEvent.SeedText}:{deathEvent.SpawnIndex}:{deathEvent.Sequence}"
                : deathEvent.EventId;
            if (!_receivedEnemyDeathEvents.Add(eventKey))
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[EnemyDeathMirror] Duplicate HostEnemyDeathEvent ignored: {eventKey}");
                return;
            }

            if (Plugin.Cfg.LogReceivedEnemyDeathEvents.Value)
                NetLogger.Info($"[EnemyDeathMirror] Received host death: {deathEvent.ToCompactString()}");

            // RM-1: the host destroyed the unit without killing it. Its own path: bound copies only, removed quietly.
            if (deathEvent.Removed)
            {
                bool removedOk = NetGameplayProbeManager.TryApplyHostRemoval(deathEvent, out var removalDetail);
                NetLogger.Info($"[EnemyRemoval] client {(removedOk ? "applied" : "ignored")} host removal hostIdx={deathEvent.SpawnIndex} unit={deathEvent.UnitIdentifier}: {removalDetail}");
                return;
            }

            if (NetGameplayProbeManager.TryFindLocalMatch(deathEvent, out var match, out var detail))
            {
                if (Plugin.Cfg.LogReceivedEnemyDeathEvents.Value)
                    NetLogger.Info($"[EnemyDeathMirror] Matched local entity: idx={match!.SpawnIndex} candidate={match.EntityId.CandidateKey} actor={match.ActorName} pos={match.PositionText} match={detail} apply={Plugin.Cfg.ApplyReceivedEnemyDeathEvents.Value}");

                if (Plugin.Cfg.ApplyReceivedEnemyDeathEvents.Value)
                {
                    if (NetGameplayProbeManager.TryApplyHostDeathToLocalMatch(deathEvent, match, out var applyDetail))
                        NetLogger.Info($"[EnemyDeathMirror] Applied host death to local entity: {applyDetail}");
                    else
                        NetLogger.Warn($"[EnemyDeathMirror] Failed to apply host death to local entity: {applyDetail}");
                }
            }
            else if (Plugin.Cfg.LogReceivedEnemyDeathEvents.Value)
            {
                NetLogger.Info($"[EnemyDeathMirror] No safe local match for host death: {detail}");
            }
        }

        private void SendClientEnemyDeathClaim(NetPeer peer, NetGameplayDeathEvent deathEvent)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.ClientEnemyDeathClaim);
                NetGameplayDeathEventCodec.Write(w, deathEvent);
                peer.Send(w, DeliveryMethod.ReliableOrdered);

                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ClientDeathClaim] Sent to Host: {deathEvent.ToCompactString()}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[ClientDeathClaim] Failed to send client enemy death claim: {ex.Message}");
            }
        }

        private void HandleClientEnemyDeathClaim(NetPeer peer, NetPacketReader reader)
        {
            if (!NetGameplayDeathEventCodec.TryRead(reader, out var deathEvent))
            {
                NetLogger.Warn("[ClientDeathClaim] Malformed ClientEnemyDeathClaim packet");
                return;
            }

            if (_mode != NetMode.Host)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Warn("[ClientDeathClaim] Ignoring ClientEnemyDeathClaim because this instance is not a Host");
                return;
            }

            if (!Plugin.Cfg.EnableClientEnemyDeathClaim.Value)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug("[ClientDeathClaim] Ignoring ClientEnemyDeathClaim because EnableClientEnemyDeathClaim=false");
                return;
            }

            if (!_peerIds.TryGetValue(peer, out var peerId))
            {
                NetLogger.Warn($"[ClientDeathClaim] Ignoring claim from unregistered peer {peer.Address}");
                return;
            }

            deathEvent.SourcePeerId = peerId;
            deathEvent.CreditPeerIds = Array.Empty<string>(); // GU111-10: only the host names credited clients

            string eventKey = string.IsNullOrWhiteSpace(deathEvent.EventId)
                ? $"{peerId}:{deathEvent.SceneKey}:{deathEvent.SeedText}:{deathEvent.SpawnIndex}:{deathEvent.Sequence}"
                : $"{peerId}:{deathEvent.EventId}";
            if (!_receivedClientEnemyDeathClaims.Add(eventKey))
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[ClientDeathClaim] Duplicate ClientEnemyDeathClaim ignored: {eventKey}");
                return;
            }

            if (Plugin.Cfg.LogReceivedClientEnemyDeathClaims.Value)
                NetLogger.Info($"[ClientDeathClaim] Received from {peerId}: {deathEvent.ToCompactString()}");

            if (NetGameplayProbeManager.TryFindLocalMatch(deathEvent, out var match, out var detail))
            {
                if (Plugin.Cfg.LogReceivedClientEnemyDeathClaims.Value)
                    NetLogger.Info($"[ClientDeathClaim] Matched Host local entity: idx={match!.SpawnIndex} candidate={match.EntityId.CandidateKey} actor={match.ActorName} pos={match.PositionText} match={detail} apply={Plugin.Cfg.ApplyReceivedClientEnemyDeathClaimsOnHost.Value}");

                if (Plugin.Cfg.ApplyReceivedClientEnemyDeathClaimsOnHost.Value)
                {
                    if (NetGameplayProbeManager.TryApplyClientDeathClaimToHostMatch(deathEvent, match, out var applyDetail))
                        NetLogger.Info($"[ClientDeathClaim] Applied client death claim on Host: {applyDetail}");
                    else
                        NetLogger.Warn($"[ClientDeathClaim] Failed to apply client death claim on Host: {applyDetail}");
                }
            }
            else if (Plugin.Cfg.LogReceivedClientEnemyDeathClaims.Value)
            {
                NetLogger.Info($"[ClientDeathClaim] No safe Host local match for client death claim: {detail}");
            }
        }

        private void SendPlayerLifeState(NetPeer peer, NetPlayerLifeState state)
        {
            try
            {
                var w = NetMessage.For(NetMessageType.PlayerLifeState);
                NetPlayerLifeStateCodec.Write(w, state);
                peer.Send(w, DeliveryMethod.ReliableOrdered);

                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug($"[PlayerLife] Sent to {PeerIdOrAddress(peer)}: {state.ToCompactString()}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[PlayerLife] Failed to send player life state: {ex.Message}");
            }
        }

        private void SendPlayerLifeStateToClients(NetPlayerLifeState state, NetPeer? except)
        {
            if (_mode != NetMode.Host) return;
            foreach (var client in _clients.ToArray())
            {
                if (except != null && ReferenceEquals(client, except)) continue;
                SendPlayerLifeState(client, state);
            }
        }

        // LOG-1: one of these goes out for every hit a player takes or every rescue tick; the life-cycle kinds (downed,
        // revive, death commit) stay in the log.
        private static bool IsPerHitLifeState(NetPlayerLifeStateKind kind) =>
            kind == NetPlayerLifeStateKind.DamageTakenReport || kind == NetPlayerLifeStateKind.HostDamageRequest
            || kind == NetPlayerLifeStateKind.RescueProgress;

        private void HandlePlayerLifeState(NetPeer peer, NetPacketReader reader)
        {
            if (!NetPlayerLifeStateCodec.TryRead(reader, out var state))
            {
                NetLogger.Warn("[PlayerLife] Malformed PlayerLifeState packet");
                return;
            }

            if (!Plugin.Cfg.EnableCoopPlayerDownedRevive.Value)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug("[PlayerLife] Ignoring PlayerLifeState because EnableCoopPlayerDownedRevive=false");
                return;
            }

            if (_mode == NetMode.Host)
            {
                if (!_peerIds.TryGetValue(peer, out var peerId))
                {
                    NetLogger.Warn($"[PlayerLife] Ignoring PlayerLifeState from unregistered peer {peer.Address}");
                    return;
                }

                if (state.Kind == NetPlayerLifeStateKind.HostDamageRequest || state.Kind == NetPlayerLifeStateKind.HostExplosion)
                {
                    NetLogger.Warn($"[PlayerLife] Ignoring client-sent {state.Kind} from {peerId}");
                    return;
                }

                state.SourcePeerId = peerId;
                if (_runStates.TryGetRemote(peerId, out var remoteState) && !string.IsNullOrWhiteSpace(remoteState.PlayerName))
                    state.PlayerName = remoteState.PlayerName;

                if (Plugin.Cfg.LogPlayerLifeSync.Value && !IsPerHitLifeState(state.Kind))
                    NetLogger.Info($"[PlayerLife] Received from {peerId}: {state.ToCompactString()}");

                NetPlayerLifeManager.HandleNetworkState(state, receivedOnHost: true);

                // ReviveRequest/RescueHoldStart/RescueHoldStop are Client→Host only inputs the Host consumes and
                // answers with its own authoritative broadcast (RescueProgress/RescueCancelled/ReviveAccepted) —
                // relaying the raw input to other clients would be dead traffic they silently ignore.
                // RS-8: a DamageTakenReport is the host's run-stats input; other clients ignore it, and it would tell
                // them every hit this player takes.
                if (state.Kind != NetPlayerLifeStateKind.ReviveRequest
                    && state.Kind != NetPlayerLifeStateKind.RescueHoldStart
                    && state.Kind != NetPlayerLifeStateKind.RescueHoldStop
                    && state.Kind != NetPlayerLifeStateKind.DamageTakenReport)
                    SendPlayerLifeStateToClients(state, except: peer);
                return;
            }

            if (_mode == NetMode.Client)
            {
                if (Plugin.Cfg.LogPlayerLifeSync.Value && !IsPerHitLifeState(state.Kind))
                    NetLogger.Info($"[PlayerLife] Received from Host: {state.ToCompactString()}");
                NetPlayerLifeManager.HandleNetworkState(state, receivedOnHost: false);
            }
        }

        private int GetEnemyStateSnapshotMaxPerPacket()
        {
            int configured = Plugin.Cfg.EnemyStateSnapshotMaxEnemiesPerPacket.Value;
            if (configured < 1) configured = 1;

            const int safeMaxPerPacket = 32;
            if (configured > safeMaxPerPacket)
            {
                if (!_enemyStateSnapshotPacketClampWarningShown)
                {
                    _enemyStateSnapshotPacketClampWarningShown = true;
                    NetLogger.Warn($"[EnemyStateMirror] EnemyStateSnapshotMaxEnemiesPerPacket={configured} is above the current safe packet split limit; using {safeMaxPerPacket} to stay below LiteNetLib packet size limits.");
                }
                return safeMaxPerPacket;
            }

            return configured;
        }

        private void SendHostEnemyStateSnapshots(NetPeer peer, List<NetGameplayEnemyStateSnapshot> snapshots, int maxPerPacket)
        {
            if (snapshots == null || snapshots.Count == 0) return;
            if (maxPerPacket < 1) maxPerPacket = 1;

            for (int offset = 0; offset < snapshots.Count; offset += maxPerPacket)
            {
                int count = Math.Min(maxPerPacket, snapshots.Count - offset);
                SendHostEnemyStateSnapshotChunk(peer, snapshots, offset, count, snapshots.Count);
            }
        }

        // O3: safe UDP payload limit for LiteNetLib unreliable packets.
        // LiteNetLib MTU is typically 1024 bytes; subtract ~50 for LiteNetLib + IP/UDP headers.
        private const int EnemySnapshotSafeByteLimit = 900;
        private int _snapshotChunkBytesMax;
        private int _snapshotChunkSplit;
        private int _snapshotChunkTooLargeRejected;
        private int _snapshotChunkSendFailed;

        private void SendHostEnemyStateSnapshotChunk(NetPeer peer, List<NetGameplayEnemyStateSnapshot> snapshots, int offset, int count, int total)
        {
            if (count <= 0) return;
            try
            {
                var w = NetMessage.For(NetMessageType.HostEnemyStateSnapshot);
                NetGameplayEnemyStateSnapshotCodec.WriteBatch(w, snapshots, offset, count);
                int byteLen = w.Length;
                if (byteLen > _snapshotChunkBytesMax) _snapshotChunkBytesMax = byteLen;

                if (byteLen > EnemySnapshotSafeByteLimit && count > 1)
                {
                    // Packet too large: split into two halves and retry each recursively.
                    _snapshotChunkSplit++;
                    int half = count / 2;
                    SendHostEnemyStateSnapshotChunk(peer, snapshots, offset,        half,         total);
                    SendHostEnemyStateSnapshotChunk(peer, snapshots, offset + half, count - half, total);
                    return;
                }

                if (byteLen > EnemySnapshotSafeByteLimit)
                {
                    // Single snapshot that still exceeds the limit — log and skip.
                    _snapshotChunkTooLargeRejected++;
                    float now = Now();
                    if (now - _lastEnemyStateSnapshotSendErrorLogTime > 5f)
                    {
                        _lastEnemyStateSnapshotSendErrorLogTime = now;
                        NetLogger.Warn($"[EnemyStateMirror] Single-snapshot chunk too large bytes={byteLen} limit={EnemySnapshotSafeByteLimit} offset={offset}");
                    }
                    return;
                }

                peer.Send(w, DeliveryMethod.Unreliable);
            }
            catch (Exception ex)
            {
                _snapshotChunkSendFailed++;
                float now = Now();
                if (now - _lastEnemyStateSnapshotSendErrorLogTime > 2f)
                {
                    _lastEnemyStateSnapshotSendErrorLogTime = now;
                    NetLogger.Warn($"[EnemyStateMirror] Failed to send HostEnemyStateSnapshot chunk offset={offset} count={count} total={total}: {ex.Message}");
                }
            }
        }

        private void HandleHostEnemyStateSnapshot(NetPeer peer, NetPacketReader reader)
        {
            if (!NetGameplayEnemyStateSnapshotCodec.TryReadBatch(reader, out var snapshots))
            {
                NetLogger.Warn("[EnemyStateMirror] Malformed HostEnemyStateSnapshot packet");
                return;
            }

            if (_mode != NetMode.Client)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Warn("[EnemyStateMirror] Ignoring HostEnemyStateSnapshot because this instance is not a Client");
                return;
            }

            if (!Plugin.Cfg.EnableHostEnemyStateSnapshotMirror.Value)
            {
                if (Plugin.Cfg.EnableDebugLog.Value)
                    NetLogger.Debug("[EnemyStateMirror] Ignoring HostEnemyStateSnapshot because EnableHostEnemyStateSnapshotMirror=false");
                return;
            }

            NetGameplayProbeManager.ProcessHostEnemyStateSnapshots(snapshots);
        }

        private void HandlePing(NetPeer peer)
        {
            TouchPeer(peer);
            if (Plugin.Cfg.EnableDebugLog.Value)
                NetLogger.Debug("[Net] Ping → Pong");
            peer.Send(NetMessage.For(NetMessageType.Pong), DeliveryMethod.Unreliable);
        }

        private void RejectPeer(NetPeer peer, string reason)
        {
            NetLogger.Info($"[Net] Rejecting peer {peer.Address}: {reason}");
            var w = NetMessage.For(NetMessageType.HandshakeRejected);
            w.Put(reason);
            peer.Send(w, DeliveryMethod.ReliableOrdered);
            peer.Disconnect();
            _clients.Remove(peer);
            if (_peerIds.TryGetValue(peer, out var peerId))
            {
                _sessions.Remove(peerId);
                _runStates.RemoveRemote(peerId);
                _sceneRequests.RemovePeer(peerId);
                _visualProxies.Remove(peerId);
                Gameplay.PlayerHeldWeaponManager.RemovePeer(peerId);
                Gameplay.RemoteShotSound.RemovePeer(peerId);
                NetLoadBarrier.RemovePeer(peerId);
                _arrivalCatchUpSent.Remove(peerId); // WID-7, RJ-2
                _peerIds.Remove(peer);
                _itemIds.Clear(peerId);
                _contentComparisons.Remove(peerId);
            }
        }

        private void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
        {
            NetLogger.Info($"[Net] Peer disconnected: {peer.Address} reason={info.Reason}");
            _clients.Remove(peer);

            if (_peerIds.TryGetValue(peer, out var peerId))
            {
                string leftName = _sessions.Sessions.FirstOrDefault(s => s.PeerId == peerId)?.PlayerName ?? peerId;
                if (_mode == NetMode.Host)
                {
                    _sessions.Remove(peerId);
                    CoopDevAuthority.HostPeerLeft(peerId); // DEV-1: recompute (may fail-closed dev off + toast)
                    Vote.CoopVoteManager.HostOnMembershipChanged(Now()); // VOTE-1: void any live vote
                    Gameplay.NetPlayerLifeManager.OnPeerLeftSession(peerId); // DR-10: the rest may now all be down
                }
                else
                    _sessions.MarkDisconnected(peerId);
                _runStates.RemoveRemote(peerId);
                _sceneRequests.RemovePeer(peerId);
                _visualProxies.Remove(peerId);
                Gameplay.PlayerHeldWeaponManager.RemovePeer(peerId);
                Gameplay.RemoteShotSound.RemovePeer(peerId);
                NetLoadBarrier.RemovePeer(peerId);
                _arrivalCatchUpSent.Remove(peerId); // WID-7, RJ-2
                _peerIds.Remove(peer);
                if (_mode == NetMode.Host) { _itemIds.Clear(peerId); _contentComparisons.Remove(peerId); }
                NetLogger.Info($"[Session] Peer left: id={peerId}");
                UI.CoopToasts.Notify(_mode == NetMode.Host
                    ? UI.CoopLoc.Format("toast.playerLeft", "{name} left", ("name", leftName))
                    : UI.CoopLoc.Get("toast.disconnectedFromHost", "Disconnected from host"));
            }

            if (_mode == NetMode.Client)
            {
                if (peer == _hostPeer)
                {
                    _hostPeer = null;
                    _itemIds.Clear(Session.NetItemIdSeam.HostLink); // nothing is known about the next host until it is compared again
                    _contentComparisons.Remove(Session.NetItemIdSeam.HostLink);
                    // SR-4: the question was about this connection. It is not carried over to a reconnect.
                    Session.NetContentConsent.Cancel("link-lost");
                    Gameplay.ClientHitTracker.Reset(); // HR-2: no result can arrive any more — resolve what is outstanding as Lost
                    NetRunStatsClientCache.ResetSequence(); // RS-7: the next host numbers its runs from 1
                    Gameplay.WorldPickupManager.OnHostLinkEnded(LocalPeerId); // WID-6: the synced pickups stay in the host's world
                    NetClientJoinFlow.LeaveSession("disconnect");
                    CoopDevAuthority.OnSessionEnded("host connection lost"); // DEV-1: revert to local entitlement while disconnected
                    NetLogger.Info("[Session] Host connection lost");
                }

                _clientConnectInProgress = false;
                _nextClientReconnectTime = Now() + 5f;

                if (info.Reason == DisconnectReason.ConnectionFailed)
                {
                    NetConnectFeedback.ReportError(UI.CoopLoc.Get("connect.error.unreachable", "Connection failed — host unreachable. Check the address, port and that the host is up."));
                    NetLogger.Info("[Net] Client will retry connection in 5 seconds");
                }
                else
                    NetLogger.Info("[Net] Client reconnect scheduled in 5 seconds");
            }
        }

        // ---- External mod payload channel (public integration surface; see SULFURTogether.Api.NetExternalChannel) ----

        /// <summary>Snapshot of session members for the read-only public <c>SULFURTogether.Api.NetSessionInfo</c> facade.</summary>
        internal IReadOnlyCollection<NetPeerSession> SessionSnapshot => _sessions.Sessions;

        /// <summary>
        /// Relay an opaque external-mod payload to the requested target. Returns false when the current role does
        /// not match the target, no such peer exists, or the socket is down. ST never interprets the payload.
        /// </summary>
        internal bool SendExternalPayload(string channelId, byte[] payload,
            SULFURTogether.Api.ExternalDelivery delivery, SULFURTogether.Api.ExternalTarget target, string? targetPeerId)
        {
            if (_net == null) return false;
            var dm = delivery == SULFURTogether.Api.ExternalDelivery.Unreliable ? DeliveryMethod.Unreliable : DeliveryMethod.ReliableOrdered;
            try
            {
                switch (target)
                {
                    case SULFURTogether.Api.ExternalTarget.Host:
                        if (_mode != NetMode.Client || _hostPeer == null) return false;
                        _hostPeer.Send(BuildExternalPayload(channelId, payload), dm);
                        return true;

                    case SULFURTogether.Api.ExternalTarget.AllClients:
                        if (_mode != NetMode.Host) return false;
                        foreach (var peer in _clients.ToArray())
                            peer.Send(BuildExternalPayload(channelId, payload), dm);
                        return true;

                    case SULFURTogether.Api.ExternalTarget.SpecificPeer:
                        if (string.IsNullOrEmpty(targetPeerId)) return false;
                        if (_mode == NetMode.Client)
                        {
                            // A client can only address the host.
                            if (targetPeerId != "host" || _hostPeer == null) return false;
                            _hostPeer.Send(BuildExternalPayload(channelId, payload), dm);
                            return true;
                        }
                        foreach (var kv in _peerIds)
                        {
                            if (kv.Value == targetPeerId)
                            {
                                kv.Key.Send(BuildExternalPayload(channelId, payload), dm);
                                return true;
                            }
                        }
                        return false;

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[ExternalChannel] send failed on '{channelId}': {ex.Message}");
                return false;
            }
        }

        private static NetDataWriter BuildExternalPayload(string channelId, byte[] payload)
        {
            var w = NetMessage.For(NetMessageType.ExternalModPayload);
            NetExternalPayloadCodec.Write(w, channelId, payload);
            return w;
        }

        private void HandleExternalModPayload(NetPeer peer, NetDataReader reader)
        {
            if (!NetExternalPayloadCodec.TryRead(reader, out string channelId, out byte[] payload))
            {
                NetLogger.Warn("[ExternalChannel] malformed ExternalModPayload packet");
                return;
            }
            string senderPeerId = _peerIds.TryGetValue(peer, out var mapped) ? mapped : peer.Address.ToString();
            NetExternalBridge.Dispatch(senderPeerId, channelId, payload);
        }

        private void TouchPeer(NetPeer peer)
        {
            if (_peerIds.TryGetValue(peer, out var peerId))
                _sessions.Touch(peerId, Now());
        }

        private static float Now() => UnityEngine.Time.realtimeSinceStartup;
    }
}
