using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Events;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// Phase LD-1b — combat-room door sync for the <c>GameObject.SetActive</c> variant (Lucia, etc.).
    /// <para>A <c>PlayerTrigger</c> the entering player crosses fires <c>GameObject.SetActive(Doors, true)</c> via its
    /// <c>onTriggerEvents</c>. We postfix <c>PlayerTrigger.Trigger</c>, scan that UnityEvent for door-named
    /// <c>SetActive</c> targets, and broadcast their post-trigger state keyed by the trigger's world position. The
    /// receiver finds the matching local trigger and reads ITS OWN event to get its local door reference (a serialized
    /// persistent target, returned even while the door is inactive), then SetActives it.</para>
    /// <para><c>PlayerTrigger</c> lives in the Core assembly but is reached by reflection (consistent with the other
    /// world patches); <c>UnityEvent</c> is read via the public <see cref="UnityEventBase"/> persistent-call API.</para>
    /// </summary>
    internal static class TriggerDoorSyncManager
    {
        private static int _seq;
        private const float MatchEpsilon = 1.0f;

        private static Type? _triggerType;
        private static bool _typeResolved;
        private static FieldInfo? _eventField;
        private static FieldInfo? _onlyOnceField; // PlayerTrigger.onlyOnce (private serialized)

        // RJ-4: the door triggers that have fired in this level on any end (this end's own fires and the ones mirrored
        // here). A one-shot trigger fires once per player, but the room it seals is shared: a player crossing it after
        // someone else did must not seal the room again for everyone.
        private static readonly List<Vector3> _fired = new List<Vector3>();

        // The door states just before each local trigger now running fired (BeforeLocalTrigger -> CaptureLocalTrigger),
        // per trigger: one trigger's events can fire another inside it.
        private sealed class PreTrigger
        {
            public bool WasTriggered;
            public readonly List<(GameObject go, bool active)> Doors = new List<(GameObject, bool)>();
        }
        private static readonly Dictionary<object, PreTrigger> _pre = new Dictionary<object, PreTrigger>();

        private static bool Enabled
        {
            get { try { return Plugin.Cfg.EnableTriggerDoorSync.Value; } catch { return false; } }
        }
        private static bool LogOn
        {
            get { try { return Plugin.Cfg.LogTriggerDoorSync.Value; } catch { return false; } }
        }

        // ----------------------------------------------------------------- capture (PlayerTrigger.Trigger postfix)

        /// <summary>PlayerTrigger.Trigger PREFIX: note whether the trigger had fired and its doors' states, so the postfix
        /// can tell a real fire and undo one that another end's fire already covers.</summary>
        public static void BeforeLocalTrigger(object trigger)
        {
            try
            {
                if (trigger == null) return;
                _pre.Remove(trigger);
                if (!Enabled || !NetGameplaySyncBridge.IsSessionActive) return;
                if (!(trigger is Component c) || c == null) return;
                var targets = ExtractDoorTargets(trigger);
                if (targets.Count == 0) return;
                var pre = new PreTrigger();
                GateSyncManager.TryReadHasBeenTriggered(trigger, out pre.WasTriggered);
                foreach (var t in targets) pre.Doors.Add((t.go, t.go.activeSelf));
                _pre[trigger] = pre;
            }
            catch { }
        }

        public static void CaptureLocalTrigger(object trigger)
        {
            try
            {
                if (!Enabled) return;
                if (!NetGameplaySyncBridge.IsSessionActive) return;
                if (!(trigger is Component c) || c == null) return;

                var targets = ExtractDoorTargets(trigger);
                if (targets.Count == 0) return; // ordinary trigger with no door SetActive — nothing to sync

                // RJ-4: a one-shot trigger that had already fired here did nothing now.
                bool known = _pre.TryGetValue(trigger, out var pre);
                if (known) _pre.Remove(trigger);
                bool onlyOnce = IsOnlyOnce(trigger);
                if (known && onlyOnce && pre!.WasTriggered) return;

                // RJ-4: the room was sealed by another end's crossing of this trigger (it may be open again since): this
                // end's first crossing does not seal it again. Its doors go back to how they were, and nothing is sent.
                if (known && onlyOnce && IsFiredNear(c.transform.position))
                {
                    int restored = 0;
                    foreach (var (go, active) in pre!.Doors)
                        if (go != null && go.activeSelf != active) { go.SetActive(active); restored++; }
                    if (LogOn) NetLogger.Info($"[DoorSync] trigger={c.name} already fired on another end: {restored} door(s) put back, not sent");
                    return;
                }
                NoteFired(c.transform.position);

                var msg = new NetTriggerDoors { Sequence = ++_seq, TriggerPos = c.transform.position };
                foreach (var t in targets)
                    msg.Doors.Add(new NetTriggerDoors.DoorEntry { Name = t.go.name, Active = t.go.activeSelf });

                NetGameplaySyncBridge.ReportLocalTriggerDoors(msg);

                if (LogOn)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var d in msg.Doors) sb.Append(d.Name).Append('=').Append(d.Active ? "on" : "off").Append(' ');
                    NetLogger.Info($"[DoorSync] capture trigger={c.name} pos={c.transform.position} doors=[{sb.ToString().TrimEnd()}]");
                }
            }
            catch (Exception ex) { NetLogger.Warn($"[DoorSync] capture failed: {ex.Message}"); }
        }

        // ----------------------------------------------------------------- mirror (receiving peer)

        public static void ApplyRemote(NetTriggerDoors m)
        {
            try
            {
                if (!Enabled || m == null) return;

                // RJ-4: fired on that end whatever this end has of it, so this end's own first crossing later does not seal
                // the room again. A trigger in a room switched off here is found too: its doors are set all the same.
                NoteFired(m.TriggerPos);
                object trigger = FindMatchTrigger(m.TriggerPos, includeInactive: true);
                if (trigger == null)
                {
                    if (LogOn) NetLogger.Info($"[DoorSync] mirror peer={m.PeerId} no trigger near {m.TriggerPos}");
                    return;
                }

                var targets = ExtractDoorTargets(trigger);
                int applied = 0;
                foreach (var entry in m.Doors)
                {
                    foreach (var t in targets)
                    {
                        if (!string.Equals(t.go.name, entry.Name, StringComparison.Ordinal)) continue;
                        if (t.go.activeSelf != entry.Active) t.go.SetActive(entry.Active);
                        applied++;
                        break;
                    }
                }

                if (LogOn) NetLogger.Info($"[DoorSync] mirror peer={m.PeerId} trigger near {m.TriggerPos} applied={applied}/{m.Doors.Count}");
            }
            catch (Exception ex) { NetLogger.Warn($"[DoorSync] mirror failed: {ex.Message}"); }
        }

        // ----------------------------------------------------------------- RJ-4 arrival catch-up

        /// <summary>HOST: every door trigger fired in this level, with its doors as they are now, for a client that
        /// arrives later.</summary>
        public static List<NetTriggerDoors> BuildCatchUp()
        {
            var list = new List<NetTriggerDoors>();
            if (!Enabled) return list;
            foreach (var pos in _fired)
            {
                object? trigger = FindMatchTrigger(pos, includeInactive: true);
                if (trigger == null) continue;
                var msg = new NetTriggerDoors { TriggerPos = pos };
                foreach (var t in ExtractDoorTargets(trigger))
                    msg.Doors.Add(new NetTriggerDoors.DoorEntry { Name = t.go.name, Active = t.go.activeSelf });
                if (msg.Doors.Count > 0) list.Add(msg);
            }
            return list;
        }

        /// <summary>CLIENT: the trigger has fired on the host; set its doors as the host has them. False while the trigger
        /// is not here yet.</summary>
        public static bool TryApplyCatchUp(Vector3 triggerPos, List<NetTriggerDoors.DoorEntry> doors)
        {
            if (!Enabled) return true;
            NoteFired(triggerPos);
            object? trigger = FindMatchTrigger(triggerPos, includeInactive: true);
            if (trigger == null) return false;
            var targets = ExtractDoorTargets(trigger);
            int applied = 0;
            foreach (var entry in doors)
                foreach (var t in targets)
                {
                    if (!string.Equals(t.go.name, entry.Name, StringComparison.Ordinal)) continue;
                    if (t.go.activeSelf != entry.Active) t.go.SetActive(entry.Active);
                    applied++;
                    break;
                }
            if (LogOn) NetLogger.Info($"[DoorSync] catch-up trigger near {triggerPos} applied={applied}/{doors.Count}");
            return true;
        }

        private static void NoteFired(Vector3 pos)
        {
            if (!IsFiredNear(pos)) _fired.Add(pos);
        }

        private static bool IsFiredNear(Vector3 pos)
        {
            foreach (var p in _fired) if ((p - pos).sqrMagnitude <= MatchEpsilon * MatchEpsilon) return true;
            return false;
        }

        private static bool IsOnlyOnce(object trigger)
        {
            try
            {
                if (_onlyOnceField == null) _onlyOnceField = trigger.GetType().GetField("onlyOnce", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                return _onlyOnceField?.GetValue(trigger) is bool b && b;
            }
            catch { return false; }
        }

        /// <summary>Level change: the triggers belong to the level that is gone.</summary>
        public static void Clear()
        {
            _fired.Clear();
            _pre.Clear();
        }

        // ----------------------------------------------------------------- helpers

        /// <summary>Read a PlayerTrigger's onTriggerEvents persistent calls and return every door-named GameObject that a
        /// <c>SetActive</c> call targets (the door reference, returned even while inactive).</summary>
        private static List<(GameObject go, string name)> ExtractDoorTargets(object trigger)
        {
            var list = new List<(GameObject, string)>();
            try
            {
                if (_eventField == null)
                    _eventField = trigger.GetType().GetField("onTriggerEvents", BindingFlags.Public | BindingFlags.Instance);
                if (!(_eventField?.GetValue(trigger) is UnityEventBase evt)) return list;

                int n = evt.GetPersistentEventCount();
                for (int i = 0; i < n; i++)
                {
                    if (!string.Equals(evt.GetPersistentMethodName(i), "SetActive", StringComparison.Ordinal)) continue;
                    var target = evt.GetPersistentTarget(i);
                    GameObject go = target as GameObject ?? (target as Component)?.gameObject;
                    if (go == null) continue;
                    if (go.name.IndexOf("door", StringComparison.OrdinalIgnoreCase) < 0) continue; // doors only
                    list.Add((go, go.name));
                }
            }
            catch { }
            return list;
        }

        private static object FindMatchTrigger(Vector3 key, bool includeInactive = false)
        {
            try
            {
                var t = ResolveTriggerType();
                if (t == null) return null;
                var all = includeInactive
                    ? UnityEngine.Object.FindObjectsByType(t, FindObjectsInactive.Include, FindObjectsSortMode.None)
                    : UnityEngine.Object.FindObjectsOfType(t);
                Component best = null;
                float bestSqr = MatchEpsilon * MatchEpsilon;
                foreach (var o in all)
                {
                    if (!(o is Component c) || c == null) continue;
                    float sqr = (c.transform.position - key).sqrMagnitude;
                    if (sqr <= bestSqr) { bestSqr = sqr; best = c; }
                }
                return best;
            }
            catch { return null; }
        }

        private static Type ResolveTriggerType()
        {
            if (!_typeResolved)
            {
                _typeResolved = true;
                _triggerType = HarmonyLib.AccessTools.TypeByName("PerfectRandom.Sulfur.Core.World.PlayerTrigger")
                            ?? HarmonyLib.AccessTools.TypeByName("PerfectRandom.Sulfur.Core.PlayerTrigger");
            }
            return _triggerType;
        }
    }
}
