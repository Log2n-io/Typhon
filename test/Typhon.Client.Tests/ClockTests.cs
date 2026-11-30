using System;
using System.Collections.Generic;
using NUnit.Framework;
using Typhon.Protocol;

namespace Typhon.Client.Tests;

/// <summary>
/// The render clock, case for case against the TypeScript SDK's <c>test/clock.test.ts</c> over the same arrivals: both SDKs must land on the same render tick,
/// or the differential oracle would compare two clients evaluating motion at two different times.
/// </summary>
[TestFixture]
public class ClockTests
{
    private const double Period = 100;

    /// <summary>Server time of a tick in the tests' constant-period world: tick 0 is sent at local time 5 000.</summary>
    private static double SentAt(long tick) => 5000 + (tick * Period);

    /// <summary>Before the first frame there is no tick → time map, so there is nothing to advance.</summary>
    [Test]
    public void NothingHappensBeforeTheFirstFrame()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period });
        clock.Update(1000);

        Assert.Multiple(() =>
        {
            Assert.That(clock.RenderTick, Is.Zero);
            Assert.That(clock.LatestTick, Is.EqualTo(-1));
        });
    }

    /// <summary>With a constant network delay the clock settles exactly one render delay behind the least-delayed frame.</summary>
    [Test]
    public void ItSettlesOneRenderDelayBehindTheLeastDelayedFrame()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period, InitialDelayMs = 200 });
        var next = 0L;
        var worstLead = 0.0;
        for (var now = 5000.0; now < 11_000; now += 1000.0 / 60)
        {
            while (SentAt(next) + 30 <= now)
            {
                clock.OnFrame(next, SentAt(next) + 30);
                next++;
            }

            clock.Update(now);
            // The delay drops from its initial 200 ms to 150 ms once jitter is measurable; ±5 % closes that in about 2.5 s.
            if (now > 8500)
            {
                // Constant 30 ms delay, no jitter: the delay settles at max(150, period + 0) = 150; target = now − 5 030 − 150.
                var targetTicks = (now - 5030 - clock.RenderDelayMs) / Period;
                worstLead = Math.Max(worstLead, Math.Abs(clock.RenderTime - targetTicks));
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(clock.RenderDelayMs, Is.EqualTo(150));
            Assert.That(worstLead * Period, Is.LessThan(1));
        });
    }

    /// <summary>Render time never runs backwards, however the arrivals jitter: a renderer that rewinds shows entities walking backwards.</summary>
    [Test]
    public void RenderTimeNeverGoesBackwardsUnderJitter()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period });
        var next = 0;
        var previous = double.NegativeInfinity;
        // The vitest twin's LCG, in doubles: its product exceeds 2⁵³, so JavaScript's rounding is part of the sequence.
        var seed = 7.0;
        double Random()
        {
            seed = ((seed * 1103515245) + 12345) % 2147483648.0;
            return seed / 2147483648.0;
        }

        var arrivals = new List<double>();
        var last = 0.0;
        for (var t = 0; t < 400; t++)
        {
            last = Math.Max(last, SentAt(t) + 20 + (Random() * 60));
            arrivals.Add(last);
        }

        Assert.Multiple(() =>
        {
            for (var now = 5000.0; now < 5000 + 38_000; now += 1000.0 / 60)
            {
                while (next < arrivals.Count && arrivals[next] <= now)
                {
                    clock.OnFrame(next, arrivals[next]);
                    next++;
                }

                clock.Update(now);
                if (clock.LatestTick >= 0)
                {
                    Assert.That(clock.RenderTime, Is.GreaterThanOrEqualTo(previous));
                    previous = clock.RenderTime;
                }
            }
        });
    }

    /// <summary>The delay follows a nearest-rank p95, so one late frame in twenty does not raise it.</summary>
    [Test]
    public void ASingleOutlierDoesNotSetTheDelay()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period, MinDelayMs = 100, MaxDelayMs = 300 });
        for (var t = 0; t < 20; t++)
        {
            clock.OnFrame(t, SentAt(t) + (t == 10 ? 160 : 10));
        }

        Assert.That(clock.RenderDelayMs, Is.EqualTo(Period));
    }

    /// <summary>Jitter beyond the ceiling is clamped: the delay a store's segment ring is sized for is a hard bound.</summary>
    [Test]
    public void TheDelayIsClampedIntoItsBounds()
    {
        var noisy = new Clock(new ClockOptions { TickPeriodMs = Period, MinDelayMs = 150, MaxDelayMs = 300 });
        for (var t = 0; t < 20; t++)
        {
            noisy.OnFrame(t, SentAt(t) + (t % 2 == 0 ? 900 : 0));
        }

        Assert.That(noisy.RenderDelayMs, Is.EqualTo(300));
    }

    /// <summary>The first frame after a stall looks late; render time holds until the target catches up rather than jumping back.</summary>
    [Test]
    public void ItHoldsInsteadOfJumpingBackAfterAStall()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period, InitialDelayMs = 200 });
        double now;
        for (var t = 0; t < 30; t++)
        {
            now = SentAt(t) + 10;
            clock.OnFrame(t, now);
            clock.Update(now);
        }

        var before = clock.RenderTime;
        // A 3 s stall: frames 30..59 all arrive at once, 20 ms apart, the first one alone in the window.
        now = SentAt(59) + 10;
        clock.OnFrame(30, now);
        clock.Update(now);

        Assert.Multiple(() =>
        {
            Assert.That(clock.RenderTime, Is.GreaterThanOrEqualTo(before));
            for (var t = 31; t < 60; t++)
            {
                now += 20;
                clock.OnFrame(t, now);
                clock.Update(now);
                Assert.That(clock.RenderTime, Is.GreaterThanOrEqualTo(before));
            }
        });
    }

    /// <summary>When frames stop arriving render time runs one extrapolation window past the newest, then holds.</summary>
    [Test]
    public void ItHoldsOneSecondPastTheNewestFrameWhenFramesStop()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period, InitialDelayMs = 200, MaxExtrapolationMs = 1000 });
        var now = 5000.0;
        for (var t = 0; t <= 4; t++)
        {
            now = SentAt(t);
            clock.OnFrame(t, now);
        }

        clock.Update(now);
        for (var k = 1; k <= 200; k++)
        {
            clock.Update(now + (k * 16));
        }

        Assert.Multiple(() =>
        {
            Assert.That(clock.RenderTick, Is.EqualTo(14));
            Assert.That(clock.RenderFrac, Is.Zero);
        });
    }

    /// <summary>A quiet view sends a frame every 500 ms; render time must still advance every rendered frame.</summary>
    [Test]
    public void KeepaliveOnlyTrafficDoesNotStutter()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period });
        var next = 0L;
        var frozenFrames = 0;
        var previous = -1.0;
        for (var now = 5000.0; now < 15_000; now += 1000.0 / 60)
        {
            // Only every fifth tick carries a frame (a header-only keepalive every 500 ms).
            while (SentAt(next) <= now)
            {
                clock.OnFrame(next, SentAt(next));
                next += 5;
            }

            clock.Update(now);
            if (now > 7000 && clock.RenderTime == previous)
            {
                frozenFrames++;
            }

            previous = clock.RenderTime;
        }

        Assert.That(frozenFrames, Is.Zero);
    }

    /// <summary>Time before a <c>PERIOD</c> change keeps the old period and time after it the new one, with no drift across the seam.</summary>
    [Test]
    public void APeriodChangeSplitsTheTimelineWithoutDrift()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period, InitialDelayMs = 200, MinDelayMs = 200, MaxDelayMs = 200 });
        // Ticks 0..49 at 100 ms, then ticks 50.. at 200 ms (time dilation). Server time of tick 50 is 5 000 ms.
        static double ServerAt(long tick) => tick <= 50 ? tick * 100 : 5000 + ((tick - 50) * 200);
        var next = 0L;
        var changed = false;
        var worst = 0.0;
        for (var now = 0.0; now < 20_000; now += 1000.0 / 60)
        {
            while (ServerAt(next) <= now)
            {
                if (next == 50 && !changed)
                {
                    clock.OnPeriodChange(50, 200);
                    changed = true;
                }

                clock.OnFrame(next, ServerAt(next));
                next++;
            }

            clock.Update(now);
            if (now > 1000)
            {
                var renderServerMs = now - 200;
                var expected = renderServerMs <= 5000 ? renderServerMs / 100 : 50 + ((renderServerMs - 5000) / 200);
                worst = Math.Max(worst, Math.Abs(clock.RenderTime - expected));
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(clock.TickPeriodMs, Is.EqualTo(200));
            Assert.That(worst, Is.LessThan(0.02));
        });
    }

    /// <summary>
    /// A <c>PERIOD</c> whose piece starts behind render time keeps render time's tick: re-read through the new piece, the same instant would be an earlier
    /// tick (a slow-down) and entities would step back. Render time runs that close to the newest frame after a resume, while the delay refills.
    /// </summary>
    [TestCase(400)]
    [TestCase(25)]
    public void APeriodChangeBehindRenderTimeKeepsItsTick(double newPeriodMs)
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period, MinDelayMs = 150, MaxDelayMs = 150, InitialDelayMs = 150 });
        for (var t = 0; t < 20; t++)
        {
            clock.OnFrame(t, SentAt(t));
        }

        clock.Update(SentAt(19));
        // Render time sits 1.5 ticks behind tick 19; a period change from tick 17 on starts behind it.
        var before = clock.RenderTime;
        clock.OnPeriodChange(17, newPeriodMs);
        clock.Update(SentAt(19));

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(17.5).Within(1e-9));
            Assert.That(clock.RenderTime, Is.EqualTo(before).Within(1e-9), "the same update instant renders the same tick");
        });
    }

    /// <summary>A reconnection forgets every frame, sample and period change; the next frame re-anchors the map.</summary>
    [Test]
    public void ResetForgetsEverything()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period, InitialDelayMs = 200 });
        for (var t = 0; t < 20; t++)
        {
            clock.OnFrame(t, SentAt(t) + (t % 2 == 0 ? 150 : 0));
        }

        clock.OnPeriodChange(20, 50);
        clock.Reset();

        Assert.Multiple(() =>
        {
            Assert.That(clock.LatestTick, Is.EqualTo(-1));
            Assert.That(clock.RenderDelayMs, Is.EqualTo(200));
            Assert.That(clock.TickPeriodMs, Is.EqualTo(Period));
        });

        clock.OnFrame(100, 1000);
        clock.Update(1000);
        Assert.That(clock.RenderTime, Is.EqualTo(98).Within(1e-9));
    }

    /// <summary>
    /// The tick grid a sub-tick intent is quantised against — the same cases <c>clock.test.ts</c> pins on the other SDK.
    /// </summary>
    /// <remarks>
    /// The server advances an entity by one whole period of whatever intent it held at the boundary, so a client that changes velocity on a key event
    /// integrates a different DURATION than the server does. Sending the phase lets the server split the boundary tick and close it exactly, and this is
    /// what says the phase can be measured from what the clock knows.
    /// </remarks>
    [Test]
    public void TheTickGridReadsAnInstantAsAFractionOfTheTick()
    {
        const double Delay = 30;
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period });

        Assert.That(clock.SubTickPhase(5000), Is.NaN, "a confident zero before the grid is anchored would be sent as a claim");

        for (long tick = 0; tick < 12; tick++)
        {
            clock.OnFrame(tick, SentAt(tick) + Delay);
        }

        Assert.Multiple(() =>
        {
            foreach (var into in new[] { 0d, 1d, 17d, 50d, 99d, 99.9 })
            {
                Assert.That(clock.SubTickPhase(SentAt(7) + into, Delay), Is.EqualTo(into / Period).Within(1e-12), $"{into} ms into a tick");
            }

            Assert.That(clock.SubTickPhase(SentAt(4), Delay), Is.Zero, "exactly on a boundary");
            Assert.That(clock.SubTickPhase(SentAt(4) + Period, Delay), Is.Zero, "and it wraps rather than reaching 1");

            // Not a defect to fix here: `OffsetMs` is the arrival of a tick's frame, so the grid sits one downlink behind the server's. Stated as an
            // assertion because the size of it decides whether a caller needs the ping.
            Assert.That(clock.SubTickPhase(SentAt(7) + 50, 0), Is.EqualTo((50 - Delay) / Period).Within(1e-12), "uncorrected, the documented bias");

            // An estimate large enough to carry the instant over a boundary stays in range and wraps.
            Assert.That(clock.SubTickPhase(SentAt(7) + 90, Delay + Period), Is.EqualTo(0.9).Within(1e-12));
        });
    }

    /// <summary>A period change moves the grid with it, so a server that slows down is still read on the right one.</summary>
    [Test]
    public void TheTickGridFollowsAPeriodChange()
    {
        const double Delay = 30;
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period });
        for (long tick = 0; tick < 12; tick++)
        {
            clock.OnFrame(tick, SentAt(tick) + Delay);
        }

        clock.OnPeriodChange(12, 40);
        for (long tick = 12; tick < 20; tick++)
        {
            clock.OnFrame(tick, SentAt(12) + ((tick - 12) * 40) + Delay);
        }

        // Tick 14 begins 80 ms after tick 12; 10 ms into it is a quarter of a 40 ms period, not a tenth of a 100 ms one.
        Assert.That(clock.SubTickPhase(SentAt(12) + 80 + 10, Delay), Is.EqualTo(0.25).Within(1e-12));
    }

    /// <summary>
    /// AC 2.6 (17-tick-control § 9.2): under <c>PAUSED</c> render time never passes the newest frame; on resume it neither jumps nor holds by more than one
    /// period — for a hold shorter than the render delay, one the slew alone would take seconds over, one past the snap, and a long one.
    /// </summary>
    [TestCase(100)]
    [TestCase(800)]
    [TestCase(1500)]
    [TestCase(10_000)]
    public void UnderPausedRenderTimeStopsAtTheNewestFrameAndResumesWithoutAJumpOrAHold(double holdMs)
    {
        var run = PausedRun.Execute(holdMs, steps: 0);
        Assert.Multiple(() =>
        {
            Assert.That(run.WorstPausedLead, Is.LessThanOrEqualTo(0), "render time passed the newest frame while paused");
            Assert.That(run.ReachedNewestWhilePaused || holdMs < 300, Is.True, "a hold longer than the render delay shows the held tick");
            Assert.That(run.WorstJumpTicks, Is.LessThan(1), "a jump of a period or more after resume");
            Assert.That(run.LongestTickMs, Is.LessThanOrEqualTo(PausedRun.TickBoundMs), "a tick took more than a period to render after resume");
            Assert.That(run.WentBackwards, Is.False, "render time ran backwards");
            Assert.That(run.FinalLagTicks, Is.InRange(1, (run.FinalDelayMs / PausedRun.PeriodMs) + 1), "the render delay refilled");
        });
    }

    /// <summary>
    /// Stepping a paused server: each stepped frame (<c>PAUSED</c>, its <c>PERIOD</c> the held span) plays at the running period up to the newest frame and
    /// stops there; a step longer than <see cref="ClockOptions.SnapMs"/> jumps to it. Resume after the steps still neither jumps nor holds.
    /// </summary>
    [TestCase(1)]
    [TestCase(5)]
    [TestCase(40)]
    public void SteppedFramesPlayUpToTheNewestAndStop(int steps)
    {
        var run = PausedRun.Execute(2000, steps);
        Assert.Multiple(() =>
        {
            Assert.That(run.WorstPausedLead, Is.LessThanOrEqualTo(0), "render time passed the newest frame while paused");
            Assert.That(run.ReachedNewestWhilePaused, Is.True, "render time reaches the stepped tick");
            Assert.That(run.WorstPausedStepRate, Is.LessThanOrEqualTo(1 + 1e-9).Or.GreaterThanOrEqualTo(steps), "steps play at the running period, or snap");
            Assert.That(run.WorstJumpTicks, Is.LessThan(1));
            Assert.That(run.LongestTickMs, Is.LessThanOrEqualTo(PausedRun.TickBoundMs));
            Assert.That(run.WentBackwards, Is.False);
        });
    }

    /// <summary>
    /// AC 2.6 as amended (review 2): a pause that finds render time past the newest frame — slow motion ×0.1, whose 500 ms period outlasts the 300 ms delay
    /// ceiling, so render time extrapolates between arrivals — holds it where it is: render time never moves back.
    /// </summary>
    [Test]
    public void APauseThatFindsRenderTimePastTheNewestFrameHoldsIt()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        double now = 0;
        long tick = 100;
        clock.OnFrame(tick, 0);
        clock.OnPeriodChange(tick, 500);
        double recv = 0;
        for (var i = 0; i < 40; i++)
        {
            tick++;
            recv += 500;
            while (now < recv)
            {
                now += 16.67;
                clock.Update(now);
            }

            clock.OnFrame(tick, recv);
        }

        while (now < recv + 400)
        {
            now += 16.67;
            clock.Update(now);
        }

        var before = clock.RenderTime;
        clock.OnPause();
        var worstBack = 0.0;
        var previous = before;
        for (var k = 0; k < 120; k++)
        {
            now += 16.67;
            clock.Update(now);
            worstBack = Math.Max(worstBack, previous - clock.RenderTime);
            previous = clock.RenderTime;
        }

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.GreaterThan(clock.LatestTick), "the case: render time past the newest frame when the pause arrives");
            Assert.That(worstBack, Is.Zero, "render time moved back");
            Assert.That(clock.RenderTime, Is.EqualTo(before), "and holds where it was");
        });
    }

    /// <summary>
    /// A scale change during a hold: the resumed frame's <c>PERIOD</c> is the held span (no rate), the next frame carries the new period, so
    /// <see cref="Clock.TimeScale"/> reads the old scale until then — the order <see cref="Clock.OnTick"/> applies.
    /// </summary>
    [Test]
    public void AScaleChangedDuringAHoldShowsOnTheSecondFrameAfterResume()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        for (long t = 0; t < 10; t++)
        {
            clock.OnTick(t, TickFlags.None, 0, t * 50);
        }

        clock.OnTick(9, TickFlags.Paused, 0, 470, keepalive: true);
        clock.OnTick(10, TickFlags.None, 3_050_000, 3500);
        var afterResume = (clock.IsPaused, clock.TimeScale);
        clock.OnTick(11, TickFlags.None, 200_000, 3700);

        Assert.Multiple(() =>
        {
            Assert.That(afterResume, Is.EqualTo((false, 1d)), "the held span is no rate");
            Assert.That(clock.TimeScale, Is.EqualTo(0.25), "the new scale, from the second frame after resume");
        });
    }

    /// <summary>While paused no frame is an offset sample and no <c>PERIOD</c> enters the map; resume flushes the window and keeps the running rate.</summary>
    [Test]
    public void PausedFramesAreNoSamplesAndResumeFlushesTheWindow()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period });
        for (var t = 0; t < 10; t++)
        {
            clock.OnFrame(t, SentAt(t) + 40);
        }

        clock.OnFrame(10, SentAt(10) + 10);
        clock.OnPause();
        var held = (clock.OffsetMs, clock.RenderDelayMs);
        clock.OnPeriodChange(10, 4000);
        clock.OnFrame(11, SentAt(10) + 4000);
        var afterStep = (clock.OffsetMs, clock.RenderDelayMs, clock.TickPeriodMs, clock.LatestTick);
        clock.OnResume();
        clock.OnFrame(12, SentAt(10) + 9000);

        Assert.Multiple(() =>
        {
            Assert.That(held.OffsetMs, Is.EqualTo(5010));
            Assert.That(afterStep, Is.EqualTo((5010d, held.RenderDelayMs, Period, 11L)));
            Assert.That(clock.IsPaused, Is.False);
            Assert.That(clock.OffsetMs, Is.EqualTo(SentAt(10) + 9000 - (12 * Period)), "one sample since the flush: the resumed frame's, tick 0 anchoring 0");
            Assert.That(clock.RenderDelayMs, Is.EqualTo(held.RenderDelayMs), "fewer than four samples leave the delay where it was");
        });
    }

    /// <summary><see cref="Clock.TimeScale"/> is the nominal period over the current one; <see cref="Clock.Reset"/> forgets a pause.</summary>
    [Test]
    public void TimeScaleIsTheNominalOverTheCurrentPeriodAndResetForgetsAPause()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var before = clock.TimeScale;
        clock.OnFrame(0, 0);
        clock.OnPeriodChange(0, 200);
        var slow = clock.TimeScale;
        clock.OnPeriodChange(10, 12.5);
        var fast = clock.TimeScale;
        clock.OnPause();
        clock.OnPeriodChange(20, 10_000);
        var paused = (clock.IsPaused, clock.TimeScale);
        clock.Reset();

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(1));
            Assert.That(slow, Is.EqualTo(0.25), "slow motion ×0.25");
            Assert.That(fast, Is.EqualTo(4), "fast forward ×4");
            Assert.That(paused, Is.EqualTo((true, 4d)), "a held span is no rate");
            Assert.That(clock.IsPaused, Is.False);
            Assert.That(clock.TimeScale, Is.EqualTo(1));
        });
    }

    /// <summary>A session admitted while held renders its first (stepped) frame at once: paused render time needs no offset.</summary>
    [Test]
    public void AClockThatStartsPausedRendersTheNewestFrame()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period });
        clock.OnPause();
        clock.OnPeriodChange(69, 30_000);
        clock.OnFrame(70, 1000);
        clock.Update(1000);
        var first = clock.RenderTime;
        clock.OnFrame(71, 1010);
        for (var now = 1016.0; now < 1300; now += 16)
        {
            clock.Update(now);
        }

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(70));
            Assert.That(clock.RenderTime, Is.EqualTo(71), "a step plays up to the newest frame and stops");
            Assert.That(clock.SubTickPhase(1000), Is.NaN, "no offset sample yet");
        });
    }

    /// <summary>
    /// A server stream with a hold, driven through the clock in the order the appliers drive it (pause, period, resume, frame), rendered at 60 Hz.
    /// </summary>
    private sealed class PausedRun
    {
        public const double PeriodMs = 50;

        /// <summary>
        /// The longest a tick may take to render after resume and still be "no hold": one period at the slowest rate the clock slews at (−5 %), plus one
        /// rendered frame, the resolution a 60 Hz loop observes a tick boundary at.
        /// </summary>
        public const double TickBoundMs = (PeriodMs / 0.95) + (1000.0 / 60);

        private const long PauseTick = 100;

        public double WorstPausedLead { get; private set; } = double.NegativeInfinity;
        public bool ReachedNewestWhilePaused { get; private set; }
        public double WorstPausedStepRate { get; private set; }
        public double WorstJumpTicks { get; private set; }
        public double LongestTickMs { get; private set; }
        public bool WentBackwards { get; private set; }
        public double FinalLagTicks { get; private set; }
        public double FinalDelayMs { get; private set; }

        // Frame arrivals: (tick, paused, periodMs or 0, recvMs, keepalive). Tick t < PauseTick starts at t × period; the server holds after PauseTick for
        // `holdMs`, steps `steps` ticks back to back mid-hold, then resumes.
        public static PausedRun Execute(double holdMs, int steps)
        {
            var arrivals = new List<(long Tick, bool Paused, double PeriodMs, double RecvMs, bool Keepalive)>();
            var seed = 1705.0;
            double Jitter()
            {
                seed = ((seed * 1103515245) + 12345) % 2147483648.0;
                return 20 + (seed / 2147483648.0 * 20);
            }

            var last = 0.0;
            void Arrive(long tick, bool paused, double periodMs, double sentMs, bool keepalive = false)
            {
                last = Math.Max(last, sentMs + Jitter());
                arrivals.Add((tick, paused, periodMs, last, keepalive));
            }

            for (long t = 0; t <= PauseTick; t++)
            {
                Arrive(t, false, 0, t * PeriodMs);
            }

            var pauseAt = PauseTick * PeriodMs;
            Arrive(PauseTick, true, 0, pauseAt + 1, keepalive: true);
            var tick = PauseTick;
            var previousStart = pauseAt;
            for (var i = 0; i < steps; i++)
            {
                var start = pauseAt + (holdMs / 2) + i;
                Arrive(++tick, true, start - previousStart, start);
                previousStart = start;
            }

            var resumeAt = pauseAt + PeriodMs + holdMs;
            Arrive(++tick, false, resumeAt - previousStart, resumeAt);
            Arrive(++tick, false, PeriodMs, resumeAt + PeriodMs);
            for (var t = tick + 1; t < tick + 200; t++)
            {
                Arrive(t, false, 0, resumeAt + ((t - tick + 1) * PeriodMs));
            }

            var run = new PausedRun();
            var clock = new Clock(new ClockOptions { TickPeriodMs = PeriodMs });
            var next = 0;
            var previous = double.NaN;
            var tickEnteredAt = double.NaN;
            var renderedTick = 0.0;
            var resumed = false;
            var previousNow = 0.0;
            for (var now = 0.0; now < last; now += 1000.0 / 60)
            {
                while (next < arrivals.Count && arrivals[next].RecvMs <= now)
                {
                    var a = arrivals[next++];
                    if (a.Paused)
                    {
                        clock.OnPause();
                    }

                    if (!a.Keepalive)
                    {
                        if (a.PeriodMs != 0)
                        {
                            clock.OnPeriodChange(a.Tick - 1, a.PeriodMs);
                        }

                        if (!a.Paused)
                        {
                            resumed |= clock.IsPaused;
                            clock.OnResume();
                        }

                        clock.OnFrame(a.Tick, a.RecvMs);
                    }
                }

                clock.Update(now);
                var render = clock.RenderTime;
                if (clock.IsPaused)
                {
                    run.WorstPausedLead = Math.Max(run.WorstPausedLead, render - clock.LatestTick);
                    run.ReachedNewestWhilePaused |= render == clock.LatestTick;
                    if (!double.IsNaN(previous) && render > previous)
                    {
                        run.WorstPausedStepRate = Math.Max(run.WorstPausedStepRate, (render - previous) * PeriodMs / (now - previousNow));
                    }
                }
                else if (resumed && !double.IsNaN(previous))
                {
                    run.WorstJumpTicks = Math.Max(run.WorstJumpTicks, render - previous);
                    run.WentBackwards |= render < previous;

                    // A hold is a tick that takes long to render — standing still, or crawling through a tick as long as the hold was. The tick render time
                    // stood on at resume counts from the resume.
                    if (double.IsNaN(tickEnteredAt) || Math.Floor(render) > renderedTick)
                    {
                        tickEnteredAt = double.IsNaN(tickEnteredAt) ? previousNow : now;
                        renderedTick = Math.Floor(render);
                    }

                    run.LongestTickMs = Math.Max(run.LongestTickMs, now - tickEnteredAt);
                }

                previous = render;
                previousNow = now;
            }

            run.FinalLagTicks = clock.LatestTick - clock.RenderTime;
            run.FinalDelayMs = clock.RenderDelayMs;
            return run;
        }
    }

    /// <summary>The clock runs once per rendered frame: after construction it must not allocate.</summary>
    [Test]
    public void TheClockAllocatesNothingPerFrame()
    {
        var clock = new Clock(new ClockOptions { TickPeriodMs = Period });
        for (var t = 0; t < 40; t++)
        {
            clock.OnFrame(t, SentAt(t) + 12);
            clock.Update(SentAt(t) + 12);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var t = 40; t < 240; t++)
        {
            clock.OnFrame(t, SentAt(t) + 12);
            clock.Update(SentAt(t) + 13);
        }

        clock.OnPeriodChange(240, 200);
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }
}
