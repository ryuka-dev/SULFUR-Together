# World Item Drop Sync (Milestone 1 — player-thrown items)

Mirrors items that appear in the world across peers, carrying their full DIY `InventoryData` (attachments /
enchantments / caliber / loaded ammo / durability + experience). Built on the audit in
**[WorldItemDropAudit.md](WorldItemDropAudit.md)**. Forward-compatible with the planned host room-setting toggle
*Shared loot* (sync every pickup) vs *Independent loot* (default — only player-thrown items synced).

## Model

- **Single chokepoint:** every dynamic world pickup is born through `InteractionManager.SpawnPickup(...)`. The
  `inventoryData != null` argument (`Pickup.DroppedByPlayer`) is the player-drop-vs-loot discriminator the mode
  filter keys on. Static scene pickups are deterministic per-scene → not synced (dedup like `Breakable`).
- **Identity:** world positions are NOT deterministic across peers (drop = local aim raycast; loot = random
  impulse + per-peer RNG), so — unlike `BreakableBreak` — we cannot match by position. Each synced pickup gets a
  composite id `{OwnerPeerId, Seq}` assigned by the dropping peer (globally unique, no round-trip).
- **Spawn = optimistic + peer-authoritative:** the dropping peer's real pickup appears instantly; we broadcast
  `WorldPickupSpawn` (same `Client→Host→relay` shape as `PlayerWeaponFire`/`BreakableBreak`); receivers
  mirror-spawn the same pickup (with the rebuilt `InventoryData`) and register it under the id.
- **Take = host-authoritative, first-come-wins:** a synced pickup's local `ExecutePickup` is blocked; a client
  asks the host (`WorldPickupTakeRequest`), the host grants exactly one and broadcasts `WorldPickupRemoved`; every
  peer removes its instance and only the named taker `AddItem`s it. This is the future Shared-loot "first picker
  takes it, it vanishes for everyone" semantics for free. The host self-grants inline (no round-trip).

## Wire payload (`NetWorldPickupSpawn`)

Manual codec (the game ships no JSON serializer; `InventoryData`/`CharacterStat` carry runtime junk). Reduced to
the fields that actually round-trip on re-pickup (`InventoryItem.Setup`): `ItemId`, `AttachmentIds[]`,
`EnchantmentIds[]`, `CaliberId`, `CurrentAmmo`, `Quantity`, `Rotated`, and the serialized attributes — only
`Durability`+`Experience` survive `ItemStats.LoadAttributesFromData`; everything else is rebuilt from
attachments/enchantments/caliber. Plus the world `Position` and scene context for gating.

WID-4 adds `InventoryData.identifier`, verbatim (codec v2, at most 32,768 UTF-8 bytes; one that is longer or
not valid UTF-16 is sent empty with a warning on the dropping peer, and a packet carrying one is refused). The game reads it only for a legacy
save whose item id is missing, so on a live item it is free text that mods use to keep state with the item; the More
RPG mod stores an item's whole roll there. Without it every dropped item reached the other players without its roll.
The string is passed on unchecked apart from that bound: another player's drop can carry any text into this
field, and a mod reading it must treat it as untrusted. That grants nothing new, since a peer already chooses
the item id and attributes of its own drops.

## Flow

```
Dropping peer:  DropFromPlayer → SpawnPickup(data) → [postfix] CaptureLocalSpawn
                  └ assign {peer,seq}, register, broadcast WorldPickupSpawn   (real pickup stays — instant)
Receivers:      WorldPickupSpawn → MatchesScene? → [_applyingMirror] SpawnPickup(pos,item,rebuilt data) → register

Any peer takes: ExecutePickup(synced) → [prefix] TryBeginTake → BLOCK vanilla
                  ├ host:   HostGrant(self)                → broadcast WorldPickupRemoved + enqueue local removal
                  └ client: WorldPickupTakeRequest → host  → HostGrant(client) → broadcast WorldPickupRemoved
Removed:        every peer enqueues; next NetService Tick → taker runs vanilla ExecutePickup on its own copy
                  (WID-5; the prefix lets that one call through) + RemoveInteractable;
                  non-takers just remove. (Deferred to Tick so it never mutates InteractionManager lists mid-Update.)
```

WID-5: the taker used to add the item with a bare `ItemGrid.AddItem(data)`. `ExecutePickup` is the call a pickup
commits in, and mods key off it: the More RPG mod hands a world pickup's roll to the new item only while
`ExecutePickup` runs, so with shared loot every taken item got a third, unseen roll. If the method cannot be found the
taker falls back to `AddItem`. A full bag still loses the item, as before. Whether the item went in is read from
the registry, not from the return value: vanilla calls `RemovePickup` (whose prefix unregisters the pickup) only
after `AddItem` accepted it, which also holds when something later in `ExecutePickup` throws. One visible
difference: when the host takes a pickup its own container spawned, the container plays its "PickItem"
animation, as in single player.

`MatchesScene` (chapter|level|seed) gates cross-level spawns; `_deadKeys` drops out-of-order spawns for an
already-taken pickup; registry cleared on `GoToLevel`/`ClearLevel` (alongside the Breakable registry). The drop
sequence is never reset, so a key a machine sends is new to the host even when the host still holds that machine's
drops from an earlier visit to the same level.

**Insurance.** The game registers every pickup that carries item data and an insurance attachment, and on leaving
the level adds each registered one to that machine's church collection (`LootManager.RescueDroppedInsuredItems`).
A mirror carries the item data, so it would add the dropper's insured item to every machine's collection; a mirror
is deregistered as it spawns, and only the dropper's own copy keeps the insurance.

## When a session ends (WID-6)

A synced pickup is an object of the host's world: the host decides who takes it, and every other copy mirrors it.
Without a session nothing decides, and the game would let each machine take its own copy, so when a session ends
for a machine its copies go back to being single objects (`NetService.Stop`, and on a client also the loss of the
host connection):

- **The host stops hosting** (`WorldPickupManager.OnHostingEnded`): every synced pickup stays in its world as an
  ordinary pickup.
- **A client's link to the host ends**, by leaving or by losing the connection (`OnHostLinkEnded`): every synced
  pickup the host holds leaves the client's world, its own drops included. They stay in the host's world. The host
  says which of a client's drops it holds (WID-8, `WorldPickupHeld`, sent when it makes its copy); a drop it never
  took, because it was in another level when the drop arrived or the link went first, exists in the client's world
  only and stays there as an ordinary pickup.
- **A client leaves the host's session**: nothing changes on the host; the rest keep taking the pickups through it.

Either way the takes this machine was already granted are completed first, and the bookkeeping is cleared, so a
reconnect starts from nothing (a reconnecting client gets a new peer id, and a restarted host numbers from zero
again). A client that leaves or loses the link loses sight of the drops on the ground until it is back in the host's
level, where the catch-up below sends them again. Drops still on the host when it stops hosting stay there: a new
session starts with none.

## Catch-up (WID-7)

A drop is announced once, when it lands, and a peer applies it only if it is in that level (`MatchesScene`). A client
that is not in the level then (still loading after a level change, joining later, reconnecting) never mirrored it. So
when a client arrives in the host's level, the host sends it every synced pickup it still holds there
(`NetService.TryWorldPickupCatchUp`, `WorldPickupManager.BuildCatchUp`):

- **Arrived** is read from the run-state reports: both ends report the same chapter, level and (when the seed
  decides, as for `MatchesScene`) seed, and neither is loading; a client on the press-to-continue screen still
  reports `Loading`. Checked when a client's report comes in and on the run-state timer, since the host may be the
  one that finishes loading last. Once per client and level instance; forgotten when the client leaves, and when
  it reports another level or loading, so it gets the catch-up again when it comes back into the same level.
- **What is sent:** the ordinary `WorldPickupSpawn`, one per pickup, with the owner and key it is registered under and
  where it lies now. Pickups already granted to a taker are left out. Nothing new on the wire.
- **On the client** the usual rules apply: a key it already mirrors or knows is gone is skipped, its own drops are
  not mirrored, and taking one goes through the host as always. After a reconnect the client has a new peer id, so
  its own earlier drops come back as ordinary mirrors.

## Rest-position sync + separation (WID-2)

Spawn only carries the *initial* drop position; from there each peer runs the pickup's `Rigidbody` physics
independently, and co-op's no-pause bag dumps let drops collide and scatter locally — so the same item can rest a
short distance apart on each screen (the binding/take stayed correct, but the visible position desynced). Two
additions, both cheap:

- **Owner-authoritative settle (one-shot).** The dropping peer already owns the `{peer,seq}` id and runs the
  authoritative body. `WorldPickupManager.Tick` watches its own drops; once a body comes to rest — the game's own
  criterion, `linearVelocity² < ~0.0025` held `0.4 s`, plus an `8 s` hard cap — it broadcasts `WorldPickupSettle`
  **once** (`owner → Host → relay`, `ReliableOrdered`). Mirrors snap their instance to that position and freeze it
  (`isKinematic`, matching what the game does to a landed pickup), so it can no longer drift. Re-sent only if a
  settled drop is later shoved > `0.3 m` (explosion / a later drop landing on it) and re-settles. One tiny message
  per drop — no streaming.
- **Anti-tower separation.** Because the vanilla pause-then-fling behaviour is gone in co-op, rapid drops stack into
  one indistinguishable tower. On each real local spawn (drops + own loot; mirrors are excluded — they get the
  owner's settled position), a drop that lands amid other recent drops gets a gentle horizontal shove away from them
  (golden-angle fan when perfectly stacked), so a bag dump fans out on the ground. Local + cosmetic; for a synced
  drop the owner's settle re-syncs the resulting rest position so all peers still converge. **Single-player is
  untouched** (gated on an active co-op session — the game pauses there and drops behave).

## Mirror settle glide (WID-3)

`ApplySettle` used to *snap* a mirror pickup from wherever its own physics rested it to the owner's authoritative
position — a visible teleport, more noticeable for host-rolled shared loot whose mirror falls straight down from the
initial spawn point while the host's copy was flung. It now plays a short **local** glide instead: the body is frozen
up front (kinematic, no collisions — the same end-state the game gives a landed pickup, so physics can't fight the
move) and `WorldPickupManager.Tick` drives the transform to the target over a distance-scaled window
(`distance / 6 m/s`, clamped `0.12–0.5 s`) with an **ease-out** horizontal path plus a small sine **hop** (peaks
mid-glide, back to zero at the target — capped at `0.4 m`). Deliberately not uniform/linear. A correction under
`5 cm` still snaps (imperceptible, skips the work). Purely cosmetic and local — no protocol, authority, or wire change
(the owner still settles the one authoritative position); a re-settle simply retargets the glide from the current
spot. Single-player is untouched (no session → no settle messages → no glides).

## Ammo and money parcels (GV-1, GV-2, issue #31)

Ammo and money are counters (`EntityStats` world resources), not bag items, so there is nothing for the game to
drop. Its pickups for them (`Ammo_*`, `Currency_*`) are auto-consumed through `ItemGrid.AddItem` →
`Unit.ConsumeItem` → `TryConsumeResource`, which credits the fixed `resourceOnConsume` amount of the item and never
reads the pickup's `InventoryData`: an `Ammo_12Ga` pickup is always 12 shells.

**Parcel.** One of those vanilla pickups, spawned the way `InventoryItem.DropFromPlayer` drops a bag item (at
`GeometryHitDirectionLooking()`, with an `InventoryData`), whose `identifier` is `SULFURTogether.ResourceParcel/1`
and whose `quantity` is the exact amount. Ammo uses its box; money the largest of coin, twenny, bill and grand that
is no more than the amount. Carrying an `InventoryData` makes it a player drop, so it is mirrored and arbitrated as
above in every loot mode, with no new message: `quantity` and `identifier` were already on the wire. Protocol 47 → 48
because an end on 47 would pay a parcel out as the box's fixed amount.

**Taking it** (`ResourceParcelPatches`, prefix on `ItemGrid.AddItem(ItemDefinition, bool, bool, InventoryData)`):
for the player's own grid and an item with the marker, `ResourceParcels.Receive` credits the exact amount up to the
backpack limit (the bound `TryConsumeResource` applies, without Endless mode's ammo multiplier, so passing ammo
back and forth makes none), shows the game's pickup note with that amount, and drops what did not fit as a new
parcel on the next frame. Once those two hold, the marker decides: a malformed parcel credits nothing rather than a
box's worth. Crediting does not depend on a session: when a session ends, the parcel left in the host's world
(see "When a session ends") is an ordinary pickup there and still pays its amount.

**The dropper does not pull it back.** Every ammo and money pickup slides toward the nearest player and is taken on
touch, and the dropper is that player when it lands. `ResourceParcels.TryDrop` sets the pickup's
`delayedStartTime` to +infinity on the dropper's machine, which is the game's own "not yet" for the moving-pickup
step (slide, auto-take); pressing interact still takes it back, since selection does not read the delay. Every
other machine's mirror is an ordinary pickup.

**Giving** (`ResourceGiveGesture`, postfixes on `ResourceDisplayEntry`): at the stash the inventory's ammo and money
rows deposit (left click 50, hold to repeat, right click all; gamepad use / use-all). Everywhere else they do
nothing. In a session, with the inventory open and no service station, the same inputs give: pressing takes one
step off the backpack counter (a box's worth of ammo, 100 money), holding adds a step every 0.1 s, releasing drops
everything taken as one parcel; right click drops the whole counter. A gamepad's use and use-all do the same; the keyboard's navigation keys
do not, since the inventory keeps routing them to the last row navigated to long after. However the gesture ends (release, inventory
closed, station opened, session over) what was taken is dropped, and refunded if the drop fails. Only the backpack
counter is given; stash money stays in the stash. The row's tooltip gets two lines in the game's deposit style
(`give.dropValue`, `give.dropAll`). What can be given is read from the data: `depositable`, not `onlyInStash`, and
some auto-consumed pickup grants it, which is the six ammo types and money.

## Files

| File | Role |
|------|------|
| `NetMessageType` `48/49/50/75/109` | `WorldPickupSpawn` / `WorldPickupTakeRequest` / `WorldPickupRemoved` / `WorldPickupSettle` / `WorldPickupHeld` |
| `Gameplay/NetWorldPickup.cs` | 5 DTOs (spawn payload + take + removed + settle + held) |
| `Gameplay/NetWorldPickupCodec.cs` | wire codecs (manual) |
| `Gameplay/WorldPickupManager.cs` | registry, capture/mirror, take arbitration, deferred removal, settle tracking + `ApplySettle`, spawn separation, `Tick`, `Clear` |
| `Patches/PickupPatches.cs` | `InteractionManager.SpawnPickup` postfix (capture + separation) / `ExecutePickup` prefix / `RemovePickup` prefix |
| `Gameplay/ResourceParcels.cs` | GV-1 ammo and money parcels: drop, exact credit, remainder re-drop (`Tick` from `Plugin.Update`) |
| `Patches/ResourceParcelPatches.cs` | `ItemGrid.AddItem` prefix: a parcel pays its amount |
| `UI/ResourceGiveGesture.cs`, `Patches/ResourceGivePatches.cs` | GV-2 the inventory's ammo and money rows give in a session |
| `NetService.cs` | broadcast/send/handle/relay + dispatch + `Tick` drain + `LocalPeerId` |
| `NetGameplaySyncBridge` | `IsHost` / `LocalPeerId` / report methods |
| `NetHandshake` | `ProtocolVersion` (WID-2 added `WorldPickupSettle`; 48 for GV-1 parcels and WID-8 `WorldPickupHeld`) |
| `CoopConfig` `[WorldItems]` | `EnableWorldItemDropSync`, `LogWorldItemDropSync` (on), `ShareAllLoot` (off) |

## Known boundaries (v1)

- **Loot stays per-peer** (`ShareAllLoot=false`). Flipping `ShareAllLoot=true` only widens the filter to all
  pickups; true shared loot also needs **host-authoritative loot rolling** (suppress client rolls) — not yet done.
- **Room pre-check must mirror `AddItem`:** the taker's block-vs-request decision (`TryBeginTake` →
  `HasRoomFor`) faithfully replicates `ItemGrid.AddItem(isPickup:true)`'s real success predicate — accepts if the
  item is auto-consumed, fits in **either** orientation, or a free equipment slot of its type exists. A conservative
  check (default grid orientation only) was a false-negative for rotatable / equippable / consumable drops: since a
  synced pickup's vanilla take is blocked and a `false` here issues no take request, the drop was left permanently
  un-collectable on every affected peer (**issue #11**, fixed).
- **Bag full on grant:** the taker pre-checks room before requesting; if its bag fills in the (small) window
  between request and grant, `AddItem` fails on grant and the item is lost (logged), not orphaned. Rare; refine with
  a reservation later.
- **Physics divergence:** mirror pickups settle with their own physics. Player drops have no random throw force, so
  they land near-identically; acceptable (loot already diverges).
- **Take latency for clients:** one host round-trip before a client receives a contested/dropped item (host picks
  up instantly). Acceptable for low-frequency player drops.
- **A take in flight when the link drops:** a client that asked for a pickup and loses the host before the grant
  arrives does not get it, and the host has already removed it. Takes one round trip to hit.
- **A held notice lost with the link:** a client drop the host took just before the connection dropped, whose
  `WorldPickupHeld` never arrived, stays in both worlds. One round trip to hit; the item is doubled, not lost.
- **Insurance of a drop left behind:** a client's insured drop that the host holds leaves the client's world when
  the link ends, and the host's copy is a mirror without the insurance, so nobody's church gets it back.
- **A parcel back to its giver after a reconnect:** the catch-up copy of a parcel reaches the client that gave it,
  now under a new peer id, as an ordinary mirror, which slides to the nearest player like any ammo or money. A giver
  standing next to it takes it back (paid once).
- **Catch-up burst:** with shared loot on, the host holds the level's loot too and a catch-up sends all of it at
  once; the client spawns it in one frame.
- Reversible: `EnableWorldItemDropSync = false`.

## Validation (LogOutput115, 2026-06-25) — PASSED

Symmetric, zero errors/warnings/`bag full`/`malformed`/`no local instance`:

- 68 drops total (host 27 / client 41); each mirrored to the other peer (host 27 cap = client 27 mirror;
  client 41 cap = host 41 mirror).
- 68 takes, all host-arbitrated, exactly one taker each (39 host + 29 client); client 29 take-requests = 29
  client receives. First-picker-wins held (a contested id granted once → received once).
- `hasData=True` on every weapon/item — full DIY payload carried (`Weapon_ChimeraRapid`, `Weapon_Dirk`,
  `Attachment_ReconScope`, `Item_PizzaLarge`, `Item_Beans`, …).
