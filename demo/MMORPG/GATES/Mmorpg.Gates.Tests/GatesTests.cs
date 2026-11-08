using Mmorpg.Kernl;
using NUnit.Framework;

namespace Mmorpg.Gates.Tests;

public class GatesTests
{
    [Test]
    public void Issue_ThenLookup_ReturnsTheName()
    {
        var t = new TicketTable();
        Assert.That(t.TryIssue("Aria", false, out var ticket), Is.EqualTo(LoginError.None));
        Assert.That(ticket.Token, Has.Length.EqualTo(32));
        Assert.That(t.TryGet(ticket.Token, out var back), Is.True);
        Assert.That(back.Name, Is.EqualTo("Aria"));
    }

    [Test]
    public void SameName_AnyCase_IsTaken_UntilReleased()
    {
        var t = new TicketTable();
        t.TryIssue("Aria", false, out var first);
        Assert.That(t.TryIssue("aria", false, out _), Is.EqualTo(LoginError.NameTaken));
        Assert.That(t.Release(first.Token), Is.True);
        Assert.That(t.TryIssue("aria", false, out _), Is.EqualTo(LoginError.None));
        Assert.That(t.TryGet(first.Token, out _), Is.False);
    }

    [TestCase("")]
    [TestCase("has space")]
    [TestCase("way-too-long-name-for-the-wire")]
    [TestCase("é")]
    public void InvalidNames_AreRefused(string name) =>
        Assert.That(new TicketTable().TryIssue(name, false, out _), Is.EqualTo(LoginError.InvalidName));

    [Test]
    public void Admission_NeedsALiveTokenOfTheDeclaredKind()
    {
        var t = new TicketTable();
        t.TryIssue("Aria", isBot: false, out var player);
        t.TryIssue("bot00001", isBot: true, out var bot);
        Assert.That(t.TryAdmit(player.Token, botKind: false, out var p), Is.True);
        Assert.That(p.Name, Is.EqualTo("Aria"));
        Assert.That(t.TryAdmit(bot.Token, botKind: true, out _), Is.True);
        Assert.That(t.TryAdmit(player.Token, botKind: true, out _), Is.False, "a player token cannot open a bot session");
        Assert.That(t.TryAdmit(bot.Token, botKind: false, out _), Is.False, "nor the reverse");
        Assert.That(t.TryAdmit("FF", botKind: false, out _), Is.False);
        t.Release(player.Token);
        Assert.That(t.TryAdmit(player.Token, botKind: false, out _), Is.False, "released");
    }

    [Test]
    public void UnknownOrEmptyToken_IsNotFound()
    {
        var t = new TicketTable();
        Assert.That(t.TryGet(null, out _), Is.False);
        Assert.That(t.TryGet("00", out _), Is.False);
    }

    [Test]
    public void Limiter_AllowsBurst_ThenRefillsPerTicks()
    {
        var clock = new ManualClock(1d / 30);
        var l = new TickRateLimiter(clock, burst: 2, refillTicks: 30);
        Assert.That(l.TryTake("ip"), Is.True);
        Assert.That(l.TryTake("ip"), Is.True);
        Assert.That(l.TryTake("ip"), Is.False, "burst spent");
        Assert.That(l.TryTake("other"), Is.True, "per key");
        clock.Advance(29);
        Assert.That(l.TryTake("ip"), Is.False, "not yet a full token");
        clock.Advance(1);
        Assert.That(l.TryTake("ip"), Is.True);
        Assert.That(l.TryTake("ip"), Is.False);
    }
}
