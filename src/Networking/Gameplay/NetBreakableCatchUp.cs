using System.Collections.Generic;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    /// <summary>
    /// RJ-2 host→client: every destructible broken so far in the host's level instance, for a client that has just
    /// arrived in it (joined, reconnected, or loaded in late). A break is announced once, when it happens, so a client
    /// that was not in the level then regenerates it with those destructibles whole. Each entry is the spawn-position key
    /// <see cref="NetBreakableBreak"/> uses.
    /// </summary>
    internal sealed class NetBreakableCatchUp
    {
        public string ChapterName  { get; set; } = "";
        public int    LevelIndex   { get; set; } = -1;
        public bool   HasLevelSeed { get; set; }
        public int    LevelSeed    { get; set; }

        public List<Vector3> Positions { get; set; } = new List<Vector3>();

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
