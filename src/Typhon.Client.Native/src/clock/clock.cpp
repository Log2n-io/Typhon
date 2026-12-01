#include "clock/clock.hpp"

#include <algorithm>
#include <cmath>
#include <limits>
#include <stdexcept>

namespace typhon::client {

namespace {

double Clamp(double value, double min, double max) { return value < min ? min : value > max ? max : value; }

// The largest local time accepted, about 31 700 years: far past any monotonic clock, and far inside what render ticks convert to exactly.
constexpr double MaxTimeMs = 1e15;

}  // namespace

Clock::Clock(const ClockOptions& options)
    : initialPeriodMs_(options.tickPeriodMs),
      initialDelayMs_(Clamp(options.initialDelayMs, options.minDelayMs, options.maxDelayMs)),
      minDelayMs_(options.minDelayMs),
      delayCeilingMs_(options.maxDelayMs),
      windowMs_(options.windowMs),
      maxRateAdjust_(options.maxRateAdjust),
      snapMs_(options.snapMs),
      maxExtrapolationMs_(options.maxExtrapolationMs),
      delayMs_(initialDelayMs_),
      pendingPeriodMs_(options.tickPeriodMs)
{
    if (!(options.tickPeriodMs > 0))
    {
        throw std::invalid_argument("tickPeriodMs must be positive");
    }
}

void Clock::OnFrame(std::int64_t tick, double recvMs)
{
    if (!(std::abs(recvMs) < MaxTimeMs))
    {
        throw std::invalid_argument("recvMs must be finite and within ±10^15 ms");
    }

    if (pieceCount_ == 0)
    {
        pieceTick_[0] = static_cast<double>(tick);
        pieceMs_[0] = 0;
        piecePeriod_[0] = pendingPeriodMs_;
        pieceCount_ = 1;
    }

    newestTick_ = std::max(newestTick_, tick);
    if (paused_)
    {
        // A held server's frame is late by the hold: never an offset sample.
        return;
    }

    PushSample(recvMs, recvMs - ServerMsOf(tick));
}

void Clock::OnResume()
{
    if (!paused_)
    {
        return;
    }

    paused_ = false;
    sampleStart_ = 0;
    sampleCount_ = 0;
}

void Clock::OnPeriodChange(std::int64_t tick, double periodMs)
{
    if (!(periodMs > 0) || !std::isfinite(periodMs))
    {
        throw std::invalid_argument("periodMs must be positive");
    }

    if (paused_)
    {
        // The wall length of a held or stepped tick, not a rate: a stepped tick plays at the running period, and the hold lands in the offset.
        return;
    }

    if (pieceCount_ == 0)
    {
        pendingPeriodMs_ = periodMs;
        return;
    }

    const double ms = ServerMsOf(tick);

    // Render time already past the change keeps its tick. Re-read through the new piece, the same instant is another tick, and a renderer shows the
    // difference as a step back (a slow-down) or forward: it happens when render time runs close to the newest frame, as it does after a resume.
    const double renderTicks = started_ && renderMs_ > ms ? TicksAt(renderMs_) : std::numeric_limits<double>::quiet_NaN();
    if (pieceCount_ == PeriodHistory)
    {
        std::copy(pieceTick_.begin() + 1, pieceTick_.end(), pieceTick_.begin());
        std::copy(pieceMs_.begin() + 1, pieceMs_.end(), pieceMs_.begin());
        std::copy(piecePeriod_.begin() + 1, piecePeriod_.end(), piecePeriod_.begin());
        pieceCount_--;
    }

    pieceTick_[pieceCount_] = static_cast<double>(tick);
    pieceMs_[pieceCount_] = ms;
    piecePeriod_[pieceCount_] = periodMs;
    pieceCount_++;
    if (!std::isnan(renderTicks))
    {
        renderMs_ = ms + (renderTicks - static_cast<double>(tick)) * periodMs;
    }
}

void Clock::Reset()
{
    newestTick_ = -1;
    started_ = false;
    paused_ = false;
    sampleCount_ = 0;
    sampleStart_ = 0;
    minOffsetMs_ = 0;
    delayMs_ = initialDelayMs_;
    pendingPeriodMs_ = initialPeriodMs_;
    pieceCount_ = 0;
    renderMs_ = 0;
    renderTick_ = 0;
    renderFrac_ = 0;
}

void Clock::Update(double nowMs)
{
    if (!(std::abs(nowMs) < MaxTimeMs))
    {
        throw std::invalid_argument("nowMs must be finite and within ±10^15 ms");
    }

    if (pieceCount_ == 0)
    {
        return;
    }

    if (paused_)
    {
        UpdatePaused(nowMs);
        return;
    }

    if (sampleCount_ == 0)
    {
        // Only between OnResume and the frame that follows it: render time stays, and the next update measures from here.
        lastUpdateMs_ = nowMs;
        return;
    }

    const double target = nowMs - minOffsetMs_ - delayMs_;
    if (!started_)
    {
        renderMs_ = target;
        started_ = true;
    }
    else
    {
        const double elapsed = std::max(0.0, nowMs - lastUpdateMs_);
        const double predicted = renderMs_ + elapsed;
        const double error = target - predicted;
        if (error >= snapMs_)
        {
            renderMs_ = target;
        }
        else if (error > -snapMs_)
        {
            const double correction = Clamp((error / TickPeriodMs()) * 0.5, -maxRateAdjust_, maxRateAdjust_);
            renderMs_ = predicted + elapsed * correction;
        }
        // Otherwise render time is far ahead of the target: hold.
    }

    lastUpdateMs_ = nowMs;
    const double limit = ServerMsOf(newestTick_) + maxExtrapolationMs_;
    renderMs_ = std::min(renderMs_, limit);
    ToTick(renderMs_);
}

// Paused: render time runs at local speed up to the newest frame and holds there - or jumps there from a snap away (a long Step). It never moves back: a
// pause that finds it past the newest frame (slow motion, a late frame) holds it where it is. The offset is the hold's, so the target is not used.
void Clock::UpdatePaused(double nowMs)
{
    const double limit = ServerMsOf(newestTick_);
    if (!started_)
    {
        renderMs_ = limit;
        started_ = true;
    }
    else
    {
        const double predicted = renderMs_ + std::max(0.0, nowMs - lastUpdateMs_);
        renderMs_ = std::max(renderMs_, limit - predicted >= snapMs_ ? limit : std::min(predicted, limit));
    }

    lastUpdateMs_ = nowMs;
    ToTick(renderMs_);
}

double Clock::ServerMsOf(std::int64_t tick) const
{
    int p = pieceCount_ - 1;
    while (p > 0 && static_cast<double>(tick) < pieceTick_[p])
    {
        p--;
    }

    return pieceMs_[p] + (static_cast<double>(tick) - pieceTick_[p]) * piecePeriod_[p];
}

int Clock::PieceAt(double ms) const
{
    int p = pieceCount_ - 1;
    while (p > 0 && ms < pieceMs_[p])
    {
        p--;
    }

    return p;
}

double Clock::SubTickPhase(double atMs, double oneWayDelayMs) const
{
    if (pieceCount_ == 0 || sampleCount_ == 0)
    {
        return std::numeric_limits<double>::quiet_NaN();
    }

    const double ms = atMs - minOffsetMs_ + oneWayDelayMs;
    const int p = PieceAt(ms);
    const double rel = (ms - pieceMs_[p]) / piecePeriod_[p];

    // `rel - floor(rel)` can land on exactly 1 for a `rel` a hair below an integer: the range is half-open.
    const double fraction = rel - std::floor(rel);
    return fraction < 1 ? fraction : 0;
}

double Clock::TicksAt(double ms) const
{
    const int p = PieceAt(ms);
    return pieceTick_[p] + (ms - pieceMs_[p]) / piecePeriod_[p];
}

void Clock::ToTick(double ms)
{
    const int p = PieceAt(ms);
    const double rel = (ms - pieceMs_[p]) / piecePeriod_[p];
    const double whole = std::floor(rel);
    renderTick_ = static_cast<std::int64_t>(pieceTick_[p] + whole);
    renderFrac_ = rel - whole;
}

void Clock::PushSample(double recvMs, double offset)
{
    const int index = (sampleStart_ + sampleCount_) % SampleCapacity;
    sampleRecvMs_[index] = recvMs;
    sampleOffset_[index] = offset;
    if (sampleCount_ < SampleCapacity)
    {
        sampleCount_++;
    }
    else
    {
        sampleStart_ = (sampleStart_ + 1) % SampleCapacity;
    }

    while (sampleCount_ > 1 && recvMs - sampleRecvMs_[sampleStart_] > windowMs_)
    {
        sampleStart_ = (sampleStart_ + 1) % SampleCapacity;
        sampleCount_--;
    }

    double min = std::numeric_limits<double>::infinity();
    for (int i = 0; i < sampleCount_; i++)
    {
        min = std::min(min, sampleOffset_[(sampleStart_ + i) % SampleCapacity]);
    }

    minOffsetMs_ = min;
    const int n = sampleCount_;
    if (n < MinSamplesForJitter)
    {
        return;
    }

    // Insertion sort of the jitter samples: n <= 128, no allocation.
    for (int i = 0; i < n; i++)
    {
        const double v = sampleOffset_[(sampleStart_ + i) % SampleCapacity] - min;
        int j = i;
        while (j > 0 && scratch_[j - 1] > v)
        {
            scratch_[j] = scratch_[j - 1];
            j--;
        }

        scratch_[j] = v;
    }

    // Nearest-rank 95th percentile.
    const double p95 = scratch_[static_cast<std::size_t>(std::ceil(n * 0.95)) - 1];
    delayMs_ = Clamp(TickPeriodMs() + p95, minDelayMs_, delayCeilingMs_);
}

}  // namespace typhon::client
