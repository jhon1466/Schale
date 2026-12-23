using System.Security.Cryptography;
using Schale_Server.Core;
using Xunit;

namespace Schale_Server.Tests;

// The client keeps one AES key for as long as it stays open and never renegotiates it, so a key the server forgets leaves every later request undecodable and the game on a black screen.
public class GatewaySessionRetentionTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 19, 25, 17, DateTimeKind.Utc);

    private static GatewayAesSessionStore.Session Session(DateTime lastUsed) =>
        new(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(16), lastUsed);

    [Theory]
    [InlineData(39)]
    [InlineData(60 * 24 * 3)]
    public void AnIdleGameKeepsItsKey(int idleMinutes)
    {
        var store = new GatewayAesSessionStore(4);
        var session = Session(Now.AddMinutes(-idleMinutes));
        store.Remember(session.Key, session.Iv, session.LastUsedUtc);

        // Another client's traffic is what used to trigger the pruning.
        var other = Session(Now);
        store.Remember(other.Key, other.Iv, Now);

        Assert.Contains(store.Snapshot(), s => s.Key.SequenceEqual(session.Key));
    }

    [Fact]
    public void AFullStoreDropsTheLeastRecentlyUsedKey()
    {
        var store = new GatewayAesSessionStore(2);
        var stale = Session(Now.AddHours(-3));
        var active = Session(Now.AddHours(-2));
        var fresh = Session(Now);
        foreach (var s in new[] { stale, active, fresh })
            store.Remember(s.Key, s.Iv, s.LastUsedUtc);

        var kept = store.Snapshot();
        Assert.Equal(2, kept.Count);
        Assert.DoesNotContain(kept, s => s.Key.SequenceEqual(stale.Key));
    }

    [Fact]
    public void ARestartKeepsTheOrderSoTheRunningGameIsNotEvicted()
    {
        var before = new GatewayAesSessionStore(3);
        var old1 = Session(Now.AddDays(-2));
        var old2 = Session(Now.AddDays(-1));
        var running = Session(Now.AddMinutes(-39));
        foreach (var s in new[] { running, old1, old2 })
            before.Remember(s.Key, s.Iv, s.LastUsedUtc);

        var after = new GatewayAesSessionStore(3);
        after.Load(before.Serialize());
        Assert.Equal(running.Key, after.Snapshot()[0].Key);

        // Two new logins push out the two old keys, never the running one.
        for (var i = 0; i < 2; i++)
        {
            var login = Session(Now.AddSeconds(i));
            after.Remember(login.Key, login.Iv, login.LastUsedUtc);
        }

        Assert.Contains(after.Snapshot(), s => s.Key.SequenceEqual(running.Key));
    }
}
