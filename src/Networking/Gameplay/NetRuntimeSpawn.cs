using LiteNetLib.Utils;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// Phase 5.5-RT1: a host-authoritative runtime (post-level-stabilization) unit spawn. Level-load enemies are bound
    /// via the WorldRoster (position match); runtime spawns (boss adds, F3 debug spawns) are NOT in the roster, so the
    /// client cannot bind them and the host's state/attack/death broadcasts (keyed by SpawnIndex) have no local target.
    ///
    /// The cross-end-stable identity is <see cref="UnitIdValue"/> = UnitSO.id.value (ushort; the same UnitIds registry on
    /// both ends) — the client resolves it via UnitDatabase[new UnitId(value)] → UnitSO and mirror-spawns the same unit
    /// at the host position, then binds it to <see cref="HostSpawnIndex"/> so the existing EnemyPuppet pipeline drives it.
    ///
    /// Stage 1 carries HOST-side one-sided spawns (F3 DevTools) only; boss adds (spawned on both ends) come later with
    /// client-side suppression so they don't double.
    /// </summary>
    internal sealed class NetRuntimeSpawn
    {
        public int     UnitIdValue   { get; set; }   // ushort UnitSO.id.value
        public Vector3 Position      { get; set; }
        public float   RotationY     { get; set; }
        /// <summary>The host unit's whole rotation (HR-13: a Teslacold stands on the surface it grew from, a wall
        /// included); <see cref="RotationY"/> stays its yaw.</summary>
        public Quaternion Rotation   { get; set; } = Quaternion.identity;
        public int     HostSpawnIndex { get; set; }   // 0 for a Sapper mine (SM-1): matched by spawn position, never bound
        public string  ChapterName   { get; set; } = "";
        public int     LevelIndex    { get; set; } = -1;
        public bool    HasSeed       { get; set; }
        public int     Seed          { get; set; }
        public string  Source        { get; set; } = "";
        /// <summary>HR-13: the values a player's summon was initialised with on the host (its shot's damage, the
        /// effect scale, the weapon's scaled RPM), so a mirror is set up the same. Only for <c>PlayerSummon</c>.</summary>
        public bool    HasSummonInit { get; set; }
        public float   SummonDamage  { get; set; }
        public float   SummonScale   { get; set; }
        public float   SummonRpm     { get; set; }

        public string ToCompact()
            => $"unitId={UnitIdValue} pos={Position:F1} hostIdx={HostSpawnIndex} run={ChapterName}:{LevelIndex} src={Source}";
    }

    internal static class NetRuntimeSpawnCodec
    {
        private const byte Version = 2; // 2: HR-13 — whole rotation, summon init values

        public static void Write(NetDataWriter w, NetRuntimeSpawn m)
        {
            w.Put(Version);
            w.Put(m.UnitIdValue);
            w.Put(m.Position.x); w.Put(m.Position.y); w.Put(m.Position.z);
            w.Put(m.RotationY);
            w.Put(m.HostSpawnIndex);
            w.Put(m.ChapterName ?? "");
            w.Put(m.LevelIndex);
            w.Put(m.HasSeed);
            if (m.HasSeed) w.Put(m.Seed);
            w.Put(m.Source ?? "");
            Quaternion q = m.Rotation;
            w.Put(q.x); w.Put(q.y); w.Put(q.z); w.Put(q.w);
            w.Put(m.HasSummonInit);
            if (m.HasSummonInit) { w.Put(m.SummonDamage); w.Put(m.SummonScale); w.Put(m.SummonRpm); }
        }

        public static bool TryRead(NetDataReader r, out NetRuntimeSpawn result)
        {
            result = null!;
            try
            {
                if (r.GetByte() != Version) return false;
                var m = new NetRuntimeSpawn
                {
                    UnitIdValue = r.GetInt(),
                    Position = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
                    RotationY = r.GetFloat(),
                    HostSpawnIndex = r.GetInt(),
                    ChapterName = r.GetString(),
                    LevelIndex = r.GetInt(),
                    HasSeed = r.GetBool(),
                };
                if (m.HasSeed) m.Seed = r.GetInt();
                m.Source = r.GetString();
                var q = new Quaternion(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
                float len = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
                m.Rotation = RemoteHitResolver.IsFinite(len) && len > 0.5f && len < 1.5f
                    ? new Quaternion(q.x / len, q.y / len, q.z / len, q.w / len)
                    : Quaternion.Euler(0f, RemoteHitResolver.IsFinite(m.RotationY) ? m.RotationY : 0f, 0f);
                m.HasSummonInit = r.GetBool();
                if (m.HasSummonInit)
                {
                    m.SummonDamage = r.GetFloat(); m.SummonScale = r.GetFloat(); m.SummonRpm = r.GetFloat();
                    if (!RemoteHitResolver.IsFinite(m.SummonDamage) || !RemoteHitResolver.IsFinite(m.SummonScale)
                        || !RemoteHitResolver.IsFinite(m.SummonRpm)) return false;
                }
                result = m;
                return true;
            }
            catch { return false; }
        }
    }
}
