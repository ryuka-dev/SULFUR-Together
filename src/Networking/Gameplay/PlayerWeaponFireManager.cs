using System;
using UnityEngine;
using Unity.Mathematics;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Weapons;
using PerfectRandom.Sulfur.Core.Utilities;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// Phase 5.6-WS player weapon bullet sync.
    /// <para>Capture (firing peer): on every <c>Weapon.Shoot()</c> by the LOCAL player, read the computed projectile
    /// template (<c>equipmentManager.lastFiredProjectile.ray</c>) + barrage count/spread/aim and broadcast one event.</para>
    /// <para>Replay (receiving peer): rebuild the barrage through the game's real <c>ProjectileSystem.StartProjectile</c>
    /// with damage stripped (empty <c>damageComps</c> + <c>explicitDamage = 0</c> → zero damage, verified safe via
    /// <c>ProjectileUtilities.ProcessUnitHit</c>). VISUAL ONLY — damage stays host-authoritative.</para>
    /// </summary>
    internal static class PlayerWeaponFireManager
    {
        // Non-zero sentinel owner id (StartProjectile rejects ownerInstID == 0). No real collider has this id, so the
        // replayed bullet never self-excludes a real hitbox; it is harmless because no damage is ever applied anyway.
        private const int VisualOwnerInstId = unchecked((int)0x5710B017);

        private static int _captureSeq;

        // ----------------------------------------------------------------- capture (firing peer)

        /// <summary>Is this the local player's ranged gun, in a session with weapon sync on? The gate of the capture and
        /// of <see cref="ShotBarrelRecorder"/>, so the two cannot disagree about a pull.</summary>
        internal static bool IsLocalPlayerGun(Weapon weapon)
        {
            if (!Plugin.Cfg.EnablePlayerWeaponSync.Value) return false;
            if (!NetGameplaySyncBridge.IsSessionActive) return false; // skip all work in solo play
            if (weapon == null) return false;
            Unit owner = weapon.SourceUnit;
            if (owner == null || !owner.isPlayer || !NetPlayerLifeManager.IsLocalPlayerUnit(owner)) return false;
            WeaponSO def = weapon.weaponDefinition;
            return def != null && !def.IsMelee;
        }

        /// <summary>Weapon.Shoot postfix. <paramref name="shotSounds"/> are the sounds vanilla played during that Shoot
        /// (WS-SND-1), <paramref name="barrels"/> the muzzles its projectiles left from (GU111-11). One message per trigger
        /// pull, sent when it carries bullets, sounds, or both.</summary>
        public static void CaptureLocalFire(Weapon weapon, NetShotSound[] shotSounds, ShotBarrels barrels)
        {
            try
            {
                if (!IsLocalPlayerGun(weapon)) return;
                WeaponSO def = weapon.weaponDefinition;

                ItemStats stats = weapon.ItemStats;
                if (stats == null) return;

                NetPlayerWeaponFire? msg = TryBuildBarrage(weapon, stats, barrels);
                bool hasSounds = shotSounds != null && shotSounds.Length > 0;
                if (msg == null)
                {
                    if (!hasSounds) return;
                    msg = new NetPlayerWeaponFire { Sequence = ++_captureSeq }; // sound only: Count stays 0
                }
                if (hasSounds) msg.ShotSounds = shotSounds!;

                NetGameplaySyncBridge.ReportLocalPlayerWeaponFire(msg);

                if (Plugin.Cfg.LogPlayerWeaponSync.Value)
                    NetLogger.Info($"[PlayerWeaponFire] capture weapon={def.name} count={msg.Count} dispatched={(barrels.Recorded ? barrels.Dispatched.ToString() : "?")}{(barrels.Trailing > 0 ? $" trailing={barrels.Trailing}" : "")} spray={msg.IsSpray} homing={msg.Homing} raygun={msg.IsRaygun} type={(ProjectileTypes)msg.ProjectileType} cal={(CaliberTypes)msg.Caliber} speed={msg.Speed:F1} spread={msg.Spread:F3} sounds={msg.ShotSounds.Length}{(msg.Count > 0 ? $" barrels={1 + msg.BarrelRuns.Length} origins={DescribeOrigins(msg)}" : "")}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[PlayerWeaponFire] capture failed: {ex.Message}");
            }
        }

        /// <summary>WS-SND-3: the sounds a weapon animation played on the local player's weapon (a melee swing through
        /// Weapon.ShootSound, a throw or reload step through Weapon.PlayMiscClip), sent on their own.</summary>
        public static void CaptureLocalSounds(Weapon weapon, NetShotSound[] sounds)
        {
            try
            {
                if (sounds == null || sounds.Length == 0) return; // the window only records for the local player's weapon
                if (!Plugin.Cfg.EnablePlayerWeaponSync.Value || !NetGameplaySyncBridge.IsSessionActive || weapon == null) return;

                var msg = new NetPlayerWeaponFire { Sequence = ++_captureSeq, ShotSounds = sounds };
                NetGameplaySyncBridge.ReportLocalPlayerWeaponFire(msg);
                if (Plugin.Cfg.LogPlayerWeaponSync.Value)
                    NetLogger.Info($"[PlayerWeaponFire] capture sounds weapon={weapon.weaponDefinition?.name} slots=[{string.Join(",", Array.ConvertAll(sounds, x => x.Slot + (x.Slot == ShotSoundSlot.WeaponHandlingReload ? "#" + x.Index : "")))}]");
            }
            catch (Exception ex) { NetLogger.Warn($"[PlayerWeaponFire] sound capture failed: {ex.Message}"); }
        }

        /// <summary>WS-SND-2: the local player's beam loop started or stopped (Start/StopBeamLoopSound postfix).</summary>
        public static void CaptureLocalBeamLoop(Weapon weapon, bool wasPlaying)
        {
            try
            {
                if (!Plugin.Cfg.EnablePlayerWeaponSync.Value || !NetGameplaySyncBridge.IsSessionActive || weapon == null) return;
                Unit owner = weapon.SourceUnit;
                if (owner == null || !owner.isPlayer || !NetPlayerLifeManager.IsLocalPlayerUnit(owner)) return;
                if (!RemoteShotSound.TryReadBeamLoopTransition(weapon, wasPlaying, out byte transition, out int effectId)) return;

                var msg = new NetPlayerWeaponFire { Sequence = ++_captureSeq, BeamLoop = transition, BeamLoopEffect = effectId };
                NetGameplaySyncBridge.ReportLocalPlayerWeaponFire(msg);
                if (Plugin.Cfg.LogPlayerWeaponSync.Value)
                    NetLogger.Info(transition == RemoteShotSound.BeamLoopStart
                        ? $"[PlayerWeaponFire] capture beam loop start weapon={weapon.weaponDefinition?.name} effect={(ProjectileEffect)effectId}"
                        : $"[PlayerWeaponFire] capture beam loop stop weapon={weapon.weaponDefinition?.name}");
            }
            catch (Exception ex) { NetLogger.Warn($"[PlayerWeaponFire] beam loop capture failed: {ex.Message}"); }
        }

        /// <summary>The barrage of this trigger pull, or null when it dispatched no bullets.</summary>
        private static NetPlayerWeaponFire? TryBuildBarrage(Weapon weapon, ItemStats stats, ShotBarrels barrels)
        {
            // Did this pull fire? The recorder counted its dispatches; without it, lastFiredProjectile below is the only
            // sign (it keeps the previous pull's projectile, so a pull that fired nothing can resend that one).
            if (barrels.Recorded && barrels.Dispatched <= 0) return null;

            // The projectiles this pull fired: Weapon.Shoot sets lastAmountShotProjectiles to the exact number it
            // dispatches (rounds × pellets, less snowman heads, 0 with EnchantmentRemoveBullets; a consumed extra round
            // is not fired). A spray dispatches seven times that, the rest in later frames. A charged Wyatt adds its
            // trailing rounds, one dispatch each (GU111-12).
            bool isSpray = stats.GetAttribute(ItemAttributes.ProjectileMoveAsSpray) > 0f;
            int count = weapon.lastAmountShotProjectiles;
            if (isSpray) count *= 7; // mirrors Weapon.Shoot's SprayProjectiles(num13 * 7)
            if (barrels.Recorded && barrels.Trailing > 0)
            {
                if (barrels.Dispatched == barrels.Trailing) count = 0; // Shoot itself fired nothing; its count is stale
                count += barrels.Trailing;
            }
            if (count <= 0) return null;

            EquipmentManager em = weapon.equipmentManager;
            if (em == null) return null;

            FullProjectileDescription last = em.lastFiredProjectile;
            ProjectileRay ray = last.ray;
            if (!ray.IsValid()) return null; // no projectile was ever dispatched

            // The first projectile's muzzle, and the later muzzles of a multi-barrel pull (GU111-11). Without the
            // recorder, the muzzle of the last dispatch.
            Vector3 origin = barrels.Recorded ? barrels.First : ToVector3(ray.barrelPosition);
            Vector3 aim = weapon.AimAtPosition;

            float speed = math.length(ray.velocity);
            if (speed < 0.01f) speed = weapon.bulletSpeed;

            var msg = new NetPlayerWeaponFire
            {
                Sequence = ++_captureSeq,
                Origin   = origin,
                AimPoint = aim,
                Count    = count,
                Speed    = speed,
                Spread   = weapon.computedSpread,
                IsSpray  = isSpray,
                Homing   = stats.GetAttribute(ItemAttributes.Homing) > 0f,
                IsRaygun = last.isRaygun,

                ProjectileType = (int)ray.type,
                Caliber        = (int)last.data.caliber,
                Effect         = (int)ray.effect,
                VfxAsset       = (int)ray.vfxAsset,
                DamageType     = (int)last.data.damageType,

                ColorR = ray.color.x, ColorG = ray.color.y, ColorB = ray.color.z,
                CoreColorR = ray.coreColor.x, CoreColorG = ray.coreColor.y, CoreColorB = ray.coreColor.z,

                InnerWidth = ray.innerWidth, OuterWidth = ray.outerWidth, Radius = ray.radius,

                Mass = ray.mass, Drag = ray.drag,
                GravityX = ray.gravity.x, GravityY = ray.gravity.y, GravityZ = ray.gravity.z,

                TimeScale = ray.timeScale, LifeTime = ray.lifeTime,
                BehaviourTimeout = ray.behaviourTimeout, BarrelLengthOffset = ray.barrelLengthOffset,

                BounceHits = ray.bounceHits, Bounciness = ray.bounciness,
                PenetrationBehavior = (int)ray.penetrationBehavior,
                PenetrationsLeft = ray.penetrationsLeft,
                PenetrationDamageMultiplier = ray.penetrationDamageMultiplier,

                DrawDefaultBullet = ray.drawDefaultBullet,
                DrawLaserBeam     = ray.drawLaserBeam,
                IsRocket          = ray.isRocket,
                HasCustomColors   = ray.hasCustomColors,
                HasCustomTrail    = ray.hasCustomTrail,
                CreateBulletHoles = ray.createBulletHoles,
                StickToGeometry   = ray.stickToGeometry,
                PlayImpactSounds  = ray.playImpactSounds,

                BarrelRuns = RunsWithin(barrels.Extra, count),
            };

            return msg;
        }

        // ----------------------------------------------------------------- replay (receiving peer)

        public static void Replay(NetPlayerWeaponFire m)
        {
            try
            {
                if (!Plugin.Cfg.EnablePlayerWeaponSync.Value) return;
                if (m == null) return;

                PlayShotSounds(m);
                if (m.BeamLoop != RemoteShotSound.BeamLoopNone)
                    RemoteShotSound.ApplyBeamLoop(m.PeerId, m.BeamLoop, m.BeamLoopEffect, FindShooterTransform(m.PeerId));
                if (m.Count <= 0) return; // sound-only message (shot sounds or a beam loop change)

                ProjectileSystem projSys = ProjectileSystem.Instance;
                if (projSys == null) return;

                int maxCount = Plugin.Cfg.PlayerWeaponSyncMaxProjectilesPerShot.Value;
                if (maxCount < 1) maxCount = 1;
                int count = Mathf.Min(m.Count, maxCount);

                Vector3 origin = m.Origin;
                Vector3 central = CentralFrom(m.AimPoint, origin);

                Npc homingTarget = m.Homing ? FindHomingTarget(origin, central) : null;
                RailgunSystem railgun = m.IsRaygun ? RailgunSystem.Instance : null;

                // GU111-11: a multi-barrel pull switches muzzle at each run's first projectile; every barrel aims at the
                // same point (vanilla turns each barrel to it before dispatching).
                NetBarrelRun[] runs = m.BarrelRuns ?? Array.Empty<NetBarrelRun>();
                int nextRun = 0;

                int spawned = 0;
                for (int i = 0; i < count; i++)
                {
                    while (nextRun < runs.Length && i >= runs[nextRun].FirstProjectile)
                    {
                        origin = runs[nextRun++].Origin;
                        central = CentralFrom(m.AimPoint, origin);
                    }

                    Vector3 dir = (m.Spread > 0f)
                        ? Helpers.GetRandomDirectionInCone(m.Spread, central)
                        : central;

                    float speed = m.Speed;
                    if (m.IsSpray) speed *= UnityEngine.Random.Range(0.7f, 1.3f);

                    ProjectileRay ray = BuildRay(m, origin, dir, speed, homingTarget);
                    ProjectileData data = BuildData(m, homingTarget);

                    // 0.19 added (BeamgunBeamCache beamCache, int beamIndex). Vanilla Weapon.Shoot passes
                    // `isBeamgun ? beamCache : null` and only ever touches beamIndex when ray.isBeam is set; a null
                    // cache takes FireRailgun's RailgunVFX.PushBeam branch, which is exactly the pre-0.19 path. We
                    // replay a peer's shot, own no beamgun cache and never set ray.isBeam, so null/0 is the faithful
                    // port. Beamgun beams consequently still mirror as railgun beams (unchanged from 0.18.5).
                    if (railgun != null) railgun.FireRailgun(ray, data, null, 0);
                    else projSys.StartProjectile(ray, data, null);
                    spawned++;
                }

                if (Plugin.Cfg.LogPlayerWeaponSync.Value)
                    NetLogger.Info($"[PlayerWeaponFire] replay peer={m.PeerId} spawned={spawned}/{m.Count} type={(ProjectileTypes)m.ProjectileType} raygun={m.IsRaygun} homing={(ResolveHomingAnchor(homingTarget) != null)} barrels={1 + runs.Length} origins={DescribeOrigins(m)}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[PlayerWeaponFire] replay failed: {ex.Message}");
            }
        }

        /// <summary>WS-SND-1: play the shooter's shot sounds at their visual proxy. A shooter this end does not show
        /// (other level, stale, hidden) is not heard either.</summary>
        private static void PlayShotSounds(NetPlayerWeaponFire m)
        {
            if (m.ShotSounds == null || m.ShotSounds.Length == 0) return;
            Transform? at = FindShooterTransform(m.PeerId);
            if (at == null) return;
            int played = RemoteShotSound.Play(m.ShotSounds, at);
            if (m.Count <= 0 && Plugin.Cfg.LogPlayerWeaponSync.Value)
                NetLogger.Info($"[PlayerWeaponFire] replay sounds peer={m.PeerId} played={played}/{m.ShotSounds.Length} slots=[{string.Join(",", Array.ConvertAll(m.ShotSounds, x => x.Slot.ToString()))}]");
        }

        private static Transform? FindShooterTransform(string peerId)
        {
            if (string.IsNullOrEmpty(peerId)) return null;
            Transform? at = null;
            NetGameplaySyncBridge.ForEachRemotePlayerTransform((id, t) =>
            {
                if (at == null && string.Equals(id, peerId, StringComparison.Ordinal)) at = t;
            });
            return at;
        }

        /// <summary>TB-AOE (Terrorbaum sky spikes): fire ONE zero-damage visual projectile on this end through the real
        /// ProjectileSystem — a straight shot with an explicit velocity, minimal identity (type/caliber/effect/vfx for
        /// the visuals, damageType for impact fx). Same safety as the WS replay: empty damageComps + explicitDamage 0.</summary>
        internal static bool FireVisualStraight(Vector3 origin, Vector3 velocity, int projectileType, int caliber, int effect, int vfxAsset, int damageType)
        {
            try
            {
                ProjectileSystem projSys = ProjectileSystem.Instance;
                if (projSys == null) return false;

                float3 o = new float3(origin.x, origin.y, origin.z);
                ProjectileRay ray = new ProjectileRay(o, (ProjectileTypes)projectileType);
                ray.velocity  = new float3(velocity.x, velocity.y, velocity.z);
                ray.radius    = 0.05f;
                ray.timeScale = 1f;
                ray.lifeTime  = 20f;
                ray.effect    = (ProjectileEffect)effect;
                ray.vfxAsset  = (VFX_Persistent)vfxAsset;
                ray.drawDefaultBullet = true;
                ray.playImpactSounds  = true;
                ray.createBulletHoles = true;
                ray.shotOrLastBounceFrom = o;
                ray.barrelPosition       = o;
                ray.startTime   = Time.time;
                ray.ownerInstID = VisualOwnerInstId;
                ApplyNativeCaliberPresentation(ref ray, caliber);
                // damageComps intentionally EMPTY → zero damage (host-authoritative damage arrives via the ghost forward).

                ProjectileData data = new ProjectileData
                {
                    damageType     = (DamageTypes)damageType,
                    caliber        = (CaliberTypes)caliber,
                    isPlayer       = false,
                    explicitDamage = 0f,
                };
                projSys.StartProjectile(ray, data, null);
                return true;
            }
            catch (Exception ex) { NetLogger.Warn($"[PlayerWeaponFire] FireVisualStraight failed: {ex.Message}"); return false; }
        }

        /// <summary>Laser-caliber projectiles are drawn as a laser BEAM, not the default bullet quad — a
        /// `drawDefaultBullet` ray with zero beam widths renders as nothing. Replicate the native `Weapon.Shoot`
        /// laser branch (flags + widths + default colors; per-weapon custom colors are not carried and fall back to
        /// the native default red).</summary>
        internal static void ApplyNativeCaliberPresentation(ref ProjectileRay ray, int caliber)
        {
            if ((CaliberTypes)caliber != CaliberTypes.Laser) return;
            ray.drawDefaultBullet = false;
            ray.drawLaserBeam     = true;
            if (ray.innerWidth <= 0f) ray.innerWidth = 0.375f;
            if (ray.outerWidth <= 0f) ray.outerWidth = 0.75f;
            ray.color     = new float3(0.686f, 0.298f, 0.29f);
            ray.coreColor = new float3(0.812f, 0.58f, 0.573f);
        }

        private static ProjectileRay BuildRay(NetPlayerWeaponFire m, Vector3 origin, Vector3 dir, float speed, Npc? homingTarget)
        {
            float3 o = new float3(origin.x, origin.y, origin.z);
            ProjectileRay ray = new ProjectileRay(o, (ProjectileTypes)m.ProjectileType);

            ray.velocity   = new float3(dir.x * speed, dir.y * speed, dir.z * speed);
            ray.color      = new float3(m.ColorR, m.ColorG, m.ColorB);
            ray.coreColor  = new float3(m.CoreColorR, m.CoreColorG, m.CoreColorB);
            ray.innerWidth = m.InnerWidth;
            ray.outerWidth = m.OuterWidth;
            ray.radius     = m.Radius > 0f ? m.Radius : 0.05f;
            ray.mass       = m.Mass > 0f ? m.Mass : ray.mass;
            ray.drag       = m.Drag;
            ray.gravity    = new float3(m.GravityX, m.GravityY, m.GravityZ);
            ray.timeScale  = m.TimeScale > 0f ? m.TimeScale : 1f;
            ray.lifeTime   = m.LifeTime > 0f ? m.LifeTime : 30f;
            ray.behaviourTimeout   = m.BehaviourTimeout;
            ray.barrelLengthOffset = m.BarrelLengthOffset;

            ray.effect   = (ProjectileEffect)m.Effect;
            ray.vfxAsset = (VFX_Persistent)m.VfxAsset;
            ray.isRocket = m.IsRocket;

            ray.drawDefaultBullet = m.DrawDefaultBullet;
            ray.drawLaserBeam     = m.DrawLaserBeam;
            ray.hasCustomColors   = m.HasCustomColors;
            ray.hasCustomTrail    = m.HasCustomTrail;
            ray.createBulletHoles = m.CreateBulletHoles;
            ray.stickToGeometry   = m.StickToGeometry;
            ray.playImpactSounds  = m.PlayImpactSounds;

            ray.bounceHits  = m.BounceHits;
            ray.bounciness  = m.Bounciness;
            ray.penetrationBehavior = (PenetrationBehavior)m.PenetrationBehavior;
            ray.penetrationsLeft    = m.PenetrationsLeft;
            ray.penetrationDamageMultiplier = m.PenetrationDamageMultiplier;

            ray.shotOrLastBounceFrom = o;
            ray.barrelPosition       = o;
            ray.startTime  = Time.time;
            ray.ownerInstID = VisualOwnerInstId;

            // 0.19.9 turned homing into a mode machine and, in the same move, stopped arming it for us. Up to 0.19.3
            // ProjectileSystem's own pre-job pass wrote `value.homing = _homingTargets[i] != null` every FixedUpdate,
            // so registering a homingTarget was enough and neither vanilla Weapon.Shoot nor this replay ever touched
            // the flag. 0.19.9's pass only ever CLEARS (`if (_homingTargets[i] == null) trackingMode = None`), so the
            // caller has to arm it — vanilla now does exactly that, inside its `if (target != null)` branch.
            // The gate is the resolved anchor, not m.Homing: StartProjectile seeds homingPoisition only for a
            // non-null ProjectileData.homingTarget, so arming an unanchored ray would leave homingPoisition at
            // float3.zero and DoHoming would steer the ghost bullet at the world origin. (~24% of Homing shots find
            // no target — 34440 captured vs 26206 replayed across the archived rounds.)
            ray.trackingMode = ResolveHomingAnchor(homingTarget) != null
                ? ProjectileTrackingModes.Homing
                : ProjectileTrackingModes.None;

            // damageComps intentionally left EMPTY → ProcessUnitHit applies zero damage. VISUAL ONLY.
            return ray;
        }

        private static ProjectileData BuildData(NetPlayerWeaponFire m, Npc? homingTarget)
        {
            return new ProjectileData
            {
                damageType     = (DamageTypes)m.DamageType,
                caliber        = (CaliberTypes)m.Caliber,
                isPlayer       = false,
                explicitDamage = 0f,
                homingTarget   = ResolveHomingAnchor(homingTarget),
            };
        }

        /// <summary>The anchor ProjectileSystem tracks. 0.19.9 changed <c>ProjectileData.homingTarget</c> from
        /// <c>Npc</c> to <c>Transform</c> and moved the <c>.center</c> dereference out of <c>StartProjectile</c> into
        /// the caller (vanilla <c>Weapon.Shoot</c> assigns <c>closestUnitInViewport.center</c>). <c>Npc.center</c> is
        /// a serialized field, so a prefab that leaves it unassigned yields no anchor and therefore no homing —
        /// which is also why this is the single gate for both the anchor and <see cref="ProjectileRay.trackingMode"/>.</summary>
        private static Transform? ResolveHomingAnchor(Npc? homingTarget)
        {
            if (homingTarget == null) return null;
            Transform? center = homingTarget.center;
            return center != null ? center : null;
        }

        /// <summary>Receiver-local homing: pick the nearest alive hostile Npc roughly in front of the shot ray.</summary>
        private static Npc FindHomingTarget(Vector3 origin, Vector3 dir)
        {
            try
            {
                GameManager gm = GameManager.Instance;
                if (gm == null || gm.aliveNpcs == null) return null;

                Npc best = null;
                float bestScore = float.MaxValue;
                const float maxDist = 35f;

                foreach (Npc npc in gm.aliveNpcs)
                {
                    if (npc == null || npc.transform == null) continue;
                    if (npc.IsProtectedNpc || npc.IsPlayerFaction) continue;

                    Vector3 to = npc.transform.position + Vector3.up - origin;
                    float dist = to.magnitude;
                    if (dist > maxDist || dist < 0.01f) continue;
                    if (Vector3.Dot(dir, to / dist) < 0.5f) continue; // ~60° cone in front

                    if (dist < bestScore)
                    {
                        bestScore = dist;
                        best = npc;
                    }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>The runs that start inside this pull's <paramref name="count"/> projectiles (all of them, as the game
        /// fires a pull; the codec rejects a message with any other).</summary>
        private static NetBarrelRun[] RunsWithin(NetBarrelRun[]? runs, int count)
        {
            if (runs == null || runs.Length == 0) return Array.Empty<NetBarrelRun>();
            int n = 0;
            while (n < runs.Length && runs[n].FirstProjectile < count) n++;
            if (n == runs.Length) return runs;
            var trimmed = new NetBarrelRun[n];
            Array.Copy(runs, trimmed, n);
            return trimmed;
        }

        private static Vector3 CentralFrom(Vector3 aimPoint, Vector3 origin)
        {
            Vector3 central = aimPoint - origin;
            if (central.sqrMagnitude < 1e-6f) return Vector3.forward;
            return central.normalized;
        }

        /// <summary>Log text only: "0@(x,y,z) 8@(x,y,z)…" for the pull's runs.</summary>
        private static string DescribeOrigins(NetPlayerWeaponFire m)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("[0@").Append(m.Origin.ToString("F3"));
            if (m.BarrelRuns != null)
                foreach (var run in m.BarrelRuns) sb.Append(' ').Append(run.FirstProjectile).Append('@').Append(run.Origin.ToString("F3"));
            return sb.Append(']').ToString();
        }

        private static Vector3 ToVector3(float3 v) => new Vector3(v.x, v.y, v.z);
    }
}
