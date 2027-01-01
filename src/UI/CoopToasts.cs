using System;

namespace SULFURTogether.UI
{
    /// <summary>
    /// In-game co-op notifications (a player joins/leaves, a session ends) shown as brief toasts
    /// through SULFUR Native UI Lib's toast surface.
    ///
    /// The lib is a soft dependency resolved by reflection at startup (see <c>Plugin.WireCoopUi</c>):
    /// when it is present the toast is shown; when it is absent the event is written to the log only,
    /// so the mod never hard-links the assembly and degrades gracefully.
    ///
    /// Toasts are passive — fire-and-forget, no game pause, no input capture (consistent with the
    /// no-pause multiplayer model).
    /// </summary>
    internal static class CoopToasts
    {
        // (title, message, seconds) → SulfurToastApi.Show; 0 = the lib's own duration. Null until wired / when the lib
        // is absent.
        private static Action<string, string, float> _show;

        // A session that ended is often told over a fade to black and a menu that is still loading: the lib's default
        // (4 s) is mostly gone by the time the player can read it.
        private const float ImportantSeconds = 10f;

        /// <summary>Assign the resolved toast seam. Null is allowed (lib absent → log-only).</summary>
        public static void Wire(Action<string, string, float> showToast) => _show = showToast;

        /// <summary>A toast can actually be shown (the UI Lib's toast surface is wired), not only logged.</summary>
        public static bool CanShow => _show != null;

        public static void Notify(string message) => Notify(null, message);

        /// <summary>
        /// SS-Toast: session-setting change toast, same text on the host and every client so all players
        /// see the host's change the moment it lands. English placeholder; see Docs/Localization.md.
        ///
        /// Deliberately <b>bypasses the local <c>EnableCoopToasts</c> preference</b>: that toggle is the
        /// personal "show player join/leave notifications" switch, but a host changing a session setting
        /// (e.g. friendly fire) is a gameplay-affecting, host-authoritative announcement every player must
        /// see regardless of their join/leave preference — the CoopUiPlan §5 change-notification rule
        /// ("every player is told"). Only the join/leave/link/connect toasts stay gated by the preference.
        /// </summary>
        public static void NotifySessionSetting(string settingLabel, bool enabled)
            => Notify(null, CoopLoc.Format("session.settingChanged", "{label}: {state}",
                ("label", settingLabel),
                ("state", enabled ? CoopLoc.Get("common.on", "On") : CoopLoc.Get("common.off", "Off"))),
                respectPreference: false);

        /// <summary>
        /// DEV-1: dev-mode session-state announcement, same intent as <see cref="NotifySessionSetting"/> but with
        /// its own wording so a disabled state can explain <i>why</i> (a player without dev access is present) —
        /// otherwise a player whose F3 tools stop working has no idea a non-dev peer caused it. Also bypasses the
        /// local join/leave preference (a session-wide gameplay change every player must be told about).
        /// </summary>
        public static void NotifyDeveloperMode(bool enabled)
            => Notify(null, enabled
                ? CoopLoc.Get("session.devmode.enabled", "Developer mode enabled")
                : CoopLoc.Get("session.devmode.disabled", "Developer mode disabled — not all players have dev access"),
                respectPreference: false);

        /// <summary>#26: the one-time explanation shown the first time this player sees a teammate's mark. Bypasses the
        /// join/leave preference: it explains a damage rule, and it is shown once per install.</summary>
        public static void NotifyTeamMarksHint()
            => Notify(CoopLoc.Get("teamMarks.hint.title", "Team marks"),
                CoopLoc.Get("teamMarks.hint.body", "A skull marks an enemy a teammate is hitting. Hit it too: one mark gives +50% damage, two give +75%."),
                respectPreference: false);

        /// <summary>A message the player must not miss whatever their join/leave notification preference is: why a
        /// join was given up, or that another player's content differs from theirs. Stays up longer than the others.</summary>
        public static void NotifyImportant(string message)
            => Notify(null, message, respectPreference: false, seconds: ImportantSeconds);

        /// <summary>
        /// Show a co-op toast (and always log the event). No-op when <c>EnableCoopToasts</c> is off.
        /// Safe to call when the UI Lib is absent — the event is logged only.
        /// </summary>
        public static void Notify(string title, string message) => Notify(title, message, respectPreference: true);

        /// <summary>
        /// Core toast path. <paramref name="respectPreference"/> false forces the toast through even when the
        /// local <c>EnableCoopToasts</c> join/leave preference is off (session-setting announcements — see
        /// <see cref="NotifySessionSetting"/>).
        /// </summary>
        private static void Notify(string title, string message, bool respectPreference, float seconds = 0f)
        {
            if (string.IsNullOrEmpty(message)) return;

            if (respectPreference)
            {
                bool enabled = true;
                try { enabled = Plugin.Cfg.EnableCoopToasts.Value; } catch { /* config not ready yet */ }
                if (!enabled) return;
            }

            string heading = string.IsNullOrEmpty(title) ? CoopLoc.Get("toast.title.default", "Together") : title;

            // Always log so the event is observable even without the UI Lib installed.
            Plugin.Log?.Info($"[CoopToast] {heading}: {message}");

            try { _show?.Invoke(heading, message, seconds); }
            catch (Exception e) { Plugin.Log?.Warn($"[CoopToast] toast show failed: {e.Message}"); }
        }
    }
}
