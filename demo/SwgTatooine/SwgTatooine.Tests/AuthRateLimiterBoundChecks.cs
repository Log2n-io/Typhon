using System;
using System.Diagnostics;
using NUnit.Framework;
using SwgTatooine.Server.Accounts;

namespace SwgTatooine.Tests;

/// <summary>
/// The login rate limiter at its key bound: no attempt throws, a key that refilled can be evicted, and eviction never hands an
/// exhausted key a fresh allowance.
/// </summary>
/// <remarks>
/// Driven by a hand-advanced clock: the bound is where both defects lived, and one of them only shows once time has passed, which a
/// test reading the real clock never lets happen.
/// </remarks>
[TestFixture]
internal sealed class AuthRateLimiterBoundChecks
{
    private static readonly TimeSpan Refill = TimeSpan.FromSeconds(6);

    private long _now = 1_000;

    private AuthRateLimiter Limiter(int capacity, int maxKeys) => new(capacity, Refill, maxKeys, () => _now);

    private void Advance(TimeSpan by) => _now += (long)(by.TotalSeconds * Stopwatch.Frequency);

    /// <summary>
    /// A second key's creation at the bound must not evict the first key the same attempt just created: the charge then looked it up
    /// by key and threw KeyNotFoundException.
    /// </summary>
    [Test]
    public void AnAttemptAtTheBound_NeverEvictsItsOwnFreshBucket()
    {
        var limiter = Limiter(10, 2);
        Assert.That(limiter.TryTake("ip:a"), Is.True);

        Assert.That(() => limiter.TryTake("ip:b", "name:c"), Throws.Nothing);

        // Capacity one: ip:x is spent and owes something, so the only full bucket when name:y needs room is ip:y, which this attempt
        // just made. Dropping it would charge the attempt to a bucket nobody tracks, and ip:y's next attempt would start from full.
        var tight = Limiter(1, 2);
        Assert.That(tight.TryTake("ip:x"), Is.True);
        Assert.That(tight.TryTake("ip:y", "name:y"), Is.False, "no room for name:y without dropping ip:y, which this attempt holds");
        Assert.That(tight.TryTake("ip:y"), Is.True, "and ip:y was charged nothing by the refused attempt");
        Assert.That(tight.TryTake("ip:y"), Is.False, "its one token is now spent, and tracked");
    }

    /// <summary>A flood of new (address, name) pairs at the bound is answered, every time, without an exception.</summary>
    [Test]
    public void AFloodOfNewKeysAtTheBound_IsAnsweredWithoutThrowing()
    {
        var limiter = Limiter(10, 64);
        var granted = 0;

        for (var i = 0; i < 500; i++)
        {
            bool ok = false;
            Assert.That(() => ok = limiter.TryTake($"ip:{i}", $"name:{i}"), Throws.Nothing, $"attempt {i}");
            granted += ok ? 1 : 0;
        }

        Assert.That(granted, Is.GreaterThan(0));
        Assert.That(limiter.TrackedKeys, Is.LessThanOrEqualTo(64));
    }

    /// <summary>
    /// Keys that once spent are evictable once they have refilled: the table no longer fills for good and refuses every new key.
    /// </summary>
    [Test]
    public void KeysThatSpentAndRefilled_MakeRoomForNewKeys()
    {
        var limiter = Limiter(10, 4);
        Assert.That(limiter.TryTake("ip:1", "name:1"), Is.True);
        Assert.That(limiter.TryTake("ip:2", "name:2"), Is.True);

        // Full table, every bucket short of capacity right now: refused, as before.
        Assert.That(limiter.TryTake("ip:3", "name:3"), Is.False, "full right now");

        Advance(TimeSpan.FromDays(1));
        Assert.That(limiter.TryTake("ip:3", "name:3"), Is.True, "a day later every old bucket is full again, so it can be dropped");
    }

    /// <summary>An exhausted key is still not evictable before it refills, so flooding the table cannot reset it.</summary>
    [Test]
    public void AnExhaustedKey_IsNotForgivenByFloodingTheTable()
    {
        var limiter = Limiter(2, 4);
        Assert.That(limiter.TryTake("name:victim"), Is.True);
        Assert.That(limiter.TryTake("name:victim"), Is.True);
        Assert.That(limiter.TryTake("name:victim"), Is.False, "exhausted");

        for (var i = 0; i < 50; i++)
        {
            limiter.TryTake($"name:flood{i}");
        }

        Assert.That(limiter.TryTake("name:victim"), Is.False, "still exhausted: flooding evicted only buckets that owed nothing");

        Advance(Refill);
        Assert.That(limiter.TryTake("name:victim"), Is.True, "one refill interval later it has one token back");
    }
}
