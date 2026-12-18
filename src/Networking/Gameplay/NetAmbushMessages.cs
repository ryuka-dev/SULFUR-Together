using LiteNetLib.Utils;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// GU111-9 host → clients: one step of an enemy ambush spawner (<c>EnemyAmbushSpawner</c>, game 1.1) as the host ran
    /// it — see <see cref="AmbushSyncManager"/>. The spawner is named by its world position: the level is generated from
    /// the same seed on every end, so every end has the same spawner at the same spot (the TS-2 / DB-1 key).
    /// <list type="bullet">
    /// <item><see cref="KindTripped"/>: the spawner was set off (by any player); no unit. <see cref="FlagRunning"/> says
    /// it runs its release on the host (or is done), which is what ends a client's requests for it.</item>
    /// <item><see cref="KindDoorOpened"/>: a door spawner started its door animation; no unit.</item>
    /// <item><see cref="KindReleased"/>: one preloaded ambusher was released. <see cref="Ordinal"/> is its place in the
    /// spawner's generated list (the list is only ever taken from its end, so the index at release is the same unit on
    /// every end); <see cref="HostSpawnIndex"/> and <see cref="UnitIdentifier"/> are the host's roster identity.</item>
    /// </list>
    /// </summary>
    internal sealed class NetHostAmbushEvent
    {
        public const byte KindTripped = 1;
        public const byte KindDoorOpened = 2;
        public const byte KindReleased = 3;

        public const byte FlagPresentation = 1;   // play the vanilla sound / particles / door on the client
        public const byte FlagPlayParticles = 2;  // a static spawner: vanilla plays its particles right after the release
        public const byte FlagCatchUp = 4;        // sent to a client that arrived after the event, as state
        public const byte FlagRunning = 8;        // KindTripped: the host's spawner runs its release, or is done

        public string  ChapterName     { get; set; } = "";
        public int     LevelIndex      { get; set; } = -1;
        public bool    HasLevelSeed    { get; set; }
        public int     LevelSeed       { get; set; }
        public byte    Kind            { get; set; }
        public Vector3 SpawnerPosition { get; set; }
        public int     HostSpawnIndex  { get; set; }       // Released: > 0; otherwise 0
        public string  UnitIdentifier  { get; set; } = "";
        public int     Ordinal         { get; set; } = -1;  // Released: index in the generated list, -1 when unknown
        public byte    Flags           { get; set; }

        public bool Has(byte flag) => (Flags & flag) != 0;

        public bool MatchesScene(NetRunState localState)
            => AmbushScene.Matches(localState, ChapterName, LevelIndex, HasLevelSeed, LevelSeed);

        public string ToCompact()
            => $"kind={Kind} pos={SpawnerPosition:F1} host#{HostSpawnIndex} unit={UnitIdentifier} ord={Ordinal} flags={Flags} run={ChapterName}:{LevelIndex}";
    }

    /// <summary>
    /// GU111-9 client → host: the client's own player set off this ambush spawner. The client never releases ambushers
    /// itself; the host checks the request and, if it holds, sets off its own spawner the vanilla way.
    /// </summary>
    internal sealed class NetClientAmbushTrip
    {
        public string  ChapterName     { get; set; } = "";
        public int     LevelIndex      { get; set; } = -1;
        public bool    HasLevelSeed    { get; set; }
        public int     LevelSeed       { get; set; }
        public Vector3 SpawnerPosition { get; set; }
        public byte    ActivationType  { get; set; }   // EnemyAmbushSpawner.AmbushActivationType as the client has it

        public bool MatchesScene(NetRunState localState)
            => AmbushScene.Matches(localState, ChapterName, LevelIndex, HasLevelSeed, LevelSeed);

        public string ToCompact()
            => $"pos={SpawnerPosition:F1} type={ActivationType} run={ChapterName}:{LevelIndex}";
    }

    internal static class AmbushScene
    {
        /// <summary>Same rule as the other level-addressed messages (e.g. <c>NetHostEnemyVisualState.MatchesScene</c>).</summary>
        public static bool Matches(NetRunState localState, string chapter, int level, bool hasSeed, int seed)
        {
            if (localState == null || !localState.HasLevel) return false;
            if (!string.Equals(localState.ChapterName, chapter, System.StringComparison.Ordinal)) return false;
            if (localState.LevelIndex != level) return false;
            if (Plugin.Cfg.EnableLevelSeedAuthority.Value)
            {
                if (!hasSeed || !localState.HasLevelSeed) return false;
                if (localState.LevelSeed != seed) return false;
            }
            return true;
        }

        public static bool IsFinite(Vector3 v)
            => !float.IsNaN(v.x) && !float.IsInfinity(v.x)
            && !float.IsNaN(v.y) && !float.IsInfinity(v.y)
            && !float.IsNaN(v.z) && !float.IsInfinity(v.z);
    }

    internal static class NetHostAmbushEventCodec
    {
        public const byte Version = 1;
        private const int MaxStringLength = 256;
        private const int MaxOrdinal = 255;   // a spawner holds a handful of units (the game caps a room at 12)

        public static void Write(NetDataWriter w, NetHostAmbushEvent e)
        {
            w.Put(Version);
            w.Put(e.ChapterName ?? "");
            w.Put(e.LevelIndex);
            w.Put(e.HasLevelSeed);
            if (e.HasLevelSeed) w.Put(e.LevelSeed);
            w.Put(e.Kind);
            w.Put(e.SpawnerPosition.x); w.Put(e.SpawnerPosition.y); w.Put(e.SpawnerPosition.z);
            w.Put(e.HostSpawnIndex);
            w.Put(e.UnitIdentifier ?? "");
            w.Put((short)e.Ordinal);
            w.Put(e.Flags);
        }

        public static bool TryRead(NetDataReader r, out NetHostAmbushEvent e)
        {
            e = null!;
            try
            {
                if (r.GetByte() != Version) return false;
                var m = new NetHostAmbushEvent { ChapterName = r.GetString(), LevelIndex = r.GetInt(), HasLevelSeed = r.GetBool() };
                if (m.ChapterName == null || m.ChapterName.Length > MaxStringLength) return false;
                if (m.HasLevelSeed) m.LevelSeed = r.GetInt();
                m.Kind = r.GetByte();
                m.SpawnerPosition = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                m.HostSpawnIndex = r.GetInt();
                m.UnitIdentifier = r.GetString();
                m.Ordinal = r.GetShort();
                m.Flags = r.GetByte();
                if (m.UnitIdentifier == null || m.UnitIdentifier.Length > MaxStringLength) return false;
                if (!AmbushScene.IsFinite(m.SpawnerPosition)) return false;
                if (m.Ordinal < -1 || m.Ordinal > MaxOrdinal) return false;
                switch (m.Kind)
                {
                    case NetHostAmbushEvent.KindReleased:
                        if (m.HostSpawnIndex <= 0) return false;
                        break;
                    case NetHostAmbushEvent.KindTripped:
                    case NetHostAmbushEvent.KindDoorOpened:
                        if (m.HostSpawnIndex != 0) return false;
                        break;
                    default:
                        return false;
                }
                if (r.AvailableBytes != 0) return false;
                e = m;
                return true;
            }
            catch { return false; }
        }
    }

    internal static class NetClientAmbushTripCodec
    {
        public const byte Version = 1;
        private const int MaxStringLength = 256;
        private const byte MaxActivationType = 5;   // None .. LockedDoors in game 1.1.1

        public static void Write(NetDataWriter w, NetClientAmbushTrip m)
        {
            w.Put(Version);
            w.Put(m.ChapterName ?? "");
            w.Put(m.LevelIndex);
            w.Put(m.HasLevelSeed);
            if (m.HasLevelSeed) w.Put(m.LevelSeed);
            w.Put(m.SpawnerPosition.x); w.Put(m.SpawnerPosition.y); w.Put(m.SpawnerPosition.z);
            w.Put(m.ActivationType);
        }

        public static bool TryRead(NetDataReader r, out NetClientAmbushTrip result)
        {
            result = null!;
            try
            {
                if (r.GetByte() != Version) return false;
                var m = new NetClientAmbushTrip { ChapterName = r.GetString(), LevelIndex = r.GetInt(), HasLevelSeed = r.GetBool() };
                if (m.ChapterName == null || m.ChapterName.Length > MaxStringLength) return false;
                if (m.HasLevelSeed) m.LevelSeed = r.GetInt();
                m.SpawnerPosition = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                m.ActivationType = r.GetByte();
                if (!AmbushScene.IsFinite(m.SpawnerPosition)) return false;
                if (m.ActivationType == 0 || m.ActivationType > MaxActivationType) return false;
                if (r.AvailableBytes != 0) return false;
                result = m;
                return true;
            }
            catch { return false; }
        }
    }
}
