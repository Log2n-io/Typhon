using NUnit.Framework;
using Typhon.Protocol;

namespace Typhon.Protocol.Tests;

/// <summary>
/// SUB-41's decode side (design Runtime/17 § 6.2): which <c>TICK</c> messages a client applies as a no-op keepalive — header-only, at or below its newest
/// applied tick, or before its first frame — and which it applies as frames.
/// </summary>
[TestFixture]
public class KeepaliveReaderTests
{
    private static byte[] Header(uint tick, TickFlags flags, uint periodUs = 0)
    {
        var buffer = new byte[16];
        var w = new WireWriter(buffer);
        TickWriter.WriteHeader(ref w, tick, flags, periodUs);
        return w.Written.ToArray();
    }

    [Test]
    public void AHeaderOnlyTickAtOrBelowTheAppliedOneIsAKeepalive()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TickReader.IsKeepalive(Header(100, TickFlags.None), 100, true, out var flags), Is.True, "at the applied tick");
            Assert.That(flags, Is.EqualTo(TickFlags.None));
            Assert.That(TickReader.IsKeepalive(Header(90, TickFlags.Paused), 100, true, out flags), Is.True, "below it, held");
            Assert.That(flags, Is.EqualTo(TickFlags.Paused), "a keepalive's PAUSED is read");
            Assert.That(TickReader.IsKeepalive(Header(100, TickFlags.Overload, 200_000), 100, true, out _), Is.True, "a PERIOD does not make it a frame");
        });
    }

    [Test]
    public void AHeaderOnlyTickBeforeTheFirstFrameIsAKeepalive() =>
        Assert.That(TickReader.IsKeepalive(Header(5_000, TickFlags.Paused), 0, false, out _), Is.True, "a joiner while held ignores it");

    [Test]
    public void AHeaderOnlyTickAboveTheAppliedOneIsAFrame() =>
        Assert.That(TickReader.IsKeepalive(Header(101, TickFlags.None, 50_000), 100, true, out _), Is.False, "a PERIOD announcement is applied");

    [Test]
    public void AResetIsNeverAKeepalive() =>
        Assert.That(TickReader.IsKeepalive(Header(10, TickFlags.Reset), 100, true, out _), Is.False);

    [Test]
    public void ATickWithABlockIsAFrame()
    {
        var buffer = new byte[32];
        var w = new WireWriter(buffer);
        TickWriter.WriteHeader(ref w, 50, TickFlags.None);
        var mark = TickWriter.BeginBlock(ref w, BlockTypes.Ext);
        w.WriteU8(0);
        TickWriter.EndBlock(ref w, mark);
        var withBlock = w.Written.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(TickReader.IsKeepalive(withBlock, 100, true, out _), Is.False);
            Assert.That(TickReader.IsKeepalive(new byte[] { MessageTypes.Pong, 0, 0, 0, 0, 0 }, 100, true, out _), Is.False, "not a TICK");
        });
    }
}
