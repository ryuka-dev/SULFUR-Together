using System;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using SULFURTogether.Networking;
using SULFURTogether.Networking.Gameplay;
using UnityEngine;

namespace SULFURTogether.Patches
{
    /// <summary>
    /// HR-13 hooks for <see cref="SummonSyncManager"/> (Cryo Snakes, Teslacold):
    /// <list type="bullet">
    /// <item>the spawners' own spawn step (<c>CryoSnakesSpawner.SpawnSnake</c>, <c>TeslacoldSpawner.SpawnTeslacold</c>):
    /// on a linked client, the local player's summon is asked of the host instead, and the spawner's burst plays as it
    /// would on a spawn;</item>
    /// <item>the summons' init (<c>InitiateSnake</c>, <c>InitiateTeslacold</c>), the one place the shooter and the
    /// shot's values are known: the host sends the summon to the clients with those values and remembers whose it
    /// is;</item>
    /// <item>on a client's mirror (<see cref="SummonSyncManager.ApplyClientSummonPresentation"/>), the summon's own death
    /// (<c>CryoSnakes.Die</c>, <c>Teslacold.Die</c>) is the host's: it runs only when the host's summon is gone
    /// (<see cref="SummonSyncManager.TryPlayMirrorDeath"/>), and the explosion it queues
    /// (<c>ExplosionManager.QueueExplosion</c>) does no damage. This end's player's shot on a mirrored Teslacold
    /// (<c>Teslacold.ReceiveAttack</c>, which sets one off) asks the host to set off its own.</item>
    /// </list>
    /// </summary>
    internal static class SummonOwnerPatches
    {
        // The spawners' ParticleSystem; this assembly does not reference its module, so it is driven by reflection.
        private static System.Reflection.FieldInfo? _snakeParticles, _teslaParticles;
        private static System.Reflection.MethodInfo? _particlesClear, _particlesPlay;

        public static void Apply(Harmony harmony)
        {
            int ok = 0;
            var init = new[] { typeof(Unit), typeof(float), typeof(float), typeof(float) };
            ok += Patch(harmony, typeof(CryoSnakes), "InitiateSnake", init, postfix: nameof(Initiate_Post));
            ok += Patch(harmony, typeof(Teslacold), "InitiateTeslacold", init, postfix: nameof(Initiate_Post));
            ok += Patch(harmony, typeof(CryoSnakesSpawner), "SpawnSnake",
                        new[] { typeof(Unit), typeof(Vector3), typeof(float), typeof(float), typeof(float) }, prefix: nameof(SpawnSnake_Pre));
            ok += Patch(harmony, typeof(TeslacoldSpawner), "SpawnTeslacold",
                        new[] { typeof(Unit), typeof(Vector3), typeof(Vector3), typeof(float), typeof(float), typeof(float) }, prefix: nameof(SpawnTeslacold_Pre));
            ok += Patch(harmony, typeof(Teslacold), "ReceiveAttack", null, prefix: nameof(TeslaReceiveAttack_Pre));
            ok += Patch(harmony, typeof(CryoSnakes), "Die", Type.EmptyTypes, prefix: nameof(MirrorDie_Pre), finalizer: nameof(MirrorDie_Fin));
            ok += Patch(harmony, typeof(Teslacold), "Die", Type.EmptyTypes, prefix: nameof(MirrorDie_Pre), finalizer: nameof(MirrorDie_Fin));
            ok += Patch(harmony, typeof(Teslacold), "OnEnable", Type.EmptyTypes, prefix: nameof(TeslaOnEnable_Pre));
            ok += Patch(harmony, typeof(ExplosionManager), "QueueExplosion",
                        new[] { typeof(ExplosionManager.Data), typeof(Unit), typeof(PerfectRandom.Sulfur.Core.Weapons.Weapon) }, prefix: nameof(QueueExplosion_Pre));
            _snakeParticles = AccessTools.Field(typeof(CryoSnakesSpawner), "particles");
            _teslaParticles = AccessTools.Field(typeof(TeslacoldSpawner), "particles");
            var particleType = _snakeParticles?.FieldType;
            _particlesClear = particleType != null ? AccessTools.Method(particleType, "Clear", Type.EmptyTypes) : null;
            _particlesPlay = particleType != null ? AccessTools.Method(particleType, "Play", Type.EmptyTypes) : null;
            if (_snakeParticles == null || _teslaParticles == null || _particlesClear == null || _particlesPlay == null)
                Plugin.Log.Warn("[Summons] spawner particles not found; a summon asked of the host plays no burst where it lands");
            Plugin.Log.Info($"[Summons] Patched {ok}/9 summon methods (a player's Cryo Snakes and Teslacold are the host's).");
        }

        private static int Patch(Harmony harmony, Type type, string method, Type[]? args, string? prefix = null, string? postfix = null,
                                 string? finalizer = null)
        {
            try
            {
                var m = args != null ? AccessTools.Method(type, method, args) : AccessTools.Method(type, method);
                if (m == null) { Plugin.Log.Warn($"[Summons] {type.Name}.{method} not found — that summon stays on the end that cast it"); return 0; }
                harmony.Patch(m,
                    prefix: prefix != null ? new HarmonyMethod(typeof(SummonOwnerPatches), prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(typeof(SummonOwnerPatches), postfix) : null,
                    finalizer: finalizer != null ? new HarmonyMethod(typeof(SummonOwnerPatches), finalizer) : null);
                return 1;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[Summons] {type.Name}.{method} hook failed: {ex.GetType().Name}: {ex.Message}");
                return 0;
            }
        }

        private static void Initiate_Post(Component __instance, Unit shootingOwner, float extraDamage, float scale, float weaponScaledRPM)
        {
            try { SummonSyncManager.OnInitiated(__instance, shootingOwner, extraDamage, scale, weaponScaledRPM); }
            catch (Exception ex) { NetLogger.Warn($"[Summons] record failed: {ex.Message}"); }
        }

        private static bool SpawnSnake_Pre(CryoSnakesSpawner __instance, Unit owner, Vector3 spawnPosition, float totalDamage, float scale, float weaponScaledRPM)
        {
            if (!SummonSyncManager.TryRouteClientSummon(SummonSyncManager.KindCryoSnakes, owner, spawnPosition, Vector3.up, totalDamage, scale, weaponScaledRPM))
                return true;
            PlayBurst(__instance, spawnPosition, _snakeParticles);
            return false;
        }

        private static bool SpawnTeslacold_Pre(TeslacoldSpawner __instance, Unit owner, Vector3 spawnPosition, Vector3 hitNormal, float totalDamage, float scale, float weaponScaledRPM)
        {
            if (!SummonSyncManager.TryRouteClientSummon(SummonSyncManager.KindTeslacold, owner, spawnPosition, hitNormal, totalDamage, scale, weaponScaledRPM))
                return true;
            PlayBurst(__instance, spawnPosition, _teslaParticles);
            return false;
        }

        // What the spawner does once its unit is there; the pooled spawner is then left to its pool, as on a spawn.
        private static void PlayBurst(Component spawner, Vector3 position, System.Reflection.FieldInfo? particlesField)
        {
            try
            {
                spawner.transform.position = position;
                object? particles = particlesField?.GetValue(spawner);
                if (particles == null || _particlesClear == null || _particlesPlay == null) return;
                _particlesClear.Invoke(particles, null);
                _particlesPlay.Invoke(particles, null);
            }
            catch { }
        }

        // Depth of mirror deaths running now (Die is synchronous and queues its explosion inside).
        private static int _mirrorDeaths;

        private static bool MirrorDie_Pre(Component __instance, out bool __state)
        {
            __state = false;
            if (!SummonSyncManager.IsClientMirror(__instance)) return true;
            if (!SummonSyncManager.IsDyingMirror(__instance)) return false;
            __state = true;
            _mirrorDeaths++;
            return true;
        }

        private static Exception? MirrorDie_Fin(Exception? __exception, bool __state)
        {
            if (__state && _mirrorDeaths > 0) _mirrorDeaths--;
            return __exception;
        }

        // Every QueueExplosion overload ends here. A mirror's death explosion shows (its effect, the ice it leaves, its
        // sound) without damage: the host's summon did the damage with its own. GU111-5: since game 1.1 a Teslacold's
        // explosion is owned by its shooter (on a mirror, this end's own player), no longer by the Teslacold, so the
        // explosion is recognised by the mirror death it is queued from; a Cryo Snake's still names the snake.
        private static void QueueExplosion_Pre(ref ExplosionManager.Data data, Unit owner)
        {
            if (_mirrorDeaths > 0 || SummonSyncManager.IsClientMirror(owner)) data.muteDamage = true;
        }

        // The game keeps at most electricMaxTeslasActive Teslacolds: OnEnable adds the new one and calls Die on the oldest
        // while there are too many. Die never takes one off the list (its OnDisable does, a frame later), and a client's
        // mirror skips Die altogether, so with the host's removal a moment behind, a client past the cap looped there
        // forever. In a session the oldest is taken off the list before it dies, so the loop always ends; a mirror taken
        // off is not killed here, the host's own cap removes its summon and that removal follows.
        private static bool TeslaOnEnable_Pre(Teslacold __instance)
        {
            if (NetConfig.GetMode() == NetMode.Off) return true;
            var living = Teslacold.livingTeslacolds;
            living.Add(__instance);
            while (living.Count > Teslacold.electricMaxTeslasActive)
            {
                Teslacold oldest = living[0];
                living.RemoveAt(0);
                if (oldest != null && !SummonSyncManager.IsClientMirror(oldest)) SummonSyncManager.KillTeslacold(oldest);
            }
            return false;
        }

        // A mirror is set off by the host: this end's player's hit asks the host to (as a hit on the host's would).
        private static bool TeslaReceiveAttack_Pre(Teslacold __instance, float damage, DamageSourceData sourceData, ref bool __result)
        {
            if (!SummonSyncManager.IsClientMirror(__instance)) return true;
            __result = SummonSyncManager.TryRouteSetOffTeslacold(__instance, sourceData, damage);
            return false;
        }
    }
}
