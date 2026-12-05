using System.Collections.Generic;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// RJ-4 host→client: the lasting changes to the level's own objects made before a client arrived in it (joined,
    /// reconnected, or loaded in late): doors opened, gates and room doors in their current state, crypt challenges
    /// completed, chests and searchables looted. Each change was announced once, when it happened; a client that was not
    /// in the level then regenerates it with those objects untouched. Every entry is keyed by the object's world position,
    /// the key the live message for that kind uses.
    /// </summary>
    internal sealed class NetWorldStateCatchUp
    {
        public enum EntryKind : byte
        {
            OpenableDoor = 1,   // a one-way key door is open (OpenableDoorSyncManager)
            DoorBlocker  = 2,   // a chunk door is open (DoorBlockerSyncManager)
            Gate         = 3,   // a MetalGate is in state Closed (GateSyncManager)
            TriggerDoors = 4,   // a room trigger has fired; its doors are in state Doors (TriggerDoorSyncManager)
            CryptCompleted = 5, // a crypt challenge was completed (CryptChallengeSyncManager)
            ChestOpened  = 6,   // a chest was looted (ChestSyncManager)
            LootableTriggered = 7, // a searchable was looted (LootableSyncManager)
        }

        internal sealed class Entry
        {
            public EntryKind Kind;
            public Vector3 Position;
            public bool Closed;                                   // Gate only
            public List<NetTriggerDoors.DoorEntry> Doors = new List<NetTriggerDoors.DoorEntry>(); // TriggerDoors only
        }

        public string ChapterName  { get; set; } = "";
        public int    LevelIndex   { get; set; } = -1;
        public bool   HasLevelSeed { get; set; }
        public int    LevelSeed    { get; set; }

        public List<Entry> Entries { get; set; } = new List<Entry>();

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
}
