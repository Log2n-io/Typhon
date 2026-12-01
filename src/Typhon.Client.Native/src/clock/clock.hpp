#pragma once

#include <array>
#include <cstdint>

// Maps server ticks to local time and produces the render time motion is evaluated at — the TypeScript SDK's clock/clock.ts:
// - Server timeline: tick -> server milliseconds is piecewise linear, one piece per tick period (PERIOD); render time runs on it and
//   is converted to a tick through the piece it falls in.
// - Offset: each frame yields recvMs - serverMs(tick); the smallest over a window is the best estimate of the true offset.
// - Render delay: period + p95(offset - minOffset), clamped to [min, max].
// - Convergence: render time advances with local time, corrected by at most +/- maxRateAdjust; it jumps forward only past snapMs, and
//   never backward.
// - Output: RenderTick (an integer) plus RenderFrac in [0, 1).
// - Pause (17-tick-control § 6.5 f): a TICK flagged PAUSED says the server will not advance on its own (OnPause). While paused, render time runs at local
//   speed up to the newest frame and stops there - no extrapolation past it - and no frame is an offset sample (a held server's frames and PONGs are stale
//   by the hold); a PERIOD is the wall length of a held or stepped tick and does not enter the map, so a stepped tick plays at the running period. The
//   first frame without PAUSED calls OnResume, which flushes the offset window: the hold lands in the offset instead of the map, and render time leaves the
//   frozen tick at once, slowed by at most maxRateAdjust while the render delay refills - no jump, no hold.
namespace typhon::client {

struct ClockOptions {
    // The server's nominal tick period in milliseconds: the catalog's tick.periodUs / 1000 - not WELCOME.tickPeriodUs, which is the wall period at the
    // time of the handshake. TimeScale() is measured against it.
    double tickPeriodMs = 0;
    double initialDelayMs = 200;
    double minDelayMs = 150;
    double maxDelayMs = 300;
    double windowMs = 2000;
    double maxRateAdjust = 0.05;
    double snapMs = 1000;
    // How far render time may run past the newest frame before it holds: more than the 500 ms keepalive.
    double maxExtrapolationMs = 1000;
};

class Clock {
public:
    explicit Clock(const ClockOptions& options);

    std::int64_t RenderTick() const { return renderTick_; }
    double RenderFrac() const { return renderFrac_; }
    double MaxDelayMs() const { return delayCeilingMs_; }
    double RenderDelayMs() const { return delayMs_; }
    double TickPeriodMs() const { return pieceCount_ > 0 ? piecePeriod_[pieceCount_ - 1] : pendingPeriodMs_; }
    // Newest tick received, or -1.
    std::int64_t LatestTick() const { return newestTick_; }
    double OffsetMs() const { return minOffsetMs_; }
    // Whether the server said it will not advance on its own (PAUSED): render time stops at the newest frame.
    bool IsPaused() const { return paused_; }
    // The server's time scale as the tick period shows it: the period the clock was created with (the catalog's nominal one) over the current one. 0.25 is
    // slow motion, 4 fast forward, 0.5 an overload dilation x2. Not 0 while paused: IsPaused says that, and this is the rate the server ran at before the
    // hold. A scale changed during the hold shows on the second frame after resume: the resumed frame's PERIOD is the held span (no rate), the next one
    // carries the new period.
    double TimeScale() const { return initialPeriodMs_ / TickPeriodMs(); }

    // Records a frame for `tick`, received at local time `recvMs`, in arrival order. Throws std::invalid_argument for a time that is not
    // finite, here and in Update: one NaN would otherwise hold render time at NaN for good.
    void OnFrame(std::int64_t tick, double recvMs);

    // The server changed its tick period from `tick` on (the PERIOD flag).
    void OnPeriodChange(std::int64_t tick, double periodMs);

    // The server will not advance on its own after the current frame (PAUSED, on a frame or a keepalive): render time stops at the newest frame, frames stop
    // being offset samples, and PERIOD stops entering the map. Idempotent.
    void OnPause() { paused_ = true; }

    // The first frame without PAUSED after OnPause: the offset window is flushed, so the next frame re-anchors the server timeline and the hold is absorbed
    // by the offset. Call it before that frame's OnFrame. A no-op when not paused.
    void OnResume();

    // Forgets every frame, sample and period change (a reconnection), and a pause.
    void Reset();

    // Advances render time to local time `nowMs`. Call once per rendered frame.
    void Update(double nowMs);

    // How far into the server's tick the local instant `atMs` fell, as a fraction in [0, 1), or NaN before the first frame has anchored
    // the grid. `oneWayDelayMs` is the downlink delay to take off the anchor: half the PingScheduler's RTT is the usual estimate, 0 leaves
    // the bias in (loopback). The grid a client quantises an intent against (the .NET and TypeScript SDKs' SubTickPhase).
    double SubTickPhase(double atMs, double oneWayDelayMs = 0) const;

private:
    static constexpr int SampleCapacity = 128;
    static constexpr int MinSamplesForJitter = 4;
    static constexpr int PeriodHistory = 8;

    double ServerMsOf(std::int64_t tick) const;
    int PieceAt(double ms) const;
    double TicksAt(double ms) const;
    void UpdatePaused(double nowMs);
    void ToTick(double ms);
    void PushSample(double recvMs, double offset);

    std::int64_t renderTick_ = 0;
    double renderFrac_ = 0;

    double initialPeriodMs_;
    double initialDelayMs_;
    double minDelayMs_;
    double delayCeilingMs_;
    double windowMs_;
    double maxRateAdjust_;
    double snapMs_;
    double maxExtrapolationMs_;

    double delayMs_;
    double renderMs_ = 0;
    bool started_ = false;
    double lastUpdateMs_ = 0;
    std::int64_t newestTick_ = -1;

    std::array<double, PeriodHistory> pieceTick_{};
    std::array<double, PeriodHistory> pieceMs_{};
    std::array<double, PeriodHistory> piecePeriod_{};
    int pieceCount_ = 0;
    double pendingPeriodMs_;

    std::array<double, SampleCapacity> sampleRecvMs_{};
    std::array<double, SampleCapacity> sampleOffset_{};
    int sampleStart_ = 0;
    int sampleCount_ = 0;
    double minOffsetMs_ = 0;
    bool paused_ = false;
    std::array<double, SampleCapacity> scratch_{};
};

}  // namespace typhon::client
