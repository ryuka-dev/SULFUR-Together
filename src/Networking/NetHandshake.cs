using LiteNetLib.Utils;

namespace SULFURTogether.Networking
{
    internal static class NetHandshake
    {
        public const string ProtocolMagic    = "SULFUR_TOGETHER";
        // 2: FF-1 added PlayerFriendlyFireHit (69) + SessionSettings (70) — older builds don't know either message.
        // 3: WID-2 added WorldPickupSettle (75) — world-drop rest-position sync; peers must agree on the wire set.
        // 4: DEV-1 added the dev-entitlement handshake field + DeveloperMode in the session-settings snapshot.
        // 5: DB-1 added DoorBlockerOpen (79) — the 0.18 inter-chunk door sync; peers must agree on the wire set.
        // 6: K-1 added ThrowableProjectile (80) — ThrowingKnives flight visual sync; peers must agree on the wire set.
        // 7: SL-2 added ChestOpenRequest (81) + ChestOpened (82) — shared-loot chest sync; peers must agree on the wire set.
        // 8: SL-4 added a SharedLoot field to the SessionSettings (70) snapshot — peers must agree on its wire shape.
        // 9: SL-2b added LootableTriggerRequest (83) + LootableTriggered (84) — food/material/register loot sync.
        // 10: TD-1 added TargetDummyDamage (85) — shared target-dummy damage numbers; peers must agree on the wire set.
        // 16: EM req 2 added EndlessCardSelect (90) — client→host card-select target suppression; peers must agree on the wire set.
        // 17: EM-6b added EndlessCardManifest (91) — host→all shared card set; peers must agree on the wire set.
        // 18: EM-6b-2 added EndlessCardRoll (92) — host→all pre-roll card RNG+state; peers must agree on the wire set.
        // 19: EM-6b-3a added EndlessCardVoteState (93) + EndlessCardVoteCast (94) — shared 1-of-N card vote; wire set must match.
        // 23: EM-7b added a loot-locator beam (active + position) to the EndlessWaveState (86) snapshot (codec v2) — wire shape must match.
        // 24: EM-7e added EndlessInteractable (95) — host→all mirror of card-spawned non-unit interactables (chests/stations); wire set must match.
        // 25: IND-1 added EndlessWorldCard (96) — client→host Independent-mode companion routing; wire set must match.
        // 26: EM-Arena added arena-transition (event id + prefab index) to the EndlessWaveState (86) snapshot (codec v3) — wire shape must match.
        // 27: MP-Cap dropped the trailing maxPlayers field from HandshakeAccepted — the player cap is gone entirely.
        // 28: PK-1 added shouldJumpOff/inverted to the PikeJump payload of HostBossDiscreteEvent (codec v3) — wire shape must match.
        // 29: PK-2 added ClientPikeJump (97) — client→host desert-pike ambush request; wire set must match.
        // 30: ST-1/ST-2 added ClientUnitStatusRequest (98) + HostUnitStatusState (99) — enemy status effect authority;
        //     wire set must match (an older peer would apply enchantment statuses locally only, the bug this fixes).
        // 31: KD added OpenableDoorOpen (100) — crypt/locked door open sync; peers must agree on the wire set.
        // 32: AC added CryptChallengeState (101) — host-authoritative crypt challenge outcome + UI; wire set must match.
        // 33: BGC added CardinalFightEvent (102) — Black Guild Cardinal fight start + teleport authority; wire set must match.
        // 34: ST-3 added a Flags byte to HostUnitStatusState (99) — carries the host's frozen-solid decision; wire shape must match.
        // 35: ST-3c added a Flags byte to the enemy death event — carries whether the unit died frozen-solid; wire shape must match.
        // 36: CG-1a added HostCorpseGib (103) — corpse gib mirror; wire set must match.
        // 37: CG-1b added ClientCorpseHit (104) — client→host corpse hit forwarding; wire set must match.
        // 38: GU102-3 appended the game version to the handshake request — game builds reuse enum values (e.g. item
        //     attribute 118), so peers on different game builds must not join each other.
        // 39: WS-SND-1 appended the shot sounds to PlayerWeaponFire (codec v2); wire shape must match.
        // 40: HR-1 — ClientHitRequest v2 (version byte + full hit input + target kind, the host settles it through the
        //     real ReceiveDamage) and HostHitResult (105) sent back to the requester; HR-1b routes boss / Emperor worm and
        //     spider / corpse hits through it too and retires ClientEmperorWormHit (60), ClientEmperorSpiderHit (66) and
        //     ClientCorpseHit (104); ClientBossHitRequest (34) carries absorb-feed reports only. Wire shape and set must match.
        // 41: HR-3 ClientHitRequest v3 (projectile count) / HostHitResult v2 (lifesteal amounts); HR-6 a second LiteNetLib
        //     channel for hit requests, results and ST-1 status requests. A peer with one channel silently drops what
        //     arrives on the second (no ack, endless resend), so both ends must be on this version.
        // 42: #26 team marks — HostTeamMarks (msg 107).
        // 43: #26 balance settings — three more bools on SessionSettings (msg 70), two factors appended to HostSceneRequest.
        // 44: #26 HostHitResult v3 (team multiplier).
        // 45: SR-3 session requirements. HandshakeRequest ends with the client's requirement block; HandshakeAccepted
        //     ends with the host's room token and requirement block. Both are required: an end that does not send them
        //     cannot be compared, and item ids are only exchanged with an end that was.
        // 46: ED-3 — PlayerLifeState ends with HitKind, AttackOrigin, AttackerSpawnIndex and Radius (a forwarded hit can
        //     be parried; an enemy explosion reaches a client as a HostExplosion event).
        // 47: WID-4 — WorldPickupSpawn v2 ends its item data with InventoryData.identifier; CMP-2 added
        //     CompanionSpawnRequest (108). Wire shape and wire set must match.
        // 48: GV-1 — a WorldPickupSpawn whose identifier is the resource-parcel marker is worth its Quantity of ammo or
        //     money, not the pickup's fixed amount. Same wire shape; an end on 47 would pay a parcel out wrong.
        //     WID-8 (same unreleased version) added WorldPickupHeld (109).
        // 49: RS-7 — BreakableBreak's codec is 2: whether the breaking player caused the break, which the run stats
        //     count. An end on 48 cannot read the other's breaks.
        //     HR-13 (same unreleased version) added SummonSpawnRequest (110): a client's Cryo Snakes and Teslacold are
        //     spawned on the host (a client on 48 would spawn them locally, where they hit nothing the host can see),
        //     and RuntimeSpawn's codec 2: the unit's whole rotation and a summon's init values.
        //     RS-8 (same) appended the client's persistent player key to the HandshakeRequest.
        //     RJ-2 (same) added BreakableCatchUp (111): the destructibles broken before a client arrived in the level.
        //     RJ-4 (same) added WorldStateCatchUp (112): the doors, gates, crypt completions and looted containers.
        // 50: GU111-11 — PlayerWeaponFire's codec is 3: the muzzle of each barrel a multi-barrel pull used (game 1.1
        //     fires each round of an Arbiter 2 or Dakota pull from its own barrel). An end on 49 cannot read it.
        //     GU111-10 (same unreleased version) appended the credited peers to the enemy death event (msg 15
        //     HostEnemyDeathEvent and msg 17 ClientEnemyDeathClaim share its codec): the clients whose summons or
        //     statuses damaged the enemy, which credit their own weapon XP for it.
        //     GU111-9 (same unreleased version) added HostAmbushEvent (113) and ClientAmbushTrip (114): ambush spawners
        //     are set off and released by the host only (an end on 49 would still run its own).
        public const int    ProtocolVersion  = 50;

        /// <summary>The game build this process runs (Unity's Application.version, e.g. "1.0.2"). Read once on the main
        /// thread at first use; the handshake is written and read from the main-thread network poll.</summary>
        public static string LocalGameVersion => _localGameVersion ??= UnityEngine.Application.version ?? "";
        private static string? _localGameVersion;

        // Client writes after connection is established.
        public static void WriteRequest(NetDataWriter w, string playerName, byte[] requirementBlock)
        {
            w.Put(ProtocolMagic);
            w.Put(ProtocolVersion);
            w.Put(ModInfo.Version);
            w.Put(playerName);
            w.Put(Plugin.Cfg.ConnectionKey.Value);
            w.Put(CoopDevEntitlement.Local); // DEV-1: does this client have developer access (-dev true / DevToolsEnabled)?
            w.Put(LocalGameVersion);         // GU102-3: after everything an older host reads, so it still fails on the protocol check first
            w.PutBytesWithLength(requirementBlock); // SR-3: Session.SessionRequirementBlockCodec
            w.Put(LocalPlayerKey.Value);            // RS-8: the same player again after a reconnect (host-side only)
        }

        // Host reads from incoming HandshakeRequest payload.
        public static bool TryReadRequest(NetDataReader r, out HandshakeData data)
        {
            data = new HandshakeData();
            try
            {
                data.Magic           = r.GetString();
                data.ProtocolVersion = r.GetInt();
                data.ModVersion      = r.GetString();
                data.PlayerName      = r.GetString();
                data.ConnectionKey   = r.GetString();
                data.DevEntitlement  = r.GetBool();
                data.GameVersion     = r.AvailableBytes > 0 ? r.GetString() : "";
                // SR-3: taken as raw bytes only. An older client sends none and is turned away by the protocol check;
                // the host decodes the block after every other check has passed.
                data.RequirementBlock = r.AvailableBytes > 0 ? r.GetBytesWithLength() : null;
                // RS-8: a key that is not the form a client writes is no key; the player then counts as new.
                string key = r.AvailableBytes > 0 ? r.GetString(LocalPlayerKey.Length) : "";
                data.PlayerKey = LocalPlayerKey.IsWellFormed(key) ? key : "";
                return true;
            }
            catch { return false; }
        }

        // Host writes after accepting the client. This is Phase 2.2 session metadata only.
        public static void WriteAccepted(
            NetDataWriter w,
            string assignedPeerId,
            int assignedSlot,
            string hostPeerId,
            string hostPlayerName,
            string roomToken,
            byte[] requirementBlock)
        {
            w.Put(assignedPeerId ?? "");
            w.Put(assignedSlot);
            w.Put(hostPeerId ?? "host");
            w.Put(hostPlayerName ?? "Host");
            w.Put(ModInfo.Version);
            w.Put(roomToken);                       // SR-3: Session.HostRoomToken
            w.PutBytesWithLength(requirementBlock); // SR-3: Session.SessionRequirementBlockCodec
        }

        // Client reads assigned peer id / slot from HandshakeAccepted. False for anything short of the full message:
        // a host on this protocol always sends all of it. Bytes after the block are left unread, so a later protocol
        // can append to it.
        public static bool TryReadAccepted(NetDataReader r, out HandshakeAcceptedData data)
        {
            data = new HandshakeAcceptedData();
            try
            {
                data.AssignedPeerId = r.GetString();
                data.AssignedSlot   = r.GetInt();
                data.HostPeerId     = r.GetString();
                data.HostPlayerName = r.GetString();
                data.HostModVersion = r.GetString();
                data.RoomToken        = r.GetString();
                data.RequirementBlock = r.GetBytesWithLength();
                return true;
            }
            catch { return false; }
        }
    }

    internal class HandshakeData
    {
        public string Magic           = "";
        public int    ProtocolVersion;
        public string ModVersion      = "";
        public string PlayerName      = "";
        public string ConnectionKey   = "";
        public bool   DevEntitlement;   // DEV-1: client launched with developer access
        public string GameVersion     = ""; // GU102-3: client's game build (Application.version)
        public byte[]? RequirementBlock;    // SR-3: undecoded; null when the client sent none
        public string PlayerKey       = ""; // RS-8: the client's persistent player key, "" when absent or malformed
    }

    internal class HandshakeAcceptedData
    {
        public string AssignedPeerId = "";
        public int    AssignedSlot   = -1;
        public string HostPeerId     = "host";
        public string HostPlayerName = "Host";
        public string HostModVersion = "";
        public string RoomToken      = "";  // SR-3: untrusted until Session.HostRoomToken.IsValid
        public byte[]? RequirementBlock;    // SR-3: undecoded
    }
}
