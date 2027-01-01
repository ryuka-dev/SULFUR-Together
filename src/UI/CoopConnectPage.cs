#if NATIVE_UI_LIB
using System;
using System.Collections.Generic;
using Ryuka.Sulfur.NativeUI;
using Steamworks;
using SULFURTogether.Networking;
using SULFURTogether.Networking.Session;
using SULFURTogether.Networking.Vote;
using TMPro;
using UnityEngine;

namespace SULFURTogether.UI
{
    /// <summary>
    /// UI-3c: the in-game co-op connect page, reworked from the interim UI-3b page onto the SULFUR Native UI
    /// Lib 0.10 live-update handles. Layout follows the canonical target design in <c>Docs/CoopUiPlan.md</c> §5
    /// (this slice covers the "no-unknowns" body — Steam-name auto-seed and the host LAN-IP display are still
    /// deferred). The status line, Create/Join enabled state, join-failure reason, and live player list are
    /// updated in place each tick via the handles — no full-page <c>Rebuild</c>.
    ///
    /// Compiled only when the lib reference is available (<c>NATIVE_UI_LIB</c>) and registered at runtime only
    /// when the lib is actually loaded (see <c>Plugin.WireCoopUi</c>), so the soft dependency holds: without the
    /// lib the mod runs, just without this page.
    /// </summary>
    internal static class CoopConnectPage
    {
        private const string PageId  = "ryuka.sulfur.together";
        private const string RepoUrl = "https://github.com/ryuka-dev/SULFUR-Together";
        private const string KoFiUrl = "https://ko-fi.com/ryukadev";

        private static readonly Color ErrorColor  = new Color(1f, 0.45f, 0.45f, 1f);
        private static readonly Color OkColor     = new Color(0.55f, 1f, 0.65f, 1f);
        internal static readonly Color NeutralColor = new Color(0.80f, 0.82f, 0.88f, 1f);

        private static bool _registered;

        // Live handles for the current page build (null between/after builds). All updates go through these.
        private static SulfurOptionsContext _ctx;
        private static SulfurTextHandle     _statusHandle;
        private static SulfurTextHandle     _joinFeedbackHandle;
        private static SulfurTextHandle     _gateHintHandle;
        private static SulfurTextHandle     _lanIpHandle;
        private static SulfurButtonHandle   _createHandle;
        private static SulfurButtonHandle   _joinHandle;
        private static SulfurButtonHandle   _closeHandle;
        private static SulfurListHandle     _playerListHandle;
        private static string               _lastPlayerSig = "\0"; // forces a first paint

        // STEAM-4: Steam connect-method block handles.
        private static SulfurTextHandle   _steamUnavailableHandle;
        private static SulfurTextHandle   _yourSteamIdHandle;
        private static SulfurButtonHandle _steamInviteHandle;
        private static SulfurButtonHandle _steamJoinHandle;
        private static SulfurTextHandle   _steamPendingInviteHandle;
        private static TMP_InputField     _steamIdInputField;
        private static string             _autoFilledSteamId; // guards the pending-invite auto-fill to once per invite

        // FF-1: read-only session friendly-fire line (visible only while connected as a client).
        private static SulfurTextHandle   _ffSessionHandle;

        // VOTE-1 (issue #8): the "Session events" section — a status line + the "propose dev mode vote" button.
        private static SulfurTextHandle   _devVoteStatusHandle;
        private static SulfurButtonHandle _devVoteButton;

        // FF-1b/1c: the FF toggle's native row. On a client the whole "Session settings (host)" section must be
        // visibly non-operable: the row is dimmed + input-blocked (see ApplyFfRowLock for why a CanvasGroup, not the
        // native SetLocked) and the checkbox FOLLOWS the host's synced session value via SetIsOnWithoutNotify (the
        // client's own coop.json preference is never touched by that mirroring).
        private static PerfectRandom.Sulfur.Core.OptionsScreenOption _ffToggleOption;
        private static bool _ffLockApplied;

        // SL-4: the "Shared loot" toggle — same host-authoritative session-setting shape as FF (host edits + broadcasts;
        // a client's row is locked + follows the host's synced value). Reuses the FfCheckboxField/FfIsLockedField
        // reflection accessors below (they are generic OptionsScreenOption fields, not FF-specific).
        private static SulfurTextHandle   _slSessionHandle;
        private static PerfectRandom.Sulfur.Core.OptionsScreenOption _slToggleOption;
        private static bool _slLockApplied;

        // EM-4: the "Shared endless progress" toggle — identical host-authoritative session-setting shape as SL/FF.
        private static SulfurTextHandle   _epSessionHandle;
        private static PerfectRandom.Sulfur.Core.OptionsScreenOption _epToggleOption;
        private static bool _epLockApplied;

        // EM-5c: the "Endless XP: first-damage" toggle (only meaningful in Independent mode).
        private static SulfurTextHandle   _fdSessionHandle;
        private static PerfectRandom.Sulfur.Core.OptionsScreenOption _fdToggleOption;
        private static bool _fdLockApplied;

        // #26: the "Balance (host)" section, one row per BalanceSettings entry.
        private static readonly HostSessionToggleRow[] _balanceRows = Array.ConvertAll(BalanceSettings.All, s => new HostSessionToggleRow(s));

        internal static readonly System.Reflection.FieldInfo FfCheckboxField =
            typeof(PerfectRandom.Sulfur.Core.OptionsScreenOption).GetField("checkboxToggle",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        internal static readonly System.Reflection.FieldInfo FfIsLockedField =
            typeof(PerfectRandom.Sulfur.Core.OptionsScreenOption).GetField("IsLocked",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        // Draft field values, reloaded from config on every page build and pushed to config on Save/Create/Join.
        private static string _draftName;
        private static string _draftAddress;
        private static string _draftPort;
        private static string _draftKey;
        private static string _draftSteamId;

        // Auto-save: signature of the drafts last persisted to config. The fields write only to the drafts on edit;
        // Tick persists them when this signature changes (a built-in ~0.4s debounce, no per-keystroke disk writes).
        private static string _lastSavedSig;

        private static float _nextTick;

        // A Join is in flight and the menu should close once (and only if) the connection is confirmed. Set on
        // Join, consumed in Tick when the attempt resolves: closed on success, dropped (menu kept open) on failure.
        private static bool _closeMenuOnJoinSuccess;

        // SR-4: the page build that shows the content decision instead of the normal page (null otherwise), and the
        // moment from which its buttons count. The short delay keeps a click or a confirm press that was meant for the
        // Join button the page showed a moment earlier from answering the question.
        private static SulfurOptionsContext _consentViewCtx;
        private static float _consentArmedAt;
        private static float _consentNextRebuildAt;
        private const float ConsentArmSeconds = 0.75f;
        /// <summary>Differences listed by name before the rest is counted, so the page stays one screen tall and both
        /// buttons are in view without scrolling.</summary>
        private const int ConsentMaxRows = 10;

        public static void Register()
        {
            if (_registered) return;
            SulfurOptionsApi.RegisterPage(new SulfurOptionsPage
            {
                PageId      = PageId,
                DisplayName = "SULFUR Together",
                SortOrder   = 1000,
                BuildPage   = BuildPage,
            });
            _registered = true;
            // SR-4: this page is where a join to a host with differing content is decided.
            NetContentConsent.IsPromptSurfaceOpen = () => _ctx != null && _ctx.IsAlive;
        }

        public static void Unregister()
        {
            if (!_registered) return;
            SulfurOptionsApi.UnregisterPage(PageId);
            _registered = false;
            NetContentConsent.IsPromptSurfaceOpen = null;
            ResetHandles();
        }

        /// <summary>Drive the live handles. Called from Plugin.Update; throttled. Safe (and a no-op) when the
        /// page was never built or is currently closed — handle calls on a closed page are harmless.</summary>
        public static void Tick()
        {
            if (_registered) TickConsentView(); // every frame, before the throttle: a decision must not wait on it
            if (!_registered || _ctx == null || _statusHandle == null) return;
            float now = Time.unscaledTime;
            if (now < _nextTick) return;
            _nextTick = now + 0.4f;

            try
            {
                AutoSaveDrafts();
                string status = StatusLine();
                _statusHandle.SetText(status);
                _statusHandle.SetColor(StatusColor());
                ApplyButtonStates();
                ApplyJoinFeedback();
                ApplyHostLanIp();
                ApplySteamState();
                ApplySessionFriendlyFireControl();
                ApplySessionSharedLootControl();
                ApplySessionEndlessProgressControl();
                foreach (var row in _balanceRows) row.Tick();
                ApplyDevVoteControl();
                RefreshPlayerList();
                PollJoinClose();
            }
            catch
            {
                // The options page may have been torn down between ticks; ignore — the next BuildPage re-arms us.
            }
        }

        /// <summary>SR-4: switch the open page between its normal build and the content decision. The page is rebuilt
        /// rather than extended: the decision is the only thing on it, short enough to need no scrolling, and nothing
        /// else can be operated meanwhile.</summary>
        private static void TickConsentView()
        {
            if (_ctx == null) return;
            try
            {
                bool pending = NetContentConsent.IsPending;
                bool showing = _consentViewCtx != null && ReferenceEquals(_consentViewCtx, _ctx);
                // The decision ended while its page was already closed: no join is waiting for this page any more.
                if (!pending && showing && !_ctx.IsAlive) _closeMenuOnJoinSuccess = false;
                if (pending == showing || !_ctx.IsAlive) return;

                float now = Time.unscaledTime;
                if (now < _consentNextRebuildAt) return;
                _consentNextRebuildAt = now + 0.5f;

                // The decision was taken: after "Join anyway" the page closes like after any successful join.
                if (!pending && NetContentConsent.LastOutcome == NetContentConsent.Outcome.Accepted)
                    _closeMenuOnJoinSuccess = true;
                _ctx.Rebuild(); // BuildPage picks the view from the pending state
            }
            catch
            {
                // The options page may have been torn down in between; the next build re-arms this.
            }
        }

        private static void BuildConsentView(SulfurOptionsContext ctx)
        {
            SessionContentComparison comparison = NetContentConsent.PendingComparison;
            string host = SessionRequirementLimits.SanitizeDisplayName(NetContentConsent.PendingHostName, "host");

            ctx.AddSection(CoopLoc.Get("consent.title", "Your content differs from the host's"));
            // A warning row is one line and cuts off what does not fit; the consequences go in a description, which wraps.
            ctx.AddWarning(CoopLoc.Format("consent.warning", "{host} does not have the same content as you.", ("host", host)));
            ctx.AddDescription(CoopLoc.Get("consent.detail",
                "If you join, items of the content listed below are not shared with the other players: they do not appear for them, and one that is dropped for them or handed over can be lost."));

            // The buttons come before the list, so they are in view however long the list is. Cancel first: nothing
            // joins unless "Join anyway" is pressed, and closing the page counts as Cancel.
            ctx.AddButtonRow(
                new SulfurButton(CoopLoc.Get("consent.button.cancel", "Cancel"), OnConsentCancel, 170f),
                new SulfurButton(CoopLoc.Get("consent.button.join", "Join anyway"), OnConsentJoin, 200f));

            if (comparison != null)
            {
                // What differs comes first on each row: a row is one line, and a long name and id must not push it out.
                int shown = 0;
                foreach (SessionDifference d in comparison.Differences)
                {
                    if (shown == ConsentMaxRows) break;
                    string entry = SessionDifferenceText.Label(d);
                    string line =
                        d.Kind == SessionDifferenceKind.OnlyHere ? CoopLoc.Format("consent.row.onlyHere", "Only you have it: {entry}", ("entry", entry))
                        : d.Kind == SessionDifferenceKind.OnlyThere ? CoopLoc.Format("consent.row.onlyThere", "Only the host has it: {entry}", ("entry", entry))
                        : CoopLoc.Format("consent.row.different", "Not the same on both sides: {entry}", ("entry", entry));
                    ctx.AddTextRow(line);
                    shown++;
                }
                int rest = comparison.Differences.Length - shown;
                if (rest > 0)
                    ctx.AddTextRow(CoopLoc.Format("consent.more", "and {n} more", ("n", rest.ToString())));
            }

            _consentViewCtx = ctx;
            _consentArmedAt = Time.unscaledTime + ConsentArmSeconds;
            NetContentConsent.MarkPromptShown();
        }

        // Both buttons wait out the same delay: a second click or a repeated confirm press must answer neither way.
        private static void OnConsentCancel()
        {
            if (Time.unscaledTime < _consentArmedAt) return;
            NetContentConsent.Cancel("user");
        }

        private static void OnConsentJoin()
        {
            if (Time.unscaledTime < _consentArmedAt) return;
            NetContentConsent.Accept();
        }

        private static void BuildPage(SulfurOptionsContext ctx)
        {
            ResetHandles();
            _ctx = ctx;
            if (NetContentConsent.IsPending)
            {
                BuildConsentView(ctx);
                return;
            }
            LoadDraftsFromConfig();

            // --- Current status -------------------------------------------------------------------------
            ctx.AddSection("SULFUR Together");
            ctx.AddDescription(CoopLoc.Get("connect.desc.intro", "Set up your connection below."));
            _statusHandle = ctx.AddTextRow(StatusLine());
            _statusHandle.SetColor(StatusColor());

            // --- Player ---------------------------------------------------------------------------------
            ctx.AddSection(CoopLoc.Get("connect.section.player", "Player"));
            ctx.AddInlineTextInput(CoopLoc.Get("connect.label.playerName", "Player name"), _draftName, v => _draftName = v);

            // --- Connection (host / join / leave) -------------------------------------------------------
            ctx.AddSection(CoopLoc.Get("connect.section.connection", "Connection"));
            ctx.AddDescription(CoopLoc.Get("connect.desc.connection", "Host a co-op session or join one. Your settings save automatically as you edit them. Close room (host) / Leave (client) ends the session for you."));
            ctx.AddInlineTextInput(CoopLoc.Get("connect.label.hostAddress", "Host address (IP)"), _draftAddress, v => _draftAddress = v);
            ctx.AddInlineTextInput(CoopLoc.Get("connect.label.port", "Port"), _draftPort, v => _draftPort = v);
            ctx.AddInlineTextInput(CoopLoc.Get("connect.label.connectionKey", "Connection key"), _draftKey, v => _draftKey = v);

            IReadOnlyList<SulfurButtonHandle> connButtons = ctx.AddButtonRow(
                new SulfurButton(CoopLoc.Get("connect.button.create", "Create game"), OnCreate, 170f),
                new SulfurButton(CoopLoc.Get("connect.button.join", "Join game"), OnJoin, 170f),
                new SulfurButton(CoopLoc.Get("connect.button.closeRoom", "Close room"), OnCloseRoom, 150f));
            _createHandle = Handle(connButtons, 0);
            _joinHandle   = Handle(connButtons, 1);
            _closeHandle  = Handle(connButtons, 2);

            _gateHintHandle = ctx.AddTextRow("");
            _gateHintHandle.SetVisible(false);

            // UI-3d: host LAN address — shown only while hosting so peers know what to type into "Host address".
            _lanIpHandle = ctx.AddTextRow("");
            _lanIpHandle.SetVisible(false);

            _joinFeedbackHandle = ctx.AddTextRow("");
            _joinFeedbackHandle.SetVisible(false);

            // --- Steam (second connection method — additive, Direct IP above is unchanged) --------------
            ctx.AddSection("Steam");
            ctx.AddDescription(CoopLoc.Get("connect.desc.steam", "Connect over Steam instead of a typed IP — no port forwarding needed. Works alongside Direct IP: a host can accept both at once. Create a game first — you can only invite friends while hosting."));
            _steamUnavailableHandle = ctx.AddTextRow(CoopLoc.Get("connect.steam.unavailable", "Steam is not available — connect method disabled."));
            _steamUnavailableHandle.SetColor(NeutralColor);
            _steamUnavailableHandle.SetVisible(false);

            _yourSteamIdHandle = ctx.AddTextRow("");
            _yourSteamIdHandle.SetVisible(false);

            IReadOnlyList<SulfurButtonHandle> inviteRow = ctx.AddButtonRow(
                new SulfurButton(CoopLoc.Get("connect.button.inviteFriends", "Invite Friends via Steam"), OnInviteFriends, 220f));
            _steamInviteHandle = Handle(inviteRow, 0);

            _steamIdInputField = ctx.AddInlineTextInput(CoopLoc.Get("connect.label.steamIdToJoin", "Steam ID to join"), _draftSteamId, v => _draftSteamId = v);
            IReadOnlyList<SulfurButtonHandle> steamJoinRow = ctx.AddButtonRow(
                new SulfurButton(CoopLoc.Get("connect.button.joinViaSteam", "Join via Steam"), OnJoinViaSteam, 170f));
            _steamJoinHandle = Handle(steamJoinRow, 0);

            _steamPendingInviteHandle = ctx.AddTextRow("");
            _steamPendingInviteHandle.SetVisible(false);

            // --- Players in session (live, read-only; ping + kick deferred §7) --------------------------
            ctx.AddSection(CoopLoc.Get("connect.section.players", "Players in session"));
            _playerListHandle = ctx.AddList();
            _lastPlayerSig = "\0";

            // --- Local preferences (per-player) ---------------------------------------------------------
            ctx.AddSection(CoopLoc.Get("connect.section.localPrefs", "Local preferences (only affect you)"));
            ctx.AddToggle(
                CoopLoc.Get("connect.label.showToasts", "Show player join/leave notifications"),
                CoopLoc.Get("connect.desc.showToasts", "Brief top-right toasts when a player joins or leaves."),
                ReadBool(() => Plugin.Cfg.EnableCoopToasts.Value, true),
                v => { try { Plugin.Cfg.EnableCoopToasts.Value = v; } catch { } });
            ctx.AddReadonlyText(CoopLoc.Get("connect.label.showHudStatus", "Show network status on HUD"), CoopLoc.Get("connect.value.comingSoon", "Coming soon"));
            ctx.AddReadonlyText(CoopLoc.Get("connect.label.showNames", "Show other players' names"), CoopLoc.Get("connect.value.comingSoon", "Coming soon"));
            ctx.AddReadonlyText(CoopLoc.Get("connect.label.rescueKey", "Rescue key"), KeyText(() => WithPadButton(Plugin.Cfg.PlayerReviveHoldKey.Value.ToString())));
            ctx.AddReadonlyText(CoopLoc.Get("connect.label.confirmEnterKey", "Confirm-enter-boss-room key"), KeyText(() => WithPadButton(Plugin.Cfg.ArenaEnterConfirmKey.Value.ToString())));

            // --- Session settings (host-authoritative; rest deferred §7) --------------------------------
            ctx.AddSection(CoopLoc.Get("connect.section.sessionSettings", "Session settings (host)"));
            // SL-4: shared world loot as a host-authoritative session setting (same lock/mirror shape as FF below).
            _slToggleOption = ctx.AddToggle(
                CoopLoc.Get("session.sharedLoot.label", "Shared loot"),
                CoopLoc.Get("connect.desc.sharedLoot", "Enemy, crate and chest loot is shared: the host rolls it and the first player to grab each item takes it. Off = each player gets their own loot. The host's setting applies to the whole session."),
                ReadBool(() => Plugin.Cfg.ShareAllLoot.Value, false),
                OnSharedLootToggled);
            _slSessionHandle = ctx.AddTextRow("");
            _slSessionHandle.SetVisible(false);
            // EM-4: Endless progression mode as a host-authoritative session setting (same lock/mirror shape as SL/FF).
            _epToggleOption = ctx.AddToggle(
                CoopLoc.Get("session.sharedEndless.label", "Shared endless progress"),
                CoopLoc.Get("connect.desc.sharedEndless", "In Endless mode, XP and cards are shared: one pool, one level, and everyone votes on each card. Off = each player levels and picks cards independently. The host's setting applies to the whole session."),
                ReadBool(() => Plugin.Cfg.SharedEndlessProgress.Value, true),
                OnSharedEndlessProgressToggled);
            _epSessionHandle = ctx.AddTextRow("");
            _epSessionHandle.SetVisible(false);
            // EM-5c: Independent-mode XP attribution (first-damage vs last-hit). Same host-authoritative shape.
            _fdToggleOption = ctx.AddToggle(
                CoopLoc.Get("session.xpFirstDamage.label", "Endless XP: first-damage (Independent mode)"),
                CoopLoc.Get("connect.desc.xpFirstDamage", "In Independent Endless mode, XP for a kill goes to whoever damaged the enemy first. Off = it goes to whoever lands the killing blow. No effect in Shared mode. The host's setting applies to the whole session."),
                ReadBool(() => Plugin.Cfg.EndlessXpFirstDamage.Value, false),
                OnEndlessXpFirstDamageToggled);
            _fdSessionHandle = ctx.AddTextRow("");
            _fdSessionHandle.SetVisible(false);
            ctx.AddReadonlyText(CoopLoc.Get("connect.label.clientMayStart", "Client may start next level"), CoopLoc.Get("connect.value.comingSoon", "Coming soon"));
            // FF-1: the toggle edits this machine's own setting (= the session setting when it hosts). While
            // connected as a CLIENT the row is locked and mirrors the host's synced session value instead (FF-1b,
            // driven from Tick); the read-only line below spells out who owns it.
            _ffToggleOption = ctx.AddToggle(
                CoopLoc.Get("session.friendlyFire.label", "Friendly fire"),
                CoopLoc.Get("connect.desc.friendlyFire", "Players can damage each other. The host's setting applies to the whole session."),
                ReadBool(() => Plugin.Cfg.FriendlyFire.Value, false),
                OnFriendlyFireToggled);
            _ffSessionHandle = ctx.AddTextRow("");
            _ffSessionHandle.SetVisible(false);

            // --- Balance (host-authoritative; #26) ----------------------------------------------------------
            ctx.AddSection(CoopLoc.Get("connect.section.balance", "Balance (host)"));
            foreach (var row in _balanceRows) row.Build(ctx);

            // --- Session events (vote-gated; VOTE-1, issue #8) ------------------------------------------
            // Transient, everyone-must-agree events kept separate from the persistent local prefs / host settings
            // above. Developer mode is the first: any player can propose it, and it needs a unanimous vote (or every
            // player launching with dev access) — a single -dev player can no longer grief the others.
            ctx.AddSection(CoopLoc.Get("connect.section.sessionEvents", "Session events (need everyone's agreement)"));
            _devVoteStatusHandle = ctx.AddTextRow("");
            IReadOnlyList<SulfurButtonHandle> devVoteRow = ctx.AddButtonRow(
                new SulfurButton(CoopLoc.Get("connect.button.proposeDevMode", "Propose: enable developer mode"),
                    OnProposeDevModeVote, 320f));
            _devVoteButton = Handle(devVoteRow, 0);

            // --- About ----------------------------------------------------------------------------------
            ctx.AddSection(CoopLoc.Get("connect.section.about", "About"));
            ctx.AddReadonlyText(CoopLoc.Get("connect.label.version", "Version"), ModInfo.Version);
            // Explicit width: AddSmallButton's auto-size clamps at 180px, which ellipsises these ~16-char
            // labels ("Open-sourc…" / "Support on …"). The minWidth overload bypasses the clamp; the row is
            // full-option width so 260px fits comfortably.
            ctx.AddSmallButton(CoopLoc.Get("connect.button.repo", "Open-source repo"), () => OpenUrl(RepoUrl), 260f);
            ctx.AddSmallButton(CoopLoc.Get("connect.button.kofi", "Support on Ko-fi"), () => OpenUrl(KoFiUrl), 260f);

            // No footer / "Save settings" button — settings persist automatically (see AutoSaveDrafts). Seed the
            // auto-save baseline from the freshly loaded drafts so merely opening the page (incl. the Steam-name seed)
            // doesn't rewrite config; only an actual edit moves the signature and triggers a save.
            _lastSavedSig = DraftSig();

            // First paint of the live elements.
            ApplyButtonStates();
            ApplyJoinFeedback();
            ApplyHostLanIp();
            ApplySteamState();
            ApplySessionFriendlyFireControl();
            ApplySessionSharedLootControl();
            ApplySessionEndlessProgressControl();
            ApplySessionXpFirstDamageControl();
            ApplyDevVoteControl();
            RefreshPlayerList();
        }

        // ----- Live-element updates ---------------------------------------------------------------------

        private static string StatusLine()
        {
            var svc = CoopConnection.Service;
            if (svc == null) return "● " + CoopLoc.Get("connect.status.notConnected", "Not connected");
            if (NetConnectFeedback.Connecting) return "◌ " + CoopLoc.Get("connect.status.connecting", "Connecting…");
            return "● " + svc.GetConnectionSummary();
        }

        private static Color StatusColor()
        {
            if (CoopConnection.Service == null) return NeutralColor;
            return NetConnectFeedback.Connecting ? NeutralColor : OkColor;
        }

        /// <summary>Create and Join are mutually exclusive: only one role can be live at a time (CoopUiPlan §5).
        /// The third button ends the session — "Close room" for a host, "Leave" for a client — and is disabled
        /// while networking is off.</summary>
        private static void ApplyButtonStates()
        {
            var mode = CoopConnection.CurrentMode;
            // Create/Join require being in a loaded save — co-op is started from inside the game, not the main
            // menu (the whole world/run is host-authoritative, so there must be a run to host or join).
            bool inGame = IsInGame();
            // Off → Create + Join available (in-game), end-session disabled. Host running → re-Create allowed
            // (re-apply), Join blocked. Client → only the end-session ("Leave") button is live.
            _createHandle?.SetInteractable(inGame && mode != NetMode.Client);
            _joinHandle?.SetInteractable(inGame && mode == NetMode.Off);
            _closeHandle?.SetInteractable(mode != NetMode.Off);
            _closeHandle?.SetLabel(mode == NetMode.Client
                ? CoopLoc.Get("connect.button.leave", "Leave")
                : CoopLoc.Get("connect.button.closeRoom", "Close room"));

            if (_gateHintHandle != null)
            {
                bool showHint = !inGame && mode == NetMode.Off;
                if (showHint)
                {
                    _gateHintHandle.SetText(CoopLoc.Get("connect.gateHint", "Load a save first — co-op is hosted / joined from inside the game."));
                    _gateHintHandle.SetColor(NeutralColor);
                }
                _gateHintHandle.SetVisible(showHint);
            }
        }

        private static void ApplyJoinFeedback()
        {
            if (_joinFeedbackHandle == null) return;
            string err = NetConnectFeedback.LastError;
            if (string.IsNullOrEmpty(err))
            {
                _joinFeedbackHandle.SetVisible(false);
                return;
            }
            _joinFeedbackHandle.SetText("⚠ " + err);
            _joinFeedbackHandle.SetColor(ErrorColor);
            _joinFeedbackHandle.SetVisible(true);
        }

        /// <summary>UI-3d: while hosting, show this machine's LAN address + port so peers on the same network know what
        /// to enter. Hidden when not hosting (a client/off has nothing to advertise).</summary>
        private static void ApplyHostLanIp()
        {
            if (_lanIpHandle == null) return;
            if (CoopConnection.CurrentMode == NetMode.Host && NetLocalAddress.TryGetLanIPv4(out var ip))
            {
                int port = ReadInt(() => Plugin.Cfg.HostPort.Value, 9050);
                _lanIpHandle.SetText(CoopLoc.Format("connect.lanAddress",
                    "Your LAN address: {ip}:{port}  (others on your network join with this)",
                    ("ip", ip.ToString()), ("port", port.ToString())));
                _lanIpHandle.SetColor(OkColor);
                _lanIpHandle.SetVisible(true);
            }
            else
            {
                _lanIpHandle.SetVisible(false);
            }
        }

        /// <summary>STEAM-4: live state for the Steam block — availability line, local Steam ID, Invite/Join
        /// button interactable state (mirrors the Direct-IP Create/Join mutual-exclusion), and the pending-invite
        /// banner (a friend accepted a Steam invite — auto-fills the join field so one click accepts it).</summary>
        private static void ApplySteamState()
        {
            bool available = SteamNetworkingSupportAvailable();
            if (_steamUnavailableHandle != null) _steamUnavailableHandle.SetVisible(!available);

            if (_yourSteamIdHandle != null)
            {
                if (available && TryGetLocalSteamId(out ulong localId))
                {
                    _yourSteamIdHandle.SetText(CoopLoc.Format("connect.steam.yourId",
                        "Your Steam ID: {id}  (share this, or use Invite Friends while hosting)", ("id", localId.ToString())));
                    _yourSteamIdHandle.SetColor(NeutralColor);
                    _yourSteamIdHandle.SetVisible(true);
                }
                else _yourSteamIdHandle.SetVisible(false);
            }

            var mode = CoopConnection.CurrentMode;
            bool inGame = IsInGame();
            _steamInviteHandle?.SetInteractable(available && inGame && mode == NetMode.Host);
            _steamInviteHandle?.SetLabel(CoopConnection.SteamHostingEnabled
                ? CoopLoc.Get("connect.button.inviteMoreFriends", "Invite more friends via Steam")
                : CoopLoc.Get("connect.button.inviteFriends", "Invite Friends via Steam"));
            _steamJoinHandle?.SetInteractable(available && inGame && mode == NetMode.Off);

            if (_steamPendingInviteHandle != null)
            {
                var pending = SteamRichPresenceJoin.PendingInviteHostId;
                if (pending.HasValue && mode == NetMode.Off)
                {
                    string idText = pending.Value.m_SteamID.ToString();
                    string friend = SteamRichPresenceJoin.PendingInviteFriendName;

                    if (inGame && _autoFilledSteamId != idText)
                    {
                        // First time we've seen this exact invite while free to join (not already hosting/
                        // connected) with a save loaded — accept it immediately, same as normal Steam
                        // multiplayer UX (the friends-list "Accept" click IS the whole action, not a shortcut
                        // to a field on a page the player has to remember to reopen). Tick() runs this every
                        // 0.4s regardless of whether the connect page is currently on-screen, so this fires
                        // even if the player is out in the game world when they accept.
                        _autoFilledSteamId = idText;
                        _draftSteamId = idText;
                        if (_steamIdInputField != null) _steamIdInputField.text = idText;
                        _steamPendingInviteHandle.SetText(string.IsNullOrEmpty(friend)
                            ? CoopLoc.Get("connect.steam.joiningFriend", "Joining a Steam friend's game…")
                            : CoopLoc.Format("connect.steam.joiningNamed", "Joining {name}'s SULFUR Together game…", ("name", friend)));
                        _steamPendingInviteHandle.SetColor(OkColor);
                        _steamPendingInviteHandle.SetVisible(true);
                        JoinViaSteam(pending.Value, "steam-invite-auto-join");
                    }
                    else if (!inGame)
                    {
                        // No save loaded yet — can't join. Keep the banner up; the auto-fill guard above hasn't
                        // latched yet, so this fires the auto-join itself the moment IsInGame() flips true.
                        _steamPendingInviteHandle.SetText(string.IsNullOrEmpty(friend)
                            ? CoopLoc.Get("connect.steam.invitedLoadSave", "A Steam friend invited you — load a save to join automatically.")
                            : CoopLoc.Format("connect.steam.invitedLoadSaveNamed", "{name} invited you — load a save to join automatically.", ("name", friend)));
                        _steamPendingInviteHandle.SetColor(OkColor);
                        _steamPendingInviteHandle.SetVisible(true);
                    }
                }
                else _steamPendingInviteHandle.SetVisible(false);
            }
        }

        private static bool SteamNetworkingSupportAvailable()
        {
            try { return SteamNetworkingSupport.IsAvailable; } catch { return false; }
        }

        private static bool TryGetLocalSteamId(out ulong steamId64)
        {
            steamId64 = 0;
            try
            {
                if (!SteamNetworkingSupport.TryGetLocalSteamId(out CSteamID id)) return false;
                steamId64 = id.m_SteamID;
                return true;
            }
            catch { return false; }
        }

        private static void RefreshPlayerList()
        {
            if (_playerListHandle == null) return;
            var svc = CoopConnection.Service;
            IReadOnlyList<string> rows = svc != null ? svc.GetPlayerRows() : Array.Empty<string>();

            string sig = string.Join("|", rows);
            if (sig == _lastPlayerSig) return; // unchanged — don't rebuild the list rows
            _lastPlayerSig = sig;

            _playerListHandle.Update(c =>
            {
                if (rows.Count == 0)
                {
                    c.AddTextRow(CoopLoc.Get("connect.players.none", "No players connected."));
                    return;
                }
                foreach (var row in rows)
                    c.AddTextRow(row);
            });
        }

        // ----- Button actions ---------------------------------------------------------------------------

        private static void OnCreate()
        {
            if (!IsInGame()) return; // button is disabled out-of-game; the gate-hint row explains why
            SaveSettings();
            // The role is runtime-only now — Apply sets CoopConnection.CurrentMode; nothing is written to the .cfg.
            CoopConnection.Apply(NetMode.Host, "ui-create");
            ApplyButtonStates();
        }

        private static void OnJoin()
        {
            if (!IsInGame()) return; // button is disabled out-of-game; the gate-hint row explains why
            // Do NOT close the menu yet — only a *successful* join should return the player to the game; a failed
            // join keeps the menu open so the error feedback is visible. The close is deferred to PollJoinClose,
            // which fires the moment the handshake resolves. The wedge the menu could cause over the black-screen
            // load is independently handled host-side: the host-driven follow closes any open menu before its fade
            // (NetManualSceneFollower.CloseIfOpen("host-driven-follow")), which on a real join always runs first.
            _closeMenuOnJoinSuccess = true;
            SaveSettings();
            // The role is runtime-only now — Apply sets CoopConnection.CurrentMode; nothing is written to the .cfg.
            CoopConnection.Apply(NetMode.Client, "ui-join"); // synchronously enters NetConnectFeedback.Connecting
            // Link synchronously, before the (async) handshake. The host sends its current scene request on
            // handshake, so the now-linked client's auto-follow then brings it into the host's scene — no
            // separate follow trigger needed (a second one would double-load and corrupt the join; Log185).
            NetLinkState.SetClientLinked(true, "ui-join");
            ApplyButtonStates();
            ApplyJoinFeedback();
        }

        /// <summary>Resolve a pending Join: close the menu once the connection is confirmed, drop the request
        /// (leaving the menu open with its error) if it failed or was torn down. Connecting → keep waiting.</summary>
        private static void PollJoinClose()
        {
            if (!_closeMenuOnJoinSuccess) return;
            if (NetConnectFeedback.Connecting) return; // attempt still in flight
            if (NetContentConsent.IsPending) return;   // SR-4: connected, and the player has not decided yet

            // Resolved. Success = still in Client mode with no recorded error; anything else is a failure/abort.
            bool joined = CoopConnection.CurrentMode == NetMode.Client
                          && string.IsNullOrEmpty(NetConnectFeedback.LastError);
            _closeMenuOnJoinSuccess = false;
            if (joined) CoopMenu.CloseIfOpen("ui-join-success");
        }

        /// <summary>STEAM-4: open the already-running host to Steam P2P joins (additive to Direct IP — never a
        /// replacement) and pop the Steam overlay invite-friends dialog in the same click.</summary>
        private static void OnInviteFriends()
        {
            if (!IsInGame() || CoopConnection.CurrentMode != NetMode.Host) return;
            CoopConnection.EnableSteamHosting("ui-steam-invite");
            ApplySteamState();
        }

        /// <summary>STEAM-4: join a host via a pasted (or invite-auto-filled) Steam ID instead of a typed IP.
        /// Mirrors <see cref="OnJoin"/> — same deferred menu-close-on-success, same client link timing.</summary>
        private static void OnJoinViaSteam()
        {
            if (!IsInGame()) return;
            string raw = (_draftSteamId ?? "").Trim();
            if (!ulong.TryParse(raw, out ulong steamId64) || steamId64 == 0)
            {
                NetConnectFeedback.ReportError(CoopLoc.Get("connect.error.invalidSteamId", "Enter a valid Steam ID (numbers only) — or use Invite Friends / accept a Steam invite."));
                return;
            }
            JoinViaSteam(new CSteamID(steamId64), "ui-join-steam");
        }

        /// <summary>Shared by the manual "Join via Steam" button and the pending-invite auto-join in
        /// <see cref="ApplySteamState"/> — same drafts-save/consume-pending/menu-close/link-timing sequence
        /// either way, only the trigger differs.</summary>
        private static void JoinViaSteam(CSteamID hostId, string reason)
        {
            Plugin.Cfg.LastSteamIdToJoin.Value = hostId.m_SteamID.ToString();
            SteamRichPresenceJoin.ConsumePendingInvite();
            _closeMenuOnJoinSuccess = true;
            CoopConnection.ApplySteamClient(hostId, reason);
            NetLinkState.SetClientLinked(true, reason);
            ApplyButtonStates();
            ApplyJoinFeedback();
        }

        /// <summary>Hard stop: tear the network down entirely (host closes the room / client leaves).</summary>
        private static void OnCloseRoom()
        {
            _closeMenuOnJoinSuccess = false;
            CoopConnection.Stop("ui-close-room"); // returns CoopConnection.CurrentMode to Off
            ApplyButtonStates();
        }

        // ----- Drafts / config --------------------------------------------------------------------------

        private static void LoadDraftsFromConfig()
        {
            _draftName    = Plugin.Cfg.PlayerName.Value;
            _draftAddress = Plugin.Cfg.HostAddress.Value;
            _draftPort    = Plugin.Cfg.HostPort.Value.ToString();
            _draftKey     = Plugin.Cfg.ConnectionKey.Value;
            _draftSteamId = Plugin.Cfg.LastSteamIdToJoin.Value;

            // UI-3d: auto-seed the name from Steam while it's still the generic default — SULFUR already knows the
            // persona name (it logs "playing as …" at startup). A name the player has personally set is left alone.
            if ((string.IsNullOrWhiteSpace(_draftName) || _draftName == "Player")
                && SteamIdentity.TryGetPersonaName(out var steamName))
                _draftName = steamName;
        }

        /// <summary>Persist the edited fields to config. Does NOT touch the connection or NetworkMode (the role
        /// is decided by Create vs Join).</summary>
        private static void SaveSettings()
        {
            Plugin.Cfg.PlayerName.Value  = string.IsNullOrWhiteSpace(_draftName) ? "Player" : _draftName.Trim();
            Plugin.Cfg.HostAddress.Value = string.IsNullOrWhiteSpace(_draftAddress) ? "127.0.0.1" : _draftAddress.Trim();
            if (int.TryParse(_draftPort, out var port) && port > 0 && port < 65536)
                Plugin.Cfg.HostPort.Value = port;
            Plugin.Cfg.ConnectionKey.Value = _draftKey ?? "";
            Plugin.Cfg.LastSteamIdToJoin.Value = _draftSteamId ?? "";
        }

        /// <summary>Identity of the current draft field values, used to detect edits for auto-save.</summary>
        private static string DraftSig()
            => $"{_draftName}\0{_draftAddress}\0{_draftPort}\0{_draftKey}\0{_draftSteamId}";

        /// <summary>Auto-save: persist the drafts whenever they've changed since the last save. Called from the
        /// throttled Tick, so editing a field saves within ~0.4s with no explicit Save button and no per-keystroke
        /// disk churn. Validation/fallbacks live in SaveSettings (an unparsable port just leaves the old one).</summary>
        private static void AutoSaveDrafts()
        {
            string sig = DraftSig();
            if (sig == _lastSavedSig) return;
            _lastSavedSig = sig;
            SaveSettings();
        }

        // ----- Helpers ----------------------------------------------------------------------------------

        private static void ResetHandles()
        {
            _ctx                = null;
            _consentViewCtx     = null;
            _statusHandle       = null;
            _joinFeedbackHandle = null;
            _gateHintHandle     = null;
            _lanIpHandle        = null;
            _createHandle       = null;
            _joinHandle         = null;
            _playerListHandle   = null;
            _lastPlayerSig      = "\0";
            _steamUnavailableHandle   = null;
            _yourSteamIdHandle        = null;
            _steamInviteHandle        = null;
            _steamJoinHandle          = null;
            _steamPendingInviteHandle = null;
            _steamIdInputField        = null;
            _ffSessionHandle          = null;
            _ffToggleOption           = null;
            _ffLockApplied            = false;
            _slSessionHandle          = null;
            _slToggleOption           = null;
            _slLockApplied            = false;
            _epSessionHandle          = null;
            _epToggleOption           = null;
            _epLockApplied            = false;
            _fdSessionHandle          = null;
            _fdToggleOption           = null;
            foreach (var row in _balanceRows) row.Reset();
            _fdLockApplied            = false;
            _devVoteStatusHandle      = null;
            _devVoteButton            = null;
        }

        // FF-1: persist the toggle (coop.json, via Setting<T>) and, when currently hosting, broadcast the new
        // session value immediately so connected clients' gates and hit proxies react without a rejoin.
        // FF-1b: a client can never commit through here — the row is locked, but if a click slips through anyway
        // (e.g. between the role change and the next Tick) the value is discarded and the mirror re-asserted, so
        // the host's session value can never silently overwrite the client's own saved preference.
        private static void OnFriendlyFireToggled(bool value)
        {
            if (CoopConnection.CurrentMode == NetMode.Client)
            {
                ApplySessionFriendlyFireControl();
                return;
            }
            bool changed = false;
            try
            {
                changed = Plugin.Cfg.FriendlyFire.Value != value;
                Plugin.Cfg.FriendlyFire.Value = value;
            }
            catch { }
            try
            {
                if (CoopConnection.CurrentMode == NetMode.Host)
                {
                    CoopConnection.Service?.BroadcastSessionSettings("ui-toggle");
                    // SS-Toast: the host sees its own change too (clients toast on receive, see
                    // NetService.HandleSessionSettings). Offline toggles notify nobody.
                    if (changed)
                        CoopToasts.NotifySessionSetting(CoopLoc.Get("session.friendlyFire.label", "Friendly fire"), value);
                }
            }
            catch (Exception e) { Plugin.Log?.Warn($"[CoopUi] friendly-fire broadcast failed: {e.Message}"); }
        }

        // SL-4: shared-loot toggle — same host-authoritative shape as FF. A client can't change it (the row is locked and
        // mirrors the host's value); the host edits its ShareAllLoot config, broadcasts the session settings, and toasts.
        private static void OnSharedLootToggled(bool value)
        {
            if (CoopConnection.CurrentMode == NetMode.Client)
            {
                ApplySessionSharedLootControl();
                return;
            }
            bool changed = false;
            try
            {
                changed = Plugin.Cfg.ShareAllLoot.Value != value;
                Plugin.Cfg.ShareAllLoot.Value = value;
            }
            catch { }
            try
            {
                if (CoopConnection.CurrentMode == NetMode.Host)
                {
                    CoopConnection.Service?.BroadcastSessionSettings("ui-toggle");
                    if (changed)
                        CoopToasts.NotifySessionSetting(CoopLoc.Get("session.sharedLoot.label", "Shared loot"), value);
                }
            }
            catch (Exception e) { Plugin.Log?.Warn($"[CoopUi] shared-loot broadcast failed: {e.Message}"); }
        }

        // EM-4: shared-endless-progress toggle — same host-authoritative shape as SL/FF. A client can't change it (the
        // row is locked and mirrors the host's value); the host edits its SharedEndlessProgress config, broadcasts the
        // session settings, and toasts.
        private static void OnSharedEndlessProgressToggled(bool value)
        {
            if (CoopConnection.CurrentMode == NetMode.Client)
            {
                ApplySessionEndlessProgressControl();
                return;
            }
            bool changed = false;
            try
            {
                changed = Plugin.Cfg.SharedEndlessProgress.Value != value;
                Plugin.Cfg.SharedEndlessProgress.Value = value;
            }
            catch { }
            try
            {
                if (CoopConnection.CurrentMode == NetMode.Host)
                {
                    CoopConnection.Service?.BroadcastSessionSettings("ui-toggle");
                    if (changed)
                        CoopToasts.NotifySessionSetting(CoopLoc.Get("session.sharedEndless.label", "Shared endless progress"), value);
                }
            }
            catch (Exception e) { Plugin.Log?.Warn($"[CoopUi] shared-endless broadcast failed: {e.Message}"); }
        }

        // EM-5c: first-damage-vs-last-hit toggle — same host-authoritative shape.
        private static void OnEndlessXpFirstDamageToggled(bool value)
        {
            if (CoopConnection.CurrentMode == NetMode.Client)
            {
                ApplySessionXpFirstDamageControl();
                return;
            }
            bool changed = false;
            try
            {
                changed = Plugin.Cfg.EndlessXpFirstDamage.Value != value;
                Plugin.Cfg.EndlessXpFirstDamage.Value = value;
            }
            catch { }
            try
            {
                if (CoopConnection.CurrentMode == NetMode.Host)
                {
                    CoopConnection.Service?.BroadcastSessionSettings("ui-toggle");
                    if (changed)
                        CoopToasts.NotifySessionSetting(CoopLoc.Get("session.xpFirstDamage.label", "Endless XP: first-damage (Independent mode)"), value);
                }
            }
            catch (Exception e) { Plugin.Log?.Warn($"[CoopUi] xp-first-damage broadcast failed: {e.Message}"); }
        }

        // VOTE-1: the local player proposes the dev-mode vote. Host starts it locally; a client asks the host, which
        // validates and starts. The proposer implicitly agrees (CoopVoteManager).
        private static void OnProposeDevModeVote()
            => CoopVoteManager.ProposeDevModeVote(Time.realtimeSinceStartup);

        // VOTE-1: refresh the "Session events" status line + propose-button enabled state each tick.
        private static void ApplyDevVoteControl()
        {
            if (_devVoteStatusHandle == null || _devVoteButton == null) return;
            var mode = CoopConnection.CurrentMode;
            string text;
            if (mode == NetMode.Off)
                text = CoopLoc.Get("connect.devVote.solo", "Developer mode follows your launch setting while solo.");
            else if (NetSessionSettings.DeveloperModeEnabled)
                text = CoopLoc.Get("connect.devVote.on", "Developer mode: On (this session).");
            else
            {
                var vote = CoopVoteManager.Current;
                if (vote != null && vote.HasVote && vote.Phase == VotePhase.Active && vote.Kind == VoteKind.EnableDevMode)
                    text = CoopLoc.Format("connect.devVote.active",
                        "Vote in progress — {agree}/{total} agreed, {secs}s left. Press Y / N in game.",
                        ("agree", vote.AgreeCount.ToString()),
                        ("total", vote.Total.ToString()),
                        ("secs", Mathf.CeilToInt(vote.SecondsRemaining).ToString()));
                else
                    text = CoopLoc.Get("connect.devVote.off", "Developer mode: Off — propose a vote to enable it for everyone.");
            }
            _devVoteStatusHandle.SetText(text);
            _devVoteButton.SetInteractable(CoopVoteManager.CanProposeDevModeVote());
        }

        // FF-1b: keep the FF row role-correct each tick. Client: locked (label + checkbox greyed, mouse/keyboard
        // blocked) and the checkbox mirrors the host's synced session value via SetIsOnWithoutNotify (no callback,
        // no save). Host/off: unlocked and the checkbox shows this machine's own saved setting (also restores it
        // after leaving a room where the mirror had moved it).
        private static void ApplySessionFriendlyFireControl()
        {
            bool isClient = CoopConnection.CurrentMode == NetMode.Client;

            if (_ffToggleOption != null)
            {
                var checkbox = FfCheckboxField?.GetValue(_ffToggleOption) as UnityEngine.UI.Toggle;
                if (isClient != _ffLockApplied)
                {
                    ApplyFfRowLock(isClient);
                    _ffLockApplied = isClient;
                }
                bool desired = isClient ? NetSessionSettings.FriendlyFireEnabled
                                        : ReadBool(() => Plugin.Cfg.FriendlyFire.Value, false);
                if (checkbox != null && checkbox.isOn != desired)
                    checkbox.SetIsOnWithoutNotify(desired);
            }

            // The read-only "session friendly fire" line — shown only while connected as a client.
            if (_ffSessionHandle == null) return;
            if (isClient)
            {
                _ffSessionHandle.SetText(CoopLoc.Format("connect.ffSession", "Session friendly fire: {state} (set by host)",
                    ("state", NetSessionSettings.FriendlyFireEnabled ? CoopLoc.Get("common.onUpper", "ON") : CoopLoc.Get("common.offUpper", "OFF"))));
                _ffSessionHandle.SetColor(NeutralColor);
                _ffSessionHandle.SetVisible(true);
            }
            else
            {
                _ffSessionHandle.SetVisible(false);
            }
        }

        // FF-1c: lock/unlock the FF row's visuals + input. The native SetLocked is unusable on a lib-built row:
        // its IL recolors the label with the serialized lockedTextColor/normalTextColor fields, which are never
        // initialized outside the game's own prefab — both default to (0,0,0,0), so locking made the label VANISH
        // (and a later unlock would have wiped it permanently). Instead a CanvasGroup on the row root dims the whole
        // row uniformly (label + checkbox) and blocks all pointer input (`interactable` gates every child Selectable
        // incl. the Toggle; `blocksRaycasts=false` makes the row fully inert); the private IsLocked field is still
        // set so the keyboard/controller `Use()` path early-returns. No text color is ever touched.
        private static void ApplyFfRowLock(bool locked)
        {
            if (_ffToggleOption == null) return;
            try { FfIsLockedField?.SetValue(_ffToggleOption, locked); } catch { }
            var go = _ffToggleOption.gameObject;
            var cg = go.GetComponent<CanvasGroup>();
            if (cg == null) cg = go.AddComponent<CanvasGroup>();
            cg.alpha = locked ? 0.45f : 1f;
            cg.interactable = !locked;
            cg.blocksRaycasts = !locked;
        }

        // SL-4: keep the shared-loot row role-correct each tick — identical logic to ApplySessionFriendlyFireControl.
        private static void ApplySessionSharedLootControl()
        {
            bool isClient = CoopConnection.CurrentMode == NetMode.Client;

            if (_slToggleOption != null)
            {
                var checkbox = FfCheckboxField?.GetValue(_slToggleOption) as UnityEngine.UI.Toggle;
                if (isClient != _slLockApplied)
                {
                    ApplySharedLootRowLock(isClient);
                    _slLockApplied = isClient;
                }
                bool desired = isClient ? NetSessionSettings.SharedLootEnabled
                                        : ReadBool(() => Plugin.Cfg.ShareAllLoot.Value, false);
                if (checkbox != null && checkbox.isOn != desired)
                    checkbox.SetIsOnWithoutNotify(desired);
            }

            if (_slSessionHandle == null) return;
            if (isClient)
            {
                _slSessionHandle.SetText(CoopLoc.Format("connect.slSession", "Session shared loot: {state} (set by host)",
                    ("state", NetSessionSettings.SharedLootEnabled ? CoopLoc.Get("common.onUpper", "ON") : CoopLoc.Get("common.offUpper", "OFF"))));
                _slSessionHandle.SetColor(NeutralColor);
                _slSessionHandle.SetVisible(true);
            }
            else
            {
                _slSessionHandle.SetVisible(false);
            }
        }

        private static void ApplySharedLootRowLock(bool locked)
        {
            if (_slToggleOption == null) return;
            try { FfIsLockedField?.SetValue(_slToggleOption, locked); } catch { }
            var go = _slToggleOption.gameObject;
            var cg = go.GetComponent<CanvasGroup>();
            if (cg == null) cg = go.AddComponent<CanvasGroup>();
            cg.alpha = locked ? 0.45f : 1f;
            cg.interactable = !locked;
            cg.blocksRaycasts = !locked;
        }

        // EM-4: keep the shared-endless-progress row role-correct each tick — identical logic to the SL/FF controls.
        private static void ApplySessionEndlessProgressControl()
        {
            bool isClient = CoopConnection.CurrentMode == NetMode.Client;

            if (_epToggleOption != null)
            {
                var checkbox = FfCheckboxField?.GetValue(_epToggleOption) as UnityEngine.UI.Toggle;
                if (isClient != _epLockApplied)
                {
                    ApplyEndlessProgressRowLock(isClient);
                    _epLockApplied = isClient;
                }
                bool desired = isClient ? NetSessionSettings.SharedEndlessProgressEnabled
                                        : ReadBool(() => Plugin.Cfg.SharedEndlessProgress.Value, true);
                if (checkbox != null && checkbox.isOn != desired)
                    checkbox.SetIsOnWithoutNotify(desired);
            }

            if (_epSessionHandle == null) return;
            if (isClient)
            {
                _epSessionHandle.SetText(CoopLoc.Format("connect.epSession", "Session endless progress: {state} (set by host)",
                    ("state", NetSessionSettings.SharedEndlessProgressEnabled ? CoopLoc.Get("common.shared", "Shared") : CoopLoc.Get("common.independent", "Independent"))));
                _epSessionHandle.SetColor(NeutralColor);
                _epSessionHandle.SetVisible(true);
            }
            else
            {
                _epSessionHandle.SetVisible(false);
            }
        }

        private static void ApplyEndlessProgressRowLock(bool locked)
        {
            if (_epToggleOption == null) return;
            try { FfIsLockedField?.SetValue(_epToggleOption, locked); } catch { }
            var go = _epToggleOption.gameObject;
            var cg = go.GetComponent<CanvasGroup>();
            if (cg == null) cg = go.AddComponent<CanvasGroup>();
            cg.alpha = locked ? 0.45f : 1f;
            cg.interactable = !locked;
            cg.blocksRaycasts = !locked;
        }

        // EM-5c: keep the XP-attribution row role-correct each tick — identical logic to the other session toggles.
        private static void ApplySessionXpFirstDamageControl()
        {
            bool isClient = CoopConnection.CurrentMode == NetMode.Client;

            if (_fdToggleOption != null)
            {
                var checkbox = FfCheckboxField?.GetValue(_fdToggleOption) as UnityEngine.UI.Toggle;
                if (isClient != _fdLockApplied)
                {
                    ApplyXpFirstDamageRowLock(isClient);
                    _fdLockApplied = isClient;
                }
                bool desired = isClient ? NetSessionSettings.EndlessXpFirstDamageEnabled
                                        : ReadBool(() => Plugin.Cfg.EndlessXpFirstDamage.Value, false);
                if (checkbox != null && checkbox.isOn != desired)
                    checkbox.SetIsOnWithoutNotify(desired);
            }

            if (_fdSessionHandle == null) return;
            if (isClient)
            {
                _fdSessionHandle.SetText(CoopLoc.Format("connect.fdSession", "Session XP attribution: {state} (set by host)",
                    ("state", NetSessionSettings.EndlessXpFirstDamageEnabled ? CoopLoc.Get("common.firstDamage", "First-damage") : CoopLoc.Get("common.lastHit", "Last-hit"))));
                _fdSessionHandle.SetColor(NeutralColor);
                _fdSessionHandle.SetVisible(true);
            }
            else
            {
                _fdSessionHandle.SetVisible(false);
            }
        }

        private static void ApplyXpFirstDamageRowLock(bool locked)
        {
            if (_fdToggleOption == null) return;
            try { FfIsLockedField?.SetValue(_fdToggleOption, locked); } catch { }
            var go = _fdToggleOption.gameObject;
            var cg = go.GetComponent<CanvasGroup>();
            if (cg == null) cg = go.AddComponent<CanvasGroup>();
            cg.alpha = locked ? 0.45f : 1f;
            cg.interactable = !locked;
            cg.blocksRaycasts = !locked;
        }

        private static SulfurButtonHandle Handle(IReadOnlyList<SulfurButtonHandle> handles, int index)
            => handles != null && index >= 0 && index < handles.Count ? handles[index] : null;

        private static bool ReadBool(Func<bool> read, bool fallback)
        {
            try { return read(); } catch { return fallback; }
        }

        private static int ReadInt(Func<int> read, int fallback)
        {
            try { return read(); } catch { return fallback; }
        }

        private static string KeyText(Func<string> read)
        {
            try { return read(); } catch { return "(unset)"; }
        }

        // PAD-1/PAD-2: a player who opened the page with a gamepad also sees its button. The .cfg key stays in full.
        private static string WithPadButton(string key)
        {
            string? button = PlayerInput.InteractButton.PadGlyph();
            return button == null ? key : key + " / " + button;
        }

        private static void OpenUrl(string url)
        {
            try { Application.OpenURL(url); }
            catch (Exception e) { Plugin.Log?.Warn($"[CoopUi] open URL failed: {e.Message}"); }
        }

        /// <summary>True when a save is loaded and the player is in a run (not the title screen). SULFUR runs all
        /// gameplay — the hub and every generated level — inside one persistent Unity scene, <c>GameScene</c>
        /// (loaded by the game's <c>LoadGameScene</c>); the title screen is its own <c>MainMenu</c> scene. The
        /// active Unity scene is therefore the authoritative "is a save loaded" signal. (loadingMode is NOT: a
        /// save loaded into the hub uses loadingMode=Menu, same as the title backdrop — Log189. PlayerUnit is
        /// NOT either: the menu backdrop has one too.) Networking-independent, so the gate holds before connect.</summary>
        private static bool IsInGame()
        {
            try
            {
                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? "";
                return string.Equals(scene, "GameScene", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }
}
#endif
