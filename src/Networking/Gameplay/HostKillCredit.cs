using System;
using System.Collections.Generic;
using PerfectRandom.Sulfur.Core.Units;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// GU111-10 (HOST): on the host, <c>Unit.damagedByPlayer</c> means "the host player's side damaged this enemy".
    ///
    /// <para>Vanilla sets the flag in three places (<c>Unit.ReceiveDamage</c> for a player-faction source,
    /// <c>RegisterAppliedStatus(EntityAttribute, Unit)</c> for a negative status of a player-faction owner,
    /// <c>RegisterReceivedDamage</c> for an <c>isPlayer</c> source), and <c>Npc.GiveExperience</c> reads it to give the
    /// kill's weapon XP to the local player's weapons. On the host a client's summons fight as player-faction units and a
    /// client's statuses tick with its stand-in as the applier, so without this every such kill credited the host's
    /// weapon. <c>KillCreditPatches</c> routes each of the three writes through <see cref="SetDamagedByPlayer"/> with the
    /// source unit in hand: a source that is a client's (<see cref="HostDamageAttribution.TryGetRemotePeer"/>) records a
    /// credit for that client here and leaves the flag as it is; every other write is vanilla. Vanilla
    /// <c>GiveExperience</c> then credits the host only for the host's own contribution, with no patch of its own.</para>
    ///
    /// <para>A client's hit the host is settling is not handled here: <see cref="RemoteHitResolver"/> owns the flag
    /// inside a settlement and puts it back itself; it records its peer here when the hit kills.</para>
    ///
    /// <para>The credits travel with the death (<c>NetGameplayDeathEvent.CreditPeerIds</c>); a credited client
    /// distributes the kill's XP on its own copy. A dying enemy's status cloud is given to the last credited client's
    /// stand-in when the host did not contribute (<see cref="DeathCloudOwner"/>), as vanilla gives it to the player.</para>
    ///
    /// <para>Lifetime: an entry is added on the first credit, read by the death mirror and the death cloud, and dropped
    /// when <c>Npc.Die</c> returns with the unit dead, when the host removes the unit (RM-1), on level and session reset,
    /// and by the prune of destroyed units. Keyed by reference, so a destroyed enemy is still found.</para>
    /// </summary>
    // Executes on: Host
    internal static class HostKillCredit
    {
        /// <summary>Most clients credited for one enemy: the death event's wire bound.</summary>
        public const int MaxCreditPeers = NetGameplayDeathEvent.MaxCreditPeers;

        private const int PruneAbove = 256;

        // The credited clients of each enemy, in the order of their latest credit (last = most recent).
        private static readonly Dictionary<Unit, List<string>> _credits = new Dictionary<Unit, List<string>>(UnitByReferenceComparer.Instance);
        private static readonly Stack<List<string>> _spareLists = new Stack<List<string>>();
        private static readonly List<Unit> _pruneScratch = new List<Unit>();

        /// <summary>Replaces each of vanilla's <c>damagedByPlayer = true</c> writes (see <c>KillCreditPatches</c>).
        /// Never throws: on any failure it does what vanilla would.</summary>
        public static void SetDamagedByPlayer(Unit self, bool value, Unit? source)
        {
            try
            {
                // A player-faction Npc (a summon caught in a client's explosion) is not an enemy whose kill earns XP, and a
                // corpse a client's status or Teslacold still hits earns nothing more (its credit went out with its death).
                // The writers run before the hit's damage, so the killing hit still finds the enemy alive.
                if (value && NetGameplaySyncBridge.IsHost && self is Npc && self.IsAlive && !RemoteHitResolver.IsResolving
                    && !self.IsPlayerFaction && HostDamageAttribution.TryGetRemotePeer(source, out string peerId))
                {
                    Record(self, peerId);
                    return;
                }
            }
            catch { }
            self.damagedByPlayer = value;
        }

        /// <summary>Note that <paramref name="peerId"/>'s side damaged <paramref name="unit"/>.</summary>
        public static void Record(Unit? unit, string? peerId)
        {
            if (ReferenceEquals(unit, null) || string.IsNullOrEmpty(peerId)) return;
            if (!_credits.TryGetValue(unit!, out var peers))
            {
                if (_credits.Count >= PruneAbove) Prune();
                peers = _spareLists.Count > 0 ? _spareLists.Pop() : new List<string>(2);
                _credits[unit!] = peers;
            }
            int at = IndexOf(peers, peerId!);
            if (at >= 0 && at == peers.Count - 1) return;   // already the most recent: the per-hit path ends here
            if (at >= 0) peers.RemoveAt(at);
            else if (peers.Count >= MaxCreditPeers) peers.RemoveAt(0);
            peers.Add(peerId!);
            if (at < 0 && Plugin.Cfg.LogWeaponXpCredit.Value)
                NetLogger.Info($"[WeaponXp] GU111-10 host: {SafeName(unit!)} credited to {peerId} (its summon or status), not the host");
        }

        /// <summary>The clients credited for <paramref name="unit"/>, oldest first; empty when none. Does not drop the
        /// entry: the dying unit's death cloud still reads it.</summary>
        public static string[] GetCredits(Unit? unit)
        {
            if (ReferenceEquals(unit, null) || !_credits.TryGetValue(unit!, out var peers) || peers.Count == 0)
                return Array.Empty<string>();
            return peers.ToArray();
        }

        /// <summary>Drop <paramref name="unit"/>'s entry (it died, or the host removed it).</summary>
        public static void Forget(Unit? unit)
        {
            if (ReferenceEquals(unit, null) || !_credits.TryGetValue(unit!, out var peers)) return;
            _credits.Remove(unit!);
            Recycle(peers);
        }

        /// <summary>The owner a dying unit's <c>StatusExplosion</c> gets. Vanilla gives it to the local player when
        /// <c>damagedByPlayer</c> is set, else to the unit's owner or itself. When a client's side alone damaged the
        /// unit (the flag stayed clear because of it), the cloud is that client's stand-in. With no stand-in (the
        /// client is downed or between scenes) it keeps vanilla's owner: the host's player would make every enemy the
        /// cloud finishes the host's kill.</summary>
        public static Unit? DeathCloudOwner(Unit? dying, Unit? vanillaOwner)
        {
            try
            {
                if (!NetGameplaySyncBridge.IsHost || !(dying is Npc) || dying.damagedByPlayer) return vanillaOwner;
                if (!_credits.TryGetValue(dying, out var peers) || peers.Count == 0) return vanillaOwner;
                string peerId = peers[peers.Count - 1];
                Unit? standIn = RemoteHitResolver.ResolvePeerUnit(peerId);
                if (Plugin.Cfg.LogWeaponXpCredit.Value)
                    NetLogger.Info($"[WeaponXp] GU111-10 host: death cloud of {SafeName(dying)} owned by {(standIn != null ? peerId + "'s stand-in" : "vanilla's owner (" + peerId + " has no stand-in)")}");
                return standIn ?? vanillaOwner;
            }
            catch { return vanillaOwner; }
        }

        /// <summary>Level or session teardown.</summary>
        public static void ResetSession()
        {
            foreach (var kv in _credits) Recycle(kv.Value);
            _credits.Clear();
        }

        private static void Prune()
        {
            _pruneScratch.Clear();
            foreach (var kv in _credits)
                if (kv.Key == null) _pruneScratch.Add(kv.Key!); // destroyed (Unity null); the reference still keys the entry
            for (int i = 0; i < _pruneScratch.Count; i++) Forget(_pruneScratch[i]);
            _pruneScratch.Clear();
        }

        private static void Recycle(List<string> peers)
        {
            peers.Clear();
            if (_spareLists.Count < 32) _spareLists.Push(peers);
        }

        private static int IndexOf(List<string> peers, string peerId)
        {
            for (int i = 0; i < peers.Count; i++)
                if (string.Equals(peers[i], peerId, StringComparison.Ordinal)) return i;
            return -1;
        }

        private static string SafeName(UnityEngine.Object o)
        {
            try { return o != null ? o.name : "destroyed unit"; } catch { return "?"; }
        }
    }
}
