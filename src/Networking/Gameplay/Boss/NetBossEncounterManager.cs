using System;
using System.Collections.Generic;
using System.Linq;
using PerfectRandom.Sulfur.Core.Units;
using UnityEngine;
using SULFURTogether.Logging;

namespace SULFURTogether.Networking.Gameplay.Boss
{
    /// <summary>
    /// Phase 5.4-E: generic Boss Encounter Authority. Owns adapter dispatch, encounter identity/registry,
    /// dedup, the reentry guard, session/run validation and the network start handshake. Per-Boss knowledge
    /// lives in the adapters; this class is Boss-agnostic so new bosses are added by registering an adapter.
    ///
    /// This phase implements only the START handshake (host-authoritative). Health / phase / death are reserved
    /// (state already carries position + phase-index fields). Nothing here freezes gameplay or touches loot.
    /// </summary>
    internal static class NetBossEncounterManager
    {
        private static readonly object _lock = new object();

        // Adapter order matters: specific standalone systems BEFORE the generic BossFightHelper base.
        private static readonly IBossEncounterAdapter[] _adapters =
        {
            new WitchBossControllerAdapter(),
            new CousinHelperAdapter(),
            new LuciaBossFightHelperAdapter(), // BEFORE generic: Lucia derives from BossFightHelper
            new EmperorBossAdapter(),
            new BossFightHelperAdapter(),
        };

        private sealed class Entry { public IBossEncounterAdapter Adapter = null!; public object Component = null!; }
        private static readonly Dictionary<string, Entry> _registry = new Dictionary<string, Entry>();

        private static readonly HashSet<string> _hostBroadcast = new HashSet<string>();
        private static readonly HashSet<string> _hostCombatEntryBroadcast = new HashSet<string>(); // F4: TriggerFight broadcast once (distinct from the intro start)
        private static readonly HashSet<string> _hostSandstormBroadcast = new HashSet<string>(); // F4: sandstorm broadcast once (host)
        private static readonly HashSet<string> _sandstormSeen = new HashSet<string>();          // F4: StartSandstorm has run on THIS end (dedup, both roles)
        private static readonly HashSet<string> _clientRequested = new HashSet<string>();
        private static readonly HashSet<string> _appliedStart = new HashSet<string>();
        private static string _runScope = "";
        private static int _reentryDepth;

        // ---- Phase 5.4-E2: host-authorized continuation windows (per encounter key) ----
        // After a Client applies a host start, the game drives the REST of the start chain (intro coroutine ->
        // fight-start; player-paced dialogue for Cousin) across later frames. Those later entrypoints must NOT be
        // treated as unauthorized local starts. A window stays open from apply until the fight is observed started
        // (+ a short grace) or the run changes — deliberately NOT a fixed timeout, because Cousin's dialogue-driven
        // StartFight can arrive many seconds later.
        private sealed class ContinuationWindow
        {
            public IBossEncounterAdapter Adapter = null!;
            public object Component = null!;
            public string OpenedBy = "";
            public float OpenedAt;
            public float LastActivityAt;
            public bool StartObserved;
            public float StartObservedAt;
        }
        private static readonly Dictionary<string, ContinuationWindow> _continuation = new Dictionary<string, ContinuationWindow>();

        // ---- Phase 5.4-E2: deferred post-apply verification (the start chain is async; check a beat later) ----
        private sealed class PendingVerify { public string Key = ""; public string Source = ""; public string Invoked = ""; public string Before = ""; public float DueAt; public float QueuedAt; public bool Deferred; }
        private static readonly List<PendingVerify> _pendingVerify = new List<PendingVerify>();
        private const float AwaitFightCommitReportSeconds = 120f;

        // ---- Phase 5.4-E4: deferred dialog finalize (the local boss dialog may open just AFTER the commit) ----
        private sealed class PendingDialogFinalize { public string Key = ""; public float Until; }
        private static readonly List<PendingDialogFinalize> _pendingDialogFinalize = new List<PendingDialogFinalize>();
        private const float DialogFinalizeWindowSeconds = 6f;
        // Phase 5.4-E4.2: how often the host pushes boss health/state (boss bar smoothness vs bandwidth).
        private const float BossStateBroadcastInterval = 0.4f;

        // counters
        public static int BossEncounterDiscovered;
        public static int BossStartBroadcast;
        public static int BossStartRequestSent;
        public static int BossStartRequestReceived;
        public static int BossStartApplied;
        public static int BossStartApplyFailed;
        public static int BossStartRejectedSession;
        public static int BossEncounterNotFound;
        public static int BossLocalStartBlocked;
        // E2 counters
        public static int BossContinuationAllowed;
        public static int BossContinuationBlocked;
        public static int BossApplyIncomplete;
        public static int BossDuplicateSuppressed;
        // E3 counters
        public static int BossDialogCommitRequested;
        public static int BossDialogCommitBroadcast;
        public static int BossDialogCommitApplied;
        public static int BossDialogEntrySuppressed;
        public static int BossStateBroadcast;
        public static int BossStateApplied;
        // F counters (BossDamageAuthority)
        public static int BossHitClientSent;
        public static int BossHitHostRecv;
        public static int BossHitHostApplied;
        public static int BossHitHostRejected;
        public static int BossHitVisualSent;
        public static int BossHitVisualPlayed;
        private static int _bossHitSeq;
        private static int _bossHitVisualSeq;
        // F5 counters (Lucia eye defeat authority)
        public static int LuciaEyeReportSent;
        public static int LuciaEyeReportRecv;
        public static int LuciaEyeAccepted;
        public static int LuciaEyeRejected;
        public static int LuciaEyeStateBroadcast;
        public static int LuciaEyeStateApplied;
        public static int LuciaEyeResidualCleared;
        private static int _luciaEyeReportSeq;
        private static int _luciaEyeStateRevision;
        // host dedup: "peerId:seq" reports already consumed. client dedup: "key:cycle" cycle-complete already applied.
        private static readonly HashSet<string> _luciaEyeConsumed = new HashSet<string>();
        private static readonly HashSet<string> _luciaEyeCycleComplete = new HashSet<string>();
        // F6: deferred client after-snapshot for the eye-phase RestartPhases (the recovery is a ~9s coroutine).
        private sealed class PendingEyeComplete
        {
            public string Key = ""; public int Cycle;
            public int PhaseBefore; public int RestartBefore; public bool InvulnBefore; public Vector3 PosBefore;
            public float DueAt;
        }
        private static readonly List<PendingEyeComplete> _pendingEyeComplete = new List<PendingEyeComplete>();
        // F2: throttle the host->client hit-visual broadcast (hits arrive fast).
        private static readonly Dictionary<string, float> _lastHitVisualAt = new Dictionary<string, float>();
        private const float HitVisualMinInterval = 0.1f;

        // E3 per-key dedup sets for dialog commit (cleared on level change).
        private static readonly HashSet<string> _dialogCommitBroadcast = new HashSet<string>();
        private static readonly HashSet<string> _dialogCommitApplied = new HashSet<string>();
        // Fix A (root): per-encounter once-guard so the boss dialog interactable is removed exactly once per fight.
        private static readonly HashSet<string> _dialogInteractableRemoved = new HashSet<string>();
        // Phase PF (Plan B): dialog-close-gated fight start. The intro+dialog play (behavior tree), but StartFight is
        // blocked until an in-room player dismisses the dialog; that close is a host-authoritative FIGHT commit.
        private static string? _dialogOpenKey;                                                 // gated boss whose intro dialog is open on THIS end
        private static readonly HashSet<string> _fightCommitted = new HashSet<string>();        // fight start applied locally (per key)
        private static readonly HashSet<string> _fightCommitRequested = new HashSet<string>();  // client sent a fight-commit request (per key)
        private static readonly HashSet<string> _fightCommitBroadcast = new HashSet<string>();  // host broadcast a fight-commit (per key)
        // Phase RM (room-membership substrate): host-authoritative "who is in the boss room" set. Observe-only for now.
        private const string HostPlayerId = "host";
        private static readonly Dictionary<string, HashSet<string>> _roomMembers = new Dictionary<string, HashSet<string>>();        // host-authoritative: key -> player ids
        private static readonly Dictionary<string, HashSet<string>> _roomMembersClientView = new Dictionary<string, HashSet<string>>(); // client cache of last host broadcast
        private static readonly HashSet<string> _roomEnterReported = new HashSet<string>();                                          // per-end once-per-key (room entry reported)
        // Phase RM-2b: scope the synced intro cutscene to IN-ROOM players. A "dialog session" is active per encounter from
        // the intro trigger until the fight commits; only ends whose local player is in-room play the cutscene, and a late
        // entrant (walked in OR teleported in by the lockdown) catches it up while the session is still active.
        private static readonly HashSet<string> _dialogSessionActive = new HashSet<string>();                                       // per-key: intro session open (until fight commit)
        private static readonly HashSet<string> _cutscenePlayed = new HashSet<string>();                                            // per-key: THIS end already played the intro cutscene
        private static readonly HashSet<string> _localTeleportedIn = new HashSet<string>();                                         // per-key: lockdown teleported the local player in (counts as in-room)
        private static readonly Dictionary<string, NetBossDialogCommit> _lastIntroCommit = new Dictionary<string, NetBossDialogCommit>(); // per-key: last intro commit (to replay on catch-up)
        // Per-key: the boss intro already RAN on this end while OUT of the room (effects suppressed, dialog blocked) → the
        // boss has appeared (introPlayed=true) so a catch-up can't re-TriggerIntro; it must open the dialog DIRECTLY.
        private static readonly HashSet<string> _introRanWhileOutOfRoom = new HashSet<string>();
        private static int _bossStateRevision;
        // E4.2: client-side per-key "boss bar already attached" guard.
        private static readonly HashSet<string> _bossUiAttached = new HashSet<string>();

        private static bool Enabled
        {
            get { try { return Plugin.Cfg.EnableBossEncounterSync.Value; } catch { return false; } }
        }
        private static bool LogOn
        {
            get { try { return Plugin.Cfg.LogBossEncounter.Value; } catch { return false; } }
        }
        private static float ContinuationGraceSeconds
        {
            get { try { return Mathf.Max(0f, Plugin.Cfg.BossContinuationGraceSeconds.Value); } catch { return 5f; } }
        }
        private static bool GateFightActive
        {
            get { try { return Plugin.Cfg.GateBossFightOnDialogClose.Value; } catch { return false; } }
        }

        private static bool DeferIntroArmActive
        {
            get { try { return Plugin.Cfg.DeferBossIntroArm.Value; } catch { return false; } }
        }
        private static bool RoomMembershipActive
        {
            get { try { return Plugin.Cfg.EnableBossRoomMembership.Value; } catch { return false; } }
        }

        /// <summary>Reset boss-encounter state. <paramref name="fullSession"/>=true (connect/disconnect) clears
        /// everything; false (a per-GoToLevel reset) preserves the per-encounter state keyed by chapter:level:seed
        /// (room membership + fight-committed), which must survive a same-level GoToLevel churn — Log134 showed a
        /// spurious mid-encounter Reset dropping room membership / fight-committed. A genuine level change still clears
        /// them via <see cref="OnLevelChanged"/> (runScope comparison).</summary>
        public static void Reset(bool fullSession = true)
        {
            lock (_lock)
            {
                _registry.Clear();
                _hostBroadcast.Clear();
                _hostCombatEntryBroadcast.Clear();
                _hostSandstormBroadcast.Clear();
                _sandstormSeen.Clear();
                _desertAimRotation = -1;
                _desertArenaTarget = new Vector3(float.PositiveInfinity, 0, 0);
                _desertArenaLastSent = new Vector3(float.PositiveInfinity, 0, 0);
                DesertGhostMissiles.Clear();
                BossMusicSync.Clear();
                // PK-4/PK-2: carriers and their colliders go with the level (Unity forgets the ignore pairs with them),
                // and the per-pike ambush cooldowns are level-scoped.
                _pikeCollisionIgnores.Clear();
                _lastPikeJumpAcceptAt.Clear();
                _clientRequested.Clear();
                _localIntroDialogKey = null;
                _localMidFightDialogKey = null;
                _applyingHostDialogClose = false;
                _applyingHostDialogOpen = false;
                _introFinishRequested.Clear();
                _bossOwnDialogLocallyOpen.Clear();
                _pendingMirrorKey = null; _pendingMirrorEvent = null;
                TerrorbaumMechanicSync.OnLevelChanged();
                _appliedStart.Clear();
                _continuation.Clear();
                _pendingVerify.Clear();
                _pendingDialogFinalize.Clear();
                _dialogCommitBroadcast.Clear();
                _dialogCommitApplied.Clear();
                _dialogInteractableRemoved.Clear();
                _dialogOpenKey = null;
                if (fullSession)
                {
                    _fightCommitted.Clear();
                    _fightCommitRequested.Clear();
                    _fightCommitBroadcast.Clear();
                    // RM-2b dialog-session state is per-encounter (chapter:level:seed) like the fight-commit maps — it MUST
                    // survive same-level state churn (Reset(fullSession:false)), else a mid-encounter Reset wipes the active
                    // dialog session and a late entrant's catch-up finds nothing. Only a real level change clears it.
                    _dialogSessionActive.Clear();
                    _cutscenePlayed.Clear();
                    _localTeleportedIn.Clear();
                    _lastIntroCommit.Clear();
                    _introRanWhileOutOfRoom.Clear();
                    _roomMembers.Clear();
                    _roomMembersClientView.Clear();
                    _roomEnterReported.Clear();
                }
                _bossUiAttached.Clear();
                _lastHitVisualAt.Clear();
                _terminalDead.Clear();
                _cousinFightLoopStarted.Clear();
                _introArmReplayed.Clear();
                _pendingIntroArms.Clear();
                _preFightLogged.Clear();
                _luciaEyeConsumed.Clear();
                _luciaEyeCycleComplete.Clear();
                _luciaDeathHandled.Clear();
                _pendingEyeComplete.Clear();
                _witchAppliedRevision.Clear();
                _witchPhaseRevision = 0;
                _lastHostWitchPhase = -1;
                _pendingP2Manifest = null;
                _witchP2Cycle = 0;
                _witchP2Active = false;
                _witchP2RealHitConsumed = false;
                _witchP2DefeatedDomes.Clear();
                _p2ClientAppliedCycle = -1;
                WitchBossControllerAdapter.ClearPhase2State();
                TerrorbaumMechanicSync.OnLevelChanged();
                if (fullSession) _runScope = "";
                _reentryDepth = 0;
            }
        }

        // The scope used to roll only when some boss call built a context. A client whose player stayed outside the
        // arena gets the whole encounter from host messages, which record per-encounter state without rolling it, so
        // its first roll on the new level came from inside the fight commit and wiped the commit it had just made
        // (#20). Rolling it here keeps the scope current from the moment the level is known. A run state without a
        // seed is a level still loading, and a same-level GoToLevel churn passes through it too (Log134), so only a
        // seeded run state moves the scope.
        private const float RunScopePollSeconds = 0.25f;
        private static float _nextRunScopePollAt;

        private static void TickRunScope()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextRunScopePollAt) return;
            _nextRunScopePollAt = now + RunScopePollSeconds;
            EnsureRunScope();
        }

        // Host messages are handled after Tick in the frame, so each client handler also rolls the scope itself
        // before it records anything. A message that arrives while this end is still loading (no seed yet) is
        // recorded under the old scope and lost at the roll, as before.
        private static void EnsureRunScope()
        {
            try { if (TryBuildContext(out var ctx, out string runScope) && ctx.HasSeed) OnLevelChanged(runScope); }
            catch { }
        }

        /// <summary>Called on level change so per-run dedup/registry does not leak across scenes.</summary>
        public static void OnLevelChanged(string runScope)
        {
            lock (_lock)
            {
                if (_runScope == runScope) return;
                _runScope = runScope;
                _registry.Clear();
                BossMusicSync.Clear();
                _hostBroadcast.Clear();
                _hostCombatEntryBroadcast.Clear();
                _hostSandstormBroadcast.Clear();
                _sandstormSeen.Clear();
                _desertAimRotation = -1;
                _desertArenaTarget = new Vector3(float.PositiveInfinity, 0, 0);
                _desertArenaLastSent = new Vector3(float.PositiveInfinity, 0, 0);
                DesertGhostMissiles.Clear();
                _clientRequested.Clear();
                _localIntroDialogKey = null;
                _localMidFightDialogKey = null;
                _applyingHostDialogClose = false;
                _applyingHostDialogOpen = false;
                _introFinishRequested.Clear();
                _bossOwnDialogLocallyOpen.Clear();
                _pendingMirrorKey = null; _pendingMirrorEvent = null;
                TerrorbaumMechanicSync.OnLevelChanged();
                _appliedStart.Clear();
                _continuation.Clear();
                _pendingVerify.Clear();
                _pendingDialogFinalize.Clear();
                _dialogCommitBroadcast.Clear();
                _dialogCommitApplied.Clear();
                _dialogInteractableRemoved.Clear();
                _dialogSessionActive.Clear();
                _cutscenePlayed.Clear();
                _localTeleportedIn.Clear();
                _lastIntroCommit.Clear();
                _introRanWhileOutOfRoom.Clear();
                _dialogOpenKey = null;
                _fightCommitted.Clear();
                _fightCommitRequested.Clear();
                _fightCommitBroadcast.Clear();
                _roomMembers.Clear();
                _roomMembersClientView.Clear();
                _roomEnterReported.Clear();
                _bossUiAttached.Clear();
                _lastHitVisualAt.Clear();
                _terminalDead.Clear();
                _cousinFightLoopStarted.Clear();
                _introArmReplayed.Clear();
                _pendingIntroArms.Clear();
                _preFightLogged.Clear();
                _luciaEyeConsumed.Clear();
                _luciaEyeCycleComplete.Clear();
                _luciaDeathHandled.Clear();
                _pendingEyeComplete.Clear();
                _witchAppliedRevision.Clear();
                _witchPhaseRevision = 0;
                _lastHostWitchPhase = -1;
                _pendingP2Manifest = null;
                _witchP2Cycle = 0;
                _witchP2Active = false;
                _witchP2RealHitConsumed = false;
                _witchP2DefeatedDomes.Clear();
                _p2ClientAppliedCycle = -1;
                WitchBossControllerAdapter.ClearPhase2State();
            }
        }

        // ---- reentry guard (set while applying a host-driven start) ----
        private static void BeginApply() { lock (_lock) _reentryDepth++; }
        private static void EndApply() { lock (_lock) { if (_reentryDepth > 0) _reentryDepth--; } }
        private static bool InReentry { get { lock (_lock) return _reentryDepth > 0; } }

        // ---- Phase 5.4-E2: continuation window ----
        private static void OpenContinuation(string key, IBossEncounterAdapter adapter, object component, string openedBy)
        {
            lock (_lock)
            {
                _continuation[key] = new ContinuationWindow
                {
                    Adapter = adapter,
                    Component = component,
                    OpenedBy = openedBy,
                    OpenedAt = Time.realtimeSinceStartup,
                    LastActivityAt = Time.realtimeSinceStartup,
                };
            }
        }

        /// <summary>True while the host-authorized start chain for this key is still unfolding. Closes once the
        /// fight is observed started and a short grace elapses, or when the run changes (window cleared).</summary>
        private static bool IsContinuationActive(string key, out ContinuationWindow window)
        {
            lock (_lock)
            {
                if (!_continuation.TryGetValue(key, out window!)) return false;
                if (window.StartObserved && (Time.realtimeSinceStartup - window.StartObservedAt) > ContinuationGraceSeconds)
                {
                    _continuation.Remove(key);
                    return false;
                }
                return true;
            }
        }

        private static bool SafeStarted(IBossEncounterAdapter adapter, object component)
        {
            try { return adapter.IsStarted(component); } catch { return false; }
        }

        /// <summary>True when the adapter's single health unit exists and its unitState reads Dead. Used by the
        /// terminal gate: a dead local boss is terminal even before the host's death broadcast lands.</summary>
        private static bool IsHealthUnitDead(IBossEncounterAdapter adapter, object component)
        {
            try
            {
                var unit = adapter.GetHealthUnit(component);
                return unit != null && BossReflect.GetMember(unit, "unitState")?.ToString() == "Dead";
            }
            catch { return false; }
        }

        /// <summary>LD-Sandstorm / F4: true when a boss's per-frame combat should be SUPPRESSED on this end — i.e. we are
        /// a joined client and the boss has started (fightStarted). On the client the fight is host-authoritative, so the
        /// boss must not run its own aiming/firing/missile logic (that produced a divergent local fight + double damage).
        /// The boss stays visible (already assembled) + host-driven (puppet transform/animator, BossState health).</summary>
        public static bool ShouldSuppressClientBossCombat(object bossHelper)
        {
            try
            {
                if (!Enabled) return false;
                if (NetGameplaySyncBridge.BossMode != NetMode.Client) return false;
                return BossReflect.TryGetBool(bossHelper, "fightStarted", out bool fs) && fs;
            }
            catch { return false; }
        }

        /// <summary>LD-Sandstorm / F4: in multiplayer, NEITHER end may reposition the boss to its OWN camera during the
        /// intro (DesertClause.RepositionBossFromCamera places the rig 12 m in front of the camera → the ~35 m divergence).
        /// Originally client-only, but now the host can run the intro for a CLIENT-triggered start while it is out of the
        /// arena (FF14 flow) — repositioning to the far host camera would drag the boss (and the client puppet that follows
        /// it) out of the arena (Log294). Suppress on both ends so the boss stays at its seed-placed arena position; the
        /// intro camera still looks at that placed boss. Not gated on fightStarted (pre-fight).</summary>
        public static bool ShouldSuppressClientBossReposition()
        {
            try { return Enabled && (NetGameplaySyncBridge.BossMode == NetMode.Client || NetGameplaySyncBridge.BossMode == NetMode.Host); }
            catch { return false; }
        }

        /// <summary>LD-Sandstorm / F4 Stage 2 (dialog sync): HOST — a boss NPC just opened its dialog (Npc.Interact
        /// postfix). If it is a registered, started boss with an active mid-fight dialog graph (Desert
        /// airstrike/sniper/terminator), broadcast it as a "Dialog:&lt;id&gt;" discrete event so the client — whose boss
        /// is a passive puppet and never opens the dialog itself — plays the same cutscene. No-op off-host.</summary>
        public static void OnHostBossDialogInteract(object npc)
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Host || npc == null) return;
                string? key = null; IBossEncounterAdapter? adapter = null; object? component = null;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        object? hu = null; try { hu = e.Adapter.GetHealthUnit(e.Component); } catch { }
                        if (hu != null && ReferenceEquals(hu, npc)) { key = kv.Key; adapter = e.Adapter; component = e.Component; break; }
                    }
                }
                // TB-D (root fix): a BroadcastsBossOwnDialog boss (Terrorbaum) isn't registered until TriggerFight, so the
                // registry scan above misses its PRE-fight opening dialog. Resolve + register it now from the interacted NPC.
                if (adapter == null && TryResolveAndRegisterBossOwnDialog(npc, out string ownKey, out var ownAdapter, out var ownComp))
                { key = ownKey; adapter = ownAdapter; component = ownComp; }
                if (adapter == null || component == null || key == null) return;
                // Broadcast a boss dialog open for: a STARTED boss's mid-fight dialog (Desert airstrike/etc. — the passive
                // client can't open them itself), OR a BroadcastsBossOwnDialog boss's PRE-fight opening dialogue (Terrorbaum,
                // TB-D — host-authoritative mirror). A Desert pre-fight INTRO is NOT broadcast (each end runs its own intro).
                bool started = SafeStarted(adapter, component);
                bool ownDialog = false; try { ownDialog = adapter.BroadcastsBossOwnDialog(component); } catch { }
                if (!started && !ownDialog)
                {
                    // DLG-1: the pre-fight intro is not broadcast, but its CLOSE still has to reach the client. Each end
                    // runs its own intro chain, and the client's copy never ends by itself (the boss actions it waits on are
                    // suppressed there), so OnHostBossDialogClosed must find this key and broadcast DialogClose when the host
                    // dismisses the intro. Track only; no open broadcast and no own-dialog bookkeeping.
                    lock (_lock) { _desertDialogOpenKey = key; }
                    return;
                }
                // TB-DLG: an own-dialog boss's opening dialogue is PRE-fight only. Once the fight started, a re-interact
                // (the boss NPC stays physically interactable — vanilla never guards it because in single-player the tree
                // has moved off into combat) must not re-broadcast the opening dialog mid-fight (Log358: the host walked
                // in late, re-interacted, and BOTH ends got the opening dialog again). The interact itself is also blocked
                // at the Npc.Interact prefix; this is the belt-and-braces for any other open path.
                if (started && ownDialog) return;
                BroadcastHostBossOwnDialogOpen(key, adapter, component, hostHasItOpen: true); // the host just opened its own copy
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDialogSync] OnHostBossDialogInteract failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>TB-D: HOST — broadcast a boss dialog OPEN so the in-arena clients mirror it. <paramref name="hostHasItOpen"/>
        /// is true when the host opened its own copy (interact / in-arena force-open) → track it for the close sync; false when
        /// the host broadcasts WITHOUT opening (it is out of arena, so it doesn't get the dialog — but in-arena clients still
        /// do). Records <c>_desertDialogOpenKey</c> either way so the matching close syncs. No-op if the id can't be resolved.</summary>
        private static void BroadcastHostBossOwnDialogOpen(string key, IBossEncounterAdapter adapter, object component, bool hostHasItOpen)
        {
            lock (_lock) { _desertDialogOpenKey = key; if (hostHasItOpen) _bossOwnDialogLocallyOpen.Add(key); }
            if (!adapter.TryGetActiveMidFightDialogId(component, out string id) || string.IsNullOrEmpty(id)) return;
            NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent { EncounterKey = key, EventName = "Dialog:" + id });
            Plugin.Log.Info($"[BossDialogSync] host broadcast OPEN dialog={id} key={key} hostHasItOpen={hostHasItOpen}");
        }

        // LD-Sandstorm / F4 Stage 2: the boss encounter whose dialog is currently open (host-tracked, for the close sync).
        private static string? _desertDialogOpenKey;

        // LD-Sandstorm / F4 (intro-finish sync): this END's currently-open boss INTRO dialog (either end). When it closes
        // (the local player read it to the end), that end commits the fight authoritatively. _applyingHostDialogClose
        // guards the client's finalize of a host-driven DialogClose so it doesn't echo back as a local "finish".
        private static string? _localIntroDialogKey;
        // LD-Sandstorm / F4 Stage 2 (mid-fight close sync): this END's currently-open STARTED-boss dialog (airstrike etc.).
        // A client that reads it to the end locally asks the host to close its own copy too (the mirror of the host→client
        // DialogClose broadcast), so either end dismissing the mid-fight dialog dismisses it for both.
        private static string? _localMidFightDialogKey;
        private static bool _applyingHostDialogClose;
        // TB-D: set while an end mirrors a host "Dialog:<id>" OPEN (adapter calls Npc.Interact). The interact postfix's
        // own-dialog notify must ignore that mirror open — only a real local-player interact broadcasts.
        private static bool _applyingHostDialogOpen;
        private static readonly HashSet<string> _introFinishRequested = new HashSet<string>(); // client: intro-finish sent once/key
        // TB-D: encounters whose own opening dialog is open on THIS end (native or mirror). Used to dedup the mirror (an end
        // that already has the dialog open must not open a second one when it receives the host broadcast). Cleared on close.
        private static readonly HashSet<string> _bossOwnDialogLocallyOpen = new HashSet<string>();
        // TB-D: a mirror OPEN this end skipped because the local player wasn't in the arena yet (host-authoritative membership
        // lags ~1 RTT behind the local gate crossing). Retried in Tick so an in-arena player still gets the dialog (catch-up),
        // while a genuinely out-of-arena player never does. Cleared on entry-open / fight-start / close.
        private static string? _pendingMirrorKey;
        private static string? _pendingMirrorEvent;

        /// <summary>HOST: a dialog just closed (DialogController.SetCurrentSpeakable(null)). If a boss dialog was open,
        /// broadcast a "DialogClose" so the client finalizes ITS copy of the dialog at the same time (the client's dialog
        /// won't end on its own — the boss actions it waits on are suppressed there). Covers intro + mid-fight dialogs.</summary>
        public static void OnHostBossDialogClosed()
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                string? key; lock (_lock) { key = _desertDialogOpenKey; _desertDialogOpenKey = null; if (key != null) _bossOwnDialogLocallyOpen.Remove(key); }
                if (key == null) return;
                NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent { EncounterKey = key, EventName = "DialogClose" });
                Plugin.Log.Info($"[BossDialogSync] host broadcast CLOSE key={key}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDialogSync] OnHostBossDialogClosed failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // ================================================================== F4 intro-finish sync (client read → all commit)

        /// <summary>LD-Sandstorm / F4 (intro-finish sync): DialogController.SetCurrentSpeakable fired on THIS end (either
        /// role). A non-null speaker that belongs to a not-yet-started local-intro boss (Desert) means its intro dialog is
        /// open → remember it. A null speaker means the dialog just closed → if the local player read the intro to the end
        /// (and this isn't us applying a host-driven close), commit the fight authoritatively: the host runs its real
        /// TriggerFight (→ combat-entry broadcast); a client asks the host to. Whoever reads first drives everyone.</summary>
        public static void OnLocalDialogSpeakableChanged(object? speakable)
        {
            try
            {
                if (!Enabled) return;
                NetMode mode = NetGameplaySyncBridge.BossMode;
                if (mode != NetMode.Host && mode != NetMode.Client) return;

                if (speakable != null)
                {
                    // A boss dialog opened on this end. Not-yet-started boss → INTRO (finish commits the fight); an
                    // already-started boss → MID-FIGHT (airstrike etc., finish dismisses it for both ends).
                    if (TryMatchSpeakableToBoss(speakable, out string openKey, out bool started))
                    {
                        bool isNew;
                        lock (_lock)
                        {
                            if (started) { isNew = _localMidFightDialogKey != openKey; _localMidFightDialogKey = openKey; }
                            else { isNew = _localIntroDialogKey != openKey; _localIntroDialogKey = openKey; }
                        }
                        if (isNew && LogOn) Plugin.Log.Info($"[BossDialogSync] local {(started ? "mid-fight" : "intro")} dialog open key={openKey} mode={mode}");
                    }
                    return;
                }

                // Dialog closed on this end.
                string? introKey; string? midKey; bool applyingHostClose;
                lock (_lock) { introKey = _localIntroDialogKey; midKey = _localMidFightDialogKey; _localIntroDialogKey = null; _localMidFightDialogKey = null; applyingHostClose = _applyingHostDialogClose; }
                if (applyingHostClose) return; // WE closed it on the host's behalf — not a local "finish", don't echo back
                if (introKey != null) OnLocalBossIntroDialogFinished(introKey);
                else if (midKey != null) OnLocalBossMidFightDialogClosed(midKey);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDialogSync] OnLocalDialogSpeakableChanged failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>Match a DialogSpeaker to a registered boss that runs a LOCAL intro presentation (Desert) and report
        /// whether that boss's fight has already started (<paramref name="started"/> = mid-fight dialog like the airstrike;
        /// false = the pre-fight intro). Root-compares the speaker's unit against the boss's dialog Npc (bossNPC/bossUnit
        /// share a root). No match (or unresolvable speaker) → false, so a non-boss dialog is never mistaken for either.</summary>
        private static bool TryMatchSpeakableToBoss(object speakable, out string key, out bool started)
        {
            key = ""; started = false;
            var spkUnit = BossReflect.GetMember(speakable, "unit") ?? BossReflect.GetMember(speakable, "npc");
            var spkRoot = (spkUnit as Component)?.transform.root;
            if (spkRoot == null) return false;
            lock (_lock)
            {
                foreach (var kv in _registry)
                {
                    var e = kv.Value;
                    if (e.Adapter == null || e.Component == null) continue;
                    try
                    {
                        if (!e.Adapter.RunsLocalIntroPresentation(e.Component)) continue;
                        // The Desert speaker is the boss's health Unit (bossUnit); bossNPC/bossUnit share a root.
                        var dnpc = e.Adapter.GetHealthUnit(e.Component) as Component;
                        if (dnpc != null && dnpc.transform.root == spkRoot) { key = kv.Key; started = SafeStarted(e.Adapter, e.Component); return true; }
                    }
                    catch { }
                }
            }
            return false;
        }

        /// <summary>CLIENT: the local player read a MID-FIGHT boss dialog (airstrike etc.) to the end. The host drives
        /// these host-authoritatively (it broadcasts DialogClose when it closes its own), but there was no reverse path,
        /// so a client dismissing its copy left the host's open (Log323). Ask the host to close its copy too — the host
        /// finalizes and re-broadcasts DialogClose (idempotent). HOST reading its own is a no-op here: its native close
        /// already runs OnHostBossDialogClosed → DialogClose. Once per open (the key is cleared on close).</summary>
        private static void OnLocalBossMidFightDialogClosed(string key)
        {
            if (NetGameplaySyncBridge.BossMode != NetMode.Client) return;
            bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
            if (!joined) return; // not networked — nothing to sync
            if (!TryFindLocalEncounter(key, out _, out var component)) return;
            if (!TryBuildContext(out var ctx, out _)) return;
            var msg = BuildDialogCommit(key, component, in ctx, "midfight-close");
            Plugin.Log.Info($"[BossDialogSync] client dismissed mid-fight dialog → request host close {msg.ToCompact()}");
            NetGameplaySyncBridge.SendClientBossDialogCommitRequest(msg);
        }

        /// <summary>The local player finished reading a boss intro dialog. HOST reading its OWN intro: no-op — its native
        /// intro chain (dialog → sandstorm presentation → TriggerFight) runs on its own and drives every client via the
        /// combat-entry broadcast, so we keep the host's presentation intact. CLIENT reading: ask the host to commit the
        /// fight for everyone (once per key), since the client has no authority to start it. No-op once started.</summary>
        private static void OnLocalBossIntroDialogFinished(string key)
        {
            NetMode mode = NetGameplaySyncBridge.BossMode;
            if (mode != NetMode.Client) return; // host's own read runs the native flow (keeps its sandstorm presentation)

            if (!TryFindLocalEncounter(key, out var adapter, out var component)) return;
            try { if (!adapter.RunsLocalIntroPresentation(component)) return; } catch { return; }
            if (SafeStarted(adapter, component)) return; // already in combat — nothing to commit

            bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
            if (!joined) return; // not networked — the local intro drives combat on its own
            lock (_lock) { if (!_introFinishRequested.Add(key)) return; }
            if (!TryBuildContext(out var ctx, out _)) return;
            var msg = BuildDialogCommit(key, component, in ctx, "intro-finish");
            Plugin.Log.Info($"[BossDialogSync] client read intro to end → request host commit {msg.ToCompact()}");
            NetGameplaySyncBridge.SendClientBossDialogCommitRequest(msg);
        }

        /// <summary>HOST: a client read the Desert intro dialog to the end while the host's own intro is idle (the host
        /// player didn't read it — client-first). The host's native intro is stuck waiting on ITS dialog to be read to the
        /// end (the sandstorm + TriggerFight anim-events fire only on natural dialog completion, which `Graph.Stop` does NOT
        /// trigger — Log301 run A: dialog closed but the intro never advanced, host frozen). So drive the two presentation
        /// beats host-authoritatively instead of hoping the native chain resumes: (1) close the host's dialog (→ CLOSE
        /// broadcast); (2) `Anim_OnTriggerSandstorm` → the real `StartSandstorm` runs the sandstorm + releases the Cinematic
        /// lock at its tail (unfreezes the host) AND its prefix broadcasts the sandstorm so every client mirrors it; (3)
        /// `TriggerFight` AFTER the sandstorm plays (~sandstormLoopLength). Native fires TriggerFight ~8 s into the intro,
        /// after the sandstorm; firing it immediately (Log302) preempted the sandstorm with combat-entry before it could
        /// spread (client saw no arena-edge storm) and ran SetBossPike's "AttachToPike" concurrently with the sandstorm's
        /// bossAnimator triggers (boss not visibly on the pike). Delaying restores the native beat. Never throws.</summary>
        private static void CommitHostIntroDialog(string key, IBossEncounterAdapter adapter, object component, string reason)
        {
            try
            {
                if (SafeStarted(adapter, component))
                {
                    if (LogOn) Plugin.Log.Info($"[BossEncounter] host intro-finish no-op (already started) key={key} reason={reason}");
                    return;
                }
                bool closed = BossDialogReflect.IsDialogActive() && BossDialogReflect.TryFinalizeCurrentDialog(out _);
                // Sandstorm presentation (releases the host Cinematic lock + broadcasts to clients via the prefix).
                bool sand = BossReflect.TryInvoke(component, "Anim_OnTriggerSandstorm", out string sd);
                // Combat entry AFTER the sandstorm — scheduled on the boss MonoBehaviour so it fires at the native beat.
                float delay = 8f;
                try { if (BossReflect.GetMember(component, "sandstormLoopLength") is float f && f > 0f) delay = f; } catch { }
                bool scheduled = false;
                if (component is UnityEngine.MonoBehaviour mb && mb != null)
                {
                    mb.StartCoroutine(DelayedCombatEntry(key, adapter, component, delay));
                    scheduled = true;
                }
                else
                {
                    // No MonoBehaviour to host the wait — fall back to an immediate TriggerFight (better than never starting).
                    BossReflect.TryInvoke(component, "TriggerFight", out _);
                }
                Plugin.Log.Info($"[BossEncounter] host committed intro key={key} reason={reason} dialogClosed={closed} sandstorm={sand}({sd}) combatEntryDelay={(scheduled ? delay + "s" : "immediate")}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossEncounter] CommitHostIntroDialog failed key={key}: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST: fire the boss's real TriggerFight (→ combat-entry gate → broadcast) after the sandstorm cutscene,
        /// matching the native ~8 s beat. Runs on the boss MonoBehaviour; no-op if the fight already started meanwhile.</summary>
        private static System.Collections.IEnumerator DelayedCombatEntry(string key, IBossEncounterAdapter adapter, object component, float delay)
        {
            yield return new UnityEngine.WaitForSeconds(delay);
            bool started = true;
            try { started = SafeStarted(adapter, component); } catch { }
            if (started) { if (LogOn) Plugin.Log.Info($"[BossEncounter] delayed combat-entry no-op (already started) key={key}"); yield break; }
            try
            {
                BossReflect.TryInvoke(component, "TriggerFight", out string fd);
                Plugin.Log.Info($"[BossEncounter] host delayed combat-entry (post-sandstorm) key={key}: {fd}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossEncounter] DelayedCombatEntry failed key={key}: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST: a client dismissed a mid-fight boss dialog → advance the host's OWN dialog to its natural end,
        /// one step per frame, so the dialogue tree's terminal ExecuteFunction nodes (airstrike + boss-AI resume) fire.
        /// Bounded; if it can't reach the end (a latent/choice node), hard-close so it never hangs. The natural end runs
        /// OnHostBossDialogClosed → DialogClose broadcast on its own.</summary>
        private static System.Collections.IEnumerator FastForwardHostMidFightDialog(string key, string peerId)
        {
            const int maxFrames = 300; // ~5 s cap
            int frames = 0, advances = 0, picks = 0;
            while (BossDialogReflect.IsDialogActive() && frames < maxFrames)
            {
                if (BossDialogReflect.IsActiveDialogInChoices())
                {
                    // A multiple-choice node — pick an option (host auto-picks 0), then wait for it to resolve so we don't
                    // re-pick every frame while SelectOption's coroutine runs (F4-DLGCHOICE).
                    if (BossDialogReflect.TrySelectActiveDialogOption(0)) picks++;
                    for (int w = 0; w < 20 && frames < maxFrames && BossDialogReflect.IsDialogActive() && BossDialogReflect.IsActiveDialogInChoices(); w++)
                    { frames++; yield return null; }
                }
                else
                {
                    if (BossDialogReflect.TryAdvanceActiveDialog()) advances++;
                }
                frames++;
                yield return null;
            }
            bool natural = !BossDialogReflect.IsDialogActive();
            if (!natural) { try { BossDialogReflect.TryFinalizeCurrentDialog(out _); } catch { } } // couldn't reach the end — don't hang
            Plugin.Log.Info($"[BossDialogSync] host fast-forwarded mid-fight dialog on client request from {peerId} key={key}: advances={advances} picks={picks} frames={frames} natural={natural}");
        }

        /// <summary>LD-Sandstorm / F4 (sandstorm presentation sync): prefix entry for `DesertClauseBossFightHelper.
        /// Anim_OnTriggerSandstorm` on BOTH ends. The sandstorm is a boss presentation (arena-edge storm + Cinematic-lock
        /// release) that natively fires only on the end whose local player reads the intro to the end. Make it host-authored
        /// and mirrored: the first run per key (native anim-event OR a mirror invoke) is allowed and, on the host, broadcast
        /// as a discrete "Sandstorm" event so every client plays it too; a repeat run is blocked so `StartSandstorm` can't
        /// run twice on one end. Returns true to run the original StartSandstorm, false to skip it. Never throws (fail-open
        /// = run the native sandstorm).</summary>
        public static bool OnLocalBossSandstorm(object component)
        {
            try
            {
                if (!Enabled || component == null) return true;
                if (!TryGetEncounterKeyForBoss(component, out string key, out string bossType)) return true;
                bool first;
                lock (_lock) { first = _sandstormSeen.Add(key); }
                if (!first)
                {
                    if (LogOn) Plugin.Log.Info($"[BossPhaseAction] sandstorm suppressed (already played) key={key}");
                    return false; // block a second StartSandstorm on this end
                }
                if (NetGameplaySyncBridge.BossMode == NetMode.Host)
                {
                    bool broadcast; lock (_lock) { broadcast = _hostSandstormBroadcast.Add(key); }
                    if (broadcast)
                    {
                        NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent { EncounterKey = key, BossType = bossType, EventName = "Sandstorm" });
                        Plugin.Log.Info($"[BossPhaseAction] host broadcast Sandstorm key={key}");
                    }
                }
                return true; // run the real StartSandstorm on this end
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossPhaseAction] OnLocalBossSandstorm failed: {ex.GetType().Name}: {ex.Message}"); return true; }
        }

        private static int _pikeVisualFrame = -1;

        /// <summary>LD-Sandstorm / F4 (pike-riding visibility): drive the cosmetic pike-visual clone for the started Desert
        /// boss (see BossFightHelperAdapter.EnsureBossPikeVisual). Runs on BOTH ends, once per frame. The native Sprite
        /// re-enable (JumpTowards) is flaky in co-op — either end can get the body "Sprite" renderer stuck off (Log311: the
        /// client, whose earlier good run in Log308 was just luck). The clone only activates when the real Sprite is off and
        /// NEVER touches the real renderer, so it is safe on both ends (unlike the reverted force-enable, Log310).</summary>
        public static void UpdateBossPikeVisual()
        {
            try
            {
                if (!Enabled) return;
                if (UnityEngine.Time.frameCount == _pikeVisualFrame) return;
                _pikeVisualFrame = UnityEngine.Time.frameCount;
                BossFightHelperAdapter? bfa = null; object? comp = null;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Adapter is BossFightHelperAdapter a) || e.Component == null) continue;
                        try { if (!a.RunsLocalIntroPresentation(e.Component) || !SafeStarted(a, e.Component)) continue; } catch { continue; }
                        bfa = a; comp = e.Component; break;
                    }
                }
                if (bfa != null && comp != null) { bfa.EnsureBossPikeVisual(comp); ProbeDesertArena(bfa, comp); ProbeDesertPike(comp); ProbeDesertMissile(comp); NetGameplayProbeManager.ProbeRuntimeSpawnBindings(); }
            }
            catch { }
        }

        private static float _desertArenaProbeNext;
        private static Vector3 _desertArenaLastPos = new Vector3(float.PositiveInfinity, 0, 0);
        private static Vector3 _desertArenaLastSent = new Vector3(float.PositiveInfinity, 0, 0);
        private static float _desertArenaSendNext;
        // CLIENT interpolation target (F4-P2ARENA-SMOOTH): the latest host centre; the perimeter eases toward it each frame
        // instead of snapping on receipt, so the ring glides at a constant speed like the native walk rather than teleporting
        // ~10 Hz. Applied in ProbeDesertArena's client branch. Snap on a large jump (new arena location / resync).
        private static Vector3 _desertArenaTarget = new Vector3(float.PositiveInfinity, 0, 0);
        private const float DesertArenaFollowSpeed = 6f;   // m/s, a touch above the native ~5 m/s so the client keeps up
        private const float DesertArenaSnapDistance = 25f; // beyond this, snap (don't slow-walk across a teleport)

        /// <summary>LD-Sandstorm / F4 (arena-movement sync): both ends, once per frame. HOST — the sandstorm arena (a moving
        /// SphereCollider danger-zone whose ring visual + jump points + damage all track it, decomp UpdatePerimeterMovement
        /// walks it along waypoints during the ToSniper/ToTerminator transitions) is streamed to clients: when its centre
        /// moved &gt; 0.2 m since the last send (throttled to ~10 Hz) broadcast an "ArenaPos" discrete event. The client's
        /// phase logic is suppressed so its perimeter never moves on its own (Log327: frozen at spawn while the host reached
        /// 250 m away), so applying the host centre can't fight a local drive. Radius is not streamed — it stayed constant
        /// (20 m) the whole fight. Also emits the read-only `[DesertArena]` probe (~0.5 s, gated on LogBossPreFight).</summary>
        private static void ProbeDesertArena(BossFightHelperAdapter bfa, object comp)
        {
            try
            {
                if (!bfa.TryGetSandstormArenaSphere(comp, out var center, out float radius))
                {
                    if (LogOn && UnityEngine.Time.realtimeSinceStartup >= _desertArenaProbeNext)
                    { _desertArenaProbeNext = UnityEngine.Time.realtimeSinceStartup + 0.5f; Plugin.Log.Info($"[DesertArena] mode={NetGameplaySyncBridge.BossMode} sphere=UNRESOLVED"); }
                    return;
                }
                float now = UnityEngine.Time.realtimeSinceStartup;

                // HOST: stream the centre when it moves (throttled). Reliable-ordered so the final resting position lands.
                if (NetGameplaySyncBridge.BossMode == NetMode.Host && now >= _desertArenaSendNext
                    && (float.IsInfinity(_desertArenaLastSent.x) || Vector3.Distance(center, _desertArenaLastSent) > 0.2f))
                {
                    _desertArenaLastSent = center; _desertArenaSendNext = now + 0.1f;
                    if (TryGetEncounterKeyForBoss(comp, out string key, out string bossType))
                        NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent { EncounterKey = key, BossType = bossType, EventName = "ArenaPos", HasPos = true, Position = center });
                }

                // CLIENT: ease the perimeter toward the latest streamed centre (constant-speed glide; snap a large jump).
                if (NetGameplaySyncBridge.BossMode == NetMode.Client && !float.IsInfinity(_desertArenaTarget.x))
                {
                    float dist = Vector3.Distance(center, _desertArenaTarget);
                    if (dist > DesertArenaSnapDistance) bfa.TrySetArenaCenter(comp, _desertArenaTarget);
                    else if (dist > 0.01f)
                        bfa.TrySetArenaCenter(comp, Vector3.MoveTowards(center, _desertArenaTarget, DesertArenaFollowSpeed * UnityEngine.Time.deltaTime));
                }

                if (LogOn && now >= _desertArenaProbeNext)
                {
                    _desertArenaProbeNext = now + 0.5f;
                    float moved = float.IsInfinity(_desertArenaLastPos.x) ? 0f : Vector3.Distance(center, _desertArenaLastPos);
                    _desertArenaLastPos = center;
                    Plugin.Log.Info($"[DesertArena] mode={NetGameplaySyncBridge.BossMode} center={center:F2} radius={radius:F2} movedSinceLast={moved:F3}");
                }
            }
            catch { }
        }

        private static float _desertMissileProbeNext;

        /// <summary>Phase D probe (F4-MISSILE, read-only): every ~0.5 s log both DesertMissileBase (sniper + terminator)
        /// states on BOTH ends — enabled / isFiringMissiles (the high-freq homing stream) / incomingPatternMissiles (the
        /// full-screen barrage) / missiles in flight (activeMissiles) / followUnit + the boss phase. Confirms the client fires divergently
        /// (isFiringMissiles at the local player, still going in phase 4 where the host stopped) and shows which phases the
        /// host fires homing vs pattern, to size D1 (barrage visual sync) + D2 (homing multiplayer). Gated.</summary>
        private static void ProbeDesertMissile(object comp)
        {
            if (!LogOn) return;
            try
            {
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (now < _desertMissileProbeNext) return;
                _desertMissileProbeNext = now + 0.5f;
                NetMode mode = NetGameplaySyncBridge.BossMode;
                object phase = BossReflect.GetMember(comp, "BossPhaseIndex") ?? "?";
                LogOneMissileBase(mode, phase, BossReflect.GetMember(comp, "sniperBase"), "Sniper");
                LogOneMissileBase(mode, phase, BossReflect.GetMember(comp, "terminatorBase"), "Terminator");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[DesertMissile] probe failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static void LogOneMissileBase(NetMode mode, object phase, object mb, string label)
        {
            if (!(mb is UnityEngine.Object uo) || uo == null) { Plugin.Log.Info($"[DesertMissile] mode={mode} phase={phase} base={label} = null"); return; }
            bool firing = BossReflect.GetMember(mb, "isFiringMissiles") is bool f && f;
            bool pattern = BossReflect.GetMember(mb, "incomingPatternMissiles") is bool p && p;
            int alive = BossReflect.GetMember(mb, "activeMissiles") is System.Collections.ICollection am ? am.Count : -1; // 1.0.2: missiles in flight
            var follow = BossReflect.GetMember(mb, "followUnit");
            string followName = follow is UnityEngine.Object fo && fo != null ? fo.name : "null";
            bool enabled = mb is UnityEngine.MonoBehaviour m && m.enabled;
            Plugin.Log.Info($"[DesertMissile] mode={mode} phase={phase} base={label} enabled={enabled} firing={firing} pattern={pattern} alive={alive} follow={followName}");
        }

        private static float _desertPikeProbeNext;
        private static Type? _pikeCarrierType;

        /// <summary>Phase B probe (F4-PIKELEFTOVER, read-only): every ~0.5 s log the boss pike's state on BOTH ends. After
        /// phase 1 the host's OnBossJump sets the perimeter's disableJumping + hides the pike (renderers off, underground),
        /// but the client never ran that, so its local perimeter keeps jumping the riderless pike (visible, diving in/out).
        /// Log the boss pike (spawnedBossPike) carrier's isJumping + renderer-enabled + position + the boss phase index so we
        /// can see the leftover-pike lifecycle vs the host AND how phase 4 re-mounts it (must not break that). Gated.</summary>
        private static void ProbeDesertPike(object comp)
        {
            if (!LogOn) return;
            try
            {
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (now < _desertPikeProbeNext) return;
                _desertPikeProbeNext = now + 0.5f;
                NetMode mode = NetGameplaySyncBridge.BossMode;
                object phase = BossReflect.GetMember(comp, "BossPhaseIndex") ?? "?";
                var bossPike = BossReflect.GetMember(comp, "spawnedBossPike");
                if (!(bossPike is Component pikeComp) || pikeComp == null) { Plugin.Log.Info($"[DesertPike] mode={mode} phase={phase} bossPike=null"); return; }
                if (_pikeCarrierType == null) _pikeCarrierType = HarmonyLib.AccessTools.TypeByName("PerfectRandom.Sulfur.Gameplay.DesertPikeCarrier");
                var carrier = _pikeCarrierType != null ? pikeComp.GetComponent(_pikeCarrierType) : null;
                bool isJumping = carrier != null && BossReflect.GetMember(carrier, "isJumping") is bool bj && bj;
                bool rendOn = false; int rendCount = 0;
                if (BossReflect.GetMember(carrier, "pikeRenderers") is UnityEngine.Renderer[] rends)
                { rendCount = rends.Length; foreach (var r in rends) if (r != null && r.enabled) { rendOn = true; break; } }
                Plugin.Log.Info($"[DesertPike] mode={mode} phase={phase} pikePos={pikeComp.transform.position:F1} isJumping={isJumping} anyRendEnabled={rendOn}({rendCount})");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[DesertPike] probe failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static int _desertAimRotation = -1;
        private static float _desertAimLogNext;

        /// <summary>HOST (LD-Sandstorm / F4, P1 target rotation): DesertPikeCarrier.ActivateShooting is about to run. It
        /// starts the boss's machine-gun burst aimed at <c>npc.AiAgent.target</c> — natively locked onto the single local
        /// player forever, so in co-op the boss only ever attacks the host. On each burst EDGE (trigger not yet held; the
        /// carrier calls ActivateShooting every jump frame but only the edge call starts a burst) rotate the boss's
        /// AiAgent.target to the next attackable player — host + client ghosts via GameManager.Players, minus downed /
        /// out-of-arena players (same rules as the Cousin arm group throw, reusing its helpers). Ghost hits flow through
        /// the existing enemy host-damage authority to the owning client. Fail-open: any resolution failure leaves the
        /// native target (the host player) untouched. Regular enemy pikes (no registered boss aboard) are ignored.</summary>
        public static void OnHostBossPikeActivateShooting(object carrier)
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Host || carrier == null) return;
                if (!TryGetRegisteredBossOnCarrier(carrier, out object bossNpc)) return; // regular enemy pike
                // Rotate only on the burst edge — mid-burst calls must not re-aim (native no-ops them too).
                var weapon = BossReflect.GetMember(bossNpc, "weapon");
                if (weapon != null && BossReflect.GetMember(weapon, "bIsTriggerActive") is bool held && held) return;
                var units = SULFURTogether.Patches.CousinArmPatches.GatherPlayerUnits();
                if (units.Count == 0) return;
                bool filter = false, gated = false; HashSet<string>? members = null;
                try
                {
                    filter = Plugin.Cfg.ExcludeOutOfRoomPlayersFromBossAttacks.Value;
                    if (filter) gated = ArenaLockdownManager.TryGetActiveArenaInRoom(out members);
                }
                catch { }
                object? pick = null; int n = units.Count;
                for (int i = 0; i < n; i++)
                {
                    int idx = (_desertAimRotation + 1 + i) % n;
                    var u = units[idx];
                    if (u == null || (u is UnityEngine.Object uo && uo == null)) continue;
                    if (filter && !SULFURTogether.Patches.CousinArmPatches.IsTargetAttackable(u, gated, members)) continue;
                    pick = u; _desertAimRotation = idx; break;
                }
                if (pick == null) return; // everyone filtered out — leave the native target
                var aiAgent = BossReflect.GetMember(bossNpc, "AiAgent") ?? BossReflect.GetMember(bossNpc, "aiAgent");
                var tf = aiAgent?.GetType().GetField("target", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (aiAgent == null || tf == null) return;
                tf.SetValue(aiAgent, pick);
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (now >= _desertAimLogNext)
                {
                    _desertAimLogNext = now + 1f;
                    Plugin.Log.Info($"[BossTargetRotate] pike burst aimed at {((pick as UnityEngine.Component)?.name ?? pick.ToString())} (slot {_desertAimRotation + 1}/{n})");
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossTargetRotate] OnHostBossPikeActivateShooting failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>Is a registered local-intro boss (Desert) riding this pike carrier? Root-compares each attached unit
        /// against the registry; also returns the encounter key + boss type. Regular enemy pikes return false. Never throws.</summary>
        private static bool TryGetRegisteredBossOnCarrier(object carrier, out object bossNpc)
            => TryGetRegisteredBossOnCarrier(carrier, out bossNpc, out _, out _);

        private static bool TryGetRegisteredBossOnCarrier(object carrier, out object bossNpc, out string key, out string bossType)
        {
            bossNpc = null!; key = ""; bossType = "";
            try
            {
                var f = carrier.GetType().GetField("attachedUnits", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (!(f?.GetValue(carrier) is System.Collections.IList list) || list.Count == 0) return false;
                foreach (var u in list)
                {
                    if (u == null) continue;
                    var root = (u as UnityEngine.Component)?.transform.root;
                    if (root == null) continue;
                    lock (_lock)
                    {
                        foreach (var kv in _registry)
                        {
                            var e = kv.Value;
                            if (e.Adapter == null || e.Component == null) continue;
                            try { if (!e.Adapter.RunsLocalIntroPresentation(e.Component)) continue; } catch { continue; }
                            var hu = e.Adapter.GetHealthUnit(e.Component) as UnityEngine.Component;
                            if (hu != null && hu.transform.root == root)
                            {
                                bossNpc = u; key = kv.Key; bossType = e.Component.GetType().Name;
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        // ============================================================ F4-P1JMP: boss pike jump sync (host-authoritative)

        private static int _pikeJumpSeq;

        /// <summary>HOST (LD-Sandstorm / F4-P1JMP): the boss pike just started a native jump (DesertPikeCarrier.JumpTowards
        /// postfix). In co-op each end natively rolls its own jump timing/points, so the boss pops out of the sand at
        /// different times and places on every end (Log314: client pike puppet snapping 53% of frames fighting the local
        /// sim). Broadcast the jump's full inputs; the client replays the exact native arc. Regular pikes are ignored.</summary>
        public static void OnHostBossPikeJumpStarted(object carrier)
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Host || carrier == null) return;
                // Boss pike → plain "PikeJump" (client replays on its own spawnedBossPike). F4-ADDS: an ENEMY (saddled)
                // pike → "PikeJump:<hostIdx>" (client replays on the RT3-mirrored pike bound to that host SpawnIndex) —
                // snapshot-driving these pikes teleport-storms the client (Log346: flicker + physics freeze), so they get
                // the same native jump replay as the boss pike.
                string eventName = "PikeJump";
                if (!TryGetRegisteredBossOnCarrier(carrier, out _, out string key, out string bossType))
                {
                    if (!TryGetDesertEnemyPikeJumpEvent(carrier, out eventName, out key, out bossType)) return;
                }
                // JumpTowards already ran: read the assigned jump fields off the carrier.
                Vector3 start = BossReflect.GetMember(carrier, "startPos") is Vector3 s ? s : Vector3.zero;
                Vector3 target = BossReflect.GetMember(carrier, "posToJumpTowards") is Vector3 t ? t : Vector3.zero;
                Vector3 final = BossReflect.GetMember(carrier, "finalTarget") is Vector3 ft ? ft : target;
                float air = BossReflect.GetMember(carrier, "jumpAirTimer") is float a ? a : 1f;
                float height = BossReflect.GetMember(carrier, "jumpHeight") is float h ? h : 1f;
                float spawnPct = BossReflect.GetMember(carrier, "jumpSpawnPercentage") is float sp ? sp : 0.5f;
                // PK-1: FindPositionToJumpTo (deciding end only) armed these before calling JumpTowards; the replay has to
                // carry them or the client's riders never dismount.
                bool jumpOff = BossReflect.GetMember(carrier, "shouldJumpOff") is bool sj && sj;
                bool inverted = BossReflect.GetMember(carrier, "inverted") is bool iv && iv;
                int seq; lock (_lock) { seq = ++_pikeJumpSeq; }
                NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent
                {
                    EncounterKey = key, BossType = bossType, EventName = eventName,
                    HasPos = true, Position = target, Seq = seq,
                    HasJump = true, JumpStart = start, JumpAirTimer = air, JumpHeight = height,
                    JumpDepth = target.y - final.y, JumpSpawnPct = spawnPct,
                    JumpShouldJumpOff = jumpOff, JumpInverted = inverted,
                });
                if (LogOn) Plugin.Log.Info($"[PikeJumpSync] host broadcast {eventName} seq={seq} start={start:F1} target={target:F1}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[PikeJumpSync] OnHostBossPikeJumpStarted failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST (F4-ADDS, widened by PK-1): is this carrier a saddled Desert pike with a host SpawnIndex? Yields
        /// the addressed event name ("PikeJump:&lt;hostIdx&gt;") plus the owning Desert encounter WHEN there is one. The pike
        /// unit is the carrier's `owner` Unit; identity = its UnitIdentifier starts with "HellshrewPike" (2/3/4-seat).
        /// <para>PK-1: the encounter is now optional. The same carrier type also drives the desert level's own ambush pikes
        /// (isLevelSpawning), which surface far from any boss arena — requiring a started boss meant those never got a jump
        /// event, so each end ran its own arc off its own player and the riders' positions diverged by the whole map. The
        /// addressed event needs nothing from the encounter (the client resolves the pike by SpawnIndex), so a level pike
        /// simply broadcasts with an empty key.</para></summary>
        private static bool TryGetDesertEnemyPikeJumpEvent(object carrier, out string eventName, out string key, out string bossType)
        {
            eventName = ""; key = ""; bossType = "";
            var owner = BossReflect.GetMember(carrier, "owner");
            if (!(owner is UnityEngine.Object ou) || ou == null) return false;
            string uid = BossReflect.ReadUnitId(owner) ?? "";
            if (!uid.StartsWith("HellshrewPike", StringComparison.Ordinal)) return false;
            int hostIdx = NetGameplayProbeManager.GetSpawnIndexForObject(owner);
            if (hostIdx <= 0) return false;
            // Owning encounter = the registered, started Desert boss (there is at most one) — absent for a level pike.
            object? boss = null;
            lock (_lock)
            {
                foreach (var kv in _registry)
                {
                    var e = kv.Value;
                    if (!(e.Adapter is BossFightHelperAdapter a) || e.Component == null) continue;
                    try { if (a.RunsLocalIntroPresentation(e.Component) && SafeStarted(a, e.Component)) { boss = e.Component; break; } }
                    catch { }
                }
            }
            if (boss == null || !TryGetEncounterKeyForBoss(boss, out key, out bossType)) { key = ""; bossType = ""; }
            eventName = "PikeJump:" + hostIdx;
            return true;
        }

        /// <summary>PK-1: drop a pike's player trigger when the entering collider belongs to one of the host's remote-player
        /// ghosts. <c>DesertPikeCarrier.OnTriggerEnter</c> accepts any Unit with <c>isPlayer</c>, and a ghost qualifies — but
        /// the coroutine it starts opens with <c>player.GetComponentInChildren&lt;ExtendedCameraController&gt;().gameObject
        /// .transform</c> (it needs the look direction to pick a landing spot), and a headless ghost has no camera rig. The
        /// NRE kills the coroutine AFTER <c>isTriggeredByPlayer</c> was already latched true, so that pike never ambushes
        /// anyone again for the rest of the level — and its riders stay permanently vulnerable.
        /// <para>Consequence, stated plainly: a level pike is armed by the HOST player only. A client walking past one alone
        /// gets no ambush (the pike stays buried on every end, which is at least consistent). Arming it from a remote player
        /// would mean feeding the native search a look direction the ghost does not carry — a separate change.</para></summary>
        public static bool ShouldBlockPikeTriggerFromGhost(UnityEngine.Collider? other)
        {
            try { return RemotePlayerRegistryManager.IsGhostCollider(other); }
            catch { return false; }
        }

        /// <summary>CLIENT (LD-Sandstorm / F4-P1JMP): block the local sim's own boss-pike jumps — the host's replayed jumps
        /// (via the reentry guard) are the only ones allowed. Regular pikes and everything off-client pass through.</summary>
        public static bool ShouldBlockClientBossPikeJump(object carrier) => ShouldBlockClientBossPikeJump(carrier, null);

        public static bool ShouldBlockClientBossPikeJump(object carrier, Vector3? localTarget)
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Client || carrier == null) return false;
                if (InReentry) return false; // host-driven replay — allow
                // F4-PIKELEFTOVER: block by pike IDENTITY (is this the boss's spawnedBossPike?), not by "the boss is currently
                // aboard" — after the phase-1 dismount the boss detaches, so the boss-aboard test failed and the client's local
                // perimeter jumped the RIDERLESS boss pike on its own (Log329: pike kept diving/visible while the host parked
                // it underground). Now the boss pike is fully host-authoritative in every phase: it only moves via the host's
                // replayed PikeJump events (phase 1, the dismount, the phase-4 re-mount); with no host jumps in the middle
                // phases it stays parked underground/invisible like the host. Enemy (saddled) pikes are not matched → unaffected.
                if (!IsRegisteredBossPikeCarrier(carrier))
                {
                    // F4-ADDS: an RT3-MIRRORED enemy pike's local jumps (e.g. the OnTriggerEnter pounce) are blocked too —
                    // mirrors move only via the host's addressed "PikeJump:<hostIdx>" replays.
                    // PK-1: the desert level's own ambush pikes are level entities, not RT3 mirrors, so they fell through
                    // here and pounced on the client's own player — the divergence that threw clients off the map. Any pike
                    // the client has BOUND to a host SpawnIndex is host-driven. Deliberately fail-open on unbound pikes: an
                    // unbound one receives no addressed replay, and blocking it would leave it buried for the whole level.
                    var owner = BossReflect.GetMember(carrier, "owner");
                    if (owner == null) return false;
                    if (!NetGameplayProbeManager.IsRuntimeMirroredEntity(owner)
                        && !NetGameplayProbeManager.IsHostBoundEntity(owner)) return false;
                    // PK-2: blocking alone disarmed the ambush entirely when the CLIENT is the one who walked into the pike
                    // (Log487: 5 blocked local jumps, 0 host broadcasts — the host's ghost trigger is skipped because a
                    // ghost has no camera rig). The blocked call already carries the landing point this client's native
                    // search picked, so relay it: the host validates it and runs the real jump, and everyone replays that.
                    TrySendClientPikeJumpRequest(carrier, owner, localTarget);
                    if (LogOn) Plugin.Log.Info("[PikeJumpSync] client blocked local host-bound pike jump (host-authoritative)");
                    return true;
                }
                if (LogOn) Plugin.Log.Info("[PikeJumpSync] client blocked local boss-pike jump (host-authoritative)");
                return true;
            }
            catch { return false; }
        }

        // ================================================================= PK-4: an airborne pike may not shove the client

        private sealed class PikePlayerCollisionIgnore
        {
            public readonly List<Collider> PikeColliders   = new List<Collider>();
            public readonly List<Collider> PlayerColliders = new List<Collider>();
        }

        private static readonly Dictionary<int, PikePlayerCollisionIgnore> _pikeCollisionIgnores = new Dictionary<int, PikePlayerCollisionIgnore>();
        private static readonly List<Collider> _localPlayerColliderScratch = new List<Collider>();
        private static readonly List<Collider> _pikeColliderScratch = new List<Collider>();
        internal static int PikeCollisionIgnoresApplied;

        /// <summary>CLIENT (PK-4): while a pike is in the air, stop its flight capsule from colliding with the LOCAL player.
        /// <para>The reported "client gets thrown out of the map" is this contact. Log489 caught it three times, every one
        /// during the pike's DESCENT, and two of them with the player standing 2-3 m from the pike's landing point — which
        /// is where the ambush aims by design, so with PK-2 relaying a client-computed landing point the pike now comes down
        /// next to the client every time. In single-player the identical contact merely blocks or pushes the player
        /// (user-tested), so this is not vanilla behaviour: the difference is that on a client the pike runs as a PUPPET
        /// (forced `isKinematic`, `StopOnCurrentPosition`, RichAI/RVO/BT off — bypassing the vanilla `physicsEnabledTarget`
        /// state machine that owns those fields), and something in that state turns PhysX's depenetration of a descending
        /// kinematic capsule into a launch instead of a shove. Which part of it is still unidentified — frame-time spikes,
        /// a rigidbody-state difference and our own velocity writes were each checked and ruled out — so this fixes the
        /// interaction rather than that unknown: the pike simply stops being able to push the local player.</para>
        /// <para>Deliberately client-only and pike-only. The host and single-player keep the vanilla air wall; a client
        /// loses it (it can walk through an airborne pike) and in exchange cannot be launched out of the world by one.
        /// Nothing else about the pike changes — bullets still hit it (IgnoreCollision does not affect raycasts), riders
        /// still dismount, and the arc is untouched.</para></summary>
        public static void UpdatePikePlayerCollisionGuard(object carrier)
        {
            try
            {
                if (!Enabled || carrier == null) return;
                if (!(carrier is Component carrierComponent) || carrierComponent == null) return;

                int id = carrierComponent.GetInstanceID();
                bool wantIgnore = NetGameplaySyncBridge.BossMode == NetMode.Client
                               && BossReflect.GetMember(carrier, "isJumping") is bool jumping && jumping;

                if (wantIgnore)
                {
                    if (!_pikeCollisionIgnores.TryGetValue(id, out var entry))
                    {
                        // First frame of this flight: work out both collider sets once.
                        // PK-4b: cover EVERY solid collider on the pike, not just the carrier's `capsuleCollider` field.
                        // Ignoring that one alone visibly changed what the player runs into but did not remove it (user:
                        // "it isn't a wall any more, it's a capsule shape"), i.e. the pike carries more than one solid
                        // collider — its Unit `mainCollider` among them. Rather than keep guessing which, take them all;
                        // the intent is simply that an airborne pike cannot push the local player.
                        CollectPikeColliders(carrierComponent, carrier, _pikeColliderScratch);
                        CollectLocalPlayerColliders(_localPlayerColliderScratch);
                        if (_pikeColliderScratch.Count == 0 || _localPlayerColliderScratch.Count == 0) return;

                        entry = new PikePlayerCollisionIgnore();
                        entry.PikeColliders.AddRange(_pikeColliderScratch);
                        entry.PlayerColliders.AddRange(_localPlayerColliderScratch);
                        _pikeCollisionIgnores[id] = entry;
                        PikeCollisionIgnoresApplied++;
                        if (LogOn)
                            Plugin.Log.Info($"[PikeCollision] client ignoring pike↔player collision for this flight — "
                                          + $"pike[{DescribeColliders(entry.PikeColliders)}] player[{DescribeColliders(entry.PlayerColliders)}]");
                    }

                    // Re-assert every frame: Unity drops an ignore pair when either collider is disabled and re-enabled,
                    // and the pike toggles colliders during the arc (the flight capsule goes on at JumpTowards, riders
                    // dismount mid-air). Cheap for a handful of pairs and idempotent.
                    ApplyPikeIgnores(entry, true);
                    return;
                }

                // Flight over (or we are no longer a client): give the collision back. Null-safe — colliders can be gone
                // by now (death, respawn, level change) and Unity throws on a null argument.
                if (!_pikeCollisionIgnores.TryGetValue(id, out var active)) return;
                _pikeCollisionIgnores.Remove(id);
                ApplyPikeIgnores(active, false);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[PikeCollision] UpdatePikePlayerCollisionGuard failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static void ApplyPikeIgnores(PikePlayerCollisionIgnore entry, bool ignore)
        {
            foreach (var pikeCollider in entry.PikeColliders)
            {
                if (pikeCollider == null) continue;
                foreach (var playerCollider in entry.PlayerColliders)
                {
                    if (playerCollider == null) continue;
                    try { Physics.IgnoreCollision(pikeCollider, playerCollider, ignore); } catch { }
                }
            }
        }

        private static string DescribeColliders(List<Collider> colliders)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < colliders.Count; i++)
            {
                var c = colliders[i];
                if (c == null) continue;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(c.GetType().Name).Append(':').Append(c.name);
            }
            return sb.Length == 0 ? "none" : sb.ToString();
        }

        /// <summary>PK-4b/4c: every solid (non-trigger) collider belonging to the pike — the carrier's flight capsule, the
        /// pike Unit's own body collider, and the riders currently sitting on the mount points. Triggers are left alone:
        /// they push nothing, and the ambush trigger itself must keep working.
        /// <para>PK-4c: collecting from the carrier alone was not enough. Log492 listed only rider colliders plus the
        /// flight capsule — the pike Unit's own capsule never appeared, because the carrier component sits on a CHILD and
        /// `GetComponentsInChildren` cannot see a collider on its parent. That leftover is what the player still ran into.
        /// Start from the carrier's `owner` Unit (the pike itself) so the whole object is covered, and never from
        /// `transform.root`: units are parented under GameManager's shared unitRoot, so a root-level sweep would pull in
        /// every enemy in the level.</para></summary>
        private static void CollectPikeColliders(Component carrierComponent, object carrier, List<Collider> into)
        {
            into.Clear();
            AddSolidColliders(carrierComponent, into);
            if (BossReflect.GetMember(carrier, "owner") is Component ownerComponent && ownerComponent != null)
                AddSolidColliders(ownerComponent, into);
        }

        private static void AddSolidColliders(Component from, List<Collider> into)
        {
            foreach (var c in from.GetComponentsInChildren<Collider>(true))
            {
                if (c == null || c.isTrigger) continue;
                if (!into.Contains(c)) into.Add(c);
            }
        }

        /// <summary>The local player's solid colliders — the unit's own <c>mainCollider</c> plus whatever sits on its
        /// Rigidbody's GameObject (the body that PhysX would actually eject). Hitbox children are intentionally left out:
        /// they are not what a depenetration pushes.</summary>
        private static void CollectLocalPlayerColliders(List<Collider> into)
        {
            into.Clear();
            object? playerUnit = BossDamageReflect.ResolveHostPlayerUnit();
            if (!(playerUnit is Component playerComponent) || playerComponent == null) return;

            if (BossReflect.GetMember(playerUnit, "mainCollider") is Collider main && main != null) into.Add(main);
            if (BossReflect.GetMember(playerUnit, "Rigidbody") is Rigidbody body && body != null)
            {
                foreach (var c in body.GetComponents<Collider>())
                    if (c != null && !into.Contains(c)) into.Add(c);
            }
            if (into.Count == 0)
            {
                var fallback = playerComponent.GetComponent<Collider>();
                if (fallback != null) into.Add(fallback);
            }
        }

        // ============================================================================ PK-2: client-triggered pike ambush

        private static readonly Dictionary<int, float> _lastPikeJumpAcceptAt = new Dictionary<int, float>();
        private const float PikeJumpRequestCooldownSeconds = 2f;
        private const float PikeJumpMaxTargetDistance = 60f;   // sanity bound: the native search offsets are ~10 m

        /// <summary>CLIENT (PK-2): relay the landing point our own native search just picked to the host. Only for pikes the
        /// host owns (already checked by the caller); silently does nothing without a resolvable host SpawnIndex or target.</summary>
        private static void TrySendClientPikeJumpRequest(object carrier, object owner, Vector3? localTarget)
        {
            try
            {
                if (!localTarget.HasValue) return;
                Vector3 target = localTarget.Value;
                if (float.IsNaN(target.x) || float.IsNaN(target.y) || float.IsNaN(target.z)
                    || float.IsInfinity(target.x) || float.IsInfinity(target.y) || float.IsInfinity(target.z)) return;
                int hostIdx = NetGameplayProbeManager.GetSpawnIndexForObject(owner);
                if (hostIdx <= 0) return;
                if (!TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) { chap = ""; lvl = -1; }

                NetGameplaySyncBridge.SendClientPikeJump(new NetClientPikeJump
                {
                    ChapterName = chap, LevelIndex = lvl, HasSeed = hasSeed, Seed = seed,
                    HostSpawnIndex = hostIdx, Target = target,
                    Inverted      = BossReflect.GetMember(carrier, "inverted") is bool iv && iv,
                    ShouldJumpOff = BossReflect.GetMember(carrier, "shouldJumpOff") is bool sj && sj,
                });
                if (LogOn) Plugin.Log.Info($"[PikeJumpSync] client requested pike ambush hostIdx={hostIdx} target={target:F1}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[PikeJumpSync] TrySendClientPikeJumpRequest failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST (PK-2): a client asks for a pike ambush. Untrusted input — validate run, identity, state, geometry
        /// and rate before acting. On accept the host does exactly what the native trigger would have done (make the riders
        /// vulnerable, latch the trigger) and then runs the real <c>JumpTowards</c>, so the ordinary PK-1 postfix broadcasts
        /// the arc to every peer and the host's own world stays the single source of truth.</summary>
        public static void HandleClientPikeJumpRequest(NetClientPikeJump msg, string peerId)
        {
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Host) return;

                if (TryGetRunContext(out string chap, out int lvl, out _, out int seed))
                {
                    if (!string.Equals(chap, msg.ChapterName, StringComparison.Ordinal) || lvl != msg.LevelIndex
                        || (msg.HasSeed && seed != msg.Seed))
                    { if (LogOn) Plugin.Log.Info($"[PikeJumpSync] host rejected pike request from {peerId}: wrong run ({msg.ToCompact()})"); return; }
                }

                Vector3 target = msg.Target;
                if (float.IsNaN(target.x) || float.IsNaN(target.y) || float.IsNaN(target.z)
                    || float.IsInfinity(target.x) || float.IsInfinity(target.y) || float.IsInfinity(target.z))
                { Plugin.Log.Warn($"[PikeJumpSync] host rejected pike request from {peerId}: non-finite target"); return; }

                if (msg.HostSpawnIndex <= 0
                    || !NetGameplayProbeManager.TryGetRuntimeObjectForSpawnIndex(msg.HostSpawnIndex, out object? pike) || pike == null)
                { if (LogOn) Plugin.Log.Info($"[PikeJumpSync] host rejected pike request from {peerId}: hostIdx unresolved ({msg.ToCompact()})"); return; }

                // Identity: it must actually be a saddled pike, not any entity index the peer felt like naming.
                string uid = BossReflect.ReadUnitId(pike) ?? "";
                if (!uid.StartsWith("HellshrewPike", StringComparison.Ordinal))
                { Plugin.Log.Warn($"[PikeJumpSync] host rejected pike request from {peerId}: idx {msg.HostSpawnIndex} is {uid}, not a pike"); return; }

                if (!(pike is Component pikeC) || pikeC == null) return;
                object? carrier = FindPikeCarrier(pikeC);
                if (carrier == null) { if (LogOn) Plugin.Log.Info("[PikeJumpSync] host pike has no DesertPikeCarrier — request dropped"); return; }

                if (BossReflect.GetMember(carrier, "isJumping") is bool jumping && jumping)
                { if (LogOn) Plugin.Log.Info($"[PikeJumpSync] host ignored pike request from {peerId}: already jumping"); return; }

                float distance = Vector3.Distance(pikeC.transform.position, target);
                if (distance > PikeJumpMaxTargetDistance)
                { Plugin.Log.Warn($"[PikeJumpSync] host rejected pike request from {peerId}: target {distance:F0}m from the pike (max {PikeJumpMaxTargetDistance:F0})"); return; }

                float now = UnityEngine.Time.realtimeSinceStartup;
                if (_lastPikeJumpAcceptAt.TryGetValue(msg.HostSpawnIndex, out float last) && now - last < PikeJumpRequestCooldownSeconds)
                { if (LogOn) Plugin.Log.Info($"[PikeJumpSync] host ignored pike request from {peerId}: cooldown"); return; }
                _lastPikeJumpAcceptAt[msg.HostSpawnIndex] = now;

                // The native OnTriggerEnter does two things besides starting the search — reproduce them, or the host's
                // riders stay invulnerable (every client hit on them would be rejected) and its trigger never latches.
                ArmPikeRidersForAmbush(carrier);

                BossReflect.TrySetMember(carrier, "inverted", msg.Inverted);
                BossReflect.TrySetMember(carrier, "shouldJumpOff", msg.ShouldJumpOff);
                var jt = carrier.GetType().GetMethod("JumpTowards",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (jt == null) { Plugin.Log.Warn("[PikeJumpSync] JumpTowards not found on host carrier"); return; }
                jt.Invoke(carrier, new object?[] { target, null, null, null, null });
                Plugin.Log.Info($"[PikeJumpSync] host accepted pike ambush from {peerId} {msg.ToCompact()} dist={distance:F1}m");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[PikeJumpSync] HandleClientPikeJumpRequest failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>The DesertPikeCarrier on a pike Unit's GameObject (identified by its `attachedUnits` list).</summary>
        private static object? FindPikeCarrier(Component pikeC)
        {
            foreach (var comp in pikeC.GetComponents<Component>())
            {
                if (comp == null) continue;
                if (comp.GetType().GetField("attachedUnits",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic) != null)
                    return comp;
            }
            return null;
        }

        /// <summary>PK-2 (host): the rider-arming half of the native <c>OnTriggerEnter</c> — riders become vulnerable and the
        /// trigger latches so the carrier doesn't re-arm on the host's own next overlap. Idempotent.</summary>
        private static void ArmPikeRidersForAmbush(object carrier)
        {
            try
            {
                BossReflect.TrySetMember(carrier, "isTriggeredByPlayer", true);
                if (!(BossReflect.GetMember(carrier, "attachedUnits") is System.Collections.IEnumerable riders)) return;
                foreach (var rider in riders)
                {
                    if (!(rider is UnityEngine.Object ru) || ru == null) continue;
                    BossReflect.TryInvokeBool(rider, "SetInvulnerable", false, out _);
                    BossReflect.TryInvokeBool(rider, "SetHitboxesInvulnerable", false, out _);
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[PikeJumpSync] ArmPikeRidersForAmbush failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // ===================================================================== F4-MISSILE D1: firing-window sync

        /// <summary>Match a DesertMissileBase to a registered started boss's sniper/terminator base. Outputs the label
        /// ("Sniper"/"Terminator") + the owning boss component.</summary>
        private static bool TryGetBossMissileBase(object missileBase, out string label, out object? component)
        {
            label = ""; component = null;
            if (!(missileBase is UnityEngine.Object) || missileBase == null) return false;
            lock (_lock)
            {
                foreach (var kv in _registry)
                {
                    var e = kv.Value;
                    if (!(e.Adapter is BossFightHelperAdapter) || e.Component == null) continue;
                    try
                    {
                        if (!SafeStarted(e.Adapter, e.Component)) continue;
                        if (ReferenceEquals(BossReflect.GetMember(e.Component, "sniperBase"), missileBase)) { label = "Sniper"; component = e.Component; return true; }
                        if (ReferenceEquals(BossReflect.GetMember(e.Component, "terminatorBase"), missileBase)) { label = "Terminator"; component = e.Component; return true; }
                    }
                    catch { }
                }
            }
            return false;
        }

        /// <summary>CLIENT: block the base's own StartMissiles so the boss's homing missiles only fire when the host says
        /// to (host-authoritative windows) — the client's divergent phase logic otherwise fires in phases the host already
        /// left (Log332). Host-replayed starts pass via the reentry guard.</summary>
        public static bool ShouldBlockClientMissileStart(object missileBase)
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Client || missileBase == null) return false;
                if (InReentry) return false; // host-driven replay — allow
                if (!TryGetBossMissileBase(missileBase, out _, out _)) return false;
                if (LogOn) Plugin.Log.Info("[DesertMissile] client blocked local missile start (host-authoritative)");
                return true;
            }
            catch { return false; }
        }

        /// <summary>HOST: the boss started a missile base firing → broadcast so clients start the same base together.</summary>
        public static void OnHostMissileStart(object missileBase)
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Host || missileBase == null) return;
                if (!TryGetBossMissileBase(missileBase, out string label, out object? comp) || comp == null) return;
                if (!TryGetEncounterKeyForBoss(comp, out string key, out string bossType)) return;
                NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent { EncounterKey = key, BossType = bossType, EventName = "MissileStart:" + label });
                if (LogOn) Plugin.Log.Info($"[DesertMissile] host broadcast MissileStart:{label}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[DesertMissile] OnHostMissileStart failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST (F4-MISSILE D3): the boss initiated a full-screen barrage on a missile base. Broadcast it one
        /// frame later — the boss assigns <c>patternDirection</c> only AFTER InitiateFirePattern returns, so an immediate
        /// read would be stale. The client replays the identical native pattern (sets the direction + invokes the real
        /// InitiateFirePattern), which also natively pauses its homing stream for the barrage window (useFireLinePattern)
        /// and resumes it when the pattern completes — matching the host's beat.</summary>
        public static void OnHostMissilePatternInitiated(object missileBase)
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Host || missileBase == null) return;
                if (!TryGetBossMissileBase(missileBase, out string label, out object? comp) || comp == null) return;
                if (!(missileBase is UnityEngine.MonoBehaviour mb) || mb == null) return;
                if (!TryGetEncounterKeyForBoss(comp, out string key, out string bossType)) return;
                mb.StartCoroutine(BroadcastMissilePatternNextFrame(missileBase, label, key, bossType));
            }
            catch (Exception ex) { Plugin.Log.Warn($"[DesertMissile] OnHostMissilePatternInitiated failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static System.Collections.IEnumerator BroadcastMissilePatternNextFrame(object missileBase, string label, string key, string bossType)
        {
            yield return null; // let the boss finish assigning patternDirection
            Vector3 dir = BossReflect.GetMember(missileBase, "patternDirection") is Vector3 d ? d : Vector3.zero;
            NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent { EncounterKey = key, BossType = bossType, EventName = "MissilePattern:" + label, HasPos = true, Position = dir });
            Plugin.Log.Info($"[DesertMissile] host broadcast MissilePattern:{label} dir={dir:F2}");
        }

        // F4-MISSILE D3b: saved global RNG state across a reseeded FireLinePattern call (restored right after, so the
        // deterministic volley doesn't disturb unrelated randomness).
        private static UnityEngine.Random.State _savedRngState;
        private static bool _rngStateSaved;

        /// <summary>BOTH ends (F4-MISSILE D3b): a barrage volley is about to place its real rockets. Its safe lanes (the
        /// row/column gaps + the cross/row-or-column choice) are rolled with the GLOBAL RNG inside FireLinePattern, so each
        /// end diverged (Log338: same beat, different safe spots). Reseed the RNG with a seed both ends derive identically
        /// — the synced patternDirection (quantized) + the volley counter (lockstep native bookkeeping) — for the duration
        /// of this one call, then restore the previous RNG state. Only for a registered boss's base; fail-open.</summary>
        public static void OnMissileLinePatternPre(object missileBase)
        {
            try
            {
                if (!Enabled || missileBase == null || !TryGetBossMissileBase(missileBase, out string label, out _)) return;
                Vector3 dir = BossReflect.GetMember(missileBase, "patternDirection") is Vector3 d ? d : Vector3.zero;
                int counter = BossReflect.GetMember(missileBase, "patternFireCounter") is int c ? c : 0;
                int seed;
                unchecked
                {
                    seed = 17;
                    seed = seed * 31 + Mathf.RoundToInt(dir.x * 1000f);
                    seed = seed * 31 + Mathf.RoundToInt(dir.z * 1000f);
                    seed = seed * 31 + counter;
                    seed = seed * 31 + (label.Length > 0 ? label[0] : 0);
                }
                _savedRngState = UnityEngine.Random.state;
                _rngStateSaved = true;
                UnityEngine.Random.InitState(seed);
                if (LogOn) Plugin.Log.Info($"[DesertMissile] barrage volley reseeded base={label} seed={seed} (dir={dir:F2} counter={counter})");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[DesertMissile] OnMissileLinePatternPre failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>Restore the RNG state saved by <see cref="OnMissileLinePatternPre"/> (no-op if it didn't reseed).</summary>
        public static void OnMissileLinePatternPost()
        {
            if (!_rngStateSaved) return;
            _rngStateSaved = false;
            try { UnityEngine.Random.state = _savedRngState; } catch { }
        }

        /// <summary>HOST: the boss stopped a missile base → broadcast so clients stop the same base (no late-phase firing).</summary>
        public static void OnHostMissileStop(object missileBase)
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Host || missileBase == null) return;
                if (!TryGetBossMissileBase(missileBase, out string label, out object? comp) || comp == null) return;
                if (!TryGetEncounterKeyForBoss(comp, out string key, out string bossType)) return;
                NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent { EncounterKey = key, BossType = bossType, EventName = "MissileStop:" + label });
                if (LogOn) Plugin.Log.Info($"[DesertMissile] host broadcast MissileStop:{label}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[DesertMissile] OnHostMissileStop failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT: mirror a host missile event onto the matching local base — Start/Stop of the homing window
        /// (D1; Start runs under the reentry guard so the block prefix lets it through) and the full-screen barrage (D3:
        /// set the host's patternDirection + invoke the real InitiateFirePattern, so the native pattern machinery replays
        /// locally — sprites, line rockets, and the built-in homing pause for the barrage window). Never throws.</summary>
        private static void ApplyClientMissileWindow(NetBossDiscreteEvent msg, object component)
        {
            try
            {
                string eventName = msg.EventName ?? "";
                string label = eventName.Substring(eventName.IndexOf(':') + 1);
                string field = string.Equals(label, "Sniper", StringComparison.Ordinal) ? "sniperBase" : "terminatorBase";
                var mb = BossReflect.GetMember(component, field);
                if (!(mb is UnityEngine.Object mo) || mo == null) { if (LogOn) Plugin.Log.Info($"[DesertMissile] client has no {field} to apply {eventName}"); return; }
                if (eventName.StartsWith("MissileStart:", StringComparison.Ordinal))
                {
                    var m = mb.GetType().GetMethod("StartMissiles", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (m == null) return;
                    BeginApply();
                    try { m.Invoke(mb, new object[] { 3f }); }
                    finally { EndApply(); }
                }
                else if (eventName.StartsWith("MissilePattern:", StringComparison.Ordinal) && msg.HasPos)
                {
                    var dirField = mb.GetType().GetField("patternDirection", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    dirField?.SetValue(mb, msg.Position);
                    var m = mb.GetType().GetMethod("InitiateFirePattern", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (m == null) return;
                    BeginApply();
                    try { m.Invoke(mb, null); }
                    finally { EndApply(); }
                }
                else
                {
                    var m = mb.GetType().GetMethod("StopRockets", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (m == null) return;
                    // StopRockets(bool clearObjects = false)
                    var ps = m.GetParameters();
                    m.Invoke(mb, ps.Length == 0 ? null : new object[] { false });
                }
                if (LogOn) Plugin.Log.Info($"[DesertMissile] client applied {eventName}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[DesertMissile] ApplyClientMissileWindow failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // -------------------------------------------------- F4-MISSILE D2: ghost visual missiles (homing multiplayer)

        /// <summary>BOTH ends (F4-MISSILE D2): a boss missile base fired a real homing missile at the local player. If it
        /// belongs to a registered, started Desert boss, add a visual-only twin chasing each remote player's proxy so every
        /// end sees every player hunted (<see cref="DesertGhostMissiles"/>). Resolves under the lock, spawns outside it.</summary>
        public static void OnMissileRealRocketFired(object missileBase)
        {
            try
            {
                if (!Enabled || missileBase == null) return;
                bool owned = false;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Adapter is BossFightHelperAdapter a) || e.Component == null) continue;
                        try
                        {
                            if (!SafeStarted(a, e.Component)) continue;
                            if (ReferenceEquals(BossReflect.GetMember(e.Component, "sniperBase"), missileBase) || ReferenceEquals(BossReflect.GetMember(e.Component, "terminatorBase"), missileBase)) { owned = true; break; }
                        }
                        catch { }
                    }
                }
                if (owned && missileBase is Component mb) DesertGhostMissiles.SpawnForRemotePlayers(mb);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[DesertMissile] OnMissileRealRocketFired failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT (F4-ADDS): a Desert ENEMY pike was just RT3-mirrored. Reproduce the native "attached carrier"
        /// state the host pike lives in (AttachUnit / GetPikeEnemyAsync): physics OFF (the replayed JumpTowards drives the
        /// transform kinematically — a live rigidbody being dragged through terrain depenetration-explodes: Log347 client
        /// flung to the map edge + physics freeze), movement OFF, and <c>isLevelSpawning=false</c> so OnTriggerEnter's
        /// local "pounce at the touching player" path never fires. Fail-open; no-op for non-pike mirrors.</summary>
        public static void OnRuntimeMirrorSpawned(object unit)
        {
            try
            {
                if (unit == null || NetGameplaySyncBridge.BossMode != NetMode.Client) return;
                string uid = BossReflect.ReadUnitId(unit) ?? "";
                if (!uid.StartsWith("HellshrewPike", StringComparison.Ordinal)) return;
                if (!(unit is Component uc) || uc == null) return;
                if (_pikeCarrierType == null) _pikeCarrierType = HarmonyLib.AccessTools.TypeByName("PerfectRandom.Sulfur.Gameplay.DesertPikeCarrier");
                var carrier = _pikeCarrierType != null ? uc.GetComponent(_pikeCarrierType) : null;
                if (carrier == null) return;
                try { carrier.GetType().GetField("isLevelSpawning", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.SetValue(carrier, false); } catch { }
                BossReflect.TryInvokeBool(unit, "SetPhysicsEnabled", false, out _);
                // Mirror AttachUnit's movement disable (carrier's own helper handles agent/navmesh specifics).
                try
                {
                    var sm = carrier.GetType().GetMethod("SetMovement", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    sm?.Invoke(carrier, new object?[] { unit, true });
                }
                catch { }
                if (LogOn) Plugin.Log.Info($"[DesertAdds] mirrored enemy pike tamed (physics/movement off, trigger-pounce off) unit={uid}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[DesertAdds] OnRuntimeMirrorSpawned failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT (F4-ADDS): block the perimeter's local pike jump machinery. UpdateJumping TELEPORTS an eligible
        /// pike to a locally-rolled jump point before calling JumpTowards — only the latter was blocked (F4-P1JMP), so the
        /// client boss pike (+ mounted boss) kept getting teleported to points where the HOST has minion pikes (Log344/345
        /// "the boss stands on a minion pike"). On the client every pike is host-driven, so the whole method is skipped.
        /// Fail-open (host / solo / no session run it natively).</summary>
        public static bool ShouldBlockClientPerimeterJumping()
        {
            try { return Enabled && NetGameplaySyncBridge.BossMode == NetMode.Client; }
            catch { return false; }
        }

        /// <summary>Is <paramref name="carrier"/> a registered started boss's own pike (its <c>spawnedBossPike</c> carrier)?
        /// Identity match, so it holds whether or not the boss is currently mounted — unlike TryGetRegisteredBossOnCarrier
        /// (which needs the boss aboard). Used to keep the boss pike host-authoritative even while riderless.</summary>
        private static bool IsRegisteredBossPikeCarrier(object carrier)
        {
            if (!(carrier is UnityEngine.Object) || carrier == null) return false;
            lock (_lock)
            {
                foreach (var kv in _registry)
                {
                    var e = kv.Value;
                    if (!(e.Adapter is BossFightHelperAdapter) || e.Component == null) continue;
                    try
                    {
                        if (!SafeStarted(e.Adapter, e.Component)) continue;
                        if (!(BossReflect.GetMember(e.Component, "spawnedBossPike") is Component pikeComp) || pikeComp == null) continue;
                        if (_pikeCarrierType == null) _pikeCarrierType = HarmonyLib.AccessTools.TypeByName("PerfectRandom.Sulfur.Gameplay.DesertPikeCarrier");
                        var bossCarrier = _pikeCarrierType != null ? pikeComp.GetComponent(_pikeCarrierType) : null;
                        if (bossCarrier != null && (ReferenceEquals(bossCarrier, carrier)
                            || (bossCarrier is Component bc && carrier is Component cc && ReferenceEquals(bc.gameObject, cc.gameObject)))) return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        /// <summary>CLIENT: replay the host's boss-pike jump — snap the pike to the host's start position, then invoke the
        /// real JumpTowards with the host's parameters so the native UpdateJump runs the identical arc locally (animator,
        /// digging effects, renderer/burrow toggles and the boss body's show/hide all fire natively at the same time and
        /// place as on the host).</summary>
        private static void ApplyClientBossPikeJump(NetBossDiscreteEvent msg, object? component)
        {
            try
            {
                // F4-ADDS: an addressed "PikeJump:<hostIdx>" targets a saddled pike — resolve the unit bound to that host
                // SpawnIndex. A plain "PikeJump" targets the client's own boss pike (needs the local encounter).
                object? pike;
                string name = msg.EventName ?? "PikeJump";
                int sep = name.IndexOf(':');
                if (sep >= 0 && int.TryParse(name.Substring(sep + 1), out int hostIdx))
                {
                    // PK-1: RT3 mirrors first (boss-arena adds), then the general binding map — a desert LEVEL pike is an
                    // ordinary level entity and is never in the RT3 map.
                    if ((!NetGameplayProbeManager.TryGetMirroredRuntimeObject(hostIdx, out pike) || pike == null)
                        && (!NetGameplayProbeManager.TryGetHostBoundRuntimeObject(hostIdx, out pike) || pike == null))
                    { if (LogOn) Plugin.Log.Info($"[PikeJumpSync] no bound pike for hostIdx={hostIdx} — jump skipped"); return; }
                }
                else if (component == null) { if (LogOn) Plugin.Log.Info("[PikeJumpSync] unaddressed PikeJump with no local encounter — skipped"); return; }
                else pike = BossReflect.GetMember(component, "spawnedBossPike");
                if (!(pike is Component pikeC) || pikeC == null) { if (LogOn) Plugin.Log.Info("[PikeJumpSync] client has no spawnedBossPike yet — jump skipped"); return; }
                object? carrier = null;
                foreach (var comp in pikeC.GetComponents<Component>())
                {
                    if (comp == null) continue;
                    if (comp.GetType().GetField("attachedUnits", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic) != null) { carrier = comp; break; }
                }
                if (carrier == null) { if (LogOn) Plugin.Log.Info("[PikeJumpSync] client pike has no DesertPikeCarrier — jump skipped"); return; }
                // Snap the pike to the host's start so the arc is identical (first jump; later jumps already land there).
                var ownerT = ((Component)carrier).transform;
                var rb = (BossReflect.GetMember(pike, "Rigidbody") ?? BossReflect.GetMember(pike, "rigidbody")) as Rigidbody;
                if (rb != null) rb.position = msg.JumpStart;
                ownerT.position = msg.JumpStart;
                var jt = carrier.GetType().GetMethod("JumpTowards", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (jt == null) { Plugin.Log.Warn("[PikeJumpSync] JumpTowards not found on carrier"); return; }
                // PK-1: mirror the two flags the deciding end's FindPositionToJumpTo armed. `inverted` must be set BEFORE
                // the call (JumpTowards reads it to flip the carrier's x scale); `shouldJumpOff` is what makes the native
                // UpdateJump drop the riders at the arc's midpoint, which is the only way a client rider ever dismounts.
                BossReflect.TrySetMember(carrier, "inverted", msg.JumpInverted);
                BossReflect.TrySetMember(carrier, "shouldJumpOff", msg.JumpShouldJumpOff);
                // PK-7: a saddled pike's riders spawn invulnerable and only the native OnTriggerEnter clears that. On a
                // client that trigger never fires (PK-1: level pikes are armed by the host player), so without this every
                // client rider kept 9/9 invulnerable hitboxes for the rest of the level and the client's shots could not
                // land (round 665). The host's replay is the event that its own trigger fired — arm the riders here, the
                // same way the host does for a relayed request. Not for the boss pike: its rider is the boss body.
                if (sep >= 0) ArmPikeRidersForAmbush(carrier);
                jt.Invoke(carrier, new object?[] { msg.Position, msg.JumpAirTimer, msg.JumpHeight, msg.JumpDepth, msg.JumpSpawnPct });
                if (LogOn) Plugin.Log.Info($"[PikeJumpSync] client replayed {name} seq={msg.Seq} start={msg.JumpStart:F1} target={msg.Position:F1} jumpOff={msg.JumpShouldJumpOff} inv={msg.JumpInverted}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[PikeJumpSync] ApplyClientBossPikeJump failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static int _puppetExemptFrame = -1;
        private static bool _pikeExempt, _mountedExempt;

        /// <summary>CLIENT (F4-P1JMP): while the Desert fight is running, the boss pike's position is owned by the replayed
        /// native jumps — the generic transform puppet must not fight it (Log314: 53% of frames snapping). Frame-cached.</summary>
        public static bool IsDesertPikePuppetExempt()
        {
            RefreshDesertPuppetExemptions();
            return _pikeExempt;
        }

        /// <summary>CLIENT (F4-P1JMP): while the Desert boss BODY is welded to a pike mount (parent "CarrySpot*", the
        /// carrier zeroes its localPosition every frame), the mount owns its position — the snapshot drive fighting the
        /// weld caused the 132 m spikes. Off the mount (dismount reparents to unitRoot) the puppet resumes (Log290 model).</summary>
        public static bool IsDesertBossBodyPuppetExempt()
        {
            RefreshDesertPuppetExemptions();
            return _mountedExempt;
        }

        private static void RefreshDesertPuppetExemptions()
        {
            try
            {
                if (UnityEngine.Time.frameCount == _puppetExemptFrame) return;
                _puppetExemptFrame = UnityEngine.Time.frameCount;
                _pikeExempt = false; _mountedExempt = false;
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Client) return;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (e.Adapter == null || e.Component == null) continue;
                        try
                        {
                            if (!e.Adapter.RunsLocalIntroPresentation(e.Component) || !SafeStarted(e.Adapter, e.Component)) continue;
                            _pikeExempt = true; // fight running → replayed jumps own the pike
                            var npc = BossReflect.GetMember(e.Component, "bossNPC");
                            var parent = (npc as Component)?.transform.parent;
                            if (parent != null && parent.name.StartsWith("CarrySpot", StringComparison.Ordinal)) _mountedExempt = true;
                            return;
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private static float _desertVisProbeNext;

        /// <summary>LD-Sandstorm / F4 (pike-riding visibility probe): throttled dump of the Desert boss body's render +
        /// transform state on BOTH ends (called from DesertPikeCarrier.Update, so it runs every frame — hard-throttled to
        /// ~1.5 s). Diagnostic only; removed once the invisibility root cause is found.</summary>
        public static void ProbeDesertVisibility()
        {
            try
            {
                if (!Enabled || !LogOn) return;
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (now < _desertVisProbeNext) return;
                _desertVisProbeNext = now + 1.5f;
                NetMode mode = NetGameplaySyncBridge.BossMode;
                BossFightHelperAdapter? bfa = null; object? comp = null;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Adapter is BossFightHelperAdapter a) || e.Component == null) continue;
                        try { if (!a.RunsLocalIntroPresentation(e.Component) || !SafeStarted(a, e.Component)) continue; } catch { continue; }
                        bfa = a; comp = e.Component; break;
                    }
                }
                if (bfa != null && comp != null) bfa.LogDesertVisibility(comp, mode);
            }
            catch { }
        }


        /// <summary>LD-Sandstorm / F4 Stage 3 (phase-action / presentation sync): HOST — the Desert boss just mounted-off
        /// its pike. The native dismount is <c>pikeCarrier.onJump → OnBossJump</c> (sets the "JumpingOffPike" animator
        /// bool + detaches the body) and <c>onLand → OnBossLand</c> (clears the bool, then Interact/resume). On the client
        /// the boss is a passive puppet whose pike machinery is suppressed, so the dismount never runs and it stands
        /// frozen on the mount. Broadcast it as a discrete "BossJump"/"BossLand" event; the client replays just the
        /// visible animator state (its body's translation already follows the host via position snapshots). No-op
        /// off-host.</summary>
        public static void OnHostBossPikeDismount(object component, bool jumping)
        {
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Host || component == null) return;
                if (!TryGetEncounterKeyForBoss(component, out string key, out string bossType)) return;
                string ev = jumping ? "BossJump" : "BossLand";
                // Carry the boss body's world position so the client can bring its (locally mount-welded, non-position-
                // synced) boss down to the same spot. At OnBossLand the host body is already at the ground landing point.
                bool hasPos = false; UnityEngine.Vector3 pos = UnityEngine.Vector3.zero;
                try
                {
                    var adapter = ResolveAdapter(component);
                    if (adapter?.GetHealthUnit(component) is UnityEngine.Component bodyC && bodyC != null) { pos = bodyC.transform.position; hasPos = true; }
                }
                catch { }
                NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent { EncounterKey = key, BossType = bossType, EventName = ev, HasPos = hasPos, Position = pos });
                Plugin.Log.Info($"[BossPhaseAction] host broadcast {ev} key={key} pos={(hasPos ? pos.ToString("F1") : "?")}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossPhaseAction] OnHostBossPikeDismount failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>LD-Sandstorm / F4: true while a registered boss that runs a LOCAL intro presentation (Desert) is
        /// mid-intro on this client — the host start has been applied but the fight has not yet started (the intro
        /// animation chain is playing toward TriggerFight). The enemy-state apply loop uses this to keep the boss out of
        /// the generic puppet system for the duration of its intro, so the intro runs locally (visible body + cutscene);
        /// once TriggerFight fires (IsStarted), the puppet resumes and the boss is host-authoritative again.</summary>
        public static bool IsLocalIntroPresentationActive()
        {
            lock (_lock)
            {
                foreach (var kv in _registry)
                {
                    var e = kv.Value;
                    if (e.Adapter == null || e.Component == null) continue;
                    try
                    {
                        if (!e.Adapter.RunsLocalIntroPresentation(e.Component)) continue;
                        if (_appliedStart.Contains(kv.Key) && !SafeStarted(e.Adapter, e.Component))
                            return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        private static string SafeDescribe(IBossEncounterAdapter adapter, object component)
        {
            try { return adapter.DescribeForLog(component); } catch (Exception ex) { return $"describe-failed:{ex.GetType().Name}"; }
        }

        private static void TouchContinuation(ContinuationWindow window)
        {
            window.LastActivityAt = Time.realtimeSinceStartup;
            if (!window.StartObserved)
            {
                try
                {
                    if (window.Adapter.IsStarted(window.Component)) { window.StartObserved = true; window.StartObservedAt = Time.realtimeSinceStartup; }
                }
                catch { }
            }
        }

        // ---- context ----
        private static bool TryBuildContext(out BossEncounterContext ctx, out string runScope)
        {
            ctx = default; runScope = "";
            if (!NetRunStateBridge.TryGetLocalRunState(out var run) || !run.HasLevel) return false;
            ctx = new BossEncounterContext
            {
                ChapterName = run.ChapterName,
                LevelIndex = run.LevelIndex,
                HasSeed = run.HasLevelSeed,
                Seed = run.LevelSeed,
                GraphName = run.LevelGenerator ?? "",
                RunKey = $"{run.ChapterName}:{run.LevelIndex}:{(run.HasLevelSeed ? run.LevelSeed.ToString() : "?")}",
            };
            runScope = ctx.RunKey;
            return true;
        }

        private static IBossEncounterAdapter? ResolveAdapter(object component)
        {
            foreach (var a in _adapters)
            {
                try { if (a.CanHandle(component)) return a; } catch { }
            }
            return null;
        }

        /// <summary>Phase 5.4-E2: family-aware compact describe for the lifecycle probe (reuses the adapters).
        /// Returns null when no adapter handles the component (e.g. a BossPhase — the probe reads it generically).</summary>
        public static string? DescribeComponent(object component)
        {
            var a = ResolveAdapter(component);
            return a == null ? null : SafeDescribe(a, component);
        }

        /// <summary>Phase 5.4-E4: resolve the owning Boss encounter key for a boss MonoBehaviour (the spawn manifest
        /// uses this to attribute a runtime-spawned add to its encounter). Registers the encounter as a side effect.
        /// Returns false if the component is not a known Boss or there is no current run state.</summary>
        public static bool TryGetEncounterKeyForBoss(object bossComponent, out string key, out string bossType)
        {
            key = ""; bossType = "";
            try
            {
                if (!Enabled || bossComponent == null) return false;
                var adapter = ResolveAdapter(bossComponent);
                if (adapter == null) return false;
                if (!TryBuildContext(out var ctx, out var runScope)) return false;
                OnLevelChanged(runScope);
                var id = adapter.BuildEncounterId(bossComponent, in ctx);
                key = id.Key;
                bossType = bossComponent.GetType().Name;
                Register(key, adapter, bossComponent);
                return true;
            }
            catch { return false; }
        }

        /// <summary>TB-D (root fix): a <see cref="IBossEncounterAdapter.BroadcastsBossOwnDialog"/> boss (Terrorbaum) opens
        /// its opening dialog via <c>Npc.Interact</c> BEFORE its fight starts, but the encounter is only registered at
        /// <c>TriggerFight</c> (too late for the pre-fight dialog sync). Resolve + register it early: from the boss dialog
        /// NPC walk its transform hierarchy for the owning helper (cheap); with no NPC handle (host reacting to a client
        /// "open" request) scene-scan for the single active such boss. Registers via <see cref="TryGetEncounterKeyForBoss"/>.
        /// Fail-open (false) — nothing worse than the un-synced status quo.</summary>
        private static bool TryResolveAndRegisterBossOwnDialog(object? npc, out string key, out IBossEncounterAdapter adapter, out object component)
        {
            key = ""; adapter = null!; component = null!;
            try
            {
                object? found = null; IBossEncounterAdapter? foundA = null;
                System.Collections.Generic.IEnumerable<MonoBehaviour> candidates;
                if (npc is Component npcComp && npcComp != null)
                    candidates = npcComp.transform.root.GetComponentsInChildren<MonoBehaviour>(true); // bounded to the boss subtree
                else
                    candidates = Resources.FindObjectsOfTypeAll<MonoBehaviour>(); // rare: host has no local NPC handle
                foreach (var mb in candidates)
                {
                    if (mb == null) continue;
                    if (npc == null) { var go = mb.gameObject; if (!go.scene.IsValid() || !go.activeInHierarchy) continue; }
                    var a = ResolveAdapter(mb);
                    if (a == null) continue;
                    bool own = false; try { own = a.BroadcastsBossOwnDialog(mb); } catch { }
                    if (!own) continue;
                    if (npc != null)
                    {
                        object? hu = null; try { hu = a.GetHealthUnit(mb); } catch { }
                        if (hu == null || !ReferenceEquals(hu, npc)) continue;
                    }
                    found = mb; foundA = a; break;
                }
                if (found == null || foundA == null) return false;
                component = found; adapter = foundA;
                return TryGetEncounterKeyForBoss(component, out key, out _);
            }
            catch { return false; }
        }

        /// <summary>TB-D: close a <see cref="IBossEncounterAdapter.BroadcastsBossOwnDialog"/> boss's opening dialog the moment
        /// its fight starts, on whichever end calls this. Terrorbaum's fight begins when someone picks the "fight" option;
        /// that closes the picker's dialog, but the OTHER end (or a host that started via a client request) is left with the
        /// opening dialog open — a soft-lock. Called at the fight-start chokepoints (host broadcast / client-request start /
        /// client apply). Reuses the real finalize; a no-op when no dialog is open or the boss isn't an own-dialog boss.</summary>
        private static void CloseBossOwnDialogOnFightStart(IBossEncounterAdapter adapter, object component, string key)
        {
            try
            {
                bool own = false; try { own = adapter.BroadcastsBossOwnDialog(component); } catch { }
                if (!own) return;
                lock (_lock) { _bossOwnDialogLocallyOpen.Remove(key); if (_pendingMirrorKey == key) { _pendingMirrorKey = null; _pendingMirrorEvent = null; } }
                if (!BossDialogReflect.IsDialogActive()) return;
                bool closed = BossDialogReflect.TryFinalizeCurrentDialog(out string detail);
                Plugin.Log.Info($"[BossDialogSync] closed opening dialog on fight start key={key} closed={closed} ({detail})");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDialogSync] CloseBossOwnDialogOnFightStart failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>F4-ADDS: resolve a spawn OWNER that is the Desert boss's <c>DesertClausePerimeter</c> (the saddled
        /// pikes spawn with the perimeter as their mono, not the boss helper) to the owning registered Desert encounter.
        /// Identity match against each registered BossFightHelper's own perimeter member; false for anything else.</summary>
        public static bool TryGetEncounterKeyForDesertPerimeter(object owner, out string key, out string bossType)
        {
            key = ""; bossType = "";
            try
            {
                if (!Enabled || !(owner is UnityEngine.Object uo) || uo == null) return false;
                object? boss = null;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Adapter is BossFightHelperAdapter) || e.Component == null) continue;
                        try { if (ReferenceEquals(BossReflect.GetMember(e.Component, "desertClausePerimeter"), owner)) { boss = e.Component; break; } }
                        catch { }
                    }
                }
                return boss != null && TryGetEncounterKeyForBoss(boss, out key, out bossType);
            }
            catch { return false; }
        }

        /// <summary>Phase 5.4-E4: current run identity (chapter/level/seed) for spawn-manifest validation.</summary>
        public static bool TryGetRunContext(out string chapter, out int level, out bool hasSeed, out int seed)
        {
            chapter = ""; level = -1; hasSeed = false; seed = 0;
            if (!TryBuildContext(out var ctx, out _)) return false;
            chapter = ctx.ChapterName; level = ctx.LevelIndex; hasSeed = ctx.HasSeed; seed = ctx.Seed;
            return true;
        }

        // ================================================================== local start entrypoint

        /// <summary>
        /// Called from the Boss start-entrypoint patches. Returns true to run the original method, false to BLOCK
        /// it (client defers to the host). Never throws.
        /// </summary>
        public static bool OnLocalStartEntrypoint(object component, string source)
        {
            try
            {
                if (!Enabled || component == null) return true;
                if (InReentry) return true; // we are applying a host-driven start — let the original run

                var adapter = ResolveAdapter(component);
                if (adapter == null) return true; // unknown component — not ours

                if (!TryBuildContext(out var ctx, out var runScope)) return true; // no run state yet — don't interfere
                OnLevelChanged(runScope);

                var id = adapter.BuildEncounterId(component, in ctx);
                string key = id.Key;
                Register(key, adapter, component);

                NetMode mode = NetGameplaySyncBridge.BossMode;
                bool joined = false;
                try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }

                // Phase PF-0: read-only convergence diagnostic. Captures, at the exact frame a boss pre-fight start
                // entrypoint fires on THIS end, whether the peers share the same boss level instance (scene+seed).
                // The known infinite-dialog bug (Log99) is a client that raced ahead into a divergent seed → orphan
                // boss; this line is meant to prove or refute that, plus give the relative host/client timing.
                LogPreFight(source, key, mode, joined, in ctx);

                // Phase RM (room-membership): record that THIS end's local player crossed into the boss room (its
                // room-entry trigger). Fires BEFORE any start gating/dedup so it is captured even when the start itself
                // is blocked or suppressed. PlayerTrigger.onlyOnce is per-end, so each player who reaches the boss fires
                // their own end's trigger → the host learns every in-room player. Observe-only (no behavior change).
                if (RoomMembershipActive && (mode == NetMode.Host || (mode == NetMode.Client && joined))
                    && adapter.IsRoomEntrySource(source))
                    ReportLocalRoomEntry(key, in ctx, source, mode);

                // G7c TERMINAL GATE: once an encounter is dead, NEVER re-run its start chain. LogOutput41: after the
                // witch died, the client returned to the entrance, re-triggered EventStarted and it slipped through the
                // STALE authorized-continuation window (currentPhase=8) → re-TeleportPlayerTo + re-StartFight + boss
                // music restart. A terminal encounter must reject every start source on both ends, ahead of the
                // continuation / appliedStart logic.
                bool terminal; lock (_lock) { terminal = _terminalDead.Contains(key); }
                // A DEAD local boss unit is terminal-equivalent: the host's death broadcast can lag the local unit's
                // death (health-sync die) by ~1s, and in that window the released puppet's behavior tree re-runs the
                // intro chain (Log 1.1.1: post-death Introduction → Cinematic lock with its releasing StartFight
                // blocked below → client frozen until the next scene change). The local unit's death is the canonical
                // local state — no need to wait for the broadcast.
                if (!terminal && mode == NetMode.Client && joined && IsHealthUnitDead(adapter, component))
                {
                    terminal = true;
                    if (LogOn) Plugin.Log.Info($"[BossEncounter] client treating start as TERMINAL (local boss unit dead) source={source} key={key}");
                }
                if (terminal && mode == NetMode.Client && joined)
                {
                    BossLocalStartBlocked++;
                    if (LogOn) Plugin.Log.Info($"[BossEncounter] client blocked start on TERMINAL encounter source={source} key={key}");
                    // Blocking a start-chain step also blocks any lock-release that lives in it (Cousin: StartFight
                    // releases the Cinematic locks Introduction took). Release stale pre-fight locks so a blocked
                    // chain can never leave the local player frozen.
                    if (adapter.TryReleaseStalePreFightLocks(component, out string staleLockDetail))
                        Plugin.Log.Info($"[BossEncounter] {staleLockDetail} key={key} (start blocked on terminal encounter)");
                    return false;
                }

                // Phase PF (Plan B) FIGHT GATE: for a dialog-gated boss the intro+dialog play via the behavior tree,
                // but the fight must wait until an in-room player DISMISSES the dialog. In single-player the dialog
                // pauses the game (timeScale=0), freezing the WaitForSeconds before StartFight; co-op disables that
                // pause (Phase 5.7-NP), so the behavior tree's StartFight would fire ~1.1s after the dialog OPENS and
                // overlap it. Block every behavior-tree StartFight here — the real StartFight is driven only by the
                // host-authoritative dialog-close commit (CommitFightStartLocal), which runs under the reentry guard
                // and bypasses this via the InReentry early-out at the top. Intro steps and all else flow normally.
                if (GateFightActive && (mode == NetMode.Host || (mode == NetMode.Client && joined))
                    && source.EndsWith(".StartFight", StringComparison.Ordinal) && adapter.GatesFightOnDialogClose(component))
                {
                    // Block the behavior-tree StartFight ONLY while the fight has not actually started yet. Once the boss
                    // is started (our dialog-close commit already invoked StartFight), ALLOW a trailing behavior-tree
                    // StartFight to run. This is critical for the late-client case (Log134): when the FIGHT commit
                    // arrives before the client's intro (host triggered + the client loads the boss late), the commit
                    // starts the fight first, THEN Introduction runs late and RE-applies the Cinematic lock + invuln —
                    // the trailing StartFight is what clears them, so blocking it freezes the player forever. Keyed on
                    // the boss's real FightStarted (which lives on the Unit), NOT our _fightCommitted set (which an
                    // OnLevelChanged level-step refresh can clear mid-encounter → the Log134 committed=False).
                    if (!SafeStarted(adapter, component))
                    {
                        BossLocalStartBlocked++;
                        if (LogOn) Plugin.Log.Info($"[BossFightGate] blocked behavior-tree StartFight source={source} key={key} mode={mode} (fight starts only on a dialog-close commit)");
                        return false;
                    }
                    if (LogOn) Plugin.Log.Info($"[BossFightGate] allowed trailing StartFight (already started — clears a late intro's lock) source={source} key={key} mode={mode}");
                    return true;
                }

                if (mode == NetMode.Host)
                {
                    // COMBAT-ENTRY (LD-Sandstorm / F4): Desert's TriggerFight is the real combat-entry animation-event —
                    // a SECOND authoritative step after the intro start (OnStartInteractWithBoss). Broadcast it once on
                    // its OWN gate: the intro start already consumed the _hostBroadcast gate in the host-first case, so
                    // routing TriggerFight through BroadcastStartOnce silently no-ops and clients never learn the fight
                    // actually began (Log298: host-first client stuck at fightStarted=false, boss frozen). Handle it here,
                    // ahead of the re-entry guard (harmless: at the TriggerFight prefix fightStarted is not yet set).
                    if (adapter.IsCombatEntrySource(component, source))
                    {
                        // Idempotent guard: base.TriggerFight (StartBossPhases) must never run twice. The intro clip's own
                        // TriggerFight anim-event is the single driver now (client-first: the host's dialog is closed via
                        // CommitHostIntroDialog, then the native intro reaches this anim-event on its own) — suppress any
                        // duplicate (e.g. an encounter re-trigger) once fightStarted is set.
                        if (SafeStarted(adapter, component))
                        {
                            BossDuplicateSuppressed++;
                            if (LogOn) Plugin.Log.Info($"[BossEncounter] host suppressed duplicate combat-entry source={source} key={key} (already started)");
                            return false;
                        }
                        BroadcastCombatEntryOnce(key, adapter, component, in ctx, source);
                        return true; // host runs the original TriggerFight
                    }

                    // HOST RE-ENTRY GUARD (Log123 root fix): vanilla relies on the encounter initiator firing exactly
                    // once (PlayerTrigger.onlyOnce / RemoveInteractable). In MP the fight can start REMOTELY (a client's
                    // commit), so the host's LOCAL initiator was never consumed — when the host player later reaches it,
                    // CousinHelper.Trigger re-runs the WHOLE start chain (re-Introduction / re-StartFight / re-broadcast)
                    // and the boss restarts its intro. The host had no "already started" guard (only the client did), so
                    // it re-ran every time. Block the re-entry here. (Reflection-applied chain steps bypass this via the
                    // InReentry early-out above, so the host's own first start is unaffected.)
                    if (SafeStarted(adapter, component) || _appliedStart.Contains(key))
                    {
                        BossDuplicateSuppressed++;
                        if (LogOn) Plugin.Log.Info($"[BossEncounter] host suppressed re-entry start source={source} key={key} (already started — initiator was not locally consumed)");
                        return false;
                    }

                    BroadcastStartOnce(key, adapter, component, in ctx, source);
                    // Dialog-gated bosses (Cousin / Lucia): when the host reaches the "fight committed" step, tell all
                    // clients to finalize their local dialog and start once (real dialog API on their end).
                    if (adapter.IsDialogBoss(component) && adapter.IsDialogCommitSource(source))
                    {
                        BroadcastDialogCommitOnce(key, adapter, component, in ctx, source);
                        // Remove the boss dialog interactable on the host too (FF14 spec: dialogs are removed once the
                        // fight starts). Now backed by the host re-entry guard, not the sole defence.
                        RemoveDialogInteractableOnce(key, adapter, component, "host-initiated");
                    }
                    return true; // host runs the original boss start
                }

                if (mode == NetMode.Client && joined)
                {
                    // (0.5) Phase PF FAITHFUL INTRO — runs FIRST: the boss's OWN behavior-tree intro DOWNSTREAM steps
                    // (Introduction / StartFight) must ALWAYS be allowed to run locally so the real intro + dialog plays.
                    // The behavior tree only reaches these once triggeredByPlayer is set, which on a client happens ONLY
                    // via an applied host commit (the initial Trigger is still blocked below to request authority), so
                    // this is not a private start. Blocking Introduction makes introPlayed never set, so the behavior
                    // tree re-runs the intro forever (LogOutput130/131 infinite dialog) — and gating on the window or
                    // _appliedStart is fragile (the window expires for a late client; _appliedStart is cleared on a
                    // run-scope change). Introduction/StartFight are internally idempotent (introPlayed / FightStarted),
                    // so allowing them unconditionally cannot loop. Initial Trigger/TriggerIntro are NOT allowed here.
                    bool faithful = false; try { faithful = Plugin.Cfg.EnableFaithfulBossIntro.Value; } catch { }
                    // LD-Sandstorm / F4: Desert's fight-start is TriggerFight (not Introduction/StartFight), fired by its
                    // OWN intro animation event after the host-authorized OnStartInteractWithBoss. The intro animation is
                    // slow, so the E2 continuation window is usually gone by the time TriggerFight fires → it was being
                    // blocked as a "private local start" → fightStarted never flips → the composite body never assembles
                    // (sandSantaAnimationSprite never hidden, "BossStarted" never set) → invisible on the client. Like
                    // Cousin's Introduction/StartFight, a client TriggerFight is only reachable after a host-authorized
                    // OnStartInteractWithBoss (the client's own initial interact is blocked below), so it is NOT a private
                    // start. Allow it once (guarded on !started so the non-idempotent TriggerFight can't double-run).
                    bool introTrigger = false;
                    try { introTrigger = source.EndsWith(".TriggerFight", StringComparison.Ordinal) && adapter.RunsLocalIntroPresentation(component) && !SafeStarted(adapter, component); }
                    catch { }
                    if (faithful && (source.EndsWith(".Introduction", StringComparison.Ordinal) || source.EndsWith(".StartFight", StringComparison.Ordinal) || introTrigger))
                    {
                        BossContinuationAllowed++;
                        if (LogOn) Plugin.Log.Info($"[BossEncounter] faithful intro: allowed native chain source={source} key={key} started={SafeStarted(adapter, component)}");
                        return true;
                    }

                    // (0) Duplicate dialog entry: after FightStarted, a re-fired Trigger/Introduction would re-open the
                    // boss dialog (LogOutput21: SetCurrentSpeakable after FightStarted=True). Suppress the original so
                    // the dialog is not reopened. StartFight is NOT a dialog-entry source, so it still flows below.
                    if (adapter.IsDialogBoss(component) && adapter.ShouldSuppressDuplicateDialogEntry(component, source))
                    {
                        BossDialogEntrySuppressed++;
                        if (LogOn) Plugin.Log.Info($"[BossEncounter] BossDialogCommit duplicate suppressed source={source} key={key} FightStarted={SafeStarted(adapter, component)} speakable={BossDialogReflect.CurrentSpeakableName()}");
                        return false;
                    }

                    // (1) Authorized continuation: a later step of a host-authorized start chain (e.g. Witch.StartFight
                    // fired by the intro coroutine, Cousin.Introduction/StartFight fired by dialogue). Let the original
                    // game logic run so the Boss reaches a consistent started state — this is NOT a private local start.
                    if (IsContinuationActive(key, out var win) && adapter.IsContinuationSource(source))
                    {
                        TouchContinuation(win);
                        BossContinuationAllowed++;
                        if (LogOn) Plugin.Log.Info($"[BossEncounter] client allowed authorized continuation source={source} key={key} reason=HostBossEncounterStart started={SafeStarted(adapter, component)}");
                        return true;
                    }

                    // (2) Host already drove this encounter to a started state (window closed): do not re-request a
                    // start — that caused duplicate ClientBossStartRequest -> host double-start. Just block silently.
                    if (_appliedStart.Contains(key) || SafeStarted(adapter, component))
                    {
                        BossDuplicateSuppressed++;
                        if (LogOn) Plugin.Log.Info($"[BossEncounter] client suppressed duplicate local start source={source} key={key} (already host-authorized/started)");
                        return false;
                    }

                    // (3) Genuine first local start before any host authority: defer to host. Dialog-gated bosses send
                    // an explicit dialog-commit request (sync the "I chose to fight" decision); others request a start.
                    bool block = true;
                    try { block = Plugin.Cfg.BossEncounterClientBlockLocalStart.Value; } catch { }
                    if (adapter.IsDialogBoss(component))
                        RequestDialogCommitOnce(key, adapter, component, in ctx, source);
                    else
                        RequestStartOnce(key, adapter, component, in ctx, source);
                    if (block)
                    {
                        BossLocalStartBlocked++;
                        BossContinuationBlocked++;
                        if (LogOn) Plugin.Log.Info($"[BossEncounter] client blocked local start source={source} {id.ToCompact()} — requested host authority");
                        return false; // block local independent start
                    }
                    return true;
                }

                // single-player / host-disconnected / client-not-joined: preserve own play.
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossEncounter] OnLocalStartEntrypoint failed: {ex.GetType().Name}: {ex.Message}");
                return true;
            }
        }

        private static bool PreFightLogOn
        {
            get { try { return Plugin.Cfg.LogBossPreFight.Value; } catch { return false; } }
        }

        /// <summary>Phase PF-0: one read-only line per pre-fight start entrypoint, with the convergence state at that
        /// instant. Compares THIS end's level instance to every known peer (host→clients, client→host). De-duplicated
        /// per (key, source, convergence) so a re-fired entrypoint with the same state does not spam.</summary>
        private static readonly HashSet<string> _preFightLogged = new HashSet<string>();
        private static void LogPreFight(string source, string key, NetMode mode, bool joined, in BossEncounterContext ctx)
        {
            if (!PreFightLogOn) return;
            try
            {
                bool terminal; lock (_lock) { terminal = _terminalDead.Contains(key); }
                string conv = NetGameplaySyncBridge.FormatBossConvergence(out bool allConverged);
                string dedupe = $"{key}|{source}|{allConverged}|{conv.GetHashCode()}";
                lock (_lock) { if (!_preFightLogged.Add(dedupe)) return; }
                Plugin.Log.Info($"[BossPreFight] entry source={source} mode={mode} joined={joined} terminal={terminal} key={key} allConverged={allConverged} | {conv}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossPreFight] log failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static void Register(string key, IBossEncounterAdapter adapter, object component)
        {
            lock (_lock)
            {
                if (!_registry.ContainsKey(key))
                {
                    BossEncounterDiscovered++;
                    if (LogOn) Plugin.Log.Info($"[BossEncounter] discovered {adapter.DescribeForLog(component)} key={key}");
                }
                _registry[key] = new Entry { Adapter = adapter, Component = component };
            }
        }

        private static void BroadcastStartOnce(string key, IBossEncounterAdapter adapter, object component, in BossEncounterContext ctx, string source)
        {
            lock (_lock) { if (!_hostBroadcast.Add(key)) return; }
            var state = BuildState(key, adapter, component, in ctx, source);
            BossStartBroadcast++;
            if (LogOn) Plugin.Log.Info($"[BossEncounter] host broadcasting BossEncounterStart {state.ToCompact()}");
            NetGameplaySyncBridge.BroadcastHostBossEncounterStart(state);
            TryBeginSandstormArena(adapter, component, in ctx);
            CloseBossOwnDialogOnFightStart(adapter, component, key); // TB-D: dismiss the opening dialog for the host on commit
        }

        /// <summary>HOST (LD-Sandstorm / F4): broadcast the boss's real combat-entry (Desert TriggerFight) exactly once,
        /// on its OWN gate — distinct from the intro start's <see cref="BroadcastStartOnce"/>. Reuses the encounter-start
        /// message (so a late client still gets full state); the client detects the TriggerFight StartSource and applies
        /// TriggerFight idempotently even after the intro start already ran. Also arms the sandstorm pull-in (idempotent),
        /// since in the client-first case this is the first host broadcast for the key.</summary>
        private static void BroadcastCombatEntryOnce(string key, IBossEncounterAdapter adapter, object component, in BossEncounterContext ctx, string source)
        {
            lock (_lock) { if (!_hostCombatEntryBroadcast.Add(key)) return; }
            var state = BuildState(key, adapter, component, in ctx, source);
            BossStartBroadcast++;
            Plugin.Log.Info($"[BossEncounter] host broadcasting combat-entry (TriggerFight) {state.ToCompact()}");
            NetGameplaySyncBridge.BroadcastHostBossEncounterStart(state);
            TryBeginSandstormArena(adapter, component, in ctx);
        }

        /// <summary>HOST: if this boss fights inside a gate-less sandstorm arena (Desert), arm the arena-lockdown pull-in
        /// so out-of-room stragglers are teleported in a few seconds after the dialog trigger (the sandstorm outside the
        /// ring would otherwise grind them down). No-op for gated / normal bosses. Called from both host start-broadcast
        /// paths (host-triggered and client-request-driven). Never throws.</summary>
        private static void TryBeginSandstormArena(IBossEncounterAdapter adapter, object component, in BossEncounterContext ctx)
        {
            try
            {
                if (!NetGameplaySyncBridge.IsHost) return;
                if (!adapter.TryGetSandstormArenaSphere(component, out Vector3 center, out _)) return;
                ArenaLockdownManager.BeginSandstormArena(center, ctx.ChapterName, ctx.LevelIndex, ctx.HasSeed, ctx.Seed);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossEncounter] TryBeginSandstormArena failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>LD-Sandstorm: resolve THIS end's live sandstorm-arena danger sphere (moving centre + world radius)
        /// from the registered boss (Desert). Used by the arena lockdown for an accurate, moving in/out test instead of a
        /// hardcoded radius. Returns false if no such boss is registered / the sphere can't be read.</summary>
        public static bool TryGetSandstormArenaSphere(out Vector3 center, out float radius)
        {
            center = Vector3.zero; radius = 0f;
            lock (_lock)
            {
                foreach (var kv in _registry)
                {
                    var e = kv.Value;
                    if (e.Adapter == null || e.Component == null) continue;
                    try { if (e.Adapter.TryGetSandstormArenaSphere(e.Component, out center, out radius)) return true; }
                    catch { }
                }
            }
            return false;
        }

        /// <summary>LD-Sandstorm (downed rescue): like <see cref="TryGetSandstormArenaSphere"/> but only while the fight
        /// is actually RUNNING (started, boss not terminally dead) — a rescue teleport must not fire before combat or
        /// after the boss dies.</summary>
        public static bool TryGetActiveSandstormArenaSphere(out Vector3 center, out float radius)
        {
            center = Vector3.zero; radius = 0f;
            lock (_lock)
            {
                foreach (var kv in _registry)
                {
                    var e = kv.Value;
                    if (e.Adapter == null || e.Component == null) continue;
                    try
                    {
                        if (!SafeStarted(e.Adapter, e.Component) || _terminalDead.Contains(kv.Key)) continue;
                        if (e.Adapter.TryGetSandstormArenaSphere(e.Component, out center, out radius)) return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        private static void RequestStartOnce(string key, IBossEncounterAdapter adapter, object component, in BossEncounterContext ctx, string source)
        {
            lock (_lock) { if (!_clientRequested.Add(key)) return; }
            var req = new NetClientBossStartRequest
            {
                EncounterKey = key,
                BossType = component.GetType().Name,
                GraphName = ctx.GraphName,
                RootName = BossReflect.RootName(component),
                ChapterName = ctx.ChapterName,
                LevelIndex = ctx.LevelIndex,
                HasSeed = ctx.HasSeed,
                Seed = ctx.Seed,
                StartSource = source,
                SentAt = Time.realtimeSinceStartup,
            };
            BossStartRequestSent++;
            if (LogOn) Plugin.Log.Info($"[BossEncounter] client sending ClientBossStartRequest {req.ToCompact()}");
            NetGameplaySyncBridge.SendClientBossStartRequest(req);
        }

        private static NetBossEncounterState BuildState(string key, IBossEncounterAdapter adapter, object component, in BossEncounterContext ctx, string source)
        {
            adapter.TryReadState(component, out bool hasPhase, out int phaseIndex, out bool hasPos, out Vector3 pos);
            return new NetBossEncounterState
            {
                EncounterKey = key,
                BossType = component.GetType().Name,
                GraphName = ctx.GraphName,
                RootName = BossReflect.RootName(component),
                ChapterName = ctx.ChapterName,
                LevelIndex = ctx.LevelIndex,
                HasSeed = ctx.HasSeed,
                Seed = ctx.Seed,
                Started = true,
                StartSource = source,
                HostRevision = 0,
                HostTimestamp = Time.realtimeSinceStartup,
                HasPosition = hasPos,
                Position = pos,
                HasPhaseIndex = hasPhase,
                PhaseIndex = phaseIndex,
            };
        }

        // ================================================================== E3: dialog commit

        private static NetBossDialogCommit BuildDialogCommit(string key, object component, in BossEncounterContext ctx, string source)
            => new NetBossDialogCommit
            {
                EncounterKey = key,
                BossType = component.GetType().Name,
                GraphName = ctx.GraphName,
                RootName = BossReflect.RootName(component),
                ChapterName = ctx.ChapterName,
                LevelIndex = ctx.LevelIndex,
                HasSeed = ctx.HasSeed,
                Seed = ctx.Seed,
                CommitSource = source,
                Revision = 0,
                Timestamp = Time.realtimeSinceStartup,
            };

        private static void BroadcastDialogCommitOnce(string key, IBossEncounterAdapter adapter, object component, in BossEncounterContext ctx, string source)
        {
            lock (_lock) { if (!_dialogCommitBroadcast.Add(key)) return; }
            var msg = BuildDialogCommit(key, component, in ctx, source);
            // RM-2b: only mark the cutscene "played locally" if THIS end is actually in-room. The host calls this both when
            // it ORIGINATED (host walked in → in-room → played natively) AND when RELAYING a client's commit (host may be
            // out-of-room → must NOT be marked played, or it skips the forced boss appearance + catch-up).
            MarkDialogSessionStarted(key, msg, playedLocally: LocalInRoom(key));
            BossDialogCommitBroadcast++;
            Plugin.Log.Info($"[BossDialogCommit] host confirmed + broadcasting {msg.ToCompact()} speakable={BossDialogReflect.CurrentSpeakableName()}");
            NetGameplaySyncBridge.BroadcastHostBossDialogCommit(msg);
            // Desert enters via the DIALOG-commit path (not the start-request path), so arm the sandstorm arena pull-in
            // here too — otherwise an out-of-arena player (e.g. a host far from a client-first trigger) is never teleported
            // in and grinds down in the storm (Log295: pull-in never fired on client-first). No-op for gated/normal bosses.
            TryBeginSandstormArena(adapter, component, in ctx);
        }

        private static void RequestDialogCommitOnce(string key, IBossEncounterAdapter adapter, object component, in BossEncounterContext ctx, string source)
        {
            lock (_lock) { if (!_clientRequested.Add(key)) return; }
            var msg = BuildDialogCommit(key, component, in ctx, source);
            MarkDialogSessionStarted(key, msg, playedLocally: LocalInRoom(key)); // RM-2b: client originated → in-room → played natively
            BossDialogCommitRequested++;
            Plugin.Log.Info($"[BossDialogCommit] request {msg.ToCompact()} speakable={BossDialogReflect.CurrentSpeakableName()}");
            NetGameplaySyncBridge.SendClientBossDialogCommitRequest(msg);
        }

        public static void HandleClientBossDialogCommitRequest(NetBossDialogCommit msg, string peerId)
        {
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                if (LogOn) Plugin.Log.Info($"[BossDialogCommit] host received request from {peerId}: {msg.ToCompact()}");

                if (!TryBuildContext(out var ctx, out _) || !string.Equals(ctx.ChapterName, msg.ChapterName, StringComparison.Ordinal)
                    || ctx.LevelIndex != msg.LevelIndex || (ctx.HasSeed && msg.HasSeed && ctx.Seed != msg.Seed))
                {
                    BossStartRejectedSession++;
                    Plugin.Log.Warn($"[BossDialogCommit] reject request from {peerId}: run mismatch req={msg.ChapterName}:{msg.LevelIndex} host={ctx.ChapterName}:{ctx.LevelIndex}");
                    return;
                }

                // TB-D: an in-arena client opened a BroadcastsBossOwnDialog boss's opening dialog (Terrorbaum) and asked the
                // host to mirror it to the other ends. The host broadcasts "Dialog:<id>" so every OTHER in-arena end mirrors,
                // and opens its OWN copy only if the host player is in the arena (an out-of-arena host — still being pulled in
                // on a client-first trigger — must not get the dialog; it still broadcasts so the in-arena clients do).
                if (string.Equals(msg.CommitSource, "open", StringComparison.Ordinal))
                {
                    // The host's own encounter is likewise unregistered pre-fight — resolve + register it from the scene
                    // (there is a single active own-dialog boss) if the registry doesn't have it yet.
                    if (!TryFindLocalEncounter(msg.EncounterKey, out var oAdapter, out var oComp)
                        && !TryResolveAndRegisterBossOwnDialog(null, out _, out oAdapter, out oComp))
                    {
                        BossEncounterNotFound++;
                        Plugin.Log.Warn($"[BossDialogSync] host has no encounter for client open-request key={msg.EncounterKey}; candidates: {DescribeCandidates()}");
                        return;
                    }
                    bool alreadyOpen; lock (_lock) { alreadyOpen = _desertDialogOpenKey == msg.EncounterKey; }
                    if (alreadyOpen && BossDialogReflect.IsDialogActive())
                    {
                        if (LogOn) Plugin.Log.Info($"[BossDialogSync] host open-request no-op key={msg.EncounterKey} (already open)");
                        return;
                    }
                    if (ArenaLockdownManager.IsLocalPlayerInActiveArena())
                    {
                        bool opened = oAdapter.TryOpenBossOwnDialog(oComp, out string od); // host opens → OnHostBossDialogInteract broadcasts
                        Plugin.Log.Info($"[BossDialogSync] host received client open from {peerId}: opened={opened} ({od}) key={msg.EncounterKey}");
                    }
                    else
                    {
                        BroadcastHostBossOwnDialogOpen(msg.EncounterKey, oAdapter, oComp, hostHasItOpen: false); // broadcast only
                        // TB-DLG2: stash the open for the HOST's own catch-up too — the discrete broadcast doesn't loop
                        // back to the host, so without this a host pulled in pre-fight would never get the dialog
                        // (its local anim-event auto-open is now room-blocked). Same Tick catch-up as the client path.
                        lock (_lock) { _pendingMirrorKey = msg.EncounterKey; _pendingMirrorEvent = "Dialog:boss-open"; }
                        Plugin.Log.Info($"[BossDialogSync] host received client open from {peerId}: broadcast-only (host out of arena; catch-up stashed) key={msg.EncounterKey}");
                    }
                    return;
                }

                // LD-Sandstorm / F4 (intro-finish sync): a client read the Desert intro dialog to the end. Dismiss the
                // host's OWN intro dialog and let the native intro finish it out (sandstorm → Cinematic-lock release →
                // TriggerFight anim-event → combat-entry broadcast → every client enters combat; the close also broadcasts
                // CLOSE). Mirrors the host-first path. Distinct from the gated-boss IsFightCommit (Cousin) + INTRO apply below.
                if (string.Equals(msg.CommitSource, "intro-finish", StringComparison.Ordinal))
                {
                    if (!TryFindLocalEncounter(msg.EncounterKey, out var ifAdapter, out var ifComp))
                    {
                        BossEncounterNotFound++;
                        Plugin.Log.Warn($"[BossDialogSync] host has no encounter for client intro-finish key={msg.EncounterKey}; candidates: {DescribeCandidates()}");
                        return;
                    }
                    Plugin.Log.Info($"[BossDialogSync] host received client intro-finish from {peerId}: {msg.ToCompact()}");
                    CommitHostIntroDialog(msg.EncounterKey, ifAdapter, ifComp, "client-intro-finish:" + peerId);
                    return;
                }

                // LD-Sandstorm / F4 Stage 2 (mid-fight close sync): a client dismissed a mid-fight boss dialog (airstrike).
                // Drive the host's OWN copy to its NATURAL end so the boss proceeds for everyone. A hard Graph.Stop would
                // skip the dialog tree's terminal ExecuteFunction nodes (the airstrike + boss-AI resume) and leave the host
                // boss frozen (Log324) — so instead fast-forward the host's dialog to completion (those nodes fire, then
                // OnHostBossDialogClosed broadcasts DialogClose; the client already closed, so its apply is a no-op).
                if (string.Equals(msg.CommitSource, "midfight-close", StringComparison.Ordinal))
                {
                    bool hostHasThisDialogOpen; lock (_lock) { hostHasThisDialogOpen = _desertDialogOpenKey == msg.EncounterKey; }
                    if (hostHasThisDialogOpen && BossDialogReflect.IsDialogActive()
                        && TryFindLocalEncounter(msg.EncounterKey, out _, out var mfComp) && mfComp is UnityEngine.MonoBehaviour mfMb && mfMb != null)
                        mfMb.StartCoroutine(FastForwardHostMidFightDialog(msg.EncounterKey, peerId));
                    else if (LogOn)
                        Plugin.Log.Info($"[BossDialogSync] host mid-fight-close no-op key={msg.EncounterKey} (open={hostHasThisDialogOpen} active={BossDialogReflect.IsDialogActive()})");
                    return;
                }

                // Phase PF (Plan B): a client dismissed the gated boss's intro dialog → commit the fight authoritatively
                // for everyone (start it on the host + broadcast a FIGHT commit). Separate from the INTRO commit below.
                if (msg.IsFightCommit)
                {
                    if (!TryFindLocalEncounter(msg.EncounterKey, out var fAdapter, out var fComp))
                    {
                        BossEncounterNotFound++;
                        Plugin.Log.Warn($"[BossFightGate] host has no encounter for client fight-commit key={msg.EncounterKey}; candidates: {DescribeCandidates()}");
                        return;
                    }
                    Plugin.Log.Info($"[BossFightGate] host received client fight-commit from {peerId}: {msg.ToCompact()}");
                    CommitFightStart(msg.EncounterKey, fAdapter, fComp, "client:" + (msg.CommitSource ?? ""));
                    return;
                }

                if (!TryFindLocalEncounter(msg.EncounterKey, out var adapter, out var component))
                {
                    BossEncounterNotFound++;
                    Plugin.Log.Warn($"[BossDialogCommit] host has no local encounter for key={msg.EncounterKey}; candidates: {DescribeCandidates()}");
                    return;
                }

                // Host applies the commit authoritatively (finalize host dialog if any + ensure started once),
                // then broadcasts the commit to all clients. Reentry guard so the StartFight isn't blocked/re-requested.
                BeginApply();
                try { ApplyIntroCutsceneGated(msg.EncounterKey, adapter, component, msg, out string d); if (LogOn) Plugin.Log.Info($"[BossDialogCommit] host applied own commit key={msg.EncounterKey}: {d}"); }
                finally { EndApply(); }

                // Fix A (root): the fight is committed (client-initiated) — remove the host's own boss dialog
                // interactable so a host player arriving late can't open the stale dialog (the LogOutput121 loop).
                RemoveDialogInteractableOnce(msg.EncounterKey, adapter, component, "host-apply-client-commit");

                BroadcastDialogCommitOnce(msg.EncounterKey, adapter, component, in ctx, "ClientRequest:" + msg.CommitSource);
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossDialogCommit] HandleClientBossDialogCommitRequest failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>Fix A (root): remove the boss dialog interactable once per encounter, on whichever end calls this
        /// (host at commit/start, client at commit). After removal nothing can re-open the boss dialog, which is the
        /// real fix for the host stale-dialog loop on a remotely-started fight. Gated by config; safety-net suppression
        /// stays in place either way.</summary>
        private static void RemoveDialogInteractableOnce(string key, IBossEncounterAdapter adapter, object component, string ctx)
        {
            try
            {
                if (!Plugin.Cfg.RemoveBossDialogInteractableOnStart.Value) return;
                lock (_lock) { if (!_dialogInteractableRemoved.Add(key)) return; }
                bool ok = adapter.TryRemoveDialogInteractable(component, out string detail);
                Plugin.Log.Info($"[BossDialogFix] removed boss dialog interactable ({ctx}) key={key} ok={ok}: {detail}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDialogFix] interactable removal failed key={key}: {ex.GetType().Name}: {ex.Message}"); }
        }

        // ================================================================== RM-2b: intro cutscene gated to in-room

        private static bool CutsceneGateActive
        {
            get { try { return Enabled && Plugin.Cfg.GateBossDialogToInRoom.Value && Plugin.Cfg.EnableFaithfulBossIntro.Value; } catch { return false; } }
        }

        /// <summary>RM-2b: has THIS end's local player entered the boss room (crossed the room-entry trigger, or been
        /// teleported in by the arena lockdown)? Drives whether this end plays the synced intro cutscene.</summary>
        private static bool LocalInRoom(string key)
        {
            lock (_lock) { return _roomEnterReported.Contains(key) || _localTeleportedIn.Contains(key); }
        }

        /// <summary>RM-2b: mark the intro dialog session open for a key (so late entrants can catch up). The originating
        /// end played the cutscene natively, so it is also marked played.</summary>
        private static void MarkDialogSessionStarted(string key, NetBossDialogCommit msg, bool playedLocally)
        {
            if (!CutsceneGateActive || string.IsNullOrEmpty(key)) return;
            lock (_lock)
            {
                _dialogSessionActive.Add(key);
                if (msg != null) _lastIntroCommit[key] = msg;
                if (playedLocally) _cutscenePlayed.Add(key);
            }
        }

        /// <summary>RM-2b: apply the intro cutscene replay (TryApplyDialogCommit) ONLY if this end is in-room; otherwise
        /// defer it (the out-of-room end is not pulled into the cutscene / camera lock). Tracks the session either way so
        /// a later entry can catch up. Caller wraps BeginApply/EndApply.</summary>
        private static bool ApplyIntroCutsceneGated(string key, IBossEncounterAdapter adapter, object component, NetBossDialogCommit msg, out string detail)
        {
            // The in-room cutscene gating + out-of-room headless appear is ONLY for bosses that gate their fight on the
            // intro dialog CLOSE (Cousin). A non-gated boss (Desert: the fight starts via TriggerFight, not dialog-close)
            // must apply its real commit directly. Otherwise the out-of-room branch below force-calls Introduction — a
            // Cousin method Desert doesn't have — so a client-first / out-of-room trigger never starts the fight at all
            // (Log293: both ends logged "Introduction not found", fightStarted stayed false, nothing happened).
            bool gatesFight = false; try { gatesFight = adapter.GatesFightOnDialogClose(component); } catch { }
            if (!gatesFight) return adapter.TryApplyDialogCommit(component, msg, out detail);

            lock (_lock) { _dialogSessionActive.Add(key); if (msg != null) _lastIntroCommit[key] = msg; }

            if (CutsceneGateActive && !LocalInRoom(key))
            {
                // Out-of-room: the boss MUST still APPEAR here (invariant: boss appears on all ends, so mechanics stay in
                // sync), but WITHOUT the cutscene. Force the appearance directly via Introduction (idempotent) — the
                // suppression patches no-op its camera/Cinematic-lock and the dialog (Npc.Interact) is blocked, so it just
                // rises. Do NOT mark _cutscenePlayed: this player never saw the dialog, so a later entry/teleport catches
                // it up. (TriggerIntro is avoided — it only sets a flag the boss's behavior tree may never tick when the
                // boss isn't active yet, so the boss wouldn't appear until the player walks near — Log172.)
                BeginApply();
                try { BossReflect.TryInvoke(component, "Introduction", out detail); }
                finally { EndApply(); }
                detail = "out-of-room headless appear: " + detail;
                Plugin.Log.Info($"[BossDialogCutscene] {detail} key={key}");
                return true;
            }

            bool ok = adapter.TryApplyDialogCommit(component, msg, out detail);
            lock (_lock) { _cutscenePlayed.Add(key); }
            return ok;
        }

        /// <summary>RM-2b: a late entrant (walked in or got teleported in) — if the dialog session is still active and we
        /// haven't played the cutscene, replay the intro now so they catch up. No-op once the fight has committed.</summary>
        private static void TryCatchUpCutscene(string key)
        {
            try
            {
                if (!CutsceneGateActive) return;
                if (!TryFindLocalEncounter(key, out var adapter, out var component)) return;
                try { if (!adapter.GatesFightOnDialogClose(component)) return; } catch { return; }

                // The dialog session is "active" iff the boss has been triggered but the fight isn't committed yet — derive
                // it from RELIABLE state (the boss + _fightCommitted, which survives same-level churn) rather than the
                // fragile _dialogSessionActive flag. Gate the catch-up on: in-room, not yet caught up, fight not committed.
                bool inRoom, played, committed;
                lock (_lock)
                {
                    inRoom = _roomEnterReported.Contains(key) || _localTeleportedIn.Contains(key);
                    played = _cutscenePlayed.Contains(key);
                    committed = _fightCommitted.Contains(key);
                }
                bool started = false; try { started = SafeStarted(adapter, component); } catch { }
                // CRITICAL: catch-up is ONLY for a LATE entrant joining an ALREADY-APPEARED boss (someone else triggered
                // it; the dialog was blocked for this end while out-of-room). If the boss has NOT appeared (introPlayed
                // false), THIS player is effectively the trigger → let the NATIVE flow run (CousinHelper.Trigger → intro →
                // dialog); catching up here would hijack it and loop the dialog (Log170: host walk-in → infinite dialog +
                // boss not appearing).
                bool appeared = false; try { appeared = BossReflect.TryGetBool(component, "introPlayed", out bool ip) && ip; } catch { }
                if (!inRoom || played || committed || started || !appeared)
                {
                    if (LogOn) Plugin.Log.Info($"[BossDialogCutscene] catch-up SKIP key={key} inRoom={inRoom} played={played} committed={committed} started={started} appeared={appeared}");
                    return;
                }
                lock (_lock) { _appliedStart.Add(key); _cutscenePlayed.Add(key); }

                // Boss already appeared; its built-in dialog step is unreliable on a late trigger (Log167), so open the
                // dialog DIRECTLY — the reliable path.
                TryOpenBossDialogLocally(key);
                Plugin.Log.Info($"[BossDialogCutscene] catch-up dialog key={key} (boss already appeared)");
                try { adapter.OnClientPresentationStart(component); } catch { }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDialogCutscene] catch-up failed key={key}: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>RM-2b: the arena lockdown teleported the local player into the arena. Treat it as a room entry: if a
        /// dialog session is still active for an in-scene gated boss, catch up its cutscene. (Usually the fight has already
        /// started by teleport time, so this is a no-op then.)</summary>
        public static void OnLocalTeleportedIntoArena()
        {
            try
            {
                if (!CutsceneGateActive) return;
                // Teleported in = in-room for every gated in-scene boss. Iterate the live registry (not the fragile
                // _dialogSessionActive) and let TryCatchUpCutscene self-gate (appeared + !committed + !played).
                string[] keys; lock (_lock) { keys = _registry.Keys.ToArray(); }
                foreach (var key in keys)
                {
                    lock (_lock) { _localTeleportedIn.Add(key); }
                    TryCatchUpCutscene(key);
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDialogCutscene] OnLocalTeleportedIntoArena failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // ---- RM-2b: suppress the player-facing intro cutscene (camera turn + Cinematic lock + dialog) for an OUT-OF-ROOM
        // player, even when the boss's NATIVE behavior tree runs the intro (it can fire on this end once the boss is woken
        // near a remote player). The boss still APPEARS (Introduction's teleport-to-pool + rise anim run); only the local
        // player's camera/controller-lock/dialog are no-op'd by the patches that read IsSuppressingBossCutscene.
        private static bool _suppressBossCutscene;
        public static bool IsSuppressingBossCutscene => _suppressBossCutscene;
        public static void SetSuppressBossCutscene(bool on) => _suppressBossCutscene = on;

        /// <summary>RM-2b: cutscene-gated AND the local player is OUT of this boss's room → suppress its intro effects.</summary>
        public static bool IsLocalOutOfRoomForBoss(object component)
        {
            try
            {
                if (!CutsceneGateActive || component == null) return false;
                if (!TryGetEncounterKeyForBoss(component, out string key, out _)) return false;
                return !LocalInRoom(key);
            }
            catch { return false; }
        }

        // ---- Invariant: the boss stays INVULNERABLE until the fight is committed (co-op's no-pause lets the boss's
        // DoneAppearing anim event clear its invuln mid-dialog, before StartFight — so players could damage it pre-fight).

        /// <summary>Boss rise-anim "DoneAppearing" fired (it clears the boss's invulnerability). If the fight for this boss
        /// isn't committed yet, re-assert invulnerability so it can't be damaged before the fight officially starts.</summary>
        public static void OnBossDoneAppearing(object component)
        {
            try
            {
                if (!Enabled || !GateFightActive) return;
                if (!TryGetEncounterKeyForBoss(component, out string key, out _)) return;
                bool committed; lock (_lock) { committed = _fightCommitted.Contains(key); }
                if (committed) return; // fight started → leave it vulnerable
                if (SetBossInvulnerable(component, true) && LogOn)
                    Plugin.Log.Info($"[BossInvuln] kept boss invulnerable pre-fight key={key}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossInvuln] OnBossDoneAppearing failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>Set the boss owner unit's invulnerability (reflection: CousinHelper.owner.SetInvulnerable, falling back
        /// to the adapter's health unit). Returns true if applied.</summary>
        private static bool SetBossInvulnerable(object component, bool invuln)
        {
            try
            {
                object unit = null;
                try { unit = HarmonyLib.AccessTools.Field(component.GetType(), "owner")?.GetValue(component); } catch { }
                if (unit == null) { try { unit = ResolveAdapter(component)?.GetHealthUnit(component); } catch { } }
                if (unit == null) return false;
                var mi = HarmonyLib.AccessTools.Method(unit.GetType(), "SetInvulnerable");
                if (mi == null) return false;
                mi.Invoke(unit, new object[] { invuln });
                return true;
            }
            catch { return false; }
        }

        /// <summary>RM-2b: record that the boss intro ran on this end while out-of-room (boss appeared, dialog blocked).
        /// A later catch-up must open the dialog directly (TriggerIntro would no-op — introPlayed is already set).</summary>
        public static void MarkIntroRanOutOfRoom(object component)
        {
            try { if (TryGetEncounterKeyForBoss(component, out string key, out _)) lock (_lock) { _introRanWhileOutOfRoom.Add(key); } }
            catch { }
        }

        /// <summary>RM-2b: open the boss dialog directly on THIS end (used by catch-up when the boss already appeared
        /// out-of-room, so the native intro won't re-open it). Invokes the boss health unit's Interact with the local
        /// player; NotifyBossDialogOpened (postfix) then arms the dialog-close fight commit as usual.</summary>
        private static void TryOpenBossDialogLocally(string key)
        {
            try
            {
                if (!TryFindLocalEncounter(key, out var adapter, out var component)) return;
                object healthUnit = null; try { healthUnit = adapter.GetHealthUnit(component); } catch { }
                if (healthUnit == null) return;
                var interact = HarmonyLib.AccessTools.Method(healthUnit.GetType(), "Interact");
                if (interact == null) return;
                object[] args = interact.GetParameters().Length == 1 ? new[] { ResolveLocalPlayerObject() } : System.Array.Empty<object>();
                BeginApply();
                try { interact.Invoke(healthUnit, args); } finally { EndApply(); }
                Plugin.Log.Info($"[BossDialogCutscene] catch-up opened boss dialog directly key={key}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDialogCutscene] direct dialog open failed key={key}: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static object ResolveLocalPlayerObject()
        {
            try
            {
                var gmType = HarmonyLib.AccessTools.TypeByName("PerfectRandom.Sulfur.Core.GameManager");
                var gm = gmType == null ? null : HarmonyLib.AccessTools.Property(gmType, "Instance")?.GetValue(null, null);
                if (gm == null) return null;
                return HarmonyLib.AccessTools.Property(gmType, "PlayerObject")?.GetValue(gm, null)
                       ?? HarmonyLib.AccessTools.Field(gmType, "PlayerObject")?.GetValue(gm);
            }
            catch { return null; }
        }

        /// <summary>RM-2b: block the boss dialog (Npc.Interact) on THIS end when cutscene-gated and the local player is out
        /// of the room for the gated boss whose health unit is <paramref name="npc"/>.</summary>
        /// <summary>TB-INTRO: block a boss-appear room trigger (persistent Animator.SetTrigger — the Terrorbaum
        /// soil-burst entrance) from firing once a registered boss encounter within 60 m of it has STARTED. A player
        /// arriving mid-fight must join the running fight, not replay the entrance (Log360: the host walked in after a
        /// remote start and the entrance played again). Pre-fight fires pass through (and are peer-mirrored, so by the
        /// time a fight starts every end has both played AND consumed the trigger). Never blocks the mirror apply
        /// (mirrors only happen pre-fight; belt-and-braces guard anyway). Solo play is untouched.</summary>
        public static bool ShouldBlockBossAppearTrigger(object trigger)
        {
            try
            {
                if (!Enabled || trigger == null || !(trigger is Component tc) || tc == null) return false;
                if (!NetGameplaySyncBridge.IsSessionActive) return false;
                if (GateSyncManager.IsApplyingTriggerMirror) return false;
                if (!GateSyncManager.HasAppearAnimatorPersistent(trigger)) return false;
                Vector3 pos = tc.transform.position;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (e.Adapter == null || !(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        if (!SafeStarted(e.Adapter, e.Component)) continue;
                        if (!(e.Adapter.GetHealthUnit(e.Component) is Component hu) || hu == null) continue;
                        if ((hu.transform.position - pos).sqrMagnitude <= 60f * 60f)
                        {
                            Plugin.Log.Info($"[BossIntroSync] blocked mid-fight appear trigger name={tc.name} pos={pos:F1} key={kv.Key}");
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>TB-DLG2 (Log362): the opening dialogue is AUTO-OPENED by the entrance animation's event calling
        /// <c>Npc.Interact</c> (not by a manual player interact) — so mirroring the entrance to every end (TB-INTRO)
        /// also auto-opened the dialog on ends whose player is ACROSS THE MAP. Room-scope it at the source: block a
        /// pre-fight own-dialog interact while this end's local player is out of the active arena. The host's OPEN
        /// broadcast they receive is stashed by the existing pending-mirror path, so being pulled in pre-fight still
        /// catches the dialog up (the user flow: 中途进房=补出场+对话). The mirror/catch-up apply itself
        /// (<c>_applyingHostDialogOpen</c>) is never blocked. Fail-open when no arena is known. Solo untouched.</summary>
        public static bool ShouldBlockOutOfRoomBossOwnDialog(object npc)
        {
            try
            {
                if (!Enabled || npc == null) return false;
                if (!NetGameplaySyncBridge.IsSessionActive) return false;
                lock (_lock) { if (_applyingHostDialogOpen) return false; } // room-gated at the apply site already
                if (ArenaLockdownManager.IsLocalPlayerInActiveArena()) return false; // in-room / unknown → allow
                if (!TryResolveAndRegisterBossOwnDialog(npc, out string key, out var adapter, out var component)) return false;
                if (SafeStarted(adapter, component)) return false; // started re-interact is TB-DLG's block
                Plugin.Log.Info($"[BossDialogSync] blocked out-of-arena opening dialog (local player not in-room) key={key}");
                return true;
            }
            catch { return false; }
        }

        /// <summary>TB-DLG: block re-opening an own-dialog boss's OPENING dialogue once its fight has started — on any
        /// end. Vanilla leaves the boss NPC interactable after TriggerFight (in single-player the tree immediately moves
        /// off into combat so nobody can re-interact), but in co-op a late-arriving player walks up to the (underground /
        /// relocated) boss collider and gets the opening dialog again mid-fight (Log358). The fight-start chokepoints
        /// already close a lingering copy; this stops a fresh one from opening at the source (Npc.Interact prefix).
        /// BM-1b: the same holds for a boss whose only dialogue is the one that starts the fight
        /// (<see cref="IBossEncounterAdapter.OpeningDialogEndsAtFightStart"/>, Lucia): a client brought in after the host
        /// started the fight walks through the arena's start trigger, whose <c>Npc.Interact</c> re-opened the opening
        /// dialogue and locked that player's controls mid-fight. The trigger's other listeners (doors, music) still run.</summary>
        public static bool ShouldBlockStartedBossOwnDialog(object npc)
        {
            try
            {
                if (!Enabled || npc == null) return false;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        bool own = false; try { own = e.Adapter.BroadcastsBossOwnDialog(e.Component) || e.Adapter.OpeningDialogEndsAtFightStart(e.Component); } catch { }
                        if (!own) continue;
                        object? hu = null; try { hu = e.Adapter.GetHealthUnit(e.Component); } catch { }
                        if (hu == null || !ReferenceEquals(hu, npc)) continue;
                        bool started = SafeStarted(e.Adapter, e.Component);
                        if (started) Plugin.Log.Info($"[BossDialogSync] blocked opening dialog of a started fight key={kv.Key}");
                        return started;
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool ShouldBlockBossDialogNpc(object npc)
        {
            try
            {
                if (!CutsceneGateActive || npc == null) return false;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        try { if (!e.Adapter.GatesFightOnDialogClose(e.Component)) continue; } catch { continue; }
                        object healthUnit = null; try { healthUnit = e.Adapter.GetHealthUnit(e.Component); } catch { }
                        if (healthUnit != null && ReferenceEquals(healthUnit, npc))
                            return !(_roomEnterReported.Contains(kv.Key) || _localTeleportedIn.Contains(kv.Key));
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>TB-D: CLIENT — the local player just opened a boss's own opening dialog (Terrorbaum) natively. Keep this
        /// (navigable) dialog; ask the host to mirror it to the OTHER ends so everyone sees the same dialogue. The host opens
        /// its own copy + broadcasts "Dialog:&lt;id&gt;"; this originating client dedups the echo via _bossOwnDialogLocallyOpen.
        /// No blocking (so the interactor can always pick the fight option). No-op off-client / for the mirror open.</summary>
        public static void OnLocalBossOwnDialogInteract(object npc)
        {
            try
            {
                if (!Enabled || npc == null || NetGameplaySyncBridge.BossMode != NetMode.Client) return;
                bool applyingMirror; lock (_lock) { applyingMirror = _applyingHostDialogOpen; }
                if (applyingMirror) return; // this IS the host-driven mirror open — don't echo it back as a request
                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (!joined) return;

                // TB-D (root fix): resolve + register the boss from the interacted NPC (its encounter isn't registered until
                // TriggerFight, too late for the pre-fight dialog). The hierarchy scan is bounded to the NPC's boss subtree.
                if (!TryResolveAndRegisterBossOwnDialog(npc, out string key, out var adapter, out var component)) return;
                if (SafeStarted(adapter, component)) return; // already fighting — no opening dialog to sync

                bool firstOpen; lock (_lock) { firstOpen = _bossOwnDialogLocallyOpen.Add(key); }
                if (firstOpen && TryBuildContext(out var ctx, out _))
                {
                    var msg = BuildDialogCommit(key, component, in ctx, "open");
                    Plugin.Log.Info($"[BossDialogSync] client opened boss dialog → request host mirror {msg.ToCompact()}");
                    NetGameplaySyncBridge.SendClientBossDialogCommitRequest(msg);
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDialogSync] OnLocalBossOwnDialogInteract failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // ================================================================== PF (Plan B): dialog-close-gated fight start

        /// <summary>Phase PF (Plan B): the dialog-flow hook saw a BOSS Npc open its dialog. If it belongs to a gated
        /// encounter (its dialog speaker == the boss health unit), remember it so the matching dialog CLOSE can be read
        /// as the fight-start commit. Cheap registry scan; no-op for non-gated bosses. Never throws.</summary>
        public static void NotifyBossDialogOpened(object npc)
        {
            try
            {
                if (!Enabled || !GateFightActive || npc == null) return;
                NetMode mode = NetGameplaySyncBridge.BossMode;
                if (mode != NetMode.Host && mode != NetMode.Client) return;
                string? key = null;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        try { if (!e.Adapter.GatesFightOnDialogClose(e.Component)) continue; } catch { continue; }
                        object? healthUnit = null; try { healthUnit = e.Adapter.GetHealthUnit(e.Component); } catch { }
                        if (healthUnit != null && ReferenceEquals(healthUnit, npc)) { key = kv.Key; break; }
                    }
                    if (key != null) _dialogOpenKey = key;
                }
                if (key != null && LogOn)
                    Plugin.Log.Info($"[BossFightGate] boss intro dialog opened key={key} (awaiting dismissal to commit fight)");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossFightGate] NotifyBossDialogOpened failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>Phase PF (Plan B): the dialog controller closed its active speakable (null). If a gated boss intro
        /// dialog was open on THIS end, treat the close as the in-room player's fight-start commit. Never throws.</summary>
        public static void NotifyDialogClosed()
        {
            try
            {
                if (!Enabled || !GateFightActive) return;
                string? key; lock (_lock) { key = _dialogOpenKey; _dialogOpenKey = null; }
                if (key == null) return;
                OnLocalBossDialogClosed(key);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossFightGate] NotifyDialogClosed failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>An in-room player dismissed the gated boss's intro dialog on THIS end. Host: commit the fight
        /// authoritatively (start + broadcast). Client: report the dismissal to the host (which then broadcasts).</summary>
        private static void OnLocalBossDialogClosed(string key)
        {
            lock (_lock) { if (_fightCommitted.Contains(key)) return; } // fight already committed — further closes are no-ops
            if (!TryFindLocalEncounter(key, out var adapter, out var component)) return;
            try { if (!adapter.GatesFightOnDialogClose(component)) return; } catch { return; }

            // The boss may already be started even if _fightCommitted was cleared by a level-step refresh (Log134): a
            // late intro re-opens then closes the dialog on a boss whose fight already began. Don't re-commit it.
            if (SafeStarted(adapter, component))
            {
                if (LogOn) Plugin.Log.Info($"[BossFightGate] dialog close ignored — fight already started key={key}");
                return;
            }

            NetMode mode = NetGameplaySyncBridge.BossMode;
            if (mode == NetMode.Host)
            {
                Plugin.Log.Info($"[BossFightGate] host dialog dismissed → committing fight key={key}");
                CommitFightStart(key, adapter, component, "host-dialog-close");
                return;
            }
            if (mode == NetMode.Client)
            {
                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (!joined) return; // not networked: StartFight was never gated, nothing to commit
                lock (_lock) { if (!_fightCommitRequested.Add(key)) return; }
                if (!TryBuildContext(out var ctx, out _)) return;
                var msg = BuildDialogCommit(key, component, in ctx, "client-dialog-close");
                msg.IsFightCommit = true;
                Plugin.Log.Info($"[BossFightGate] client dialog dismissed → request fight commit {msg.ToCompact()}");
                NetGameplaySyncBridge.SendClientBossDialogCommitRequest(msg);
            }
        }

        /// <summary>HOST: apply the fight start locally then broadcast a FIGHT commit so every client starts together.</summary>
        private static void CommitFightStart(string key, IBossEncounterAdapter adapter, object component, string reason)
        {
            CommitFightStartLocal(key, adapter, component, reason);
            lock (_lock) { if (!_fightCommitBroadcast.Add(key)) return; }
            if (!TryBuildContext(out var ctx, out _)) return;
            var msg = BuildDialogCommit(key, component, in ctx, reason);
            msg.IsFightCommit = true;
            Plugin.Log.Info($"[BossFightGate] host broadcasting FIGHT commit {msg.ToCompact()}");
            NetGameplaySyncBridge.BroadcastHostBossDialogCommit(msg);
        }

        /// <summary>Start the gated fight on THIS end: invoke the real StartFight under the reentry guard (so the gate
        /// lets it through), close any lingering boss dialog (FF14: dialogs are removed once the fight starts), and mark
        /// the encounter committed. Idempotent per key. Never throws.</summary>
        private static bool CommitFightStartLocal(string key, IBossEncounterAdapter adapter, object component, string reason)
        {
            lock (_lock) { if (!_fightCommitted.Add(key)) return false; _dialogSessionActive.Remove(key); } // RM-2b: session ended → no more cutscene catch-up
            string startDetail = "already-started";
            BeginApply();
            try
            {
                if (!SafeStarted(adapter, component))
                {
                    // RM-2b: if this end DEFERRED the intro cutscene (out-of-room), the boss never played its appearance
                    // (Introduction), so it would stay hidden/unfightable after StartFight. Run Introduction now so the
                    // boss actually appears — it's idempotent (the boss's own introPlayed guard makes it a no-op on
                    // in-room ends), uses a deterministic pool (GetClosestPool is boss-position based, not player), and the
                    // Cinematic lock it sets is immediately released by StartFight below (net-zero — the out-of-room
                    // player isn't held; only a brief camera turn toward the boss).
                    bool deferred; lock (_lock) { deferred = CutsceneGateActive && !_cutscenePlayed.Contains(key); }
                    if (deferred)
                    {
                        // Suppress the player-facing effects so the forced appearance doesn't drag THIS (out-of-room)
                        // player's camera or lock them — only the boss's own appearance (teleport-to-pool + rise) runs.
                        SetSuppressBossCutscene(true);
                        try { BossReflect.TryInvoke(component, "Introduction", out string introDetail); Plugin.Log.Info($"[BossDialogCutscene] forced boss appearance (out-of-room) key={key}: {introDetail}"); }
                        finally { SetSuppressBossCutscene(false); }
                    }
                    BossReflect.TryInvoke(component, "StartFight", out startDetail);
                }
            }
            finally { EndApply(); }
            // Fight committed → the boss is now vulnerable (clears the pre-fight invulnerability we held via DoneAppearing).
            SetBossInvulnerable(component, false);
            bool finalized = BossDialogReflect.TryFinalizeCurrentDialog(out string dlgDetail);
            Plugin.Log.Info($"[BossFightGate] committed fight start key={key} reason={reason} start[{startDetail}] dialogClosed={finalized}({dlgDetail})");

            // PF-ArmDefer (issue 1): the boss's intro arm was blocked during the dialog (OnLocalIntroArmSpawn). Now that
            // the fight is committed, replay it once — vanilla timing (the arm appears at fight start, not during the
            // dialog). Runs under the reentry guard so its SpawnArm passes the gate. Idempotent per key. On the host the
            // replayed arm flows through the RT3-A pipeline + broadcasts; on the client the replayed arm binds to it.
            if (DeferIntroArmActive)
            {
                bool defers = false; try { defers = adapter.DefersIntroArmUntilCommit(component); } catch { }
                if (defers)
                {
                    bool firstReplay; lock (_lock) { firstReplay = _introArmReplayed.Add(key); }
                    if (firstReplay)
                    {
                        // An end that forced the intro just above (out of room) has only now started spawning the arms
                        // the replay needs, so the replay may have to wait for them (TickPendingIntroArms).
                        var pending = new PendingIntroArm
                        {
                            Key = key, Adapter = adapter, Component = component,
                            GiveUpAt = Time.realtimeSinceStartup + IntroArmReadyTimeoutSeconds,
                        };
                        if (!TryReplayPendingIntroArm(pending, "at commit"))
                            lock (_lock) { _pendingIntroArms.Add(pending); }
                    }
                }
            }
            return true;
        }

        // PF-ArmDefer: deferred intro arms whose replay is waiting for the boss's own arms to finish spawning.
        private sealed class PendingIntroArm
        {
            public string Key = ""; public IBossEncounterAdapter Adapter = null!; public object Component = null!;
            public float GiveUpAt; public float NextTryAt;
        }
        private static readonly List<PendingIntroArm> _pendingIntroArms = new List<PendingIntroArm>();
        private const float IntroArmReadyTimeoutSeconds = 10f;
        private const float IntroArmPollSeconds = 0.25f;

        /// <summary>Replay a deferred intro arm once the boss can spawn it. Returns true when the entry is finished
        /// (replayed, failed, or given up) and false while it should keep waiting.</summary>
        private static bool TryReplayPendingIntroArm(PendingIntroArm p, string when)
        {
            float now = Time.realtimeSinceStartup;
            if (!(p.Component is UnityEngine.Object uo) || uo == null) return true; // boss gone (level change)
            bool ready = false; try { ready = p.Adapter.IsIntroArmReady(p.Component); } catch { }
            if (!ready)
            {
                if (now < p.GiveUpAt) { p.NextTryAt = now + IntroArmPollSeconds; return false; }
                Plugin.Log.Warn($"[BossArmDefer] gave up on the intro arm key={p.Key}: the boss's arms were not spawned within {IntroArmReadyTimeoutSeconds:0}s");
                return true;
            }
            BeginApply();
            bool armed; string armDetail;
            try { armed = p.Adapter.TryReplayIntroArm(p.Component, out armDetail); }
            catch (Exception ex) { armed = false; armDetail = $"ex {ex.GetType().Name}: {ex.Message}"; }
            finally { EndApply(); }
            Plugin.Log.Info($"[BossArmDefer] replayed intro arm {when} key={p.Key} ok={armed} ({armDetail})");
            return true;
        }

        private static void TickPendingIntroArms()
        {
            List<PendingIntroArm>? due = null;
            lock (_lock)
            {
                if (_pendingIntroArms.Count == 0) return;
                float now = Time.realtimeSinceStartup;
                for (int i = _pendingIntroArms.Count - 1; i >= 0; i--)
                {
                    if (_pendingIntroArms[i].NextTryAt > now) continue;
                    (due ??= new List<PendingIntroArm>()).Add(_pendingIntroArms[i]);
                    _pendingIntroArms.RemoveAt(i);
                }
            }
            if (due == null) return;
            foreach (var p in due)
            {
                try { TickPendingIntroArm(p); }
                catch (Exception ex) { Plugin.Log.Warn($"[BossArmDefer] pending intro arm failed key={p.Key}: {ex.GetType().Name}: {ex.Message}"); }
            }
        }

        private static void TickPendingIntroArm(PendingIntroArm p)
        {
            bool terminal, loopStarted;
            lock (_lock) { terminal = _terminalDead.Contains(p.Key); loopStarted = _cousinFightLoopStarted.Contains(p.Key); }
            // A dead boss gets no arm, and once Submerge/Reappear run the fight loop spawns its own arms.
            if (terminal || loopStarted)
            {
                Plugin.Log.Info($"[BossArmDefer] dropped the pending intro arm key={p.Key} ({(terminal ? "boss dead" : "fight loop already running")})");
                return;
            }
            if (!TryReplayPendingIntroArm(p, "after the arms spawned"))
                lock (_lock) { _pendingIntroArms.Add(p); }
        }

        /// <summary>True while this end holds a dialog-gated boss's StartFight back until the dialog-close fight commit.</summary>
        private static bool IsAwaitingFightCommit(string key, IBossEncounterAdapter adapter, object component)
        {
            if (!GateFightActive) return false;
            bool gated = false; try { gated = adapter.GatesFightOnDialogClose(component); } catch { }
            if (!gated) return false;
            lock (_lock) { return !_fightCommitted.Contains(key); }
        }

        // PF-ArmDefer: encounters whose deferred intro arm we have already replayed at commit. Prevents a double replay
        // and lets the gate block a late-client's trailing behavior-tree intro arm (the duplicate of our replay).
        private static readonly HashSet<string> _introArmReplayed = new HashSet<string>();

        private static bool IsDeclaredDiscreteEvent(IBossEncounterAdapter adapter, string? eventName)
        {
            if (string.IsNullOrEmpty(eventName)) return false;
            string[]? declared = null; try { declared = adapter.DiscreteEventMethods; } catch { }
            return declared != null && Array.IndexOf(declared, eventName) >= 0;
        }

        private static void MarkCousinFightLoopStarted(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_lock) { _cousinFightLoopStarted.Add(key); }
        }

        /// <summary>PF-ArmDefer (issue 1) PREFIX for a deferred-intro-arm boss's arm spawn (Cousin.SpawnArm). Returns
        /// false to BLOCK the behavior-tree INTRO arm (which co-op's no-pause lets fire DURING the dialog); the real arm
        /// is replayed at the dialog-close fight commit (CommitFightStartLocal → TryReplayIntroArm). Mid-fight Reappear
        /// arms (after the fight loop has begun) and our own commit replay (under the reentry guard) run normally.</summary>
        public static bool OnLocalIntroArmSpawn(object component)
        {
            try
            {
                if (!Enabled || component == null || !DeferIntroArmActive) return true;
                if (InReentry) return true; // our commit replay (or any host-applied step) — allow

                var adapter = ResolveAdapter(component);
                if (adapter == null) return true;
                bool defers = false; try { defers = adapter.DefersIntroArmUntilCommit(component); } catch { }
                if (!defers) return true;

                NetMode mode = NetGameplaySyncBridge.BossMode;
                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (mode != NetMode.Host && !(mode == NetMode.Client && joined)) return true; // not networked

                if (!TryGetEncounterKeyForBoss(component, out string key, out _)) return true;

                bool loopStarted, terminal;
                lock (_lock) { loopStarted = _cousinFightLoopStarted.Contains(key); terminal = _terminalDead.Contains(key); }
                // Reappear arm (fight loop running) or a dying boss — let the native arm run.
                if (loopStarted || terminal) return true;

                // Pre-fight INTRO arm: defer it. Blocked here, replayed at the dialog-close fight commit.
                if (LogOn) Plugin.Log.Info($"[BossArmDefer] blocked intro arm (deferred to fight commit) key={key} mode={mode}");
                return false;
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossArmDefer] OnLocalIntroArmSpawn failed: {ex.GetType().Name}: {ex.Message}"); return true; }
        }

        // ================================================================== RM (room-membership substrate)

        /// <summary>Phase RM: THIS end's local player crossed into the boss room. Host: record itself + broadcast. Client:
        /// report to the host (which aggregates the authoritative set). Once per encounter per end. Never throws.</summary>
        private static void ReportLocalRoomEntry(string key, in BossEncounterContext ctx, string source, NetMode mode)
        {
            try
            {
                lock (_lock) { if (!_roomEnterReported.Add(key)) return; }
                TryCatchUpCutscene(key); // RM-2b: late entrant walked in while the dialog session is active → catch up the cutscene
                if (mode == NetMode.Host)
                {
                    MarkInRoom(key, HostPlayerId, source);
                }
                else // client joined
                {
                    var msg = new NetClientRoomEnter
                    {
                        EncounterKey = key, ChapterName = ctx.ChapterName, LevelIndex = ctx.LevelIndex,
                        HasSeed = ctx.HasSeed, Seed = ctx.Seed, EntrySource = source, Timestamp = Time.realtimeSinceStartup,
                    };
                    Plugin.Log.Info($"[RoomMembership] client reporting local room entry {msg.ToCompact()}");
                    NetGameplaySyncBridge.SendClientRoomEnter(msg);
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[RoomMembership] ReportLocalRoomEntry failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        public static void HandleClientRoomEnter(NetClientRoomEnter msg, string peerId)
        {
            try
            {
                if (!Enabled || !RoomMembershipActive || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                if (!TryBuildContext(out var ctx, out _) || !string.Equals(ctx.ChapterName, msg.ChapterName, StringComparison.Ordinal)
                    || ctx.LevelIndex != msg.LevelIndex || (ctx.HasSeed && msg.HasSeed && ctx.Seed != msg.Seed))
                {
                    if (LogOn) Plugin.Log.Warn($"[RoomMembership] host reject room-enter from {peerId}: run mismatch req={msg.ChapterName}:{msg.LevelIndex} host={ctx.ChapterName}:{ctx.LevelIndex}");
                    return;
                }
                MarkInRoom(msg.EncounterKey, peerId, "client:" + (msg.EntrySource ?? ""));
            }
            catch (Exception ex) { Plugin.Log.Warn($"[RoomMembership] HandleClientRoomEnter failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        public static void HandleHostRoomMembership(NetHostRoomMembership msg)
        {
            EnsureRunScope(); // #20: roll before this message records anything for the level
            try
            {
                if (!Enabled || !RoomMembershipActive || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Client) return;
                lock (_lock) { _roomMembersClientView[msg.EncounterKey] = new HashSet<string>(msg.PlayerIds ?? System.Array.Empty<string>()); }
                if (LogOn) Plugin.Log.Info($"[RoomMembership] client received {msg.ToCompact()}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[RoomMembership] HandleHostRoomMembership failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST: add a player to a boss room's in-room set; on change, log + broadcast the new set.</summary>
        private static void MarkInRoom(string key, string playerId, string source)
        {
            bool changed; string members;
            lock (_lock)
            {
                if (!_roomMembers.TryGetValue(key, out var set)) { set = new HashSet<string>(); _roomMembers[key] = set; }
                changed = set.Add(playerId);
                members = string.Join(",", set);
            }
            if (!changed) return;
            Plugin.Log.Info($"[RoomMembership] host in-room += {playerId} (src={source}) key={key} members=[{members}]");
            BroadcastRoomMembership(key);
        }

        private static void BroadcastRoomMembership(string key)
        {
            if (NetGameplaySyncBridge.BossMode != NetMode.Host) return;
            if (!TryBuildContext(out var ctx, out _)) return;
            string[] ids; lock (_lock) { ids = _roomMembers.TryGetValue(key, out var set) ? set.ToArray() : System.Array.Empty<string>(); }
            var msg = new NetHostRoomMembership
            {
                EncounterKey = key, ChapterName = ctx.ChapterName, LevelIndex = ctx.LevelIndex,
                HasSeed = ctx.HasSeed, Seed = ctx.Seed, PlayerIds = ids, Timestamp = Time.realtimeSinceStartup,
            };
            NetGameplaySyncBridge.BroadcastHostRoomMembership(msg);
        }

        /// <summary>Phase RM API (for future consumers — dialog cutscene scoping, arena lockdown): is the given player id
        /// in-room for this encounter? Host reads its authoritative set; a client reads the last host-broadcast set.</summary>
        public static bool IsPlayerInRoom(string key, string playerId)
        {
            lock (_lock)
            {
                var src = NetGameplaySyncBridge.BossMode == NetMode.Host ? _roomMembers : _roomMembersClientView;
                return src.TryGetValue(key, out var set) && set.Contains(playerId);
            }
        }

        /// <summary>Phase RM API: snapshot of the in-room player ids for this encounter (host authoritative / client view).</summary>
        public static string[] GetRoomMembers(string key)
        {
            lock (_lock)
            {
                var src = NetGameplaySyncBridge.BossMode == NetMode.Host ? _roomMembers : _roomMembersClientView;
                return src.TryGetValue(key, out var set) ? set.ToArray() : System.Array.Empty<string>();
            }
        }

        public static void HandleHostBossDialogCommit(NetBossDialogCommit msg)
        {
            EnsureRunScope(); // #20: roll before this message records anything for the level
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Client) return;
                if (LogOn) Plugin.Log.Info($"[BossDialogCommit] client received {msg.ToCompact()}");

                // Phase PF (Plan B): host FIGHT commit (an in-room player dismissed the dialog) → start the gated fight
                // locally + close any lingering boss dialog. Handled before the INTRO dedup below (same encounter key).
                if (msg.IsFightCommit)
                {
                    if (!TryFindLocalEncounter(msg.EncounterKey, out var fAdapter, out var fComp))
                    {
                        BossEncounterNotFound++;
                        Plugin.Log.Warn($"[BossFightGate] client has no encounter for host fight-commit key={msg.EncounterKey}; candidates: {DescribeCandidates()}");
                        return;
                    }
                    Plugin.Log.Info($"[BossFightGate] client received host fight-commit {msg.ToCompact()}");
                    CommitFightStartLocal(msg.EncounterKey, fAdapter, fComp, "host-fight-commit");
                    return;
                }

                lock (_lock) { if (!_dialogCommitApplied.Add(msg.EncounterKey)) { if (LogOn) Plugin.Log.Info($"[BossDialogCommit] already applied key={msg.EncounterKey}"); return; } }

                if (!TryFindLocalEncounter(msg.EncounterKey, out var adapter, out var component))
                {
                    BossEncounterNotFound++;
                    Plugin.Log.Warn($"[BossDialogCommit] client has no local encounter for key={msg.EncounterKey}; candidates: {DescribeCandidates()}");
                    return;
                }

                // DUAL-PATH DEDUP (LD-Sandstorm / F4 foundation): for a dialog boss the host pairs the dialog-commit
                // broadcast with a BossEncounterStart broadcast (see the host gate: BroadcastStartOnce + then
                // BroadcastDialogCommitOnce), so a client receives BOTH and each would apply the boss start. _appliedStart
                // is the shared "start applied" gate — whichever path (this one or HandleHostBossEncounterStart) wins the
                // Add drives the start; the loser must NOT re-run the intro/start apply (that re-fires the native intro
                // chain and, pre-fix, killed the just-opened intro dialog via TryApplyDialogCommit's finalize).
                bool startAlreadyApplied;
                lock (_lock) { startAlreadyApplied = !_appliedStart.Add(msg.EncounterKey); }

                if (!startAlreadyApplied)
                {
                    // Open a continuation window so the StartFight invoked by the commit (and any chain step) is allowed.
                    OpenContinuation(msg.EncounterKey, adapter, component, "HostBossDialogCommit:" + msg.CommitSource);

                    BeginApply();
                    bool ok; string detail;
                    try { ok = ApplyIntroCutsceneGated(msg.EncounterKey, adapter, component, msg, out detail); }
                    finally { EndApply(); }

                    if (ok)
                    {
                        BossDialogCommitApplied++;
                        Plugin.Log.Info($"[BossDialogCommit] applied key={msg.EncounterKey}: {detail} after[{SafeDescribe(adapter, component)}]");
                        try { adapter.OnClientPresentationStart(component); } catch { } // F2: enter combat presentation
                    }
                    else
                    {
                        Plugin.Log.Warn($"[BossDialogCommit] client failed to apply commit key={msg.EncounterKey}: {detail}");
                    }
                }
                else if (LogOn)
                {
                    Plugin.Log.Info($"[BossDialogCommit] start already applied via host-start path key={msg.EncounterKey}; skipping redundant intro apply");
                }

                // Phase PF FAITHFUL INTRO: when on, the client is about to play the boss's REAL intro dialog via its
                // native behavior-tree sequence — so we must NOT remove the dialog interactable or finalize/close the
                // dialog here (that would kill the very dialog we want to show). Removal-after-fight is handled later.
                bool faithful = false; try { faithful = Plugin.Cfg.EnableFaithfulBossIntro.Value; } catch { }
                if (!faithful)
                {
                    // Fix A (root): remove the boss dialog interactable on the client so its local player can never
                    // re-open the boss dialog after the host committed the fight.
                    RemoveDialogInteractableOnce(msg.EncounterKey, adapter, component, "client-commit");

                    // The client's local boss dialog often opens a beat AFTER the commit arrives. Register a short
                    // deferred finalize that Stops the dialog as soon as it appears, so the choice menu can't linger.
                    lock (_lock) { _pendingDialogFinalize.Add(new PendingDialogFinalize { Key = msg.EncounterKey, Until = Time.realtimeSinceStartup + DialogFinalizeWindowSeconds }); }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossDialogCommit] HandleHostBossDialogCommit failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ================================================================== E3: boss phase/state (Witch)

        /// <summary>Called by the host's WitchBossController.ChangePhase postfix to broadcast the new phase/state.</summary>
        public static void OnHostBossPhaseChanged(object component)
        {
            try
            {
                if (!Enabled || component == null || NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                if (InReentry) return; // this ChangePhase was itself host-applied — don't echo
                var adapter = ResolveAdapter(component);
                if (adapter == null || !adapter.ProvidesPhaseState) return;
                if (!TryBuildContext(out var ctx, out var runScope)) return;
                OnLevelChanged(runScope);
                var id = adapter.BuildEncounterId(component, in ctx);
                Register(id.Key, adapter, component);
                BroadcastBossStateFor(id.Key, adapter, component, in ctx, verbose: true);
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossState] OnHostBossPhaseChanged failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>True if the adapter participates in host-authoritative BossState sync (phase and/or health).</summary>
        private static bool ParticipatesInStateSync(IBossEncounterAdapter adapter, object component)
        {
            if (adapter.ProvidesPhaseState) return true;
            try { return adapter.GetHealthUnit(component) != null; } catch { return false; }
        }

        private static void BroadcastBossStateFor(string key, IBossEncounterAdapter adapter, object component, in BossEncounterContext ctx, bool verbose)
        {
            var state = new NetBossState
            {
                EncounterKey = key,
                BossType = component.GetType().Name,
                ChapterName = ctx.ChapterName,
                LevelIndex = ctx.LevelIndex,
                HasSeed = ctx.HasSeed,
                Seed = ctx.Seed,
                Revision = ++_bossStateRevision,
                Timestamp = Time.realtimeSinceStartup,
            };
            adapter.FillBossState(component, state);
            BossStateBroadcast++;
            if (LogOn && verbose)
            {
                string manifest = adapter is WitchBossControllerAdapter wa ? " | " + wa.DescribeAddManifest(component) : "";
                Plugin.Log.Info($"[BossState] host broadcasting {state.ToCompact()}{manifest}");
            }
            NetGameplaySyncBridge.BroadcastHostBossState(state);
        }

        // Phase 5.4-E4.2: periodic host health/state broadcast for ALL active bosses (not just Witch ChangePhase).
        // This is what gives the Client a synced boss health bar + death. Throttled; only started bosses.
        private static float _nextBossStateBroadcast;
        private static float _nextBossStateClientLog;
        private static int _lastLoggedClientPhase = -999;
        private static void TickHostBossStateBroadcast()
        {
            if (NetGameplaySyncBridge.BossMode != NetMode.Host) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextBossStateBroadcast) return;
            _nextBossStateBroadcast = now + BossStateBroadcastInterval;
            if (!TryBuildContext(out var ctx, out _)) return;

            List<KeyValuePair<string, Entry>> snapshot;
            lock (_lock) { snapshot = _registry.ToList(); }
            foreach (var kv in snapshot)
            {
                var e = kv.Value;
                if (!(e.Component is UnityEngine.Object uo) || uo == null) continue;
                try
                {
                    lock (_lock) { if (_terminalDead.Contains(kv.Key)) continue; } // dead — stop pushing state
                    if (!ParticipatesInStateSync(e.Adapter, e.Component)) continue;
                    if (!SafeStarted(e.Adapter, e.Component)) continue; // only sync once the fight is live
                    // Attach the boss bar on the HOST too (Log124/125 regression): for Cousin the vanilla bar attach is
                    // an intro-animation event, which used to fire because the host's physical trigger re-ran the intro.
                    // The host re-entry guard now blocks that re-run, so attach explicitly here, once, mirroring the
                    // client path (TryAttachBossBar = AttachToBossUI; the once-guard prevents the onHealthChange leak).
                    bool firstAttach; lock (_lock) { firstAttach = _bossUiAttached.Add(kv.Key); }
                    if (firstAttach && e.Adapter.TryAttachBossBar(e.Component) && LogOn)
                        Plugin.Log.Info($"[BossState] host attached boss bar key={kv.Key}");
                    BroadcastBossStateFor(kv.Key, e.Adapter, e.Component, in ctx, verbose: false);
                }
                catch { }
            }
        }

        public static void HandleHostBossState(NetBossState state)
        {
            EnsureRunScope(); // #20: roll before this message records anything for the level
            try
            {
                if (!Enabled || state == null || NetGameplaySyncBridge.BossMode != NetMode.Client) return;
                if (LogOn) Plugin.Log.Info($"[BossState] client received {state.ToCompact()}");

                if (!TryFindLocalEncounter(state.EncounterKey, out var adapter, out var component))
                {
                    BossEncounterNotFound++;
                    Plugin.Log.Warn($"[BossState] client has no local encounter for key={state.EncounterKey}; candidates: {DescribeCandidates()}");
                    return;
                }
                if (!ParticipatesInStateSync(adapter, component)) return; // health-only bosses participate too

                // Attach the boss bar ONCE (Attach re-subscribes onHealthChange each call). This is what makes the
                // Client actually show a boss health bar ("客户端没出血条"). Then apply writes HP + fires the bar event.
                bool firstForKey;
                lock (_lock) { firstForKey = _bossUiAttached.Add(state.EncounterKey); }
                if (firstForKey && adapter.TryAttachBossBar(component) && LogOn)
                    Plugin.Log.Info($"[BossState] client attached boss bar key={state.EncounterKey}");

                BeginApply();
                bool ok; string detail;
                try { ok = adapter.TryApplyBossState(component, state, out detail); }
                finally { EndApply(); }

                if (ok)
                {
                    BossStateApplied++;
                    // Throttle the (0.4s) health stream to a readable cadence, but always log a phase change.
                    bool phaseChanged = state.PhaseIndex != _lastLoggedClientPhase;
                    _lastLoggedClientPhase = state.PhaseIndex;
                    float now = Time.realtimeSinceStartup;
                    if (LogOn && (phaseChanged || now >= _nextBossStateClientLog))
                    {
                        _nextBossStateClientLog = now + 1.5f;
                        Plugin.Log.Info($"[BossState] client applied key={state.EncounterKey} hp={(state.HasHealth ? $"{state.CurrentHealth:0}/{state.MaxHealth:0}" : "?")} phase={state.PhaseIndex}: {detail}");
                    }
                }
                else
                {
                    Plugin.Log.Warn($"[BossState] client failed to apply state key={state.EncounterKey}: {detail}");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossState] HandleHostBossState failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ================================================================== F: BossDamageAuthority

        /// <summary>CLIENT: called from the Npc.ReceiveDamage prefix when the normal puppet/roster hit path did NOT
        /// claim this hit. If the hit Unit is a registered boss's target (main body this phase), route the hit to the
        /// Host through the real boss damage pipeline and suppress local damage (return true). Never throws.</summary>
        /// <summary>RS-7: true when <paramref name="unit"/> is a registered boss's hit target whose damage the game passes
        /// on to a separate health unit (a Witch phase body → the main witch, through <c>OnDamageMainWitch</c>). Only the
        /// health unit's loss is the boss's damage; run stats count that one.</summary>
        public static bool ForwardsDamageToSeparateHealth(object unit)
        {
            if (!Enabled || unit == null) return false;
            try
            {
                lock (_lock)
                {
                    if (_registry.Count == 0) return false;
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        string? role = null;
                        try { role = e.Adapter.ResolveHitTargetRole(e.Component, unit); } catch { }
                        if (role == null) continue;
                        object? health = null;
                        try { health = e.Adapter.GetHealthUnit(e.Component); } catch { }
                        return health != null && !ReferenceEquals(health, unit);
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool TryClientBossHit(object hitUnit, float damage, int damageTypeInt, object? source, object[]? args = null)
        {
            try
            {
                if (!Enabled || hitUnit == null || damage <= 0f) return false;
                try { if (!Plugin.Cfg.EnableBossDamageAuthority.Value) return false; } catch { return false; }
                if (NetGameplaySyncBridge.BossMode != NetMode.Client) return false;
                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (!joined) return false;

                // Find which registered boss this hit belongs to (by target role).
                IBossEncounterAdapter? adapter = null; object? component = null; string? role = null; string key = "";
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (!(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        string? r = null;
                        try { r = e.Adapter.ResolveHitTargetRole(e.Component, hitUnit); } catch { }
                        if (r != null) { adapter = e.Adapter; component = e.Component; role = r; key = kv.Key; break; }
                    }
                }
                if (adapter == null || component == null || role == null) return false;
                // #25: damage that isn't this player's (a barrel or hazard going off on this end) is the host's to
                // simulate. Checked before the body branch too, so it never feeds the Terrorbaum bullet absorb.
                if (NetGameplayProbeManager.ShouldSwallowNonPlayerBossDamage(source, key, role)) return true;
                // TB-DMG: sentinel "body" = a hit outside the boss's native damage window (Terrorbaum body shot / the
                // first, pre-eye-window ReceiveDamage of an eye pellet). Vanilla rejects it locally (invulnerable), so
                // swallow it with no host request — anything else would per-pellet spam the host with doomed requests.
                if (role == "body")
                {
                    _bodySwallowCount++;
                    float bnow = Time.realtimeSinceStartup;
                    if (bnow - _lastBodySwallowLogAt >= 5f)
                    {
                        _lastBodySwallowLogAt = bnow;
                        Plugin.Log.Info($"[BossDamage] client swallowed {_bodySwallowCount} outside-window body hit(s) key={key} (eye window never open? check isTransitioning/fightStarted)");
                    }
                    // TB-ABSORB2: these swallowed body hits are exactly what feeds the tree's bullet-absorb on the
                    // host for its own player. Batch them (with the local projectile identity) and report — the flush
                    // in the client Tick sends one summary per window; the host replays AbsorbPlayerBullet.
                    TerrorbaumMechanicSync.ClientNoteBodyHit(key, component, damage, damageTypeInt);
                    return true;
                }
                lock (_lock) { if (_terminalDead.Contains(key)) return true; } // boss is dead — suppress local damage, don't request

                // HR-1b: the hit travels as a ClientHitRequest (BossRole) with the full hit input, and the host settles
                // it through the same RemoteHitResolver as every other client hit.
                string bossType = component.GetType().Name, rootName = BossReflect.RootName(component), hitRole = role;
                if (!NetGameplayProbeManager.SendTargetedHit(NetHitTargetKind.BossRole, hitUnit, damage, args,
                        r => { r.EncounterKey = key; r.BossType = bossType; r.RootName = rootName; r.TargetRole = hitRole; }))
                    return false;
                BossHitClientSent++;
                if (LogOn) Plugin.Log.Info($"[BossDamage] client hit local target={BossReflect.RootName(hitUnit)} -> host key={key} role={role} dmg={damage:0.0}");
                return true; // suppress local damage; host owns the result
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossDamage] TryClientBossHit failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        /// <summary>CLIENT (Tick): report the batched swallowed body hits (TB-ABSORB2) as ONE absorb-feed request on
        /// the normal boss-hit channel — the role string carries count + projectile identity, Damage/DamageTypeInt the
        /// per-pellet hit. Never throws.</summary>
        private static void FlushClientAbsorbBatch()
        {
            try
            {
                if (!TerrorbaumMechanicSync.TryFlushClientAbsorb(out string key, out object component, out string role, out float dmg, out int dtype)) return;
                if (!Enabled || component == null) return;
                try { if (!Plugin.Cfg.EnableBossDamageAuthority.Value) return; } catch { return; }
                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (!joined) return;
                lock (_lock) { if (_terminalDead.Contains(key)) return; }
                if (!TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) return;
                var req = new NetClientBossHitRequest
                {
                    EncounterKey = key, BossType = component.GetType().Name, RootName = BossReflect.RootName(component),
                    ChapterName = chap, LevelIndex = lvl, HasSeed = hasSeed, Seed = seed,
                    TargetRole = role, Damage = dmg, DamageTypeInt = dtype,
                    RequestSeq = ++_bossHitSeq, SentAt = Time.realtimeSinceStartup,
                };
                BossHitClientSent++;
                if (LogOn) Plugin.Log.Info($"[BossDamage] client absorb batch -> host {req.ToCompact()}");
                NetGameplaySyncBridge.SendClientBossHitRequest(req);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossDamage] FlushClientAbsorbBatch failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST: TB-ABSORB2 absorb-feed reports — the batched body hits a client swallowed against Terrorbaum's
        /// standing invulnerability, replayed into the tree's native bullet absorb. Since HR-1b this message carries no
        /// damage hit; those travel as ClientHitRequest (BossRole).</summary>
                public static void HandleClientBossHitRequest(NetClientBossHitRequest req, string peerId)
        {
            try
            {
                if (!Enabled || req == null || NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                try { if (!Plugin.Cfg.EnableBossDamageAuthority.Value) return; } catch { return; }
                BossHitHostRecv++;

                // HR-1b: this channel now carries only TB-ABSORB2's batched absorb-feed reports. Damage hits arrive as
                // ClientHitRequest (BossRole) and are settled in SettleClientBossHit. Counted, not logged per packet:
                // a peer sending these is malformed or hostile, and a line each would be a log flood.
                if (req.TargetRole == null || !req.TargetRole.StartsWith("absorb:", StringComparison.Ordinal))
                {
                    BossHitHostRejected++;
                    return;
                }
                // The same per-peer arrival budget every client hit draws from.
                if (!RemoteHitResolver.ConsumePeerBudget(peerId)) { BossHitHostRejected++; return; }
                if (!TryBuildContext(out var ctx, out _) || !string.Equals(ctx.ChapterName, req.ChapterName, StringComparison.Ordinal)
                    || ctx.LevelIndex != req.LevelIndex || (ctx.HasSeed && req.HasSeed && ctx.Seed != req.Seed))
                {
                    BossHitHostRejected++;
                    Plugin.Log.Warn($"[BossDamage] host REJECT absorb from {peerId}: run mismatch req={req.ChapterName}:{req.LevelIndex} host={ctx.ChapterName}:{ctx.LevelIndex}");
                    return;
                }
                if (!TryFindLocalEncounter(req.EncounterKey, out var adapter, out var component))
                {
                    BossHitHostRejected++;
                    Plugin.Log.Warn($"[BossDamage] host REJECT absorb from {peerId}: no encounter key={req.EncounterKey} (missingEncounter)");
                    return;
                }
                // TB-ABSORB2: not a damage hit — a batched absorb-feed report for body hits the client swallowed.
                // Replay the native AbsorbPlayerBullet so the tree's volley/sky queue counts every player's bullets.
                bool fed = TerrorbaumMechanicSync.HostAbsorbFeed(component, req.TargetRole, req.Damage, req.DamageTypeInt, out string ad);
                if (fed) { BossHitHostApplied++; Plugin.Log.Info($"[BossDamage] host ABSORB feed from {peerId} key={req.EncounterKey} {ad}"); }
                else { BossHitHostRejected++; Plugin.Log.Info($"[BossDamage] host absorb feed skipped from {peerId} key={req.EncounterKey} reason={ad}"); }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossDamage] HandleClientBossHitRequest failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>HR-1b (HOST): settle a client's hit on a registered boss's role target. The role resolves to the real
        /// Unit; the adapter may wrap the game's ReceiveDamage in a native gate (Terrorbaum's eye window); the game then
        /// decides the hit through <see cref="RemoteHitResolver"/>, which drives the boss mechanic (onDamageRecieved)
        /// exactly as the host's own hit would — without the host's player standing in as the source.</summary>
        public static NetHostHitResult SettleClientBossHit(NetClientHitRequest req, NetHitInput hit, string peerId)
        {
            var rejected = NetGameplayProbeManager.RejectedResult(req);
            try
            {
                if (!Enabled || NetGameplaySyncBridge.BossMode != NetMode.Host) return rejected;
                try { if (!Plugin.Cfg.EnableBossDamageAuthority.Value) return rejected; } catch { return rejected; }
                BossHitHostRecv++;

                if (string.IsNullOrEmpty(req.TargetRole) || req.TargetRole.StartsWith("absorb:", StringComparison.Ordinal))
                {
                    BossHitHostRejected++;
                    return rejected;
                }
                if (!TryFindLocalEncounter(req.EncounterKey, out var adapter, out var component))
                {
                    BossHitHostRejected++;
                    Plugin.Log.Warn($"[BossDamage] host REJECT hit from {peerId}: no encounter key={req.EncounterKey} (missingEncounter)");
                    return rejected;
                }
                object? target = null;
                try { target = adapter.ResolveHostTargetForRole(component, req.TargetRole); } catch { }
                if (target is not Unit unit || unit == null)
                {
                    BossHitHostRejected++;
                    // Include the Host's current state so a 'wrongRole' can be told apart from phase desync (Witch: the
                    // role names a phase whose witch the Host hasn't entered yet / already left) vs a real bad role.
                    Plugin.Log.Warn($"[BossDamage] host REJECT hit from {peerId}: role '{req.TargetRole}' resolved no target (wrongRole) key={req.EncounterKey} hostState[{SafeDescribe(adapter, component)}]");
                    return rejected;
                }

                NetGameplayProbeManager.TryReadBossUnitHealth(unit, out float before, out float maxHp);
                // The MAIN health unit may differ from the hit target (Witch: phase witchUnit forwards to witchMainUnit
                // via OnDamageMainWitch). Read it before/after so the main health drop is observable even when the hit
                // target is a forwarding phase witch. For Lucia/Cousin the health unit == target, so this is identical.
                object? healthUnit = null;
                try { healthUnit = adapter.GetHealthUnit(component); } catch { }
                bool sepHealth = healthUnit != null && !ReferenceEquals(healthUnit, unit);
                float mainBefore = 0f, mainMax = 0f;
                if (sepHealth) NetGameplayProbeManager.TryReadBossUnitHealth(healthUnit, out mainBefore, out mainMax);

                // A dead boss target takes no hit: vanilla's dead-unit section can burst a non-boss body, and a hit in
                // flight across the boss's death must not reach it.
                if (!unit.IsAlive)
                {
                    BossHitHostRejected++;
                    return new NetHostHitResult { RequestSeq = req.RequestSeq, Outcome = NetHitOutcome.TargetDead, DamageType = hit.DamageType, ShapeId = hit.ShapeId };
                }

                RemoteHitResolver.ReceiveDamageInvoker? invoker = null;
                string gate = "";
                bool open = true;
                int hitPart = hit.ShapeId & 0xFF;
                try { open = adapter.TryGetHostHitInvoker(component, req.TargetRole, unit, hitPart, out invoker, out gate); }
                catch (Exception ex) { open = false; gate = $"invoker threw {ex.GetType().Name}"; }
                if (!open)
                {
                    BossHitHostRejected++;
                    if (LogOn) Plugin.Log.Info($"[BossDamage] host hit from {peerId} key={req.EncounterKey} role={req.TargetRole} declined by gate: {gate}");
                    return new NetHostHitResult
                    {
                        RequestSeq = req.RequestSeq, Outcome = unit.IsAlive ? NetHitOutcome.Invulnerable : NetHitOutcome.TargetDead,
                        DamageType = hit.DamageType, ShapeId = hit.ShapeId, WasAlive = unit.IsAlive,
                    };
                }

                var result = RemoteHitResolver.Resolve(unit, hit, peerId, req.RequestSeq, invoker);

                NetGameplayProbeManager.TryReadBossUnitHealth(unit, out float after, out _);
                float mainAfter = 0f;
                if (sepHealth) NetGameplayProbeManager.TryReadBossUnitHealth(healthUnit, out mainAfter, out _);

                if (result.Outcome == NetHitOutcome.Applied)
                {
                    BossHitHostApplied++;
                    if (LogOn) Plugin.Log.Info($"[BossDamage] host APPLY hit from {peerId} key={req.EncounterKey} role={req.TargetRole} hp={before:0}->{after:0}/{maxHp:0}{(sepHealth ? $" mainHp={mainBefore:0}->{mainAfter:0}/{mainMax:0}" : "")} {result.ToCompact()}");
                    try
                    {
                        // RS-1: attribute the boss's real HP loss (main health when the hit target forwards to a
                        // separate health unit, e.g. Witch phase→main) to this peer for damage-dealt attribution.
                        float dealtDelta = sepHealth ? (mainBefore - mainAfter) : (before - after);
                        object dealtTarget = sepHealth ? healthUnit! : unit;
                        NetRunStatsManager.RecordDamageDealtDelta(peerId, NetRunStatsManager.EntityKey(dealtTarget), dealtDelta);

                        // F2 feedback: tell clients to play the local hit visual (throttled; visual only).
                        bool sendVisual;
                        lock (_lock)
                        {
                            _lastHitVisualAt.TryGetValue(req.EncounterKey, out float last);
                            sendVisual = (Time.realtimeSinceStartup - last) >= HitVisualMinInterval;
                            if (sendVisual) _lastHitVisualAt[req.EncounterKey] = Time.realtimeSinceStartup;
                        }
                        if (sendVisual)
                        {
                            BossHitVisualSent++;
                            NetGameplaySyncBridge.BroadcastHostBossHitVisual(new NetHostBossHitVisual
                            {
                                EncounterKey = req.EncounterKey, BossType = req.BossType, TargetRole = req.TargetRole,
                                TargetUnitId = BossReflect.ReadUnitId(unit), Seq = ++_bossHitVisualSeq,
                            });
                        }
                    }
                    catch (Exception ex) { Plugin.Log.Warn($"[BossDamage] post-apply bookkeeping failed: {ex.Message}"); }
                }
                else
                {
                    BossHitHostRejected++;
                    if (LogOn) Plugin.Log.Info($"[BossDamage] host hit from {peerId} key={req.EncounterKey} role={req.TargetRole} not applied: {result.ToCompact()} hp={before:0}/{maxHp:0}");
                }
                return result;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossDamage] SettleClientBossHit failed: {ex.GetType().Name}: {ex.Message}");
                return rejected;
            }
        }

        // ================================================================== F4: fixed-point discrete events (Cousin pools)

        public static int BossDiscreteSent;
        public static int BossDiscreteApplied;
        public static int BossDiscreteClientSelfFired;
        public static int BossDeathBroadcast;
        public static int BossDeathApplied;
        private static int _bossDiscreteSeq;
        // F4 death: encounters whose boss has died (terminal). Suppresses further hits + state broadcast. Per-run.
        private static readonly HashSet<string> _terminalDead = new HashSet<string>();
        // PF-ArmDefer: encounters whose fight loop has begun (a Submerge/Reappear/MoveToNewPool fired). After this, a
        // Cousin SpawnArm is a mid-fight Reappear arm and must NOT be deferred — only the pre-fight INTRO arm is.
        private static readonly HashSet<string> _cousinFightLoopStarted = new HashSet<string>();

        /// <summary>PREFIX for fixed-point discrete methods. Returns false to BLOCK the Client's own behaviour-tree
        /// call (LogOutput30 proved the client self-drives Submerge/MoveToNewPool/Reappear with its OWN random pool).
        /// The Host runs normally; the Client's mirror runs under the reentry guard (allowed).</summary>
        public static bool OnLocalBossDiscreteEvent_Pre(object component, string eventName)
        {
            try
            {
                if (!Enabled || component == null) return true;
                if (NetGameplaySyncBridge.BossMode != NetMode.Client) return true; // host runs normally
                if (InReentry) return true; // our own host-driven mirror — allow
                bool block = true; try { block = Plugin.Cfg.EnableBossDiscreteEventAuthority.Value; } catch { }
                if (!block) return true;
                BossDiscreteClientSelfFired++;
                if (LogOn) Plugin.Log.Info($"[CousinPool] client BLOCKED local '{eventName}' (host-authoritative; client must not pick its own pool)");
                return false; // block the client's independent pool decision
            }
            catch { return true; }
        }

        /// <summary>Called by the discrete-event postfix patch. HOST: read + broadcast the event so the Client mirrors
        /// the same pool/dig.</summary>
        public static void OnLocalBossDiscreteEvent(object component, string eventName)
        {
            try
            {
                if (!Enabled || component == null) return;
                var adapter = ResolveAdapter(component);
                if (adapter == null) return;
                NetMode mode = NetGameplaySyncBridge.BossMode;

                if (mode == NetMode.Host)
                {
                    if (!TryGetEncounterKeyForBoss(component, out string key, out string bossType)) return;
                    // PF-ArmDefer: the fight loop has begun on this encounter — subsequent SpawnArm calls are mid-fight
                    // Reappear arms, not the deferred intro arm. (Terminal "CousinDeath" is not a loop step.)
                    if (!adapter.IsTerminalEvent(eventName)) MarkCousinFightLoopStarted(key);
                    if (!TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) { chap = ""; lvl = -1; }
                    adapter.BuildDiscreteEvent(component, eventName, out bool hasPos, out Vector3 pos, out string diag);
                    if (LogOn && !string.IsNullOrEmpty(diag)) Plugin.Log.Info(diag);
                    var msg = new NetBossDiscreteEvent
                    {
                        EncounterKey = key, BossType = bossType, EventName = eventName, HasPos = hasPos, Position = pos,
                        ChapterName = chap, LevelIndex = lvl, HasSeed = hasSeed, Seed = seed, Seq = ++_bossDiscreteSeq,
                    };
                    BossDiscreteSent++;
                    if (LogOn) Plugin.Log.Info($"[CousinPool] host broadcasting discrete {msg.ToCompact()}");
                    NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(msg);
                }
                // Client: the prefix blocks self-fires; any postfix here is our own reentry mirror — nothing to do.
            }
            catch (Exception ex) { Plugin.Log.Warn($"[CousinPool] OnLocalBossDiscreteEvent failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        public static void HandleHostBossDiscreteEvent(NetBossDiscreteEvent msg)
        {
            EnsureRunScope(); // #20: roll before this message records anything for the level
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Client) return;
                // BM-1: a boss music cue addresses a scene MusicTrigger by position and needs no encounter — Lucia's
                // start trigger fires before her encounter is registered on either end.
                if (BossMusicSync.IsMusicEvent(msg)) { BossMusicSync.ApplyHostCue(msg); return; }
                // PK-1: an ADDRESSED pike jump ("PikeJump:<hostIdx>") resolves its target by host SpawnIndex and needs no
                // encounter at all — the desert level's ambush pikes surface outside any boss arena, so the encounter
                // lookup below would drop their jumps and leave the client's pikes running their own divergent arcs.
                if (msg.EventName != null && msg.EventName.StartsWith("PikeJump:", StringComparison.Ordinal) && msg.HasJump)
                {
                    BeginApply();
                    try { ApplyClientBossPikeJump(msg, null); }
                    finally { EndApply(); }
                    return;
                }
                if (!TryFindLocalEncounter(msg.EncounterKey, out var adapter, out var component))
                {
                    // TB-DLG2b: a PRE-fight own-dialog OPEN can arrive before anything registered this end's encounter
                    // (registration otherwise happens at the local anim-event interact or at TriggerFight). Dropping it
                    // would also drop the deferred catch-up for an out-of-room player. Resolve + register from the scene
                    // (single active own-dialog boss) and proceed; anything else keeps the old drop.
                    if (!(msg.EventName != null && msg.EventName.StartsWith("Dialog:", StringComparison.Ordinal)
                          && TryResolveAndRegisterBossOwnDialog(null, out _, out adapter, out component)))
                    {
                        if (LogOn) Plugin.Log.Info($"[CousinPool] client has no local encounter for {msg.ToCompact()}");
                        return;
                    }
                }
                // F4-P1JMP: the boss pike's host-authoritative jump — replayed via the real JumpTowards (not an adapter
                // event; it targets the pike carrier, not the boss component). Reentry-wrapped so the client's own
                // jump-block prefix lets it through.
                if (msg.EventName != null && msg.EventName.StartsWith("PikeJump", StringComparison.Ordinal) && msg.HasJump)
                {
                    BeginApply();
                    try { ApplyClientBossPikeJump(msg, component); }
                    finally { EndApply(); }
                    return;
                }

                // F4-MISSILE D1/D3: a host missile event (homing window start/stop, full-screen barrage) → mirror it onto
                // the matching local base (no dedup/loop-marking; arrives a few times per fight).
                if (msg.EventName != null && msg.EventName.StartsWith("Missile", StringComparison.Ordinal))
                {
                    ApplyClientMissileWindow(msg, component);
                    return;
                }

                // TB-MECH: Terrorbaum mechanic streams — stateful visuals handled outside the adapter (root-spin easing
                // target, host-rolled lash index, sky-spike preview+visual). See TerrorbaumMechanicSync.
                if (msg.EventName == "TerrorRootAngle" && msg.HasPos) { TerrorbaumMechanicSync.ApplyRootAngle(component, msg.Position.x); return; }
                if (msg.EventName == "TerrorRootStop") { TerrorbaumMechanicSync.ApplyRootStop(component); return; }
                if (msg.EventName != null && msg.EventName.StartsWith("TerrorRootLash:", StringComparison.Ordinal))
                {
                    if (int.TryParse(msg.EventName.Substring("TerrorRootLash:".Length), out int lashIdx))
                        TerrorbaumMechanicSync.ApplyLash(component, lashIdx);
                    return;
                }
                if (msg.EventName == "TerrorAbsorb") { TerrorbaumMechanicSync.ApplyAbsorb(component); return; }
                if (msg.EventName != null && msg.EventName.StartsWith("TerrorVolley:", StringComparison.Ordinal))
                {
                    var vp = msg.EventName.Split(':');
                    if (vp.Length >= 9
                        && int.TryParse(vp[1], out int vc)
                        && float.TryParse(vp[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float vd)
                        && float.TryParse(vp[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float vs)
                        && int.TryParse(vp[4], out int vty) && int.TryParse(vp[5], out int vcal)
                        && int.TryParse(vp[6], out int veff) && int.TryParse(vp[7], out int vvfx) && int.TryParse(vp[8], out int vdmg))
                        TerrorbaumMechanicSync.ApplyVolley(component, vc, vd, vs, vty, vcal, veff, vvfx, vdmg);
                    return;
                }
                if (msg.EventName != null && msg.EventName.StartsWith("TerrorSky:", StringComparison.Ordinal) && msg.HasPos)
                {
                    var p = msg.EventName.Split(':');
                    if (p.Length >= 7
                        && float.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float spd)
                        && int.TryParse(p[2], out int ty) && int.TryParse(p[3], out int cal)
                        && int.TryParse(p[4], out int eff) && int.TryParse(p[5], out int vfx) && int.TryParse(p[6], out int dmg))
                        TerrorbaumMechanicSync.ApplySkySpike(component, msg.Position, spd, ty, cal, eff, vfx, dmg);
                    return;
                }

                // F4 arena-movement sync: a streamed sandstorm-arena centre. Just record it as the interpolation target
                // (arrives ~10 Hz); ProbeDesertArena's client branch eases the perimeter toward it each frame so the ring
                // glides at a constant speed instead of teleporting on every packet (F4-P2ARENA-SMOOTH).
                if (string.Equals(msg.EventName, "ArenaPos", StringComparison.Ordinal) && msg.HasPos)
                {
                    _desertArenaTarget = msg.Position;
                    return;
                }

                bool terminal = false; try { terminal = adapter.IsTerminalEvent(msg.EventName); } catch { }
                // PF-ArmDefer: client mirrors the host's fight-loop step → arms after this are mid-fight Reappear arms.
                // Only the adapter's own loop steps count: the host also sends "DialogClose" here right at the fight
                // commit, and marking the loop on that dropped the intro arm this end was still waiting to replay.
                if (!terminal && IsDeclaredDiscreteEvent(adapter, msg.EventName)) MarkCousinFightLoopStarted(msg.EncounterKey);
                if (terminal)
                {
                    bool first; lock (_lock) { first = _terminalDead.Add(msg.EncounterKey); }
                    if (!first) { if (LogOn) Plugin.Log.Info($"[CousinDeath] client already terminal key={msg.EncounterKey}"); return; }
                    Plugin.Log.Info($"[CousinDeath] client received death event {msg.ToCompact()}; local Cousin resolved");
                }

                // F4 intro-finish guard: applying a host-driven DialogClose calls SetCurrentSpeakable(null) locally, which
                // must NOT be mistaken for "the local player finished the intro" (it would echo an intro-finish back).
                bool isDialogClose = string.Equals(msg.EventName, "DialogClose", StringComparison.Ordinal);
                // TB-D: the host closed the boss's own dialog → allow a fresh "open" request if the player re-interacts
                // (the opening dialogue can be re-opened until the fight actually starts).
                if (isDialogClose) lock (_lock) { _applyingHostDialogClose = true; _bossOwnDialogLocallyOpen.Remove(msg.EncounterKey); if (_pendingMirrorKey == msg.EncounterKey) { _pendingMirrorKey = null; _pendingMirrorEvent = null; } }
                // TB-D: a host "Dialog:<id>" OPEN for a BroadcastsBossOwnDialog boss (Terrorbaum) is a MIRROR — this end opens
                // its own copy. Skip if it already has the dialog open (the originating end, or a re-broadcast). The mirror
                // calls Npc.Interact locally, so flag _applyingHostDialogOpen to stop the interact postfix re-requesting.
                bool isDialogOpen = msg.EventName != null && msg.EventName.StartsWith("Dialog:", StringComparison.Ordinal);
                bool mirrorOwnDialog = false; try { mirrorOwnDialog = isDialogOpen && adapter.BroadcastsBossOwnDialog(component); } catch { }
                if (mirrorOwnDialog)
                {
                    bool already; lock (_lock) { already = _bossOwnDialogLocallyOpen.Contains(msg.EncounterKey); }
                    if (already) { if (LogOn) Plugin.Log.Info($"[BossDialogSync] dialog open mirror skipped (already open locally) key={msg.EncounterKey}"); return; }
                    // TB-D: room-scope the dialog — an OUT-OF-ARENA player (across the map, being pulled in later) doesn't
                    // get the boss's opening dialogue. Reuses the LD arena membership (host-authoritative). Fail-open. If the
                    // local player isn't in the arena YET, stash the open and retry in Tick — an in-arena player whose
                    // membership just lags gets it via catch-up; a genuinely far player never does.
                    if (!ArenaLockdownManager.IsLocalPlayerInActiveArena())
                    {
                        lock (_lock) { _pendingMirrorKey = msg.EncounterKey; _pendingMirrorEvent = msg.EventName; }
                        if (LogOn) Plugin.Log.Info($"[BossDialogSync] dialog open mirror deferred (local player not in arena yet) key={msg.EncounterKey}");
                        return;
                    }
                    lock (_lock) { _applyingHostDialogOpen = true; _pendingMirrorKey = null; }
                }
                BeginApply();
                bool ok; string detail;
                try { ok = adapter.TryApplyDiscreteEvent(component, msg.EventName, msg.HasPos, msg.Position, out detail); }
                finally { EndApply(); if (isDialogClose) lock (_lock) { _applyingHostDialogClose = false; } if (mirrorOwnDialog) lock (_lock) { _applyingHostDialogOpen = false; } }
                if (ok && mirrorOwnDialog) lock (_lock) { _bossOwnDialogLocallyOpen.Add(msg.EncounterKey); } // now open on this end
                if (ok) BossDiscreteApplied++;
                if (terminal)
                {
                    if (ok) BossDeathApplied++;
                    Plugin.Log.Info($"[CousinDeath] applied local death key={msg.EncounterKey} ok={ok}: {detail}; further BossDamage suppressed");
                }
                else if (LogOn) Plugin.Log.Info($"[CousinPool] client applied discrete {msg.ToCompact()} ok={ok}: {detail}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[CousinPool] HandleHostBossDiscreteEvent failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST: the boss's real terminal death method fired (Cousin: CousinDeath, from owner.onDeath). Mark
        /// the encounter terminal and broadcast a death event so the Client runs its real local death + stops hitting.</summary>
        public static void OnHostBossDeath(object component, string eventName)
        {
            try
            {
                if (!Enabled || component == null || NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                try { if (!Plugin.Cfg.EnableBossDiscreteEventAuthority.Value) return; } catch { return; }
                if (InReentry) return; // our own apply (host doesn't apply death, but be safe)
                if (!TryGetEncounterKeyForBoss(component, out string key, out string bossType)) return;
                lock (_lock) { if (!_terminalDead.Add(key)) return; } // dedup
                if (!TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) { chap = ""; lvl = -1; }
                BossDeathBroadcast++;
                Plugin.Log.Info($"[CousinDeath] host detected {eventName}; broadcast encounter death key={key}");
                NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent
                {
                    EncounterKey = key, BossType = bossType, EventName = eventName, HasPos = false,
                    ChapterName = chap, LevelIndex = lvl, HasSeed = hasSeed, Seed = seed, Seq = ++_bossDiscreteSeq,
                });
            }
            catch (Exception ex) { Plugin.Log.Warn($"[CousinDeath] OnHostBossDeath failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT: the Host accepted a boss hit it routed — play the local hit visual on the matching boss
        /// target. Visual ONLY: never re-applies damage, never advances local mechanics.</summary>
        public static void HandleHostBossHitVisual(NetHostBossHitVisual msg)
        {
            EnsureRunScope(); // #20: roll before this message records anything for the level
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Client) return;
                if (!TryFindLocalEncounter(msg.EncounterKey, out var adapter, out var component)) return;
                object? target = null;
                try { target = adapter.ResolveHostTargetForRole(component, msg.TargetRole); } catch { }
                if (target == null) return;
                bool played = NetGameplayProbeManager.TryPlayBossHitVisual(target);
                if (played) BossHitVisualPlayed++;
                if (LogOn) Plugin.Log.Info($"[BossDamage] client hit-visual {msg.ToCompact()} localTarget={BossReflect.RootName(target)} played={played} (visual-only, no local damage)");
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossDamage] HandleHostBossHitVisual failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ================================================================== F5: Lucia eye defeat authority

        private static bool LuciaEyeEnabled
        {
            get { try { return Plugin.Cfg.EnableLuciaEyeAuthority.Value; } catch { return false; } }
        }

        /// <summary>CLIENT (prefix of LuciaBossFightHelper.EyeDied): a local Lucia eye just died. Report it to the Host
        /// and BLOCK the local EyeDied so the Client never drives its own RestartPhases / body unlock — the Host owns
        /// the eye cycle. Returns true to run the original (Host / single-player / our own reentry mirror), false to
        /// block (joined Client). Never throws.</summary>
        public static bool OnLocalLuciaEyeDied(object component, object eyeUnit)
        {
            try
            {
                if (!Enabled || component == null || !LuciaEyeEnabled) return true;
                if (InReentry) return true;                 // our own host consume mirror — let vanilla EyeDied run
                var adapter = ResolveAdapter(component);
                if (adapter == null || !adapter.IsEyeBoss) return true;

                NetMode mode = NetGameplaySyncBridge.BossMode;
                if (mode == NetMode.Host) return true;       // host runs the real EyeDied (postfix broadcasts remaining)

                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (mode != NetMode.Client || !joined) return true; // single-player / not joined — keep own play

                if (!TryBuildContext(out var ctx, out var runScope)) return true;
                OnLevelChanged(runScope);
                var id = adapter.BuildEncounterId(component, in ctx);
                string key = id.Key;
                Register(key, adapter, component);

                adapter.TryReadEyePhase(component, out int cycle, out _);
                // Keep the local list accurate (drop the dead eye) WITHOUT triggering the local RestartPhases/unlock.
                bool removed = adapter.TryRemoveDeadEyeFromList(component, eyeUnit);
                adapter.TryReadEyePhase(component, out _, out int localRemaining);

                int seq = ++_luciaEyeReportSeq;
                var req = new NetLuciaEyeReport
                {
                    EncounterKey = key, BossType = component.GetType().Name,
                    ChapterName = ctx.ChapterName, LevelIndex = ctx.LevelIndex, HasSeed = ctx.HasSeed, Seed = ctx.Seed,
                    Cycle = cycle, LocalRemaining = localRemaining, ReportSeq = seq, ClientPeerId = "",
                    SentAt = Time.realtimeSinceStartup,
                };
                LuciaEyeReportSent++;
                Plugin.Log.Info($"[LuciaEye] local eye defeated key={key} encounter={component.GetType().Name} cycle={cycle} localRemaining={localRemaining} removedFromList={removed}");
                Plugin.Log.Info($"[LuciaEye] report sent {req.ToCompact()}");
                NetGameplaySyncBridge.SendClientLuciaEyeReport(req);
                return false; // block local EyeDied → no local RestartPhases / unlock (Host-authoritative cycle)
            }
            catch (Exception ex) { Plugin.Log.Warn($"[LuciaEye] OnLocalLuciaEyeDied failed: {ex.GetType().Name}: {ex.Message}"); return true; }
        }

        /// <summary>HOST (postfix of LuciaBossFightHelper.EyeDied): a host eye actually died — whether from the host
        /// player's own hit or from consuming a client report. Broadcast the authoritative remaining eye count so all
        /// clients align. Single broadcast path for both cases. The vanilla RestartPhases (last eye) is left untouched.</summary>
        public static void OnHostLuciaEyeDied(object component)
        {
            try
            {
                if (!Enabled || component == null || !LuciaEyeEnabled) return;
                if (NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                var adapter = ResolveAdapter(component);
                if (adapter == null || !adapter.IsEyeBoss) return;
                if (!TryBuildContext(out var ctx, out var runScope)) return;
                OnLevelChanged(runScope);
                var id = adapter.BuildEncounterId(component, in ctx);
                Register(id.Key, adapter, component);
                adapter.TryReadEyePhase(component, out int cycle, out int living);
                if (living == 0)
                    Plugin.Log.Info($"[LuciaEye] host cycle complete (eyes→0, cycle={cycle}); vanilla RestartPhases runs host-side key={id.Key}");
                BroadcastLuciaEyeState(id.Key, adapter, component, in ctx);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[LuciaEye] OnHostLuciaEyeDied failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static void BroadcastLuciaEyeState(string key, IBossEncounterAdapter adapter, object component, in BossEncounterContext ctx)
        {
            adapter.TryReadEyePhase(component, out int cycle, out int living);
            var msg = new NetLuciaEyeState
            {
                EncounterKey = key, BossType = component.GetType().Name,
                ChapterName = ctx.ChapterName, LevelIndex = ctx.LevelIndex, HasSeed = ctx.HasSeed, Seed = ctx.Seed,
                Cycle = cycle, LivingEyes = living, Revision = ++_luciaEyeStateRevision, Timestamp = Time.realtimeSinceStartup,
            };
            LuciaEyeStateBroadcast++;
            if (LogOn) Plugin.Log.Info($"[LuciaEye] host broadcasting eye state {msg.ToCompact()}");
            NetGameplaySyncBridge.BroadcastHostLuciaEyeState(msg);
        }

        /// <summary>HOST: a client reported a local eye kill. Validate (encounter is Lucia / eye phase / living eyes /
        /// not duplicate / run match), then consume ONE living host eye through the real death path so the vanilla
        /// EyeDied → RestartPhases runs natively. The EyeDied postfix broadcasts the new remaining count.</summary>
        public static void HandleClientLuciaEyeReport(NetLuciaEyeReport req, string peerId)
        {
            try
            {
                if (!Enabled || req == null || NetGameplaySyncBridge.BossMode != NetMode.Host || !LuciaEyeEnabled) return;
                LuciaEyeReportRecv++;
                Plugin.Log.Info($"[LuciaEye] report received from {peerId}: {req.ToCompact()}");

                if (!TryBuildContext(out var ctx, out _) || !string.Equals(ctx.ChapterName, req.ChapterName, StringComparison.Ordinal)
                    || ctx.LevelIndex != req.LevelIndex || (ctx.HasSeed && req.HasSeed && ctx.Seed != req.Seed))
                {
                    LuciaEyeRejected++;
                    Plugin.Log.Warn($"[LuciaEye] rejected from {peerId}: run mismatch (req={req.ChapterName}:{req.LevelIndex} host={ctx.ChapterName}:{ctx.LevelIndex})");
                    return;
                }

                string dedup = peerId + ":" + req.ReportSeq;
                lock (_lock)
                {
                    if (!_luciaEyeConsumed.Add(dedup))
                    {
                        LuciaEyeRejected++;
                        Plugin.Log.Info($"[LuciaEye] rejected from {peerId}: duplicate report (seq={req.ReportSeq})");
                        return;
                    }
                }

                if (!TryFindLocalEncounter(req.EncounterKey, out var adapter, out var component))
                {
                    LuciaEyeRejected++;
                    Plugin.Log.Warn($"[LuciaEye] rejected from {peerId}: missing host encounter key={req.EncounterKey}; candidates: {DescribeCandidates()}");
                    return;
                }
                if (!adapter.IsEyeBoss)
                {
                    LuciaEyeRejected++;
                    Plugin.Log.Warn($"[LuciaEye] rejected from {peerId}: wrong encounter (not an eye boss) key={req.EncounterKey}");
                    return;
                }

                bool inEyePhase = adapter.TryReadEyePhase(component, out int hostCycle, out int livingBefore);
                if (!inEyePhase)
                {
                    LuciaEyeRejected++;
                    Plugin.Log.Warn($"[LuciaEye] rejected from {peerId}: not in eye phase (hostCycle={hostCycle} livingEyes={livingBefore}) key={req.EncounterKey}");
                    return;
                }
                if (livingBefore <= 0)
                {
                    LuciaEyeRejected++;
                    Plugin.Log.Warn($"[LuciaEye] rejected from {peerId}: no living host eyes (hostCycle={hostCycle}) key={req.EncounterKey}");
                    return;
                }

                Plugin.Log.Info($"[LuciaEye] accepted from {peerId} key={req.EncounterKey} reportCycle={req.Cycle} hostCycle={hostCycle} hostLivingBefore={livingBefore}");

                // Consume under the reentry guard so the eye's vanilla EyeDied (and our own EyeDied postfix broadcast)
                // run, but the consume is not re-classified as a fresh client report.
                BeginApply();
                bool consumed; string detail;
                try { consumed = adapter.TryConsumeOneEye(component, out _, out detail); }
                finally { EndApply(); }

                adapter.TryReadEyePhase(component, out _, out int livingAfter);
                if (consumed)
                {
                    LuciaEyeAccepted++;
                    Plugin.Log.Info($"[LuciaEye] consumed host eye key={req.EncounterKey} {detail} hostLivingBefore={livingBefore} hostLivingAfter={livingAfter} EyeDiedObserved={livingAfter < livingBefore} RestartPhasesObserved(lastEye)={livingAfter == 0}");
                    // Note: the EyeDied postfix (OnHostLuciaEyeDied) already broadcast the new remaining count.
                }
                else
                {
                    LuciaEyeRejected++;
                    Plugin.Log.Warn($"[LuciaEye] consume FAILED key={req.EncounterKey}: {detail} (nativeDeathFailed); hostLivingBefore={livingBefore} hostLivingAfter={livingAfter}");
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[LuciaEye] HandleClientLuciaEyeReport failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT: apply the Host's authoritative remaining eye count. When it reaches 0 the Host's vanilla
        /// RestartPhases has run; mirror the cycle-complete presentation once (clear residual local eyes, lift the
        /// darkness). The body's phase/health/invulnerability stays Host-driven — never unlocked locally.</summary>
        public static void HandleHostLuciaEyeState(NetLuciaEyeState msg)
        {
            EnsureRunScope(); // #20: roll before this message records anything for the level
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Client || !LuciaEyeEnabled) return;
                if (!TryFindLocalEncounter(msg.EncounterKey, out var adapter, out var component))
                {
                    if (LogOn) Plugin.Log.Info($"[LuciaEye] client has no local encounter for {msg.ToCompact()}");
                    return;
                }
                if (!adapter.IsEyeBoss) return;
                LuciaEyeStateApplied++;
                Plugin.Log.Info($"[LuciaEye] host remaining applied {msg.ToCompact()}");

                if (msg.LivingEyes <= 0)
                {
                    string ck = msg.EncounterKey + ":" + msg.Cycle;
                    bool first; lock (_lock) { first = _luciaEyeCycleComplete.Add(ck); }
                    if (!first) return;

                    Plugin.Log.Info($"[LuciaEye] client cycle-complete received key={msg.EncounterKey} cycle={msg.Cycle}");
                    // Snapshot BEFORE the host-authorized RestartPhases so we can log before→after (the recovery is a
                    // ~9s coroutine, so the after-state is captured by a deferred verify, not synchronously).
                    bool hasDiag = adapter.TryReadEyeCompletionDiag(component, out int phaseB, out int restartB, out bool invulnB, out Vector3 posB);

                    BeginApply();
                    bool ok; int cleared; string detail;
                    try { ok = adapter.TryApplyEyePhaseComplete(component, out cleared, out detail); }
                    finally { EndApply(); }
                    if (ok) LuciaEyeResidualCleared += cleared;

                    Plugin.Log.Info($"[LuciaEye] client RestartPhases {(ok ? "invoked" : "FAILED")} key={msg.EncounterKey} ({detail})");
                    Plugin.Log.Info($"[LuciaEye] local residual eyes cleared count={cleared}");
                    if (hasDiag)
                    {
                        Plugin.Log.Info($"[LuciaEye] before: currentPhase={phaseB} restartCounter={restartB} invulnerable={invulnB} pos={posB:F1}");
                        // Schedule a deferred after-snapshot (RestartRoutine is ~9s: waits 7+2s then restartCounter++ → StartPhase(1)).
                        lock (_lock)
                        {
                            _pendingEyeComplete.Add(new PendingEyeComplete
                            {
                                Key = msg.EncounterKey, Cycle = msg.Cycle,
                                PhaseBefore = phaseB, RestartBefore = restartB, InvulnBefore = invulnB, PosBefore = posB,
                                DueAt = Time.realtimeSinceStartup + 11f,
                            });
                        }
                    }
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[LuciaEye] HandleHostLuciaEyeState failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // ================================================================== F6: Lucia terminal death authority

        public static int LuciaDeathBroadcast;
        public static int LuciaDeathApplied;
        private static int _luciaDeathRevision;

        private static bool LuciaDeathEnabled
        {
            get { try { return Plugin.Cfg.EnableLuciaDeathAuthority.Value; } catch { return false; } }
        }

        // 5.4-F6b (CLIENT): set while the host's Lucia death is being applied here; only then may the vanilla
        // OnBossDead body run on a joined client.
        private static bool _applyingHostLuciaDeath;
        // 5.4-F6b (CLIENT): the Lucia helpers (instance ids) whose OnBossDead body has run on this end, so it runs once
        // whichever path reaches it. Cleared with the other per-level encounter state.
        private static readonly HashSet<int> _luciaDeathHandled = new HashSet<int>();

        /// <summary>PREFIX of LuciaBossFightHelper.OnBossDead(Unit). The host (and single-player) runs it as the game
        /// does. On a joined client the body runs only for the death the host reported (<see cref="HandleHostLuciaDeath"/>):
        /// that body is the client's own end of the fight, as Terrorbaum's is on a client:
        /// its own reward (<c>luciaLoot[i].PlaceLoot()</c>, rolled by this end's loot rules), its own progress and save
        /// (checkpoint <c>BossDead_Lucia</c>, the unlocked environment) and the end of the boss music
        /// (<c>MusicPlayer.StopPlaying</c>). Any other local death of the client's Lucia is not the fight's end and is
        /// blocked. Never throws.</summary>
        public static bool OnLocalLuciaBossDead_Pre(object component, object unit)
        {
            try
            {
                if (!Enabled || component == null || !LuciaDeathEnabled) return true;
                NetMode mode = NetGameplaySyncBridge.BossMode;
                if (mode == NetMode.Host) return true; // the host's fight
                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (mode != NetMode.Client || !joined) return true; // single-player / not joined — keep own play
                if (!_applyingHostLuciaDeath)
                {
                    if (LogOn) Plugin.Log.Info($"[LuciaDeath] client OnBossDead blocked: the host has not reported Lucia dead root={BossReflect.RootName(component)}");
                    return false;
                }
                int id = BossReflect.InstanceId(component);
                bool first; lock (_lock) { first = _luciaDeathHandled.Add(id); }
                if (!first)
                {
                    if (LogOn) Plugin.Log.Info($"[LuciaDeath] client OnBossDead already ran root={BossReflect.RootName(component)}");
                    return false;
                }
                Plugin.Log.Info($"[LuciaDeath] client runs OnBossDead (own reward, progress, music stop) root={BossReflect.RootName(component)}");
                return true;
            }
            catch { return true; }
        }

        /// <summary>POSTFIX of LuciaBossFightHelper.OnBossDead (HOST, ran original): the real boss death happened.
        /// Broadcast a Lucia terminal death + mark the encounter terminal (stops host state pushes for it).</summary>
        public static void OnHostLuciaBossDead_Post(object component, object unit)
        {
            try
            {
                if (!Enabled || component == null || !LuciaDeathEnabled) return;
                if (NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                var adapter = ResolveAdapter(component);
                if (adapter == null || !adapter.IsEyeBoss) return; // Lucia only
                if (!TryGetEncounterKeyForBoss(component, out string key, out string bossType)) return;
                lock (_lock) { if (!_terminalDead.Add(key)) return; } // dedup
                Plugin.Log.Info($"[LuciaDeath] host detected real death key={key}");
                if (!TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) { chap = ""; lvl = -1; }
                LuciaDeathBroadcast++;
                var msg = new NetLuciaDeath
                {
                    EncounterKey = key, BossType = bossType, ChapterName = chap, LevelIndex = lvl,
                    HasSeed = hasSeed, Seed = seed, Revision = ++_luciaDeathRevision, Timestamp = Time.realtimeSinceStartup,
                };
                Plugin.Log.Info($"[LuciaDeath] host broadcast terminal event {msg.ToCompact()}");
                NetGameplaySyncBridge.BroadcastHostLuciaDeath(msg);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[LuciaDeath] OnHostLuciaBossDead_Post failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT: the Host's Lucia died. Run the boss's real death on this end: the unit's death, then the vanilla
        /// OnBossDead once (presentation, boss bar, music stop, the client's own reward and progress). Terminal suppression
        /// then keeps any more hit/state from being sent for this encounter.</summary>
        public static void HandleHostLuciaDeath(NetLuciaDeath msg)
        {
            EnsureRunScope(); // #20: roll before this message records anything for the level
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Client || !LuciaDeathEnabled) return;
                Plugin.Log.Info($"[LuciaDeath] client received {msg.ToCompact()}");

                bool first; lock (_lock) { first = _terminalDead.Add(msg.EncounterKey); }
                if (!first) { Plugin.Log.Info($"[LuciaDeath] client already terminal key={msg.EncounterKey}"); return; }

                if (!TryFindLocalEncounter(msg.EncounterKey, out var adapter, out var component))
                {
                    Plugin.Log.Warn($"[LuciaDeath] client has no local encounter for key={msg.EncounterKey}; candidates: {DescribeCandidates()}");
                    return;
                }
                if (!adapter.IsEyeBoss) { Plugin.Log.Warn($"[LuciaDeath] client encounter not Lucia key={msg.EncounterKey}"); return; }
                Plugin.Log.Info($"[LuciaDeath] local Lucia resolved key={msg.EncounterKey} root={BossReflect.RootName(component)}");

                // The unit's real death reaches OnBossDead through onDeath when the fight subscribed it here; the body
                // then runs once (OnLocalLuciaBossDead_Pre). When it did not (the copy was already dead, or onDeath was
                // never subscribed on this end), the handler is called directly with the same allowance.
                bool ok; string detail;
                _applyingHostLuciaDeath = true;
                try
                {
                    try { ok = adapter.TryApplyLuciaDeath(component, out detail); }
                    catch (Exception ex) { ok = false; detail = $"exception {ex.GetType().Name}: {ex.Message}"; }
                    bool handled; lock (_lock) { handled = _luciaDeathHandled.Contains(BossReflect.InstanceId(component)); }
                    if (!handled)
                    {
                        bool ran; string runDetail;
                        try { ran = adapter.TryRunLuciaDeathHandler(component, out runDetail); }
                        catch (Exception ex) { ran = false; runDetail = $"exception {ex.GetType().Name}: {ex.Message}"; }
                        detail += $" handler=direct({ran}: {runDetail})";
                        if (!ran) Plugin.Log.Warn($"[LuciaDeath] client could not run OnBossDead key={msg.EncounterKey}: {runDetail}");
                    }
                    else detail += " handler=onDeath";
                }
                finally { _applyingHostLuciaDeath = false; }

                if (ok) LuciaDeathApplied++;
                Plugin.Log.Info($"[LuciaDeath] local death applied key={msg.EncounterKey} ok={ok}: {detail}");
                Plugin.Log.Info($"[LuciaDeath] boss bar cleared key={msg.EncounterKey}");
                Plugin.Log.Info($"[LuciaDeath] terminal hit/state suppression enabled key={msg.EncounterKey}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[LuciaDeath] HandleHostLuciaDeath failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // ================================================================== G2: Witch phase revision authority

        public static int WitchPhaseBroadcast;
        public static int WitchPhaseApplied;
        public static int WitchPhaseBlockedLocal;
        public static int WitchPhaseStaleIgnored;
        private static int _witchPhaseRevision;          // host monotonic, ++ per real transition
        private static int _lastHostWitchPhase = -1;     // host: last broadcast phase (skip no-op ChangePhase returns)
        private static readonly Dictionary<string, int> _witchAppliedRevision = new Dictionary<string, int>(); // client

        private static bool WitchPhaseAuthorityEnabled
        {
            get { try { return Plugin.Cfg.EnableWitchPhaseAuthority.Value; } catch { return false; } }
        }

        /// <summary>PREFIX of WitchBossController.ChangePhase: the Client must NOT self-advance phases (LogOutput34: the
        /// Client's own phase controllers drove ChangePhase and drifted ahead of the Host → wrongRole). Block the
        /// Client's local transitions; the Host owns transitions and the Client applies them via revision (under the
        /// reentry guard). Host / single-player / our own reentry apply run normally. Returns true to run, false to block.</summary>
        public static bool OnLocalWitchChangePhase_Pre(object component, int phaseInt)
        {
            try
            {
                if (!Enabled || component == null || !WitchPhaseAuthorityEnabled) return true;
                if (InReentry) return true; // our own host-authorized apply
                NetMode mode = NetGameplaySyncBridge.BossMode;
                if (mode == NetMode.Host) return true;
                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (mode != NetMode.Client || !joined) return true; // single-player / not joined — keep own play
                WitchPhaseBlockedLocal++;
                if (LogOn) Plugin.Log.Info($"[WitchPhase] client blocked local transition ->{phaseInt} reason=host-authority (local self-advance suppressed)");
                return false;
            }
            catch { return true; }
        }

        /// <summary>POSTFIX of WitchBossController.ChangePhase (HOST, ran original): assign a new revision for a REAL
        /// transition and broadcast it. No-op ChangePhase returns (phase==current / fight-over) are skipped via the
        /// last-phase guard.</summary>
        public static void OnHostWitchChangePhase_Post(object component, int phaseInt)
        {
            try
            {
                if (!Enabled || component == null || !WitchPhaseAuthorityEnabled) return;
                if (NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                var adapter = ResolveAdapter(component) as WitchBossControllerAdapter;
                if (adapter == null) return;
                int now = adapter.GetCurrentPhase(component);
                if (now != phaseInt) return;        // ChangePhase early-returned (no real transition)
                if (now == _lastHostWitchPhase) return; // duplicate of last broadcast
                _lastHostWitchPhase = now;
                if (now != 3) OnHostWitchPhase2Ended(); // G5: left Phase2_WitchDome → stop broadcasting Phase 2 results
                if (!TryGetEncounterKeyForBoss(component, out string key, out string bossType)) return;
                if (!TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) { chap = ""; lvl = -1; }
                int rev = ++_witchPhaseRevision;
                bool fightStarted = adapter.IsStarted(component);
                Plugin.Log.Info($"[WitchPhase] host transition phase={now} revision={rev} fightStarted={fightStarted} key={key}");
                NetGameplaySyncBridge.BroadcastHostWitchPhase(new NetWitchPhase
                {
                    EncounterKey = key, BossType = bossType, ChapterName = chap, LevelIndex = lvl,
                    HasSeed = hasSeed, Seed = seed, PhaseIndex = now, PhaseRevision = rev,
                    FightStarted = fightStarted, Timestamp = Time.realtimeSinceStartup,
                });
                WitchPhaseBroadcast++;
            }
            catch (Exception ex) { Plugin.Log.Warn($"[WitchPhase] OnHostWitchChangePhase_Post failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT: apply a Host phase transition by REVISION (not enum magnitude — Witch phases cycle). Tear down
        /// the current local phase, then enter the Host phase via the real ChangePhase under the reentry guard so its
        /// presentation (witch spawn, animations, room teleport for 5/6) runs natively.</summary>
        public static void HandleHostWitchPhase(NetWitchPhase msg)
        {
            EnsureRunScope(); // #20: roll before this message records anything for the level
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Client || !WitchPhaseAuthorityEnabled) return;
                if (!TryFindLocalEncounter(msg.EncounterKey, out var adapterBase, out var component))
                {
                    if (LogOn) Plugin.Log.Info($"[WitchPhase] client has no local encounter for {msg.ToCompact()}");
                    return;
                }
                if (!(adapterBase is WitchBossControllerAdapter adapter))
                {
                    if (LogOn) Plugin.Log.Info($"[WitchPhase] client encounter not a Witch key={msg.EncounterKey}");
                    return;
                }

                int appliedRev; lock (_lock) { _witchAppliedRevision.TryGetValue(msg.EncounterKey, out appliedRev); }
                int localBefore = adapter.GetCurrentPhase(component);
                Plugin.Log.Info($"[WitchPhase] client received phase={msg.PhaseIndex} revision={msg.PhaseRevision} (localPhase={localBefore} appliedRev={appliedRev})");

                if (msg.PhaseRevision <= appliedRev)
                {
                    WitchPhaseStaleIgnored++;
                    if (LogOn) Plugin.Log.Info($"[WitchPhase] client {(msg.PhaseRevision == appliedRev ? "duplicate" : "stale")} revision ignored (msg={msg.PhaseRevision} applied={appliedRev})");
                    return;
                }

                // 1. Tear down the current local phase OUTSIDE the reentry guard so EndPhase's inner ChangePhase(next)
                //    is blocked (we don't want the client's nextPhaseAfterThis — the Host decides the target).
                adapter.EndCurrentWitchPhase(component, out string endDetail);

                // 2. Enter the Host's phase UNDER the reentry guard so the prefix lets the real ChangePhase through.
                BeginApply();
                bool ok; string changeDetail;
                try { ok = adapter.ApplyHostPhase(component, msg.PhaseIndex, out changeDetail); }
                finally { EndApply(); }

                lock (_lock) { _witchAppliedRevision[msg.EncounterKey] = msg.PhaseRevision; }
                int localAfter = adapter.GetCurrentPhase(component);
                if (ok) WitchPhaseApplied++;
                Plugin.Log.Info($"[WitchPhase] client apply local={localBefore}/rev={appliedRev} -> host={msg.PhaseIndex}/rev={msg.PhaseRevision} changePhase={ok} (teardown: {endDetail}; {changeDetail}); nowPhase={localAfter} activeWitchUnit={adapter.ActivePhaseWitchExists(component)}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[WitchPhase] HandleHostWitchPhase failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // ================================================================== G5: Witch Phase 2 dome manifest

        public static int WitchP2ManifestBroadcast;
        public static int WitchP2ManifestApplied;
        public static int WitchP2ResultBroadcast;
        public static int WitchP2ResultApplied;
        // client: a manifest that arrived before the local Phase 2 witches were ready (apply when ready in Tick).
        private sealed class PendingP2Manifest { public NetWitchP2Manifest Msg = null!; public float Until; }
        private static PendingP2Manifest? _pendingP2Manifest;
        // ---- G5 result lifecycle (host-authoritative, per Phase 2 CYCLE — NOT the global witch phase revision) ----
        // Each Host ShowWitches starts a new Phase 2 cycle; results are gated to the active cycle + first-transition only,
        // so continued fire / damage after the real hit (or after Phase 2 ends) does not re-broadcast (LogOutput38 spam).
        private static int _witchP2Cycle;                 // host: ++ per ShowWitches; tags manifest + results
        private static bool _witchP2Active;               // host: true between ShowWitches capture and leaving Phase 2
        private static bool _witchP2RealHitConsumed;      // host: realHit broadcast once this cycle
        private static readonly HashSet<int> _witchP2DefeatedDomes = new HashSet<int>(); // host: domes broadcast this cycle
        private static int _p2ClientAppliedCycle = -1;    // client: cycle of the applied manifest (drop stale results)

        private static bool WitchP2ManifestEnabled
        {
            get { try { return Plugin.Cfg.EnableWitchPhase2Manifest.Value; } catch { return false; } }
        }

        /// <summary>Static hook for the ordinary puppet transform loop: skip a runtime object that is a Phase 2 dome
        /// witch currently controlled by the manifest (otherwise the snapshot pulls it off its dome position).</summary>
        public static bool IsWitchPhase2Suppressed(object runtimeObject)
        {
            try
            {
                if (!Enabled || runtimeObject == null) return false;
                if (!WitchP2ManifestEnabled) return false;
                int id = BossReflect.InstanceId(runtimeObject);
                return id != 0 && WitchBossControllerAdapter.IsInstancePhase2Suppressed(id);
            }
            catch { return false; }
        }

        /// <summary>PREFIX of WitchPhase2.ShowWitches: the Client must NOT use its own random dome layout — the manifest
        /// (Host's ShowWitches result) drives it. Block on a joined Client; Host / single-player / reentry run normally.</summary>
        public static bool OnLocalWitchShowWitches_Pre(object witchPhase2)
        {
            try
            {
                if (!Enabled || witchPhase2 == null || !WitchP2ManifestEnabled) return true;
                if (InReentry) return true;
                NetMode mode = NetGameplaySyncBridge.BossMode;
                if (mode == NetMode.Host) return true;
                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (mode != NetMode.Client || !joined) return true;
                if (LogOn) Plugin.Log.Info("[WitchP2] client blocked local ShowWitches (manifest drives dome layout)");
                return false;
            }
            catch { return true; }
        }

        /// <summary>POSTFIX of WitchPhase2.ShowWitches (HOST): capture the final dome layout (after the shuffle) and
        /// broadcast it so the Client mirrors the same real/illusion-per-dome.</summary>
        public static void OnHostWitchShowWitches(object witchPhase2)
        {
            try
            {
                if (!Enabled || witchPhase2 == null || !WitchP2ManifestEnabled) return;
                if (NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                // Resolve the owning WitchBossController (the manifest is keyed on the encounter, not the phase object).
                if (!TryFindWitchEncounter(out var adapter, out var controller, out string key)) return;
                int realDome = adapter.GetHostRealDomeIndex(controller);
                int domeCount = adapter.GetHostDomeCount(controller);
                if (realDome < 0 || domeCount <= 0) { Plugin.Log.Warn($"[WitchP2] host ShowWitches capture failed realDome={realDome} domes={domeCount}"); return; }
                if (!TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) { chap = ""; lvl = -1; }
                // Start a fresh Phase 2 cycle: new id, reset per-cycle result dedup, mark active.
                _witchP2Cycle++;
                _witchP2Active = true;
                _witchP2RealHitConsumed = false;
                _witchP2DefeatedDomes.Clear();
                var msg = new NetWitchP2Manifest
                {
                    EncounterKey = key, BossType = controller.GetType().Name, ChapterName = chap, LevelIndex = lvl,
                    HasSeed = hasSeed, Seed = seed, PhaseRevision = _witchP2Cycle, DomeCount = domeCount,
                    RealDomeIndex = realDome, Timestamp = Time.realtimeSinceStartup,
                };
                WitchP2ManifestBroadcast++;
                Plugin.Log.Info($"[WitchP2] host ShowWitches captured + broadcasting {msg.ToCompact()} (cycle={_witchP2Cycle})");
                NetGameplaySyncBridge.BroadcastHostWitchP2Manifest(msg);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[WitchP2] OnHostWitchShowWitches failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>POSTFIX of WitchPhase2.RealWitchTakeDamage / IllusionTakeDamage (HOST): broadcast the result so the
        /// Client (whose local handlers never fire — hits route to the Host) hides the right dome(s). Gated to the active
        /// Phase 2 cycle and FIRST state transition only — continued fire/damage (or hits after Phase 2 ends) do not
        /// re-broadcast (LogOutput38: realHit + illusionDefeated were spamming, with stale revisions).</summary>
        public static void OnHostWitchP2Hit(object witchPhase2, object hitUnit, bool realHit)
        {
            try
            {
                if (!Enabled || witchPhase2 == null || !WitchP2ManifestEnabled) return;
                if (NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                if (!_witchP2Active) return; // Phase 2 not currently active (already ended) — drop late damage results
                if (!TryFindWitchEncounter(out var adapter, out var controller, out string key)) return;
                var p2 = BossReflect.GetMember(controller, "phase2");

                int dome = -1; byte kind;
                if (realHit)
                {
                    // Only the FIRST real hit (illusionsDissappeared just became true) hides all illusions. The handler
                    // re-runs for every subsequent hit (it still forwards damage) but must not re-broadcast.
                    if (_witchP2RealHitConsumed) return;
                    bool dissappeared = BossReflect.TryGetBool(p2, "illusionsDissappeared", out bool d) && d;
                    if (!dissappeared) return; // body did not transition (e.g. !phaseActive)
                    _witchP2RealHitConsumed = true;
                    kind = NetWitchP2Result.KindRealHit;
                }
                else
                {
                    if (hitUnit == null) return;
                    // dome index = host spawnedWitches.IndexOf(hitUnit)
                    if (BossReflect.GetMember(p2, "spawnedWitches") is System.Collections.IList list)
                        for (int i = 0; i < list.Count; i++) if (ReferenceEquals(list[i], hitUnit)) { dome = i; break; }
                    if (dome < 0) return;
                    if (_witchP2DefeatedDomes.Contains(dome)) return; // already broadcast this cycle (continued fire)
                    // Confirm the body actually defeated it (appearingWitches[unit]==true), not a no-op re-hit.
                    bool defeated = false;
                    if (BossReflect.GetMember(p2, "appearingWitches") is System.Collections.IDictionary aw && aw.Contains(hitUnit) && aw[hitUnit] is bool b) defeated = b;
                    if (!defeated) return;
                    _witchP2DefeatedDomes.Add(dome);
                    kind = NetWitchP2Result.KindIllusionDefeated;
                }

                var msg = new NetWitchP2Result { EncounterKey = key, PhaseRevision = _witchP2Cycle, DomeIndex = dome, Kind = kind };
                WitchP2ResultBroadcast++;
                Plugin.Log.Info($"[WitchP2] host result + broadcasting {msg.ToCompact()} (cycle={_witchP2Cycle})");
                NetGameplaySyncBridge.BroadcastHostWitchP2Result(msg);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[WitchP2] OnHostWitchP2Hit failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST: mark Phase 2 inactive when leaving it, so no more Phase 2 results are broadcast (continued
        /// fire on hidden witches must not produce results once the witch has moved on).</summary>
        public static void OnHostWitchPhase2Ended()
        {
            _witchP2Active = false;
        }

        public static int WitchDeathTerminal;
        public static int WitchDeathClientReplica;

        private static void MarkWitchTerminal(object component, string ctx)
        {
            _witchP2Active = false;
            if (!TryGetEncounterKeyForBoss(component, out string key, out _)) return;
            bool first; lock (_lock) { first = _terminalDead.Add(key); }
            if (first) { WitchDeathTerminal++; Plugin.Log.Info($"[WitchDeath] witch terminal key={key} ({ctx}) — hits/state suppressed"); }
        }

        /// <summary>Phase 5.4-G7: POSTFIX of WitchBossController.WitchDeath on the HOST (the original ran fully, incl. the
        /// amulet block which only works host-side). Mark the encounter terminal.</summary>
        public static void OnHostWitchDeath(object component)
        {
            try
            {
                if (!Enabled || component == null) return;
                try { if (!Plugin.Cfg.EnableWitchDeathFix.Value) return; } catch { return; }
                MarkWitchTerminal(component, "host");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[WitchDeath] OnHostWitchDeath failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>Phase 5.4-G7b: PREFIX of WitchBossController.WitchDeath. On a joined CLIENT the original WitchDeath
        /// crashes at the amulet (no equipped Amulet → KeyNotFoundException), aborting the rest. BLOCK the original and
        /// run the safe replica (everything except amulet + host-only PlayerProgress). Returns true to run the original
        /// (host / single-player / reentry), false to block (joined client). Never throws.</summary>
        public static bool OnLocalWitchDeath_Pre(object component)
        {
            try
            {
                if (!Enabled || component == null) return true;
                try { if (!Plugin.Cfg.EnableWitchDeathFix.Value) return true; } catch { return true; }
                if (InReentry) return true;
                NetMode mode = NetGameplaySyncBridge.BossMode;
                if (mode == NetMode.Host) return true;
                bool joined = false; try { joined = NetClientJoinFlow.SessionJoinedHost; } catch { }
                if (mode != NetMode.Client || !joined) return true;
                var adapter = ResolveAdapter(component) as WitchBossControllerAdapter;
                if (adapter == null) return true;
                BeginApply();
                bool ok; string detail;
                try { ok = adapter.TryApplyWitchDeath(component, out detail); }
                finally { EndApply(); }
                if (ok) WitchDeathClientReplica++;
                Plugin.Log.Info($"[WitchDeath] client safe death replica ok={ok} ({detail})");
                MarkWitchTerminal(component, "client-replica");
                return false; // block the crashing original
            }
            catch (Exception ex) { Plugin.Log.Warn($"[WitchDeath] OnLocalWitchDeath_Pre failed: {ex.GetType().Name}: {ex.Message}"); return true; }
        }

        public static void HandleHostWitchP2Manifest(NetWitchP2Manifest msg)
        {
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Client || !WitchP2ManifestEnabled) return;
                if (!TryFindLocalEncounter(msg.EncounterKey, out var adapterBase, out var component) || !(adapterBase is WitchBossControllerAdapter adapter))
                { if (LogOn) Plugin.Log.Info($"[WitchP2] client has no Witch encounter for {msg.ToCompact()}"); return; }

                if (!adapter.IsPhase2Ready(component, msg.DomeCount))
                {
                    lock (_lock) { _pendingP2Manifest = new PendingP2Manifest { Msg = msg, Until = Time.realtimeSinceStartup + 10f }; }
                    Plugin.Log.Info($"[WitchP2] client manifest received but local not ready → pending {msg.ToCompact()}");
                    return;
                }
                ApplyP2ManifestNow(adapter, component, msg);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[WitchP2] HandleHostWitchP2Manifest failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static void ApplyP2ManifestNow(WitchBossControllerAdapter adapter, object component, NetWitchP2Manifest msg)
        {
            BeginApply();
            bool ok; int placed; string detail;
            try { ok = adapter.ApplyP2Manifest(component, msg.RealDomeIndex, msg.DomeCount, out placed, out detail); }
            finally { EndApply(); }
            if (ok) { WitchP2ManifestApplied++; _p2ClientAppliedCycle = msg.PhaseRevision; }
            Plugin.Log.Info($"[WitchP2] client manifest applied ok={ok} {msg.ToCompact()} ({detail})");
        }

        public static void HandleHostWitchP2Result(NetWitchP2Result msg)
        {
            try
            {
                if (!Enabled || msg == null || NetGameplaySyncBridge.BossMode != NetMode.Client || !WitchP2ManifestEnabled) return;
                if (!TryFindLocalEncounter(msg.EncounterKey, out var adapterBase, out var component) || !(adapterBase is WitchBossControllerAdapter adapter))
                { if (LogOn) Plugin.Log.Info($"[WitchP2] client has no Witch encounter for result {msg.ToCompact()}"); return; }
                // Drop results from a different Phase 2 cycle than the one we applied (stale / next-cycle leakage).
                if (msg.PhaseRevision != _p2ClientAppliedCycle)
                { if (LogOn) Plugin.Log.Info($"[WitchP2] client dropped stale result {msg.ToCompact()} (appliedCycle={_p2ClientAppliedCycle})"); return; }
                BeginApply();
                bool ok; string detail;
                try { ok = adapter.ApplyP2Result(component, msg.DomeIndex, msg.Kind, out detail); }
                finally { EndApply(); }
                if (ok) WitchP2ResultApplied++;
                Plugin.Log.Info($"[WitchP2] client result applied ok={ok} {msg.ToCompact()} ({detail})");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[WitchP2] HandleHostWitchP2Result failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>Find the active Witch encounter (registry first, then scene scan), returning its concrete adapter.</summary>
        private static bool TryFindWitchEncounter(out WitchBossControllerAdapter adapter, out object controller, out string key)
        {
            adapter = null!; controller = null!; key = "";
            lock (_lock)
            {
                foreach (var kv in _registry)
                    if (kv.Value.Adapter is WitchBossControllerAdapter wa && kv.Value.Component is UnityEngine.Object uo && uo != null)
                    { adapter = wa; controller = kv.Value.Component; key = kv.Key; return true; }
            }
            // not registered yet — scan
            if (TryBuildContext(out var ctx, out _))
            {
                foreach (var a in _adapters)
                {
                    if (!(a is WitchBossControllerAdapter wa)) continue;
                    var t = a.ResolveType(); if (t == null) continue;
                    foreach (var obj in FindSceneComponents(t))
                    {
                        var id = a.BuildEncounterId(obj, in ctx);
                        Register(id.Key, a, obj);
                        adapter = wa; controller = obj; key = id.Key; return true;
                    }
                }
            }
            return false;
        }

        // ================================================================== host: client request

        public static void HandleClientBossStartRequest(NetClientBossStartRequest req, string peerId)
        {
            try
            {
                if (!Enabled || req == null) return;
                if (NetGameplaySyncBridge.BossMode != NetMode.Host) return;

                BossStartRequestReceived++;
                if (LogOn) Plugin.Log.Info($"[BossEncounter] host received ClientBossStartRequest from {peerId}: {req.ToCompact()}");

                // Session/run validation: the requested run must be the host's current run.
                if (!TryBuildContext(out var ctx, out _) || !string.Equals(ctx.ChapterName, req.ChapterName, StringComparison.Ordinal)
                    || ctx.LevelIndex != req.LevelIndex
                    || (ctx.HasSeed && req.HasSeed && ctx.Seed != req.Seed))
                {
                    BossStartRejectedSession++;
                    Plugin.Log.Warn($"[BossEncounter] reject boss start request from {peerId}: run mismatch req={req.ChapterName}:{req.LevelIndex} host={ctx.ChapterName}:{ctx.LevelIndex}");
                    return;
                }

                if (!TryFindLocalEncounter(req.EncounterKey, out var adapter, out var component))
                {
                    BossEncounterNotFound++;
                    Plugin.Log.Warn($"[BossEncounter] host has no local encounter for key={req.EncounterKey}; candidates: {DescribeCandidates()}");
                    return;
                }

                // If not already started, the host starts ITS boss (authoritative), then broadcasts to all.
                if (!adapter.IsStarted(component))
                {
                    BeginApply();
                    bool ok;
                    string detail;
                    try { ok = adapter.TryApplyHostStart(component, BuildState(req.EncounterKey, adapter, component, in ctx, "ClientRequest:" + req.StartSource), out detail); }
                    finally { EndApply(); }
                    if (!ok)
                    {
                        BossStartApplyFailed++;
                        Plugin.Log.Warn($"[BossEncounter] host failed to start boss for client request key={req.EncounterKey}: {detail}");
                        return;
                    }
                    if (LogOn) Plugin.Log.Info($"[BossEncounter] host started boss on client request key={req.EncounterKey}: {detail}");
                }

                // Broadcast the (now-started) state to all clients — including the requester.
                lock (_lock) { _hostBroadcast.Add(req.EncounterKey); }
                var state = BuildState(req.EncounterKey, adapter, component, in ctx, "ClientRequest:" + req.StartSource);
                BossStartBroadcast++;
                if (LogOn) Plugin.Log.Info($"[BossEncounter] host broadcasting BossEncounterStart (from request) {state.ToCompact()}");
                NetGameplaySyncBridge.BroadcastHostBossEncounterStart(state);
                TryBeginSandstormArena(adapter, component, in ctx);
                // TB-D: a client picked "fight" → the host started the boss but its OWN opening dialog (if a host player had
                // it open) never closed (no local pick). Dismiss it now so the host isn't soft-locked in the dialog.
                CloseBossOwnDialogOnFightStart(adapter, component, req.EncounterKey);
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossEncounter] HandleClientBossStartRequest failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ================================================================== client: host start

        public static void HandleHostBossEncounterStart(NetBossEncounterState state)
        {
            EnsureRunScope(); // #20: roll before this message records anything for the level
            try
            {
                if (!Enabled || state == null) return;
                if (NetGameplaySyncBridge.BossMode != NetMode.Client) return;

                if (LogOn) Plugin.Log.Info($"[BossEncounter] client received HostBossEncounterStart {state.ToCompact()}");

                // A TriggerFight-sourced message is the host's COMBAT-ENTRY (LD-Sandstorm / F4) — a SECOND event after the
                // intro start. It must apply even when the intro start already ran (_appliedStart set), so a client whose
                // own local intro animation never reached its TriggerFight anim-event (out-of-arena / animator culled)
                // still enters combat. Every other source is a one-shot start, deduped on _appliedStart.
                bool combatEntrySource = state.StartSource != null && state.StartSource.EndsWith(".TriggerFight", StringComparison.Ordinal);

                bool firstApply;
                lock (_lock) { firstApply = _appliedStart.Add(state.EncounterKey); }
                if (!firstApply && !combatEntrySource)
                {
                    if (LogOn) Plugin.Log.Info($"[BossEncounter] start already applied key={state.EncounterKey}");
                    return;
                }

                if (!TryFindLocalEncounter(state.EncounterKey, out var adapter, out var component))
                {
                    BossEncounterNotFound++;
                    Plugin.Log.Warn($"[BossEncounter] client has no local encounter for key={state.EncounterKey}; candidates: {DescribeCandidates()}");
                    return;
                }

                // TB-D: the fight just started → dismiss this client's lingering opening dialog (Terrorbaum) so a client who
                // hadn't picked "fight" yet isn't left stuck in the dialog after combat begins. No-op for non-own-dialog bosses.
                CloseBossOwnDialogOnFightStart(adapter, component, state.EncounterKey);

                if (adapter.IsStarted(component))
                {
                    if (LogOn) Plugin.Log.Info($"[BossEncounter] client boss already started key={state.EncounterKey}");
                    return;
                }

                // COMBAT-ENTRY catch-up (F4): the intro start already applied (the boss appeared) but this client's local
                // intro animation never reached the TriggerFight anim-event → fightStarted stayed false and the boss is
                // frozen OUT of the puppet system (IsLocalIntroPresentationActive stays true → its snapshot is skipped).
                // Drive TriggerFight directly (idempotent): fightStarted + StartBossPhases → the intro-presentation guard
                // clears → the puppet resumes (host-driven position + host-authoritative combat).
                if (combatEntrySource && !firstApply && adapter.IsCombatEntrySource(component, state.StartSource))
                {
                    OpenContinuation(state.EncounterKey, adapter, component, "HostCombatEntry:" + state.StartSource);
                    BeginApply();
                    bool cok; string cdetail;
                    try { cok = adapter.TryApplyCombatEntry(component, out cdetail); }
                    finally { EndApply(); }
                    if (cok)
                    {
                        BossStartApplied++;
                        Plugin.Log.Info($"[BossEncounter] client applied combat-entry key={state.EncounterKey}: {cdetail} after[{SafeDescribe(adapter, component)}]");
                        try { adapter.OnClientPresentationStart(component); } catch { }
                    }
                    else
                    {
                        BossStartApplyFailed++;
                        Plugin.Log.Warn($"[BossEncounter] client failed to apply combat-entry key={state.EncounterKey}: {cdetail}");
                    }
                    return;
                }

                // Open the authorized-continuation window BEFORE invoking, so any chain step that fires synchronously
                // inside the apply (or on a later frame) is recognised as authorized rather than blocked.
                OpenContinuation(state.EncounterKey, adapter, component, "HostBossEncounterStart:" + state.StartSource);

                string before = SafeDescribe(adapter, component);
                BeginApply();
                bool ok; string detail;
                try { ok = adapter.TryApplyHostStart(component, state, out detail); }
                finally { EndApply(); }

                if (ok)
                {
                    BossStartApplied++;
                    Plugin.Log.Info($"[BossEncounter] client applied start source=HostAuthority key={state.EncounterKey} invoked={detail} before[{before}] after[{SafeDescribe(adapter, component)}]");
                    try { adapter.OnClientPresentationStart(component); } catch { } // F2: make the local boss enter combat presentation
                    // The chain is async (coroutines / dialogue). Verify a beat later that it actually reached started.
                    lock (_lock)
                    {
                        _pendingVerify.Add(new PendingVerify
                        {
                            Key = state.EncounterKey, Source = state.StartSource, Invoked = detail,
                            Before = before, DueAt = Time.realtimeSinceStartup + 2f, QueuedAt = Time.realtimeSinceStartup,
                        });
                    }
                }
                else
                {
                    BossStartApplyFailed++;
                    Plugin.Log.Warn($"[BossEncounter] client failed to apply host start key={state.EncounterKey}: {detail}");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[BossEncounter] HandleHostBossEncounterStart failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ================================================================== local encounter lookup

        private static bool TryFindLocalEncounter(string key, out IBossEncounterAdapter adapter, out object component)
        {
            lock (_lock)
            {
                if (_registry.TryGetValue(key, out var e) && e.Component is UnityEngine.Object uo && uo != null)
                {
                    adapter = e.Adapter; component = e.Component; return true;
                }
            }

            // Not registered yet (the host/client may not have interacted) — scan the active scene.
            if (!TryBuildContext(out var ctx, out _)) { adapter = null!; component = null!; return false; }

            foreach (var a in _adapters)
            {
                var t = a.ResolveType();
                if (t == null) continue;
                foreach (var obj in FindSceneComponents(t))
                {
                    var id = a.BuildEncounterId(obj, in ctx);
                    if (id.Key == key)
                    {
                        Register(key, a, obj);
                        adapter = a; component = obj; return true;
                    }
                }
            }

            adapter = null!; component = null!; return false;
        }

        private static string DescribeCandidates()
        {
            if (!TryBuildContext(out var ctx, out _)) return "no-run-state";
            var parts = new List<string>();
            foreach (var a in _adapters)
            {
                var t = a.ResolveType();
                if (t == null) continue;
                foreach (var obj in FindSceneComponents(t))
                {
                    var id = a.BuildEncounterId(obj, in ctx);
                    // Active-state is logged so we can tell "host has no such boss" from "host has it but the
                    // room/object is inactive because the remote player is far away" (Phase 5.4-E2 P1 probe).
                    string active = (obj is Component c && c != null) ? (c.gameObject.activeInHierarchy ? "active" : "inactive") : "?";
                    parts.Add($"{id.Key}[{active}]");
                    if (parts.Count >= 8) break;
                }
            }
            return parts.Count == 0 ? "none" : string.Join(" ; ", parts);
        }

        // Resources.FindObjectsOfTypeAll avoids the deprecated FindObjectsOfType(Type) and also finds inactive
        // boss objects; filtered to real loaded-scene instances (not prefab assets) to skip ScriptableObjects/prefabs.
        private static IEnumerable<object> FindSceneComponents(Type t)
        {
            UnityEngine.Object[] all;
            try { all = Resources.FindObjectsOfTypeAll(t); }
            catch { yield break; }
            foreach (var obj in all)
            {
                if (obj == null) continue;
                if (!(obj is Component c) || c == null || c.gameObject == null) continue;
                var scene = c.gameObject.scene;
                if (!scene.IsValid() || !scene.isLoaded) continue; // skip prefab assets
                yield return obj;
            }
        }

        // ================================================================== TB: Terrorbaum host-target + state mirror

        private static float _nextPurePuppetTargetCheck;
        private static float _lastBossTargetLogAt = -999f;
        private static int _bodySwallowCount;
        private static float _lastBodySwallowLogAt = -999f;

        /// <summary>TB-TGT: HOST — for every started pure-puppet boss, if the AiAgent's target/lastTarget is missing or
        /// unattackable (downed / out-of-arena), point both at the nearest attackable player unit (host player or a
        /// client ghost via GameManager.Players). The tree's erupt behaviour-tree node requires lastTarget != null, so
        /// without this a remotely-started fight never surfaces. Native perception keeps working: we only step in when
        /// the current target is invalid, so a host player fighting in-room is never overridden. ~4 Hz. Never throws.</summary>
        private static void TickHostPurePuppetBossTarget()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextPurePuppetTargetCheck) return;
                _nextPurePuppetTargetCheck = now + 0.25f;

                List<KeyValuePair<string, Entry>> bosses = null;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (e.Adapter == null || !(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        bool pure = false; try { pure = e.Adapter.ClientBossIsPurePuppet(e.Component); } catch { }
                        if (!pure || _terminalDead.Contains(kv.Key)) continue;
                        (bosses ??= new List<KeyValuePair<string, Entry>>()).Add(kv);
                    }
                }
                if (bosses == null) return;

                foreach (var kv in bosses)
                {
                    var adapter = kv.Value.Adapter; var component = kv.Value.Component;
                    if (!SafeStarted(adapter, component)) continue;
                    if (!(adapter.GetHealthUnit(component) is Component bossNpc) || bossNpc == null) continue;
                    var aiAgent = BossReflect.GetMember(bossNpc, "AiAgent") ?? BossReflect.GetMember(bossNpc, "aiAgent");
                    if (aiAgent == null) continue;
                    var tf = aiAgent.GetType().GetField("target", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    var ltf = aiAgent.GetType().GetField("lastTarget", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (tf == null || ltf == null) continue;

                    bool filter = false, gated = false; HashSet<string>? members = null;
                    try
                    {
                        filter = Plugin.Cfg.ExcludeOutOfRoomPlayersFromBossAttacks.Value;
                        if (filter) gated = ArenaLockdownManager.TryGetActiveArenaInRoom(out members);
                    }
                    catch { }

                    bool IsValid(object? u) => u != null && !(u is UnityEngine.Object o && o == null)
                        && (!filter || SULFURTogether.Patches.CousinArmPatches.IsTargetAttackable(u, gated, members));
                    object? cur = tf.GetValue(aiAgent);
                    object? last = ltf.GetValue(aiAgent);
                    if (IsValid(cur) && IsValid(last)) continue; // native perception is doing fine — hands off

                    // Nearest attackable player unit to the boss.
                    var units = SULFURTogether.Patches.CousinArmPatches.GatherPlayerUnits();
                    object? pick = null; float best = float.MaxValue;
                    Vector3 bp = bossNpc.transform.position;
                    foreach (var u in units)
                    {
                        if (!IsValid(u) || !(u is Component uc) || uc == null) continue;
                        float d = (uc.transform.position - bp).sqrMagnitude;
                        if (d < best) { best = d; pick = u; }
                    }
                    if (pick == null) continue; // nobody attackable — leave the native state

                    if (!IsValid(cur)) tf.SetValue(aiAgent, pick);
                    if (!IsValid(last)) ltf.SetValue(aiAgent, pick);
                    if (now - _lastBossTargetLogAt >= 5f)
                    {
                        _lastBossTargetLogAt = now;
                        Plugin.Log.Info($"[BossTarget] host aimed pure-puppet boss at {((pick as Component)?.name ?? pick.ToString())} key={kv.Key} (target was {(cur == null ? "null" : "unattackable")})");
                    }
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossTarget] TickHostPurePuppetBossTarget failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static float _nextTerrorMechTick;

        /// <summary>TB-MECH host cadence (~8 Hz): stream the root-spin angle for every started pure-puppet boss.</summary>
        private static void TickHostTerrorMechanics()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextTerrorMechTick) return;
                _nextTerrorMechTick = now + 0.12f;
                List<object> bosses = null;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (e.Adapter == null || !(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        bool pure = false; try { pure = e.Adapter.ClientBossIsPurePuppet(e.Component); } catch { }
                        if (!pure || _terminalDead.Contains(kv.Key)) continue;
                        if (!SafeStarted(e.Adapter, e.Component)) continue;
                        (bosses ??= new List<object>()).Add(e.Component);
                    }
                }
                if (bosses != null) foreach (var b in bosses) TerrorbaumMechanicSync.HostStreamRoot(b);
            }
            catch { }
        }

        private static float _nextBossVisProbe;

        /// <summary>TB probe (Log359 "主机看不见boss/craw"): every 5 s during a started pure-puppet fight, dump the boss
        /// body's render/animator state on THIS end — same line on host and client, so diffing the two logs pins down
        /// exactly which mechanism hides the boss on one end (renderer disabled vs forceRenderingOff (room LOD) vs
        /// animator culled vs GO inactive vs actually-elsewhere). Read-only. Never throws.</summary>
        private static void TickBossVisibilityProbe()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextBossVisProbe) return;
                _nextBossVisProbe = now + 5f;

                List<KeyValuePair<string, Entry>> bosses = null;
                lock (_lock)
                {
                    foreach (var kv in _registry)
                    {
                        var e = kv.Value;
                        if (e.Adapter == null || !(e.Component is UnityEngine.Object uo) || uo == null) continue;
                        bool pure = false; try { pure = e.Adapter.ClientBossIsPurePuppet(e.Component); } catch { }
                        if (!pure || _terminalDead.Contains(kv.Key)) continue;
                        (bosses ??= new List<KeyValuePair<string, Entry>>()).Add(kv);
                    }
                }
                if (bosses == null) return;

                foreach (var kv in bosses)
                {
                    if (!SafeStarted(kv.Value.Adapter, kv.Value.Component)) continue;
                    if (!(kv.Value.Adapter.GetHealthUnit(kv.Value.Component) is Component body) || body == null) continue;
                    var go = body.gameObject;
                    var rends = go.GetComponentsInChildren<Renderer>(true);
                    int rTotal = rends.Length, rEnabled = 0, rForceOff = 0, rVisible = 0;
                    foreach (var r in rends)
                    {
                        if (r == null) continue;
                        if (r.enabled) rEnabled++;
                        if (r.forceRenderingOff) rForceOff++;
                        if (r.isVisible) rVisible++;
                    }
                    var anim = go.GetComponentInChildren<Animator>(true);
                    string animState = anim == null ? "none"
                        : $"enabled={anim.enabled} culling={anim.cullingMode} speed={anim.speed:0.0}";
                    string bossRoom = (BossReflect.GetMember(body, "currentRoom") as Component)?.name ?? "?";
                    string playerInfo = "?";
                    try
                    {
                        var pu = BossDamageReflect.ResolveHostPlayerUnit() as Component;
                        if (pu != null)
                        {
                            string pRoom = (BossReflect.GetMember(pu, "currentRoom") as Component)?.name ?? "?";
                            playerInfo = $"playerPos={pu.transform.position:F1} playerRoom={pRoom} dist={(pu.transform.position - body.transform.position).magnitude:0.0}";
                        }
                    }
                    catch { }
                    Plugin.Log.Info($"[BossVis] mode={NetGameplaySyncBridge.BossMode} boss={go.name} active={go.activeInHierarchy} pos={body.transform.position:F1} renderers={rTotal} enabled={rEnabled} forceOff={rForceOff} visible={rVisible} animator[{animState}] bossRoom={bossRoom} {playerInfo} key={kv.Key}");
                }
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossVis] probe failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>TB-ANIM: HOST — a Terrorbaum visibility-state mutator just ran natively (StartDigging /
        /// OnStartEruptAttack / OnEruptStartAoe / OnRootStart, Harmony postfixes). Broadcast it so the pure-puppet
        /// client replays the same native mutator — without this one end shows a standing tree while the other end's
        /// tree is underground (Log358). No-op off-host / for an unregistered boss. Never throws.</summary>
        public static void OnHostTerrorStateEvent(object helper, string eventName, bool hasPos, Vector3 pos)
        {
            try
            {
                if (!Enabled || helper == null || NetGameplaySyncBridge.BossMode != NetMode.Host) return;
                if (!TryGetEncounterKeyForBoss(helper, out string key, out string bossType)) return;
                NetGameplaySyncBridge.BroadcastHostBossDiscreteEvent(new NetBossDiscreteEvent
                {
                    EncounterKey = key, BossType = bossType, EventName = eventName, HasPos = hasPos, Position = pos,
                });
                if (LogOn) Plugin.Log.Info($"[BossAnimSync] host broadcast {eventName}{(hasPos ? $" pos={pos:F1}" : "")} key={key}");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[BossAnimSync] OnHostTerrorStateEvent failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>TB-ANIM: CLIENT — should this pure-puppet boss's local damage-dealing animation event (slam/erupt
        /// damage) be swallowed? The client replays the host's attack ANIMATIONS, but their damage stays
        /// host-authoritative (the host's slam hits the ghost proxy and is forwarded to the owning client) — running
        /// the local anim-damage too would double-hit the client player. Host is never blocked.</summary>
        public static bool ShouldBlockClientPurePuppetBossAnimDamage(object helper)
        {
            try
            {
                if (!Enabled || helper == null || NetGameplaySyncBridge.BossMode != NetMode.Client) return false;
                var adapter = ResolveAdapter(helper);
                return adapter != null && adapter.ClientBossIsPurePuppet(helper);
            }
            catch { return false; }
        }

        // ================================================================== per-frame tick (from Plugin.Update)

        /// <summary>Phase 5.4-E2: drains deferred post-apply verifications and prunes stale continuation windows.
        /// Called from Plugin.Update. Never throws.</summary>
        public static void Tick()
        {
            try
            {
                if (!Enabled) return;

                // GU111-2: each sub-tick that is its own method runs through TickGuard, so one that throws (or cannot
                // JIT on a new game build, as DesertGhostMissiles.Tick did on 1.1.1) no longer stops the rest of this tick.
                TickGuard.Run("BossEncounter.RunScope", TickRunScope);
                TickGuard.Run("BossEncounter.HostStateBroadcast", TickHostBossStateBroadcast); // Phase 5.4-E4.2: periodic boss health/state push (host)
                TickGuard.Run("BossEncounter.PendingIntroArms", TickPendingIntroArms);         // PF-ArmDefer: intro arm replays waiting for the boss's arms
                TickGuard.Run("DesertGhostMissiles", DesertGhostMissiles.Tick);                // F4-MISSILE D2: advance the visual twins of the homing missiles

                // TB: a pure-puppet boss (Terrorbaum) must NEVER run its own fight mechanics on the client — it is a puppet
                // driven entirely by the host (position/animation mirror + host-authoritative health/death). TriggerFight
                // (run when the client applies the host start, or if the client raced ahead into the encounter) enables the
                // boss's local mechanic drivers; re-assert them OFF every frame so the client stays inert. Host is untouched.
                if (NetGameplaySyncBridge.BossMode == NetMode.Client)
                {
                    List<KeyValuePair<string, Entry>> puppetBosses = null;
                    lock (_lock)
                    {
                        foreach (var kv in _registry)
                        {
                            var e = kv.Value;
                            if (e.Adapter == null || !(e.Component is UnityEngine.Object uo) || uo == null) continue;
                            bool pure = false; try { pure = e.Adapter.ClientBossIsPurePuppet(e.Component); } catch { }
                            if (!pure) continue;
                            (puppetBosses ??= new List<KeyValuePair<string, Entry>>()).Add(kv);
                        }
                    }
                    if (puppetBosses != null)
                        foreach (var kv in puppetBosses)
                        {
                            int n = kv.Value.Adapter.SuppressClientMechanics(kv.Value.Component, out string sd);
                            if (n > 0) Plugin.Log.Info($"[BossPuppet] suppressed client boss mechanics key={kv.Key}: {sd}");
                        }
                }

                // TB-TGT: HOST — keep a started pure-puppet boss (Terrorbaum) pointed at an ATTACKABLE player. The
                // vanilla tree only ever acquires a target through its own LOS perception, and its erupt node requires
                // aiAgent.lastTarget != null — so a fight started remotely (client picked "fight" while the host was
                // across the map) leaves the host tree underground with no target FOREVER (Log358: "boss不在"). When
                // the current target is missing or unattackable (downed / out-of-room), aim the AiAgent at the nearest
                // attackable player unit (host player or a client ghost — same rules as the Cousin arm group throw).
                if (NetGameplaySyncBridge.BossMode == NetMode.Host) TickGuard.Run("BossEncounter.PurePuppetTarget", TickHostPurePuppetBossTarget);

                // TB-MECH: host streams the root-spin angle (~8 Hz while active); client eases vines + releases due
                // sky-spike preview markers.
                if (NetGameplaySyncBridge.BossMode == NetMode.Host) TickGuard.Run("BossEncounter.TerrorMechanics", TickHostTerrorMechanics);
                else
                {
                    TickGuard.Run("TerrorbaumMechanicSync.Client", TerrorbaumMechanicSync.TickClient);
                    TickGuard.Run("BossEncounter.ClientAbsorbBatch", FlushClientAbsorbBatch);
                }

                // TB probe (Log359): both ends dump the boss's render/animator state during a started fight so the
                // "boss invisible on one end" report can be pinned to a concrete mechanism by diffing the two logs.
                TickGuard.Run("BossEncounter.VisibilityProbe", TickBossVisibilityProbe);

                // TB-D: catch-up a deferred boss-own-dialog mirror once the local player is in the arena (membership caught up).
                string? mirrorKey, mirrorEvent; lock (_lock) { mirrorKey = _pendingMirrorKey; mirrorEvent = _pendingMirrorEvent; }
                if (mirrorKey != null)
                {
                    bool drop = false;
                    if (!TryFindLocalEncounter(mirrorKey, out var mAdapter, out var mComp)) drop = true;
                    else if (SafeStarted(mAdapter, mComp)) drop = true; // fight started → no pre-fight dialog to show
                    else { lock (_lock) { if (_bossOwnDialogLocallyOpen.Contains(mirrorKey)) drop = true; } }
                    if (drop) { lock (_lock) { if (_pendingMirrorKey == mirrorKey) { _pendingMirrorKey = null; _pendingMirrorEvent = null; } } }
                    else if (ArenaLockdownManager.IsLocalPlayerInActiveArena())
                    {
                        lock (_lock) { _applyingHostDialogOpen = true; _pendingMirrorKey = null; _pendingMirrorEvent = null; }
                        try { bool mok = mAdapter.TryApplyDiscreteEvent(mComp, mirrorEvent, false, Vector3.zero, out string md);
                              if (mok) lock (_lock) { _bossOwnDialogLocallyOpen.Add(mirrorKey); }
                              Plugin.Log.Info($"[BossDialogSync] dialog open mirror catch-up (entered arena) key={mirrorKey} ok={mok}: {md}"); }
                        finally { lock (_lock) { _applyingHostDialogOpen = false; } }
                    }
                }

                // Phase 5.4-E4: deferred dialog finalize — Stop the local boss dialog as soon as it becomes active
                // within the window (it often opens just after the commit). Prune under lock; finalize outside it.
                string? finalizeKey = null;
                lock (_lock)
                {
                    if (_pendingDialogFinalize.Count > 0)
                    {
                        float pnow = Time.realtimeSinceStartup;
                        for (int i = _pendingDialogFinalize.Count - 1; i >= 0; i--)
                            if (pnow > _pendingDialogFinalize[i].Until) _pendingDialogFinalize.RemoveAt(i);
                        if (_pendingDialogFinalize.Count > 0) finalizeKey = _pendingDialogFinalize[0].Key;
                    }
                }
                if (finalizeKey != null)
                {
                    try
                    {
                        if (BossDialogReflect.IsDialogActive() && BossDialogReflect.TryFinalizeCurrentDialog(out string d))
                            Plugin.Log.Info($"[BossDialogCommit] deferred dialog finalized key={finalizeKey}: {d}");
                    }
                    catch { }
                }

                // G5: apply a pending Witch Phase 2 manifest once the local dome witches are ready (async spawn).
                PendingP2Manifest? p2pending = null;
                lock (_lock) { p2pending = _pendingP2Manifest; }
                if (p2pending != null)
                {
                    float pnow = Time.realtimeSinceStartup;
                    if (pnow > p2pending.Until) { lock (_lock) { if (_pendingP2Manifest == p2pending) _pendingP2Manifest = null; } Plugin.Log.Warn($"[WitchP2] pending manifest expired (local never ready) {p2pending.Msg.ToCompact()}"); }
                    else if (TryFindLocalEncounter(p2pending.Msg.EncounterKey, out var pa, out var pc) && pa is WitchBossControllerAdapter pwa && pwa.IsPhase2Ready(pc, p2pending.Msg.DomeCount))
                    {
                        lock (_lock) { if (_pendingP2Manifest == p2pending) _pendingP2Manifest = null; }
                        Plugin.Log.Info($"[WitchP2] client applying pending manifest (now ready) {p2pending.Msg.ToCompact()}");
                        ApplyP2ManifestNow(pwa, pc, p2pending.Msg);
                    }
                }

                // F6: drain deferred eye-phase completion after-snapshots (log before→after of the host-authorized
                // RestartPhases; flag if the Client is still stuck in Phase 5 / invulnerable / did not return to centre).
                List<PendingEyeComplete>? eyeDue = null;
                lock (_lock)
                {
                    if (_pendingEyeComplete.Count > 0)
                    {
                        float now = Time.realtimeSinceStartup;
                        for (int i = _pendingEyeComplete.Count - 1; i >= 0; i--)
                            if (_pendingEyeComplete[i].DueAt <= now) { (eyeDue ??= new List<PendingEyeComplete>()).Add(_pendingEyeComplete[i]); _pendingEyeComplete.RemoveAt(i); }
                    }
                }
                if (eyeDue != null)
                {
                    foreach (var v in eyeDue)
                    {
                        if (!TryFindLocalEncounter(v.Key, out var a, out var c) || !a.TryReadEyeCompletionDiag(c, out int phaseA, out int restartA, out bool invulnA, out Vector3 posA))
                        { Plugin.Log.Warn($"[LuciaEye] cycle-complete verify: encounter gone key={v.Key} cycle={v.Cycle}"); continue; }
                        Plugin.Log.Info($"[LuciaEye] currentPhase {v.PhaseBefore} -> {phaseA}");
                        Plugin.Log.Info($"[LuciaEye] restartCounter {v.RestartBefore} -> {restartA}");
                        Plugin.Log.Info($"[LuciaEye] invulnerable {v.InvulnBefore} -> {invulnA}");
                        Plugin.Log.Info($"[LuciaEye] position {v.PosBefore:F1} -> {posA:F1}");
                        bool leftPhase5 = phaseA != 5;
                        bool restarted = restartA > v.RestartBefore;
                        if (leftPhase5 || restarted)
                            Plugin.Log.Info($"[LuciaEye] restart routine / StartPhase observed (phase {v.PhaseBefore}->{phaseA}, restartCounter {v.RestartBefore}->{restartA}) key={v.Key}");
                        else
                            Plugin.Log.Warn($"[LuciaEye] STILL stuck after RestartPhases key={v.Key}: phase remained {phaseA}{(phaseA == 5 ? " (phase remained 5)" : "")}{(invulnA ? " (invulnerable remained true)" : "")} (return-to-center / StartPhase did not run)");
                    }
                }

                List<PendingVerify>? due = null;
                lock (_lock)
                {
                    if (_pendingVerify.Count > 0)
                    {
                        float now = Time.realtimeSinceStartup;
                        for (int i = _pendingVerify.Count - 1; i >= 0; i--)
                        {
                            if (_pendingVerify[i].DueAt <= now)
                            {
                                (due ??= new List<PendingVerify>()).Add(_pendingVerify[i]);
                                _pendingVerify.RemoveAt(i);
                            }
                        }
                    }
                }

                if (due != null)
                {
                    foreach (var v in due)
                    {
                        if (!TryFindLocalEncounter(v.Key, out var adapter, out var component)) continue;
                        bool started = SafeStarted(adapter, component);
                        bool contActive = IsContinuationActive(v.Key, out _);
                        if (!started && IsAwaitingFightCommit(v.Key, adapter, component))
                        {
                            // A dialog-gated boss only starts once a player closes its intro dialog, which can take any
                            // amount of time; judging it 2 s after the start was a false "incomplete" on every encounter.
                            // Look again after the commit, which starts the fight on this end synchronously. A commit
                            // that never arrives is still reported, once, after a wait no dialog normally needs.
                            float waited = Time.realtimeSinceStartup - v.QueuedAt;
                            if (waited >= AwaitFightCommitReportSeconds)
                            {
                                BossApplyIncomplete++;
                                Plugin.Log.Warn($"[BossEncounter] host-authority start still waiting for the dialog-close fight commit after {waited:0}s key={v.Key} source={v.Source} after[{SafeDescribe(adapter, component)}]");
                                continue;
                            }
                            if (!v.Deferred && LogOn)
                                Plugin.Log.Info($"[BossEncounter] host-authority start verification waits for the dialog-close fight commit key={v.Key}");
                            v.Deferred = true;
                            v.DueAt = Time.realtimeSinceStartup + 2f;
                            lock (_lock) { _pendingVerify.Add(v); }
                            continue;
                        }
                        if (started)
                        {
                            if (LogOn) Plugin.Log.Info($"[BossEncounter] host-authority start verified key={v.Key} source={v.Source} after[{SafeDescribe(adapter, component)}] continuationActive={contActive}");
                        }
                        else
                        {
                            BossApplyIncomplete++;
                            Plugin.Log.Warn($"[BossEncounter] host-authority start incomplete key={v.Key} source={v.Source} invoked={v.Invoked} after[{SafeDescribe(adapter, component)}] continuationActive={contActive} expected={DescribeExpectedChain(adapter)}");
                        }
                    }
                }

                // Prune windows whose start+grace elapsed (cheap; IsContinuationActive removes them lazily).
                lock (_lock)
                {
                    if (_continuation.Count > 0)
                    {
                        float now = Time.realtimeSinceStartup;
                        List<string>? drop = null;
                        foreach (var kv in _continuation)
                        {
                            var w = kv.Value;
                            if (w.StartObserved && (now - w.StartObservedAt) > ContinuationGraceSeconds)
                                (drop ??= new List<string>()).Add(kv.Key);
                        }
                        if (drop != null) foreach (var k in drop) _continuation.Remove(k);
                    }
                }
            }
            catch (Exception ex)
            {
                TickGuard.Report("BossEncounter", ex);
            }
        }

        private static string DescribeExpectedChain(IBossEncounterAdapter adapter)
        {
            try { return adapter.StartChainMethods.Length == 0 ? "<none>" : string.Join("->", adapter.StartChainMethods); }
            catch { return "<err>"; }
        }

        public static string FormatCounters()
            => $"discovered={BossEncounterDiscovered} broadcast={BossStartBroadcast} reqSent={BossStartRequestSent} reqRecv={BossStartRequestReceived} " +
               $"applied={BossStartApplied} applyFailed={BossStartApplyFailed} blocked={BossLocalStartBlocked} rejectSession={BossStartRejectedSession} notFound={BossEncounterNotFound} " +
               $"contAllowed={BossContinuationAllowed} contBlocked={BossContinuationBlocked} applyIncomplete={BossApplyIncomplete} dupSuppressed={BossDuplicateSuppressed} " +
               $"dlgReq={BossDialogCommitRequested} dlgBroadcast={BossDialogCommitBroadcast} dlgApplied={BossDialogCommitApplied} dlgEntrySuppressed={BossDialogEntrySuppressed} stateBroadcast={BossStateBroadcast} stateApplied={BossStateApplied} " +
               $"hitSent={BossHitClientSent} hitRecv={BossHitHostRecv} hitApplied={BossHitHostApplied} hitRejected={BossHitHostRejected} hitVisSent={BossHitVisualSent} hitVisPlayed={BossHitVisualPlayed} " +
               $"poolSent={BossDiscreteSent} poolApplied={BossDiscreteApplied} poolClientBlocked={BossDiscreteClientSelfFired} deathBroadcast={BossDeathBroadcast} deathApplied={BossDeathApplied} terminal={_terminalDead.Count} " +
               $"eyeReportSent={LuciaEyeReportSent} eyeReportRecv={LuciaEyeReportRecv} eyeAccepted={LuciaEyeAccepted} eyeRejected={LuciaEyeRejected} eyeStateBroadcast={LuciaEyeStateBroadcast} eyeStateApplied={LuciaEyeStateApplied} eyeResidualCleared={LuciaEyeResidualCleared} " +
               $"luciaDeathBroadcast={LuciaDeathBroadcast} luciaDeathApplied={LuciaDeathApplied} " +
               $"witchPhaseBroadcast={WitchPhaseBroadcast} witchPhaseApplied={WitchPhaseApplied} witchPhaseBlockedLocal={WitchPhaseBlockedLocal} witchPhaseStaleIgnored={WitchPhaseStaleIgnored} " +
               $"witchP2ManifestBroadcast={WitchP2ManifestBroadcast} witchP2ManifestApplied={WitchP2ManifestApplied} witchP2ResultBroadcast={WitchP2ResultBroadcast} witchP2ResultApplied={WitchP2ResultApplied} registry={_registry.Count}";
    }
}
