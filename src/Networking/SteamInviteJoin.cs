using SULFURTogether.Networking.Session;
using SULFURTogether.UI;

namespace SULFURTogether.Networking
{
    /// <summary>
    /// INV-1: carries out a Steam invite the player accepted (<see cref="SteamRichPresenceJoin"/> holds it). Accepting is
    /// the whole action: it works wherever the player is, with no page of the mod ever opened. While the game is
    /// starting, on the title screen, or while a save is loading, the invite waits for the player to stand in a world.
    ///
    /// An invite never ends a session that is running. It does replace an attempt that has not got in yet, and a session
    /// whose connection is lost.
    /// </summary>
    internal static class SteamInviteJoin
    {
        // The invite the "load a save" message was shown for: once per invite, not once per frame.
        private static ulong _askedToLoadFor;

        /// <summary>Driven by <see cref="CoopConnection.Tick"/>, every frame. Does nothing while no invite is waiting.</summary>
        public static void Tick()
        {
            var invite = SteamRichPresenceJoin.PendingInviteHostId;
            if (!invite.HasValue) { _askedToLoadFor = 0; return; }
            ulong host = invite.Value.m_SteamID;

            if (CoopConnection.CurrentMode != NetMode.Off)
            {
                bool client = CoopConnection.CurrentMode == NetMode.Client;
                bool gotIn = CoopConnection.ClientGotIn;
                bool inNow = gotIn && CoopConnection.Service?.IsConnectedToHost == true;
                if (client && SteamRelayBridge.ClientHostId == host && (inNow || !gotIn))
                {
                    Plugin.Log.Info("[SteamInvite] already in, or already joining, the host of this invite");
                    SteamRichPresenceJoin.ConsumePendingInvite();
                    return;
                }
                if (!client || inNow)
                {
                    Plugin.Log.Info($"[SteamInvite] not followed: a session is running (mode={CoopConnection.CurrentMode})");
                    SteamRichPresenceJoin.ConsumePendingInvite();
                    CoopToasts.NotifyImportant(CoopLoc.Get("connect.steam.inviteInSession",
                        "You accepted an invite, but you are already in a co-op session. Leave it on the SULFUR Together page, then accept the invite again."));
                    return;
                }
                CoopConnection.Stop("steam-invite-replaces-lost-or-pending-join");
            }

            if (LocalWorld.PlayerIsInIt)
            {
                CoopConnection.JoinViaSteam(invite.Value, "steam-invite");
                return;
            }

            if (LocalWorld.OnTitleScreen && _askedToLoadFor != host)
            {
                _askedToLoadFor = host;
                CoopToasts.NotifyImportant(WaitingForSaveText());
            }
        }

        /// <summary>An accepted invite is waiting for the player to load a save.</summary>
        public static bool IsWaitingForSave => SteamRichPresenceJoin.PendingInviteHostId.HasValue && !LocalWorld.SaveLoaded;

        public static string WaitingForSaveText()
            => SessionRequirementLimits.TrySanitizeDisplayName(SteamRichPresenceJoin.PendingInviteFriendName, out string friend)
                ? CoopLoc.Format("connect.steam.invitedLoadSaveNamed", "{name} invited you — load a save to join automatically.", ("name", friend))
                : CoopLoc.Get("connect.steam.invitedLoadSave", "A Steam friend invited you — load a save to join automatically.");
    }
}
