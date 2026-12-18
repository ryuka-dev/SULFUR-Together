using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// HOST: whose damage a source unit stands for, for damage the host's game deals by itself (not a client's hit the
    /// host is settling, which <see cref="RemoteHitResolver"/> names). One answer shared by the run stats (RS-7/RS-8),
    /// the Endless XP attribution (EM-5c) and the kill credit (<see cref="HostKillCredit"/>), in this order:
    /// <list type="number">
    /// <item>a player's summon, alive or already destroyed (<see cref="SummonSyncManager.TryGetOwnerPeer"/>): the player
    /// it was cast for;</item>
    /// <item>a client's stand-in (<see cref="RemotePlayerRegistryManager.TryGetPeerOfStandIn"/>): a status a client
    /// applied through ST-1, a 1.1 Teslacold's death explosion, a death cloud of a client's kill;</item>
    /// <item>the host's own player, or damage the game marks <c>isPlayer</c>: the host.</item>
    /// </list>
    /// The stand-in comes before <c>isPlayer</c> because <see cref="RemoteHitResolver.RaiseStandInPlayerFlag"/> raises
    /// that flag on it for the length of a call. Everything else (environment, enemies, infighting) is nobody's.
    /// Units are compared by reference, so a destroyed summon or stand-in still resolves. Main thread only.
    /// </summary>
    // Executes on: Host
    internal static class HostDamageAttribution
    {
        /// <summary>Whose damage <paramref name="source"/> is. True with <paramref name="peerId"/> null for the host's
        /// side, true with a peer id for a client's side, false when it is nobody's.</summary>
        public static bool TryResolve(Unit? source, bool isPlayer, out string? peerId)
        {
            peerId = null;
            if (SummonSyncManager.TryGetOwnerPeer(source, out string? summoner)) { peerId = summoner; return true; }
            if (RemotePlayerRegistryManager.TryGetPeerOfStandIn(source, out string standInPeer)) { peerId = standInPeer; return true; }
            if (isPlayer) return true;
            if (ReferenceEquals(source, null)) return false;
            try
            {
                var gm = GameManager.Instance;
                if (gm != null && ReferenceEquals(source, gm.PlayerUnit)) return true;
            }
            catch { }
            return false;
        }

        /// <summary>The client whose side <paramref name="source"/> is, or false for the host's side and for nobody's.
        /// The host's own player is answered without a table lookup.</summary>
        public static bool TryGetRemotePeer(Unit? source, out string peerId)
        {
            peerId = "";
            if (ReferenceEquals(source, null)) return false;
            try
            {
                var gm = GameManager.Instance;
                if (gm != null && ReferenceEquals(source, gm.PlayerUnit)) return false;
            }
            catch { return false; }
            if (!TryResolve(source, false, out string? peer) || peer == null) return false;
            peerId = peer;
            return true;
        }
    }
}
