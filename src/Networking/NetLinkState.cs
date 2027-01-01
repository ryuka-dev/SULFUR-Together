namespace SULFURTogether.Networking
{
    /// <summary>
    /// Phase 5.6-LK, LK-2: whether this client is in the host's world. Linked, it follows the host and hands all of its
    /// own map switches to it; not linked, its loads are its own.
    ///
    /// The player sees one state, not two. Joining links; leaving the host's world (the connect page's Leave, or the main
    /// menu, see <c>MainMenuExitPatches</c>) ends the connection as well. A client that stayed connected while playing
    /// another world would still be counted by the host as a player who can rescue the others. The only connected client
    /// that is not linked is one still joining: during the handshake, and while SR-4 asks about differing content.
    /// </summary>
    internal static class NetLinkState
    {
        private static bool _clientLinked;

        public static bool ClientLinked => _clientLinked;

        /// <summary>Networking started: the session begins with a client that is not in the host's world yet.</summary>
        public static void Reset() => _clientLinked = false;

        public static void SetClientLinked(bool on, string reason)
        {
            // SR-4: a join that waits for the player's decision about differing content does not link, whoever asks.
            // The decision itself links.
            if (on && Session.NetContentConsent.IsPending)
            {
                Plugin.Log.Info($"[LinkState] client link refused: a content decision is pending (reason={reason})");
                return;
            }
            if (_clientLinked == on)
            {
                Plugin.Log.Info($"[LinkState] client already {(on ? "LINKED" : "UNLINKED")} (reason={reason})");
                return;
            }
            _clientLinked = on;
            Plugin.Log.Info($"[LinkState] client {(on ? "LINKED (joining/following host)" : "UNLINKED (independent local run)")} reason={reason}");
            if (!on)
            {
                // Leaving the session clears joined-state so boss authority / auto-follow stop immediately, and
                // resets the load gate so any in-progress wait is abandoned (the local run continues untouched).
                NetClientJoinFlow.LeaveSession("client unlinked");
                NetClientLoadGate.Reset();
            }
        }

        /// <summary>Networking stopped / client disconnected — drop the client back to the safe (unlinked) default.</summary>
        public static void ResetClient(string reason) => SetClientLinked(false, reason);

        public static string FormatStatus()
            => $"LinkState client={(_clientLinked ? "linked" : "off")}";
    }
}
