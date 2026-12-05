using System.Collections.Generic;
using LiteNetLib.Utils;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    internal static class NetBreakableCatchUpCodec
    {
        private const byte Version = 1;
        /// <summary>More than any level holds; a longer list is refused rather than read.</summary>
        public const int MaxPositions = BreakableBreakManager.MaxBrokenRecorded;

        public static void Write(NetDataWriter w, NetBreakableCatchUp m)
        {
            w.Put(Version);
            w.Put(m.ChapterName ?? "");
            w.Put(m.LevelIndex);
            w.Put(m.HasLevelSeed);
            if (m.HasLevelSeed) w.Put(m.LevelSeed);
            int n = Mathf.Min(m.Positions.Count, MaxPositions);
            w.Put((ushort)n);
            for (int i = 0; i < n; i++)
            {
                Vector3 p = m.Positions[i];
                w.Put(p.x); w.Put(p.y); w.Put(p.z);
            }
        }

        public static bool TryRead(NetDataReader r, out NetBreakableCatchUp m)
        {
            m = new NetBreakableCatchUp();
            try
            {
                if (r.GetByte() != Version) return false;
                m.ChapterName = r.GetString();
                m.LevelIndex = r.GetInt();
                m.HasLevelSeed = r.GetBool();
                if (m.HasLevelSeed) m.LevelSeed = r.GetInt();
                int n = r.GetUShort();
                if (n > MaxPositions || r.AvailableBytes < n * 12) return false;
                m.Positions = new List<Vector3>(n);
                for (int i = 0; i < n; i++)
                {
                    var p = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                    if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z)
                        || float.IsInfinity(p.x) || float.IsInfinity(p.y) || float.IsInfinity(p.z)) return false;
                    m.Positions.Add(p);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
