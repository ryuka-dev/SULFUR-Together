using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// World item-drop sync (player-thrown items first; all loot later under a host room-setting toggle).
    /// <para>Every dynamic world pickup is born through the single chokepoint
    /// <c>InteractionManager.SpawnPickup(...)</c>. A pickup that carries a non-null <c>InventoryData</c> was
    /// <b>dropped by the player</b> (<c>Pickup.DroppedByPlayer</c>); loot carries <c>null</c>. The mode filter keys on
    /// exactly that: Independent mode syncs only player drops, Shared mode syncs every pickup.</para>
    ///
    /// <para><b>Identity.</b> World-pickup positions are NOT deterministic across peers (drop position depends on the
    /// local player's aim raycast; loot uses random impulse + per-peer RNG), so — unlike <see cref="NetBreakableBreak"/>
    /// — we cannot match by position. Each synced pickup gets a composite id <c>{OwnerPeerId, Seq}</c> assigned by the
    /// dropping peer (globally unique with no round-trip), carried on the spawn event and referenced by the take/removed
    /// events.</para>
    ///
    /// <para><b>Topology.</b> Spawn is optimistic + peer-authoritative (the dropping peer spawns its real pickup
    /// instantly and broadcasts; same Client→Host→relay shape as <c>PlayerWeaponFire</c>/<c>BreakableBreak</c>). Take is
    /// host-authoritative (first requester wins): a client asks the host, the host grants exactly one and broadcasts the
    /// removal so the item vanishes on every screen and only the winner receives it. This gives the future Shared-loot
    /// "first picker takes it, it disappears for everyone" semantics for free.</para>
    /// </summary>
    internal sealed class NetWorldPickupSpawn
    {
        /// <summary>A copy that shares this message's arrays. Whoever changes an array on the copy assigns a new one.
        /// </summary>
        public NetWorldPickupSpawn ShallowCopy() => (NetWorldPickupSpawn)MemberwiseClone();

        // ---- identity ----
        public string OwnerPeerId { get; set; } = ""; // dropping peer (set by the dropper, not re-stamped by host)
        public ushort Seq         { get; set; }       // dropper-local monotonic sequence

        // ---- scene context (a receiver in a different level ignores it) ----
        public string ChapterName  { get; set; } = "";
        public int    LevelIndex   { get; set; } = -1;
        public bool   HasLevelSeed { get; set; }
        public int    LevelSeed    { get; set; }

        // ---- world placement ----
        public Vector3 Position { get; set; }

        // ---- item ----
        public ushort ItemId { get; set; } // ItemDefinition / WeaponSO id (ItemId.value)

        // ---- DIY payload (only meaningful when HasData; loot has none) ----
        public bool     HasData        { get; set; }
        public ushort[] AttachmentIds  { get; set; } = System.Array.Empty<ushort>();
        public ushort[] EnchantmentIds { get; set; } = System.Array.Empty<ushort>();
        public int      CaliberId      { get; set; } // CaliberTypes enum
        public int      CurrentAmmo    { get; set; }
        public int      Quantity       { get; set; } = 1;
        public bool     Rotated        { get; set; }
        // Serialized item attributes that round-trip on re-pickup (only Durability+Experience survive
        // ItemStats.LoadAttributesFromData; everything else is rebuilt from attachments/enchantments/caliber).
        public ushort[] AttrIds        { get; set; } = System.Array.Empty<ushort>();   // ItemAttributes enum
        public float[]  AttrValues     { get; set; } = System.Array.Empty<float>();    // CharacterStat.BaseValue
        /// <summary>WID-4: <c>InventoryData.identifier</c>, verbatim. The game only reads it for a legacy save whose item
        /// id is missing, so on a live item it is free text that mods use to keep per-item state with the item (the
        /// More RPG mod stores an item's whole roll there). Not carrying it rebuilt every dropped item without it.</summary>
        public string   Identifier     { get; set; } = "";

        /// <summary>Upper bound on <see cref="Identifier"/>, in UTF-8 bytes. A string on the wire carries its byte count
        /// in a ushort and its encoder refuses lone surrogates, so the limit is on bytes, not characters; this one is
        /// generous next to what a mod stores per item and well under that ushort.</summary>
        public const int MaxIdentifierBytes = 32768;

        private static readonly System.Text.UTF8Encoding StrictUtf8 = new System.Text.UTF8Encoding(false, true);

        /// <summary>Whether this identifier can travel: valid UTF-8 and within <see cref="MaxIdentifierBytes"/>.</summary>
        public static bool IdentifierFitsWire(string? identifier, out int byteCount)
        {
            byteCount = 0;
            if (string.IsNullOrEmpty(identifier)) return true;
            if (identifier!.Length > MaxIdentifierBytes) { byteCount = identifier.Length; return false; } // ≥ 1 byte per char
            try { byteCount = StrictUtf8.GetByteCount(identifier); }
            catch (System.Text.EncoderFallbackException) { return false; }
            return byteCount <= MaxIdentifierBytes;
        }

        public float SentAt { get; set; }

        public string Key => OwnerPeerId + "#" + Seq;

        public bool MatchesScene(NetRunState localState)
        {
            if (!localState.HasLevel) return false;
            if (!string.Equals(localState.ChapterName, ChapterName, System.StringComparison.Ordinal)) return false;
            if (localState.LevelIndex != LevelIndex) return false;
            if (Plugin.Cfg.EnableLevelSeedAuthority.Value)
            {
                if (!HasLevelSeed || !localState.HasLevelSeed) return false;
                if (localState.LevelSeed != LevelSeed) return false;
            }
            return true;
        }
    }

    /// <summary>Client → Host: "I want to take this world pickup." The host grants the first valid requester.</summary>
    internal sealed class NetWorldPickupTake
    {
        public string OwnerPeerId { get; set; } = "";
        public ushort Seq         { get; set; }
        public float  SentAt      { get; set; }

        public string Key => OwnerPeerId + "#" + Seq;
    }

    /// <summary>
    /// Owner → All (via Host relay): "this world pickup came to rest here." World-pickup positions are not
    /// deterministic across peers — each peer runs the drop's physics independently, and co-op's no-pause bag dumps let
    /// items collide and scatter locally — so once the owning peer's pickup settles it broadcasts the authoritative rest
    /// position and every mirror snaps its instance there. One-shot per drop (re-sent only if the item is later
    /// disturbed and re-settles); a settle for an unknown/already-taken key is simply ignored.
    /// </summary>
    internal sealed class NetWorldPickupSettle
    {
        public string  OwnerPeerId { get; set; } = ""; // the dropping peer (also the only valid sender for its keys)
        public ushort  Seq         { get; set; }
        public Vector3 Position    { get; set; }
        public float   SentAt      { get; set; }

        public string Key => OwnerPeerId + "#" + Seq;
    }

    /// <summary>
    /// WID-8 Host → the dropping client: "I hold your drop." Sent when the host has made its own copy of a client's
    /// drop. A host in another level discards the spawn and sends nothing, so a client knows which of its drops exist
    /// only in its own world: those stay with it when its link to the host ends.
    /// </summary>
    internal sealed class NetWorldPickupHeld
    {
        public string OwnerPeerId { get; set; } = "";
        public ushort Seq         { get; set; }

        public string Key => OwnerPeerId + "#" + Seq;
    }

    /// <summary>
    /// Host → All: "this world pickup was taken (or removed)." Every peer removes its local instance; the
    /// <see cref="TakenByPeerId"/> peer adds the item to its inventory (using the InventoryData it already holds from the
    /// spawn). Empty <see cref="TakenByPeerId"/> = removed without anyone taking it (reserved).
    /// </summary>
    internal sealed class NetWorldPickupRemoved
    {
        public string OwnerPeerId   { get; set; } = "";
        public ushort Seq           { get; set; }
        public string TakenByPeerId { get; set; } = "";
        public float  SentAt        { get; set; }

        public string Key => OwnerPeerId + "#" + Seq;
    }
}
