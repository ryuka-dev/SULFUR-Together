using System.Collections.Generic;
using LiteNetLib.Utils;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    internal static class NetWorldStateCatchUpCodec
    {
        private const byte Version = 1;
        /// <summary>More entries than any level has objects of these kinds; a longer list is refused rather than read.</summary>
        public const int MaxEntries = 4096;
        /// <summary>The doors one room trigger sets; a room has a handful.</summary>
        public const int MaxDoorsPerTrigger = 32;
        private const int MaxDoorNameLength = 128;

        public static void Write(NetDataWriter w, NetWorldStateCatchUp m)
        {
            w.Put(Version);
            w.Put(m.ChapterName ?? "");
            w.Put(m.LevelIndex);
            w.Put(m.HasLevelSeed);
            if (m.HasLevelSeed) w.Put(m.LevelSeed);
            int n = Mathf.Min(m.Entries.Count, MaxEntries);
            w.Put((ushort)n);
            for (int i = 0; i < n; i++)
            {
                var e = m.Entries[i];
                w.Put((byte)e.Kind);
                w.Put(e.Position.x); w.Put(e.Position.y); w.Put(e.Position.z);
                if (e.Kind == NetWorldStateCatchUp.EntryKind.Gate) w.Put(e.Closed);
                if (e.Kind == NetWorldStateCatchUp.EntryKind.TriggerDoors)
                {
                    int d = Mathf.Min(e.Doors.Count, MaxDoorsPerTrigger);
                    w.Put((byte)d);
                    for (int j = 0; j < d; j++)
                    {
                        string name = e.Doors[j].Name ?? "";
                        w.Put(name.Length > MaxDoorNameLength ? name.Substring(0, MaxDoorNameLength) : name);
                        w.Put(e.Doors[j].Active);
                    }
                }
            }
        }

        public static bool TryRead(NetDataReader r, out NetWorldStateCatchUp m)
        {
            m = new NetWorldStateCatchUp();
            try
            {
                if (r.GetByte() != Version) return false;
                m.ChapterName = r.GetString();
                m.LevelIndex = r.GetInt();
                m.HasLevelSeed = r.GetBool();
                if (m.HasLevelSeed) m.LevelSeed = r.GetInt();
                int n = r.GetUShort();
                if (n > MaxEntries || r.AvailableBytes < n * 13) return false;
                m.Entries = new List<NetWorldStateCatchUp.Entry>(n);
                for (int i = 0; i < n; i++)
                {
                    var kind = (NetWorldStateCatchUp.EntryKind)r.GetByte();
                    if (kind < NetWorldStateCatchUp.EntryKind.OpenableDoor || kind > NetWorldStateCatchUp.EntryKind.LootableTriggered) return false;
                    var p = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                    if (!IsFinite(p)) return false;
                    var e = new NetWorldStateCatchUp.Entry { Kind = kind, Position = p };
                    if (kind == NetWorldStateCatchUp.EntryKind.Gate) e.Closed = r.GetBool();
                    if (kind == NetWorldStateCatchUp.EntryKind.TriggerDoors)
                    {
                        int d = r.GetByte();
                        if (d > MaxDoorsPerTrigger) return false;
                        for (int j = 0; j < d; j++)
                        {
                            string name = r.GetString(MaxDoorNameLength);
                            bool active = r.GetBool();
                            e.Doors.Add(new NetTriggerDoors.DoorEntry { Name = name, Active = active });
                        }
                    }
                    m.Entries.Add(e);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsFinite(Vector3 p)
            => !(float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z)
                 || float.IsInfinity(p.x) || float.IsInfinity(p.y) || float.IsInfinity(p.z));
    }
}
