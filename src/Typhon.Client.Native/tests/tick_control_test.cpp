// Tick control on the client (17-tick-control § 6.2, § 6.5 f): the PAUSED clock and the keepalive rule - case for case the .NET SDK's ClockTests and
// FrameApplierTests, and the TypeScript SDK's tick-control.test.ts.

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <limits>
#include <vector>

#include "apply/frame_applier.hpp"
#include "clock/clock.hpp"
#include "commands/command_queue.hpp"
#include "wire/realm_frame.hpp"
#include "wire/tick_reader.hpp"
#include "golden_support.hpp"
#include "test_framework.hpp"
#include "wire/constants.hpp"
#include "wire/writer.hpp"

using namespace typhon::client;
using namespace typhon::test;

namespace {

constexpr double Period = 100;
double SentAt(std::int64_t tick) { return 5000 + static_cast<double>(tick) * Period; }
double RenderTime(const Clock& clock) { return static_cast<double>(clock.RenderTick()) + clock.RenderFrac(); }

constexpr double RunPeriod = 50;
// One period at the slowest rate the clock slews at (-5 %), plus one rendered frame at 60 Hz.
constexpr double TickBoundMs = RunPeriod / 0.95 + 1000.0 / 60;

struct Arrival {
    std::int64_t tick;
    bool paused;
    double periodMs;
    double recvMs;
    bool keepalive;
};

struct PausedRun {
    double worstPausedLead = -std::numeric_limits<double>::infinity();
    bool reachedNewestWhilePaused = false;
    double worstPausedStepRate = 0;
    double worstJumpTicks = 0;
    double longestTickMs = 0;
    bool wentBackwards = false;
    double finalLagTicks = 0;
    double finalDelayMs = 0;
};

// A server stream with a hold, driven through the clock in the order the appliers drive it (pause, period, resume, frame), rendered at 60 Hz.
PausedRun RunPaused(double holdMs, int steps)
{
    constexpr std::int64_t pauseTick = 100;
    std::vector<Arrival> arrivals;
    double seed = 1705;
    const auto jitter = [&seed]
    {
        seed = std::fmod(seed * 1103515245 + 12345, 2147483648.0);
        return 20 + seed / 2147483648.0 * 20;
    };
    double last = 0;
    const auto arrive = [&](std::int64_t tick, bool paused, double periodMs, double sentMs, bool keepalive = false)
    {
        last = std::max(last, sentMs + jitter());
        arrivals.push_back({tick, paused, periodMs, last, keepalive});
    };

    for (std::int64_t t = 0; t <= pauseTick; t++)
    {
        arrive(t, false, 0, static_cast<double>(t) * RunPeriod);
    }

    const double pauseAt = static_cast<double>(pauseTick) * RunPeriod;
    arrive(pauseTick, true, 0, pauseAt + 1, true);
    std::int64_t tick = pauseTick;
    double previousStart = pauseAt;
    for (int i = 0; i < steps; i++)
    {
        const double start = pauseAt + holdMs / 2 + i;
        arrive(++tick, true, start - previousStart, start);
        previousStart = start;
    }

    const double resumeAt = pauseAt + RunPeriod + holdMs;
    arrive(++tick, false, resumeAt - previousStart, resumeAt);
    arrive(++tick, false, RunPeriod, resumeAt + RunPeriod);
    for (std::int64_t t = tick + 1; t < tick + 200; t++)
    {
        arrive(t, false, 0, resumeAt + static_cast<double>(t - tick + 1) * RunPeriod);
    }

    PausedRun run;
    ClockOptions options;
    options.tickPeriodMs = RunPeriod;
    Clock clock(options);
    std::size_t next = 0;
    double previous = std::numeric_limits<double>::quiet_NaN();
    double previousNow = 0;
    double tickEnteredAt = std::numeric_limits<double>::quiet_NaN();
    double renderedTick = 0;
    bool resumed = false;
    for (double now = 0; now < last; now += 1000.0 / 60)
    {
        while (next < arrivals.size() && arrivals[next].recvMs <= now)
        {
            const Arrival& a = arrivals[next++];
            if (a.paused)
            {
                clock.OnPause();
            }

            if (!a.keepalive)
            {
                if (a.periodMs != 0)
                {
                    clock.OnPeriodChange(a.tick - 1, a.periodMs);
                }

                if (!a.paused)
                {
                    resumed = resumed || clock.IsPaused();
                    clock.OnResume();
                }

                clock.OnFrame(a.tick, a.recvMs);
            }
        }

        clock.Update(now);
        const double render = RenderTime(clock);
        if (clock.IsPaused())
        {
            run.worstPausedLead = std::max(run.worstPausedLead, render - static_cast<double>(clock.LatestTick()));
            run.reachedNewestWhilePaused = run.reachedNewestWhilePaused || render == static_cast<double>(clock.LatestTick());
            if (!std::isnan(previous) && render > previous)
            {
                run.worstPausedStepRate = std::max(run.worstPausedStepRate, (render - previous) * RunPeriod / (now - previousNow));
            }
        }
        else if (resumed && !std::isnan(previous))
        {
            run.worstJumpTicks = std::max(run.worstJumpTicks, render - previous);
            run.wentBackwards = run.wentBackwards || render < previous;
            if (std::isnan(tickEnteredAt) || std::floor(render) > renderedTick)
            {
                tickEnteredAt = std::isnan(tickEnteredAt) ? previousNow : now;
                renderedTick = std::floor(render);
            }

            run.longestTickMs = std::max(run.longestTickMs, now - tickEnteredAt);
        }

        previous = render;
        previousNow = now;
    }

    run.finalLagTicks = static_cast<double>(clock.LatestTick()) - RenderTime(clock);
    run.finalDelayMs = clock.RenderDelayMs();
    return run;
}

std::vector<std::uint8_t> Header(std::uint32_t tick, std::uint8_t flags, std::uint32_t periodUs = 0)
{
    WireWriter w;
    w.U8(MessageType::Tick);
    w.U32(tick);
    w.U8(periodUs != 0 ? (flags | TickFlags::Period) : flags);
    if (periodUs != 0)
    {
        w.U32(periodUs);
    }

    return {w.Written().begin(), w.Written().end()};
}

// A frame that is not header-only: one empty SOURCES block, which applies nothing.
std::vector<std::uint8_t> Frame(std::uint32_t tick, std::uint8_t flags, std::uint32_t periodUs = 0)
{
    std::vector<std::uint8_t> bytes = Header(tick, flags, periodUs);
    bytes.push_back(BlockType::Sources);
    bytes.push_back(1);
    bytes.push_back(0);
    return bytes;
}

ClockOptions FiftyMs()
{
    ClockOptions options;
    options.tickPeriodMs = 50;
    return options;
}

}  // namespace

// AC 2.6: under PAUSED render time never passes the newest frame; on resume it neither jumps nor holds by more than a period - a hold shorter than the
// render delay, one the slew alone would take seconds over, one past the snap, a long one.
TEST(TickControl_RenderTimeStopsAtTheNewestFrameWhilePausedAndResumesWithoutAJumpOrAHold)
{
    for (const double holdMs : {100.0, 800.0, 1500.0, 10000.0})
    {
        const PausedRun run = RunPaused(holdMs, 0);
        CHECK_MSG(run.worstPausedLead <= 0, holdMs << " ms: render time passed the newest frame while paused");
        CHECK_MSG(run.reachedNewestWhilePaused || holdMs < 300, holdMs << " ms: the held tick is shown");
        CHECK_MSG(run.worstJumpTicks < 1, holdMs << " ms: a jump of " << run.worstJumpTicks << " ticks after resume");
        CHECK_MSG(run.longestTickMs <= TickBoundMs, holdMs << " ms: a tick took " << run.longestTickMs << " ms after resume");
        CHECK_MSG(!run.wentBackwards, holdMs << " ms: render time ran backwards");
        CHECK_MSG(run.finalLagTicks >= 1 && run.finalLagTicks <= run.finalDelayMs / RunPeriod + 1, holdMs << " ms: the render delay refilled");
    }
}

TEST(TickControl_SteppedFramesPlayUpToTheNewestAndStopOrSnapToIt)
{
    for (const int steps : {1, 5, 40})
    {
        const PausedRun run = RunPaused(2000, steps);
        CHECK_MSG(run.worstPausedLead <= 0, steps << " steps: render time passed the newest frame while paused");
        CHECK_MSG(run.reachedNewestWhilePaused, steps << " steps: render time reaches the stepped tick");
        CHECK_MSG(run.worstPausedStepRate <= 1 + 1e-9 || run.worstPausedStepRate >= steps, steps << " steps: played at the running period, or snapped");
        CHECK_MSG(run.worstJumpTicks < 1, steps << " steps: a jump after resume");
        CHECK_MSG(run.longestTickMs <= TickBoundMs, steps << " steps: a hold after resume");
        CHECK_MSG(!run.wentBackwards, steps << " steps: render time ran backwards");
    }
}

TEST(TickControl_PausedFramesAreNoSamplesAndResumeFlushesTheWindow)
{
    ClockOptions options;
    options.tickPeriodMs = Period;
    Clock clock(options);
    for (int t = 0; t < 10; t++)
    {
        clock.OnFrame(t, SentAt(t) + 40);
    }

    clock.OnFrame(10, SentAt(10) + 10);
    clock.OnPause();
    const double heldDelay = clock.RenderDelayMs();
    CHECK_EQ(clock.OffsetMs(), 5010.0);
    clock.OnPeriodChange(10, 4000);
    clock.OnFrame(11, SentAt(10) + 4000);
    CHECK_EQ(clock.OffsetMs(), 5010.0);
    CHECK_EQ(clock.RenderDelayMs(), heldDelay);
    CHECK_EQ(clock.TickPeriodMs(), Period);
    CHECK_EQ(clock.LatestTick(), 11);
    clock.OnResume();
    clock.OnFrame(12, SentAt(10) + 9000);
    CHECK(!clock.IsPaused());
    CHECK_EQ(clock.OffsetMs(), SentAt(10) + 9000 - 12 * Period);
    CHECK_EQ(clock.RenderDelayMs(), heldDelay);
}

TEST(TickControl_TimeScaleIsTheNominalOverTheCurrentPeriodAndResetForgetsAPause)
{
    Clock clock(FiftyMs());
    CHECK_EQ(clock.TimeScale(), 1.0);
    clock.OnFrame(0, 0);
    clock.OnPeriodChange(0, 200);
    CHECK_EQ(clock.TimeScale(), 0.25);
    clock.OnPeriodChange(10, 12.5);
    CHECK_EQ(clock.TimeScale(), 4.0);
    clock.OnPause();
    clock.OnPeriodChange(20, 10000);
    CHECK(clock.IsPaused());
    CHECK_EQ(clock.TimeScale(), 4.0);
    clock.Reset();
    CHECK(!clock.IsPaused());
    CHECK_EQ(clock.TimeScale(), 1.0);
}

TEST(TickControl_AClockThatStartsPausedRendersTheNewestFrame)
{
    ClockOptions options;
    options.tickPeriodMs = Period;
    Clock clock(options);
    clock.OnPause();
    clock.OnPeriodChange(69, 30000);
    clock.OnFrame(70, 1000);
    clock.Update(1000);
    CHECK_EQ(RenderTime(clock), 70.0);
    clock.OnFrame(71, 1010);
    for (double now = 1016; now < 1300; now += 16)
    {
        clock.Update(now);
    }

    CHECK_EQ(RenderTime(clock), 71.0);
    CHECK(std::isnan(clock.SubTickPhase(1000)));
}

TEST(TickControl_APeriodChangeBehindRenderTimeKeepsItsTick)
{
    for (const double newPeriodMs : {400.0, 25.0})
    {
        ClockOptions options;
        options.tickPeriodMs = Period;
        options.minDelayMs = 150;
        options.maxDelayMs = 150;
        options.initialDelayMs = 150;
        Clock clock(options);
        for (int t = 0; t < 20; t++)
        {
            clock.OnFrame(t, SentAt(t));
        }

        clock.Update(SentAt(19));
        const double before = RenderTime(clock);
        clock.OnPeriodChange(17, newPeriodMs);
        clock.Update(SentAt(19));
        CHECK_MSG(std::abs(before - 17.5) < 1e-9, newPeriodMs << ": " << before);
        CHECK_MSG(std::abs(RenderTime(clock) - before) < 1e-9, newPeriodMs << ": " << RenderTime(clock));
    }
}

TEST(TickControl_AHeaderOnlyTickThatDoesNotAdvanceIsAKeepalive)
{
    Clock clock(FiftyMs());
    FrameApplierOptions options;
    options.clock = &clock;
    FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
    applier.Apply(Frame(1, TickFlags::Reset), 1000.0);
    applier.Apply(Frame(2, 0), 1050.0);
    const double offset = clock.OffsetMs();
    applier.Apply(Header(2, 0), 1600.0);
    applier.Apply(Header(1, TickFlags::ViewComplete), 2100.0);
    applier.Apply(Header(2, 0, 999000), 2600.0);
    CHECK_EQ(applier.Tick(), 2);
    CHECK_EQ(applier.World().frames, 2u);
    CHECK_EQ(applier.World().anomalies, 0u);
    CHECK_EQ(clock.LatestTick(), 2);
    CHECK_EQ(clock.OffsetMs(), offset);
    CHECK_EQ(clock.TickPeriodMs(), 50.0);
    CHECK_EQ(applier.Keepalives(), 3u);

    // A header-only TICK that advances is an empty frame.
    applier.Apply(Header(3, 0, 100000), 2700.0);
    CHECK_EQ(applier.Tick(), 3);
    CHECK_EQ(applier.World().frames, 3u);
    CHECK_EQ(clock.LatestTick(), 3);
    CHECK_EQ(clock.TickPeriodMs(), 100.0);
}

TEST(TickControl_AKeepaliveBeforeTheFirstFrameIsIgnoredButItsPausedIsKept)
{
    Clock clock(FiftyMs());
    FrameApplierOptions options;
    options.clock = &clock;
    FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
    applier.Apply(Header(70, TickFlags::Paused), 1000.0);
    CHECK_EQ(applier.Tick(), -1);
    CHECK_EQ(applier.World().frames, 0u);
    CHECK_EQ(clock.LatestTick(), -1);
    CHECK(applier.Paused());
    CHECK(clock.IsPaused());
    CHECK_EQ(applier.Keepalives(), 1u);

    applier.Apply(Header(70, TickFlags::Reset | TickFlags::Paused), 1100.0);
    CHECK_EQ(applier.Tick(), 70);
    CHECK_EQ(applier.World().frames, 1u);
    CHECK(applier.Paused());
    CHECK_EQ(clock.LatestTick(), 70);
}

TEST(TickControl_PausedHoldsTheClockAndTheResumedFrameReleasesIt)
{
    Clock clock(FiftyMs());
    FrameApplierOptions options;
    options.clock = &clock;
    FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
    for (std::uint32_t t = 1; t <= 10; t++)
    {
        applier.Apply(Frame(t, t == 1 ? TickFlags::Reset : 0), 1000.0 + t * 50.0);
    }

    applier.Apply(Header(10, TickFlags::Paused), 1510.0);
    CHECK(applier.Paused());
    CHECK(clock.IsPaused());
    CHECK_EQ(applier.World().frames, 10u);

    // A flag-clear keepalive does not resume: the resumed frame does.
    applier.Apply(Header(10, 0), 1520.0);
    CHECK(applier.Paused());

    applier.Apply(Frame(11, 0, 10050000), 11550.0);
    CHECK(!applier.Paused());
    CHECK(!clock.IsPaused());
    CHECK_EQ(clock.TickPeriodMs(), 50.0);
    CHECK_EQ(clock.OffsetMs(), 11550.0 - 10 * 50.0);
    CHECK_EQ(clock.TimeScale(), 1.0);
}

TEST(TickControl_ASteppedFrameAppliesButIsNoClockSample)
{
    Clock clock(FiftyMs());
    FrameApplierOptions options;
    options.clock = &clock;
    FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
    applier.Apply(Frame(1, TickFlags::Reset), 1000.0);
    applier.Apply(Header(1, TickFlags::Paused), 1010.0);
    const double offset = clock.OffsetMs();
    applier.Apply(Frame(2, TickFlags::Paused, 3000000), 4000.0);
    CHECK_EQ(applier.Tick(), 2);
    CHECK(applier.Paused());
    CHECK_EQ(applier.World().anomalies, 0u);
    CHECK_EQ(clock.LatestTick(), 2);
    CHECK_EQ(clock.OffsetMs(), offset);
    CHECK_EQ(clock.TickPeriodMs(), 50.0);
}

// A held server's lastSeq is frozen while the client keeps sending, and u16 serial comparison breaks at 2^15 outstanding: the queue refuses its 2^14 + 1-th
// unsettled command locally (CommandUnsettled, no seq spent; TYPHON_RATE_LIMITED through the C ABI) until Settle moves - here across the seq wrap.
TEST(TickControl_TheUnsettledWindowIsBoundedAndSettleMovesIt)
{
    const auto plan = PlanOf("catalog-kitchen-sink");
    CommandQueue queue(plan, [] { return 0.0; }, 0, 60000);
    const MessagePlan& steer = *plan->CommandByName("Steer");
    const double min[3] = {-8192, -8192, 0};
    const double max[3] = {8192, 8192, 256};
    const RealmFrame frame(0, 0, 0, 0, 24, 256.0, false, min, max);
    const double one = 1;
    const double half = 0.5;
    const NamedValue values[] = {{"heading", FieldValue::OfNumbers({&half, 1})},
                                 {"boost", FieldValue::OfNumbers({&one, 1})},
                                 {"speed", FieldValue::OfNumbers({&half, 1})},
                                 {"stance", FieldValue::OfNumbers({&one, 1})},
                                 {"note", FieldValue::OfText("go")}};
    const std::function<void(std::span<const std::uint8_t>)> send = [](std::span<const std::uint8_t>) {};
    // Fed once (nothing settled yet): the window is on.
    queue.Settle(59999);
    std::int32_t last = -1;
    for (std::uint32_t i = 0; i < MaxUnsettledCommands; i++)
    {
        last = queue.Enqueue(steer, values);
        if (i % 1000 == 999)
        {
            queue.Flush(1, send, &frame);
        }
    }

    CHECK_EQ(last, static_cast<std::int32_t>((60000 + MaxUnsettledCommands - 1) & 0xFFFF));
    CHECK_EQ(queue.UnsettledCount(), MaxUnsettledCommands);
    CHECK_EQ(queue.Enqueue(steer, values), CommandUnsettled);

    // Ahead of the newest taken, or behind the settled one: ignored.
    queue.Settle((static_cast<std::uint32_t>(last) + 10) & 0xFFFF);
    queue.Settle(59000);
    CHECK_EQ(queue.UnsettledCount(), MaxUnsettledCommands);

    queue.Settle((60000 + 5999) & 0xFFFF);
    CHECK_EQ(queue.UnsettledCount(), MaxUnsettledCommands - 6000);
    CHECK_EQ(queue.Enqueue(steer, values), static_cast<std::int32_t>((last + 1) & 0xFFFF));

    // A session that ended: the window starts empty.
    queue.Clear();
    CHECK_EQ(queue.UnsettledCount(), 0u);
}

// acks-paused-run: the .NET golden of a hold's refused WhileHeld(Reject) commands acknowledged as one run across the seq wrap, (65530, PAUSED) then
// (3, PAUSED_THROUGH): the decoder's call log equals the reference, and the applier keeps both records, in order.
TEST(GoldenAcksPausedRun_DecodesToTheReferenceLogAndAppliesAsTwoRecords)
{
    const Value vector = GoldenJson("acks-paused-run");
    const auto plan = PlanOf(vector.Find("catalog")->AsString());
    TickReader reader(plan);
    RecordingSink sink;
    reader.Read(GoldenBin("acks-paused-run"), sink);
    CheckLog(sink.log, *vector.Find("log"), "acks-paused-run");

    FrameApplier applier(plan);
    applier.Apply(GoldenBin("acks-paused-run"));
    const auto acks = applier.Acks();
    CHECK_EQ(acks.size(), 2u);
    CHECK_EQ(static_cast<int>(acks[0].seq), 65530);
    CHECK_EQ(static_cast<int>(acks[0].reason), static_cast<int>(AckReason::Paused));
    CHECK_EQ(static_cast<int>(acks[1].seq), 3);
    CHECK_EQ(static_cast<int>(acks[1].reason), static_cast<int>(AckReason::PausedThrough));
}

// The run beside an ordinary record in one ACKS block, which the golden does not carry: each record stays its own, in wire order.
TEST(TickControl_AnAcksPausedRunReadsAsTwoRecordsInOrder)
{
    CHECK_EQ(static_cast<int>(AckReason::Paused), 6);
    CHECK_EQ(static_cast<int>(AckReason::PausedThrough), 7);
    const std::vector<std::uint8_t> message = {0x02, 0x05, 0x00, 0x00, 0x00, 0x02,  // TICK 5, RESET
                                               0x07, 0x0A, 0x03,                    // ACKS, 10 bytes, 3 records
                                               0xFA, 0xFF, 0x06,                    // 65 530 PAUSED
                                               0x03, 0x00, 0x07,                    // 3 PAUSED_THROUGH
                                               0x05, 0x00, 0x01};                   // 5 RATE_LIMITED
    FrameApplier applier(PlanOf("catalog-kitchen-sink"));
    applier.Apply(message);
    const auto acks = applier.Acks();
    CHECK_EQ(acks.size(), 3u);
    CHECK_EQ(static_cast<int>(acks[0].seq), 65530);
    CHECK_EQ(static_cast<int>(acks[0].reason), static_cast<int>(AckReason::Paused));
    CHECK_EQ(static_cast<int>(acks[1].seq), 3);
    CHECK_EQ(static_cast<int>(acks[1].reason), static_cast<int>(AckReason::PausedThrough));
    CHECK_EQ(static_cast<int>(acks[2].seq), 5);
    CHECK_EQ(static_cast<int>(acks[2].reason), static_cast<int>(AckReason::RateLimited));
}

// Review 2: a queue nobody feeds never locks - the window is opt-in by Settle (the Client enforces it from every session's start).
TEST(TickControl_AQueueNobodyFeedsNeverLocks)
{
    const auto plan = PlanOf("catalog-kitchen-sink");
    CommandQueue queue(plan, [] { return 0.0; });
    const MessagePlan& steer = *plan->CommandByName("Steer");
    const double min[3] = {-8192, -8192, 0};
    const double max[3] = {8192, 8192, 256};
    const RealmFrame frame(0, 0, 0, 0, 24, 256.0, false, min, max);
    const double one = 1;
    const NamedValue values[] = {{"heading", FieldValue::OfNumbers({&one, 1})},
                                 {"boost", FieldValue::OfNumbers({&one, 1})},
                                 {"speed", FieldValue::OfNumbers({&one, 1})},
                                 {"stance", FieldValue::OfNumbers({&one, 1})},
                                 {"note", FieldValue::OfText("go")}};
    const std::function<void(std::span<const std::uint8_t>)> send = [](std::span<const std::uint8_t>) {};
    int refused = 0;
    for (int i = 0; i < 20000; i++)
    {
        refused += queue.Enqueue(steer, values) < 0 ? 1 : 0;
        if (i % 1000 == 999)
        {
            queue.Flush(1, send, &frame);
        }
    }

    CHECK_EQ(refused, 0);
    CHECK_EQ(queue.UnsettledCount(), 20000u);
    queue.EnforceWindow();
    CHECK_EQ(queue.Enqueue(steer, values), CommandUnsettled);
}

// Review 2: Apply says whether a frame applied, and a keepalive clears the previous frame's per-frame state; BeginSession makes a header-only TICK before
// the new session's RESET a keepalive whatever its tick.
TEST(TickControl_AKeepaliveReturnsFalseClearsTheFramesListsAndBeginSessionRestartsTheRule)
{
    FrameApplier applier(PlanOf("catalog-kitchen-sink"));
    CHECK(applier.Apply(Frame(1, TickFlags::Reset)));
    std::vector<std::uint8_t> withAcks = Header(2, 0);
    for (const std::uint8_t b : {BlockType::Acks, std::uint8_t{4}, std::uint8_t{1}, std::uint8_t{7}, std::uint8_t{0}, AckReason::Rejected,  //
                                 BlockType::Self, std::uint8_t{5}, std::uint8_t{0}, std::uint8_t{0}, std::uint8_t{9}, std::uint8_t{0}, std::uint8_t{0}})
    {
        withAcks.push_back(b);
    }

    CHECK(applier.Apply(withAcks));
    CHECK_EQ(applier.Acks().size(), 1u);
    CHECK(applier.Self().received);

    CHECK(!applier.Apply(Header(2, 0)));
    CHECK_EQ(applier.Acks().size(), 0u);
    CHECK(!applier.Self().received);
    CHECK_EQ(applier.Self().lastSeq, 9u);

    applier.BeginSession();
    CHECK(!applier.Apply(Header(80, TickFlags::Paused)));
    CHECK(applier.Apply(Header(80, TickFlags::Reset)));
    CHECK(applier.Apply(Header(81, 0)));
    CHECK_EQ(applier.Tick(), 81);
    CHECK(!applier.Paused());
    CHECK_EQ(applier.Keepalives(), 2u);
}

// AC 2.6 as amended: a pause that finds render time past the newest frame (slow motion x0.1, whose 500 ms period outlasts the 300 ms delay ceiling) holds
// it where it is.
TEST(TickControl_APauseThatFindsRenderTimePastTheNewestFrameHoldsIt)
{
    Clock clock(FiftyMs());
    double now = 0;
    std::int64_t tick = 100;
    clock.OnFrame(tick, 0);
    clock.OnPeriodChange(tick, 500);
    double recv = 0;
    for (int i = 0; i < 40; i++)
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

    const double before = RenderTime(clock);
    clock.OnPause();
    double worstBack = 0;
    double previous = before;
    for (int k = 0; k < 120; k++)
    {
        now += 16.67;
        clock.Update(now);
        worstBack = std::max(worstBack, previous - RenderTime(clock));
        previous = RenderTime(clock);
    }

    CHECK(before > static_cast<double>(clock.LatestTick()));
    CHECK_EQ(worstBack, 0.0);
    CHECK_EQ(RenderTime(clock), before);
}

TEST(TickControl_AScaleChangedDuringAHoldShowsOnTheSecondFrameAfterResume)
{
    Clock clock(FiftyMs());
    FrameApplierOptions options;
    options.clock = &clock;
    FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
    for (std::uint32_t t = 1; t <= 10; t++)
    {
        applier.Apply(Frame(t, t == 1 ? TickFlags::Reset : 0), t * 50.0);
    }

    applier.Apply(Header(10, TickFlags::Paused), 520.0);
    applier.Apply(Frame(11, 0, 3050000), 3550.0);
    CHECK(!clock.IsPaused());
    CHECK_EQ(clock.TimeScale(), 1.0);
    applier.Apply(Frame(12, 0, 200000), 3750.0);
    CHECK_EQ(clock.TimeScale(), 0.25);
}

TEST(TickControl_APeriodOnTheFirstFrameAfterResetSetsTheClocksPeriod)
{
    Clock clock(FiftyMs());
    FrameApplierOptions options;
    options.clock = &clock;
    FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
    applier.Apply(Frame(500, TickFlags::Reset, 200000), 1000.0);
    CHECK_EQ(clock.TickPeriodMs(), 200.0);
    CHECK_EQ(clock.TimeScale(), 0.25);
    applier.Apply(Frame(501, 0), 1200.0);
    CHECK_EQ(clock.OffsetMs(), 1000.0);
    applier.Apply(Frame(3, TickFlags::Reset, 100000), 5000.0);
    CHECK_EQ(clock.TickPeriodMs(), 100.0);
    CHECK_EQ(clock.TimeScale(), 0.5);
    CHECK_EQ(clock.LatestTick(), 3);
}

// Review 3 (a): under x0.25, a PAUSED keepalive, then the resume as a RESET carrying the held span as PERIOD, then a plain frame re-announcing the running
// period: the clock ends at the running period, the held span never entering the map.
TEST(TickControl_AResumingResetWithTheHeldSpanThenAReannouncedPeriodEndsAtTheRunningPeriod)
{
    Clock clock(FiftyMs());
    FrameApplierOptions options;
    options.clock = &clock;
    FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
    applier.Apply(Frame(1, TickFlags::Reset, 200000), 1000.0);
    for (std::uint32_t t = 2; t <= 10; t++)
    {
        applier.Apply(Frame(t, 0), 1000.0 + (t - 1) * 200.0);
    }

    applier.Apply(Header(10, TickFlags::Paused), 2810.0);
    applier.Apply(Frame(11, TickFlags::Reset, 5200000), 8000.0);
    CHECK(!clock.IsPaused());
    CHECK_EQ(clock.TickPeriodMs(), 200.0);
    applier.Apply(Frame(12, 0, 200000), 8200.0);
    CHECK_EQ(clock.TickPeriodMs(), 200.0);
    CHECK_EQ(clock.TimeScale(), 0.25);
    CHECK_EQ(clock.OffsetMs(), 8000.0 - 10 * 200.0);
}

// Review 3 (b): a reconnect on a kept clock - the old session ran x0.25, the new session's first RESET carries PERIOD = nominal. Whether its tick is lower
// (a restarted server) or higher, BeginSession (the Client calls it on every WELCOME) resets the clock and it maps the new session at nominal.
TEST(TickControl_AReconnectOnAKeptClockMapsTheNewSessionAtItsFirstPeriod)
{
    for (const std::uint32_t firstTick : {5u, 1200u})
    {
        Clock clock(FiftyMs());
        FrameApplierOptions options;
        options.clock = &clock;
        FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
        applier.Apply(Frame(1000, TickFlags::Reset, 200000), 1000.0);
        for (std::uint32_t t = 1001; t <= 1010; t++)
        {
            applier.Apply(Frame(t, 0), 1000.0 + (t - 1000) * 200.0);
        }

        applier.BeginSession();
        applier.Apply(Frame(firstTick, TickFlags::Reset, 50000), 9000.0);
        applier.Apply(Frame(firstTick + 1, 0), 9050.0);
        CHECK_MSG(clock.TickPeriodMs() == 50.0, firstTick);
        CHECK_MSG(clock.TimeScale() == 1.0, firstTick);
        CHECK_MSG(clock.LatestTick() == static_cast<std::int64_t>(firstTick) + 1, firstTick);
        CHECK_MSG(clock.OffsetMs() == 9000.0, firstTick << ": a fresh anchor");
    }
}

// Review 3 (c): a stepped frame carrying PAUSED|PERIOD (its wall length), the resume (the held span as PERIOD), then the running period re-announced.
TEST(TickControl_APausedPeriodThenTheResumeThenAReannouncedPeriodEndsAtTheRunningPeriod)
{
    Clock clock(FiftyMs());
    FrameApplierOptions options;
    options.clock = &clock;
    FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
    applier.Apply(Frame(1, TickFlags::Reset, 100000), 1000.0);
    for (std::uint32_t t = 2; t <= 10; t++)
    {
        applier.Apply(Frame(t, 0), 1000.0 + (t - 1) * 100.0);
    }

    applier.Apply(Frame(11, TickFlags::Paused, 2000000), 3900.0);
    CHECK(clock.IsPaused());
    CHECK_EQ(clock.TickPeriodMs(), 100.0);
    applier.Apply(Frame(12, 0, 4000000), 7900.0);
    applier.Apply(Frame(13, 0, 100000), 8000.0);
    CHECK(!clock.IsPaused());
    CHECK_EQ(clock.TickPeriodMs(), 100.0);
    CHECK_EQ(clock.TimeScale(), 0.5);
}

// acks-rate-limited-run: the .NET golden of an overflowed ring acknowledged as one run across the seq wrap, (65520, RATE_LIMITED) then
// (17, RATE_LIMITED_THROUGH): the decoder's call log equals the reference, and the applier keeps both records, in order.
TEST(GoldenAcksRateLimitedRun_DecodesToTheReferenceLogAndAppliesAsTwoRecords)
{
    const Value vector = GoldenJson("acks-rate-limited-run");
    const auto plan = PlanOf(vector.Find("catalog")->AsString());
    TickReader reader(plan);
    RecordingSink sink;
    reader.Read(GoldenBin("acks-rate-limited-run"), sink);
    CheckLog(sink.log, *vector.Find("log"), "acks-rate-limited-run");

    FrameApplier applier(plan);
    applier.Apply(GoldenBin("acks-rate-limited-run"));
    const auto acks = applier.Acks();
    CHECK_EQ(acks.size(), 2u);
    CHECK_EQ(static_cast<int>(acks[0].seq), 65520);
    CHECK_EQ(static_cast<int>(acks[0].reason), static_cast<int>(AckReason::RateLimited));
    CHECK_EQ(static_cast<int>(acks[1].seq), 17);
    CHECK_EQ(static_cast<int>(acks[1].reason), static_cast<int>(AckReason::RateLimitedThrough));
}

// A RATE_LIMITED run across the seq wrap, (65534, 1) ... (2, 8), holding a per-seq rejection and a PAUSED run inside it, which the golden does not carry:
// the decoder keeps every record in wire order for the reader to apply the precedence (per-seq, then PAUSED, then RATE_LIMITED).
TEST(TickControl_ARateLimitedRunAcrossTheWrapDecodesInWireOrder)
{
    CHECK_EQ(static_cast<int>(AckReason::RateLimitedThrough), 8);
    const std::vector<std::uint8_t> message = {0x02, 0x05, 0x00, 0x00, 0x00, 0x00,  // TICK 5
                                               0x07, 0x10, 0x05,                    // ACKS, 16 bytes, 5 records
                                               0xFE, 0xFF, 0x01,                    // 65 534 RATE_LIMITED
                                               0xFF, 0xFF, 0x02,                    // 65 535 REJECTED
                                               0x00, 0x00, 0x06,                    // 0 PAUSED
                                               0x01, 0x00, 0x07,                    // 1 PAUSED_THROUGH
                                               0x02, 0x00, 0x08};                   // 2 RATE_LIMITED_THROUGH
    FrameApplier applier(PlanOf("catalog-kitchen-sink"));
    applier.Apply(message);
    const auto acks = applier.Acks();
    const std::uint32_t seqs[] = {65534, 65535, 0, 1, 2};
    const std::uint8_t reasons[] = {AckReason::RateLimited, AckReason::Rejected, AckReason::Paused, AckReason::PausedThrough, AckReason::RateLimitedThrough};
    CHECK_EQ(acks.size(), 5u);
    for (std::size_t i = 0; i < acks.size() && i < 5; i++)
    {
        CHECK_MSG(acks[i].seq == seqs[i], "record " << i);
        CHECK_MSG(acks[i].reason == reasons[i], "record " << i);
    }
}

// Review 4: a reconnect while held - WELCOME + a PAUSED keepalive and no frame until a step or resume. The kept clock is not reset at BeginSession, so render
// time stays frozen at the old newest tick; the session's first frame maps it fresh.
TEST(TickControl_AReconnectWhileHeldKeepsTheFrozenRenderUntilTheFirstFrame)
{
    Clock clock(FiftyMs());
    FrameApplierOptions options;
    options.clock = &clock;
    FrameApplier applier(PlanOf("catalog-kitchen-sink"), options);
    for (std::uint32_t t = 1; t <= 40; t++)
    {
        applier.Apply(Frame(t, t == 1 ? TickFlags::Reset : 0), t * 50.0);
    }

    applier.Apply(Header(40, TickFlags::Paused), 2010.0);
    for (double now = 2010; now < 3000; now += 16)
    {
        clock.Update(now);
    }

    CHECK_EQ(clock.RenderTick(), 40);
    applier.BeginSession();
    applier.Apply(Header(40, TickFlags::Paused), 5000.0);
    for (double now = 5000; now < 6000; now += 16)
    {
        clock.Update(now);
    }

    CHECK_EQ(clock.RenderTick(), 40);
    CHECK_EQ(clock.LatestTick(), 40);
    CHECK(clock.IsPaused());
    applier.Apply(Frame(41, TickFlags::Reset | TickFlags::Paused, 50000), 7000.0);
    clock.Update(7000);
    CHECK_EQ(clock.LatestTick(), 41);
    CHECK_EQ(clock.RenderTick(), 41);
    CHECK(std::isnan(clock.SubTickPhase(7000)));
}
