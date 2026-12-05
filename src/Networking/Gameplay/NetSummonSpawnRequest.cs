using LiteNetLib.Utils;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// HR-13 (client → host): the client's shot landed and its weapon enchantment is about to summon a Cryo Snakes or a
    /// Teslacold there. The client's vanilla spawner has already chosen the place and read the shot's values; the host
    /// spawns the unit on the client's behalf, and it reaches every end through the runtime-spawn mirror. See
    /// <see cref="SummonSyncManager"/>.
    /// </summary>
    internal sealed class NetSummonSpawnRequest
    {
        public byte    Kind;                // SummonSyncManager.KindCryoSnakes / KindTeslacold / KindSetOffTeslacold
        public int     TargetHostSpawnIndex = -1; // KindSetOffTeslacold: the host's Teslacold the client's shot hit
        public Vector3 Position;
        public Vector3 Normal;              // the surface the shot hit (a Teslacold stands on it)
        public float   Damage;              // the shot's Normal damage, which the summon's attack scales from
        public float   Scale;               // the shot's effect scale
        public float   WeaponScaledRpm;
        public string  ChapterName = "";    // run context: the host spawns only into the level the client is in
        public int     LevelIndex = -1;
        public bool    HasLevelSeed;
        public int     LevelSeed;

        public string ToCompact()
            => $"kind={Kind} target={TargetHostSpawnIndex} pos=({Position.x:F1},{Position.y:F1},{Position.z:F1}) dmg={Damage:F1} scale={Scale:F2} rpm={WeaponScaledRpm:F2} " +
               $"level={ChapterName}:{LevelIndex}" + (HasLevelSeed ? $" seed={LevelSeed}" : "");
    }

    internal static class NetSummonSpawnRequestCodec
    {
        private const byte Version = 1;
        private const int MaxStringLength = 256;

        public static void Write(NetDataWriter w, NetSummonSpawnRequest m)
        {
            w.Put(Version);
            w.Put(m.Kind);
            w.Put(m.TargetHostSpawnIndex);
            PutVector(w, m.Position);
            PutVector(w, m.Normal);
            w.Put(m.Damage);
            w.Put(m.Scale);
            w.Put(m.WeaponScaledRpm);
            w.Put(m.ChapterName ?? "");
            w.Put(m.LevelIndex);
            w.Put(m.HasLevelSeed);
            if (m.HasLevelSeed) w.Put(m.LevelSeed);
        }

        public static bool TryRead(NetDataReader r, out NetSummonSpawnRequest m)
        {
            m = new NetSummonSpawnRequest();
            try
            {
                if (r.GetByte() != Version) return false;
                m.Kind = r.GetByte();
                m.TargetHostSpawnIndex = r.GetInt();
                m.Position = GetVector(r);
                m.Normal = GetVector(r);
                m.Damage = r.GetFloat();
                m.Scale = r.GetFloat();
                m.WeaponScaledRpm = r.GetFloat();
                string chapter = r.GetString();
                if (chapter == null || chapter.Length > MaxStringLength) return false;
                m.ChapterName = chapter;
                m.LevelIndex = r.GetInt();
                m.HasLevelSeed = r.GetBool();
                if (m.HasLevelSeed) m.LevelSeed = r.GetInt();
                return Finite(m.Position) && Finite(m.Normal)
                       && RemoteHitResolver.IsFinite(m.Damage) && RemoteHitResolver.IsFinite(m.Scale) && RemoteHitResolver.IsFinite(m.WeaponScaledRpm);
            }
            catch { return false; }
        }

        private static void PutVector(NetDataWriter w, Vector3 v) { w.Put(v.x); w.Put(v.y); w.Put(v.z); }
        private static Vector3 GetVector(NetDataReader r) => new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
        private static bool Finite(Vector3 v) => RemoteHitResolver.IsFinite(v.x) && RemoteHitResolver.IsFinite(v.y) && RemoteHitResolver.IsFinite(v.z);
    }
}
