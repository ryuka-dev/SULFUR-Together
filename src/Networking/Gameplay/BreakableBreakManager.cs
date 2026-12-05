using System;
using System.Collections.Generic;
using UnityEngine;
using PerfectRandom.Sulfur.Core.Units;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// Phase 5.7-BR in-scene destructible (Breakable) sync — peer-authoritative EFFECT mirror.
    /// <para>Each peer breaks its OWN destructibles for real (its real bullet/physics/explosion → Unit.ReceiveDamage →
    /// Breakable.Die). When that happens we broadcast a break event keyed by the breakable's deterministic spawn
    /// position. Receivers find the matching still-alive local Breakable and call <c>Break()</c>, mirroring the EFFECT
    /// (shatter / sound / onBreakEvents / child cascade / loot / destroy) so the world stays consistent on every screen.</para>
    /// <para>Remote players' replayed visual bullets (WS-1) carry no damage and never break anything themselves; this
    /// channel is what propagates the destruction. Loot stays per-peer (loot is not networked — same as enemy deaths).</para>
    /// </summary>
    internal static class BreakableBreakManager
    {
        // Alive registered breakables → their SPAWN position (recorded at Start, before any physics movement).
        private static readonly Dictionary<Breakable, Vector3> _registry = new Dictionary<Breakable, Vector3>();

        // True while we are applying a mirrored break locally — the Die prefix must NOT re-broadcast it (would echo).
        private static bool _applyingMirror;

        // Breakables we've already broadcast a break for (avoid a second send if Die runs twice).
        private static readonly HashSet<Breakable> _broadcasted = new HashSet<Breakable>();

        private static int _captureSeq;

        // Breakables a companion mod has claimed as its own (by instance id, so nothing is kept alive). ST neither
        // broadcasts their destruction nor offers them as the local match for somebody else's — a mod that creates
        // destructibles at runtime replicates them itself, and the position key this channel matches on cannot tell
        // one of a heap of them from another.
        private static readonly HashSet<int> _external = new HashSet<int>();

        // Max distance (m) between an incoming spawn-position key and a local breakable's spawn position to count as a
        // match. Deterministic generation makes these near-identical; the slack absorbs float drift / minor divergence.
        internal const float MatchEpsilon = 0.75f;

        // SM-1: remote breaks that found no local breakable where a mine mirror was still loading, kept briefly. The
        // other end's mine can go off before this end's copy has finished spawning; the copy then asks here
        // (ConsumeUnmatchedBreakNear) instead of staying behind as a mine only this end has. A break with no mirror
        // loading there is not kept, so a stale record cannot discard a later mine laid on the same spot.
        private const float UnmatchedBreakTtl = 10f;
        private const int UnmatchedBreakMax = 32;
        private struct UnmatchedBreak { public Vector3 Position; public float At; }
        private static readonly List<UnmatchedBreak> _unmatched = new List<UnmatchedBreak>();

        // RJ-2: spawn-position keys of every destructible broken in this level instance on any end (this end's own
        // breaks and the ones mirrored here). The host sends them to a client that arrives in the level later.
        internal const int MaxBrokenRecorded = 4096;
        private static readonly List<Vector3> _brokenHere = new List<Vector3>();

        // RJ-2: keys from the host's catch-up that matched no destructible here yet: one whose Start has not run (its
        // room not switched on yet) takes its key out of here when it registers.
        private static readonly List<Vector3> _pendingCatchUp = new List<Vector3>();

        public static bool IsApplyingMirror => _applyingMirror;

        // ----------------------------------------------------------------- registry (Breakable.Start postfix)

        public static void Register(Breakable b)
        {
            if (b == null) return;
            try
            {
                if (IsExternal(b)) return;                                  // a mod's own; not ours to match
                Vector3 spawn = b.transform.position;
                _registry[b] = spawn;
                // RJ-2: broken on the host before this end had it. A sapper mine mirror still arriving there is a new
                // destructible on that spot, not the one that was broken.
                if (_pendingCatchUp.Count > 0 && !SapperMineSync.IsMirrorLoadingNear(spawn) && TakeNear(_pendingCatchUp, spawn))
                {
                    RemoveQuietly(b);
                    if (Plugin.Cfg.LogBreakableSync.Value)
                        NetLogger.Info($"[BreakableBreak] catch-up removed name={b.name} at {spawn} when it started ({_pendingCatchUp.Count} still waiting)");
                }
            }
            catch { }
        }

        /// <summary>API (see <c>SULFURTogether.Api.NetExternalDestructibles</c>): a mod claims this destructible.
        /// Also withdraws it from the live registry, since a runtime-created one has usually already joined.</summary>
        public static void ExcludeExternal(GameObject go)
        {
            if (go == null) return;
            try
            {
                _external.Add(go.GetInstanceID());
                var b = go.GetComponent<Breakable>();
                if (b != null) _registry.Remove(b);
            }
            catch { }
        }

        private static bool IsExternal(Breakable b)
        {
            if (_external.Count == 0 || b == null) return false;
            try { return _external.Contains(b.gameObject.GetInstanceID()); }
            catch { return false; }
        }

        // Called from the Die prefix (real OR mirrored break): the breakable is dying, so drop it from the live registry
        // so it can't be matched again. We deliberately KEEP its _broadcasted mark (cleared only on scene Clear) so a
        // second Die on the same instance never re-broadcasts.
        public static void Unregister(Breakable b)
        {
            if (b == null) return;
            try { _registry.Remove(b); }
            catch { }
        }

        // ----------------------------------------------------------------- capture (Breakable.Die prefix, real break)

        public static void CaptureLocalBreak(Breakable b)
        {
            try
            {
                if (_applyingMirror) return;                                // mirrored break — never re-broadcast
                if (ThrowableEffectManager.IsApplyingMirror) return;       // HZ-2: a mirrored throwable's spawn+break — not a real in-scene break
                if (!Plugin.Cfg.EnableBreakableSync.Value) return;
                if (!NetGameplaySyncBridge.IsSessionActive) return;        // skip all work in solo play
                if (b == null) return;
                if (IsExternal(b)) return;                                  // a mod's own; it replicates its own
                if (!_broadcasted.Add(b)) return;                          // already broadcast this breakable

                Vector3 key = ResolveSpawnPos(b);
                NoteBroken(key); // RJ-2

                bool byPlayer = false;
                try { byPlayer = b.damagedByPlayer; } catch { }
                var msg = new NetBreakableBreak
                {
                    Sequence = ++_captureSeq,
                    Position = key,
                    ByPlayer = byPlayer,
                };

                NetGameplaySyncBridge.ReportLocalBreakableBreak(msg);

                if (Plugin.Cfg.LogBreakableSync.Value)
                    NetLogger.Info($"[BreakableBreak] capture name={b.name} pos={key}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[BreakableBreak] capture failed: {ex.Message}");
            }
        }

        // ----------------------------------------------------------------- mirror (receiving peer)

        public static void ApplyRemoteBreak(NetBreakableBreak m)
        {
            try
            {
                if (!Plugin.Cfg.EnableBreakableSync.Value) return;
                if (m == null) return;
                NoteBroken(m.Position); // RJ-2: broken in this level whether or not this end has it

                Breakable target = FindMatch(m.Position);
                if (target == null)
                {
                    if (SapperMineSync.IsMirrorLoadingNear(m.Position)) NoteUnmatchedBreak(m.Position);
                    if (Plugin.Cfg.LogBreakableSync.Value)
                        NetLogger.Info($"[BreakableBreak] mirror peer={m.PeerId} no alive match near {m.Position}");
                    return;
                }

                // Guard so the resulting Die (and any cascade to child / linked breakables) does NOT re-broadcast.
                _applyingMirror = true;
                try { target.Break(); }
                finally { _applyingMirror = false; }

                if (Plugin.Cfg.LogBreakableSync.Value)
                    NetLogger.Info($"[BreakableBreak] mirror peer={m.PeerId} broke name={target.name} near {m.Position}");
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[BreakableBreak] mirror failed: {ex.Message}");
            }
        }

        // ----------------------------------------------------------------- catch-up (RJ-2)

        // Two reports of one destructible carry the same key, give or take float drift. Not MatchEpsilon: the parts of one
        // object (a table's Left, Mid and Right) are separate destructibles a few centimetres apart.
        private const float SameKeyEpsilon = 0.05f;
        // A waiting key and the destructible it names, generated from the same seed on both ends.
        private const float PendingKeyEpsilon = 0.1f;

        private static void NoteBroken(Vector3 key)
        {
            if (_brokenHere.Count >= MaxBrokenRecorded || HasSameKey(_brokenHere, key)) return;
            if (SapperMineSync.WasLaidAt(key)) return; // a mine is not part of the level a late client regenerates
            _brokenHere.Add(key);
        }

        /// <summary>Host: the spawn-position keys of the destructibles broken in this level instance so far.</summary>
        public static List<Vector3> BuildCatchUp() => new List<Vector3>(_brokenHere);

        /// <summary>
        /// Client: the destructibles the host's level had lost before this end arrived. Each is taken out of this world
        /// the way it would be gone after its break, without playing the break: no sound, no explosion, no loot, no
        /// break events (the host's world already had those; a barrel blowing up under a player who just arrived is not
        /// the same event). A key with no destructible here yet waits for one to register there.
        /// </summary>
        public static void ApplyCatchUp(NetBreakableCatchUp m)
        {
            try
            {
                if (!Plugin.Cfg.EnableBreakableSync.Value || m == null) return;
                int removed = 0, waiting = 0;
                foreach (var key in m.Positions)
                {
                    NoteBroken(key);
                    Breakable target = FindMatch(key);
                    if (target != null) { RemoveQuietly(target); removed++; continue; }
                    if (_pendingCatchUp.Count < MaxBrokenRecorded && !HasSameKey(_pendingCatchUp, key)) { _pendingCatchUp.Add(key); waiting++; }
                }
                NetLogger.Info($"[BreakableBreak] catch-up: {m.Positions.Count} broken on the host, removed {removed} here, {waiting} not started here yet");
            }
            catch (Exception ex) { NetLogger.Warn($"[BreakableBreak] catch-up failed: {ex.Message}"); }
        }

        /// <summary>What a break leaves behind, without the break: the object is gone (its child destructibles with it),
        /// and a wall that only breaks from explosions hands its room connectors to its parent first, as its Die does. A
        /// destructible that stays in place when broken has no quiet form, so it breaks the ordinary way.</summary>
        private static void RemoveQuietly(Breakable b)
        {
            _registry.Remove(b);
            _broadcasted.Add(b);
            if (DontDestroyOnBreak(b))
            {
                _applyingMirror = true;
                try { b.Break(); }
                finally { _applyingMirror = false; }
                return;
            }
            if (b.unitSO != null && b.unitSO.id == PerfectRandom.Sulfur.Core.UnitIds.OnlyBreaksFromExplosion)
            {
                foreach (var c in b.gameObject.GetComponentsInChildren<PerfectRandom.Sulfur.Core.LevelGeneration.Connector>())
                    c.transform.SetParent(b.gameObject.transform.parent, worldPositionStays: true);
            }
            UnityEngine.Object.Destroy(b.gameObject);
        }

        private static readonly HarmonyLib.AccessTools.FieldRef<Breakable, bool>? _dontDestroyOnBreak = TryFieldRef("dontDestroyOnBreak");

        private static HarmonyLib.AccessTools.FieldRef<Breakable, bool>? TryFieldRef(string name)
        {
            try { return HarmonyLib.AccessTools.FieldRefAccess<Breakable, bool>(name); }
            catch (Exception ex) { NetLogger.Warn($"[BreakableBreak] Breakable.{name} not found: {ex.Message}"); return null; }
        }

        // Unknown (field renamed): the ordinary break, which is right for either kind.
        private static bool DontDestroyOnBreak(Breakable b) => _dontDestroyOnBreak == null || _dontDestroyOnBreak(b);

        private static bool HasSameKey(List<Vector3> list, Vector3 key)
        {
            float maxSqr = SameKeyEpsilon * SameKeyEpsilon;
            for (int i = 0; i < list.Count; i++)
                if ((list[i] - key).sqrMagnitude <= maxSqr) return true;
            return false;
        }

        /// <summary>Take the key of this very destructible out of the list. Not the nearest within
        /// <see cref="MatchEpsilon"/>: the parts of one object register one by one, and a part registering first would take
        /// the key of its broken neighbour. Both ends generate the level from the same seed, so a destructible that has not
        /// started yet sits where the host's started.</summary>
        private static bool TakeNear(List<Vector3> list, Vector3 key)
        {
            int best = -1;
            float bestSqr = PendingKeyEpsilon * PendingKeyEpsilon;
            for (int i = 0; i < list.Count; i++)
            {
                float sqr = (list[i] - key).sqrMagnitude;
                if (sqr > bestSqr) continue;
                bestSqr = sqr;
                best = i;
            }
            if (best < 0) return false;
            list.RemoveAt(best);
            return true;
        }

        // ----------------------------------------------------------------- unmatched remote breaks (SM-1)

        private static void NoteUnmatchedBreak(Vector3 position)
        {
            float now = Time.realtimeSinceStartup;
            _unmatched.RemoveAll(u => now - u.At > UnmatchedBreakTtl);
            if (_unmatched.Count >= UnmatchedBreakMax) _unmatched.RemoveAt(0);
            _unmatched.Add(new UnmatchedBreak { Position = position, At = now });
        }

        /// <summary>SM-1: did another end break a destructible at this spawn position within the last few seconds while
        /// this end had none there? Consumes the record when it did.</summary>
        public static bool ConsumeUnmatchedBreakNear(Vector3 spawnPosition)
        {
            float now = Time.realtimeSinceStartup;
            float maxSqr = MatchEpsilon * MatchEpsilon;
            for (int i = _unmatched.Count - 1; i >= 0; i--)
            {
                if (now - _unmatched[i].At > UnmatchedBreakTtl) { _unmatched.RemoveAt(i); continue; }
                if ((_unmatched[i].Position - spawnPosition).sqrMagnitude > maxSqr) continue;
                _unmatched.RemoveAt(i);
                return true;
            }
            return false;
        }

        // ----------------------------------------------------------------- helpers

        private static Vector3 ResolveSpawnPos(Breakable b)
        {
            if (_registry.TryGetValue(b, out var pos)) return pos;
            try { return b.transform.position; } catch { return Vector3.zero; }
        }

        /// <summary>Nearest still-alive registered breakable within <see cref="MatchEpsilon"/> of the incoming key.</summary>
        private static Breakable FindMatch(Vector3 key)
        {
            Breakable best = null;
            float bestSqr = MatchEpsilon * MatchEpsilon;
            List<Breakable> dead = null;

            foreach (var kv in _registry)
            {
                Breakable b = kv.Key;
                if (b == null)                                  // destroyed by other means — schedule cleanup
                {
                    (dead ??= new List<Breakable>()).Add(b);
                    continue;
                }
                if (b.UnitState == UnitState.Dead) continue;

                float sqr = (kv.Value - key).sqrMagnitude;
                if (sqr <= bestSqr)
                {
                    bestSqr = sqr;
                    best = b;
                }
            }

            if (dead != null)
                foreach (var d in dead) _registry.Remove(d);

            return best;
        }

        // Scene change — drop stale registrations from the previous level.
        public static void Clear()
        {
            _registry.Clear();
            _broadcasted.Clear();
            _unmatched.Clear();
            _brokenHere.Clear();     // RJ-2
            _pendingCatchUp.Clear();
            SapperMineSync.ClearLevel(); // RJ-3
        }
    }
}
