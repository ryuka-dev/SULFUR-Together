using LiteNetLib.Utils;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// CMP-2 (client → host): the client's own player is about to summon a companion (the Dark Lamp, which runs
    /// <c>Player.SpawnCompanion</c> at the start of every floor). A companion is a fighting unit, and a client's enemies
    /// are host-driven puppets, so a companion spawned on the client alone fights nothing and is seen by nobody. The
    /// client keeps the choice of WHICH companion (vanilla picks it from that player's own progress) and asks the host
    /// to spawn it; the host runs the same vanilla call on the client's stand-in player, and the companion reaches every
    /// end through the runtime-spawn mirror. See <see cref="CompanionSyncManager"/>.
    /// </summary>
    internal sealed class NetCompanionSpawnRequest
    {
        public int    UnitIdValue;          // UnitId.value the client's vanilla code chose
        public string ChapterName = "";     // run context: the host spawns only into the level the client is in
        public int    LevelIndex = -1;
        public bool   HasLevelSeed;
        public int    LevelSeed;

        public string ToCompact() => $"unitId={UnitIdValue} level={ChapterName}:{LevelIndex}" + (HasLevelSeed ? $" seed={LevelSeed}" : "");
    }

    internal static class NetCompanionSpawnRequestCodec
    {
        private const byte Version = 1;
        private const int MaxStringLength = 256;

        public static void Write(NetDataWriter w, NetCompanionSpawnRequest m)
        {
            w.Put(Version);
            w.Put(m.UnitIdValue);
            w.Put(m.ChapterName ?? "");
            w.Put(m.LevelIndex);
            w.Put(m.HasLevelSeed);
            if (m.HasLevelSeed) w.Put(m.LevelSeed);
        }

        public static bool TryRead(NetDataReader r, out NetCompanionSpawnRequest m)
        {
            m = new NetCompanionSpawnRequest();
            try
            {
                if (r.GetByte() != Version) return false;
                m.UnitIdValue = r.GetInt();
                string chapter = r.GetString();
                if (chapter == null || chapter.Length > MaxStringLength) return false;
                m.ChapterName = chapter;
                m.LevelIndex = r.GetInt();
                m.HasLevelSeed = r.GetBool();
                if (m.HasLevelSeed) m.LevelSeed = r.GetInt();
                return m.UnitIdValue > 0 && m.UnitIdValue <= ushort.MaxValue;
            }
            catch { return false; }
        }
    }
}
