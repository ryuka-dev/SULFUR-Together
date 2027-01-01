using System;
using System.Collections;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using UnityEngine;

namespace SULFURTogether.Config
{
    /// <summary>
    /// Persists the co-op mod's own player-facing settings — the ones the in-game connect page owns — to a private
    /// JSON file next to the BepInEx <c>.cfg</c>. The file uses a <c>.json</c> extension precisely so Gale's
    /// config editor (which only scans <c>BepInEx/config/*.cfg</c>) never sees it: the result is one storage area
    /// for standard, Gale-editable config (debug/probe toggles, still in the <c>.cfg</c>) and a separate one for our
    /// settings-page data, with no overlap or duplicated UI.
    ///
    /// On first run it migrates any values the user previously had in the old BepInEx keys, then
    /// <see cref="PruneRetiredCfgKeys"/> physically removes those keys from the <c>.cfg</c> so they don't reappear
    /// in Gale (BepInEx otherwise preserves now-unbound keys as "orphaned entries").
    /// </summary>
    public sealed class CoopSettingsStore
    {
        /// <summary>The connection/UI settings, serialized as-is by <see cref="JsonUtility"/> (public fields only).</summary>
        [Serializable]
        public sealed class Data
        {
            public string playerName            = "Player";
            public string hostAddress           = "127.0.0.1";
            public int    hostPort              = 9050;
            public string connectionKey         = "SULFUR_TOGETHER_DEV";
            public bool   requireSameModVersion = true;
            public bool   enableCoopToasts      = true;
            public string lastSteamIdToJoin     = ""; // STEAM-2: last SteamID64 pasted into "Steam ID to join"
            public bool   friendlyFire          = false; // FF-1: host-authoritative session setting; OFF by default
            public bool   sharedEndlessProgress = true;  // EM-4: host-authoritative Endless progression mode; Shared by default
            public bool   endlessXpFirstDamage  = false; // EM-5c: Independent-mode XP goes to first-damager (true) or last-hit killer (false, default)
            public bool   teamMarks             = true;  // #26: team marks (damage bonus on a teammate's target); host-authoritative
            public bool   enemyHealthBoost      = true;  // #26: non-boss enemies get more health in a session; host-authoritative
            public bool   enemyMutationBoost    = false; // #26: twice the level generator's mutation chance; host-authoritative
            public bool   teamMarksHintShown    = false; // #26: this install has shown the first-mark explanation (personal, never synced)
            public int    logDefaultsRevision   = 0;     // LOG-1: which one-time log-default revision this install has had (CoopConfig)
        }

        // BepInEx keys that no longer exist as bound entries: the connection/UI settings that moved into this store,
        // plus the role keys dropped earlier (now runtime-only). Pruned from the .cfg on every load so Gale never
        // shows a stale co-op entry. Keys are unique across our sections, so matching by key name is sufficient.
        private static readonly string[] RetiredCfgKeys =
        {
            "EnableNetworking", "NetworkMode",
            "PlayerName", "HostAddress", "HostPort", "ConnectionKey", "MaxPlayers", "RequireSameModVersion",
            "EnableCoopToasts",
            // Release cleanup — functional Enable* flags hardcoded (Fixed<bool>), removed from the .cfg, batch by batch.
            // Batch 1 (Destructibles):
            "EnableBreakableSync", "EnableGateSync", "EnableTriggerDoorSync",
            // Batch 2 (NetworkRunState + NetworkLevelSeed):
            "EnableRunStateNegotiation", "RunStateBroadcastIntervalSeconds",
            "EnableLevelSeedAuthority", "RequireSameLevelSeedForSceneMatch", "ApplyHostLevelSeedOnManualFollow",
            "HideRemoteVisualWhenLevelSeedMismatch", "SyncHostUsedSetsOnManualFollow",
            // Batch 3 (NetworkVisualProxy):
            "EnableRemotePlayerVisualProxy", "RemotePlayerTransformSendRateHz", "RemotePlayerVisualTimeoutSeconds",
            "RemotePlayerVisualInterpolationSpeed", "RemotePlayerVisualSnapDistance", "EnableRemotePlayerProxyCollision",
            "RemotePlayerCollisionSoft", "RemotePlayerSoftCollisionRadius", "RemotePlayerSoftCollisionPushSpeed",
            // Batch 4 (NetworkEnemy runtime-spawn + NetworkGameplaySyncExperimental enemy-death mirror):
            "EnableRuntimeSpawnSync", "EnableRuntimeSpawnSnapOnBind", "EnableRuntimeSpawnInertUntilBound",
            "EnableDeathSpawnSync", "EnableMinionSpawnSync",
            "EnableHostEnemyDeathEventMirror", "ApplyReceivedEnemyDeathEvents", "EnemyDeathMirrorPositionTolerance",
            "EnemyDeathMirrorUseHorizontalPositionTolerance", "EnableClientEnemyDeathClaim", "ApplyReceivedClientEnemyDeathClaimsOnHost",
            // Batch 5 (NetworkPlayerLifeExperimental downed/revive — keybind + Log kept):
            "EnableCoopPlayerDownedRevive", "PlayerDownedRescueTimeoutSeconds", "PlayerReviveHoldSeconds",
            "PlayerReviveDistance", "PlayerReviveHealthRatio", "PlayerReviveInvulnerabilitySeconds",
            "PlayerDownedHealthFloor", "RequireReviveDistanceValidationOnHost",
            // Batch 6 (PlayerWeapon — weapon sync + remote body/weapon appearance finalized; 5 Log* kept):
            "EnablePlayerWeaponSync", "PlayerWeaponSyncMaxProjectilesPerShot", "EnableRemoteWeaponModel",
            "EnableRemotePlayerSpriteBody", "EnableRemotePlayerNpcBody", "RemotePlayerBodyUnitKeyword",
            "RemoteBodyScale", "RemoteBodyFeetYOffset", "RemoteWeaponScale", "RemoteWeaponHipHeight",
            "RemoteWeaponForward", "RemoteWeaponRight", "RemoteBodyPitchLimit", "RemoteBodyDepthBias",
            "RemoteNameSize", "RemoteNameHeight",
            // Batch 7 (NetworkEnemyIntentExperimental — 2 Log* kept):
            "EnableClientEnemyIntentDrivenMotion", "EnemyIntentCorrectionDistance", "EnemyIntentHardSnapDistance",
            "EnemyIntentReplayMinIntervalSeconds", "EnableHostAuthorizedIntentExecution", "HostAuthorizedIntentWindowSeconds",
            "EnableClientEnemyNativeDamageSuppression", "EnableClientPuppetAimOverride",
            // Batch 8 (NetworkEnemyStateExperimental — 4 Log* kept):
            "EnableHostEnemyStateSnapshotMirror", "EnemyStateSnapshotSendRateHz", "EnemyStateSnapshotMaxEnemiesPerPacket",
            "OnlySendAliveEnemyStateSnapshots", "ApplyReceivedEnemyStateSnapshots", "EnemyStateSnapshotPositionTolerance",
            "EnemyStateSnapshotInterpolationSpeed", "EnemyStateSnapshotPlaybackDurationMultiplier", "EnemyStateSnapshotSnapDistance",
            "EnemyStateSnapshotApplyRotationY", "EnableClientEnemyAiSuppressionExperiment", "SuppressClientEnemyAiWhenStateMirrorEnabled",
            "EnableClientEnemyPuppetMode", "ClientEnemyPuppetStaleReleaseSeconds", "EnableHostEnemyAnimationMirror",
            "ApplyReceivedEnemyAnimationMirror", "EnemyAnimationMirrorCrossFadeSeconds", "EnemyAnimationMirrorNormalizedTimeTolerance",
            "EnemyAnimationMirrorApplyAnimatorStatePlayback", "EnemyAnimationMirrorApplyHostCombatStatePlayback",
            "EnemyAnimationMirrorReplayHostCombatMethods", "EnemyAnimationMirrorApplyCombatAnimatorFallback",
            "EnemyAnimationMirrorHostCombatActionHoldSeconds", "EnableEnemyStateSnapshotDeltaCompression",
            "EnemyStateSnapshotHeartbeatSeconds", "EnemyStateSnapshotPositionDeltaThreshold",
            "EnemyStateSnapshotRotationDeltaThresholdDegrees", "EnemyStateSnapshotAnimationTimeDeltaThreshold",
            // Batch 9 (NetworkEnemyTargetExperimental — 3 Log* kept):
            "EnemyProjectileVisualMirrorEnabled", "EnemyProjectileVisualMirrorUseNativeShootReplay",
            "EnemyProjectileVisualMirrorSpeed", "EnemyProjectileVisualMirrorLifetime", "EnableGenericHostCombatAnimatorStateMirror",
            "EnableHostAuthoritativeEnemyRangedDamage", "EnableSyntheticRangedDamageFallback", "EnemyHostProjectileHitRadius",
            "EnemyHostProjectileVerticalTolerance", "EnemyHostProjectileMaxDistance", "EnemyHostProjectileDamage",
            "EnemyHostProjectileDamageCooldownSeconds", "EnemyDamageDefaultType", "EnableEnemyElementalStatusEffect",
            "EnemyElementalStatusAmount", "EnableHostOnlyEnemyTargetAuthority", "EnemyTargetAuthorityProbeIntervalSeconds",
            "EnableEnemyCombatProbe",
            // Batch 10 (HostDrivenProxy part 1: health sync + hit request + terminal/flash/pending-death — 6 Log* kept):
            "EnableHostEnemyDamageEventSync", "EnableHostEnemyHealthStateSync", "ApplyReceivedHostEnemyHealthState",
            "AllowRosterBoundDeathDespitePositionDrift", "HostDeathSnapBeforeApply", "AllowDeathLateRebind",
            "DisableClientEnemyDeathClaimWhenHostDamageSyncEnabled", "EnableClientHitRequest", "FilterNonPlayerPuppetDamage",
            "MakeClientPuppetsKinematic", "StableWorldRosterBinding", "ReleasePuppetOnHostDeath", "EvictStaleHostBindings",
            "SkipDeadHostIdxRebind", "EnableRetroactiveEnemyBinding", "EnableDestroyedUnitListSweep",
            "ClientHitRequestMaxRangeMeters", "ClientHitRequestRateLimitSeconds", "EnableClientTerminalDeadLatch",
            "EnableClientHitFlash", "ClientHitFlashDurationSeconds", "EnableClientPendingDeadState",
            "EnableClientDeathVisualFallback", "ClientDeathVisualFallbackDelaySeconds", "EnableClientHitVisual",
            // Batch 11 (HostDrivenProxy part 2: proxy/attack-phase/interest/target-proxy/coalescing + DisablePauseInMultiplayer):
            "EnableHostDrivenEnemyProxy", "SuppressAllClientPuppetDamage", "LogClientPuppetDamageSuppression", "EnableHostAttackPhaseEvents",
            "EnableClientAttackPhaseAnimatorDrive", "ClientAttackPhaseCrossFadeSeconds", "EnableHostProjectileVisualSpawnEvent",
            "IncludeRemotePlayersInInterest", "EnableRemotePlayerTargetProxy", "RemotePlayerTargetProxySetIsPlayer",
            "RemotePlayerTargetProxyForceAggro", "RemotePlayerTargetProxyAggroRange", "RemotePlayerTargetProxyOnlyWhenCloser",
            "RemotePlayerTargetProxyHitboxLayer", "RemotePlayerTargetProxyBodyBlocker", "RemoveTargetProxyWhenPeerDowned",
            "HideDownedLocalPlayerFromEnemies", "ApplyHostPlayerDamageViaReceiveDamage", "EnableEnemyInterestManagement",
            "FullRateForEngagedEnemies", "ClientEngagedEnemyFullRateSeconds", "ThrottleOnlyWithKnownRemotePositions",
            "SendAllEnemySnapshotsToClients", "DisablePauseInMultiplayer", "EnemyNearCombatDistance", "EnemyFarDistance",
            "EnemyFarSnapshotHz", "EnableCombatEventCoalescing", "EnemyToClientDamageCoalesceSeconds",
            "EnemyDamageEventMinIntervalSeconds", "AttackPhaseEventMinIntervalSeconds",
            // Batch 12-15 (NetworkSceneAuthority / LevelManifest / WorldItems / PlayerRegistry / NetworkBoss / Debug):
            "EnableHostSceneAuthority", "EnableHostSceneRequestProtocol", "AutoSendHostSceneRequestOnDrift",
            "HostSceneRequestIntervalSeconds", "EnableManualClientSceneFollow", "ManualClientSceneFollowRequiresHostRequest",
            "ClientWaitHostGenerationInputBeforeFirstLoad", "ClientLoadGateTimeoutSeconds", "ClientLoadGateAllowFallbackAfterTimeout",
            "ClientLoadGateRequestIntervalSeconds", "ClientGateDeathRespawnUntilHostHub", "ClientGateDeathRespawnTimeoutSeconds",
            "EnableClientTransitionRelay", "AllowClientInitiatedLevelLoad", "ClientInitiatedLoadTimeoutSeconds",
            "EnableClientReloadInPlaceRelay", "EnableAutoFollowHostSceneRequest", "EnableLoadBarrier",
            "LoadBarrierTimeoutSeconds", "LoadBarrierBlockHostAdvance", "LoadBarrierLogOnlyMode",
            "EnableHostLevelManifest", "QuarantineClientOnlyManifestEnemies",
            "EnableWorldItemDropSync",
            "EnableMultiPlayerNpcActivation", "MultiPlayerNpcActivationDistance", "MultiPlayerNpcActivationsPerFrame",
            "EnableRemotePlayerInPlayersList", "EnableGhostPlayerHitbox", "SuppressGhostsWhileLoading",
            "EnableBossEncounterSync", "BossEncounterClientBlockLocalStart", "BossContinuationGraceSeconds",
            "EnableBossLifecycleProbe", "RemoveBossDialogInteractableOnStart", "EnableFaithfulBossIntro",
            "GateBossFightOnDialogClose", "DeferBossIntroArm", "EnableBossRoomMembership", "GateBossDialogToInRoom",
            "ExcludeOutOfRoomPlayersFromBossAttacks", "EnableBossDynamicSpawnManifest", "EnableCousinArmSync",
            "EnableBossDamageAuthority", "EnableBossClientPresentation", "EnableBossDiscreteEventAuthority",
            "EnableLuciaEyeAuthority", "EnableLuciaDeathAuthority", "EnableWitchPhaseDamageAuthority",
            "EnableWitchPhaseAuthority", "EnableWitchPhase2Manifest", "EnableWitchDeathFix",
            "EnableArenaLockdown", "EnableArenaGracePeriod", "LogAiTargetingReverseDump",
            // Dead diagnostic logs whose gated feature is retired (feature hardcoded OFF → log never fired):
            "LogSuppressedClientEnemyAi", "LogHostProjectileVisualSpawn", "LogRemotePlayerTargetProxy",
            // EnableDamageProbe split: the functional Unit.ReceiveDamage patch is now always-on
            // (ApplyDamageForwardPatches), the log became LogUnitReceiveDamage. The old conflated key is retired.
            "EnableDamageProbe",
            // EMP-2: the client Emperor worm-freeze is gameplay (always-on for the client), not a config toggle.
            // The old default-off scaffold key is retired.
            "EnableEmperorClientWormSuppression",
            // LK-2: the link keys and the join policy. A player is in the host's world or out of it, and joining and
            // leaving are done on the connect page and by the main menu.
            "ManualClientSceneFollowKey", "ClientUnlinkKey", "HostLinkToggleKey", "ClientLinkedByDefault", "ClientJoinMode",
            "HostLinkedByDefault",
            // PG-1: probe switches that gated whole patch groups with functional co-op code in them (load gate,
            // transition guards, downed system, client enemy puppets, seed report, generation finalize). Hardcoded on.
            "EnableReverseProbe", "EnablePlayerProbe", "EnableUnitProbe", "EnableNpcProbe", "EnableLevelProbe",
            "EnableLevelGenTrace",
            // PG-1b: the gameplay entity probe switch gates enemy snapshots, roster, manifest and hit settlement.
            "EnableGameplayEntityProbe", "RequireStableSceneAndSeedForGameplayProbe",
        };

        private readonly string _jsonPath;

        public Data Values { get; private set; } = new Data();

        public CoopSettingsStore(ConfigFile cfg)
        {
            _jsonPath = DeriveJsonPath(cfg.ConfigFilePath);

            if (!TryLoadJson())
            {
                // First run on a version that has this store: pull whatever the user had in the old .cfg keys so
                // their name / host / key aren't reset to defaults, then write our file.
                MigrateFromCfg(cfg);
                Save();
            }
        }

        private static string DeriveJsonPath(string cfgFilePath)
        {
            string dir = Path.GetDirectoryName(cfgFilePath) ?? ".";
            return Path.Combine(dir, ModInfo.GUID + ".coop.json");
        }

        private bool TryLoadJson()
        {
            try
            {
                if (!File.Exists(_jsonPath)) return false;
                var loaded = JsonUtility.FromJson<Data>(File.ReadAllText(_jsonPath));
                if (loaded != null) Values = loaded;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log?.Warn($"[CoopSettings] load failed ({e.GetType().Name}), using defaults: {e.Message}");
                return false;
            }
        }

        public void Save()
        {
            try { File.WriteAllText(_jsonPath, JsonUtility.ToJson(Values, prettyPrint: true)); }
            catch (Exception e) { Plugin.Log?.Warn($"[CoopSettings] save failed: {e.Message}"); }
        }

        // ----- Migration / cleanup of the old BepInEx keys ----------------------------------------------------

        private void MigrateFromCfg(ConfigFile cfg)
        {
            var orphans = GetOrphans(cfg);
            if (orphans == null) return;

            if (TryGetOrphan(orphans, "PlayerName", out var s))            Values.playerName    = s;
            if (TryGetOrphan(orphans, "HostAddress", out s))              Values.hostAddress   = s;
            if (TryGetOrphan(orphans, "HostPort", out s) && int.TryParse(s, out var port)) Values.hostPort = port;
            if (TryGetOrphan(orphans, "ConnectionKey", out s))            Values.connectionKey = s;
            if (TryGetOrphan(orphans, "RequireSameModVersion", out s) && bool.TryParse(s, out var rq)) Values.requireSameModVersion = rq;
            if (TryGetOrphan(orphans, "EnableCoopToasts", out s) && bool.TryParse(s, out var ct))      Values.enableCoopToasts = ct;
        }

        /// <summary>Physically delete the retired co-op keys from the <c>.cfg</c> (BepInEx keeps unbound keys as
        /// "orphaned entries" and writes them back otherwise). Call once after all binds. No-op when nothing matches.</summary>
        public static int PruneRetiredCfgKeys(ConfigFile cfg)
        {
            try
            {
                var orphans = GetOrphans(cfg);
                if (orphans == null) return 0;

                var toRemove = new System.Collections.Generic.List<object>();
                foreach (DictionaryEntry e in orphans)
                {
                    if (Array.IndexOf(RetiredCfgKeys, KeyOf(e.Key)) >= 0)
                        toRemove.Add(e.Key);
                }
                if (toRemove.Count == 0) return 0;

                foreach (var k in toRemove) orphans.Remove(k);
                cfg.Save(); // rewrite the .cfg without the pruned keys
                return toRemove.Count; // logged by Plugin once its logger exists
            }
            catch (Exception e)
            {
                Plugin.Log?.Warn($"[CoopSettings] prune failed: {e.Message}");
                return 0;
            }
        }

        private static IDictionary GetOrphans(ConfigFile cfg)
        {
            var pi = typeof(ConfigFile).GetProperty("OrphanedEntries",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            return pi?.GetValue(cfg) as IDictionary;
        }

        private static bool TryGetOrphan(IDictionary orphans, string key, out string value)
        {
            foreach (DictionaryEntry e in orphans)
            {
                if (string.Equals(KeyOf(e.Key), key, StringComparison.Ordinal))
                {
                    value = e.Value as string ?? "";
                    return !string.IsNullOrEmpty(value);
                }
            }
            value = null;
            return false;
        }

        /// <summary>Read <c>ConfigDefinition.Key</c> off a boxed definition without a hard type reference.</summary>
        private static string KeyOf(object configDefinition)
            => configDefinition?.GetType().GetProperty("Key")?.GetValue(configDefinition) as string ?? "";
    }
}
