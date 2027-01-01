using System;
using BepInEx;
using HarmonyLib;
using SULFURTogether.Config;
using SULFURTogether.Logging;
using SULFURTogether.Networking;
using SULFURTogether.Networking.Gameplay;
using SULFURTogether.Patches;
using SULFURTogether.ReverseProbe;
using SULFURTogether.UI;

namespace SULFURTogether
{
    [BepInPlugin(ModInfo.GUID, ModInfo.Name, ModInfo.Version)]
    // LD-2c popup: optional native banner from SULFUR Native UI Lib. Soft — the mod runs fine without it
    // (the arena-lockdown prompt just logs and confirm still works via the key); when present it provides the visual.
    [BepInDependency("ryuka.sulfur.nativeui", BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public static Plugin     Instance { get; private set; } = null!;
        public static STLogger   Log      { get; private set; } = null!;
        public static CoopConfig Cfg      { get; private set; } = null!;

        private void Awake()
        {
            Instance = this;
            Cfg      = new CoopConfig(Config);
            Log      = new STLogger(Logger, Cfg);

            Log.Info($"v{ModInfo.Version} by {ModInfo.Author} loading...");
            // LOG-1: what the config load did before the logger existed (CoopConfig is built first).
            if (Cfg.RetiredCfgKeysPruned > 0)
                Log.Info($"[Config] pruned {Cfg.RetiredCfgKeysPruned} retired key(s) from the .cfg");
            if (Cfg.LogSwitchesTurnedOff > 0)
                Log.Info($"[Config] turned off {Cfg.LogSwitchesTurnedOff} high-volume log switch(es) that still had their old default; turn one back on in the .cfg to diagnose");
            var harmony = new Harmony(ModInfo.GUID);
            PatchBootstrap.ApplyAll(harmony);

            WireCoopUi();

            // Phase 2 network — boots Off. The role (Host/Client) is decided at runtime by the connect UI (UI-3)
            // via CoopConnection and is never read from the .cfg; Initialize just establishes the clean Off state.
            CoopConnection.Initialize();

            // STEAM-1: resolve Steam availability + log local SteamID once at startup (no behaviour change —
            // the relay bridge that actually uses this is STEAM-2). Soft: false when Steam isn't running.
            bool steamOk = SteamNetworkingSupport.IsAvailable;
            Log.Info($"[Config] SteamNetworkingAvailable={steamOk}");
            // STEAM-3: register the inbound-invite callback unconditionally — a friend can invite us even if we
            // never host ourselves this session, so this can't wait for a later "Invite Friends" click.
            SteamRichPresenceJoin.Initialize();
            // STEAM-2: register the inbound P2P session-request handler unconditionally — a joining friend's
            // very first attempt can otherwise race ahead of us clicking "Invite Friends" and get silently
            // dropped for ~30s (Steam's own session-negotiation timeout) with nobody subscribed to respond at
            // all. The handler itself still no-ops (fast, logged) unless Steam hosting is actually enabled.
            SteamRelayBridge.Initialize();

            Log.Info($"[Config] EnableDebugLog={Cfg.EnableDebugLog.Value} | EnableReverseProbe={Cfg.EnableReverseProbe.Value} | NetMode={NetConfig.GetMode()}");
            // LOG-1: the rest of the dump is mostly hardcoded (Fixed) values; debug builds only.
            if (Cfg.EnableDebugLog.Value)
            {
                Log.Info($"[Config] EnableInventorySerializationProbe={Cfg.EnableInventorySerializationProbe.Value} | EnableAiUpdateTargetProbe={Cfg.EnableAiUpdateTargetProbe.Value} | EnableAiSetDestinationProbe={Cfg.EnableAiSetDestinationProbe.Value}");
                Log.Info($"[Config] EnableVerbosePickupProbe={Cfg.EnableVerbosePickupProbe.Value} | EnableVerboseLootProbe={Cfg.EnableVerboseLootProbe.Value} | CompactPickupLogs={Cfg.CompactPickupLogs.Value} | CompactLootLogs={Cfg.CompactLootLogs.Value}");
                Log.Info($"[Config] EnableRunStateNegotiation={Cfg.EnableRunStateNegotiation.Value} | RunStateBroadcastIntervalSeconds={Cfg.RunStateBroadcastIntervalSeconds.Value} | WarnOnRunStateMismatch={Cfg.WarnOnRunStateMismatch.Value}");
                Log.Info($"[Config] EnableHostSceneAuthority={Cfg.EnableHostSceneAuthority.Value} | WarnOnClientSceneDrift={Cfg.WarnOnClientSceneDrift.Value}");
                Log.Info($"[Config] EnableHostSceneRequestProtocol={Cfg.EnableHostSceneRequestProtocol.Value} | AutoSendHostSceneRequestOnDrift={Cfg.AutoSendHostSceneRequestOnDrift.Value} | HostSceneRequestIntervalSeconds={Cfg.HostSceneRequestIntervalSeconds.Value}");
                Log.Info($"[Config] EnableManualClientSceneFollow={Cfg.EnableManualClientSceneFollow.Value} | ManualClientSceneFollowKey={Cfg.ManualClientSceneFollowKey.Value} | ManualClientSceneFollowRequiresHostRequest={Cfg.ManualClientSceneFollowRequiresHostRequest.Value}");
                Log.Info($"[Config] EnableLevelSeedAuthority={Cfg.EnableLevelSeedAuthority.Value} | RequireSameLevelSeedForSceneMatch={Cfg.RequireSameLevelSeedForSceneMatch.Value} | ApplyHostLevelSeedOnManualFollow={Cfg.ApplyHostLevelSeedOnManualFollow.Value} | HideRemoteVisualWhenLevelSeedMismatch={Cfg.HideRemoteVisualWhenLevelSeedMismatch.Value}");
                Log.Info($"[Config] EnableRemotePlayerVisualProxy={Cfg.EnableRemotePlayerVisualProxy.Value} | RemotePlayerTransformSendRateHz={Cfg.RemotePlayerTransformSendRateHz.Value} | RemotePlayerVisualTimeoutSeconds={Cfg.RemotePlayerVisualTimeoutSeconds.Value} | RemotePlayerVisualInterpolationSpeed={Cfg.RemotePlayerVisualInterpolationSpeed.Value} | RemotePlayerVisualSnapDistance={Cfg.RemotePlayerVisualSnapDistance.Value}");
                Log.Info($"[Config] EnableGameplayEntityProbe={Cfg.EnableGameplayEntityProbe.Value} | GameplayEntityProbeSummaryIntervalSeconds={Cfg.GameplayEntityProbeSummaryIntervalSeconds.Value} | LogGameplayEntitySpawn={Cfg.LogGameplayEntitySpawn.Value} | LogGameplayEntityDamage={Cfg.LogGameplayEntityDamage.Value} | LogGameplayEntityDeath={Cfg.LogGameplayEntityDeath.Value} | RequireStableSceneAndSeedForGameplayProbe={Cfg.RequireStableSceneAndSeedForGameplayProbe.Value}");
                Log.Info($"[Config] EnableHostEnemyDeathEventMirror={Cfg.EnableHostEnemyDeathEventMirror.Value} | LogReceivedEnemyDeathEvents={Cfg.LogReceivedEnemyDeathEvents.Value} | ApplyReceivedEnemyDeathEvents={Cfg.ApplyReceivedEnemyDeathEvents.Value} | EnemyDeathMirrorPositionTolerance={Cfg.EnemyDeathMirrorPositionTolerance.Value} | EnemyDeathMirrorUseHorizontalPositionTolerance={Cfg.EnemyDeathMirrorUseHorizontalPositionTolerance.Value}");
                Log.Info($"[Config] EnableClientEnemyDeathClaim={Cfg.EnableClientEnemyDeathClaim.Value} | LogReceivedClientEnemyDeathClaims={Cfg.LogReceivedClientEnemyDeathClaims.Value} | ApplyReceivedClientEnemyDeathClaimsOnHost={Cfg.ApplyReceivedClientEnemyDeathClaimsOnHost.Value}");
                Log.Info($"[Config] EnableCoopPlayerDownedRevive={Cfg.EnableCoopPlayerDownedRevive.Value} | PlayerDownedRescueTimeoutSeconds={Cfg.PlayerDownedRescueTimeoutSeconds.Value} | PlayerReviveHoldSeconds={Cfg.PlayerReviveHoldSeconds.Value} | PlayerReviveDistance={Cfg.PlayerReviveDistance.Value} | PlayerReviveHoldKey={Cfg.PlayerReviveHoldKey.Value} | PlayerReviveHealthRatio={Cfg.PlayerReviveHealthRatio.Value} | RequireReviveDistanceValidationOnHost={Cfg.RequireReviveDistanceValidationOnHost.Value}");
                Log.Info($"[Config] EnableHostEnemyStateSnapshotMirror={Cfg.EnableHostEnemyStateSnapshotMirror.Value} | EnemyStateSnapshotSendRateHz={Cfg.EnemyStateSnapshotSendRateHz.Value} | EnemyStateSnapshotMaxEnemiesPerPacket={Cfg.EnemyStateSnapshotMaxEnemiesPerPacket.Value} | OnlySendAliveEnemyStateSnapshots={Cfg.OnlySendAliveEnemyStateSnapshots.Value} | LogReceivedEnemyStateSnapshots={Cfg.LogReceivedEnemyStateSnapshots.Value} | ApplyReceivedEnemyStateSnapshots={Cfg.ApplyReceivedEnemyStateSnapshots.Value} | EnemyStateSnapshotPositionTolerance={Cfg.EnemyStateSnapshotPositionTolerance.Value}");
                Log.Info($"[Config] EnemyStateSnapshotInterpolationSpeed={Cfg.EnemyStateSnapshotInterpolationSpeed.Value} | EnemyStateSnapshotPlaybackDurationMultiplier={Cfg.EnemyStateSnapshotPlaybackDurationMultiplier.Value} | EnemyStateSnapshotSnapDistance={Cfg.EnemyStateSnapshotSnapDistance.Value} | EnemyStateSnapshotApplyRotationY={Cfg.EnemyStateSnapshotApplyRotationY.Value} | EnableClientEnemyAiSuppressionExperiment={Cfg.EnableClientEnemyAiSuppressionExperiment.Value} | SuppressClientEnemyAiWhenStateMirrorEnabled={Cfg.SuppressClientEnemyAiWhenStateMirrorEnabled.Value} | EnableClientEnemyPuppetMode={Cfg.EnableClientEnemyPuppetMode.Value} | ClientEnemyPuppetStaleReleaseSeconds={Cfg.ClientEnemyPuppetStaleReleaseSeconds.Value} | LogClientEnemyPuppetMode={Cfg.LogClientEnemyPuppetMode.Value}");
                Log.Info($"[Config] EnableHostEnemyAnimationMirror={Cfg.EnableHostEnemyAnimationMirror.Value} | ApplyReceivedEnemyAnimationMirror={Cfg.ApplyReceivedEnemyAnimationMirror.Value} | LogEnemyAnimationMirror={Cfg.LogEnemyAnimationMirror.Value} | EnemyAnimationMirrorCrossFadeSeconds={Cfg.EnemyAnimationMirrorCrossFadeSeconds.Value} | EnemyAnimationMirrorNormalizedTimeTolerance={Cfg.EnemyAnimationMirrorNormalizedTimeTolerance.Value} | EnemyAnimationMirrorApplyAnimatorStatePlayback={Cfg.EnemyAnimationMirrorApplyAnimatorStatePlayback.Value} | EnemyAnimationMirrorApplyHostCombatStatePlayback={Cfg.EnemyAnimationMirrorApplyHostCombatStatePlayback.Value} | EnemyAnimationMirrorReplayHostCombatMethods={Cfg.EnemyAnimationMirrorReplayHostCombatMethods.Value} | EnemyAnimationMirrorApplyCombatAnimatorFallback={Cfg.EnemyAnimationMirrorApplyCombatAnimatorFallback.Value} | EnemyAnimationMirrorHostCombatActionHoldSeconds={Cfg.EnemyAnimationMirrorHostCombatActionHoldSeconds.Value}");
                Log.Info($"[Config] EnableHostOnlyEnemyTargetAuthority={Cfg.EnableHostOnlyEnemyTargetAuthority.Value} | EnemyProjectileVisualMirrorEnabled={Cfg.EnemyProjectileVisualMirrorEnabled.Value} | EnemyProjectileVisualMirrorUseNativeShootReplay={Cfg.EnemyProjectileVisualMirrorUseNativeShootReplay.Value} | EnableGenericHostCombatAnimatorStateMirror={Cfg.EnableGenericHostCombatAnimatorStateMirror.Value} | EnableHostAuthoritativeEnemyRangedDamage={Cfg.EnableHostAuthoritativeEnemyRangedDamage.Value} | EnableClientEnemyIntentDrivenMotion={Cfg.EnableClientEnemyIntentDrivenMotion.Value} | EnemyIntentCorrectionDistance={Cfg.EnemyIntentCorrectionDistance.Value} | EnemyIntentHardSnapDistance={Cfg.EnemyIntentHardSnapDistance.Value} | LogEnemyTargetAuthority={Cfg.LogEnemyTargetAuthority.Value} | EnemyTargetAuthorityProbeIntervalSeconds={Cfg.EnemyTargetAuthorityProbeIntervalSeconds.Value} | EnableEnemyCombatProbe={Cfg.EnableEnemyCombatProbe.Value} | LogEnemyCombatProbe={Cfg.LogEnemyCombatProbe.Value} | EnemyHostProjectileHitRadius={Cfg.EnemyHostProjectileHitRadius.Value} | EnemyHostProjectileDamage={Cfg.EnemyHostProjectileDamage.Value}");
                Log.Info($"[Config] EnableEnemyStateSnapshotDeltaCompression={Cfg.EnableEnemyStateSnapshotDeltaCompression.Value} | EnemyStateSnapshotHeartbeatSeconds={Cfg.EnemyStateSnapshotHeartbeatSeconds.Value} | EnemyStateSnapshotPositionDeltaThreshold={Cfg.EnemyStateSnapshotPositionDeltaThreshold.Value} | EnemyStateSnapshotRotationDeltaThresholdDegrees={Cfg.EnemyStateSnapshotRotationDeltaThresholdDegrees.Value} | EnemyStateSnapshotAnimationTimeDeltaThreshold={Cfg.EnemyStateSnapshotAnimationTimeDeltaThreshold.Value}");
            }
            Log.Info("Ready.");
        }

        /// <summary>Wire the optional SULFUR Native UI Lib surfaces (soft dependency, resolved by reflection so we
        /// don't hard-link the assembly). The lib exposes <c>Ryuka.Sulfur.NativeUI.SulfurPopupApi.ShowBanner/HideBanner</c>
        /// (LD-2c arena-lockdown confirm prompt) and <c>SulfurToastApi.Show(title, message)</c> (UI-1 co-op event
        /// toasts). Absent → the seams stay null and events are logged only; gameplay is unaffected.</summary>
        private void WireCoopUi()
        {
            try
            {
                // Localization: load our lang/*.json + bind the lookup (soft — English fallback when the lib is
                // absent). Wired first so every player-facing surface below can resolve localized strings.
                CoopLoc.Wire(Info.Location);

                var apiType = AccessTools.TypeByName("Ryuka.Sulfur.NativeUI.SulfurPopupApi");
                if (apiType == null)
                {
                    Log.Info("[ArenaLockdown] SULFUR Native UI Lib not present — confirm prompt will be logged only (UI optional).");
                    return;
                }
                var show = AccessTools.Method(apiType, "ShowBanner", new[] { typeof(string) });
                var hide = AccessTools.Method(apiType, "HideBanner", Type.EmptyTypes);
                if (show == null || hide == null)
                {
                    Log.Warn("[ArenaLockdown] SulfurPopupApi found but ShowBanner/HideBanner missing — prompt logged only.");
                    return;
                }
                ArenaLockdownManager.ShowPrompt = text => show.Invoke(null, new object[] { text });
                ArenaLockdownManager.HidePrompt = () => hide.Invoke(null, null);
                Log.Info("[ArenaLockdown] confirm prompt wired to SULFUR Native UI Lib banner (SulfurPopupApi).");

                // Toast surface (UI Lib 0.9.0) — shared by LD-2c wait toasts and UI-1 co-op event toasts.
                // Optional — absent → toasts are logged only.
                var toastType = AccessTools.TypeByName("Ryuka.Sulfur.NativeUI.SulfurToastApi");
                var showToast = toastType == null ? null : AccessTools.Method(toastType, "Show", new[] { typeof(string), typeof(string) });
                if (showToast != null)
                {
                    Action<string, string> toast = (title, msg) => showToast.Invoke(null, new object[] { title, msg });
                    ArenaLockdownManager.ShowToast = toast;
                    CoopToasts.Wire(toast);
                    Log.Info("[CoopUi] toasts wired to SULFUR Native UI Lib (SulfurToastApi).");
                }
                else Log.Info("[CoopUi] SulfurToastApi not present — toasts logged only.");

#if NATIVE_UI_LIB
                // UI-3b: register the in-game connect page. Guarded by the runtime type check so the lib
                // assembly is only touched when it's actually loaded (soft dependency holds).
                if (AccessTools.TypeByName("Ryuka.Sulfur.NativeUI.SulfurOptionsApi") != null)
                {
                    UI.CoopConnectPage.Register();
                    Log.Info("[CoopUi] connect page registered (SulfurOptionsApi).");
                }
                else Log.Info("[CoopUi] SulfurOptionsApi not present — connect page unavailable.");

                // Overlay text (downed rescue, run stats, votes) takes the game's font by role, which carries the
                // glyph fallback for every language; a sampled font can be a Latin-only face.
                if (AccessTools.TypeByName("Ryuka.Sulfur.NativeUI.SulfurFonts") != null)
                    UI.NativeFontSampler.RoleFont = UI.NativeUiFonts.OverlayFont;

                // #26: the team-mark multiplier next to the crosshair uses the game's round bold font.
                if (AccessTools.TypeByName("Ryuka.Sulfur.NativeUI.SulfurFonts") != null)
                    Networking.Gameplay.TeamMarks.TeamMarkPresenter.BindCrosshairFont = UI.NativeUiFonts.BindRoundBold;
#endif
            }
            catch (Exception ex)
            {
                Log.Warn($"[CoopUi] failed to wire Native UI Lib surfaces: {ex.Message}");
            }
        }

        private readonly System.Diagnostics.Stopwatch _updateProf = new System.Diagnostics.Stopwatch();
        private void Update()
        {
            // EMP-1b: inline zero-alloc timing of the heavy per-frame ticks, so a slow frame attributes to a
            // specific tick (or to nothing here → the cost is outside Update: LateUpdate patches / render / GC).
            // GU111-2: every tick runs through TickGuard, so one that throws (or cannot even JIT on a new game build)
            // no longer skips the ticks after it in this frame. The order is unchanged.
            _updateProf.Restart();
            TickGuard.Run("ReverseProbeSummary", ReverseProbeSummary.Tick);
            TickGuard.Run("PlayerVisualDiscoveryProbe", PlayerVisualDiscoveryProbe.TryDumpOnce);
            TickGuard.Run("PlayerSpriteAssetScanProbe", PlayerSpriteAssetScanProbe.TryScanOnce);
            long tPre = _updateProf.ElapsedMilliseconds;
            TickGuard.Run("NetGameplayProbeManager", NetGameplayProbeManager.Tick);
            long tGameplay = _updateProf.ElapsedMilliseconds - tPre;
            TickGuard.Run("NetPlayerLifeManager", NetPlayerLifeManager.Tick);
            TickGuard.Run("BossEncounter", Networking.Gameplay.Boss.NetBossEncounterManager.Tick);
            long tBoss = _updateProf.ElapsedMilliseconds - tPre - tGameplay;
            TickGuard.Run("EmperorWormDiagnostics.FrameWatchdog", Networking.Gameplay.Boss.EmperorWormDiagnostics.FrameWatchdogTick); // EMP-1b: catch the ground-slam frame hitch
            TickGuard.Run("BossDynamicSpawnManifest", Networking.Gameplay.Boss.BossDynamicSpawnManifest.TickReleaseStaleGated); // RT3-A safety: release stuck gates
            TickGuard.Run("EndlessBossDiagnostics", Networking.Gameplay.Boss.EndlessBossDiagnostics.Tick); // EM-Boss: observe-only endless boss controller state (host vs client)
            TickGuard.Run("ArenaLockdown", Networking.Gameplay.ArenaLockdownManager.Tick); // LD-2a: host arena lockdown timers
            TickGuard.Run("TeamMarks", Networking.Gameplay.TeamMarks.TeamMarkManager.Tick); // #26: team marks
            TickGuard.Run("AliveNpcList", Networking.Gameplay.NetGameplayProbeManager.TickAliveNpcList); // RM-1: no repeated entries after a level is shown
            TickGuard.Run("CardinalFight", Networking.Gameplay.CardinalFightSyncManager.Tick); // BGC-2: fail open if a blocked cardinal start is never committed
            TickGuard.Run("WorldStateCatchUp", Networking.Gameplay.WorldStateCatchUp.Tick);        // RJ-4: retry catch-up entries whose room was not here yet
            TickGuard.Run("FrozenSolidDiffProbe", Networking.Gameplay.FrozenSolidDiffProbe.Tick);  // ST-3-DIFF: diagnostic only — dump settled ice-corpse state
            TickGuard.Run("RunStatsOverlay", UI.RunStatsOverlay.RunStatsOverlayManager.Tick); // RS-2: Run-end stat cards over the Hub loading screen
            TickGuard.Run("DownedRescueOverlay", UI.DownedRescueOverlay.DownedRescueOverlayManager.Tick); // DR-2: downed/rescue HUD (replaces the old OnGUI prompt)
            TickGuard.Run("VoteOverlay", UI.VoteOverlay.VoteOverlayManager.Tick); // UI-VOTE: session-vote HUD (issue #8 dev-mode gate)
            TickGuard.Run("EndlessCardVoteOverlay", UI.EndlessCardVote.EndlessCardVoteOverlay.Tick); // EM-6b-3a: on-card voter stamps + shared card-vote status hint
            TickGuard.Run("CoopConnection", CoopConnection.Tick);
            TickGuard.Run("ResourceParcels", Networking.Gameplay.ResourceParcels.Tick); // GV-1: re-drop what a taken parcel could not credit (no session needed)
            TickGuard.Run("PadConsumable", Patches.PadConsumablePatches.Tick); // PAD-1: a tap next to a co-op prompt still uses the selected consumable
            TickGuard.Run("PauseControl", Patches.PauseControlPatches.Tick); // 5.7-NP2: seamless un-pause when a session starts with a menu open
#if NATIVE_UI_LIB
            TickGuard.Run("CoopConnectPage", UI.CoopConnectPage.Tick); // UI-3c: drive the connect page's live status/buttons/list handles
#endif
            try
            {
                Networking.Gameplay.Boss.EmperorWormDiagnostics.ReportUpdateProfile(_updateProf.ElapsedMilliseconds, tGameplay, tBoss);
                // TB: attribute the client combat hitch — is a slow frame our Update body (mod code) or outside it (native
                // physics/render), and does it scale with live craw count?
                NetGameplayProbeManager.ClientFrameHitchTick(_updateProf.ElapsedMilliseconds, tGameplay);
            }
            catch (Exception ex) { TickGuard.Report("UpdateProfile", ex); }
        }

        private void FixedUpdate()
        {
            CoopConnection.FixedTick();
        }

        private void OnDestroy()
        {
#if NATIVE_UI_LIB
            try { UI.CoopConnectPage.Unregister(); } catch { /* lib may be gone */ }
#endif
            try { UI.RunStatsOverlay.RunStatsOverlayManager.Shutdown(); } catch { /* never block plugin teardown */ }
            try { UI.DownedRescueOverlay.DownedRescueOverlayManager.Shutdown(); } catch { /* never block plugin teardown */ }
            try { UI.VoteOverlay.VoteOverlayManager.Shutdown(); } catch { /* never block plugin teardown */ }
            CoopConnection.Stop("plugin destroyed");
        }
    }
}
