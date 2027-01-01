namespace SULFURTogether.Networking
{
    /// <summary>
    /// Phase 5.4-A: the client's place in the host's session: whether an automatic follow may go ahead, and whether this
    /// client has arrived in the host's world. The one authority for following is <see cref="NetLinkState.ClientLinked"/>
    /// (Phase 5.6-LK): a linked client always follows the host, one that is not linked never does.
    /// </summary>
    internal static class NetClientJoinFlow
    {
        /// <summary>What kind of place the client's own level is. For the log and the status line only.</summary>
        private enum LocalPlace
        {
            HubOrMenu,
            CombatLevel,
            TransitionOrLoading,
            Unknown,
        }

        // ---- session state ----
        public static bool   SessionJoinedHost { get; private set; }
        public static string JoinedTargetKey  { get; private set; } = "";

        // ---- counters (diagnostic) ----
        private static int _followsAllowed;
        private static int _followsSkippedNotLinked;
        private static int _sessionsJoined;
        private static int _sessionsLeft;

        // classification log throttle
        private static LocalPlace _lastLoggedPlace = (LocalPlace)(-1);
        private static string _lastLoggedSceneKey = "";
        private static bool _hubReadyLogged;

        public static void Reset()
        {
            SessionJoinedHost = false;
            JoinedTargetKey = "";
            _lastLoggedPlace = (LocalPlace)(-1);
            _lastLoggedSceneKey = "";
            _hubReadyLogged = false;
        }

        /// <summary>
        /// P1: when a connected Client sits in a Hub/SafeZone and the Host has not requested combat yet, log
        /// once that it is ready to auto-join as soon as the Host enters combat. Re-armed on join/leave.
        /// </summary>
        public static void NoteHubJoinReady()
        {
            if (SessionJoinedHost || _hubReadyLogged) return;
            if (ClassifyLocalPlace() != LocalPlace.HubOrMenu) return;
            _hubReadyLogged = true;
            Plugin.Log.Info("[JoinFlow] hub join ready; waiting host combat request");
        }

        private static LocalPlace ClassifyLocalPlace()
        {
            string chapter = "<unknown>", loadingMode = "";
            int level = -1;
            var place = LocalPlace.Unknown;
            if (NetRunStateBridge.TryGetLocalRunState(out var run) && run.HasLevel)
            {
                chapter = run.ChapterName;
                level = run.LevelIndex;
                loadingMode = run.LoadingMode;
                place = Classify(run.ChapterName, run.LoadingMode, run.GameState);
            }

            string sceneKey = $"{chapter}:{level}:{loadingMode}";
            if (place != _lastLoggedPlace || sceneKey != _lastLoggedSceneKey)
            {
                _lastLoggedPlace = place;
                _lastLoggedSceneKey = sceneKey;
                Plugin.Log.Info($"[JoinFlow] local state classified state={place} chapter={chapter} level={level} loadingMode={loadingMode}");
            }
            return place;
        }

        private static LocalPlace Classify(string chapter, string loadingMode, string gameState)
        {
            string c = (chapter ?? "").ToLowerInvariant();
            string m = (loadingMode ?? "").ToLowerInvariant();
            string g = (gameState ?? "").ToLowerInvariant();

            if (m.Contains("menu")) return LocalPlace.HubOrMenu;

            if (g.Contains("loading") || g.Contains("cinematic") || g.Contains("transition")
                || m.Contains("loading") || m.Contains("transition") || m.Contains("nextlevel") || m.Contains("next_level"))
                return LocalPlace.TransitionOrLoading;

            if (c.Contains("hub") || c.Contains("church") || c.Contains("safezone") || c.Contains("safe_zone")
                || c.Contains("hideout") || c.Contains("town") || c.Contains("vendor"))
                return LocalPlace.HubOrMenu;

            if (c.Contains("act_") || c.Contains("act0") || c.Contains("caves") || c.Contains("combat")
                || c.Contains("dungeon") || c.Contains("level"))
                return LocalPlace.CombatLevel;

            return LocalPlace.Unknown;
        }

        /// <summary>Whether an automatic follow to the given host target may proceed. Logs the decision. Never throws.</summary>
        public static bool TryAuthorizeAutoFollow(string targetKey, string graph)
        {
            if (!NetLinkState.ClientLinked)
            {
                _followsSkippedNotLinked++;
                Plugin.Log.Info($"[JoinFlow] auto-follow skipped reason=not-linked target={targetKey}");
                return false;
            }

            _followsAllowed++;
            Plugin.Log.Info($"[JoinFlow] {(SessionJoinedHost ? "auto-follow allowed (in session)" : "auto-join allowed")} state={ClassifyLocalPlace()} target={targetKey} graph={Graph(graph)}");
            return true;
        }

        // ---- P0-C: session join/leave ----

        public static void MarkJoinedHost(string targetKey, string graph, string seed)
        {
            if (SessionJoinedHost && JoinedTargetKey == targetKey) return;
            bool wasJoined = SessionJoinedHost;
            SessionJoinedHost = true;
            JoinedTargetKey = targetKey;
            if (!wasJoined)
            {
                _sessionsJoined++;
                Plugin.Log.Info($"[JoinFlow] session joined host target={targetKey} graph={Graph(graph)} seed={(string.IsNullOrEmpty(seed) ? "?" : seed)}");
            }
        }

        public static void LeaveSession(string reason)
        {
            if (!SessionJoinedHost) return;
            SessionJoinedHost = false;
            JoinedTargetKey = "";
            _hubReadyLogged = false;
            _sessionsLeft++;
            Plugin.Log.Info($"[JoinFlow] session left reason={reason}");
        }

        // ---- P1: status line ----

        public static string FormatStatus(string latestHostTarget)
        {
            string latest = string.IsNullOrWhiteSpace(latestHostTarget) ? "none" : latestHostTarget;
            return $"JoinFlow state={ClassifyLocalPlace()} joined={SessionJoinedHost} latestHost={latest}";
        }

        public static string FormatCounters()
            => $"allowed={_followsAllowed} skippedNotLinked={_followsSkippedNotLinked} joined={_sessionsJoined} left={_sessionsLeft}";

        private static string Graph(string g) => string.IsNullOrEmpty(g) ? "?" : g;
    }
}
