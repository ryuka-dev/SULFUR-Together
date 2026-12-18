using System;
using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using SULFURTogether.Networking.Gameplay.Boss;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// HR-13: the units a weapon enchantment summons where a shot lands — Cryo Snakes and Teslacold.
    ///
    /// <para><b>The model.</b> A summon fights, and every fighting unit is the host's (as with the Dark Lamp's companions,
    /// <see cref="CompanionSyncManager"/>). The game spawns one from the projectile's on-hit effect, which runs only on the
    /// shooter's end: a client's summon therefore existed on that client alone, where the enemies are puppets the host
    /// drives, so it hurt nothing and nobody else saw it; the host's own summon was never sent anywhere.</para>
    ///
    /// <list type="bullet">
    /// <item>Host: a summon its own spawner makes is classified <see cref="Source"/> (RuntimeSpawnManager.ClassifyOwner)
    /// and mirrored to every client.</item>
    /// <item>Client → host: the client's spawner runs as in vanilla up to the spawn itself (where, and the shot's values);
    /// the spawn becomes a <see cref="NetSummonSpawnRequest"/>, and the spawner's own burst still plays there. The host
    /// spawns the unit and runs the game's init with the client's stand-in as the shooter, so it takes the client's side,
    /// and mirrors it like its own.</item>
    /// <item>Client presentation: the host sends a summon once the game has initialised it, with its rotation and the
    /// values it was initialised with, and the game's own init runs on the mirror with those values, so it stands, rises
    /// from the ground, sounds, arcs and explodes as it does on the host (<see cref="ApplyClientSummonPresentation"/>).
    /// When it ends is the host's: the mirror plays its own death when the host's summon is gone
    /// (<see cref="TryPlayMirrorDeath"/>), with no damage in its explosion.</item>
    /// <item>Credit: the host remembers which player each summon was cast for, so the run statistics count its damage for
    /// that player (<see cref="TryGetOwnerPeer"/>).</item>
    /// </list>
    /// </summary>
    internal static class SummonSyncManager
    {
        /// <summary>The runtime-spawn source of a summon.</summary>
        public const string Source = "PlayerSummon";

        public const byte KindCryoSnakes = 0;
        public const byte KindTeslacold  = 1;
        /// <summary>Not a spawn: the client's shot hit its mirror of the host's Teslacold, which a player's hit sets off
        /// (<c>Teslacold.ReceiveAttack</c>).</summary>
        public const byte KindSetOffTeslacold = 2;

        /// <summary>HOST: &gt;0 while a summon requested by a client is being spawned (the owner passed is the
        /// GameManager, so the spawn is told apart by this bracket).</summary>
        internal static int HostSpawnDepth;

        private static bool LogOn { get { try { return Plugin.Cfg.LogRuntimeSpawnSync.Value; } catch { return false; } } }

        // ------------------------------------------------------------------ counters (diagnostics only)

        private static int _clientRouted, _hostSpawned, _hostRejected, _clientMirrored;

        public static string FormatSummary()
            => $"clientRouted={_clientRouted} hostSpawned={_hostSpawned} hostRejected={_hostRejected} clientMirrored={_clientMirrored}";

        public static void ResetSession()
        {
            _owners.Clear();
            _held.Clear();
            _dyingMirrors.Clear();
            _setOffSent.Clear();
            _buckets.Clear();
            HostSpawnDepth = 0;
        }

        // ================================================================== client side

        /// <summary>
        /// CLIENT: the local player's summon is about to be spawned by its spawner. Returns true when the spawn was sent to
        /// the host and the local one must not run. False leaves vanilla alone: not a linked client, not the local
        /// player's shot, or no level context to address the request with.
        /// </summary>
        public static bool TryRouteClientSummon(byte kind, Unit? owner, Vector3 position, Vector3 normal, float damage, float scale, float weaponScaledRpm)
        {
            try
            {
                if (NetGameplaySyncBridge.BossMode != NetMode.Client || !NetLinkState.ClientLinked) return false;
                var gm = GameManager.Instance;
                if (gm == null || owner == null || !ReferenceEquals(owner, gm.PlayerUnit)) return false;
                if (!NetBossEncounterManager.TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) return false;

                var req = new NetSummonSpawnRequest
                {
                    Kind = kind, Position = position, Normal = normal, Damage = damage, Scale = scale, WeaponScaledRpm = weaponScaledRpm,
                    ChapterName = chap, LevelIndex = lvl, HasLevelSeed = hasSeed, LevelSeed = seed,
                };
                NetGameplaySyncBridge.SendSummonSpawnRequest(req);
                _clientRouted++;
                if (LogOn) Plugin.Log.Info($"[Summons] client asked the host for a summon {req.ToCompact()}");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[Summons] route failed, spawning locally: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// CLIENT: this end's player hit a mirrored Teslacold. Vanilla sets a Teslacold off when a player's hit reaches it
        /// (<c>ReceiveAttack</c>); the host's is the real one, so the host is asked to, and the mirror plays the death
        /// when the host's is gone. True when the request was sent.
        /// </summary>
        public static bool TryRouteSetOffTeslacold(Teslacold mirror, DamageSourceData source, float damage)
        {
            try
            {
                if (NetGameplaySyncBridge.BossMode != NetMode.Client || !NetLinkState.ClientLinked || mirror == null) return false;
                var gm = GameManager.Instance;
                if (gm == null || source.sourceUnit == null || !ReferenceEquals(source.sourceUnit, gm.PlayerUnit) || !(damage > 0f)) return false;
                Unit? unit = mirror.GetComponent<Unit>();
                if (unit == null || _dyingMirrors.Contains(unit)) return false;
                if (_setOffSent.Contains(unit)) return true; // asked once already; the host's removal follows
                if (!NetGameplayProbeManager.TryGetClientPuppetBinding(unit, out int hostIdx, out _)) return false;
                if (!NetBossEncounterManager.TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) return false;

                var req = new NetSummonSpawnRequest
                {
                    Kind = KindSetOffTeslacold, TargetHostSpawnIndex = hostIdx, Position = unit.transform.position, Normal = Vector3.up,
                    ChapterName = chap, LevelIndex = lvl, HasLevelSeed = hasSeed, LevelSeed = seed,
                };
                NetGameplaySyncBridge.SendSummonSpawnRequest(req);
                if (_setOffSent.Count > 64) _setOffSent.RemoveWhere(u => u == null);
                _setOffSent.Add(unit);
                if (LogOn) Plugin.Log.Info($"[Summons] client set off a Teslacold {req.ToCompact()}");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[Summons] set-off route failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // ================================================================== host side

        // Per-peer token bucket. A Teslacold spawner allows a burst of electricMaxTeslasActive (15) per 0.2 s and a
        // shotgun's pellets can each land a snake, so the bucket is generous; it only stops a flood.
        private const float BucketCapacity = 40f;
        private const float BucketRefillPerSecond = 20f;
        private static readonly Dictionary<string, (float Tokens, float At)> _buckets = new Dictionary<string, (float, float)>();

        /// <summary>A shot's spawner gives up past the environment's NPC detection distance from the shooter; the
        /// request's place is checked against that, from the stand-in, with room for the stand-in lagging behind.</summary>
        private const float PositionSlack = 15f;

        private const float MaxScale = 20f;
        private const float MaxWeaponScaledRpm = 20f;

        public static void HostHandleRequest(string peerId, NetSummonSpawnRequest req)
        {
            try
            {
                if (NetGameplaySyncBridge.BossMode != NetMode.Host || req == null || string.IsNullOrEmpty(peerId)) return;

                Unit? standIn = FindStandIn(peerId);
                string? reason = null;
                if (req.Kind != KindCryoSnakes && req.Kind != KindTeslacold && req.Kind != KindSetOffTeslacold) reason = "unknown kind";
                else if (!IsHostLevelLive() || !IsHostInLevel(req)) reason = "not in the host's level";
                else if (standIn == null) reason = "no stand-in"; // the summon would take no side
                else if (!IsNearStandIn(standIn, req.Position)) reason = "too far from the player";
                else if (!TakeToken(peerId)) reason = "too many";
                if (reason != null)
                {
                    _hostRejected++;
                    if (LogOn) Plugin.Log.Info($"[Summons] host refused a summon for peer={peerId} {req.ToCompact()}: {reason}");
                    return;
                }

                if (req.Kind == KindSetOffTeslacold) { HostSetOff(peerId, standIn!, req.TargetHostSpawnIndex); return; }

                float damage = Mathf.Clamp(req.Damage, 0f, RemoteHitResolver.MaxHitDamage);
                float scale = Mathf.Clamp(req.Scale, 0f, MaxScale);
                float rpm = Mathf.Clamp(req.WeaponScaledRpm, 0f, MaxWeaponScaledRpm);
                Vector3 normal = req.Normal.sqrMagnitude > 1e-6f ? req.Normal.normalized : Vector3.up;

                if (req.Kind == KindTeslacold && IsTeslacoldNear(req.Position)) return; // vanilla's spawner skips it too

                HostSpawn(req.Kind, req.Position, normal, damage, scale, rpm, peerId);
            }
            catch (Exception ex) { Plugin.Log.Warn($"[Summons] HostHandleRequest failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static async void HostSpawn(byte kind, Vector3 position, Vector3 normal, float damage, float scale, float rpm, string peerId)
        {
            try
            {
                var gm = GameManager.Instance;
                if (gm == null) return;
                UnitSO so = (kind == KindTeslacold ? UnitIds.Teslacold : UnitIds.CryoSnakes).GetAsset();
                if (so == null) return;

                // Same call and rotation as the vanilla spawners (a snake passes none).
                Quaternion rotation = kind == KindTeslacold ? Quaternion.FromToRotation(Vector3.up, normal) : default;
                System.Threading.Tasks.Task<Unit> spawn;
                HostSpawnDepth++;
                try { spawn = so.SpawnUnitAsync(gm, position, rotation); }
                finally { HostSpawnDepth--; }

                Unit unit = await spawn;
                if (unit == null) return;

                // The stand-in may have been rebuilt while the unit loaded; the current one is the shooter.
                Unit? standIn = FindStandIn(peerId);
                if (standIn == null)
                {
                    // Taking no side, it would fight everyone. Gone again at once; its removal reaches the clients.
                    UnityEngine.Object.Destroy(unit.gameObject);
                    Plugin.Log.Warn($"[Summons] peer={peerId} lost its stand-in while its summon spawned; removed it");
                    return;
                }

                if (kind == KindTeslacold)
                {
                    var tesla = unit.GetComponent<Teslacold>();
                    if (tesla != null) tesla.InitiateTeslacold(standIn, damage, scale, rpm);
                }
                else
                {
                    var npc = unit as Npc;
                    var endless = EndlessModeManager.Instance;
                    if (endless != null && npc != null) endless.AddCompanion(npc);
                    var snake = unit.GetComponent<CryoSnakes>();
                    if (snake != null) snake.InitiateSnake(standIn, damage, scale, rpm);
                }
                _hostSpawned++;
                if (LogOn) Plugin.Log.Info($"[Summons] host spawned {(kind == KindTeslacold ? "Teslacold" : "Cryo Snakes")} for peer={peerId} at ({position.x:F1},{position.y:F1},{position.z:F1})");
            }
            catch (Exception ex) { Plugin.Log.Warn($"[Summons] host spawn failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>HOST: a client's shot hit its mirror of this Teslacold. What a player's hit does to it in vanilla
        /// (<c>ReceiveAttack</c> → <c>Die</c>), on the host's, which a player can reach from where its stand-in is.</summary>
        private static void HostSetOff(string peerId, Unit standIn, int hostIdx)
        {
            Teslacold? tesla = null;
            if (hostIdx > 0 && NetGameplayProbeManager.TryGetRuntimeObjectForSpawnIndex(hostIdx, out object? obj) && obj is Component c && c != null)
                tesla = c.GetComponent<Teslacold>();
            string? reason = null;
            if (tesla == null || _teslaDie == null) reason = "no Teslacold at that index";
            else if (!IsNearStandIn(standIn, tesla.transform.position)) reason = "too far from the player";
            if (reason != null)
            {
                _hostRejected++;
                if (LogOn) Plugin.Log.Info($"[Summons] host refused to set off a Teslacold for peer={peerId} idx={hostIdx}: {reason}");
                return;
            }
            _teslaDie!.Invoke(tesla, null);
            if (LogOn) Plugin.Log.Info($"[Summons] host set off Teslacold idx={hostIdx} for peer={peerId}");
        }

        private static bool TakeToken(string peerId)
        {
            float now = Time.realtimeSinceStartup;
            if (!_buckets.TryGetValue(peerId, out var b)) b = (BucketCapacity, now);
            float tokens = Mathf.Min(BucketCapacity, b.Tokens + (now - b.At) * BucketRefillPerSecond);
            bool ok = tokens >= 1f;
            if (ok) tokens -= 1f;
            if (_buckets.Count > 64) _buckets.Clear();
            _buckets[peerId] = (tokens, now);
            return ok;
        }

        private static bool IsNearStandIn(Unit standIn, Vector3 position)
        {
            float range = 100f;
            try
            {
                var env = GameManager.Instance != null ? GameManager.Instance.currentEnvironment : null;
                if (env != null) range = env.npcDetectionDistance;
            }
            catch { }
            float max = range + PositionSlack;
            return (standIn.transform.position - position).sqrMagnitude <= max * max;
        }

        private static bool IsTeslacoldNear(Vector3 position)
        {
            const float Radius = 2f; // TeslacoldSpawner.InitiateSpawn
            var living = Teslacold.livingTeslacolds;
            if (living == null) return false;
            for (int i = 0; i < living.Count; i++)
                if (living[i] != null && (living[i].transform.position - position).sqrMagnitude < Radius * Radius) return true;
            return false;
        }

        private static bool IsHostLevelLive()
        {
            var gm = GameManager.Instance;
            if (gm == null) return false;
            var state = gm.gameState;
            return state != GameState.Loading && state != GameState.Uninitialized;
        }

        private static bool IsHostInLevel(NetSummonSpawnRequest req)
        {
            if (!NetBossEncounterManager.TryGetRunContext(out string chap, out int lvl, out bool hasSeed, out int seed)) return false;
            if (!string.Equals(chap, req.ChapterName, StringComparison.Ordinal) || lvl != req.LevelIndex) return false;
            return hasSeed == req.HasLevelSeed && (!hasSeed || seed == req.LevelSeed);
        }

        private static Unit? FindStandIn(string peerId)
        {
            object? ghost;
            lock (RemotePlayerRegistryManager.GhostUnitsByPeer)
                RemotePlayerRegistryManager.GhostUnitsByPeer.TryGetValue(peerId, out ghost);
            return ghost is Unit unit && unit != null ? unit : null;
        }

        // ================================================================== whose summon (host)

        // Kept by reference and past the summon's life (about 30 s): a projectile it fired is still in the air after it is
        // destroyed, and a destroyed object's instance id reads 0. Dropped by age whenever one is added.
        private struct Owner { public Unit Summon; public string? PeerId; public float At; }
        private static readonly List<Owner> _owners = new List<Owner>();
        private const float KeepSeconds = 90f;

        // HOST: summons spawned but not initialised yet, with the runtime spawn to send once they are. Dropped by age (a
        // summon HostSpawn discards is never initialised).
        private struct Held { public Unit Summon; public NetRuntimeSpawn Msg; public float At; }
        private static readonly List<Held> _held = new List<Held>();
        private const float HoldSeconds = 10f;

        /// <summary>HOST: hold a summon's runtime spawn until its init (<see cref="OnInitiated"/>) gives the values the
        /// mirror is set up with. False sends it now.</summary>
        public static bool HoldUntilInitiated(object spawned, NetRuntimeSpawn msg)
        {
            if (NetGameplaySyncBridge.BossMode != NetMode.Host || !(spawned is Unit unit) || unit == null) return false;
            float now = Time.realtimeSinceStartup;
            _held.RemoveAll(h => h.Summon == null || now - h.At > HoldSeconds);
            _held.Add(new Held { Summon = unit, Msg = msg, At = now });
            return true;
        }

        /// <summary>HOST: a summon's init ran with <paramref name="shootingOwner"/> as its shooter — the host's player, or a
        /// client's stand-in (HostSpawn). Its held runtime spawn goes out now with the init values, and whose it is is
        /// remembered.</summary>
        public static void OnInitiated(Component summon, Unit? shootingOwner, float damage, float scale, float rpm)
        {
            if (NetGameplaySyncBridge.BossMode != NetMode.Host || summon == null) return;
            var unit = summon.GetComponent<Unit>();
            if (unit == null) return;

            for (int i = 0; i < _held.Count; i++)
            {
                if (!ReferenceEquals(_held[i].Summon, unit)) continue;
                NetRuntimeSpawn msg = _held[i].Msg;
                _held.RemoveAt(i);
                msg.HasSummonInit = true;
                msg.SummonDamage = damage; msg.SummonScale = scale; msg.SummonRpm = rpm;
                msg.Position = unit.transform.position;
                msg.Rotation = unit.transform.rotation;
                msg.RotationY = msg.Rotation.eulerAngles.y;
                RuntimeSpawnManager.SendHostRuntimeSpawn(unit, msg);
                break;
            }
            if (shootingOwner == null) return;

            string? peerId = null;
            var gm = GameManager.Instance;
            if (gm == null || !ReferenceEquals(shootingOwner, gm.PlayerUnit))
            {
                lock (RemotePlayerRegistryManager.GhostUnitsByPeer)
                    foreach (var kv in RemotePlayerRegistryManager.GhostUnitsByPeer)
                        if (ReferenceEquals(kv.Value, shootingOwner)) { peerId = kv.Key; break; }
                if (peerId == null) return; // neither the host's player nor a stand-in
            }

            float now = Time.realtimeSinceStartup;
            _owners.RemoveAll(o => now - o.At > KeepSeconds);
            _owners.Add(new Owner { Summon = unit, PeerId = peerId, At = now });
        }

        /// <summary>HOST: whether <paramref name="unit"/> is a player's summon, alive or not. <paramref name="peerId"/> is
        /// the client it was cast for, or null for the host's own player.</summary>
        public static bool TryGetOwnerPeer(Unit? unit, out string? peerId)
        {
            peerId = null;
            if (ReferenceEquals(unit, null)) return false;
            for (int i = 0; i < _owners.Count; i++)
                if (ReferenceEquals(_owners[i].Summon, unit)) { peerId = _owners[i].PeerId; return true; }
            return false;
        }

        // ================================================================== client presentation

        // Mirrors on this client, by unit. Destroyed ones compare equal to null and are pruned as they are met.
        private static readonly HashSet<Unit> _clientMirrors = new HashSet<Unit>();

        /// <summary>CLIENT: whether this unit is a mirror of a host summon.</summary>
        public static bool IsClientMirror(Unit? unit) => unit != null && _clientMirrors.Contains(unit);

        /// <summary>CLIENT: whether this summon behaviour belongs to a mirror of a host summon.</summary>
        public static bool IsClientMirror(Component? behaviour)
            => behaviour != null && _clientMirrors.Contains(behaviour.GetComponent<Unit>());

        /// <summary>
        /// CLIENT: a mirrored summon. The game's own init runs on it with this end's player as the shooter and the values
        /// the host's was initialised with, as on the end that cast it: it plays the rise from the ground (without it the
        /// model stays under the floor), the loop sound, takes the side the host's takes (the player's; a Teslacold too
        /// since game 1.1, which before kept its own), and lets a Teslacold arc to its neighbours with the host's
        /// strength. What would change the world stays the host's: the mirror dies only when
        /// the host's summon is gone (<see cref="TryPlayMirrorDeath"/>), its explosion does no damage, and what its arcs
        /// or spit apply reaches this end's player only (UnitStatusPatches). A snake's spit carries no damage here: the
        /// host's snake does the damage.
        /// </summary>
        public static void ApplyClientSummonPresentation(object spawned, NetRuntimeSpawn? msg)
        {
            try
            {
                if (spawned is not Unit unit || unit == null) return;
                var gm = GameManager.Instance;
                Unit? self = gm != null ? gm.PlayerUnit : null;
                if (_clientMirrors.Count > 64) _clientMirrors.RemoveWhere(u => u == null);
                _clientMirrors.Add(unit); // first: the init below may already reach a patched method

                bool init = msg != null && msg.HasSummonInit;
                float damage = init ? Mathf.Clamp(msg!.SummonDamage, 0f, RemoteHitResolver.MaxHitDamage) : 0f;
                float scale = init ? Mathf.Clamp(msg!.SummonScale, 0f, 20f) : 1f;
                float rpm = init ? Mathf.Clamp(msg!.SummonRpm, 0f, 20f) : 1f;
                var snake = unit.GetComponent<CryoSnakes>();
                if (snake != null) snake.InitiateSnake(self, 0f, scale, rpm);
                else
                {
                    var tesla = unit.GetComponent<Teslacold>();
                    if (tesla != null)
                    {
                        // Since game 1.1 a Teslacold takes its shooter's faction and arcs with it, so it cannot start
                        // without one. With no local player there is nothing to show it for: keep the mirror off; the
                        // host's removal then takes it away quietly (TryPlayMirrorDeath skips an inactive mirror).
                        if (self == null) { unit.gameObject.SetActive(false); return; }
                        tesla.InitiateTeslacold(self, damage, scale, rpm);
                    }
                }
                _clientMirrored++;
            }
            catch (Exception ex) { Plugin.Log.Warn($"[Summons] summon presentation failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        // Mirrors this end's player has set off, so the request goes once per mirror.
        private static readonly HashSet<Unit> _setOffSent = new HashSet<Unit>();

        // Mirrors the host has removed whose own death is playing; their Die is let through.
        private static readonly HashSet<Unit> _dyingMirrors = new HashSet<Unit>();
        private static readonly System.Reflection.MethodInfo? _snakeDie =
            HarmonyLib.AccessTools.Method(typeof(CryoSnakes), "Die", Type.EmptyTypes);
        private static readonly System.Reflection.MethodInfo? _teslaDie =
            HarmonyLib.AccessTools.Method(typeof(Teslacold), "Die", Type.EmptyTypes);

        private static readonly System.Reflection.FieldInfo? _gibSpawned =
            HarmonyLib.AccessTools.Field(typeof(Npc), "gibSpawned"); // declared on Npc, not Unit

        /// <summary>A Teslacold's own death (<c>Teslacold.Die</c>), as the game's cap on living Teslacolds calls it.</summary>
        public static void KillTeslacold(Teslacold tesla)
        {
            try { _teslaDie?.Invoke(tesla, null); }
            catch (Exception ex) { Plugin.Log.Warn($"[Summons] Teslacold death failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        /// <summary>CLIENT: whether this mirror's death was ordered by the host.</summary>
        public static bool IsDyingMirror(Component? behaviour)
            => behaviour != null && _dyingMirrors.Contains(behaviour.GetComponent<Unit>());

        /// <summary>
        /// CLIENT: the host's summon is gone (it destroys itself when it dies: its explosion, its gibs). A mirror plays
        /// that same death, the game's own <c>Die</c>, which removes it the same way, so the explosion, the ice it leaves
        /// and the gibs show on this end too; the explosion does no damage here (SummonOwnerPatches), the host's did it.
        /// False when <paramref name="runtimeObject"/> is not a live mirror, and the caller removes it quietly.
        /// </summary>
        public static bool TryPlayMirrorDeath(object? runtimeObject)
        {
            try
            {
                if (!(runtimeObject is Unit unit) || unit == null || !_clientMirrors.Contains(unit)) return false;
                if (!unit.gameObject.activeInHierarchy) return false; // a snake's death runs as a coroutine
                Component? behaviour = unit.GetComponent<CryoSnakes>();
                System.Reflection.MethodInfo? die = _snakeDie;
                if (behaviour == null) { behaviour = unit.GetComponent<Teslacold>(); die = _teslaDie; }
                if (behaviour == null || die == null) return false;
                if (_dyingMirrors.Count > 64) _dyingMirrors.RemoveWhere(u => u == null);
                _dyingMirrors.Add(unit);
                die.Invoke(behaviour, null);
                // A Teslacold's death removes it at once (its gibs destroy it); one that could not gib is removed quietly.
                if (die == _teslaDie && _gibSpawned != null && !(_gibSpawned.GetValue(unit) is bool gibbed && gibbed)) return false;
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[Summons] mirror death failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }
    }
}
