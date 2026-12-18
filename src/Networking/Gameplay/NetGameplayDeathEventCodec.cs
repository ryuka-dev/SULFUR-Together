using LiteNetLib.Utils;
using UnityEngine;

namespace SULFURTogether.Networking.Gameplay
{
    internal static class NetGameplayDeathEventCodec
    {
        // Wire shape (protocol 50): GU111-10 appended the credited peers after Flags — a byte count (at most
        // NetGameplayDeathEvent.MaxCreditPeers) and that many peer ids.
        public static void Write(NetDataWriter w, NetGameplayDeathEvent evt)
        {
            w.Put(evt.EventId ?? "");
            w.Put(evt.SourcePeerId ?? "host");
            w.Put(evt.ChapterName ?? "<unknown>");
            w.Put(evt.LevelIndex);
            w.Put(evt.HasLevelSeed ? 1 : 0);
            w.Put(evt.LevelSeed);
            w.Put(evt.SourceRevision);
            w.Put(evt.Sequence);

            w.Put(evt.SpawnIndex);
            w.Put(evt.CandidateKey ?? "");
            w.Put(evt.LocalInstanceId ?? "");
            w.Put(evt.UnityInstanceId);
            w.Put(evt.TypeName ?? "");
            w.Put(evt.UnitIdentifier ?? "");
            w.Put(evt.UnitGlobalId ?? "");
            w.Put(evt.Category ?? "Npc");
            w.Put(evt.ActorName ?? "<unknown>");
            w.Put(evt.HasPosition ? 1 : 0);
            w.Put(evt.Position.x);
            w.Put(evt.Position.y);
            w.Put(evt.Position.z);
            w.Put(evt.DamageCount);
            w.Put(evt.Source ?? "");
            w.Put(evt.SentAt);
            w.Put(evt.Flags);

            var credits = evt.CreditPeerIds ?? System.Array.Empty<string>();
            int n = System.Math.Min(credits.Length, NetGameplayDeathEvent.MaxCreditPeers);
            w.Put((byte)n);
            for (int i = 0; i < n; i++) w.Put(credits[i] ?? "", NetGameplayDeathEvent.MaxCreditPeerIdLength);
        }

        public static bool TryRead(NetDataReader r, out NetGameplayDeathEvent evt)
        {
            evt = new NetGameplayDeathEvent();
            try
            {
                evt.EventId        = r.GetString();
                evt.SourcePeerId   = r.GetString();
                evt.ChapterName    = r.GetString();
                evt.LevelIndex     = r.GetInt();
                evt.HasLevelSeed   = r.GetInt() != 0;
                evt.LevelSeed      = r.GetInt();
                evt.SourceRevision = r.GetInt();
                evt.Sequence       = r.GetInt();

                evt.SpawnIndex     = r.GetInt();
                evt.CandidateKey   = r.GetString();
                evt.LocalInstanceId = r.GetString();
                evt.UnityInstanceId = r.GetInt();
                evt.TypeName       = r.GetString();
                evt.UnitIdentifier = r.GetString();
                evt.UnitGlobalId   = r.GetString();
                evt.Category       = r.GetString();
                evt.ActorName      = r.GetString();
                evt.HasPosition    = r.GetInt() != 0;
                float x            = r.GetFloat();
                float y            = r.GetFloat();
                float z            = r.GetFloat();
                evt.Position       = new Vector3(x, y, z);
                evt.DamageCount    = r.GetInt();
                evt.Source         = r.GetString();
                evt.SentAt         = r.GetFloat();
                evt.Flags          = r.GetByte();

                // Absent from a writer built before GU111-10 within the same protocol number: no credits.
                int n = r.AvailableBytes > 0 ? r.GetByte() : 0;
                if (n > NetGameplayDeathEvent.MaxCreditPeers) return false;
                if (n > 0)
                {
                    // An over-long id reads as "" and names nobody.
                    var credits = new string[n];
                    for (int i = 0; i < n; i++) credits[i] = r.GetString(NetGameplayDeathEvent.MaxCreditPeerIdLength);
                    evt.CreditPeerIds = credits;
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
