using System.Security.Cryptography;
using System.Text.Json;

namespace Schale_Server.Core
{
    // Client AES keys the gateway can decrypt with, bounded by count and never by age: the client negotiates its key once at login and uses it until it closes, so an idle game must still be readable hours later. Only the least recently used key is dropped when full.
    public sealed class GatewayAesSessionStore(int capacity)
    {
        public sealed record Session(byte[] Key, byte[] Iv, DateTime LastUsedUtc);

        private sealed record PersistedSession(string Key, string Iv, long LastUsedTicks);

        private readonly object _lock = new();
        private readonly Dictionary<string, Session> _sessions = new();

        public void Remember(byte[] key, byte[] iv, DateTime usedUtc)
        {
            if (key.Length is not (16 or 24 or 32) || iv.Length != 16)
                return;

            lock (_lock)
            {
                _sessions[GetId(key, iv)] = new Session((byte[])key.Clone(), (byte[])iv.Clone(), usedUtc);

                while (_sessions.Count > capacity)
                    _sessions.Remove(_sessions.MinBy(pair => pair.Value.LastUsedUtc).Key);
            }
        }

        // Most recently used first.
        public IReadOnlyList<Session> Snapshot()
        {
            lock (_lock)
                return _sessions.Values.OrderByDescending(session => session.LastUsedUtc).ToList();
        }

        public string Serialize() => JsonSerializer.Serialize(Snapshot()
            .Select(s => new PersistedSession(Convert.ToBase64String(s.Key), Convert.ToBase64String(s.Iv), s.LastUsedUtc.Ticks)));

        // Keeps the saved timestamps, so the running game's key still outranks old ones after a restart.
        public void Load(string json)
        {
            foreach (var entry in JsonSerializer.Deserialize<List<PersistedSession>>(json) ?? [])
            {
                try
                {
                    Remember(
                        Convert.FromBase64String(entry.Key),
                        Convert.FromBase64String(entry.Iv),
                        new DateTime(entry.LastUsedTicks, DateTimeKind.Utc));
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException)
                {
                    // One damaged entry must not cost the others.
                }
            }
        }

        private static string GetId(byte[] key, byte[] iv) => Convert.ToHexString(SHA256.HashData([.. key, .. iv]));
    }
}
