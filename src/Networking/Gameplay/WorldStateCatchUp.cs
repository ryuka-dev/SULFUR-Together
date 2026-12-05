using System;
using System.Collections.Generic;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// RJ-4: the level's own objects as the host has them, for a client that arrives in the level late.
    /// <para>HOST: <see cref="Build"/> asks each object's sync manager for what has changed (a door opened, a gate's state,
    /// a room trigger's doors, a crypt challenge completed, a chest or searchable looted). The arrival trigger
    /// (<c>NetService.TryLevelArrivalCatchUp</c>) sends it once per client and level instance.</para>
    /// <para>CLIENT: <see cref="Apply"/> hands each entry to its manager. An entry whose object this end has not built yet,
    /// or whose room is switched off (an animator in an inactive room drops what it is told), waits and is tried again
    /// once a second until it applies or the level changes.</para>
    /// </summary>
    internal static class WorldStateCatchUp
    {
        private const float RetryInterval = 1f;
        private static readonly List<NetWorldStateCatchUp.Entry> _waiting = new List<NetWorldStateCatchUp.Entry>();
        private static float _nextRetryAt;

        // ----------------------------------------------------------------- host

        public static NetWorldStateCatchUp Build()
        {
            var m = new NetWorldStateCatchUp();
            Add(m, NetWorldStateCatchUp.EntryKind.OpenableDoor, OpenableDoorSyncManager.BuildCatchUp());
            Add(m, NetWorldStateCatchUp.EntryKind.DoorBlocker, DoorBlockerSyncManager.BuildCatchUp());
            foreach (var g in GateSyncManager.BuildCatchUp())
                m.Entries.Add(new NetWorldStateCatchUp.Entry { Kind = NetWorldStateCatchUp.EntryKind.Gate, Position = g.Key, Closed = g.Value });
            foreach (var t in TriggerDoorSyncManager.BuildCatchUp())
                m.Entries.Add(new NetWorldStateCatchUp.Entry { Kind = NetWorldStateCatchUp.EntryKind.TriggerDoors, Position = t.TriggerPos, Doors = t.Doors });
            Add(m, NetWorldStateCatchUp.EntryKind.CryptCompleted, CryptChallengeSyncManager.BuildCatchUp());
            Add(m, NetWorldStateCatchUp.EntryKind.ChestOpened, ChestSyncManager.BuildCatchUp());
            Add(m, NetWorldStateCatchUp.EntryKind.LootableTriggered, LootableSyncManager.BuildCatchUp());
            return m;
        }

        private static void Add(NetWorldStateCatchUp m, NetWorldStateCatchUp.EntryKind kind, List<Vector3> positions)
        {
            foreach (var p in positions) m.Entries.Add(new NetWorldStateCatchUp.Entry { Kind = kind, Position = p });
        }

        /// <summary>For the host's log: how many entries of each kind.</summary>
        public static string Describe(NetWorldStateCatchUp m)
        {
            var counts = new SortedDictionary<NetWorldStateCatchUp.EntryKind, int>();
            foreach (var e in m.Entries) counts[e.Kind] = counts.TryGetValue(e.Kind, out int c) ? c + 1 : 1;
            var parts = new List<string>();
            foreach (var kv in counts) parts.Add($"{kv.Key}={kv.Value}");
            return string.Join(" ", parts);
        }

        // ----------------------------------------------------------------- client

        public static void Apply(NetWorldStateCatchUp m)
        {
            int applied = 0, waiting = 0;
            foreach (var e in m.Entries)
            {
                if (TryApply(e)) applied++;
                else { _waiting.Add(e); waiting++; }
            }
            _nextRetryAt = Time.realtimeSinceStartup + RetryInterval;
            NetLogger.Info($"[CatchUp] world state: {m.Entries.Count} change(s) on the host ({Describe(m)}), applied {applied} here, {waiting} waiting for their room");
        }

        /// <summary>Per frame: retry the entries still waiting, once a second. Client only.</summary>
        public static void Tick()
        {
            if (_waiting.Count == 0) return;
            if (NetConfig.GetMode() != NetMode.Client) { _waiting.Clear(); return; }
            float now = Time.realtimeSinceStartup;
            if (now < _nextRetryAt) return;
            _nextRetryAt = now + RetryInterval;
            for (int i = _waiting.Count - 1; i >= 0; i--)
            {
                var e = _waiting[i];
                if (!TryApply(e)) continue;
                _waiting.RemoveAt(i);
                NetLogger.Info($"[CatchUp] world state: applied {e.Kind} at {e.Position:F1} now that its room is here ({_waiting.Count} still waiting)");
            }
        }

        /// <summary>Level change: what was waiting belongs to the level that is gone.</summary>
        public static void Clear() => _waiting.Clear();

        /// <summary>A gate's state arrived live: an entry still waiting for that gate is older than it, and takes its
        /// state (a gate is the one kind that goes both ways; the live message is lost here while the gate's room is
        /// switched off).</summary>
        public static void NoteLiveGateState(Vector3 position, bool closed)
        {
            foreach (var e in _waiting)
                if (e.Kind == NetWorldStateCatchUp.EntryKind.Gate && (e.Position - position).sqrMagnitude <= LiveMatchEpsilon * LiveMatchEpsilon)
                    e.Closed = closed;
        }

        private const float LiveMatchEpsilon = 0.75f;

        /// <summary>True when the entry is applied, or there is nothing left to do for it here.</summary>
        private static bool TryApply(NetWorldStateCatchUp.Entry e)
        {
            try
            {
                switch (e.Kind)
                {
                    case NetWorldStateCatchUp.EntryKind.OpenableDoor:      return OpenableDoorSyncManager.TryApplyCatchUp(e.Position);
                    case NetWorldStateCatchUp.EntryKind.DoorBlocker:       return DoorBlockerSyncManager.TryApplyCatchUp(e.Position);
                    case NetWorldStateCatchUp.EntryKind.Gate:              return GateSyncManager.TryApplyCatchUp(e.Position, e.Closed);
                    case NetWorldStateCatchUp.EntryKind.TriggerDoors:      return TriggerDoorSyncManager.TryApplyCatchUp(e.Position, e.Doors);
                    case NetWorldStateCatchUp.EntryKind.CryptCompleted:    return CryptChallengeSyncManager.TryApplyCatchUp(e.Position);
                    case NetWorldStateCatchUp.EntryKind.ChestOpened:       return ChestSyncManager.TryApplyCatchUp(e.Position);
                    case NetWorldStateCatchUp.EntryKind.LootableTriggered: return LootableSyncManager.TryApplyCatchUp(e.Position);
                }
            }
            catch (Exception ex) { NetLogger.Warn($"[CatchUp] world state: {e.Kind} at {e.Position:F1} failed: {ex.Message}"); }
            return true; // an unknown kind or a failure is not retried
        }
    }
}
