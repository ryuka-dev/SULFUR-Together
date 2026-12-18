using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.LevelGeneration;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.World;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// GV-1 (#31): ammo and money handed to a teammate as one world pickup, a <b>resource parcel</b>.
    ///
    /// <para>Ammo and money are counters (<c>EntityStats</c> world resources), not bag items, so the game has nothing
    /// to drop. Its pickups for them (the <c>Ammo_</c> boxes, the <c>Currency_</c> coins and bills) are auto-consumed,
    /// and each always grants the fixed amount in its <c>resourceOnConsume</c>: the pickup's data is not read.</para>
    ///
    /// <para>A parcel is one of those vanilla pickups spawned the way the game drops a bag item (with an
    /// <c>InventoryData</c>), whose <c>identifier</c> is <see cref="Marker"/> and whose <c>quantity</c> is the exact
    /// amount. Carrying an <c>InventoryData</c> makes it a player drop, so the existing world-drop sync mirrors it in
    /// every loot mode and the host gives it to whoever reaches it first. Nothing new crosses the wire: quantity and
    /// identifier already travel in <c>WorldPickupSpawn</c>.</para>
    ///
    /// <para>Whoever takes it is credited the exact amount through <see cref="Receive"/> (from the <c>ItemGrid.AddItem</c>
    /// prefix), not the box's fixed amount and not scaled by Endless mode's ammo multiplier, so passing ammo back and
    /// forth makes none. What does not fit under the taker's backpack limit is dropped again as a new parcel. Crediting
    /// does not depend on a session: a parcel left in the host's world when one ends still pays.</para>
    ///
    /// <para>The counters stay each player's own (invariant 2): a parcel is debited from the giver's counter when it is
    /// dropped and credited to a counter only by the player who takes it.</para>
    /// </summary>
    internal static class ResourceParcels
    {
        /// <summary><c>InventoryData.identifier</c> of a parcel. The game reads that field only to resolve a legacy
        /// save's missing item id, which a parcel never is.</summary>
        internal const string Marker = "SULFURTogether.ResourceParcel/1";

        /// <summary>The amount one press gives for money. Ammo gives one box's worth (its pickup's amount).</summary>
        private const int MoneyStep = 100;

        // Per resource: the auto-consumed pickups that grant it, ascending by the amount each grants. Built from the
        // item database on first use and rebuilt if the database object changes.
        private static Dictionary<WorldResources, List<ItemDefinition>>? _parcelItems;
        private static ItemDatabase? _parcelItemsFrom;

        // Remainders that did not fit the taker, dropped on the next tick (never inside the game's pickup loop).
        private struct PendingDrop { public WorldResources Resource; public int Amount; }
        private static readonly List<PendingDrop> _pendingDrops = new List<PendingDrop>();

        // ----------------------------------------------------------------- what can be given

        /// <summary>Whether a player can hand this resource over: it lives in the backpack (not stash-only), the game
        /// lets it move between backpack and stash, and some auto-consumed pickup grants it. That is the six ammo types
        /// and money; amulet charge and stamps fall out.</summary>
        public static bool IsGiveable(WorldResource? resource)
        {
            if (resource == null || !resource.depositable || resource.onlyInStash) return false;
            return CandidatesFor(resource.id) != null;
        }

        /// <summary>How much one press drops: a box's worth for ammo, <see cref="MoneyStep"/> for money.</summary>
        public static int StepFor(WorldResources resource)
        {
            if (resource == WorldResources.Resource_SulfCoin) return MoneyStep;
            var items = CandidatesFor(resource);
            return items != null ? Mathf.Max(1, GrantOf(items[0])) : 1;
        }

        // ----------------------------------------------------------------- drop (giver)

        /// <summary>
        /// Spawn <paramref name="amount"/> of <paramref name="resource"/> as one parcel where the local player looks,
        /// as <c>InventoryItem.DropFromPlayer</c> places a dropped item. Does not touch the counter: the caller has
        /// already debited it and must refund on false. A give (<paramref name="toOthers"/>) is refused in a session whose
        /// link cannot carry the parcel; a remainder of a parcel this player received is theirs and drops regardless.
        /// </summary>
        public static bool TryDrop(WorldResources resource, int amount, bool toOthers = true)
        {
            try
            {
                if (amount <= 0) return false;
                ItemDefinition? item = ParcelItemFor(resource, amount);
                if (item == null)
                {
                    NetLogger.Warn($"[Give] no pickup grants {resource}; nothing dropped");
                    return false;
                }
                // In a session the parcel must reach the others; one whose item id cannot cross the link would exist
                // only here, and taking it back would be all anyone could do with it.
                if (toOthers && NetGameplaySyncBridge.IsSessionActive && !NetGameplaySyncBridge.CanMirrorItemId(item.id.value))
                {
                    NetLogger.Warn($"[Give] {item.name} cannot be sent to the other players; nothing dropped");
                    return false;
                }

                var gm = StaticInstance<GameManager>.Instance;
                var im = StaticInstance<InteractionManager>.Instance;
                Player? player = gm != null ? gm.PlayerScript : null;
                Unit? unit = gm != null ? gm.PlayerUnit : null;
                if (im == null || player == null || unit == null) return false;

                // Where the game drops an item thrown out of the backpack (InventoryItem's drop uses the default reach).
                Vector3 position = player.GeometryHitDirectionLooking() + Vector3.up * 0.1f;
                // SpawnPickup falls back to the closest room and throws after the pickup is already out if there is
                // none (it adds the pickup to that room's LOD list); settle the room first so that cannot happen.
                Room? room = unit.currentRoom;
                if (room == null || room.roomLOD == null) room = Room.FindClosestRoom(position);
                if (room == null || room.roomLOD == null)
                {
                    NetLogger.Warn($"[Give] no room to drop {amount} {resource} in; nothing dropped");
                    return false;
                }

                var data = new InventoryData(item.id, 0, 0, amount, 0, CaliberTypes.None,
                    new ItemAttributeCollectionData { itemAttributes = Array.Empty<ItemAttributeData>() },
                    Array.Empty<ItemId>(), Array.Empty<ItemId>(), 0, item.inventorySize.x, item.inventorySize.y);
                data.identifier = Marker; // set before the spawn: the world-drop capture reads it there
                return Spawn(im, position, item, room, data, resource, amount);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[Give] drop of {amount} {resource} failed: {ex.Message}");
                return false;
            }
        }

        // Once SpawnPickup has been entered the parcel may be in the world even if something throws (the game's own
        // tail, another mod's postfix, the steps after it), and the caller gives the amount back on false: from here
        // on only a pickup that certainly was not made reports false, so a failure loses no more than the parcel's
        // own bookkeeping and never pays twice.
        private static bool Spawn(InteractionManager im, Vector3 position, ItemDefinition item, Room room,
            InventoryData data, WorldResources resource, int amount)
        {
            Pickup pickup;
            try
            {
                pickup = im.SpawnPickup(position, false, item, room, data);
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[Give] dropping {amount} {resource} threw after the spawn began ({ex.Message}); "
                    + "counted as dropped");
                return true;
            }
            if (pickup == null) return false;

            try { KeepFromDropper(pickup); }
            catch (Exception ex) { NetLogger.Warn($"[Give] parcel left free to slide back to its dropper ({ex.Message})"); }
            try { StaticInstance<SoundBankUI>.Instance?.PlayClip(UISounds.UI_InventoryDiscardItem); }
            catch { /* the sound is feedback only */ }

            if (Plugin.Cfg.LogWorldItemDropSync.Value)
                NetLogger.Info($"[Give] dropped {amount} {resource} as {item.name} at {position}");
            return true;
        }

        // Every auto-consumed pickup slides to the nearest player and is taken on touch. The dropper is the nearest
        // player the moment it lands, so without this the parcel would come straight back. The game skips all of that
        // for a pickup until its delayedStartTime; on the dropper's machine that time never comes. Taking it back by
        // pressing interact still works (selection does not look at the delay), and on every other machine the mirror
        // is an ordinary pickup.
        private static MethodInfo? _setDelayedStartTime;
        private static bool _setDelayedStartTimeResolved;

        private static void KeepFromDropper(Pickup pickup)
        {
            if (!_setDelayedStartTimeResolved)
            {
                _setDelayedStartTimeResolved = true;
                _setDelayedStartTime = AccessTools.PropertySetter(typeof(Interactable), "delayedStartTime");
                if (_setDelayedStartTime == null)
                    NetLogger.Warn("[Give] Interactable.delayedStartTime setter not found; a dropped parcel can slide back to the player who dropped it");
            }
            _setDelayedStartTime?.Invoke(pickup, new object[] { float.PositiveInfinity });
        }

        // ----------------------------------------------------------------- take (receiver)

        /// <summary>Whether this pickup data marks a parcel. Decided by the marker alone, so a parcel whose content is
        /// unusable is still never paid out as the box's fixed amount.</summary>
        public static bool IsParcel(InventoryData? data)
            => data != null && string.Equals(data.identifier, Marker, StringComparison.Ordinal);

        /// <summary>
        /// Credit a parcel to the local player in place of vanilla's fixed-amount consume. Called from the
        /// <c>ItemGrid.AddItem</c> prefix for the player's own grid; the parcel is used up either way.
        /// </summary>
        public static void Receive(ItemGrid grid, ItemDefinition item, InventoryData data, bool announce)
        {
            try
            {
                if (!TryResolve(item, data, out WorldResources resource, out WorldResource? asset, out int amount))
                {
                    NetLogger.Warn($"[Give] a parcel of {item?.name ?? "?"} x{data?.quantity ?? 0} is not a valid ammo or money parcel; nothing credited");
                    return;
                }

                var gm = StaticInstance<GameManager>.Instance;
                Unit? unit = gm != null ? gm.PlayerUnit : null;
                EntityStats? stats = unit != null ? unit.Stats : null;
                if (stats == null)
                {
                    NetLogger.Warn($"[Give] no player stats; {amount} {resource} dropped again");
                    _pendingDrops.Add(new PendingDrop { Resource = resource, Amount = amount });
                    return;
                }

                // The same bound TryConsumeResource applies, without its Endless multiplier.
                int limit = stats.UseBackpackLimits ? asset!.maxAmountInBackpack : 0;
                int max = limit == 0 ? asset!.maxAmountStored : limit;
                int room = Mathf.Clamp(max - stats.GetWorldResource(resource), 0, max);
                int credit = Mathf.Min(amount, room);

                if (credit > 0)
                {
                    stats.ModifyWorldResource(resource, credit, "co-op parcel");
                    if (resource == WorldResources.Resource_SulfCoin) BumpMoney(unit!);
                    item.PlayUseSound();
                    if (announce && !item.doNotAnnounce) grid.PlayPickupNote(item, credit);
                    RefreshHeldAmmo();
                }

                int rest = amount - credit;
                if (rest > 0) _pendingDrops.Add(new PendingDrop { Resource = resource, Amount = rest });

                if (Plugin.Cfg.LogWorldItemDropSync.Value)
                    NetLogger.Info($"[Give] received {credit} {resource}" + (rest > 0 ? $", {rest} did not fit and is dropped again" : ""));
            }
            catch (Exception ex)
            {
                NetLogger.Warn($"[Give] receiving a parcel failed: {ex.Message}");
            }
        }

        private static bool TryResolve(ItemDefinition? item, InventoryData? data, out WorldResources resource,
            out WorldResource? asset, out int amount)
        {
            resource = WorldResources.None; asset = null; amount = 0;
            if (item == null || data == null || !item.automaticConsume) return false;
            var grants = item.resourceOnConsume;
            if (grants == null || grants.Count != 1) return false;
            asset = grants[0].resource.GetAsset();
            if (asset == null || !asset.depositable || asset.onlyInStash) return false;
            if (data.quantity <= 0) return false;
            resource = grants[0].resource;
            amount = Mathf.Min(data.quantity, asset.maxAmountStored); // a parcel is never worth more than a counter holds
            return true;
        }

        // The HUD money counter bumps when Unit.moneyIncreasedBump changes, as TryConsumeResource does for coins.
        private static MethodInfo? _setMoneyBump;
        private static bool _setMoneyBumpResolved;

        private static void BumpMoney(Unit unit)
        {
            if (!_setMoneyBumpResolved)
            {
                _setMoneyBumpResolved = true;
                _setMoneyBump = AccessTools.PropertySetter(typeof(Unit), "moneyIncreasedBump");
            }
            _setMoneyBump?.Invoke(unit, new object[] { unit.moneyIncreasedBump + 1 });
        }

        /// <summary>The held weapon reads its reserve once; TryConsumeResource refreshes it after every credit, and a
        /// give refreshes it after every debit.</summary>
        internal static void RefreshHeldAmmo()
        {
            var gm = StaticInstance<GameManager>.Instance;
            var holdable = gm != null && gm.EquipmentManager != null ? gm.EquipmentManager.CurrentHoldable : null;
            if (holdable != null) holdable.GetStoredAmmo();
        }

        // ----------------------------------------------------------------- lifecycle

        /// <summary>Drop the remainders queued by <see cref="Receive"/>. Called every frame from Plugin.Update, also
        /// without a session (a parcel from an ended session still pays out).</summary>
        public static void Tick()
        {
            if (_pendingDrops.Count == 0) return;
            PendingDrop[] batch = _pendingDrops.ToArray();
            _pendingDrops.Clear();
            foreach (var d in batch)
            {
                if (!TryDrop(d.Resource, d.Amount, toOthers: false))
                    NetLogger.Warn($"[Give] {d.Amount} {d.Resource} that did not fit could not be dropped again and is lost");
            }
        }

        // ----------------------------------------------------------------- parcel items

        /// <summary>The pickup that shows a parcel: the largest that grants no more than the parcel holds (a 340-coin
        /// parcel looks like a bill, a 1,500-coin one like a grand), else the smallest.</summary>
        private static ItemDefinition? ParcelItemFor(WorldResources resource, int amount)
        {
            var items = CandidatesFor(resource);
            if (items == null) return null;
            ItemDefinition pick = items[0];
            foreach (var it in items)
                if (GrantOf(it) <= amount) pick = it;
            return pick;
        }

        private static List<ItemDefinition>? CandidatesFor(WorldResources resource)
        {
            var db = AsyncAssetLoading.Instance != null ? AsyncAssetLoading.Instance.itemDatabase : null;
            if (db == null) return null;
            if (_parcelItems == null || !ReferenceEquals(_parcelItemsFrom, db))
            {
                _parcelItems = BuildCandidates(db);
                _parcelItemsFrom = db;
            }
            return _parcelItems.TryGetValue(resource, out var list) ? list : null;
        }

        private static Dictionary<WorldResources, List<ItemDefinition>> BuildCandidates(ItemDatabase db)
        {
            var map = new Dictionary<WorldResources, List<ItemDefinition>>();
            var raw = db.GetRawList();
            if (raw == null) return map;
            foreach (var it in raw)
            {
                if (it == null || !it.automaticConsume || !it.automaticPickup || !it.AllowedInGame) continue;
                var grants = it.resourceOnConsume;
                if (grants == null || grants.Count != 1 || grants[0].amount <= 0) continue;
                if (!map.TryGetValue(grants[0].resource, out var list))
                    map[grants[0].resource] = list = new List<ItemDefinition>();
                list.Add(it);
            }
            foreach (var list in map.Values)
                list.Sort((a, b) => GrantOf(a).CompareTo(GrantOf(b)));
            return map;
        }

        private static int GrantOf(ItemDefinition item) => item.resourceOnConsume[0].amount;
    }
}
