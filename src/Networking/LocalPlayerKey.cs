using System;
using System.IO;

namespace SULFURTogether.Networking
{
    /// <summary>
    /// RS-8: this install's persistent player key, a random id the client sends in its handshake so the host can tell
    /// a player who reconnects (and gets a new session peer id) from a new player. It is not an account and grants
    /// nothing: the host only uses it to keep that player's run statistics on one card.
    ///
    /// Kept beside the game's own saves (<c>Application.persistentDataPath</c>), not in the mod's config folder: a
    /// mod-manager profile shared between friends carries that folder, and would give all of them the same key. The
    /// host never passes it on to other players.
    /// </summary>
    internal static class LocalPlayerKey
    {
        private const string FileName = "SULFURTogether.player-key";
        public const int Length = 32;

        private static string? _value;

        /// <summary>Read (or made) once, on the main thread at first use.</summary>
        public static string Value => _value ??= LoadOrCreate();

        /// <summary>32 lowercase hex characters, the form <see cref="LoadOrCreate"/> writes. Anything else is no key.</summary>
        public static bool IsWellFormed(string? key)
        {
            if (key == null || key.Length != Length) return false;
            foreach (char c in key)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        /// <summary>The first characters only, for a log line that has to tell two keys apart.</summary>
        public static string ForLog(string? key) => string.IsNullOrEmpty(key) ? "none" : key!.Substring(0, Math.Min(6, key.Length));

        private static string LoadOrCreate()
        {
            string path = "";
            try
            {
                path = Path.Combine(UnityEngine.Application.persistentDataPath, FileName);
                if (File.Exists(path))
                {
                    string stored = File.ReadAllText(path).Trim();
                    if (IsWellFormed(stored)) return stored;
                    NetLogger.Warn("[PlayerKey] the stored player key is not valid; making a new one");
                }
            }
            catch (Exception ex) { NetLogger.Warn($"[PlayerKey] could not read the player key: {ex.Message}"); }

            string key = Guid.NewGuid().ToString("N");
            try
            {
                if (path.Length > 0) File.WriteAllText(path, key);
                NetLogger.Info($"[PlayerKey] made a new player key {ForLog(key)}");
            }
            catch (Exception ex)
            {
                // Still usable for this launch; a reconnect after a restart then counts as a new player.
                NetLogger.Warn($"[PlayerKey] could not save the player key: {ex.Message}");
            }
            return key;
        }
    }
}
