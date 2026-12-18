using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// GU111-3: the weapon prefab of an item, for the visuals and sounds of a teammate's weapon.
    /// <para>Since game 1.1 a ranged gun keeps its prefab in an Addressables reference (<c>prefabRef</c>) and its
    /// <c>prefab</c> field is empty; the game reaches it through <c>WeaponAssetLoading.GetOrLoadWeaponPrefab</c>, which
    /// is async. This asks the game the same way, polls the returned task from the caller's tick (no continuation, so
    /// nothing runs off the main thread or after the session is gone) and remembers the outcome per item.</para>
    /// <para>An item that still carries <c>prefab</c> (melee, throwables, items built by SULFUR Content Lib or another
    /// mod) is answered from it directly, as the game itself does for melee and throwables. An item with neither a
    /// prefab nor a reference (the enemies' guns) is never handed to the game: it would start a load with an empty key.
    /// The load is requested at the lowest priority, the one the game preloads every gun with at boot, so asking never
    /// pins an asset the local player does not use. On PC every gun is preloaded at boot and nothing is unloaded, so
    /// an answer is normally there on the first call; a prefab found destroyed later is asked for again.</para>
    /// </summary>
    internal static class WeaponPrefabSource
    {
        internal enum Lookup
        {
            /// <summary>The prefab is in <c>prefab</c>.</summary>
            Ready,
            /// <summary>Asked for and not loaded yet: ask again on a later frame.</summary>
            Pending,
            /// <summary>This item has no weapon prefab here (not a weapon, no prefab, or the load failed): do not retry.</summary>
            Unavailable,
        }

        private sealed class Entry
        {
            public Task<GameObject>? Load;
            public GameObject? Prefab;
            public bool Failed;
        }

        private static readonly Dictionary<ItemDefinition, Entry> _entries = new Dictionary<ItemDefinition, Entry>();

        public static Lookup TryGet(ItemDefinition? def, out GameObject? prefab)
        {
            prefab = null;
            if (def == null) return Lookup.Unavailable;
            if (def.prefab != null) { prefab = def.prefab; return Lookup.Ready; }
            if (!(def is WeaponSO weapon) || !weapon.hasWeaponRef) return Lookup.Unavailable;

            if (_entries.TryGetValue(def, out var entry))
            {
                if (entry.Failed) return Lookup.Unavailable;
                if (entry.Load == null)
                {
                    if (entry.Prefab != null) { prefab = entry.Prefab; return Lookup.Ready; }
                    _entries.Remove(def); // the asset was released after all: ask the game again
                    entry = null;
                }
            }

            if (entry == null)
            {
                WeaponAssetLoading? loading = WeaponAssetLoading.Instance;
                if (loading == null) return Lookup.Pending; // still booting
                entry = new Entry();
                try { entry.Load = loading.GetOrLoadWeaponPrefab(def, WeaponAssetLoading.LoadPrio.None); }
                catch (Exception ex) { entry.Failed = true; Report(def, ex); }
                _entries[def] = entry;
                if (entry.Failed) return Lookup.Unavailable;
            }

            Task<GameObject> load = entry.Load!;
            if (!load.IsCompleted) return Lookup.Pending;
            entry.Load = null;
            if (load.Status == TaskStatus.RanToCompletion && load.Result != null)
            {
                entry.Prefab = load.Result;
                prefab = entry.Prefab;
                return Lookup.Ready;
            }
            entry.Failed = true;
            Report(def, load.Exception?.GetBaseException()); // reading Exception also marks the fault as observed
            return Lookup.Unavailable;
        }

        private static void Report(ItemDefinition def, Exception? ex)
        {
            try { NetLogger.Warn($"[WeaponPrefab] no prefab for {def.name} (id {def.id.value}): {(ex != null ? ex.GetType().Name + ": " + ex.Message : "the load returned nothing")}"); }
            catch { /* never break the caller over a log line */ }
        }
    }
}
