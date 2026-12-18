using HarmonyLib;
using System;
using System.Linq;
using System.Reflection;
using UnityEngine;
using SULFURTogether.Config;
using SULFURTogether.Logging;
using SULFURTogether.Networking;
using SULFURTogether.Networking.Gameplay;
using SULFURTogether.ReverseProbe;

namespace SULFURTogether.Patches
{
    internal static class ReverseProbePatches
    {
        // ------------------------------------------------------------------ entry

        public static void Apply(Harmony harmony)
        {
            // Functional Unit.ReceiveDamage patches register FIRST and unconditionally — before the EnableReverseProbe
            // master gate and outside every [Probe] Enable* switch — so no diagnostic toggle can disable combat. The
            // prefix does downed-player/client damage suppression + host→client forwarding; the postfix does host Npc
            // health-sync. (Previously gated by EnableDamageProbe/EnableUnitProbe/EnableReverseProbe — a disguised
            // functional switch that broke combat when toggled off as a "log".)
            ApplyDamageForwardPatches(harmony);

            if (!Cfg.EnableReverseProbe.Value)
            {
                Log.Info("[ReverseProbe] Disabled by config.");
                return;
            }

            ApplyGameManagerPatches(harmony);
            ApplyUnitPatches(harmony);
            ApplyNpcPatches(harmony);
            ApplyAiAgentPatches(harmony);
            ApplyUnitManagerPatches(harmony);
            ApplyLootManagerPatches(harmony);
            ApplyInteractionManagerPatches(harmony);
            ApplyInventoryItemPatches(harmony);
            ApplyWeaponProjectilePatches(harmony);
            ApplyNextLevelTriggerPatches(harmony);
            ApplyInputReaderPatches(harmony);
            ApplyLevelGenPatches(harmony);
            ApplyTeleportDiagPatches(harmony);
            ApplyRemotePlayerTargetProxyPatches(harmony);
            ApplyDownedPlayerUntargetablePatches(harmony);
            ApplyMultiPlayerActivationPatches(harmony);
            ApplyBatchedRaycastSweepPatches(harmony);
            ApplyAutoPoolGetSafetyPatches(harmony);
            ApplyPooledDestroyDiagPatches(harmony);

            Log.Info("[ReverseProbe] All probes registered.");
        }

        // ------------------------------------------------------------------ shortcuts

        private static STLogger   Log => Plugin.Log;
        private static CoopConfig Cfg => Plugin.Cfg;

        private static string F(object? o)        => ReverseProbeFormatter.FormatInstance(o);
        private static string ID(object? o)       => ReverseProbeFormatter.GetInstanceId(o);
        private static string V(Vector3 v)        => ReverseProbeFormatter.FormatVector3(v);
        private static string ItemName(object? o) => ReverseProbeFormatter.FormatItemName(o);

        // The damage source travels as a boxed DamageSourceData struct — argument index 1 of the real ReceiveDamage
        // overload (see ApplyDamageForwardPatches). Both readers below cache their FieldInfo keyed on the concrete
        // type name, so a shape change re-resolves rather than returning a stale field.
        private const int DamageSourceArgIndex = 1;

        private static object? DamageSourceOf(object[]? args) =>
            (args != null && args.Length > DamageSourceArgIndex) ? args[DamageSourceArgIndex] : null;

        // The real overload carries no DamageTypes parameter — DamageSourceData.damageType holds it (the wrapper
        // stamps it there). Returns the boxed enum so callers can Convert.ToInt32 it, or null when unreadable.
        private static string? _dsdTypeField_typeName;
        private static System.Reflection.FieldInfo? _dsdTypeField;
        private static object? ReadDamageType(object? source)
        {
            if (source == null) return null;
            try
            {
                var t = source.GetType();
                if (_dsdTypeField == null || _dsdTypeField_typeName != t.FullName)
                {
                    _dsdTypeField = t.GetField("damageType",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    _dsdTypeField_typeName = t.FullName;
                }
                return _dsdTypeField?.GetValue(source);
            }
            catch { return null; }
        }

        private static int ReadDamageTypeInt(object? source)
        {
            try { var v = ReadDamageType(source); return v == null ? 0 : Convert.ToInt32(v); }
            catch { return 0; }
        }

        // Issue #2: true when a ReceiveDamage source is a periodic damage-over-time tick. The game's AttributeEffect
        // stamps DamageSourceData.name = "PeriodicModifier" on every poison/fire/bleed tick (DamageSourceData is a
        // struct, so this arrives boxed). Used to keep enemy DoT client-local instead of double-counting it through
        // the host→proxy damage-forward channel.
        private static string? _dsdNameField_typeName;
        private static System.Reflection.FieldInfo? _dsdNameField;
        private static bool IsPeriodicDotSource(object? source)
        {
            if (source == null) return false;
            try
            {
                var t = source.GetType();
                if (_dsdNameField == null || _dsdNameField_typeName != t.FullName)
                {
                    _dsdNameField = t.GetField("name",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    _dsdNameField_typeName = t.FullName;
                }
                return _dsdNameField != null && (_dsdNameField.GetValue(source) as string) == "PeriodicModifier";
            }
            catch { return false; }
        }

        private static HarmonyMethod Pre(string name) =>
            new HarmonyMethod(typeof(ReverseProbePatches)
                .GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static HarmonyMethod Post(string name) =>
            new HarmonyMethod(typeof(ReverseProbePatches)
                .GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static HarmonyMethod Fin(string name) =>
            new HarmonyMethod(typeof(ReverseProbePatches)
                .GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        // ------------------------------------------------------------------ infrastructure

        private static Type? FindType(string fullName)
        {
            var t = AccessTools.TypeByName(fullName);
            if (t == null) Log.Warn($"[ReverseProbe] Type not found: {fullName}");
            return t;
        }

        private static void TryPatch(Harmony harmony, Type type, string method,
            HarmonyMethod? prefix, HarmonyMethod? postfix, Type[]? paramTypes = null)
        {
            try
            {
                var mi = paramTypes != null
                    ? AccessTools.Method(type, method, paramTypes)
                    : AccessTools.Method(type, method);
                if (mi == null) { Log.Warn($"[ReverseProbe] Method not found: {type.Name}.{method}"); return; }
                harmony.Patch(mi, prefix: prefix, postfix: postfix);
                Log.Debug($"[ReverseProbe] Patched {type.Name}.{method}");
            }
            catch (Exception ex)
            {
                Log.Error($"[ReverseProbe] Patch failed {type.Name}.{method}: {ex.Message}");
            }
        }

        private static void PatchAllOverloads(Harmony harmony, Type type, string methodName,
            HarmonyMethod? prefix = null, HarmonyMethod? postfix = null)
        {
            var overloads = AccessTools.GetDeclaredMethods(type)
                .Where(m => m.Name == methodName).ToList();

            if (overloads.Count == 0) { Log.Warn($"[ReverseProbe] No overloads: {type.Name}.{methodName}"); return; }

            Log.Info($"[ReverseProbe] {type.Name}.{methodName} — {overloads.Count} overload(s):");
            foreach (var m in overloads)
            {
                var sig = $"({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})";
                Log.Info($"  [{m.GetParameters().Length}] {sig}");
                try { harmony.Patch(m, prefix: prefix, postfix: postfix); }
                catch (Exception ex) { Log.Error($"[ReverseProbe] Overload patch failed {type.Name}.{methodName}{sig}: {ex.Message}"); }
            }
        }

        // Functional (NOT diagnostic) ReceiveDamage patches, registered unconditionally by Apply() before any probe
        // gate — so no diagnostic toggle can disable combat. Two entry points:
        //  • Unit.ReceiveDamage — Pre: downed-player/client damage suppression + host→client forwarding; Post: host
        //    Npc health-sync (Phase 5.2 P0).
        //  • Npc.ReceiveDamage — Pre only (no postfix, would double-send): client→host hit forwarding, the core of
        //    client combat — TryClientBossHit / puppet damage authority / TrySendClientHitRequest.
        // Both were previously buried under [Probe] switches (EnableDamageProbe / EnableNpcProbe) that read like logs.
        // The high-frequency per-hit log lines inside both prefixes are separately gated by LogUnitReceiveDamage.
        //
        // Bind ONLY the real implementation — the overload taking DamageSourceData — never the convenience wrapper.
        // Unit declares two: `(float, DamageTypes, IDamager, Hitmesh.Data, Vector3?)` only validates its arguments and
        // builds a DamageSourceData before calling `(float, DamageSourceData, Hitmesh.Data, Vector3?)`, which is where
        // onHitRecieved, the Stats deduction and onDamageRecieved actually happen; Npc overrides just the latter.
        // Binding the real one alone gets every hit exactly once (patching both would run the prefix twice for
        // wrapper-routed damage), still catches callers that build their own DamageSourceData and skip the wrapper,
        // and leaves __args with a single known shape so the prefixes need no overload discrimination.
        private static MethodInfo? FindRealReceiveDamage(Type t) =>
            AccessTools.GetDeclaredMethods(t).FirstOrDefault(m =>
                m.Name == "ReceiveDamage"
                && m.GetParameters().Length >= 2
                && m.GetParameters()[1].ParameterType.Name == "DamageSourceData");

        private static void ApplyDamageForwardPatches(Harmony harmony)
        {
            var unitT = FindType("PerfectRandom.Sulfur.Core.Units.Unit");
            if (unitT != null)
            {
                var m = FindRealReceiveDamage(unitT);
                if (m == null)
                    Log.Error("[DamageForward] Unit.ReceiveDamage(DamageSourceData) not found — damage suppression and host→client forwarding are INACTIVE");
                else
                {
                    try { harmony.Patch(m, prefix: Pre(nameof(Unit_ReceiveDamage_Pre)), postfix: Post(nameof(Unit_ReceiveDamage_Post))); }
                    catch (Exception ex) { Log.Error($"[DamageForward] Unit.ReceiveDamage patch failed: {ex.Message}"); }
                }
            }
            var npcT = FindType("PerfectRandom.Sulfur.Core.Units.Npc");
            if (npcT != null)
            {
                var m = FindRealReceiveDamage(npcT);
                if (m == null)
                    Log.Error("[DamageForward] Npc.ReceiveDamage(DamageSourceData) not found — client→host hit forwarding is INACTIVE");
                else
                {
                    try { harmony.Patch(m, prefix: Pre(nameof(Npc_ReceiveDamage_Pre)), postfix: Post(nameof(Npc_ReceiveDamage_Post))); }
                    catch (Exception ex) { Log.Error($"[DamageForward] Npc.ReceiveDamage patch failed: {ex.Message}"); }
                }
            }
        }

        // helper: derive category from instance type name
        private static string GetUnitCategory(object? instance)
        {
            string tn = instance?.GetType().Name ?? "";
            if (tn.Contains("Breakable")) return "Breakable";
            if (tn == "Npc")             return "Npc";
            if (tn == "Player")          return "Player";
            return "Unit";
        }

        // RS-1: the Host's own peer id, for attributing unclaimed kills/hits to "the host's own player" rather than
        // leaving them unattributed.
        private static string RunStatsHostPeerId()
        {
            return NetRunStateBridge.TryGetLocalRunState(out var state) && !string.IsNullOrWhiteSpace(state.PeerId)
                ? state.PeerId : "host";
        }


        // ==================================================================
        // 1. GameManager
        // ==================================================================

        private static void ApplyGameManagerPatches(Harmony harmony)
        {
            if (!Cfg.EnablePlayerProbe.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.GameManager");
            if (t == null) return;

            TryPatch(harmony, t, "AddPlayer",     null,                              Post(nameof(GM_AddPlayer_Post)));
            TryPatch(harmony, t, "AddNpc",        null,                              Post(nameof(GM_AddNpc_Post)));
            TryPatch(harmony, t, "RemoveNpc",     Pre(nameof(GM_RemoveNpc_Pre)),     null);
            TryPatch(harmony, t, "SetState",      Pre(nameof(GM_SetState_Pre)),      null);
            TryPatch(harmony, t, "GoToLevel",     Pre(nameof(GM_GoToLevel_Pre)),     null);
            // Phase 5.4-D-1 P0-B: capture the AUTHORITATIVE level-transition target. SwitchLevelRoutine is the
            // final authority (CompleteLevel / debug "complete level" / necklace return / special boss jumps all
            // route through it), so its target — not the stale generation pending — defines chapter/level.
            PatchAllOverloads(harmony, t, "SwitchLevelRoutine", prefix: Pre(nameof(GM_SwitchLevelRoutine_Pre)));
            // Phase 5.3-J P0-4: capture generation inputs at the START of generation (before this level
            // mutates the used sets). Patched as a prefix on every StartLevelRoutineGraph overload.
            PatchAllOverloads(harmony, t, "StartLevelRoutineGraph", prefix: Pre(nameof(GM_StartLevelRoutineGraph_Pre)));
            TryPatch(harmony, t, "CompleteLevel", Pre(nameof(GM_CompleteLevel_Pre)), null);
            TryPatch(harmony, t, "ClearLevel",    Pre(nameof(GM_ClearLevel_Pre)),    null);
            // Phase 5.6-LK-P3: returning to the actual main menu (separate MainMenu.unity scene) resets the
            // client's 联机状态 so a re-entered save starts unlinked.
            TryPatch(harmony, t, "GoToMainMenu",  Pre(nameof(GM_GoToMainMenu_Pre)),  null);
            TryPatch(harmony, t, "PlayerDied",    Pre(nameof(GM_PlayerDied_Pre)),    null);
            // AWAIT-1: the canonical entry/exit of the press-to-continue window (level generated, player has not
            // entered yet). Diagnostic only — NetAwaitStartLevel reads the game's flag directly, it never mirrors it.
            TryPatch(harmony, t, "SetAwaitBeforeStartLevel", null, Post(nameof(GM_SetAwaitBeforeStartLevel_Post)));
        }

        private static void GM_AddPlayer_Post(object __instance, object player)
        {
            try
            {
                ReverseProbeSummary.IncrementPlayerAdded();
                ReverseProbeSummary.IncrementGmEvent();
                NetLevelSeed.ObserveGameManager(__instance, "GameManager.AddPlayer");
                ReverseProbeKnownObjects.RegisterPlayer(ID(player), F(player));
                NetRunStateBridge.ReportLocalPlayerObject(player);
                NetPlayerLifeManager.ReportLocalPlayerObject(player);
                Log.Info($"[GM] AddPlayer >> {F(player)}");
            }
            catch (Exception ex) { Log.Error($"[GM.AddPlayer] {ex.Message}"); }
        }
        private static void GM_AddNpc_Post(object __instance, object npc)
        {
            try
            {
                ReverseProbeSummary.IncrementGmEvent();
                ReverseProbeKnownObjects.RegisterNpc(ID(npc), F(npc));
                if (Cfg.EnableVerboseUnitSpawnProbe.Value) Log.Info($"[GM] AddNpc >> {F(npc)}"); // LOG-1: one per NPC
            }
            catch (Exception ex) { Log.Error($"[GM.AddNpc] {ex.Message}"); }
        }
        private static void GM_RemoveNpc_Pre(object __instance, object npc)
        {
            try { ReverseProbeSummary.IncrementGmEvent(); if (Cfg.EnableVerboseUnitSpawnProbe.Value) Log.Info($"[GM] RemoveNpc << {F(npc)}"); }
            catch (Exception ex) { Log.Error($"[GM.RemoveNpc] {ex.Message}"); }
        }
        // AWAIT-1: log entering/leaving the press-to-continue window. Postfix so it reports the settled state.
        private static void GM_SetAwaitBeforeStartLevel_Post(bool state)
        {
            try { NetAwaitStartLevel.NoteAwaitStateChanged(state); }
            catch (Exception ex) { Log.Error($"[AwaitStart] {ex.Message}"); }
            // NP-3: state==false is the player pressing continue, or a transition clearing the prompt out from under
            // them. Either way our black screen, controller lock and invulnerability come down with it.
            try { SeamlessStartLevelPatches.OnAwaitStateChanged(state); }
            catch (Exception ex) { Log.Error($"[SeamlessStart] {ex.Message}"); }
        }

        private static void GM_SetState_Pre(object __instance, object state)
        {
            try
            {
                ReverseProbeSummary.IncrementGmEvent();
                NetLevelSeed.ObserveGameManager(__instance, "GameManager.SetState");
                string stateName = state?.ToString() ?? "<unknown>";
                NetRunStateBridge.ReportGameState(stateName);
                Log.Info($"[GM] SetState << {stateName}");
            }
            catch (Exception ex) { Log.Error($"[GM.SetState] {ex.Message}"); }
        }
        // Phase 5.3-J P0-1: returns false to BLOCK the original GoToLevel. The Client load gate blocks
        // the first local (wrong-seed) generation and waits for the Host's generation input.
        private static bool GM_GoToLevel_Pre(object __instance, object chapterSO,
            int levelIndex, object loadingMode, string spawnIdentifier)
        {
            // HTG-DupGoTo: the GoToLevel twin of the duplicate-CompleteLevel block in GM_CompleteLevel_Pre. A client
            // relay leads the host into the next chapter (hub -> Caves) through GoToLevel, and SwitchLevelRoutine
            // keeps the host's player alive and in Playing state for its first 0.5 s of fade. If the host player
            // walks into the same exit in that window, a second GoToLevel starts a second SwitchLevelRoutine and the
            // level is generated twice with two seeds. Drop it while that local transition is in flight
            // (NetLocalTransition, set only once SwitchLevelRoutine really started, so a guard that latched for a
            // transition that never began cannot eat the host's exits). Menu and Death loads pass: a Death load is
            // the host's respawn (GoToChurchHub(Death) after PlayerDiedRoutine destroyed the player). A host-driven
            // follow runs under the load gate's reentry and passes too. OnCompleteLevelRoutine starts
            // SwitchLevelRoutine directly, so the host's own level advance never reaches this block.
            try
            {
                if (NetClientLoadGate.CurrentMode == NetMode.Host && NetLocalTransition.InFlight
                    && !NetClientLoadGate.IsHostDrivenLoadInProgress)
                {
                    string lmName = loadingMode?.ToString() ?? "";
                    if (lmName.IndexOf("menu", StringComparison.OrdinalIgnoreCase) < 0
                        && lmName.IndexOf("death", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        Log.Info($"[HostTransitionGuard] blocked duplicate GoToLevel (transition in flight) chapter={chapterSO} level={levelIndex} mode={lmName}");
                        return false;
                    }
                }
            }
            catch (Exception ex) { Log.Error($"[HostTransitionGuard] duplicate GoToLevel check failed: {ex.Message}"); }

            // CL-StaleExit: same window on a client (e.g. the hub's exit while it follows the host out of the hub).
            // Death and menu loads are not exits and keep their own handling.
            try
            {
                string lmName = loadingMode?.ToString() ?? "";
                if (lmName.IndexOf("death", StringComparison.OrdinalIgnoreCase) < 0
                    && lmName.IndexOf("menu", StringComparison.OrdinalIgnoreCase) < 0
                    && NetClientLoadGate.ShouldDropStaleExitTransition(out string staleReason))
                {
                    Log.Info($"[ClientLoadGate] dropped GoToLevel from the level being left chapter={chapterSO} level={levelIndex} mode={lmName} ({staleReason})");
                    return false;
                }
            }
            catch (Exception ex) { Log.Error($"[ClientLoadGate] stale-exit GoToLevel check failed: {ex.Message}"); }

            try
            {
                string chapterForGate = chapterSO?.ToString() ?? "<unknown>";
                string loadingModeForGate = loadingMode?.ToString() ?? "";
                // Phase 5.6-LK: while linked the client hands this load to the host. Capture the exact original
                // args so the gate can re-invoke a real local GoToLevel if the host never leads (timeout fallback).
                object gm = __instance; object chap = chapterSO; object lm = loadingMode; string sp = spawnIdentifier ?? "";
                System.Action fb = () => InvokeNativeGoToLevel(gm, chap, levelIndex, lm, sp);
                if (NetClientLoadGate.ShouldInterceptGoToLevel(chapterForGate, levelIndex, loadingModeForGate, sp, fb))
                {
                    NetLoadingFade.Show(); // native black fade while the relay round-trips (Phase 5.6-CL)
                    return false; // blocked: local generation suppressed until the host leads
                }
            }
            catch (Exception ex) { Log.Error($"[ClientLoadGate] GoToLevel gate check failed: {ex.Message}"); }

            try
            {
                ReverseProbeSummary.IncrementGmEvent();
                NetLevelSeed.BeginLevelTransition(__instance, "GameManager.GoToLevel");
                NetGameplayProbeManager.ClearLevelScoped("GameManager.GoToLevel");
                SULFURTogether.Networking.Gameplay.BreakableBreakManager.Clear(); // Phase 5.7-BR drop prev level's breakable registry
                SULFURTogether.Networking.Gameplay.ThrowableEffectManager.Clear(); // HZ-2 drop prev level's thrown-throwable tags
                SULFURTogether.Networking.Gameplay.GateSyncManager.Clear();        // Phase LD-1 drop prev level's gate registry
                SULFURTogether.Networking.Gameplay.DoorBlockerSyncManager.Clear(); // Phase DB-1 drop prev level's door registry
                SULFURTogether.Networking.Gameplay.OpenableDoorSyncManager.Clear(); // Phase KD drop prev level's key-door cache
                SULFURTogether.Networking.Gameplay.ChestSyncManager.Clear();       // SL-2 drop prev level's chest registry
                SULFURTogether.Networking.Gameplay.LootableSyncManager.Clear();     // SL-2b drop prev level's lootable registry
                SULFURTogether.Networking.Gameplay.TargetDummySyncManager.Clear();  // TD-1 drop prev level's target-dummy registry
                SULFURTogether.Networking.Gameplay.ArenaLockdownManager.Clear();    // Phase LD-2a drop prev level's lockdowns
                SULFURTogether.Networking.Gameplay.CardinalFightSyncManager.Clear(); // Phase BGC drop prev level's cardinal-room state
                SULFURTogether.Networking.Gameplay.WorldPickupManager.Clear();     // World item-drop: drop prev level's pickup registry
                SULFURTogether.Networking.Gameplay.TriggerSpawnSyncManager.Clear(); // Issue #5 drop prev level's fired-trigger set
                SULFURTogether.Networking.Gameplay.TriggerDoorSyncManager.Clear();  // RJ-4 drop prev level's fired door triggers
                SULFURTogether.Networking.Gameplay.CryptChallengeSyncManager.Clear(); // RJ-4 drop prev level's crypt completions
                SULFURTogether.Networking.Gameplay.WorldStateCatchUp.Clear();       // RJ-4 drop catch-up entries still waiting
                SULFURTogether.Networking.Gameplay.RuntimeSpawnManager.ClearLevel(); // RJ-3 drop prev level's mirror spawns under way
                SULFURTogether.Networking.Gameplay.EndlessSyncManager.Reset();      // EM-3 drop prev Endless run's wave-state baseline
                SULFURTogether.Networking.Gameplay.EndlessCardManager.Reset();      // EM-6b drop prev run's card-manifest event state
                SeamlessStartLevelPatches.Clear();                                  // NP-3 our black screen must never outlive its level
                string chapterName = chapterSO?.ToString() ?? "<unknown>";
                string loadingModeName = loadingMode?.ToString() ?? "";
                string spawn = spawnIdentifier ?? "";

                // NOTE: ChurchHub (the in-game hub / safe zone) usually loads with loadingMode=Menu (a level exit,
                // the end of the game and Endless use Normal, a death uses Death), so "menu" is
                // NOT a main-menu signal — the 联机状态 reset on save re-entry is hooked on GoToMainMenu instead
                // (which loads the separate MainMenu.unity scene). Keying it here wrongly unlinked the client on
                // every hub follow.

                // Phase 5.6-LK-P2 (Type B): latch the host's transition (its own F3/GoToLevel or a relay-led one)
                // so concurrent client relays defer instead of double-generating. Cleared at finalized snapshot.
                if (NetClientLoadGate.CurrentMode == NetMode.Host
                    && loadingModeName.IndexOf("menu", StringComparison.OrdinalIgnoreCase) < 0)
                    NetHostTransitionGuard.Begin("host-GoToLevel");
                NetRunStateBridge.ReportGoToLevel(chapterName, levelIndex, loadingModeName, spawn);
                // 5.4-D-1 P0-B: GoToLevel is an early hint for the transition target (SwitchLevelRoutine overrides).
                NetGenerationInputCapture.CaptureLevelTransition(chapterName, EnumToInt(chapterSO), levelIndex, loadingModeName, spawn, "GoToLevelPrefix");
                Log.Info($"[GM] GoToLevel << chapter={chapterName} level={levelIndex} mode={loadingModeName} spawn={spawn}");

                // Phase 5.3-I task C: snapshot the cross-level "used" exclusion sets at level entry. On the
                // Host this is the pre-generation input for the level it is about to load — exactly what a
                // drifted Client needs to reproduce the same candidate pools. Logged on both Host and Client.
                var usedSets = NetGameManagerUsedSets.CaptureLocal(__instance, chapterName, levelIndex);
                if (usedSets != null && Cfg.LogUsedSetsTrace.Value)
                {
                    Log.Info($"[UsedSetsTrace] GoToLevel chapter={chapterName} level={levelIndex} {usedSets.ToCompactString()}");
                    Log.Info($"[UsedSetsTrace]   usedChunks={NetHostUsedSets.Summary(usedSets.UsedChunksThisRun)}");
                    Log.Info($"[UsedSetsTrace]   usedEventsRun={NetHostUsedSets.Summary(usedSets.UsedEventsThisRun)}");
                    Log.Info($"[UsedSetsTrace]   usedEventsEnv={NetHostUsedSets.Summary(usedSets.UsedEventsThisEnvironment)}");
                }
            }
            catch (Exception ex) { Log.Error($"[GM.GoToLevel] {ex.Message}"); }
            return true; // allow original GoToLevel
        }

        // Phase 5.4-D-1 P0-B: SwitchLevelRoutine is the authoritative transition entry point. The prefix runs
        // when the iterator is created and receives the real (chapterSO, levelIndex, loadingMode, spawn). This
        // captures special boss jumps (e.g. Act_03_EndChurch:0, Act_01_Hedgemaze:0) that never go through GoToLevel.
        private static void GM_SwitchLevelRoutine_Pre(object[] __args)
        {
            try
            {
                if (__args == null || __args.Length == 0) return;
                object? chapterSO = __args[0];
                string chapterName = chapterSO?.ToString() ?? "<unknown>";
                int envId = EnumToInt(chapterSO);

                int levelIndex = -1;
                for (int i = 1; i < __args.Length; i++) { if (__args[i] is int li) { levelIndex = li; break; } }

                string loadingMode = __args.Length > 2 && __args[2] != null ? __args[2]!.ToString() ?? "" : "";
                string spawn = "";
                for (int i = __args.Length - 1; i >= 1; i--) { if (__args[i] is string s) { spawn = s; break; } }

                NetGenerationInputCapture.CaptureLevelTransition(chapterName, envId, levelIndex, loadingMode, spawn, "SwitchLevelRoutinePrefix");

                // #26 tougher enemies: this level's factors are fixed here, before it generates its enemies (every
                // route — GoToLevel, a level exit's CompleteLevel, a boss jump — reaches generation through here).
                Networking.Gameplay.TeamMarks.CoopBalance.OnLevelTransition(chapterName, levelIndex);

                // AWAIT-3: every route that reaches generation passes through SwitchLevelRoutine, so this is the
                // one place to notice "we are leaving while still parked at press-to-continue". StartLevelRoutineGraph
                // will shortly release the old ShowLevelNode's wait; arm its retirement before that happens so its
                // tail never runs against the incoming level.
                AwaitStartLevelPatches.ArmIfParked("SwitchLevelRoutine");

                // Phase 5.6-LK-P2 (Type B): catch-all latch for any host transition reaching generation.
                if (NetClientLoadGate.CurrentMode == NetMode.Host
                    && (loadingMode ?? "").IndexOf("menu", StringComparison.OrdinalIgnoreCase) < 0)
                    NetHostTransitionGuard.Begin("host-SwitchLevelRoutine");

                // RS-2: this is the authoritative "where is the Host actually taking everyone" decision point.
                // A hub-bound target while a Run is active ends the Run — finalize + broadcast immediately, before
                // anything else in this transition runs. A non-hub target while no Run is active starts a new one.
                if (NetClientLoadGate.CurrentMode == NetMode.Host)
                {
                    bool isHub = NetSceneClassify.IsHubOrSafeZoneChapter(chapterName);
                    if (isHub && NetRunStatsManager.RunActive)
                    {
                        var finalized = NetRunStatsManager.FinalizeAndSnapshot();
                        NetRunStatsClientCache.ApplyLocalFinalize(finalized.RunSeq, finalized.Players);
                        NetGameplaySyncBridge.BroadcastRunStatsFinalized(finalized);
                    }
                    else if (!isHub && !NetRunStatsManager.RunActive)
                    {
                        NetRunStatsManager.BeginRun();
                    }
                }
            }
            catch (Exception ex) { Log.Error($"[GM.SwitchLevelRoutine] {ex.Message}"); }
        }

        private static int EnumToInt(object? o)
        {
            try { if (o != null && o.GetType().IsEnum) return Convert.ToInt32(o); } catch { }
            return -1;
        }

        // Phase 5.3-J P0-4: host generation-input snapshot at generation start.
        private static void GM_StartLevelRoutineGraph_Pre(object __instance, object[] __args, MethodBase __originalMethod)
        {
            try
            {
                NetGenerationInputCapture.CaptureFromStartLevelRoutineGraph(__instance, __args, __originalMethod);
            }
            catch (Exception ex) { Log.Error($"[GenerationInputSnapshot] StartLevelRoutineGraph prefix failed: {ex.Message}"); }

            // GH-1: a new generation pass — arm the next SpawnGhost species pick to be seeded.
            try { GhostSpawnPatches.ResetForNewGeneration(); }
            catch (Exception ex) { Log.Error($"[GhostSpawn] generation reset failed: {ex.Message}"); }
        }

        // Phase 5.6-CL: bool prefix. SULFUR advances in-run sub-levels via CompleteLevel → SwitchLevelRoutine
        // (never GoToLevel), so the combat GoToLevel gate never sees an in-run advance. When a JOINED client
        // walks into a NextLevelTrigger we hand the transition to the host (relay) and block the local advance,
        // showing a native loading fade meanwhile, so everyone advances together instead of the client generating
        // its own level and getting yanked back by the host's run state.
        private static bool GM_CompleteLevel_Pre(object __instance)
        {
            try { ReverseProbeSummary.IncrementGmEvent(); Log.Info("[GM] CompleteLevel <<"); }
            catch (Exception ex) { Log.Error($"[GM.CompleteLevel] {ex.Message}"); }

            // A host CompleteLevel while a transition is ALREADY in flight is the reverse of the Type B race: a
            // client relay led the transition first (host GoToLevel already running) and the host player then walks
            // into the exit trigger during the fade window. Letting it through starts a SECOND SwitchLevelRoutine —
            // two generations interleave with two different seeds, the host's level is built from mixed state, and
            // the clients' clean load of the final seed produces a DIFFERENT layout (the caves same-seed
            // rooms=1-vs-2 desync). The guard covers [transition start → finalize]; gameState==Loading covers
            // [finalize → level running]. The in-flight transition already saves + advances, so a duplicate has no
            // side effect worth keeping.
            try
            {
                if (NetClientLoadGate.CurrentMode == NetMode.Host)
                {
                    bool guardActive = NetHostTransitionGuard.IsActive;
                    string gs = "";
                    try { gs = __instance?.GetType().GetProperty("gameState")?.GetValue(__instance)?.ToString() ?? ""; } catch { }
                    if (guardActive || string.Equals(gs, "Loading", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Info($"[HostTransitionGuard] blocked duplicate CompleteLevel (transition in flight: guard={guardActive} gameState={gs})");
                        return false;
                    }
                }
            }
            catch (Exception ex) { Log.Error($"[HostTransitionGuard] duplicate CompleteLevel check failed: {ex.Message}"); }

            // CL-StaleExit: the client-side twin. A client already loading the next level (here: following the host)
            // whose player walks into the old level's exit during the fade would relay a second advance. The load in
            // flight already takes it there, so the duplicate is dropped.
            try
            {
                if (NetClientLoadGate.ShouldDropStaleExitTransition(out string staleReason))
                {
                    Log.Info($"[ClientLoadGate] dropped CompleteLevel from the level being left ({staleReason})");
                    return false;
                }
            }
            catch (Exception ex) { Log.Error($"[ClientLoadGate] stale-exit CompleteLevel check failed: {ex.Message}"); }

            // Phase 5.6-LK-P2 (Type B): the host's OWN CompleteLevel starts an authoritative transition. Latch it
            // at the earliest point (the Cinematic window) so a client relay arriving mid-completion is deferred
            // instead of triggering a second generation of the same level.
            try { if (NetClientLoadGate.CurrentMode == NetMode.Host) NetHostTransitionGuard.Begin("host-CompleteLevel"); }
            catch (Exception ex) { Log.Error($"[HostTransitionGuard] CompleteLevel begin failed: {ex.Message}"); }

            try
            {
                if (TryComputeNextLevelTarget(__instance, out string chapter, out int level))
                {
                    object gm = __instance;
                    if (NetClientLoadGate.TryBeginClientLevelCompleteRelay(chapter, level, () => InvokeNativeCompleteLevel(gm), out string reason, out bool alreadyPending))
                    {
                        NetLoadingFade.Show();
                        Log.Info($"[ClientLoadGate] CompleteLevel intercepted -> host lead requested target={chapter}:{level} ({reason})");
                        return false; // block local advance; the host leads and the gated client follows
                    }
                    else if (alreadyPending)
                    {
                        // CL-BusyExit: a second exit while the gate already waits for the host to lead the first one.
                        // Running it locally generated a level of the client's own.
                        Log.Info($"[ClientLoadGate] dropped CompleteLevel: a transition is already pending target={chapter}:{level} ({reason})");
                        return false;
                    }
                    else
                    {
                        Log.Info($"[ClientLoadGate] CompleteLevel allowed locally target={chapter}:{level} reason={reason}");
                    }
                }
            }
            catch (Exception ex) { Log.Error($"[ClientLoadGate] CompleteLevel relay check failed: {ex.Message}"); }

            return true; // allow original CompleteLevel
        }

        // Reproduce GameManager.OnCompleteLevelRoutine's target math from the reverse-engineered source so the
        // relay carries the exact chapter:level the local complete would have produced: next sub-level, or the
        // next environment at level 0 on overflow.
        private static bool TryComputeNextLevelTarget(object gm, out string chapter, out int level)
        {
            chapter = ""; level = -1;
            if (gm == null) return false;
            Type t = gm.GetType();
            const BindingFlags f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            object? env = t.GetProperty("currentEnvironment", f)?.GetValue(gm)
                          ?? t.GetField("currentEnvironment", f)?.GetValue(gm);
            if (env == null) return false;

            object? curObj = t.GetProperty("currentLevelIndex", f)?.GetValue(gm)
                             ?? t.GetField("currentLevelIndex", f)?.GetValue(gm);
            if (curObj == null) return false;
            int curIndex = Convert.ToInt32(curObj);
            if (curIndex < 0) return false;

            // currentEnvironment.levels.Count
            int count = -1;
            object? levels = env.GetType().GetProperty("levels", f)?.GetValue(env)
                             ?? env.GetType().GetField("levels", f)?.GetValue(env);
            if (levels is System.Collections.ICollection col) count = col.Count;

            int next = curIndex + 1;
            if (count >= 0 && next >= count)
            {
                // Environment overflow → next environment, level 0 (GetNextEnvironment returns ChurchHub at act end).
                object? nextEnv = t.GetMethod("GetNextEnvironment", f)?.Invoke(gm, null);
                if (nextEnv == null) return false;
                chapter = nextEnv.ToString();
                level = 0;
            }
            else
            {
                object? id = env.GetType().GetProperty("id", f)?.GetValue(env)
                             ?? env.GetType().GetField("id", f)?.GetValue(env);
                if (id == null) return false;
                chapter = id.ToString();
                level = next;
            }
            return !string.IsNullOrWhiteSpace(chapter);
        }

        // Phase 5.6-CL timeout fallback: run the real local CompleteLevel under the reentry guard so our own
        // prefix does not re-intercept it (host was unresponsive — the client advances on its own).
        private static void InvokeNativeCompleteLevel(object gm)
        {
            try
            {
                var mi = gm.GetType().GetMethod("CompleteLevel", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (mi == null) { Log.Warn("[ClientLoadGate] local CompleteLevel fallback: method not found"); return; }
                NetClientLoadGate.BeginHostDrivenLoad();
                try { mi.Invoke(gm, null); }
                finally { NetClientLoadGate.EndHostDrivenLoad(); }
            }
            catch (Exception ex) { Log.Error($"[ClientLoadGate] local CompleteLevel fallback failed: {ex.Message}"); }
        }

        // Phase 5.6-LK timeout fallback for a client-led GoToLevel: re-invoke the original GoToLevel locally (under
        // the reentry guard so our own prefix does not re-intercept it) when the host never led — the client then
        // reaches its chosen level on its own (host unresponsive; local divergence no longer matters).
        private static void InvokeNativeGoToLevel(object gm, object chapterSO, int levelIndex, object loadingMode, string spawn)
        {
            try
            {
                MethodInfo mi = null;
                foreach (var m in gm.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (m.Name != "GoToLevel") continue;
                    var p = m.GetParameters();
                    if (p.Length == 4 && p[1].ParameterType == typeof(int) && p[3].ParameterType == typeof(string)) { mi = m; break; }
                }
                if (mi == null) { Log.Warn("[ClientLoadGate] local GoToLevel fallback: method not found"); return; }
                NetClientLoadGate.BeginHostDrivenLoad();
                try { mi.Invoke(gm, new object[] { chapterSO, levelIndex, loadingMode, spawn ?? "" }); }
                finally { NetClientLoadGate.EndHostDrivenLoad(); }
            }
            catch (Exception ex) { Log.Error($"[ClientLoadGate] local GoToLevel fallback failed: {ex.Message}"); }
        }
        // Phase 5.6-LK-P3: the real "return to main menu" (loads MainMenu.unity). Reset the client's 联机状态 to
        // its default so re-entering a save afterwards starts unlinked (not yanked to the host).
        private static void GM_GoToMainMenu_Pre(object __instance)
        {
            try
            {
                if (NetClientLoadGate.CurrentMode == NetMode.Client)
                    NetLinkState.ResetClientToDefault("returned-to-main-menu");
            }
            catch (Exception ex) { Log.Error($"[LinkState] GoToMainMenu reset failed: {ex.Message}"); }
        }
        private static void GM_ClearLevel_Pre(object __instance)
        {
            try
            {
                ReverseProbeSummary.IncrementGmEvent();
                NetLevelSeed.ObserveGameManager(__instance, "GameManager.ClearLevel");
                ReverseProbeKnownObjects.ClearLevelScopedObjects();
                NetGameplayProbeManager.ClearLevelScoped("GameManager.ClearLevel");
                SULFURTogether.Networking.Gameplay.BreakableBreakManager.Clear(); // Phase 5.7-BR drop prev level's breakable registry
                SULFURTogether.Networking.Gameplay.ThrowableEffectManager.Clear(); // HZ-2 drop prev level's thrown-throwable tags
                SULFURTogether.Networking.Gameplay.GateSyncManager.Clear();        // Phase LD-1 drop prev level's gate registry
                SULFURTogether.Networking.Gameplay.DoorBlockerSyncManager.Clear(); // Phase DB-1 drop prev level's door registry
                SULFURTogether.Networking.Gameplay.OpenableDoorSyncManager.Clear(); // Phase KD drop prev level's key-door cache
                SULFURTogether.Networking.Gameplay.ChestSyncManager.Clear();       // SL-2 drop prev level's chest registry
                SULFURTogether.Networking.Gameplay.LootableSyncManager.Clear();     // SL-2b drop prev level's lootable registry
                SULFURTogether.Networking.Gameplay.TargetDummySyncManager.Clear();  // TD-1 drop prev level's target-dummy registry
                SULFURTogether.Networking.Gameplay.ArenaLockdownManager.Clear();    // Phase LD-2a drop prev level's lockdowns
                SULFURTogether.Networking.Gameplay.CardinalFightSyncManager.Clear(); // Phase BGC drop prev level's cardinal-room state
                SULFURTogether.Networking.Gameplay.WorldPickupManager.Clear();     // World item-drop: drop prev level's pickup registry
                SULFURTogether.Networking.Gameplay.TriggerSpawnSyncManager.Clear(); // Issue #5 drop prev level's fired-trigger set
                SULFURTogether.Networking.Gameplay.TriggerDoorSyncManager.Clear();  // RJ-4 drop prev level's fired door triggers
                SULFURTogether.Networking.Gameplay.CryptChallengeSyncManager.Clear(); // RJ-4 drop prev level's crypt completions
                SULFURTogether.Networking.Gameplay.WorldStateCatchUp.Clear();       // RJ-4 drop catch-up entries still waiting
                SULFURTogether.Networking.Gameplay.RuntimeSpawnManager.ClearLevel(); // RJ-3 drop prev level's mirror spawns under way
                SULFURTogether.Networking.Gameplay.EndlessSyncManager.Reset();      // EM-3 drop prev Endless run's wave-state baseline
                SULFURTogether.Networking.Gameplay.EndlessCardManager.Reset();      // EM-6b drop prev run's card-manifest event state
                SeamlessStartLevelPatches.Clear();                                  // NP-3 our black screen must never outlive its level
                NetRunStateBridge.ReportClearLevel();
                Log.Info("[GM] ClearLevel <<");
            }
            catch (Exception ex) { Log.Error($"[GM.ClearLevel] {ex.Message}"); }
        }
        private static void GM_PlayerDied_Pre(object __instance)
        {
            try { ReverseProbeSummary.IncrementGmEvent(); Log.Info("[GM] PlayerDied <<"); }
            catch (Exception ex) { Log.Error($"[GM.PlayerDied] {ex.Message}"); }
        }

        // ==================================================================
        // 2. Unit — noise-filtered spawn
        // ==================================================================

        private static void ApplyUnitPatches(Harmony harmony)
        {
            if (!Cfg.EnableUnitProbe.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.Units.Unit");
            if (t == null) return;

            TryPatch(harmony, t, "Spawn",        null,                               Post(nameof(Unit_Spawn_Post)));
            TryPatch(harmony, t, "Die",          Pre(nameof(Unit_Die_Pre)),          null);
            TryPatch(harmony, t, "SpawnLoot",    Pre(nameof(Unit_SpawnLoot_Pre)),    null);
            TryPatch(harmony, t, "SetUnitState", Pre(nameof(Unit_SetUnitState_Pre)), null);
            PatchAllOverloads(harmony, t, "TeleportTo", Pre(nameof(Unit_TeleportTo_Pre)));
            // Unit.ReceiveDamage Pre+Post moved to ApplyDamageForwardPatches (registered unconditionally in Apply()):
            // they are functional (damage suppression/forwarding + host health-sync), not part of this probe.
        }

        private static void Unit_Spawn_Post(object __instance)
        {
            try
            {
                ReverseProbeSummary.IncrementUnitSpawn();
                string typeName = __instance?.GetType().Name ?? "null";
                bool isBreakable = typeName.Contains("Breakable");

                string category = isBreakable ? "Breakable"
                                : typeName == "Npc"    ? "Npc"
                                : typeName == "Player" ? "Player"
                                : "Other";
                ReverseProbeKnownObjects.RegisterSpawn(ID(__instance), F(__instance), category);
                NetGameplayProbeManager.ReportSpawn(__instance, "Unit.Spawn", category);
                if (typeName == "Player") NetPlayerLifeManager.ReportLocalPlayerObject(__instance);

                if (isBreakable)
                {
                    if (!Cfg.EnableBreakableSpawnProbe.Value) return;
                }
                else if (typeName != "Npc" && typeName != "Player" && !Cfg.EnableVerboseUnitSpawnProbe.Value)
                {
                    return;
                }

                Log.Info($"[Unit] Spawn >> {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[Unit.Spawn] {ex.Message}"); }
        }

        private static bool Unit_Die_Pre(object __instance)
        {
            try
            {
                if (NetPlayerLifeManager.TryBlockLocalPlayerDeath(__instance, "Unit.Die", out var playerLifeDetail))
                {
                    if (Cfg.LogPlayerLifeSync.Value)
                        Log.Info($"[Unit] Player Die intercepted by co-op downed/revive layer: {playerLifeDetail} inst={F(__instance)}");
                    return false;
                }

                string category = GetUnitCategory(__instance);
                ReverseProbeSummary.IncrementDeath(category);
                ReverseProbeKnownObjects.RegisterDeath(ID(__instance));
                NetGameplayProbeManager.ReportDeath(__instance, "Unit.Die", category);
                // RS-1: kill attribution — Breakables are tracked separately (destructibles destroyed), and a
                // player's own death never reaches here (blocked above).
                if (category != "Breakable" && category != "Player")
                    NetRunStatsManager.RecordKill(NetRunStatsManager.EntityKey(__instance), __instance, RunStatsHostPeerId(), SULFURTogether.Networking.Gameplay.RemoteHitResolver.RemotePeerId);
                Log.Info($"[Unit] Die << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[Unit.Die] {ex.Message}"); }
            return true;
        }
        private static void Unit_SpawnLoot_Pre(object __instance)
        {
            try { ReverseProbeSummary.IncrementLootSpawn(); Log.Info($"[Unit] SpawnLoot << {F(__instance)}"); }
            catch (Exception ex) { Log.Error($"[Unit.SpawnLoot] {ex.Message}"); }
        }
        private static void Unit_SetUnitState_Pre(object __instance, object state)
        {
            try
            {
                // LOG-1: every breakable (planks, crates, barrels) is set Alive when a level loads, hundreds of lines a
                // level. Same filter as Unit.Spawn: players and NPCs always, breakables and the rest on their switches.
                string typeName = __instance?.GetType().Name ?? "null";
                if (typeName.Contains("Breakable"))
                {
                    if (!Cfg.EnableBreakableSpawnProbe.Value) return;
                }
                else if (typeName != "Npc" && typeName != "Player" && !Cfg.EnableVerboseUnitSpawnProbe.Value)
                {
                    return;
                }
                Log.Info($"[Unit] SetUnitState << inst={F(__instance)} state={state}");
            }
            catch (Exception ex) { Log.Error($"[Unit.SetUnitState] {ex.Message}"); }
        }
        private static int   _playerTpDiagCount;
        private static float _playerTpDiagWindowStart;
        private static void Unit_TeleportTo_Pre(object __instance, object[] __args)
        {
            try
            {
                // Diag: for the LOCAL PLAYER, capture from/to + a stack trace so the repeated-teleport caller is visible.
                if (Cfg.LogTeleportDiag.Value && NetPlayerLifeManager.IsLocalPlayerUnit(__instance))
                {
                    string from = (__instance is Component ic && ic != null) ? V(ic.transform.position) : "?";
                    string to   = (__args != null && __args.Length > 0 && __args[0] is Vector3 v) ? V(v) : "?";
                    float now = Time.realtimeSinceStartup;
                    if (now - _playerTpDiagWindowStart > 1f) { _playerTpDiagWindowStart = now; _playerTpDiagCount = 0; }
                    _playerTpDiagCount++;
                    // log the first few of each 1s burst (with stack) + a periodic heartbeat — enough to see the loop
                    if (_playerTpDiagCount <= 3 || _playerTpDiagCount % 25 == 0)
                        Log.Info($"[TeleportDiag] PLAYER TeleportTo from={from} to={to} rapidCount/sec={_playerTpDiagCount}\n{new System.Diagnostics.StackTrace(1, true)}");
                    return;
                }
                Log.Info($"[Unit] TeleportTo << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[Unit.TeleportTo] {ex.Message}"); }
        }

        // ---- Diag: TeleportPlayer.DoTeleport — identify what repeatedly triggers the client teleport loop ----
        private static int   _doTpDiagCount;
        private static float _doTpDiagWindowStart;
        private static void TeleportPlayer_DoTeleport_Pre(object __instance)
        {
            try
            {
                if (!Cfg.LogTeleportDiag.Value || __instance == null) return;
                string comp = "?";
                try { if (__instance is Component c && c != null) comp = $"{c.gameObject.name}@{V(c.transform.position)}"; } catch { }
                string dest = "?";
                foreach (var fn in new[] { "destination", "teleportDestination", "target", "destinationTransform", "teleportTo" })
                {
                    try
                    {
                        var d = AccessTools.Field(__instance.GetType(), fn)?.GetValue(__instance);
                        if (d != null) { dest = DescribeTransformish(d); break; }
                    }
                    catch { }
                }
                float now = Time.realtimeSinceStartup;
                if (now - _doTpDiagWindowStart > 1f) { _doTpDiagWindowStart = now; _doTpDiagCount = 0; }
                _doTpDiagCount++;
                if (_doTpDiagCount <= 3 || _doTpDiagCount % 25 == 0)
                    Log.Info($"[TeleportDiag] TeleportPlayer.DoTeleport comp={comp} dest={dest} rapidCount/sec={_doTpDiagCount}\n{new System.Diagnostics.StackTrace(1, true)}");
            }
            catch (Exception ex) { Log.Error($"[TeleportDiag.DoTeleport] {ex.Message}"); }
        }

        private static string DescribeTransformish(object d)
        {
            try
            {
                if (d is Transform tr) return $"{tr.name}@{V(tr.position)}";
                if (d is GameObject g) return $"{g.name}@{V(g.transform.position)}";
                if (d is Component co) return $"{co.GetType().Name}:{co.name}@{V(co.transform.position)}";
                return d.GetType().Name;
            }
            catch { return d?.GetType().Name ?? "null"; }
        }

        private static void ApplyTeleportDiagPatches(Harmony harmony)
        {
            if (!Cfg.LogTeleportDiag.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.World.TeleportPlayer");
            if (t == null) return; // type name unverified at runtime — guarded, just skip
            TryPatch(harmony, t, "DoTeleport", Pre(nameof(TeleportPlayer_DoTeleport_Pre)), null);
        }

        // P3-A2: always-applied (functional, not a probe). Skips Unit.SetupBreakableArmor for our minimal target-proxy
        // Units — it NREs on them (no armor components) and aborts Unit.Start(), leaving the proxy non-targetable.
        private static void ApplyRemotePlayerTargetProxyPatches(Harmony harmony)
        {
            var t = FindType("PerfectRandom.Sulfur.Core.Units.Unit");
            if (t == null) return;
            TryPatch(harmony, t, "SetupBreakableArmor", Pre(nameof(Unit_SetupBreakableArmor_Pre)), null);
        }

        private static bool Unit_SetupBreakableArmor_Pre(object __instance)
        {
            // false = skip original for proxy units only; real units run normally.
            return !SULFURTogether.Networking.RemotePlayerTargetProxyManager.IsProxyUnit(__instance);
        }

        // A3.2 (local player): always-applied functional patch (distinct from the probe-gated GetTarget patch). Makes
        // enemies drop THIS machine's player while it is downed — the local/host player is real (no proxy), so the
        // client-proxy removal path doesn't cover it. Nulling GetTarget's result is the single chokepoint all enemy
        // target selection routes through, so they go idle/re-acquire instead of attacking the downed player.
        private static void ApplyDownedPlayerUntargetablePatches(Harmony harmony)
        {
            var t = FindType("PerfectRandom.Sulfur.Core.Units.AI.AiAgent");
            if (t == null) return;
            TryPatch(harmony, t, "GetTarget", Pre(nameof(AiAgent_GetTarget_Endless_Pre)), Post(nameof(AiAgent_GetTarget_HideDowned_Post)));
        }

        // EM (host, Endless only): vanilla GetTarget for override-target enemies has a hardcoded 10m HOST bias — any
        // Endless enemy within 10m of the host's local PlayerUnit is forced onto the host, ignoring the override list
        // (which we populate with every player's ghost in RefreshTargets_Post). In co-op that unfairly glues near enemies
        // to the host regardless of who is actually closer. Bypass the bias for Endless enemies and use the game's own
        // distance-based override pick (OverrideTarget.GrabHostileUnit, TargetType.Closest) directly — nearest player,
        // and it already excludes invulnerable units, which is how a card-selecting player drops off aggro (req 2):
        //   * host selecting  → host's own PlayerUnit is invulnerable → excluded here.
        //   * client selecting → its ghost is marked invulnerable on the host (EndlessCardSelect msg) → excluded here.
        // GrabHostileUnit's Closest result is sticky-cached, so if the currently-cached target just became invulnerable we
        // clear the cache and re-pick so the enemy redirects to another player instead of freezing on the invuln one.
        private static bool AiAgent_GetTarget_Endless_Pre(object __instance, ref object __result)
        {
            try
            {
                if (NetGameplaySyncBridge.BossMode != NetMode.Host) return true;      // host owns Endless targeting; SP/client untouched
                if (!EndlessSyncManager.EndlessActive) return true;          // scope strictly to a live Endless run
                if (!EnsureEndlessTargetingResolved(__instance)) return true;

                object? ot = _aiOverrideTargetsField!.GetValue(__instance);
                if (ot == null) return true;
                if (_otHasTargetsProp!.GetValue(ot, null) is bool has && !has) return true; // no override list → let vanilla run
                object? owner = _aiOwnerProp!.GetValue(__instance, null);
                if (owner == null) return true;

                object? picked = _otGrabHostile!.Invoke(ot, new[] { owner });
                if (picked != null && IsUnitInvulnerable(picked))
                {
                    try { _otCachedTargetField?.SetValue(ot, null); } catch { } // drop stale stickiness on a now-invuln target
                    picked = _otGrabHostile.Invoke(ot, new[] { owner });        // re-pick excludes the invulnerable player
                }
                __result = picked;
                return false; // bypass vanilla GetTarget (and its 10m host bias)
            }
            catch { return true; }
        }

        // ---- Endless override-target reflection cache ----
        private static bool _endlessTgtResolved;
        private static FieldInfo? _aiOverrideTargetsField;   // AiAgent.overridetargets
        private static MethodInfo? _otGrabHostile;           // OverrideTarget.GrabHostileUnit(Unit)
        private static PropertyInfo? _otHasTargetsProp;      // OverrideTarget.HasTargets
        private static FieldInfo? _otCachedTargetField;      // OverrideTarget.cachedTarget
        private static FieldInfo? _unitIsInvulnerableField;  // Unit.isInvulnerable

        private static bool EnsureEndlessTargetingResolved(object aiAgent)
        {
            if (_endlessTgtResolved) return _aiOverrideTargetsField != null && _otGrabHostile != null && _aiOwnerProp != null && _otHasTargetsProp != null;
            _endlessTgtResolved = true;
            try
            {
                var ai = aiAgent.GetType();
                _aiOwnerProp ??= AccessTools.Property(ai, "Owner");
                _aiOverrideTargetsField = AccessTools.Field(ai, "overridetargets");
                var otType = _aiOverrideTargetsField?.FieldType;
                if (otType != null)
                {
                    _otGrabHostile     = AccessTools.Method(otType, "GrabHostileUnit");
                    _otHasTargetsProp  = AccessTools.Property(otType, "HasTargets");
                    _otCachedTargetField = AccessTools.Field(otType, "cachedTarget");
                }
                var unitType = FindType("PerfectRandom.Sulfur.Core.Units.Unit");
                _unitIsInvulnerableField = unitType != null ? AccessTools.Field(unitType, "isInvulnerable") : null;
                if (_aiOverrideTargetsField == null || _otGrabHostile == null || _aiOwnerProp == null || _otHasTargetsProp == null)
                    Log.Warn($"[Endless] GetTarget host-bias bypass incomplete (ot={_aiOverrideTargetsField != null} grab={_otGrabHostile != null} owner={_aiOwnerProp != null} hasTargets={_otHasTargetsProp != null}) — falling back to vanilla targeting");
            }
            catch (Exception ex) { Log.Warn($"[Endless] GetTarget bias-bypass resolve failed: {ex.Message}"); }
            return _aiOverrideTargetsField != null && _otGrabHostile != null && _aiOwnerProp != null && _otHasTargetsProp != null;
        }

        private static bool IsUnitInvulnerable(object unit)
        {
            try { return _unitIsInvulnerableField?.GetValue(unit) is bool b && b; }
            catch { return false; }
        }

        private static void AiAgent_GetTarget_HideDowned_Post(object __instance, ref object __result)
        {
            try
            {
                if (__result == null) return;

                // Coop fair targeting (nearest player): vanilla GetTarget for onlyTargetPlayer=false enemies returns
                // hostilesInLOS.LastOrDefault(alive); players are appended to hostilesInLOS in GameManager.Players index
                // order, so our injected ghost (the client) is always the LAST player => enemies always pick the client
                // whenever both players are in LOS, structurally ignoring the host (the "敌人只打客机" bug). Re-pick the
                // NEAREST living player participant so host & client are symmetric. Only acts when the chosen target is a
                // player participant (host's real player or a ghost proxy) — NPC-vs-NPC targeting is left untouched.
                // Endless enemies are already balanced authoritatively by AiAgent_GetTarget_Endless_Pre (override-list
                // nearest player, invuln excluded). Skip the hostilesInLOS re-pick here — it does NOT exclude invulnerable
                // players and would re-glue a card-selecting (invuln) player back on as the nearest target.
                if (Cfg.BalanceCoopEnemyTargeting.Value
                    && !(NetGameplaySyncBridge.BossMode == NetMode.Host && EndlessSyncManager.EndlessActive))
                {
                    object? balanced = TryPickNearestPlayerHostile(__instance, __result);
                    if (balanced != null) __result = balanced;
                }

                if (!Cfg.HideDownedLocalPlayerFromEnemies.Value) return;
                if (!NetPlayerLifeManager.IsDownedLocalPlayerUnit(__result)) return;
                // Cousin-arm exception (RT3-Cousin-arms-Room): the arm's group throw is the only boss attack a DOWNED
                // client can see hitting its team-mates. On the client the local player is the arm's ONLY targetable Unit
                // (remote players are visual proxies, not Units), so nulling it here makes the arm's behaviour tree lose
                // its target and stop throwing → the client sees the boss "freeze". Keep the target so the throw keeps
                // firing; CousinArmPatches.IsTargetAttackable still skips the downed player, so it is never actually hit.
                if (CousinArmPatches.IsCousinArmAiAgent(__instance)) return;
                __result = null;
            }
            catch { }
        }

        // ---- Coop fair targeting (nearest player) reflection cache ----
        private static bool _coopTgtResolved;
        private static System.Reflection.FieldInfo? _aiOnlyTargetPlayerField;
        private static System.Reflection.PropertyInfo? _aiOwnerProp;
        private static System.Reflection.PropertyInfo? _aiHostilesProp;
        private static System.Reflection.PropertyInfo? _unitIsAliveProp;

        private static void EnsureCoopTargetingResolved(object aiAgent, object sampleUnit)
        {
            if (_coopTgtResolved) return;
            _coopTgtResolved = true;
            try
            {
                var ai = aiAgent.GetType();
                _aiOnlyTargetPlayerField = AccessTools.Field(ai, "onlyTargetPlayer");
                _aiOwnerProp = AccessTools.Property(ai, "Owner");
                _aiHostilesProp = AccessTools.Property(ai, "hostilesInLOS");
                _unitIsAliveProp = AccessTools.Property(sampleUnit.GetType(), "IsAlive");
            }
            catch (Exception ex) { Log.Warn($"[CoopTarget] resolve failed: {ex.Message}"); }
        }

        // A player "participant" the host should fairly distribute aggro across: the host's own real local player, or a
        // ghost/proxy Unit standing in for a remote player. NOTE: a ghost's vanilla `isPlayer` field is FALSE (only its
        // faction is overridden to Player), so we must identify participants by our own markers, not by `isPlayer`.
        private static bool IsPlayerParticipantUnit(object? unit)
        {
            if (unit == null) return false;
            try
            {
                if (NetPlayerLifeManager.IsLocalPlayerUnit(unit)) return true;
                if (SULFURTogether.Networking.RemotePlayerTargetProxyManager.IsProxyUnit(unit)) return true;
            }
            catch { }
            return false;
        }

        private static bool IsUnitAlive(object unit)
        {
            try { return _unitIsAliveProp == null || (_unitIsAliveProp.GetValue(unit, null) is bool b && b); }
            catch { return true; } // can't tell -> assume alive (vanilla LastOrDefault already filtered dead)
        }

        // Returns the nearest living player participant in hostilesInLOS to the enemy, or null to leave __result as-is.
        private static object? TryPickNearestPlayerHostile(object aiAgent, object currentResult)
        {
            try
            {
                EnsureCoopTargetingResolved(aiAgent, currentResult);

                // Only rebalance when the enemy actually chose a player; never disturb NPC-vs-NPC targeting.
                if (!IsPlayerParticipantUnit(currentResult)) return null;
                // onlyTargetPlayer enemies bypass the LastOrDefault path (they always return GameManager.PlayerUnit), so
                // there is no client-bias to correct — leave them alone.
                if (_aiOnlyTargetPlayerField?.GetValue(aiAgent) is bool only && only) return null;

                if (!(_aiOwnerProp?.GetValue(aiAgent, null) is UnityEngine.Component ownerComp) || ownerComp == null) return null;
                if (!(_aiHostilesProp?.GetValue(aiAgent, null) is System.Collections.IEnumerable hostiles)) return null;

                UnityEngine.Vector3 origin = ownerComp.transform.position;
                object? best = null;
                float bestSq = float.MaxValue;
                foreach (var h in hostiles)
                {
                    if (h == null) continue;
                    if (!IsPlayerParticipantUnit(h)) continue;
                    if (NetPlayerLifeManager.IsDownedLocalPlayerUnit(h)) continue; // downed local would be hidden anyway
                    if (!IsUnitAlive(h)) continue;
                    if (!(h is UnityEngine.Component hc) || hc == null) continue;
                    float sq = (hc.transform.position - origin).sqrMagnitude;
                    if (sq < bestSq) { bestSq = sq; best = h; }
                }
                // best == null (e.g. only the downed local player was visible) -> return null so __result is unchanged and
                // the hide-downed block below handles it (enemy idles), preserving prior behaviour.
                return best;
            }
            catch { return null; }
        }

        // Plan B: the vanilla NpcUpdateManager.LateUpdate wake LOD only checks the host singleton, so NPCs far from
        // the host never activate even with a client standing next to them. A postfix runs a supplementary pass that
        // wakes inactive NPCs near any remote player. Gated by EnableMultiPlayerNpcActivation (default OFF); the patch
        // is always installed but the body no-ops when disabled / no remote players present.
        private static void ApplyMultiPlayerActivationPatches(Harmony harmony)
        {
            var t = FindType("PerfectRandom.Sulfur.Core.NpcUpdateManager");
            if (t == null) return;
            TryPatch(harmony, t, "LateUpdate", null, Post(nameof(NpcUpdateManager_LateUpdate_Post)));
        }

        private static void NpcUpdateManager_LateUpdate_Post()
        {
            try { Networking.Gameplay.RemotePlayerRegistryManager.ActivateNpcsNearRemotePlayers(); }
            catch (Exception ex) { Log.Warn($"[PlayerRegistry] LateUpdate postfix failed: {ex.Message}"); }
        }

        // DEFENSIVE FIX (Phase 5.7-RB): vanilla BatchedNPCRaycasts.Update iterates GameManager.units WITHOUT a
        // null/destroyed guard (units[i].transform.position, line ~392 of the decompiled source) — so a destroyed
        // puppet Unit still referenced in `units` makes it dereference a null Transform → Transform.get_position NRE
        // flooding every frame (LogOutput103: 12×). SetupNpcList/LateUpdate already guard aliveNpcs/npcMapping, but
        // Update's `units` loop does not. A prefix sweeps Unity-null entries out of units (and aliveNpcs for parity)
        // before the native body runs; removing destroyed objects from the live lists is always corrective.
        private static System.Reflection.PropertyInfo? _bnrGmInstance;
        private static System.Reflection.PropertyInfo? _bnrGmUnits;
        private static System.Reflection.PropertyInfo? _bnrGmAliveNpcs;
        private static bool _bnrResolved;
        private static int  _bnrSweepLogCount;

        // The per-frame driver is ManualUpdate, not Update: the game's manual-update refactor moved BatchedNPCRaycasts
        // (with EffectsManager, InteractionManager and every Player) off Unity's Update message onto direct calls from
        // ProjectileSystem.Update, which runs them while its Burst job is in flight. Same position in the frame, so the
        // sweep still lands before the LOS/ground job is scheduled — only the entry point moved.
        private static void ApplyBatchedRaycastSweepPatches(Harmony harmony)
        {
            var t = FindType("PerfectRandom.Sulfur.Core.BatchedNPCRaycasts");
            if (t == null) return;
            var upd = AccessTools.Method(t, "ManualUpdate");
            if (upd == null)
                Log.Error("[NpcListSweep] BatchedNPCRaycasts.ManualUpdate not found — destroyed units are no longer swept from GameManager.units/aliveNpcs");
            else
            {
                try { harmony.Patch(upd, prefix: Pre(nameof(BatchedNPCRaycasts_Update_Pre))); }
                catch (Exception ex) { Log.Warn($"[NpcListSweep] patch failed: {ex.Message}"); }
            }
            // Deliberately not an early return above: the LateUpdate finalizer below is a separate protection and must
            // still be installed if the sweep target ever goes missing. It silently was not, once Update was renamed.

            // Phase 5.7-DS2: BatchedNPCRaycasts.LateUpdate consumes the Burst LOS/ground job's results indexed by
            // unitMapping/npcMapping count and decodes player indices from the LOD result bytes (players[255-b]). When the
            // NPC roster or GameManager.Players changes between job-schedule and LateUpdate — runtime spawns (death-spawn
            // adds) and our injected ghost Players (Phase 5.7-B) both move those counts — an index can run past
            // _groundCheckHits / players / npcMapping → ArgumentOutOfRangeException (LogOutput118, 1×, during a death-spawn
            // frame). It's a transient: the next frame re-schedules with consistent counts. Swallow it so it doesn't break
            // the frame, rather than guessing the vanilla job's encoding.
            var late = AccessTools.Method(t, "LateUpdate");
            if (late != null)
            {
                try { harmony.Patch(late, finalizer: Fin(nameof(BatchedNPCRaycasts_LateUpdate_Finalizer))); }
                catch (Exception ex) { Log.Warn($"[NpcListSweep] LateUpdate finalizer patch failed: {ex.Message}"); }
            }
        }

        private static int _bnrLateUpdateSwallowLogCount;
        private static Exception? BatchedNPCRaycasts_LateUpdate_Finalizer(Exception __exception)
        {
            if (__exception == null) return null;
            if (!Cfg.EnableDestroyedUnitListSweep.Value) return __exception; // gate off → original behaviour
            if (_bnrLateUpdateSwallowLogCount++ < 12)
                Log.Warn($"[NpcListSweep] swallowed {__exception.GetType().Name} in BatchedNPCRaycasts.LateUpdate (roster/Players count race during runtime spawn; recovers next frame): {__exception.Message}");
            return null; // swallow — skip the rest of this frame's LOS/ground update, recovers next frame
        }

        private static void BatchedNPCRaycasts_Update_Pre()
        {
            try
            {
                if (!Cfg.EnableDestroyedUnitListSweep.Value) return;
                if (!_bnrResolved)
                {
                    _bnrResolved = true;
                    var gmType = AccessTools.TypeByName("PerfectRandom.Sulfur.Core.GameManager");
                    if (gmType != null)
                    {
                        _bnrGmInstance  = AccessTools.Property(gmType, "Instance");
                        _bnrGmUnits     = AccessTools.Property(gmType, "units");
                        _bnrGmAliveNpcs = AccessTools.Property(gmType, "aliveNpcs");
                    }
                }
                var gm = _bnrGmInstance?.GetValue(null, null);
                if (gm == null) return;
                int removed = 0;
                removed += SweepDestroyed(_bnrGmUnits?.GetValue(gm, null) as System.Collections.IList);
                removed += SweepDestroyed(_bnrGmAliveNpcs?.GetValue(gm, null) as System.Collections.IList);
                if (removed > 0 && _bnrSweepLogCount++ < 12)
                    Log.Warn($"[NpcListSweep] removed {removed} destroyed Unit(s) from GameManager.units/aliveNpcs before BatchedNPCRaycasts.Update (prevents Transform.get_position NRE).");
            }
            catch { /* never let the guard break the frame */ }
        }

        // Remove Unity-null (destroyed) and plain-null entries from a live unit list, back-to-front.
        private static int SweepDestroyed(System.Collections.IList? list)
        {
            if (list == null) return 0;
            int removed = 0;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var u = list[i] as UnityEngine.Object;
                if (u == null) { list.RemoveAt(i); removed++; } // Unity '==' treats a destroyed object as null
            }
            return removed;
        }

        // DEFENSIVE FIX: AutoPool.PoolData.Get() NREs when the pooled instance it pops was destroyed externally
        // (Component.get_gameObject on a destroyed object). A finalizer catches that and mints a fresh instance via the
        // pool's own createNew factory, so projectiles never "disappear" regardless of what destroyed the pooled object.
        private static System.Reflection.PropertyInfo? _poolDataCreateNewProp;
        private static int _autoPoolSafeLogCount;

        private static void ApplyAutoPoolGetSafetyPatches(Harmony harmony)
        {
            var t = AccessTools.TypeByName("PerfectRandom.Sulfur.Core.AutoPool+PoolData");
            if (t == null) { Log.Warn("[AutoPoolSafe] AutoPool+PoolData type not found"); return; }
            var get = AccessTools.Method(t, "Get");
            if (get == null) { Log.Warn("[AutoPoolSafe] PoolData.Get not found"); return; }
            try { harmony.Patch(get, finalizer: Fin(nameof(PoolData_Get_Finalizer))); }
            catch (Exception ex) { Log.Warn($"[AutoPoolSafe] patch failed: {ex.Message}"); }
        }

        private static Exception? PoolData_Get_Finalizer(object __instance, ref object __result, Exception __exception)
        {
            if (__exception == null) return null; // normal path — leave result untouched
            try
            {
                if (_poolDataCreateNewProp == null)
                    _poolDataCreateNewProp = AccessTools.Property(__instance.GetType(), "createNew");
                if (_poolDataCreateNewProp?.GetValue(__instance) is Delegate createNew)
                {
                    object? fresh = createNew.DynamicInvoke();
                    if (fresh is Component c && c != null)
                    {
                        c.gameObject.SetActive(true);
                        __result = fresh;
                        if (_autoPoolSafeLogCount++ < 12)
                            Log.Warn("[AutoPoolSafe] PoolData.Get hit a destroyed pooled object (AutoPool.ResetPools level-switch race); recovered with a fresh instance (projectile preserved).");
                        return null; // swallow the NRE
                    }
                }
            }
            catch (Exception ex) { Log.Warn($"[AutoPoolSafe] recovery failed: {ex.GetType().Name}: {ex.Message}"); }
            return __exception; // couldn't recover — let it throw as before
        }

        // DIAGNOSTIC: who destroys a still-pooled AutoPooledObject (corrupts AutoPool -> projectile NRE)? Prefix on
        // UnityEngine.Object.Destroy logs a stack trace when the destroyed object (or a child) is an AutoPooledObject
        // still flagged actuallyPooled (the pool clears that flag BEFORE its own Destroy, so true == rogue destroy).
        private static Type? _autoPooledType;
        private static System.Reflection.PropertyInfo? _apActuallyPooledProp;
        private static System.Reflection.FieldInfo? _apComponentTypeField;
        private static System.Reflection.FieldInfo? _apPoolTypeField;
        private static int _poolDestroyDiagCount;

        private static void ApplyPooledDestroyDiagPatches(Harmony harmony)
        {
            var ot = typeof(UnityEngine.Object);
            try
            {
                var m1 = AccessTools.Method(ot, "Destroy", new[] { typeof(UnityEngine.Object) });
                if (m1 != null) harmony.Patch(m1, prefix: Pre(nameof(Object_Destroy_PoolDiag_Pre)));
                var m2 = AccessTools.Method(ot, "Destroy", new[] { typeof(UnityEngine.Object), typeof(float) });
                if (m2 != null) harmony.Patch(m2, prefix: Pre(nameof(Object_Destroy_PoolDiag_Pre)));
            }
            catch (Exception ex) { Log.Warn($"[PoolDestroyDiag] patch failed: {ex.Message}"); }
        }

        private static void Object_Destroy_PoolDiag_Pre(UnityEngine.Object obj)
        {
            try
            {
                if (!Cfg.LogPooledObjectDestroyDiag.Value || _poolDestroyDiagCount > 40) return;
                if (obj == null) return;
                GameObject? go = obj as GameObject ?? (obj as Component)?.gameObject;
                if (go == null) return;

                if (_autoPooledType == null)
                {
                    _autoPooledType = FindType("PerfectRandom.Sulfur.Core.AutoPooledObject");
                    if (_autoPooledType == null) return;
                    _apActuallyPooledProp = AccessTools.Property(_autoPooledType, "actuallyPooled");
                    _apComponentTypeField = AccessTools.Field(_autoPooledType, "componentType");
                    _apPoolTypeField = AccessTools.Field(_autoPooledType, "poolType");
                }

                var comps = go.GetComponentsInChildren(_autoPooledType, true);
                if (comps == null) return;
                foreach (var ap in comps)
                {
                    if (!(_apActuallyPooledProp?.GetValue(ap) is bool pooled) || !pooled) continue;
                    _poolDestroyDiagCount++;
                    string apName = (ap as Component)?.gameObject.name ?? "?";
                    Log.Warn($"[PoolDestroyDiag] ROGUE destroy of pooled obj: destroyedGO='{go.name}' pooledGO='{apName}' poolType={_apPoolTypeField?.GetValue(ap)} compType={_apComponentTypeField?.GetValue(ap)}\nSTACK:\n{Environment.StackTrace}");
                    break;
                }
            }
            catch { }
        }
        // __args: full argument list of the real ReceiveDamage overload, the only one we bind (see
        // ApplyDamageForwardPatches) — `(float damage, DamageSourceData sourceData, Hitmesh.Data hitbox,
        // Vector3? hitPosition)`. The damage source is therefore always DamageSourceArgIndex, and the DamageTypes
        // value lives inside it rather than in a parameter of its own; read both through the helpers so this prefix
        // never depends on the parameter *names*, which differ between Unit (`sourceData`) and Npc (`source`).
        private static bool Unit_ReceiveDamage_Pre(object __instance, float damage, object[] __args)
        {
            try
            {
                // Phase 5.5-P3-A3: damage dealt to a remote-player target proxy (Host) is routed to the owning client
                // (its real player takes the hit via the existing HostDamageRequest channel). Suppress the proxy's own
                // health loss so it stays alive = persistent aggro; the proxy's life is tied to the client (A3.2 next).
                // FF-1: damage the HOST PLAYER dealt to the ghost is friendly fire — gated by the session setting
                // (classifier fail-open: an unclassifiable source counts as enemy damage so real enemy hits are
                // never blocked).
                if (damage > 0f && NetConfig.GetMode() == NetMode.Host
                    && SULFURTogether.Networking.RemotePlayerTargetProxyManager.TryGetProxyPeer(__instance, out var proxyPeer))
                {
                    object? ffSource = DamageSourceOf(__args);

                    // Issue #2: a periodic damage-over-time tick (poison/fire/bleed — AttributeEffect stamps
                    // DamageSourceData.name = "PeriodicModifier") on the ghost proxy must NOT be forwarded. The owning
                    // client already runs its OWN local status DoT from the same synced enemy, so forwarding the proxy's
                    // tick double-counts it (confirmed Log394: client took local poison DoT + host-relayed poison =
                    // ~3x death speed). Still return false so the proxy absorbs the tick locally and stays alive;
                    // direct hits (different source name) fall through and forward as before.
                    if (IsPeriodicDotSource(ffSource))
                        return false;

                    // PT-1: Punish damage is what a player's own end deals to its own player — fall damage
                    // (PunishPlayerTrigger), a failed crypt protection challenge, pollen sneezes. None of it is an
                    // enemy's hit, and the owning client applies its own, so a copy landing on the proxy is absorbed
                    // here instead of being sent to the client a second time.
                    if (ReadDamageTypeInt(ffSource) == (int)PerfectRandom.Sulfur.Core.Stats.DamageTypes.Punish)
                        return false;

                    // ED-3: an enemy's explosion reaches the client as a HostExplosion event (EnemyExplosionRelay) and is
                    // resolved there against its own player; the stand-in's own hit by it is not forwarded as well.
                    // SM-1: nor is its hit by a Sapper mine, which explodes on the client's own end as well.
                    var sourceData = ffSource is PerfectRandom.Sulfur.Core.Units.DamageSourceData sd ? sd : (PerfectRandom.Sulfur.Core.Units.DamageSourceData?)null;
                    if (CopyDamagePatches.InExplosion && sourceData.HasValue && EnemyExplosionRelay.StandInAbsorbsExplosion(sourceData.Value))
                        return false;

                    bool fromLocalPlayer = FriendlyFireClassifier.IsFromLocalPlayer(ffSource);
                    FriendlyFireClassifier.LogClassification("host proxy hit", ffSource, damage, fromLocalPlayer);
                    if (fromLocalPlayer)
                    {
                        if (!SULFURTogether.Networking.NetSessionSettings.FriendlyFireEnabled)
                            return false; // FF OFF: suppress without forwarding (removes the old unconditional host→client damage)
                        if (NetPlayerLifeManager.IsPeerDownOrDead(proxyPeer))
                            return false; // never let an FF shot hit (or "stabilize") a downed player
                    }
                    Vector3 hitPos = (__instance is Component pcx && pcx != null) ? pcx.transform.position : UnityEngine.Vector3.zero;
                    // Forward the real DamageTypes value (enum) so the client applies the correct type instead of None(0),
                    // which the wrapper rejects outright. The synthetic ranged-hit path has no real type and passes 0.
                    int damageTypeInt = ReadDamageTypeInt(ffSource);
                    // ED-3: damage the game let a player parry (it offered the stand-in a parry right before it) can be
                    // parried on the client; tell it which kind, and from where.
                    byte hitKind = CopyDamagePatches.TakeParryOpportunity();
                    Vector3 attackOrigin = default;
                    int attackerIdx = 0;
                    if (fromLocalPlayer || !sourceData.HasValue || sourceData.Value.sourceUnit == null)
                        hitKind = 0;
                    else
                    {
                        if (hitKind != 0)
                        {
                            var attacker = sourceData.Value.sourceUnit;
                            attackOrigin = hitKind == 2 && sourceData.Value.sourcePosition.HasValue
                                ? sourceData.Value.sourcePosition.Value
                                : attacker.transform.position;
                            NetGameplayProbeManager.TryGetHostEntityBinding(attacker, out attackerIdx, out _);
                        }
                    }
                    NetPlayerLifeManager.ReportHostAuthoritativeEnemyDamage(proxyPeer, damage,
                        fromLocalPlayer ? "player friendly fire" : "enemy via target proxy", hitPos, damageTypeInt,
                        hitKind, attackOrigin, attackerIdx);
                    return false; // suppress local proxy damage
                }

                // FF-1 client branch: on a Client the only proxy-registry entries are the friendly-fire hit proxies
                // (ClientPlayerHitProxyManager, built only while the session FF setting is ON). They never take local
                // damage; a positively-identified local-player hit is reported to the host, which re-validates and
                // routes it to the victim (fail-closed: puppet-enemy swings and unclassifiable sources send nothing).
                if (NetConfig.GetMode() == NetMode.Client
                    && SULFURTogether.Networking.RemotePlayerTargetProxyManager.TryGetProxyPeer(__instance, out var ffVictimPeer))
                {
                    if (damage > 0f && SULFURTogether.Networking.NetSessionSettings.FriendlyFireEnabled)
                    {
                        object? ffSource = DamageSourceOf(__args);
                        bool fromLocalPlayer = FriendlyFireClassifier.IsFromLocalPlayer(ffSource);
                        FriendlyFireClassifier.LogClassification("client proxy hit", ffSource, damage, fromLocalPlayer);
                        if (fromLocalPlayer)
                        {
                            Vector3 ffHitPos = (__instance is Component fcx && fcx != null) ? fcx.transform.position : UnityEngine.Vector3.zero;
                            NetFriendlyFireManager.SendLocalPlayerHit(ffVictimPeer, damage, ReadDamageTypeInt(ffSource), ffHitPos);
                        }
                    }
                    return false; // the hit proxy never takes local damage
                }

                if (NetPlayerLifeManager.ShouldBlockLocalPlayerDamage(__instance))
                {
                    if (Cfg.LogPlayerLifeSync.Value)
                        Log.Debug($"[Unit] ReceiveDamage suppressed while local player is downed dmg={damage} inst={F(__instance)}");
                    return false;
                }

                // ED-2: a copy's hit on the local player (its swing, shot, explosion, shockwave) is dropped — the host's
                // enemy makes the same hit on the stand-in and that one arrives as a HostDamageRequest.
                if (CopyDamagePatches.ShouldDropCopyHit(__instance, damage, DamageSourceOf(__args)))
                    return false;

                string category = GetUnitCategory(__instance);
                ReverseProbeSummary.IncrementDamage(category);
                ReverseProbeKnownObjects.RegisterDamage(ID(__instance));
                NetGameplayProbeManager.ReportDamage(__instance, "Unit.ReceiveDamage", category, damage, ReadDamageType(DamageSourceOf(__args)));

                // RS-1: the Host's own local player taking damage natively (no target proxy involved — that path
                // above already handles remote players). Cache "before" HP here (prefix runs before the real
                // deduction); the postfix reads "after" and reports the real post-mitigation delta.
                // Deliberately keyed on IsLocalPlayerUnit (the canonical, broader player-identity check this file
                // already relies on for downed/revive) rather than GetUnitCategory's narrower exact-type-name
                // match, which can disagree with it for the same instance.
                // RS-7: a client measures its own player the same way and reports the amount to the host.
                if (damage > 0f && NetConfig.GetMode() != NetMode.Off
                    && NetPlayerLifeManager.IsLocalPlayerUnit(__instance)
                    && NetGameplayProbeManager.TryReadBossUnitHealth(__instance, out float localPlayerBeforeHp, out _))
                {
                    NetRunStatsManager.NoteLocalPlayerBeforeHp(localPlayerBeforeHp);
                }

                if (Cfg.LogUnitReceiveDamage.Value)   // high-frequency per-hit line — separately gated so the functional patch can stay always-on
                    Log.Info($"[Unit] ReceiveDamage << {F(__instance)} dmg={damage} type={ReadDamageType(DamageSourceOf(__args))}");
            }
            catch (Exception ex) { Log.Error($"[Unit.ReceiveDamage] {ex.Message}"); }
            return true;
        }

        // Phase 5.2 P0: fires AFTER damage is committed to Unit.Stats — reliable HP read point.
        // Filters to Npc only so player damage does not trigger health broadcast.
        private static void Unit_ReceiveDamage_Post(object __instance, float damage)
        {
            try
            {
                string category = GetUnitCategory(__instance);
                if (category == "Npc")
                {
                    NetGameplayProbeManager.ReportHostNpcHealthAfterDamage(__instance, damage);

                    // RS-1: pairs with the "before" HP cached in Unit_ReceiveDamage_Pre for the Host's own local hits.
                    if (NetConfig.GetMode() == NetMode.Host
                        && NetGameplayProbeManager.TryReadBossUnitHealth(__instance, out float npcAfterHp, out _))
                    {
                        NetRunStatsManager.ResolvePendingLocalHit(NetRunStatsManager.EntityKey(__instance), npcAfterHp);
                    }
                }
                else if (NetConfig.GetMode() != NetMode.Off
                    && NetPlayerLifeManager.IsLocalPlayerUnit(__instance)
                    && NetGameplayProbeManager.TryReadBossUnitHealth(__instance, out float playerAfterHp, out _))
                {
                    NetRunStatsManager.ResolveLocalPlayerDamageTaken(playerAfterHp);
                }
            }
            catch (Exception ex) { Log.Error($"[Unit.ReceiveDamage.Post] {ex.Message}"); }
        }

        // ==================================================================
        // 3. Npc
        // ==================================================================

        private static void ApplyNpcPatches(Harmony harmony)
        {
            if (!Cfg.EnableNpcProbe.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.Units.Npc");
            if (t == null) return;

            TryPatch(harmony, t, "Spawn",                  null,                                Post(nameof(Npc_Spawn_Post)));
            TryPatch(harmony, t, "Die",                    Pre(nameof(Npc_Die_Pre)),             null);
            TryPatch(harmony, t, "TriggerAttackAnimation", Pre(nameof(Npc_AttackAnim_Pre)),      null);
            TryPatch(harmony, t, "TriggerShoot",           Pre(nameof(Npc_TriggerShoot_Pre)),    null);
            TryPatch(harmony, t, "SetShooting",            Pre(nameof(Npc_SetShooting_Pre)),     null);
            TryPatch(harmony, t, "TriggerWeaponManually",  Pre(nameof(Npc_TriggerWeapon_Pre)),   null);
            TryPatch(harmony, t, "SetAimTarget",           Pre(nameof(Npc_SetAimTarget_Pre)),    null);
            TryPatch(harmony, t, "GetAimPosition",         null,                                Post(nameof(Npc_GetAimPosition_Post)));
            TryPatch(harmony, t, "HandleMeleeHit",         Pre(nameof(Npc_MeleeHit_Pre)),        null);
            TryPatch(harmony, t, "TriggerShootFromAnimation", Pre(nameof(Npc_TriggerShootFromAnimation_Pre)), null);
            TryPatch(harmony, t, "StartMeleeDamageState",  Pre(nameof(Npc_StartMeleeDamageState_Pre)), null);
            TryPatch(harmony, t, "EndMeleeDamageState",    Pre(nameof(Npc_EndMeleeDamageState_Pre)),   null);
            TryPatch(harmony, t, "SetRangedAttacking",     Pre(nameof(Npc_SetRangedAttacking_Pre)),    null);
            TryPatch(harmony, t, "SetAttacking",           Pre(nameof(Npc_SetAttacking_Pre)),          null);
            TryPatch(harmony, t, "DoneAttacking",          Pre(nameof(Npc_DoneAttacking_Pre)),         null);
            TryPatch(harmony, t, "DoneShooting",           Pre(nameof(Npc_DoneShooting_Pre)),          null);
            TryPatch(harmony, t, "ToggleBehaviourTree",    Pre(nameof(Npc_ToggleBehaviourTree_Pre)), null);
            TryPatch(harmony, t, "ActivateBehaviour",      Pre(nameof(Npc_ActivateBehaviour_Pre)),   null);
            TryPatch(harmony, t, "ActivateBehaviourTree",  Pre(nameof(Npc_ActivateBehaviour_Pre)),   null);
            TryPatch(harmony, t, "MoveToPlayer",           Pre(nameof(Npc_PuppetBlockMovement_Pre)),  null);
            TryPatch(harmony, t, "MoveToSpawnPosition",    Pre(nameof(Npc_PuppetBlockMovement_Pre)),  null);
            TryPatch(harmony, t, "SetForcedDestination",   Pre(nameof(Npc_PuppetBlockMovement_Pre)),  null);
            TryPatch(harmony, t, "PerformLunge",           Pre(nameof(Npc_PuppetBlockMovement_Pre)),  null);
            TryPatch(harmony, t, "JumpApplyForce",         Pre(nameof(Npc_PuppetBlockMovement_Pre)),  null);
            // Update: always patched; method body gates by EnableNpcUpdateProbe
            TryPatch(harmony, t, "Update",                 null,                                Post(nameof(Npc_Update_Post)));

            // Npc.ReceiveDamage Pre moved to ApplyDamageForwardPatches (registered unconditionally in Apply()): it is
            // functional (client→host hit forwarding — the core of client combat), not part of this diagnostic probe.
        }

        private static void Npc_Spawn_Post(object __instance)
        {
            try
            {
                ReverseProbeSummary.IncrementNpcSpawn();
                ReverseProbeKnownObjects.RegisterSpawn(ID(__instance), F(__instance), "Npc");
                NetGameplayProbeManager.ReportSpawn(__instance, "Npc.Spawn", "Npc");
                Log.Info($"[Npc] Spawn >> {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[Npc.Spawn] {ex.Message}"); }
        }
        private static void Npc_Die_Pre(object __instance)
        {
            try
            {
                ReverseProbeSummary.IncrementDeath("Npc");
                ReverseProbeKnownObjects.RegisterDeath(ID(__instance));
                NetGameplayProbeManager.ReportDeath(__instance, "Npc.Die", "Npc");
                NetRunStatsManager.RecordKill(NetRunStatsManager.EntityKey(__instance), __instance, RunStatsHostPeerId(), SULFURTogether.Networking.Gameplay.RemoteHitResolver.RemotePeerId);
                Log.Info($"[Npc] Die << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[Npc.Die] {ex.Message}"); }
        }
        private static bool Npc_AttackAnim_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.TriggerAttackAnimation", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.TriggerAttackAnimation");
                Log.Info($"[Npc] TriggerAttackAnimation << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[Npc.TriggerAttackAnimation] {ex.Message}"); }
            return true;
        }
        private static bool Npc_TriggerShoot_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.TriggerShoot", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.TriggerShoot");
                if (Cfg.LogEnemyCombatProbe.Value) Log.Info($"[Npc] TriggerShoot << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[Npc.TriggerShoot] {ex.Message}"); }
            return true;
        }
        private static bool Npc_SetShooting_Pre(object __instance, bool state)
        {
            try
            {
                if (state && NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.SetShooting", out _))
                    return false;
                if (state)
                    NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.SetShooting", $"state={state}");
                if (Cfg.LogEnemyCombatProbe.Value) Log.Info($"[Npc] SetShooting << {F(__instance)} state={state}");
            }
            catch (Exception ex) { Log.Error($"[Npc.SetShooting] {ex.Message}"); }
            return true;
        }
        private static bool Npc_TriggerWeapon_Pre(object __instance, int state)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.TriggerWeaponManually", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.TriggerWeaponManually", $"state={state}");
                if (Cfg.LogEnemyCombatProbe.Value) Log.Info($"[Npc] TriggerWeaponManually << {F(__instance)} state={state}");
            }
            catch (Exception ex) { Log.Error($"[Npc.TriggerWeaponManually] {ex.Message}"); }
            return true;
        }
        private static bool Npc_SetAimTarget_Pre(object __instance, object target)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcTargeting(__instance, target, "Npc.SetAimTarget", out _))
                    return false;
                if (Cfg.LogEnemyCombatProbe.Value) Log.Info($"[Npc] SetAimTarget << {F(__instance)} target={F(target)}");
            }
            catch (Exception ex) { Log.Error($"[Npc.SetAimTarget] {ex.Message}"); }
            return true;
        }

        // Phase 5.5-P3: redirect a Client puppet's native projectile aim to the Host-authoritative aim
        // point. Weapon.DispatchProjectile re-aims through Npc.GetAimPosition() (target root = feet) when
        // the replayed TriggerShoot fires; overriding the result makes the native arrow fly toward the
        // real target (head/camera). No-op for non-puppet NPCs and on the host.
        private static void Npc_GetAimPosition_Post(object __instance, ref Vector3 __result)
        {
            try
            {
                if (NetGameplayProbeManager.TryGetClientPuppetAimOverride(__instance, out var aim))
                    __result = aim;
            }
            catch (Exception ex) { Log.Error($"[Npc.GetAimPosition/AimOverride] {ex.Message}"); }
        }

        private static bool Npc_ToggleBehaviourTree_Pre(object __instance, bool state)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetBehaviourTreeActivation(__instance, state))
                    return false;
            }
            catch (Exception ex) { Log.Error($"[Npc.ToggleBehaviourTree/Puppet] {ex.Message}"); }
            return true;
        }

        private static bool Npc_ActivateBehaviour_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcMovement(__instance))
                    return false;
            }
            catch (Exception ex) { Log.Error($"[Npc.ActivateBehaviour/Puppet] {ex.Message}"); }
            return true;
        }

        private static bool Npc_PuppetBlockMovement_Pre(object __instance, MethodBase __originalMethod, object[] __args)
        {
            try
            {
                string source = __originalMethod == null ? "Npc.Movement" : "Npc." + __originalMethod.Name;
                NetGameplayProbeManager.ReportEnemyAiIntent(__instance, source, __args);
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcMovement(__instance))
                    return false;
            }
            catch (Exception ex) { Log.Error($"[Npc.PuppetBlockMovement] {ex.Message}"); }
            return true;
        }

        // HandleMeleeHit — off by default, per-NPC throttled.
        // A copy's swing always runs (its animation and the hit on other units); its damage on the local player is
        // dropped by CopyDamagePatches (ED-2), which scopes this method.
        private static bool Npc_MeleeHit_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.IsClientEnemyPuppetNpc(__instance))
                {
                    NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.HandleMeleeHit");
                    return true;
                }

                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.HandleMeleeHit", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.HandleMeleeHit");
                if (!Cfg.EnableNpcMeleeProbe.Value) return true;
                string key = $"MeleeHit_{ID(__instance)}";
                if (!ReverseProbeState.ShouldLog(key, Cfg.ProbeThrottleSeconds.Value, Cfg.MaxRepeatedLogPerKey.Value)) return true;
                Log.Info($"[Npc] HandleMeleeHit << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[Npc.HandleMeleeHit] {ex.Message}"); }
            return true;
        }

        // Phase 4.4.0-O: new Npc method probes — all route through the same combat gating.
        private static bool Npc_TriggerShootFromAnimation_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.TriggerShootFromAnimation", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.TriggerShootFromAnimation");
            }
            catch (Exception ex) { Log.Error($"[Npc.TriggerShootFromAnimation] {ex.Message}"); }
            return true;
        }

        private static bool Npc_StartMeleeDamageState_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.StartMeleeDamageState", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.StartMeleeDamageState");
            }
            catch (Exception ex) { Log.Error($"[Npc.StartMeleeDamageState] {ex.Message}"); }
            return true;
        }

        private static bool Npc_EndMeleeDamageState_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.EndMeleeDamageState", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.EndMeleeDamageState");
            }
            catch (Exception ex) { Log.Error($"[Npc.EndMeleeDamageState] {ex.Message}"); }
            return true;
        }

        private static bool Npc_SetRangedAttacking_Pre(object __instance, bool state)
        {
            try
            {
                if (state && NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.SetRangedAttacking", out _))
                    return false;
                if (state)
                    NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.SetRangedAttacking", $"state={state}");
            }
            catch (Exception ex) { Log.Error($"[Npc.SetRangedAttacking] {ex.Message}"); }
            return true;
        }

        // SetAttacking() has no 'state' parameter in the game binary — the method always means "start attacking".
        private static bool Npc_SetAttacking_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.SetAttacking", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.SetAttacking");
            }
            catch (Exception ex) { Log.Error($"[Npc.SetAttacking] {ex.Message}"); }
            return true;
        }

        private static bool Npc_DoneAttacking_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.DoneAttacking", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.DoneAttacking");
            }
            catch (Exception ex) { Log.Error($"[Npc.DoneAttacking] {ex.Message}"); }
            return true;
        }

        private static bool Npc_DoneShooting_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetNpcCombat(__instance, "Npc.DoneShooting", out _))
                    return false;
                NetGameplayProbeManager.ReportEnemyCombatProbe(__instance, "Npc.DoneShooting");
            }
            catch (Exception ex) { Log.Error($"[Npc.DoneShooting] {ex.Message}"); }
            return true;
        }

        // Npc.Update — gated by EnableNpcUpdateProbe; per-NPC throttle
        private static void Npc_Update_Post(object __instance)
        {
            try
            {
                // Keep Host-driven puppet animation after vanilla Npc.Update, because the
                // original method writes Animator bool "Moving" from Client-local movement.
                NetGameplayProbeManager.ApplyClientEnemyPuppetAnimationPostUpdate(__instance);

                if (!Cfg.EnableNpcUpdateProbe.Value) return;
                string key = $"Npc_Update_{ID(__instance)}";
                if (!ReverseProbeState.ShouldLog(key, Cfg.ProbeThrottleSeconds.Value)) return;
                Log.Debug($"[Npc] Update (throttled) >> {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[Npc.Update] {ex.Message}"); }
        }

        // Phase 5.3-B: returns bool so we can suppress local damage when client redirects to host.
        // 'source' binds to the DamageSourceData parameter of Npc.ReceiveDamage(float, DamageSourceData source,
        // Hitmesh.Data, Vector3?) — its sole override, and the real damage implementation (Unit's wrapper overload is
        // deliberately not patched). Used to tell a real player hit from physics/environment, and it carries the
        // DamageTypes value the signature no longer passes separately.
        // CG-1a: was this unit ALREADY a corpse when the hit arrived, and was it an ice one? Captured in the prefix
        // because the gib branches destroy or pool the body before the postfix can ask. A struct in __state rather
        // than a field: ReceiveDamage nests (a corpse burst can damage what is around it).
        private struct CorpseHitState { public bool WasDead; public bool WasFrozenSolid; }

        private static void Npc_ReceiveDamage_Post(object __instance, bool __result, object __state)
        {
            try
            {
                if (__state is not CorpseHitState st || !st.WasDead || !__result) return;
                // Vanilla's dead-unit section returns true ONLY from its four gib branches, and false from every other
                // path through it — so this exact combination is "the body just burst", with no need to predict which
                // branch fired or to reproduce its frozenDamageInstances counting.
                SULFURTogether.Networking.Gameplay.CorpseGibSyncManager.ReportHostCorpseGib(__instance, st.WasFrozenSolid);
            }
            catch (Exception ex) { Log.Warn($"[CorpseGib] Npc.ReceiveDamage postfix failed: {ex.Message}"); }
        }

        private static bool Npc_ReceiveDamage_Pre(object __instance, float damage, object source, object[] __args, out object __state)
        {
            __state = null!;
            try
            {
                if (__instance is PerfectRandom.Sulfur.Core.Units.Npc corpseCandidate && corpseCandidate != null)
                    __state = new CorpseHitState
                    {
                        WasDead        = !corpseCandidate.IsAlive,
                        WasFrozenSolid = corpseCandidate.Stats != null && corpseCandidate.IsFrozenSolid,
                    };
            }
            catch { }

            try
            {
                // Phase 5.4-G3: BossDamageAuthority takes PRIORITY over the ordinary puppet path. A boss phase target may
                // ALSO be a pre-placed roster puppet (LogOutput35: Witch_Phase_5 is bound as a Client puppet), so if the
                // ordinary path ran first it would claim the hit and the boss never sees it (no main-health drop).
                // TryClientBossHit only claims a hit on a REGISTERED boss's current target (Witch phase1/3/4/5/6 witchUnit
                // + main, Lucia, Cousin); ordinary enemies, Witch egg and adds are NOT matched and fall through below.
                int damageTypeInt = ReadDamageTypeInt(source);
                if (SULFURTogether.Networking.Gameplay.Boss.NetBossEncounterManager.TryClientBossHit(__instance, damage, damageTypeInt, source, __args))
                    return false;

                // EMP-3d: the Emperor is not a registered boss encounter, and its vulnerable tail is a runtime spawn
                // that the roster ClientHitRequest path below quarantines as "client-only" (Log250-252: hits never
                // reach the host). Route a client hit on the worm's vulnerable tail straight to the host's real worm.
                if (SULFURTogether.Networking.Gameplay.Boss.NetEmperorWormSync.TryClientWormHit(__instance, damage, source, __args))
                    return false;

                // EMP-6b: the Emperor phase-2 spider npc is a normal roster unit, but the client runs its own local boss
                // (not a puppet) so its hits aren't forwarded (Log259 clientHitSent=0). Route a client hit on the spider
                // npc straight to the host's real spider, same single-target authority as the worm's tail.
                if (SULFURTogether.Networking.Gameplay.Boss.NetEmperorSpiderSync.TryClientSpiderHit(__instance, damage, source, __args))
                    return false;

                // CG-1b: a body the host owns. Its bindings are gone (the host-death release drops them), so every
                // guard below keys off IsClientEnemyPuppetNpc and waves it straight through to vanilla — which bursts
                // THIS end's corpse alone. Claimed here instead and replayed on the host through the real call, which
                // is the only thing that reaches ReceiveDamage's dead-unit section.
                if (SULFURTogether.Networking.Gameplay.CorpseGibSyncManager.TryForwardClientCorpseHit(
                        __instance, damage, damageTypeInt, __args))
                    return false;

                // Phase 5.5-RT3-A2: a host-driven puppet is host-authoritative over all its damage. Drop non-player
                // (physics/explosion/environment) damage locally and DO NOT forward it — the host simulates the
                // environment authoritatively and syncs HP back. This is what mis-killed snapped adds ~0.2s after spawn.
                if (NetGameplayProbeManager.ShouldIgnoreNonPlayerPuppetDamage(__instance, source))
                    return false;

                // Phase 5.3-B: intercept client player → puppet NPC damage and redirect to Host.
                // If TrySendClientHitRequest returns true, the host will apply authoritative damage;
                // suppress local application to avoid divergence.
                if (NetGameplayProbeManager.TrySendClientHitRequest(__instance, damage, __args))
                {
                    // GU102-5: the suppressed ReceiveDamage would have recorded the hitting weapon for XP attribution.
                    WeaponXpCreditManager.RegisterLocalHitAttribution(__instance, source);
                    return false;
                }

                ReverseProbeSummary.IncrementDamage("Npc");
                ReverseProbeKnownObjects.RegisterDamage(ID(__instance));
                NetGameplayProbeManager.ReportDamage(__instance, "Npc.ReceiveDamage", "Npc", damage, ReadDamageType(source));
                // Phase 5.2: damage event (amount only) sent here; health is read in
                // Unit_ReceiveDamage_Post after the actual Stats deduction in Unit.ReceiveDamage.
                // HR-1: a client hit the host is settling already gets its flash from the host-hit visual sent once the
                // result is known (Applied only) — this pre-result damage event would flash it a second time, and would
                // flash declined hits too.
                if (!SULFURTogether.Networking.Gameplay.RemoteHitResolver.IsResolving)
                    NetGameplayProbeManager.ReportHostNpcDamageForSync(__instance, damage);

                // EM-5c: record who damaged this enemy for Independent-mode Endless XP attribution. While the host settles
                // a client's hit (HR-1 RemoteHitResolver scope) the damage is that client's; otherwise whoever's side the
                // source is (GU111-10b: a client's summon or status is that client's; nobody's damage is not recorded).
                if (damage > 0f) SULFURTogether.Networking.Gameplay.EndlessSyncManager.RecordHostSideDamager(__instance, source);

                // RS-1: reaching this fallthrough (past all client-redirect / boss-claim checks above) on the HOST
                // means the host's game is settling this damage by itself. Cache "before" HP (prefix runs before the
                // real deduction) so Unit_ReceiveDamage_Post can report the actual delta — RS-7: for whichever player
                // the damage belongs to (the host's hit or summon, a status tick by its applier), never the
                // environment's. A Witch phase body forwards every hit to the main witch, whose own ReceiveDamage is
                // the one counted; counting both counted the host's Witch damage twice.
                // A dead NPC returns before Unit.ReceiveDamage, whose postfix would resolve the entry: none is noted for it.
                if (damage > 0f && NetConfig.GetMode() == NetMode.Host && __instance is PerfectRandom.Sulfur.Core.Units.Unit npcUnit && npcUnit.IsAlive
                    && NetRunStatsManager.TryGetHostSideDamagePeer(source, RunStatsHostPeerId(), out string damagePeer)
                    && !SULFURTogether.Networking.Gameplay.Boss.NetBossEncounterManager.ForwardsDamageToSeparateHealth(__instance)
                    && NetGameplayProbeManager.TryReadBossUnitHealth(__instance, out float npcBeforeHp, out _))
                {
                    NetRunStatsManager.NotePendingLocalHit(NetRunStatsManager.EntityKey(__instance), damagePeer, npcBeforeHp);
                }

                if (Cfg.LogUnitReceiveDamage.Value)   // high-frequency per-hit line — separately gated so the functional patch stays always-on
                    Log.Info($"[Npc] ReceiveDamage << {F(__instance)} dmg={damage} type={ReadDamageType(source)}");
            }
            catch (Exception ex) { Log.Error($"[Npc.ReceiveDamage] {ex.Message}"); }
            return true;
        }

        // ==================================================================
        // 3b. Weapon / Projectile visual probe
        // ==================================================================

        private static void ApplyWeaponProjectilePatches(Harmony harmony)
        {
            var weaponType = FindType("PerfectRandom.Sulfur.Core.Weapons.Weapon");
            if (weaponType != null)
                TryPatch(harmony, weaponType, "DispatchProjectile", Pre(nameof(Weapon_DispatchProjectile_Pre)), null);

            var projectileSystemType = FindType("PerfectRandom.Sulfur.Core.ProjectileSystem");
            if (projectileSystemType != null)
                PatchAllOverloads(harmony, projectileSystemType, "StartProjectile", prefix: Pre(nameof(ProjectileSystem_StartProjectile_Pre)));
        }

        private static void Weapon_DispatchProjectile_Pre(object __instance)
        {
            try
            {
                NetGameplayProbeManager.ReportProjectileProbe(__instance, "Weapon.DispatchProjectile", "pre");
            }
            catch (Exception ex) { Log.Error($"[Weapon.DispatchProjectile/Probe] {ex.Message}"); }
        }

        private static void ProjectileSystem_StartProjectile_Pre()
        {
            try
            {
                NetGameplayProbeManager.ReportProjectileProbe(null, "ProjectileSystem.StartProjectile", "pre");
            }
            catch (Exception ex) { Log.Error($"[ProjectileSystem.StartProjectile/Probe] {ex.Message}"); }
        }

        // ==================================================================
        // PlayerLife input lock — blocks all actions except camera look while locally downed
        // ==================================================================

        private static void ApplyInputReaderPatches(Harmony harmony)
        {
            if (!Cfg.EnableCoopPlayerDownedRevive.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.Input.InputReader");
            if (t == null) return;

            TryPatch(harmony, t, "GetMovementInput", Pre(nameof(InputReader_GetVector2ZeroWhileDowned_Pre)), null);
            TryPatch(harmony, t, "GetRawMovementInput", Pre(nameof(InputReader_GetVector2ZeroWhileDowned_Pre)), null);
            TryPatch(harmony, t, "GetHorizontalMovementInput", Pre(nameof(InputReader_GetFloatZeroWhileDowned_Pre)), null);
            TryPatch(harmony, t, "GetVerticalMovementInput", Pre(nameof(InputReader_GetFloatZeroWhileDowned_Pre)), null);
            TryPatch(harmony, t, "IsJumpKeyPressed", Pre(nameof(InputReader_GetBoolFalseWhileDowned_Pre)), null);

            // Downed input is a BLACKLIST of combat actions only — NOT a whitelist that locks everything. Here we
            // block weapon SWITCHING (slot selectors). Weapon fire/reload/melee are covered by the Weapon PlayerLock
            // and movement by the Get*MovementInput patches above + the PlayerMovement lock. Crouch is forced via
            // the UpdateCrouching patch below. Everything ELSE stays usable — crucially PauseMenu (ESC → the game's
            // own pause/quit, read from the player's own keybind) and DevToolsToggle (F3), plus UI navigation — so a
            // downed player can always open the menu and quit.
            foreach (string method in new[]
            {
                "SelectLastUsedWeapon", "SelectNextSlot", "SelectPreviousSlot", "SelectByScroll",
                "SelectSlot1", "SelectSlot2", "SelectSlot3", "SelectSlot4", "SelectSlot5",
            })
            {
                TryPatch(harmony, t, method, Pre(nameof(InputReader_BlockActionWhileDowned_Pre)), null);
            }

            // Force a permanent crouch pose while downed and ignore crouch toggling (player can't stand up).
            var walker = FindType("PerfectRandom.Sulfur.Core.Movement.ExtendedAdvancedWalkerController");
            if (walker != null)
                TryPatch(harmony, walker, "UpdateCrouching", Pre(nameof(ExtendedWalker_UpdateCrouching_Pre)), null);

            // DR-7: the Weapon/PlayerMovement/Inventory locks that make a player downed are game PlayerLocks bits, which
            // vanilla code clears when it releases its own (closing the pause menu, a dialog, a hold-to-interact).
            // Put them back while the player is still down. Only a release can drop one, so only a release is checked.
            var gameManager = FindType("PerfectRandom.Sulfur.Core.GameManager");
            if (gameManager != null)
                TryPatch(harmony, gameManager, "AddLock", null, Post(nameof(GameManager_AddLock_Post)));
        }

        private static void GameManager_AddLock_Post(object __instance, bool addLock)
        {
            if (addLock) return;
            try { NetPlayerLifeManager.ReassertDownedControlLocks(__instance); }
            catch (Exception ex) { Log.Error($"[GameManager.AddLock] downed lock re-apply failed: {ex.Message}"); }
        }

        private static bool _forcedDownedCrouch;

        // Downed: hold the local player in a crouch (the "downed" pose) and ignore crouch input. On revive, stand
        // back up once, then let the game's own UpdateCrouching resume.
        private static bool ExtendedWalker_UpdateCrouching_Pre(object __instance)
        {
            if (__instance == null) return true;
            var type = __instance.GetType();
            if (NetPlayerLifeManager.ShouldSuppressLocalPlayerControls())
            {
                try
                {
                    var f = AccessTools.Field(type, "isCrouching");
                    bool crouching = f != null && f.GetValue(__instance) is bool b && b;
                    if (!crouching)
                        AccessTools.Method(type, "ToggleCrouch")?.Invoke(__instance, new object[] { true });
                }
                catch { }
                _forcedDownedCrouch = true;
                return false; // skip input-driven crouch toggling while downed
            }

            if (_forcedDownedCrouch)
            {
                _forcedDownedCrouch = false;
                try { AccessTools.Method(type, "ToggleCrouch")?.Invoke(__instance, new object[] { false }); } catch { }
            }
            return true;
        }

        private static bool InputReader_BlockActionWhileDowned_Pre()
        {
            return !NetPlayerLifeManager.ShouldSuppressLocalPlayerControls();
        }

        private static bool InputReader_GetVector2ZeroWhileDowned_Pre(ref Vector2 __result)
        {
            if (!NetPlayerLifeManager.ShouldSuppressLocalPlayerControls()) return true;
            __result = Vector2.zero;
            return false;
        }

        private static bool InputReader_GetFloatZeroWhileDowned_Pre(ref float __result)
        {
            if (!NetPlayerLifeManager.ShouldSuppressLocalPlayerControls()) return true;
            __result = 0f;
            return false;
        }

        private static bool InputReader_GetBoolFalseWhileDowned_Pre(ref bool __result)
        {
            if (!NetPlayerLifeManager.ShouldSuppressLocalPlayerControls()) return true;
            __result = false;
            return false;
        }

        // ==================================================================
        // 4. AiAgent — all methods default off; per-instance throttle keys
        // ==================================================================

        private static void ApplyAiAgentPatches(Harmony harmony)
        {
            if (!Cfg.EnableNpcProbe.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.Units.AI.AiAgent");
            if (t == null) return;

            TryPatch(harmony, t, "UpdateTarget",         Pre(nameof(AI_UpdateTarget_Pre)),    null);
            TryPatch(harmony, t, "SetNavMeshAgentState", Pre(nameof(AI_SetNavMeshState_Pre)), null);
            TryPatch(harmony, t, "SetCanMove",           Pre(nameof(AI_SetCanMove_Pre)),      null);
            TryPatch(harmony, t, "GetTarget",            null,                                 Post(nameof(AI_GetTarget_Post)));
            PatchAllOverloads(harmony, t, "SetDestination", Pre(nameof(AI_SetDestination_Pre)));

            var customRichAi = FindType("PerfectRandom.Sulfur.Core.Units.AI.CustomRichAI");
            if (customRichAi != null)
                TryPatch(harmony, customRichAi, "FinalMovement", Pre(nameof(CustomRichAI_FinalMovement_Pre)), null);
        }

        private static bool AI_UpdateTarget_Pre(object __instance)
        {
            try
            {
                DumpAiTargetingOnce(__instance);
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetAiAgentTargeting(__instance, "AiAgent.UpdateTarget", out _))
                    return false;
                if (!Cfg.EnableAiUpdateTargetProbe.Value) return true;
                string key = $"AI_UpdateTarget_{ID(__instance)}";
                if (!ReverseProbeState.ShouldLog(key, Cfg.ProbeThrottleSeconds.Value)) return true;
                Log.Debug($"[AI] UpdateTarget (throttled) << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[AI.UpdateTarget] {ex.Message}"); }
            return true;
        }
        private static bool AI_SetDestination_Pre(object __instance, MethodBase __originalMethod, object[] __args)
        {
            try
            {
                string source = __originalMethod == null ? "AiAgent.SetDestination" : "AiAgent." + __originalMethod.Name;
                NetGameplayProbeManager.ReportEnemyAiIntent(__instance, source, __args);
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetAiAgentMovement(__instance))
                    return false;
                if (!Cfg.EnableAiSetDestinationProbe.Value) return true;
                string key = $"AI_SetDestination_{ID(__instance)}";
                if (!ReverseProbeState.ShouldLog(key, Cfg.ProbeThrottleSeconds.Value)) return true;
                Log.Debug($"[AI] SetDestination (throttled) << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[AI.SetDestination] {ex.Message}"); }
            return true;
        }
        private static bool AI_SetNavMeshState_Pre(object __instance, bool state)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetAiAgentState(__instance, state))
                    return false;
                if (!Cfg.EnableAiNavMeshStateProbe.Value) return true;
                Log.Debug($"[AI] SetNavMeshAgentState << {F(__instance)} state={state}");
            }
            catch (Exception ex) { Log.Error($"[AI.SetNavMeshAgentState] {ex.Message}"); }
            return true;
        }
        private static bool AI_SetCanMove_Pre(object __instance, bool state)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldBlockClientEnemyPuppetAiAgentState(__instance, state))
                    return false;
                if (!Cfg.EnableAiCanMoveProbe.Value) return true;
                Log.Debug($"[AI] SetCanMove << {F(__instance)} state={state}");
            }
            catch (Exception ex) { Log.Error($"[AI.SetCanMove] {ex.Message}"); }
            return true;
        }

        private static bool CustomRichAI_FinalMovement_Pre(object __instance)
        {
            try
            {
                if (NetGameplayProbeManager.ShouldSkipClientEnemyPuppetFinalMovement(__instance))
                    return false;
            }
            catch (Exception ex) { Log.Error($"[CustomRichAI.FinalMovement/Puppet] {ex.Message}"); }
            return true;
        }

        // ---- P3 (remote-player targeting) reverse dump v3: faction VALUES + an AGGROED enemy's target/hostilesInLOS ----
        private static int  _aiDumpEnemyCount;
        private static bool _aiDumpGmDone;
        private static bool _aiDumpAggroDone;
        private static void DumpAiTargetingOnce(object aiAgent)
        {
            if (aiAgent == null || !Cfg.LogAiTargetingReverseDump.Value) return;
            try
            {
                DumpDetectionIL(aiAgent.GetType());
                if (!_aiDumpGmDone) TryDumpGameManagerPlayers();

                object? owner = TryGetMember(aiAgent, "Owner");
                string ownerName = DescribeVal(owner);
                if (ownerName.IndexOf("Trader", StringComparison.OrdinalIgnoreCase) >= 0) return; // want combat enemies

                object? target = TryGetMember(aiAgent, "target");
                object? hostiles = TryGetMember(aiAgent, "hostilesInLOS");

                // Capture the first AGGROED enemy (has a live target) — shows what it targets + its hostile list contents.
                if (!_aiDumpAggroDone && target != null)
                {
                    _aiDumpAggroDone = true;
                    Log.Info($"[AiDump] AGGRO enemy owner={ownerName} faction={ReadFaction(owner)} target={DescribeVal(target)} targetFaction={ReadFaction(target)} targetIsPlayer={TryGetMember(target, "isPlayer")} hostilesInLOS={DescribeEnumerable(hostiles)}");
                }

                if (_aiDumpEnemyCount >= 3) return;
                _aiDumpEnemyCount++;
                Log.Info($"[AiDump] ENEMY agent owner={ownerName} faction={ReadFaction(owner)} onlyTargetPlayer={TryGetMember(aiAgent, "onlyTargetPlayer")} target={DescribeVal(target)} playerUnit={DescribeVal(TryGetMember(aiAgent, "playerUnit"))}");
            }
            catch (Exception ex) { Log.Error($"[AiDump] {ex.Message}"); }
        }

        // Read a Unit's effective faction — overriddenFactionId is None by default, so the real one is a property/method.
        private static string ReadFaction(object? unit)
        {
            if (unit == null) return "null";
            foreach (var n in new[] { "FactionId", "factionId", "Faction", "CurrentFactionId", "GetFactionId", "GetFaction" })
            {
                try
                {
                    var m = TryGetMember(unit, n);
                    if (m != null) return $"{n}={DescribeVal(m)}";
                    var meth = unit.GetType().GetMethod(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                    if (meth != null) { var r = meth.Invoke(unit, null); return $"{n}()={DescribeVal(r)}"; }
                }
                catch { }
            }
            return "faction?";
        }

        private static object? TryGetMember(object obj, string name)
        {
            try
            {
                const BindingFlags fl = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                for (Type? c = obj.GetType(); c != null && c != typeof(object); c = c.BaseType)
                {
                    var p = c.GetProperty(name, fl); if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(obj, null);
                    var f = c.GetField(name, fl); if (f != null) return f.GetValue(obj);
                }
            }
            catch { }
            return null;
        }

        private static void TryDumpGameManagerPlayers()
        {
            try
            {
                var gmType = AccessTools.TypeByName("PerfectRandom.Sulfur.Core.GameManager");
                var gm = gmType == null ? null : AccessTools.Property(gmType, "Instance")?.GetValue(null, null);
                if (gm == null) return; // retry next call
                object? players = AccessTools.Property(gmType, "Players")?.GetValue(gm, null);
                object? playerUnit = AccessTools.Property(gmType, "PlayerUnit")?.GetValue(gm, null);
                object? units = AccessTools.Property(gmType, "units")?.GetValue(gm, null);
                if (playerUnit == null && !(players is System.Collections.ICollection pc0 && pc0.Count > 0)) return; // not populated yet

                Log.Info($"[AiDump] GM.Players={DescribeEnumerable(players)} units={DescribeVal(units)}");
                if (playerUnit != null)
                {
                    Log.Info($"[AiDump] GM.PlayerUnit={DescribeVal(playerUnit)} faction={ReadFaction(playerUnit)} isPlayer={TryGetMember(playerUnit, "isPlayer")} type={playerUnit.GetType().FullName} interfaces=[{string.Join(",", playerUnit.GetType().GetInterfaces().Select(i => i.Name))}]");
                    DumpFields("PlayerUnit", playerUnit, new[] { "faction", "team", "player" });

                    // A2 prep: is the player in GameManager.units? (the likely list the faction-LOS scan iterates) + what
                    // Unit construction/registration/stats/collider members exist (so a runtime proxy Unit can be built safely).
                    bool playerInUnits = false;
                    if (units is System.Collections.IEnumerable ue) foreach (var u in ue) if (ReferenceEquals(u, playerUnit)) { playerInUnits = true; break; }
                    Log.Info($"[AiDump] playerInGM.units={playerInUnits}");
                    DumpMethods(playerUnit.GetType(), new[] { "register", "awake", "init", "setup", "spawn", "faction", "addto", "stats", "setstatus", "collider", "enable", "isplayer", "setplayer" });
                    Log.Info($"[AiDump] Unit components=[{string.Join(",", (playerUnit is Component pc2 && pc2 != null ? pc2.GetComponents<Component>().Select(c => c.GetType().Name) : new string[0]))}]");
                }
                _aiDumpGmDone = true;
            }
            catch (Exception ex) { Log.Error($"[AiDump.GM] {ex.Message}"); }
        }

        private static string DescribeEnumerable(object? c)
        {
            if (c == null) return "null";
            if (c is string s) return s;
            if (c is System.Collections.IEnumerable en)
            {
                var sb = new System.Text.StringBuilder(); int n = 0;
                foreach (var e in en) { if (n > 0) sb.Append(", "); sb.Append(DescribeVal(e)); if (++n >= 12) { sb.Append(",..."); break; } }
                return $"[{n}]{{{sb}}}";
            }
            return DescribeVal(c);
        }

        private static bool NameHas(string name, params string[] kws)
        {
            string n = name.ToLowerInvariant();
            foreach (var k in kws) if (n.Contains(k)) return true;
            return false;
        }

        // ---- P3: IL reverse — dump every method call / field access in a method body, no decompiler needed ----
        private static bool _ilDumped;
        private static System.Collections.Generic.Dictionary<int, System.Reflection.Emit.OpCode>? _ilOpcodes;
        private static void DumpDetectionIL(Type aiAgentType)
        {
            if (_ilDumped) return;
            _ilDumped = true;
            foreach (var name in new[] { "UpdateTarget", "IsPlayerInSight", "HandleDetectionDistance", "GetTarget" })
                DumpMethodIL(aiAgentType, name);

            // A3: how does the enemy's melee actually DEAL damage? (proxy gets targeted but never ReceiveDamage'd)
            var npcType = AccessTools.TypeByName("PerfectRandom.Sulfur.Core.Units.Npc");
            if (npcType != null)
                foreach (var name in new[] { "HandleMeleeHit", "HitmeshHitByMelee", "StartMeleeDamageState" })
                    if (AccessTools.Method(npcType, name) != null) DumpMethodIL(npcType, name);

            // A3: the melee damages a Hitmesh.owner. Reverse the Hitmesh type + the player's hitbox setup so we can put
            // a working Hitmesh on the proxy (collider layer + owner) and let the native melee/ranged pipeline hit it.
            try
            {
                var hitmeshType = AccessTools.TypeByName("PerfectRandom.Sulfur.Core.Units.Hitmesh")
                                  ?? AccessTools.TypeByName("Hitmesh");
                if (hitmeshType != null)
                {
                    Log.Info($"[AiDump] === Hitmesh type={hitmeshType.FullName} baseType={hitmeshType.BaseType?.Name} ===");
                    foreach (var f in hitmeshType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        Log.Info($"[AiDump] Hitmesh field {f.Name} : {f.FieldType.Name}");
                    foreach (var m in hitmeshType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (!m.IsSpecialName || m.Name == "Awake" || m.Name == "Start" || m.Name == "OnEnable")
                            Log.Info($"[AiDump] Hitmesh method {m.Name}({string.Join(",", System.Linq.Enumerable.Select(m.GetParameters(), p => p.ParameterType.Name))})");
                }
                var pu = SULFURTogether.Networking.Gameplay.Boss.BossDamageReflect.ResolveHostPlayerUnit();
                if (pu is Component puc && puc != null && hitmeshType != null)
                {
                    var comps = puc.GetComponentsInChildren(hitmeshType, true);
                    Log.Info($"[AiDump] player Hitmesh count={comps.Length}");
                    foreach (var c in comps)
                    {
                        var go = (c as Component)?.gameObject;
                        var col = go == null ? null : go.GetComponent<Collider>();
                        var owner = TryGetMember(c, "owner");
                        Log.Info($"[AiDump] Hitmesh on go={go?.name} layer={go?.layer} collider={(col == null ? "none" : col.GetType().Name + " trigger=" + col.isTrigger)} owner={DescribeVal(owner)}");
                    }
                }
            }
            catch (Exception ex) { Log.Error($"[AiDump] Hitmesh dump failed: {ex.Message}"); }

            // Find what POPULATES hostilesInLOS: scan every AiAgent method for one that touches the list + Adds to it.
            try
            {
                var populators = new System.Collections.Generic.List<string>();
                foreach (var m in aiAgentType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.IsAbstract || m.ContainsGenericParameters) continue;
                    CollectMethodRefs(m, out var calls, out var fields);
                    bool touchesHostiles = calls.Contains("get_hostilesInLOS") || fields.Contains("<hostilesInLOS>k__BackingField") || fields.Contains("hostilesInLOS");
                    if (!touchesHostiles) continue;
                    bool add = calls.Contains("Add"), clear = calls.Contains("Clear");
                    Log.Info($"[ILDump] hostilesInLOS touched by {m.Name}(add={add} clear={clear}) calls=[{string.Join(",", System.Linq.Enumerable.Take(calls, 24))}]");
                    if (add) populators.Add(m.Name);
                }
                foreach (var name in populators) DumpMethodIL(aiAgentType, name);

                // Reverse the OverrideTarget API (GetTarget uses overridetargets.HasTargets/GrabHostileUnit early — the
                // intended "force this AI to target X" hook). Dump its methods + key IL so we can drive it.
                var otField = aiAgentType.GetField("overridetargets", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var otType = otField?.FieldType ?? AccessTools.TypeByName("OverrideTarget");
                if (otType != null)
                {
                    Log.Info($"[ILDump] === OverrideTarget type={otType.FullName} ===");
                    foreach (var mm in otType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (mm.IsSpecialName && !mm.Name.StartsWith("get_") && !mm.Name.StartsWith("set_")) continue;
                        Log.Info($"[ILDump] OverrideTarget.{mm.Name}({string.Join(",", System.Linq.Enumerable.Select(mm.GetParameters(), p => p.ParameterType.Name + " " + p.Name))}) -> {mm.ReturnType.Name}");
                    }
                    foreach (var f in otType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        Log.Info($"[ILDump] OverrideTarget field {f.Name} : {f.FieldType.Name}");
                    foreach (var name in new[] { "AddUnits", "ClearUnits", "GrabHostileUnit", "get_HasTargets" })
                        if (otType.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null)
                            DumpMethodIL(otType, name);
                    // TargetType enum values (param of AddUnits) — so we pass the right one.
                    var addUnits = otType.GetMethod("AddUnits", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var ttType = addUnits?.GetParameters().Length == 2 ? addUnits.GetParameters()[1].ParameterType : null;
                    if (ttType != null && ttType.IsEnum)
                        Log.Info($"[ILDump] TargetType enum {ttType.FullName} values=[{string.Join(",", Enum.GetNames(ttType))}]");
                }

                // The GetTarget selection predicate (LastOrDefault filter) lives in a nested <>c class — dump it.
                foreach (var nt in aiAgentType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    foreach (var nm in nt.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (nm.Name.Contains("GetTarget")) DumpMethodIL(nt, nm.Name);
            }
            catch (Exception ex) { Log.Error($"[ILDump] populator scan failed: {ex.Message}"); }
        }

        private static void CollectMethodRefs(MethodInfo m, out System.Collections.Generic.HashSet<string> calls, out System.Collections.Generic.HashSet<string> fields)
        {
            calls = new System.Collections.Generic.HashSet<string>();
            fields = new System.Collections.Generic.HashSet<string>();
            try
            {
                if (_ilOpcodes == null)
                {
                    _ilOpcodes = new System.Collections.Generic.Dictionary<int, System.Reflection.Emit.OpCode>();
                    foreach (var fi in typeof(System.Reflection.Emit.OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                        if (fi.FieldType == typeof(System.Reflection.Emit.OpCode)) { var op = (System.Reflection.Emit.OpCode)fi.GetValue(null)!; _ilOpcodes[(ushort)op.Value] = op; }
                }
                var il = m.GetMethodBody()?.GetILAsByteArray();
                if (il == null) return;
                var module = m.Module;
                Type[]? ta = m.DeclaringType != null && m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericArguments() : null;
                Type[]? ma = m.IsGenericMethod ? m.GetGenericArguments() : null;
                int i = 0;
                while (i < il.Length)
                {
                    int code = il[i++];
                    if (code == 0xFE && i < il.Length) code = 0xFE00 | il[i++];
                    if (!_ilOpcodes.TryGetValue(code, out var op)) break;
                    switch (op.OperandType)
                    {
                        case System.Reflection.Emit.OperandType.InlineNone: break;
                        case System.Reflection.Emit.OperandType.ShortInlineBrTarget:
                        case System.Reflection.Emit.OperandType.ShortInlineI:
                        case System.Reflection.Emit.OperandType.ShortInlineVar: i += 1; break;
                        case System.Reflection.Emit.OperandType.InlineVar: i += 2; break;
                        case System.Reflection.Emit.OperandType.InlineI8:
                        case System.Reflection.Emit.OperandType.InlineR: i += 8; break;
                        case System.Reflection.Emit.OperandType.InlineSwitch: { int n = BitConverter.ToInt32(il, i); i += 4 + 4 * n; break; }
                        case System.Reflection.Emit.OperandType.InlineMethod:
                            { int tok = BitConverter.ToInt32(il, i); i += 4; try { var mb = module.ResolveMethod(tok, ta, ma); if (mb != null) calls.Add(mb.Name); } catch { } break; }
                        case System.Reflection.Emit.OperandType.InlineField:
                            { int tok = BitConverter.ToInt32(il, i); i += 4; try { var f = module.ResolveField(tok, ta, ma); if (f != null) fields.Add(f.Name); } catch { } break; }
                        case System.Reflection.Emit.OperandType.InlineTok:
                            { i += 4; break; }
                        default: i += 4; break;
                    }
                }
            }
            catch { }
        }

        private static void DumpMethodIL(Type t, string methodName)
        {
            try
            {
                if (_ilOpcodes == null)
                {
                    _ilOpcodes = new System.Collections.Generic.Dictionary<int, System.Reflection.Emit.OpCode>();
                    foreach (var fi in typeof(System.Reflection.Emit.OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                        if (fi.FieldType == typeof(System.Reflection.Emit.OpCode))
                        { var op = (System.Reflection.Emit.OpCode)fi.GetValue(null)!; _ilOpcodes[(ushort)op.Value] = op; }
                }
                var m = AccessTools.Method(t, methodName);
                var il = m?.GetMethodBody()?.GetILAsByteArray();
                if (m == null || il == null) { Log.Info($"[ILDump] {t.Name}.{methodName} no IL"); return; }
                var module = m.Module;
                Type[]? ta = t.IsGenericType ? t.GetGenericArguments() : null;
                Type[]? ma = m.IsGenericMethod ? m.GetGenericArguments() : null;
                Log.Info($"[ILDump] ===== {t.Name}.{methodName} (IL {il.Length}B) =====");
                int i = 0, logged = 0;
                while (i < il.Length && logged < 200)
                {
                    int code = il[i++];
                    if (code == 0xFE && i < il.Length) code = 0xFE00 | il[i++];
                    if (!_ilOpcodes.TryGetValue(code, out var op)) break;
                    switch (op.OperandType)
                    {
                        case System.Reflection.Emit.OperandType.InlineNone: break;
                        case System.Reflection.Emit.OperandType.ShortInlineBrTarget:
                        case System.Reflection.Emit.OperandType.ShortInlineI:
                        case System.Reflection.Emit.OperandType.ShortInlineVar: i += 1; break;
                        case System.Reflection.Emit.OperandType.InlineVar: i += 2; break;
                        case System.Reflection.Emit.OperandType.InlineI8:
                        case System.Reflection.Emit.OperandType.InlineR: i += 8; break;
                        case System.Reflection.Emit.OperandType.InlineSwitch: { int n = BitConverter.ToInt32(il, i); i += 4 + 4 * n; break; }
                        case System.Reflection.Emit.OperandType.InlineMethod:
                            { int tok = BitConverter.ToInt32(il, i); i += 4; try { var mb = module.ResolveMethod(tok, ta, ma); Log.Info($"[ILDump]   {op.Name} {mb?.DeclaringType?.Name}.{mb?.Name}"); logged++; } catch { } break; }
                        case System.Reflection.Emit.OperandType.InlineField:
                            { int tok = BitConverter.ToInt32(il, i); i += 4; try { var f = module.ResolveField(tok, ta, ma); Log.Info($"[ILDump]   {op.Name} {f?.DeclaringType?.Name}.{f?.Name}"); logged++; } catch { } break; }
                        case System.Reflection.Emit.OperandType.InlineTok:
                            { int tok = BitConverter.ToInt32(il, i); i += 4; try { var mem = module.ResolveMember(tok, ta, ma); Log.Info($"[ILDump]   {op.Name} {mem}"); logged++; } catch { } break; }
                        default: i += 4; break; // InlineBrTarget/InlineI/InlineString/InlineSig/InlineType/ShortInlineR
                    }
                }
            }
            catch (Exception ex) { Log.Error($"[ILDump] {t.Name}.{methodName} failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static string DescribeVal(object? v)
        {
            if (v == null) return "null";
            if (v is UnityEngine.Object uo) return uo == null ? "null(destroyed)" : $"{v.GetType().Name}:{uo.name}";
            var t = v.GetType();
            if (v is Vector3 vec) return vec.ToString("F1");
            if (t.IsPrimitive || v is string || t.IsEnum) return v.ToString();
            if (v is System.Collections.ICollection col) return $"{t.Name}[{col.Count}]";
            return t.Name;
        }

        private static void DumpFields(string label, object obj, string[]? filter)
        {
            int count = 0;
            for (Type? cur = obj.GetType(); cur != null && cur != typeof(object) && cur != typeof(UnityEngine.MonoBehaviour); cur = cur.BaseType)
            {
                foreach (var f in cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (filter != null && !NameHas(f.Name, filter)) continue;
                    string val = ""; try { val = DescribeVal(f.GetValue(obj)); } catch { val = "<err>"; }
                    Log.Info($"[AiDump] {label}({cur.Name}).{f.Name} : {f.FieldType.Name} = {val}");
                    if (++count > 140) { Log.Info("[AiDump] ...(field dump truncated)"); return; }
                }
            }
        }

        private static void DumpMethods(Type t, string[] keywords)
        {
            foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (m.DeclaringType == typeof(object) || m.IsSpecialName) continue;
                if (!NameHas(m.Name, keywords)) continue;
                string ps = string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"));
                Log.Info($"[AiDump] method {m.DeclaringType?.Name}.{m.Name}({ps}) -> {m.ReturnType.Name}");
            }
        }

        // GetTarget — off by default; logs only on target change. Client puppet target result is observed/cleared through puppet authority where possible.
        private static void AI_GetTarget_Post(object __instance, object __result)
        {
            try
            {
                NetGameplayProbeManager.ReportClientEnemyPuppetAiTargetResult(__instance, __result, "AiAgent.GetTarget");
                if (!Cfg.EnableAiTargetProbe.Value) return;
                string agentId    = ID(__instance);
                string newTargetId = ID(__result);
                if (!ReverseProbeState.HasAiTargetChanged(agentId, newTargetId)) return;
                Log.Debug($"[AI] GetTarget changed >> agent={F(__instance)} newTarget={F(__result)}");
            }
            catch (Exception ex) { Log.Error($"[AI.GetTarget] {ex.Message}"); }
        }

        // ==================================================================
        // 5. UnitManager
        // ==================================================================

        private static void ApplyUnitManagerPatches(Harmony harmony)
        {
            if (!Cfg.EnableUnitProbe.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.Units.UnitManager");
            if (t == null) return;

            TryPatch(harmony, t, "AddUnit",     null,                            Post(nameof(UM_AddUnit_Post)));
            TryPatch(harmony, t, "OnUnitDeath", Pre(nameof(UM_OnUnitDeath_Pre)), null);
            TryPatch(harmony, t, "GetAllNpcs",  null,                            Post(nameof(UM_GetAllNpcs_Post)));
        }

        private static void UM_AddUnit_Post(object __instance, object unit)
        {
            try
            {
                string category = GetUnitCategory(unit);
                NetGameplayProbeManager.ReportSpawn(unit, "UnitManager.AddUnit", category);
                Log.Info($"[UnitManager] AddUnit >> {F(unit)}");
            }
            catch (Exception ex) { Log.Error($"[UnitManager.AddUnit] {ex.Message}"); }
        }
        private static void UM_OnUnitDeath_Pre(object __instance, object unit)
        {
            try
            {
                string category = GetUnitCategory(unit);
                NetGameplayProbeManager.ReportDeath(unit, "UnitManager.OnUnitDeath", category);
                Log.Info($"[UnitManager] OnUnitDeath << {F(unit)}");
            }
            catch (Exception ex) { Log.Error($"[UnitManager.OnUnitDeath] {ex.Message}"); }
        }
        private static void UM_GetAllNpcs_Post(object __instance, bool includeDead, object __result)
        {
            try { Log.Debug($"[UnitManager] GetAllNpcs >> includeDead={includeDead} result={__result}"); }
            catch (Exception ex) { Log.Error($"[UnitManager.GetAllNpcs] {ex.Message}"); }
        }

        // ==================================================================
        // 6. LootManager
        // ==================================================================

        private static void ApplyLootManagerPatches(Harmony harmony)
        {
            if (!Cfg.EnableLootProbe.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.Items.LootManager");
            if (t == null) return;

            TryPatch(harmony, t, "RegisterLootDropped", Pre(nameof(LM_RegisterLootDropped_Pre)), null);
            TryPatch(harmony, t, "OnNewLevel",          Pre(nameof(LM_OnNewLevel_Pre)),           null);
            TryPatch(harmony, t, "ClearOnNewLevel",     Pre(nameof(LM_ClearOnNewLevel_Pre)),      null);
            PatchAllOverloads(harmony, t, "SpawnLootFromKillOrDestroy", Pre(nameof(LM_SpawnLootFromKillOrDestroy_Pre)));
            PatchAllOverloads(harmony, t, "SpawnLootFrom",   Pre(nameof(LM_SpawnLootFrom_Pre)));
        }

        private static void LM_RegisterLootDropped_Pre(object __instance, object item)
        {
            try
            {
                if (!Cfg.EnableLootRegisterProbe.Value) return;
                string itemName = ItemName(item);
                ReverseProbeSummary.IncrementLootSpawn();
                if (Cfg.CompactLootLogs.Value)
                    ReverseProbeSummary.AddLootRegisteredBurst(itemName);
                if (!Cfg.CompactLootLogs.Value || Cfg.EnableVerboseLootProbe.Value)
                    Log.Info($"[LootManager] RegisterLootDropped << item={itemName} raw={F(item)}");
            }
            catch (Exception ex) { Log.Error($"[LootManager.RegisterLootDropped] {ex.Message}"); }
        }
        private static void LM_OnNewLevel_Pre(object __instance)
        {
            try { Log.Info("[LootManager] OnNewLevel <<"); }
            catch (Exception ex) { Log.Error($"[LootManager.OnNewLevel] {ex.Message}"); }
        }
        private static void LM_ClearOnNewLevel_Pre(object __instance)
        {
            try
            {
                ReverseProbeKnownObjects.ClearPickups();
                Log.Info("[LootManager] ClearOnNewLevel <<");
            }
            catch (Exception ex) { Log.Error($"[LootManager.ClearOnNewLevel] {ex.Message}"); }
        }
        private static void LM_SpawnLootFromKillOrDestroy_Pre(object __instance)
        {
            try
            {
                if (!Cfg.EnableLootSpawnProbe.Value) return;
                ReverseProbeSummary.IncrementLootSpawn();
                if (Cfg.CompactLootLogs.Value)
                    ReverseProbeSummary.AddLootSpawnedBurst();
                if (!Cfg.CompactLootLogs.Value || Cfg.EnableVerboseLootProbe.Value)
                    Log.Info("[LootManager] SpawnLootFromKillOrDestroy << (overload triggered)");
            }
            catch (Exception ex) { Log.Error($"[LootManager.SpawnLootFromKillOrDestroy] {ex.Message}"); }
        }
        private static void LM_SpawnLootFrom_Pre(object __instance)
        {
            try
            {
                if (!Cfg.EnableLootSpawnProbe.Value) return;
                ReverseProbeSummary.IncrementLootSpawn();
                if (Cfg.CompactLootLogs.Value)
                    ReverseProbeSummary.AddLootSpawnedBurst();
                if (!Cfg.CompactLootLogs.Value || Cfg.EnableVerboseLootProbe.Value)
                    Log.Info("[LootManager] SpawnLootFrom << (overload triggered)");
            }
            catch (Exception ex) { Log.Error($"[LootManager.SpawnLootFrom] {ex.Message}"); }
        }

        // ==================================================================
        // 7. InteractionManager
        // ==================================================================

        private static void ApplyInteractionManagerPatches(Harmony harmony)
        {
            if (!Cfg.EnablePickupProbe.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.InteractionManager");
            if (t == null) return;

            TryPatch(harmony, t, "ExecutePickup", Pre(nameof(IM_ExecutePickup_Pre)), Post(nameof(IM_ExecutePickup_Post)));
            TryPatch(harmony, t, "RemovePickup",  Pre(nameof(IM_RemovePickup_Pre)),  null);
            TryPatch(harmony, t, "SpawnPickup",   Pre(nameof(IM_SpawnPickup_Pre)),   Post(nameof(IM_SpawnPickup_Post)));
        }

        private static void IM_ExecutePickup_Pre(object __instance, object pickup)
        {
            try
            {
                if (!Cfg.EnablePickupExecuteProbe.Value) return;
                string pickupId = ID(pickup);
                string itemName = ReverseProbeKnownObjects.GetPickupItemNameOrFallback(pickupId, F(pickup));
                ReverseProbeSummary.IncrementPickupExecute();
                if (Cfg.CompactPickupLogs.Value)
                    ReverseProbeSummary.AddPickupExecutedBurst(itemName);
                ReverseProbeKnownObjects.RegisterPickupExecuted(pickupId);
                if (!Cfg.CompactPickupLogs.Value || Cfg.EnableVerbosePickupProbe.Value)
                    Log.Info($"[InteractionManager] ExecutePickup << item={itemName} pickup={F(pickup)}");
            }
            catch (Exception ex) { Log.Error($"[InteractionManager.ExecutePickup] {ex.Message}"); }
        }
        private static void IM_ExecutePickup_Post(object __instance, object pickup)
        {
            try
            {
                if (Cfg.EnableVerbosePickupProbe.Value)
                    Log.Info("[InteractionManager] ExecutePickup >>");
            }
            catch (Exception ex) { Log.Error($"[InteractionManager.ExecutePickup Post] {ex.Message}"); }
        }
        private static void IM_RemovePickup_Pre(object __instance, object pickup)
        {
            try
            {
                if (!Cfg.EnablePickupSpawnProbe.Value) return;
                string pickupId = ID(pickup);
                string itemName = ReverseProbeKnownObjects.GetPickupItemNameOrFallback(pickupId, F(pickup));
                ReverseProbeKnownObjects.RegisterPickupRemoved(pickupId);
                if (Cfg.CompactPickupLogs.Value)
                    ReverseProbeSummary.AddPickupRemovedBurst();
                if (!Cfg.CompactPickupLogs.Value || Cfg.EnableVerbosePickupProbe.Value)
                    Log.Info($"[InteractionManager] RemovePickup << item={itemName} pickup={F(pickup)}");
            }
            catch (Exception ex) { Log.Error($"[InteractionManager.RemovePickup] {ex.Message}"); }
        }
        private static void IM_SpawnPickup_Pre(object __instance, Vector3 position, bool motionTowardsPlayer, object item, ref string __state)
        {
            try
            {
                __state = ItemName(item);
                if (!Cfg.EnablePickupSpawnProbe.Value) return;
                if (Cfg.EnableVerbosePickupProbe.Value)
                    Log.Info($"[InteractionManager] SpawnPickup << pos={V(position)} motion={motionTowardsPlayer} item={__state} raw={F(item)}");
            }
            catch (Exception ex)
            {
                __state = "<unknown>";
                Log.Error($"[InteractionManager.SpawnPickup] {ex.Message}");
            }
        }
        private static void IM_SpawnPickup_Post(object __instance, object __result, string __state)
        {
            try
            {
                if (!Cfg.EnablePickupSpawnProbe.Value) return;
                string itemName = string.IsNullOrWhiteSpace(__state) ? "<unknown>" : __state;
                ReverseProbeSummary.IncrementPickupSpawn();
                ReverseProbeKnownObjects.RegisterPickupSpawned(ID(__result), F(__result), itemName);
                if (Cfg.CompactPickupLogs.Value)
                    ReverseProbeSummary.AddPickupSpawnedBurst(itemName);
                if (!Cfg.CompactPickupLogs.Value || Cfg.EnableVerbosePickupProbe.Value)
                    Log.Info($"[InteractionManager] SpawnPickup >> item={itemName} pickup={F(__result)}");
            }
            catch (Exception ex) { Log.Error($"[InteractionManager.SpawnPickup Post] {ex.Message}"); }
        }

        // ==================================================================
        // 8. InventoryItem — count mode by default
        // ==================================================================

        private static void ApplyInventoryItemPatches(Harmony harmony)
        {
            if (!Cfg.EnableLootProbe.Value) return;
            var t = FindType("PerfectRandom.Sulfur.Core.Items.InventoryItem");
            if (t == null) return;

            TryPatch(harmony, t, "GetSerialized",            null,                                Post(nameof(II_GetSerialized_Post)));
            TryPatch(harmony, t, "DropFromPlayer",           Pre(nameof(II_DropFromPlayer_Pre)),   null);
            TryPatch(harmony, t, "DestroyFromInventory",     Pre(nameof(II_DestroyFromInventory_Pre)), null);
            TryPatch(harmony, t, "TryMoveToPlayerInventory", Pre(nameof(II_TryMoveToPlayer_Pre)),  null);
            TryPatch(harmony, t, "TransferOwnership",        Pre(nameof(II_TransferOwnership_Pre)), null);
            PatchAllOverloads(harmony, t, "Setup", null, Post(nameof(II_Setup_Post)));
        }

        private static void II_GetSerialized_Post(object __instance, object __result)
        {
            try
            {
                ReverseProbeSummary.IncrementInventoryGetSerialized();
                if (!Cfg.EnableInventorySerializationProbe.Value) return;
                Log.Debug($"[InventoryItem] GetSerialized >> {F(__instance)} result={__result}");
            }
            catch (Exception ex) { Log.Error($"[InventoryItem.GetSerialized] {ex.Message}"); }
        }
        private static void II_DropFromPlayer_Pre(object __instance)
        {
            try
            {
                ReverseProbeSummary.IncrementInventoryDrop();
                if (!Cfg.EnableInventoryDropProbe.Value) return;
                Log.Info($"[InventoryItem] DropFromPlayer << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[InventoryItem.DropFromPlayer] {ex.Message}"); }
        }
        private static void II_DestroyFromInventory_Pre(object __instance)
        {
            try
            {
                ReverseProbeSummary.IncrementInventoryDestroy();
                if (!Cfg.EnableInventoryDestroyProbe.Value) return;
                Log.Info($"[InventoryItem] DestroyFromInventory << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[InventoryItem.DestroyFromInventory] {ex.Message}"); }
        }
        private static void II_TryMoveToPlayer_Pre(object __instance)
        {
            try
            {
                ReverseProbeSummary.IncrementInventoryMoveToPlayer();
                if (!Cfg.EnableInventoryTransferProbe.Value) return;
                Log.Info($"[InventoryItem] TryMoveToPlayerInventory << {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[InventoryItem.TryMoveToPlayerInventory] {ex.Message}"); }
        }
        private static void II_TransferOwnership_Pre(object __instance, object unit, bool isTransaction)
        {
            try
            {
                ReverseProbeSummary.IncrementInventoryTransfer();
                if (!Cfg.EnableInventoryTransferProbe.Value) return;
                Log.Info($"[InventoryItem] TransferOwnership << {F(__instance)} target={F(unit)} transaction={isTransaction}");
            }
            catch (Exception ex) { Log.Error($"[InventoryItem.TransferOwnership] {ex.Message}"); }
        }

        // Setup — default: count only; verbose: log each item
        private static void II_Setup_Post(object __instance)
        {
            try
            {
                ReverseProbeSummary.IncrementInventorySetup();
                if (Cfg.EnableVerboseInventoryProbe.Value)
                    Log.Info($"[InventoryItem] Setup >> {F(__instance)}");
            }
            catch (Exception ex) { Log.Error($"[InventoryItem.Setup] {ex.Message}"); }
        }

        // ==================================================================
        // 9. NextLevelTrigger
        // ==================================================================

        private static void ApplyNextLevelTriggerPatches(Harmony harmony)
        {
            var t = FindType("PerfectRandom.Sulfur.Core.LevelGeneration.NextLevelTrigger");
            if (t == null) return;

            // Functional guard — ALWAYS installed (not gated by EnableLevelProbe): a Plan B headless ghost must never
            // drive a level transition. The ghost's collider sits on the enemy-hit layer and can overlap a
            // NextLevelTrigger volume (LogOutput98); without this, the ghost following a client into an exit could
            // trip a spurious host-side transition.
            TryPatch(harmony, t, "OnTriggerEnter", Pre(nameof(NLT_OnTriggerEnter_Pre)), null);

            if (!Cfg.EnableLevelProbe.Value) return;
            TryPatch(harmony, t, "MakeTransition", Pre(nameof(NLT_MakeTransition_Pre)), null);
        }

        private static void NLT_MakeTransition_Pre(object __instance)
        {
            try { Log.Info("[NextLevelTrigger] MakeTransition <<"); }
            catch (Exception ex) { Log.Error($"[NextLevelTrigger.MakeTransition] {ex.Message}"); }
        }
        private static bool NLT_OnTriggerEnter_Pre(object __instance, Collider collider)
        {
            try
            {
                // Plan B: ghost players are host-only proxies — block them from triggering level transitions.
                if (Networking.Gameplay.RemotePlayerRegistryManager.IsGhostCollider(collider)) return false;
                if (Cfg.EnableLevelProbe.Value) Log.Info($"[NextLevelTrigger] OnTriggerEnter << collider={collider?.name}");
            }
            catch (Exception ex) { Log.Error($"[NextLevelTrigger.OnTriggerEnter] {ex.Message}"); }
            return true;
        }

        // ==================================================================
        // 10–13. Level Generation nodes
        // ==================================================================

        private static void ApplyLevelGenPatches(Harmony harmony)
        {
            if (!Cfg.EnableLevelProbe.Value) return;

            {
                var t = FindType("LevelGeneration.SpawnPlayerNode");
                if (t != null)
                {
                    TryPatch(harmony, t, "Execute",     Pre(nameof(SPNode_Execute_Pre)),    Post(nameof(SPNode_Execute_Post)));
                    TryPatch(harmony, t, "SpawnPlayer", Pre(nameof(SPNode_SpawnPlayer_Pre)), Post(nameof(SPNode_SpawnPlayer_Post)));
                }
            }
            {
                var t = FindType("LevelGeneration.SpawnEnemiesNode");
                if (t != null)
                {
                    TryPatch(harmony, t, "Execute",                Pre(nameof(SENode_Execute_Pre)),     Post(nameof(SENode_Execute_Post)));
                    TryPatch(harmony, t, "CreateAndRegisterEnemy", Pre(nameof(SENode_CreateEnemy_Pre)), Post(nameof(SENode_CreateEnemy_Post)));
                }
            }
            {
                var t = FindType("LevelGeneration.FinalizeAndMutateUnitsNode");
                if (t != null)
                {
                    TryPatch(harmony, t, "Execute",              Pre(nameof(FMNode_Execute_Pre)),  Post(nameof(FMNode_Execute_Post)));
                    TryPatch(harmony, t, "RegisterAndSpawnUnit", Pre(nameof(FMNode_RegSpawn_Pre)), Post(nameof(FMNode_RegSpawn_Post)));
                }
            }
            {
                var t = FindType("LevelGeneration.SetupLootNode");
                if (t != null)
                    TryPatch(harmony, t, "Execute", Pre(nameof(SLNode_Execute_Pre)), Post(nameof(SLNode_Execute_Post)));
            }
        }

        // SpawnPlayerNode
        private static void SPNode_Execute_Pre(object __instance)
        {
            try { ReverseProbeSummary.IncrementLevelGen(); if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] SpawnPlayerNode.Execute <<"); }
            catch (Exception ex) { Log.Error($"[LevelGen.SpawnPlayerNode.Execute] {ex.Message}"); }
        }
        private static void SPNode_Execute_Post(object __instance)
        {
            try { NetLevelSeed.ReportObservedGameManagerSeed("LevelGeneration.SpawnPlayerNode.Execute"); if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] SpawnPlayerNode.Execute >>"); }
            catch (Exception ex) { Log.Error($"[LevelGen.SpawnPlayerNode.Execute Post] {ex.Message}"); }
        }
        private static void SPNode_SpawnPlayer_Pre(object __instance, object prefab, int playerIndex, Rect viewport)
        {
            try { if (Cfg.LogLevelGenTrace.Value) Log.Info($"[LevelGen] SpawnPlayer << playerIndex={playerIndex} viewport={viewport}"); }
            catch (Exception ex) { Log.Error($"[LevelGen.SpawnPlayer] {ex.Message}"); }
        }
        // SpawnPlayer returns void — no __result parameter
        private static void SPNode_SpawnPlayer_Post(object __instance)
        {
            try { if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] SpawnPlayer >>"); }
            catch (Exception ex) { Log.Error($"[LevelGen.SpawnPlayer Post] {ex.Message}"); }
        }

        // SpawnEnemiesNode
        private static void SENode_Execute_Pre(object __instance)
        {
            try { ReverseProbeSummary.IncrementLevelGen(); if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] SpawnEnemiesNode.Execute <<"); }
            catch (Exception ex) { Log.Error($"[LevelGen.SpawnEnemiesNode.Execute] {ex.Message}"); }
        }
        private static void SENode_Execute_Post(object __instance)
        {
            try { NetLevelSeed.ReportObservedGameManagerSeed("LevelGeneration.SpawnEnemiesNode.Execute"); if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] SpawnEnemiesNode.Execute >>"); }
            catch (Exception ex) { Log.Error($"[LevelGen.SpawnEnemiesNode.Execute Post] {ex.Message}"); }
        }
        private static void SENode_CreateEnemy_Pre(object __instance, Transform unitRoot, Vector3 spawnPosition)
        {
            try { if (Cfg.LogLevelGenTrace.Value) Log.Info($"[LevelGen] CreateAndRegisterEnemy << pos={V(spawnPosition)}"); }
            catch (Exception ex) { Log.Error($"[LevelGen.CreateAndRegisterEnemy] {ex.Message}"); }
        }
        private static void SENode_CreateEnemy_Post(object __instance, object __result)
        {
            try
            {
                NetGameplayProbeManager.ReportSpawn(__result, "SpawnEnemiesNode.CreateAndRegisterEnemy", GetUnitCategory(__result));
                if (Cfg.LogLevelGenTrace.Value) Log.Info($"[LevelGen] CreateAndRegisterEnemy >> {F(__result)}");
            }
            catch (Exception ex) { Log.Error($"[LevelGen.CreateAndRegisterEnemy Post] {ex.Message}"); }
        }

        // FinalizeAndMutateUnitsNode
        private static void FMNode_Execute_Pre(object __instance)
        {
            try { ReverseProbeSummary.IncrementLevelGen(); if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] FinalizeAndMutateUnitsNode.Execute <<"); }
            catch (Exception ex) { Log.Error($"[LevelGen.FinalizeAndMutateUnitsNode.Execute] {ex.Message}"); }
        }
        private static void FMNode_Execute_Post(object __instance)
        {
            try { NetLevelSeed.ReportObservedGameManagerSeed("LevelGeneration.FinalizeAndMutateUnitsNode.Execute"); if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] FinalizeAndMutateUnitsNode.Execute >>"); }
            catch (Exception ex) { Log.Error($"[LevelGen.FinalizeAndMutateUnitsNode.Execute Post] {ex.Message}"); }
        }
        private static void FMNode_RegSpawn_Pre(object __instance, object npc, object inRoom)
        {
            try
            {
                NetGameplayProbeManager.ReportSpawn(npc, "FinalizeAndMutateUnitsNode.RegisterAndSpawnUnit", GetUnitCategory(npc));
                if (Cfg.LogLevelGenTrace.Value) Log.Info($"[LevelGen] RegisterAndSpawnUnit << npc={F(npc)}");
            }
            catch (Exception ex) { Log.Error($"[LevelGen.RegisterAndSpawnUnit] {ex.Message}"); }
        }
        private static void FMNode_RegSpawn_Post(object __instance)
        {
            try { if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] RegisterAndSpawnUnit >>"); }
            catch (Exception ex) { Log.Error($"[LevelGen.RegisterAndSpawnUnit Post] {ex.Message}"); }
        }

        // SetupLootNode
        private static void SLNode_Execute_Pre(object __instance)
        {
            try { ReverseProbeSummary.IncrementLevelGen(); if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] SetupLootNode.Execute <<"); }
            catch (Exception ex) { Log.Error($"[LevelGen.SetupLootNode.Execute] {ex.Message}"); }
        }
        private static void SLNode_Execute_Post(object __instance)
        {
            try { NetLevelSeed.ReportObservedGameManagerSeed("LevelGeneration.SetupLootNode.Execute"); if (Cfg.LogLevelGenTrace.Value) Log.Info("[LevelGen] SetupLootNode.Execute >>"); }
            catch (Exception ex) { Log.Error($"[LevelGen.SetupLootNode.Execute Post] {ex.Message}"); }
        }
    }
}
