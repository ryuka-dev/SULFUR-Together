using System;
using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Effects;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Utilities;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// HR-1 (HOST): settle one damage component of a remote peer's hit with the game's own <c>Unit.ReceiveDamage</c>, so
    /// the crit roll, hitbox multiplier, headshot enchantment, resistances, invulnerability, parry and every
    /// <c>onDamageRecieved</c> consumer (Crusader, Voodoo, boss mechanics, the target dummy's number) behave as they do for
    /// the host's own hits — and report what the game actually did.
    ///
    /// <para><b>The source is not the host's player.</b> The <c>DamageSourceData</c> is built here, not from an
    /// <c>IDamager</c>: <c>isPlayer = false</c> (so the host's kill counter, explosion achievement and weapon-XP
    /// attribution are not credited to the host; the few enemy reactions that look for a player's hit are given it
    /// separately — the AI alert below, the handlers in <c>RemoteHitReactionPatches</c>), <c>states.factionId = Player</c>
    /// (so faction
    /// checks treat it as a player-side hit), and <c>sourceUnit</c> = that peer's ghost unit on the host
    /// (<see cref="RemotePlayerRegistryManager"/>) — the unit that already stands for the peer, or null when it has none
    /// (downed, between scenes). A player-faction source still makes vanilla set <c>damagedByPlayer</c>, which gates the
    /// host's own <c>GiveExperience</c>; <see cref="OnNpcDie"/> and the scope exit put that flag back.</para>
    ///
    /// <para><b>Scope.</b> While a resolution runs, <see cref="IsResolving"/> is true and <see cref="RemotePeerId"/> names
    /// the peer, including inside every nested ReceiveDamage the game deals from it (Crusader's Holy damage, Voodoo
    /// spread, thorns). Kill attribution and other host hooks read it instead of assuming the host dealt the damage.</para>
    /// </summary>
    internal static class RemoteHitResolver
    {
        // ----------------------------------------------------------------- scope (read by patches and host hooks)

        private static int     _depth;
        private static string? _peerId;
        // HR-3: the outermost resolution's source unit (the peer's ghost, or null) and its shot's projectile count.
        private static Unit?   _sourceUnit;
        private static int     _projectileCount = 1;

        /// <summary>True while the host is settling a remote peer's hit (including nested damage dealt from it).</summary>
        public static bool IsResolving => _depth > 0;

        /// <summary>The peer whose hit is being settled, or null outside a resolution.</summary>
        public static string? RemotePeerId => _depth > 0 ? _peerId : null;

        // ----------------------------------------------------------------- validation (§12: never trust the wire)

        /// <summary>Anti-forgery ceiling for one damage component and for the Ghost bonus. Not a balance figure — it is
        /// far above anything a weapon reaches; it only stops an absurd value from reaching the game.</summary>
        public const float MaxHitDamage = 100000f;
        private const float MaxHeadshotFactor = 10f;
        private const float MaxEffectScale = 10f;
        private const float MaxHitOffset = 50f;
        /// <summary>Anti-forgery ceiling for <see cref="NetHitInput.ProjectileCount"/> (each one is another Voodoo
        /// share to every linked unit).</summary>
        public const int MaxProjectileCount = 64;

        /// <summary>Validate and clamp a wire-carried hit in place. Returns false (with a reason) when the request must be
        /// refused outright.</summary>
        public static bool TryValidate(ref NetHitInput h, out string reason)
        {
            reason = "";
            if (!IsFinite(h.RawDamage) || h.RawDamage <= 0f) { reason = "damage"; return false; }
            if (h.RawDamage > MaxHitDamage) h.RawDamage = MaxHitDamage;

            if (!IsAcceptedDamageType(h.DamageType)) { reason = "damageType"; return false; }

            if (float.IsNaN(h.CritChance)) { reason = "critChance"; return false; }
            h.CritChance = Mathf.Clamp01(h.CritChance);

            if (!IsFinite(h.IncreaseHeadshotDamage)) { reason = "headshot"; return false; }
            h.IncreaseHeadshotDamage = Mathf.Clamp(h.IncreaseHeadshotDamage, 0f, MaxHeadshotFactor);

            if (!IsFinite(h.EffectScale)) { reason = "effectScale"; return false; }
            h.EffectScale = Mathf.Clamp(h.EffectScale, 0f, MaxEffectScale);

            h.StateFlags &= (ushort)NetHitStateFlags.All;

            // Cosmetic enum fields fall back to a neutral value instead of refusing the hit.
            if (!Enum.IsDefined(typeof(DecalType), h.ReplacesBloodType)) h.ReplacesBloodType = (int)DecalType.Normal;
            if (!Enum.IsDefined(typeof(CaliberTypes), h.CaliberType)) h.CaliberType = (byte)CaliberTypes.None;
            if (!Enum.IsDefined(typeof(ProjectileEffect), h.ProjectileEffect)) h.ProjectileEffect = (int)ProjectileEffect.None;

            if (h.ProjectileCount < 1) h.ProjectileCount = 1;
            if (h.ProjectileCount > MaxProjectileCount) h.ProjectileCount = MaxProjectileCount;

            if (!IsFinite(h.GhostBonus) || h.GhostBonus < 0f) h.GhostBonus = 0f;
            if (h.GhostBonus > MaxHitDamage) h.GhostBonus = MaxHitDamage;

            var shape = new HitboxColliders.ShapeId { partAndIndex = h.ShapeId };
            if ((byte)shape.part >= (byte)HitboxColliders.Parts.End) { reason = "shape"; return false; }

            if (h.HasHitOffset && (!IsFinite(h.HitOffset.x) || !IsFinite(h.HitOffset.y) || !IsFinite(h.HitOffset.z)
                                   || h.HitOffset.sqrMagnitude > MaxHitOffset * MaxHitOffset))
                h.HasHitOffset = false;   // an unusable position only loses parry/blood placement, not the hit

            return true;
        }

        public static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        /// <summary>A damage type a player's attack can carry. DamageTypes is <c>: byte</c>: Enum.IsDefined must be
        /// handed a byte (an int THROWS for a byte-backed enum — CG-1b).</summary>
        public static bool IsAcceptedDamageType(int value)
        {
            if (value < 0 || value > byte.MaxValue) return false;
            byte b = (byte)value;
            if (!Enum.IsDefined(typeof(DamageTypes), b)) return false;
            switch ((DamageTypes)b)
            {
                case DamageTypes.None:
                case DamageTypes.End:
                case DamageTypes.Punish:     // environment trap / self-punish damage
                case DamageTypes.Suffocate:  // bypasses the same-faction guard
                case DamageTypes.Sacrifice:  // a weapon's damage to its own owner
                    return false;
            }
            return true;
        }

        // Per-peer arrival budget across every target kind. Generous: a multi-pellet, multi-component weapon at a high
        // fire rate sends hundreds of components a second; this only bounds a flood.
        private const int MaxRequestsPerPeerPerSecond = 1000;
        private static readonly Dictionary<string, (float WindowStart, int Count)> _peerBudget = new Dictionary<string, (float, int)>();

        public static bool ConsumePeerBudget(string peerId)
        {
            string key = peerId ?? "";
            float now = Time.realtimeSinceStartup;
            _peerBudget.TryGetValue(key, out var slot);
            if (now - slot.WindowStart >= 1f) slot = (now, 0);
            if (slot.Count >= MaxRequestsPerPeerPerSecond) { _peerBudget[key] = slot; return false; }
            _peerBudget[key] = (slot.WindowStart, slot.Count + 1);
            return true;
        }

        /// <summary>Level / session teardown. Never touches a resolution that is running — a level change can be set off
        /// from inside one (a death that completes the level), and clearing the scope under it would leave
        /// <see cref="IsResolving"/> false for every later hit.</summary>
        public static void ResetSession()
        {
            _peerBudget.Clear();
            if (_depth > 0) return;
            _frames.Clear();
            _open.Clear();
            _dbpBefore.Clear();
            _peerId = null;
            _sourceUnit = null;
            _projectileCount = 1;
        }

        /// <summary>HR-3: Voodoo shares for the damage being distributed — <c>AttributeEffect.DistributeVoodooDamage</c>'s
        /// initial <c>int num = 1</c> is replaced by a call to this (see <c>RemoteHitPatches</c>). Outside a resolution it
        /// is the vanilla 1; inside one it is the client's projectile count. Vanilla then overrides it from
        /// <c>sourceWeapon</c> when the source has one, which a remote hit never does.</summary>
        public static int VoodooShareCount(DamageSourceData sourceData)
            => _depth > 0 && IsRemoteSource(sourceData) ? _projectileCount : 1;

        /// <summary>The marker <see cref="BuildSource"/> puts in <c>DamageSourceData.name</c>; the game copies the struct
        /// into the damage it derives from a hit (Voodoo shares, Crusader procs), so it also marks those.</summary>
        public const string RemoteSourceName = "CoopRemoteHit";

        /// <summary>True for the remote peer's own hit being settled (or damage the game derives from it with the same
        /// source), as opposed to other damage that happens to run inside the resolution (a death explosion, a status a
        /// different unit applied).</summary>
        public static bool IsRemoteSource(in DamageSourceData sd)
            => _depth > 0 && sd.sourceWeapon == null && sd.name == RemoteSourceName && ReferenceEquals(sd.sourceUnit, _sourceUnit);

        // ----------------------------------------------------------------- resolution

        /// <summary>Calls the game's damage entry point. A boss adapter can wrap it (e.g. Terrorbaum lifts its eye
        /// invulnerability around the call); everything else uses the virtual <c>ReceiveDamage</c>.</summary>
        public delegate bool ReceiveDamageInvoker(Unit target, float damage, DamageSourceData source, Hitmesh.Data hitbox, Vector3? hitPosition);

        private static readonly ReceiveDamageInvoker DefaultInvoker = (t, d, s, h, p) => t.ReceiveDamage(d, s, h, p);

        public static int Resolved;
        public static int ResolveFailed;
        public static int GhostBonusApplied;
        public static int SynthesizedShape;
        public static int HitboxHitRaised;
        public static int AlertsReproduced;

        /// <summary>Settle <paramref name="h"/> (already validated) on <paramref name="target"/>. Never throws.</summary>
        /// <param name="raiseHitboxHit">HR-4: also raise the target's <c>onHitboxHit</c> after the damage call, as the
        /// game's projectile and melee hit code does on the shooter's machine (see <see cref="RaiseHitboxHit"/>). Only
        /// for an ordinary enemy: a boss's eye handlers are reproduced through its own client route.</param>
        public static NetHostHitResult Resolve(Unit target, NetHitInput h, string peerId, int requestSeq, ReceiveDamageInvoker? invoke = null,
            bool raiseHitboxHit = false)
        {
            var result = new NetHostHitResult
            {
                RequestSeq = requestSeq,
                DamageType = h.DamageType,
                ShapeId    = h.ShapeId,
                Outcome    = NetHitOutcome.Rejected,
            };
            if (target == null) return result;

            bool wasAlive = target.IsAlive;
            result.WasAlive = wasAlive;

            // --- hitbox: the host's own Hitmesh.Data for that shape (its invulnerable / ignore-resistance state is the
            //     host's). Never the part-less Default for a hit that named a part: Default's 1.0 multiplier beats a
            //     body hit's 0.5. See ResolveHitbox.
            Hitmesh.Data hitbox = Hitmesh.Data.Default;
            var shape = new HitboxColliders.ShapeId { partAndIndex = h.ShapeId };
            if (shape.part != HitboxColliders.Parts.None)
            {
                hitbox = ResolveHitbox(target, shape);
                result.HitMultiplier = Mathf.Max(0f, hitbox.GetShapeMultiplier());
            }

            Vector3? hitPosition = null;
            if (h.HasHitOffset) hitPosition = target.transform.TransformPoint(h.HitOffset);

            Unit? sourceUnit = ResolvePeerUnit(peerId);
            DamageSourceData sd = BuildSource(h, sourceUnit);
            float damage = h.RawDamage;

            // --- Ghost bonus. Vanilla adds weapon.Damage × ExtraDamageGhost after the crit and Oily doubling and before
            //     the hitbox multiplier, reading the weapon object the host does not have. To land on the same final
            //     damage, roll the crit here, pass critChance 0 (Random.Range(0,1) < 0 never holds, so vanilla neither
            //     doubles nor marks it again) and fold the bonus in ahead of the Oily doubling the game still applies.
            if (h.GhostBonus > 0f && target.unitSO != null && target.unitSO.unitType == UnitType.Ghost && wasAlive)
            {
                bool crit = UnityEngine.Random.Range(0f, 1f) < sd.critChance;
                float oily = (sd.damageType == DamageTypes.Fire && target.Stats != null
                              && target.Stats.GetStatus(EntityAttributes.NegativeEffect_Oily) > 0f) ? 2f : 1f;
                damage = h.RawDamage * (crit ? 2f : 1f) + h.GhostBonus / oily;
                sd.critChance = 0f;
                sd.isCritical = crit;
                GhostBonusApplied++;
            }

            if (!wasAlive) result.Outcome = NetHitOutcome.TargetDead;

            bool returned = false;
            bool threw = false;
            float hpBefore = ReadHp(target);
            bool outermost = _depth == 0;
            if (outermost) { _frames.Clear(); _open.Clear(); _dbpBefore.Clear(); }
            string? outerPeer = _peerId;
            Unit? outerSource = _sourceUnit;
            int outerCount = _projectileCount;
            _depth++;
            _peerId = peerId;
            _sourceUnit = sourceUnit;
            _projectileCount = Mathf.Clamp(h.ProjectileCount, 1, MaxProjectileCount);
            try
            {
                try
                {
                    returned = (invoke ?? DefaultInvoker)(target, damage, sd, hitbox, hitPosition);
                    Resolved++;
                    if (wasAlive) ReproducePlayerHitAlert(target, sd, sourceUnit);
                    if (raiseHitboxHit) RaiseHitboxHit(target, h, sd, shape, hitPosition);
                }
                catch (Exception ex)
                {
                    threw = true;
                    ResolveFailed++;
                    NetLogger.Warn($"[RemoteHit] ReceiveDamage threw for peer={peerId} seq={requestSeq} target={SafeName(target)}: {ex.GetType().Name}: {ex.Message}");
                    // The game deducts health BEFORE onDamageRecieved and decides death after it, so a throwing handler
                    // can leave a live unit at 0 health that nothing will ever kill. Finish what the game would have
                    // done — inside the scope, so the death is still this peer's and never the host's XP.
                    if (wasAlive && target.IsAlive && ReadHp(target) <= 0f)
                    {
                        try { target.Die(); } catch (Exception dieEx) { NetLogger.Warn($"[RemoteHit] recovery Die failed: {dieEx.Message}"); }
                    }
                }
            }
            finally
            {
                _depth--;
                _peerId = outerPeer;
                _sourceUnit = outerSource;
                _projectileCount = outerCount;
                if (outermost) RestoreDamagedByPlayer();
            }

            if (wasAlive) result.Outcome = returned ? NetHitOutcome.Applied : NetHitOutcome.Invulnerable;
            result.Killed = wasAlive && !target.IsAlive;
            FillFromFrames(target, result);
            if (threw && wasAlive)
            {
                // The root frame never closed, so its numbers are partial: report what actually left the unit.
                float removed = Mathf.Max(0f, hpBefore - ReadHp(target));
                float secondary = 0f;
                if (result.Secondary != null) foreach (var x in result.Secondary) secondary += x.HealthRemoved;
                result.HealthRemoved = Mathf.Max(0f, removed - secondary);
                if (removed > 0f || result.Killed) result.Outcome = NetHitOutcome.Applied;
            }
            if (outermost) { _frames.Clear(); _open.Clear(); }
            return result;
        }

        /// <summary>HR-5: the end of vanilla <c>Unit.ReceiveDamage</c>, which needs <c>sourceData.isPlayer</c>: an NPC
        /// still alive after a player's hit reports where the shot came from (<c>AiAgent.ReportLastSeen</c>, and for a
        /// player target the position goes on to the NPC's group through <c>BatchedNPCRaycasts.ReportUnitPosition</c>
        /// when it moved more than 2 m) and runs its first-aggro step. Reproduced for the remote hit with the peer's
        /// stand-in as the target: the stand-in is the entry in <c>GameManager.Players</c> that enemy detection
        /// already tracks for that peer. Runs only when the game's call got past its early returns (parry, invulnerable
        /// part or unit), which is when it logged the hit.</summary>
        private static void ReproducePlayerHitAlert(Unit target, DamageSourceData sd, Unit? source)
        {
            try
            {
                if (!(target is Npc npc) || npc == null || npc.AiAgent == null || !target.IsAlive) return;
                if (!RootLogged(target)) return;
                var agent = npc.AiAgent;
                if (!sd.states.isSilenced && sd.alertPosition.HasValue && source != null)
                {
                    Vector3 seen = sd.alertPosition.Value;
                    float? moved = null;
                    if (agent.positionReportSet.TryGetUnitIndex(source, out int index))
                        moved = (agent.positionReportSet.reports[index].position - seen).sqrMagnitude;
                    agent.ReportLastSeen(source, seen, target.transform.position, propagate: true);
                    // ReportLastSeen hands a position to the group only for an isPlayer target; do that step here.
                    if (agent.useLineOfSight && (!moved.HasValue || moved.Value > 4f))
                    {
                        var player = source.GetComponent<Player>();
                        var gm = GameManager.Instance;
                        var batched = StaticInstance<BatchedNPCRaycasts>.Instance;
                        if (player != null && gm != null && batched != null && gm.Players != null && gm.Players.IndexOf(player) >= 0)
                            batched.ReportUnitPosition(agent, player, seen, target.transform.position);
                    }
                }
                if (!npc.hasBeenAggroedOnce) npc.OnFirstAggro();
                AlertsReproduced++;
            }
            catch (Exception ex) { NetLogger.Warn($"[RemoteHit] alert reproduction failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static bool RootLogged(Unit target)
        {
            for (int i = 0; i < _frames.Count; i++)
                if (ReferenceEquals(_frames[i].Target, target) && _frames[i].Parent < 0) return _frames[i].Logged;
            return false;
        }

        /// <summary>HR-5: for an enemy handler that reads the ATTACKER unit's <c>isPlayer</c>: raise the flag on the
        /// remote peer's stand-in for the duration of that call when <paramref name="attacker"/> is it. Returns the unit
        /// to restore with <see cref="LowerStandInPlayerFlag"/>, or null when nothing changed.</summary>
        public static Unit? RaiseStandInPlayerFlag(Unit? attacker)
        {
            if (_depth <= 0 || attacker == null || _sourceUnit == null || !ReferenceEquals(attacker, _sourceUnit)) return null;
            if (attacker.isPlayer) return null;
            attacker.isPlayer = true;
            return attacker;
        }

        public static void LowerStandInPlayerFlag(Unit unit)
        {
            try { if (unit != null) unit.isPlayer = false; } catch { }
        }

        // BossFightHelper (Gameplay assembly, namespace PerfectRandom.Sulfur.Core), resolved once.
        private static bool _bossHelperTypeResolved;
        private static Type? _bossHelperType;

        /// <summary>HR-4: the game raises <c>Unit.onHitboxHit(damage, source, hitbox, position)</c> right after a
        /// projectile damage component's or a melee swing's <c>ReceiveDamage</c>, outside it, with the raw damage and the
        /// hitbox read again after the call. On a client that happens on its local copy only, so the host-side
        /// subscribers (Amalgamation's eyes, a Black Guild guard's power core) never saw a client's hit. This raises it
        /// on the host's unit for the remote hit, inside the resolution scope.
        /// <para>Only for a hit that named a hitbox part — a weaponless hit (an explosion) never raises it. Subscribers
        /// that belong to a boss fight helper are skipped: a boss's eye handler (Terrorbaum's <c>OnEyeHit</c>) deals the
        /// damage itself, and on a client it already runs and routes that damage to the host as a boss-role hit; raising
        /// it here as well would apply the eye damage twice.</para></summary>
        private static void RaiseHitboxHit(Unit target, in NetHitInput h, DamageSourceData sd, HitboxColliders.ShapeId shape, Vector3? hitPosition)
        {
            if (shape.part == HitboxColliders.Parts.None) return;
            try
            {
                var handlers = target.onHitboxHit;
                if (handlers == null) return;
                if (!_bossHelperTypeResolved)
                {
                    _bossHelperTypeResolved = true;
                    _bossHelperType = HarmonyLib.AccessTools.TypeByName("PerfectRandom.Sulfur.Core.BossFightHelper");
                    if (_bossHelperType == null)
                        NetLogger.Warn("[RemoteHit] BossFightHelper type not found — onHitboxHit is not raised for remote hits (a boss eye handler would apply its damage twice)");
                }
                if (_bossHelperType == null) return;
                Hitmesh.Data hitbox = ResolveHitbox(target, shape);
                Vector3 position = hitPosition ?? target.transform.position;
                foreach (var d in handlers.GetInvocationList())
                {
                    if (d.Target != null && _bossHelperType.IsInstanceOfType(d.Target)) continue;
                    try { ((Unit.OnHitboxHit)d)(h.RawDamage, sd, hitbox, position); HitboxHitRaised++; }
                    catch (Exception ex) { NetLogger.Warn($"[RemoteHit] onHitboxHit handler {d.Method.DeclaringType?.Name}.{d.Method.Name} threw: {ex.GetType().Name}: {ex.Message}"); }
                }
            }
            catch (Exception ex) { NetLogger.Warn($"[RemoteHit] onHitboxHit raise failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>The host's <c>Hitmesh.Data</c> for <paramref name="shape"/> on <paramref name="target"/>. Vanilla melee
        /// takes the shape from whichever Hitmesh it struck (<c>foundHitmesh.GetHitShape</c>), which need not be
        /// <c>unit.hitmesh</c>, so every Hitmesh the unit owns is searched. A shape none of them has (a frame-dependent
        /// hitbox, a prefab difference) is not refused — that would drop a real hit — but stands in as a bare
        /// <c>Data</c> carrying only the named part: the part's own multiplier, no organs, not invulnerable unless the
        /// part is Block (as <c>GetHitShape</c> does for a missing Block).</summary>
        private static Hitmesh.Data ResolveHitbox(Unit target, HitboxColliders.ShapeId shape)
        {
            try
            {
                if (target.hitmesh != null)
                {
                    var d = target.hitmesh.GetHitShape(shape);
                    if (d.shapeId.partAndIndex == shape.partAndIndex) return d;
                }
                foreach (var hm in target.GetComponentsInChildren<Hitmesh>(true))
                {
                    if (hm == null || hm == target.hitmesh || hm.owner != target) continue;
                    var d = hm.GetHitShape(shape);
                    if (d.shapeId.partAndIndex == shape.partAndIndex) return d;
                }
            }
            catch { }
            SynthesizedShape++;
            var fallback = Hitmesh.Data.Default;
            fallback.shapeId = shape;
            if (shape.part == HitboxColliders.Parts.Block) fallback.isInvulnerable = true;
            return fallback;
        }

        private static DamageSourceData BuildSource(in NetHitInput h, Unit? sourceUnit)
        {
            var f = (NetHitStateFlags)h.StateFlags;
            var sd = new DamageSourceData
            {
                name         = RemoteSourceName,
                damageType   = (DamageTypes)h.DamageType,
                critChance   = h.CritChance,
                melee        = h.Melee,
                isPlayer     = false,
                sourceUnit   = sourceUnit!,
                sourceWeapon = null!,
                sourceEffect = EntityAttributes.None,
                instanceId   = sourceUnit != null ? sourceUnit.GetInstanceID() : 0,
                projectile   = new FiredProjectileState
                {
                    caliberType = (CaliberTypes)h.CaliberType,
                    effect      = (ProjectileEffect)h.ProjectileEffect,
                },
                states = new AttackStates
                {
                    factionId               = FactionIds.Player,
                    replacesBloodType       = (DecalType)h.ReplacesBloodType,
                    effectScale             = h.EffectScale,
                    increaseHeadshotDamage  = h.IncreaseHeadshotDamage,
                    alwaysSpawnOrgans       = (f & NetHitStateFlags.AlwaysSpawnOrgans) != 0,
                    corpseBounceExplosion   = (f & NetHitStateFlags.CorpseBounceExplosion) != 0,
                    foulFateBounceExplosion = (f & NetHitStateFlags.FoulFateBounceExplosion) != 0,
                    isSilenced              = (f & NetHitStateFlags.IsSilenced) != 0,
                    notCreatedByPlayer      = (f & NetHitStateFlags.NotCreatedByPlayer) != 0,
                    dropDisabledMoney       = (f & NetHitStateFlags.DropDisabledMoney) != 0,
                    dropDisabledOrgan       = (f & NetHitStateFlags.DropDisabledOrgan) != 0,
                    disableBloodOnHit       = (f & NetHitStateFlags.DisableBloodOnHit) != 0,
                    isHealingAllyBullet     = (f & NetHitStateFlags.IsHealingAllyBullet) != 0,
                    isPeriodicModifier      = false,
                },
            };
            if (sourceUnit != null)
            {
                sd.sourcePosition = sourceUnit.transform.position;
                sd.alertPosition  = sourceUnit.transform.position;
            }
            return sd;
        }

        /// <summary>The unit that stands for <paramref name="peerId"/> on the host — its Plan B ghost — or null.</summary>
        public static Unit? ResolvePeerUnit(string? peerId)
        {
            if (string.IsNullOrEmpty(peerId)) return null;
            try
            {
                object? ghost;
                lock (RemotePlayerRegistryManager.GhostUnitsByPeer)
                    RemotePlayerRegistryManager.GhostUnitsByPeer.TryGetValue(peerId!, out ghost);
                return ghost is Unit u && u != null ? u : null;
            }
            catch { return null; }
        }

        // ----------------------------------------------------------------- per-call frames (fed by RemoteHitPatches)

        private sealed class Frame
        {
            public Unit   Target = null!;
            public int    Parent = -1;      // nearest open frame with the SAME target, or -1
            public float  HpBefore;
            public bool   AliveBefore;
            public bool   Logged;
            public float  Damage;
            public float  Incoming;
            public byte   Type;
            public bool   Crit;
            public ushort Shape;
            public bool   Closed;
            public bool   Returned;
            public float  HpAfter;
            public bool   AliveAfter;
            public float  ChildRemoved;     // health removed by nested same-target frames (excluded from this frame's own)
            public float  Gave;             // HR-3: what this call passed to the remote source's OnGaveDamage
        }

        private static readonly List<Frame> _frames = new List<Frame>();
        private static readonly List<int> _open = new List<int>();
        // damagedByPlayer of each Npc as it was the first time this resolution touched it.
        private static readonly Dictionary<Npc, bool> _dbpBefore = new Dictionary<Npc, bool>();

        /// <summary>Unit.ReceiveDamage prefix. Returns the frame index (or -1 outside a resolution).</summary>
        public static int OnReceiveDamageEnter(Unit unit)
        {
            if (_depth <= 0 || unit == null) return -1;
            try
            {
                if (unit is Npc npc && !_dbpBefore.ContainsKey(npc)) _dbpBefore[npc] = npc.damagedByPlayer;

                var f = new Frame { Target = unit, AliveBefore = unit.IsAlive, HpBefore = ReadHp(unit) };
                for (int i = _open.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(_frames[_open[i]].Target, unit)) { f.Parent = _open[i]; break; }
                _frames.Add(f);
                int idx = _frames.Count - 1;
                _open.Add(idx);
                return idx;
            }
            catch { return -1; }
        }

        /// <summary>Unit.CreateDamageLog postfix: the final amount of the innermost open ReceiveDamage on that unit.</summary>
        public static void OnCreateDamageLog(Unit unit, float damage, float incoming, DamageTypes type, ushort shape, bool crit)
        {
            if (_depth <= 0 || _open.Count == 0) return;
            var f = _frames[_open[_open.Count - 1]];
            if (!ReferenceEquals(f.Target, unit) || f.Logged) return;
            f.Logged = true; f.Damage = damage; f.Incoming = incoming; f.Type = (byte)type; f.Shape = shape; f.Crit = crit;
        }

        /// <summary>HR-3: <c>Unit.OnGaveDamage</c> prefix — the game's lifesteal hook, called at the end of
        /// ReceiveDamage on <c>sourceData.sourceUnit</c> with the logged damage. When that unit is the remote peer's
        /// ghost, the amount belongs to the client (its own <c>Stat_Lifesteal</c> heals it there); recorded on the open
        /// call for that target. A Crusader proc whose applier is the host player calls it on the host's player and is
        /// not recorded — that lifesteal is the host's, as in vanilla.</summary>
        public static void OnGaveDamage(Unit giver, Unit target, float amount)
        {
            if (_depth <= 0 || giver == null || _sourceUnit == null || !ReferenceEquals(giver, _sourceUnit)) return;
            if (!IsFinite(amount) || amount <= 0f) return;
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                var f = _frames[_open[i]];
                if (ReferenceEquals(f.Target, target)) { f.Gave += amount; return; }
            }
        }

        /// <summary>Unit.ReceiveDamage postfix.</summary>
        public static void OnReceiveDamageExit(int frame, bool returned)
        {
            if (frame < 0 || frame >= _frames.Count) return;
            try
            {
                var f = _frames[frame];
                f.Closed = true; f.Returned = returned; f.HpAfter = ReadHp(f.Target); f.AliveAfter = f.Target != null && f.Target.IsAlive;
                if (f.Parent >= 0) _frames[f.Parent].ChildRemoved += Mathf.Max(0f, f.HpBefore - f.HpAfter);
            }
            catch { }
            TruncateOpen(frame);
        }

        /// <summary>Unit.ReceiveDamage finalizer: drop this frame and everything above it if the call threw.</summary>
        public static void OnReceiveDamageFinalize(int frame)
        {
            if (frame < 0) return;
            TruncateOpen(frame);
        }

        private static void TruncateOpen(int frame)
        {
            int at = _open.LastIndexOf(frame);
            if (at >= 0) _open.RemoveRange(at, _open.Count - at);
        }

        /// <summary>Npc.Die prefix: vanilla's GiveExperience (inside Die) credits the HOST's weapons when
        /// damagedByPlayer is set. A remote peer's hit must not set it for the host — put back what it was.
        /// GU111-10: the kill is credited to the peer, so the enemy's death cloud is the peer's as it would be the
        /// player's in vanilla (<see cref="HostKillCredit.DeathCloudOwner"/>), not the enemy's own. This prefix is
        /// registered after <c>ReverseProbePatches</c>' <c>Npc.Die</c> prefix, which builds the death event, so this
        /// record reaches the cloud only, never <c>CreditPeerIds</c>: the client credits its own hit through
        /// <c>DamagedByLocalPlayer</c>. If the order ever changed, kills inside a settlement that are not the peer's own
        /// hit (Voodoo spread, a host proc) would start naming the peer.</summary>
        public static void OnNpcDie(Npc npc)
        {
            if (_depth <= 0 || npc == null) return;
            try { if (_dbpBefore.TryGetValue(npc, out bool before) && !before) npc.damagedByPlayer = false; }
            catch { }
            HostKillCredit.Record(npc, _peerId);
        }

        private static void RestoreDamagedByPlayer()
        {
            foreach (var kv in _dbpBefore)
            {
                try { if (!kv.Value && kv.Key != null) kv.Key.damagedByPlayer = false; } catch { }
            }
            _dbpBefore.Clear();
        }

        private static void FillFromFrames(Unit target, NetHostHitResult result)
        {
            int root = -1;
            for (int i = 0; i < _frames.Count; i++)
                if (ReferenceEquals(_frames[i].Target, target) && _frames[i].Parent < 0) { root = i; break; }
            if (root < 0) return;

            var r = _frames[root];
            if (r.Logged)
            {
                result.Damage         = r.Damage;
                result.IncomingDamage = r.Incoming;
                result.IsCritical     = r.Crit;
                result.DamageType     = r.Type;
            }
            if (r.Closed) result.HealthRemoved = Mathf.Max(0f, r.HpBefore - r.HpAfter - r.ChildRemoved);
            result.GaveDamage = r.Gave;
            // Lifesteal the game gave the source for damage to OTHER units inside this hit (Voodoo shares on linked
            // enemies): vanilla heals the attacker for each of those too.
            for (int i = 0; i < _frames.Count; i++)
                if (!ReferenceEquals(_frames[i].Target, target)) result.GaveDamageOther += _frames[i].Gave;

            for (int i = root + 1; i < _frames.Count; i++)
            {
                var f = _frames[i];
                if (!ReferenceEquals(f.Target, target) || !f.Closed || !f.Logged) continue;
                (result.Secondary ??= new List<NetHostHitSecondary>()).Add(new NetHostHitSecondary
                {
                    Damage        = f.Damage,
                    HealthRemoved = Mathf.Max(0f, f.HpBefore - f.HpAfter - f.ChildRemoved),
                    DamageType    = f.Type,
                    IsCritical    = f.Crit,
                    Killed        = f.AliveBefore && !f.AliveAfter,
                    GaveDamage    = f.Gave,
                });
                if (result.Secondary.Count >= NetHostHitResult.MaxSecondary) break;
            }
        }

        private static float ReadHp(Unit u)
        {
            try { return u != null && u.Stats != null ? u.Stats.GetStatus(EntityAttributes.Status_CurrentHealth) : 0f; }
            catch { return 0f; }
        }

        private static string SafeName(UnityEngine.Object o)
        {
            try { return o != null ? o.name : "null"; } catch { return "?"; }
        }
    }
}
