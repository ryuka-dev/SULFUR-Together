using System;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Audio;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Units;
using SULFURTogether.Networking;
using SULFURTogether.Networking.Gameplay;

namespace SULFURTogether.UI
{
    /// <summary>
    /// GV-2 (#31): give ammo or money from the inventory with the gestures the game already uses for them at the stash.
    ///
    /// <para>The ammo and money rows of the inventory (<c>ResourceDisplayEntry</c>) move resources between backpack and
    /// stash when a stash is open: left click moves 50, holding keeps moving, right click moves all; a gamepad has the
    /// same three. Anywhere else the rows ignore those inputs. In a session, with no service station open, the same
    /// inputs drop the resource instead, as one parcel (<see cref="ResourceParcels"/>): pressing takes one step off the
    /// counter (a box's worth of ammo, 100 money), holding keeps adding steps, releasing drops what was taken; right
    /// click drops all of it. The gamepad's use and use-all do the same; the keyboard's navigation keys do not (see
    /// <see cref="SULFURTogether.Patches.ResourceGivePatches"/>). The row's tooltip lists the two, styled like the
    /// game's own deposit lines.</para>
    ///
    /// <para>Only the backpack counter is given; money in the stash stays there (take it out at the stash first). The
    /// counter is debited as the steps are taken, so the row shows what is left. However the gesture ends (release,
    /// the inventory closing, a station opening, the session ending) what was taken is dropped, and given back if the
    /// drop fails.</para>
    /// </summary>
    internal static class ResourceGiveGesture
    {
        private const float HoldStartDelay = 0.25f; // the game's holdTransferStartDelay
        private const float HoldInterval = 0.1f;    // slower than the stash's 0.03 s: each step is a box, not 50 of 999,999

        // One gesture at a time: the row being held, what it has taken so far.
        private static ResourceDisplayEntry? _entry;
        private static WorldResources _resource;
        private static int _pending;
        private static float _nextStep;

        private static AccessTools.FieldRef<ResourceDisplayEntry, StoragePlaceType>? _storagePlace;
        private static AccessTools.FieldRef<ResourceDisplayEntry, TextMeshProUGUI>? _tooltipText;
        private static AccessTools.FieldRef<ResourceDisplayEntry, Transform>? _tooltip;
        private static bool _fieldsResolved;

        // ----------------------------------------------------------------- inputs (from ResourceGivePatches)

        /// <summary>Left button down, or the gamepad's use: take the first step and start holding.</summary>
        public static void Press(ResourceDisplayEntry entry)
        {
            if (_entry != null) Release(_entry);
            if (!Allowed(entry, out WorldResources resource)) return;
            _entry = entry;
            _resource = resource;
            _pending = 0;
            TakeStep();
            // Nothing to take: no gesture, so ammo picked up while the button stays down is not swept into a parcel.
            if (_pending <= 0) { Reset(); return; }
            _nextStep = Time.unscaledTime + HoldStartDelay;
        }

        /// <summary>Every frame of a row: keep taking steps while held; end the gesture once its inputs stop giving.
        /// </summary>
        public static void Hold(ResourceDisplayEntry entry)
        {
            if (!ReferenceEquals(entry, _entry)) return;
            if (!Allowed(entry, out _)) { Release(entry); return; }
            if (Time.unscaledTime < _nextStep) return;
            TakeStep();
            _nextStep = Time.unscaledTime + HoldInterval;
        }

        /// <summary>Button up, gamepad use released, the row disabled (inventory closed): drop what was taken.</summary>
        public static void Release(ResourceDisplayEntry entry)
        {
            if (!ReferenceEquals(entry, _entry)) return;
            int amount = _pending;
            WorldResources resource = _resource;
            Reset();
            if (amount <= 0) return;
            if (!ResourceParcels.TryDrop(resource, amount)) Refund(resource, amount);
        }

        /// <summary>Right click, or the gamepad's use-all: drop the whole backpack counter.</summary>
        public static void DropAll(ResourceDisplayEntry entry)
        {
            if (_entry != null) Release(_entry);
            if (!Allowed(entry, out WorldResources resource)) return;
            Unit? unit = PlayerUnit();
            if (unit == null || unit.Stats == null) return;
            int amount = unit.Stats.GetWorldResource(resource);
            if (amount <= 0) return;
            Debit(unit, resource, amount);
            if (!ResourceParcels.TryDrop(resource, amount)) Refund(resource, amount);
        }

        /// <summary>
        /// GV-4: a gamepad press gives only from a row whose tooltip, which says what the press does, is on screen. The
        /// inventory keeps sending the two gamepad inputs to the last row navigated to, also after it was closed and opened
        /// again, with the row's highlight and tooltip gone. Such a press shows the tooltip and gives nothing.
        /// </summary>
        public static bool ShownToGamepad(ResourceDisplayEntry entry)
        {
            ResolveFields();
            if (_tooltip == null || entry == null) return true; // cannot tell: as before
            Transform tooltip = _tooltip(entry);
            if (tooltip == null || tooltip.gameObject.activeInHierarchy) return true;
            if (Allowed(entry, out _)) entry.ShowTooltip(true);
            return false;
        }

        /// <summary>Append the give lines to the row's tooltip when its inputs give.</summary>
        public static void AppendTooltip(ResourceDisplayEntry entry, bool shown)
        {
            if (!shown || !Allowed(entry, out WorldResources resource)) return;
            ResolveFields();
            if (_tooltipText == null || _tooltip == null) return;
            TextMeshProUGUI text = _tooltipText(entry);
            if (text == null) return;

            string step = CoopLoc.Format("give.dropValue", "Drop {amount}",
                ("amount", ResourceParcels.StepFor(resource).ToString()));
            string all = CoopLoc.Get("give.dropAll", "Drop all");
            // The same style tags the game puts in front of its deposit lines (they draw the button to press).
            text.text = text.text
                + "\n<style=font/Inventory/DepositValue> " + step
                + "\n<style=font/Inventory/DepositAll> " + all;
            if (_tooltip(entry) is RectTransform rect) LayoutRebuilder.ForceRebuildLayoutImmediate(rect);
        }

        // ----------------------------------------------------------------- steps

        private static void TakeStep()
        {
            Unit? unit = PlayerUnit();
            if (unit == null || unit.Stats == null) return;
            int have = unit.Stats.GetWorldResource(_resource);
            int n = Mathf.Min(ResourceParcels.StepFor(_resource), have);
            if (n <= 0) return;
            Debit(unit, _resource, n);
            _pending += n;
        }

        private static void Debit(Unit unit, WorldResources resource, int amount)
        {
            unit.Stats.ModifyWorldResource(resource, -amount, "co-op give");
            PlayInventoryClip(resource);
            ResourceParcels.RefreshHeldAmmo();
        }

        private static void Refund(WorldResources resource, int amount)
        {
            Unit? unit = PlayerUnit();
            if (unit == null || unit.Stats == null)
            {
                NetLogger.Warn($"[Give] {amount} {resource} could not be dropped or given back");
                return;
            }
            unit.Stats.ModifyWorldResource(resource, amount, "co-op give refund");
            ResourceParcels.RefreshHeldAmmo();
        }

        private static void Reset()
        {
            _entry = null;
            _pending = 0;
            _resource = WorldResources.None;
        }

        private static void PlayInventoryClip(WorldResources resource)
        {
            try
            {
                AudioClip clip = resource.GetAsset().inventoryClip;
                if (clip != null) StaticInstance<SoundBank>.Instance?.PlayClip(clip);
            }
            catch { /* the click is feedback only */ }
        }

        // ----------------------------------------------------------------- when the inputs give

        /// <summary>The row's inputs give when: a session is on (the parcel has someone to reach), the row is the
        /// backpack's (not the stash's), the inventory is open with no service station (the stash keeps its deposit,
        /// a shop or bench keeps its own rules), and the resource can be given.</summary>
        private static bool Allowed(ResourceDisplayEntry entry, out WorldResources resource)
        {
            resource = WorldResources.None;
            try
            {
                if (entry == null) return false;
                if (!Plugin.Cfg.EnableWorldItemDropSync.Value || !NetGameplaySyncBridge.IsSessionActive) return false;

                ResolveFields();
                if (_storagePlace == null || _storagePlace(entry) != StoragePlaceType.Player) return false;

                var ui = StaticInstance<UIManager>.Instance;
                var inventory = ui != null ? ui.InventoryUI : null;
                if (inventory == null || !inventory.IsOpened || inventory.CurrentServiceStation != null) return false;

                WorldResource tracked = entry.TrackedResource;
                if (!ResourceParcels.IsGiveable(tracked)) return false;
                resource = tracked.id;
                return true;
            }
            catch { return false; }
        }

        private static Unit? PlayerUnit()
        {
            var gm = StaticInstance<GameManager>.Instance;
            return gm != null ? gm.PlayerUnit : null;
        }

        private static void ResolveFields()
        {
            if (_fieldsResolved) return;
            _fieldsResolved = true;
            try
            {
                _storagePlace = AccessTools.FieldRefAccess<ResourceDisplayEntry, StoragePlaceType>("storagePlace");
                _tooltipText = AccessTools.FieldRefAccess<ResourceDisplayEntry, TextMeshProUGUI>("tooltipText");
                _tooltip = AccessTools.FieldRefAccess<ResourceDisplayEntry, Transform>("tooltip");
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"[Give] ResourceDisplayEntry fields not found ({ex.Message}); giving from the inventory is off");
            }
        }
    }
}
