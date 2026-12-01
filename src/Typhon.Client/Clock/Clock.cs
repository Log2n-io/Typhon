using System;
using Typhon.Protocol;

namespace Typhon.Client;

/// <summary>How a <see cref="Clock"/> is tuned. Every value has the default the TypeScript SDK's <c>ClockOptions</c> applies (05-sdks § 1).</summary>
/// <remarks>Settable rather than <c>init</c>, so a Unity script (C# 9, no init-only setters) can set it (#1034). Read when the clock is constructed.</remarks>
public sealed class ClockOptions
{
    /// <summary>
    /// The server's nominal tick period in milliseconds: the catalog's <c>tick.periodUs</c> / 1000 — not <c>WELCOME.tickPeriodUs</c>, which is the wall
    /// period at the time of the handshake. Required, and must be positive; <see cref="Clock.TimeScale"/> is measured against it.
    /// </summary>
    public double TickPeriodMs { get; set; }

    /// <summary>The render delay applied before enough frames have arrived to measure jitter, clamped into the bounds below.</summary>
    public double InitialDelayMs { get; set; } = 200;

    /// <summary>The smallest adaptive render delay.</summary>
    public double MinDelayMs { get; set; } = 150;

    /// <summary>The largest adaptive render delay; a store's segment ring must span it.</summary>
    public double MaxDelayMs { get; set; } = 300;

    /// <summary>The window over which the offset and the jitter are measured, in milliseconds.</summary>
    public double WindowMs { get; set; } = 2000;

    /// <summary>The largest speed-up or slow-down applied to converge on the target time; 0.05 is ±5 %.</summary>
    public double MaxRateAdjust { get; set; } = 0.05;

    /// <summary>An error at least this large jumps render time forward, or holds it when it is that far ahead.</summary>
    public double SnapMs { get; set; } = 1000;

    /// <summary>
    /// How far render time may run past the newest frame before it holds. The default is longer than the 500 ms keepalive interval, so a quiet view whose
    /// entities all move on long straight segments never stutters.
    /// </summary>
    public double MaxExtrapolationMs { get; set; } = 1000;
}

/// <summary>
/// Maps server ticks to local time and produces the render time motion is evaluated at (05-sdks § 1).
/// </summary>
/// <remarks>
/// <para>
/// <b>Server timeline.</b> Tick → server milliseconds is piecewise linear: one piece per tick period, since the server stretches ticks under overload and says
/// so (the <c>PERIOD</c> flag). Render time runs on that timeline, in milliseconds, and is converted to a tick only at the end, through the piece it falls in —
/// so time before a period change keeps the old period and time after it the new one.
/// </para>
/// <para>
/// <b>Offset.</b> Each frame yields <c>offset = recvMs − serverMs(tick)</c>. The smallest offset over a window belongs to the least-delayed frame and is the
/// best estimate of the true offset; delay only ever adds.
/// </para>
/// <para>
/// <b>Render delay.</b> <c>period + p95(offset − minOffset)</c>, clamped into <see cref="ClockOptions.MinDelayMs"/>…<see cref="ClockOptions.MaxDelayMs"/>: one
/// tick plus the jitter, so the next segment has almost always arrived before render time reaches its <c>t0</c>.
/// </para>
/// <para>
/// <b>Convergence.</b> Render time advances with local time, corrected by at most ±<see cref="ClockOptions.MaxRateAdjust"/> toward <c>serverNow − delay</c>. It
/// jumps forward only past <see cref="ClockOptions.SnapMs"/>, and never jumps backward: when it is that far ahead (the first frame after a stall looks late) it
/// holds until the target catches up.
/// </para>
/// <para>
/// <b>Output.</b> <see cref="RenderTick"/> (an integer) plus <see cref="RenderFrac"/> in [0, 1): motion evaluation subtracts integer ticks first (see
/// <see cref="MotionEvaluator"/>). The milliseconds are <see cref="double"/> and stay sub-microsecond exact for centuries.
/// </para>
/// <para>
/// <b>Pause (17-tick-control § 6.5 f).</b> A <c>TICK</c> flagged <c>PAUSED</c> says the server will not advance on its own: <see cref="OnPause"/>. While
/// paused, render time runs at local speed up to the newest frame and stops there — no extrapolation past it — and no frame is an offset sample (a held
/// server's frames and <c>PONG</c>s are stale by the hold); a <c>PERIOD</c> is the wall length of a held or stepped tick and does not enter the map, so a
/// stepped tick plays at the running period. The first frame without <c>PAUSED</c> calls <see cref="OnResume"/>, which flushes the offset window: the
/// hold then lands in the offset instead of the map, and render time leaves the frozen tick at once, slowed by at most
/// <see cref="ClockOptions.MaxRateAdjust"/> while the render delay refills — no jump, no hold.
/// </para>
/// <para>
/// A port of the TypeScript SDK's <c>clock/clock.ts</c>, arithmetic for arithmetic, so both SDKs land on the same render tick from the same frame arrivals.
/// Nothing here allocates after construction.
/// </para>
/// </remarks>
public sealed class Clock
{
    private const int SampleCapacity = 128;
    private const int MinSamplesForJitter = 4;
    private const int PeriodHistory = 8;

    private readonly double _initialPeriodMs;
    private readonly double _initialDelayMs;
    private readonly double _minDelayMs;
    private readonly double _delayCeilingMs;
    private readonly double _windowMs;
    private readonly double _maxRateAdjust;
    private readonly double _snapMs;
    private readonly double _maxExtrapolationMs;

    // Pieces of the tick → server-time map, oldest first, in [0, _pieceCount).
    private readonly double[] _pieceTick = new double[PeriodHistory];
    private readonly double[] _pieceMs = new double[PeriodHistory];
    private readonly double[] _piecePeriod = new double[PeriodHistory];

    private readonly double[] _sampleRecvMs = new double[SampleCapacity];
    private readonly double[] _sampleOffset = new double[SampleCapacity];
    private readonly double[] _scratch = new double[SampleCapacity];

    private double _delayMs;
    private double _renderMs;
    private bool _started;
    private double _lastUpdateMs;
    private long _newestTick = -1;
    private int _pieceCount;
    private double _pendingPeriodMs;
    private int _sampleStart;
    private int _sampleCount;
    private double _minOffsetMs;
    private bool _paused;

    /// <summary>Creates a clock.</summary>
    /// <param name="options">The tuning; only <see cref="ClockOptions.TickPeriodMs"/> has no default.</param>
    /// <exception cref="ArgumentOutOfRangeException">The tick period is not positive.</exception>
    public Clock(ClockOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!(options.TickPeriodMs > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.TickPeriodMs, "the tick period must be positive");
        }

        _initialPeriodMs = options.TickPeriodMs;
        _pendingPeriodMs = options.TickPeriodMs;
        _minDelayMs = options.MinDelayMs;
        _delayCeilingMs = options.MaxDelayMs;
        _initialDelayMs = Clamp(options.InitialDelayMs, _minDelayMs, _delayCeilingMs);
        _delayMs = _initialDelayMs;
        _windowMs = options.WindowMs;
        _maxRateAdjust = options.MaxRateAdjust;
        _snapMs = options.SnapMs;
        _maxExtrapolationMs = options.MaxExtrapolationMs;
    }

    /// <summary>Render time's integer tick, what <see cref="MotionEvaluator"/> takes.</summary>
    public long RenderTick { get; private set; }

    /// <summary>The fraction of a tick past <see cref="RenderTick"/>, in [0, 1).</summary>
    public double RenderFrac { get; private set; }

    /// <summary>The largest render delay this clock applies, in milliseconds: a store's segment ring must span it.</summary>
    public double MaxDelayMs => _delayCeilingMs;

    /// <summary>The current render delay in milliseconds.</summary>
    public double RenderDelayMs => _delayMs;

    /// <summary>The current tick period in milliseconds — the newest piece's, which <c>PERIOD</c> changes.</summary>
    public double TickPeriodMs => _pieceCount > 0 ? _piecePeriod[_pieceCount - 1] : _pendingPeriodMs;

    /// <summary>The newest tick received, or −1.</summary>
    public long LatestTick => _newestTick;

    /// <summary>Whether the server said it will not advance on its own (<c>PAUSED</c>): render time stops at the newest frame.</summary>
    public bool IsPaused => _paused;

    /// <summary>
    /// The server's time scale as the tick period shows it: the period the clock was created with (<see cref="ClockOptions.TickPeriodMs"/>, the catalog's
    /// nominal one) over the current one. 0.25 is slow motion, 4 fast forward, 0.5 an overload dilation ×2. Not 0 while paused: <see cref="IsPaused"/> says
    /// that, and this is the rate the server ran at before the hold. A scale changed during the hold shows on the second frame after resume: the resumed
    /// frame's <c>PERIOD</c> is the held span, which is no rate, and the next one carries the new period.
    /// </summary>
    public double TimeScale => _initialPeriodMs / TickPeriodMs;

    /// <summary>The estimated offset between local time and the server timeline, in milliseconds: the smallest over the window.</summary>
    public double OffsetMs => _minOffsetMs;

    /// <summary>Render time as a single value, for display only: evaluation takes <see cref="RenderTick"/> and <see cref="RenderFrac"/>.</summary>
    public double RenderTime => RenderTick + RenderFrac;

    /// <summary>
    /// How far into the server's tick a local instant fell, as a fraction of the tick period in <c>[0, 1)</c>.
    /// </summary>
    /// <param name="atMs">The instant, on the same monotonic clock <see cref="Update"/> is driven with.</param>
    /// <param name="oneWayDelayMs">
    /// The estimated downlink delay to take off the grid's anchor — see the remarks. Half the RTT is the usual estimate; 0 leaves the bias in, which is
    /// what loopback wants.
    /// </param>
    /// <returns>The fraction, or <see cref="double.NaN"/> before the first frame has anchored the grid.</returns>
    /// <remarks>
    /// <para>
    /// <b>This is the grid a client has to quantise an INTENT against, and the reason is that the server's own integration is quantised.</b> A tick
    /// advances an entity by one whole period's worth of whatever intent it held at the boundary, so a client that changes velocity on a key event and a
    /// server that changes it on a boundary integrate for different DURATIONS — the stop position differs by <c>v x (startPhase - stopPhase)</c>, up to a
    /// full tick's travel in either direction. Sending the phase with the intent lets the server split the boundary tick between the old velocity and the
    /// new one, after which both sides have integrated the same duration exactly.
    /// </para>
    /// <para>
    /// <b>The anchor carries the downlink delay, which is why the estimate is a parameter.</b> <see cref="OffsetMs"/> is the smallest
    /// <c>recvMs - serverMs(tick)</c> over the window — the local instant a tick's frame ARRIVED, not the instant the boundary happened, so the grid read
    /// here sits one downlink behind the server's. Uncorrected, the phase is short by <c>delay / period</c>, which on loopback is nothing and at 30 ms on a
    /// 100 ms tick is a third of a step. The caller owns the estimate because the SDK does not know whether the ping is being measured.
    /// </para>
    /// </remarks>
    public double SubTickPhase(double atMs, double oneWayDelayMs = 0)
    {
        if (_pieceCount == 0 || _sampleCount == 0)
        {
            return double.NaN;
        }

        var ms = atMs - _minOffsetMs + oneWayDelayMs;
        var p = PieceAt(ms);
        var rel = (ms - _pieceMs[p]) / _piecePeriod[p];

        // `rel - floor(rel)` can land on exactly 1: a `rel` a hair below an integer from below — −1e-17 floors to −1, and 1 − 1e-17 has no double
        // neighbour short of 1. The range this promises is half-open, and a caller quantising it to a byte would send "a whole tick" where it means
        // "none of it".
        var fraction = rel - Math.Floor(rel);
        return fraction < 1 ? fraction : 0;
    }

    /// <summary>Records a frame. Frames must be passed in arrival order.</summary>
    /// <param name="tick">The frame's tick.</param>
    /// <param name="recvMs">The local time it was received at, in milliseconds.</param>
    public void OnFrame(long tick, double recvMs)
    {
        if (_pieceCount == 0)
        {
            _pieceTick[0] = tick;
            _pieceMs[0] = 0;
            _piecePeriod[0] = _pendingPeriodMs;
            _pieceCount = 1;
        }

        if (tick > _newestTick)
        {
            _newestTick = tick;
        }

        if (_paused)
        {
            // A held server's frame is late by the hold: never an offset sample.
            return;
        }

        PushSample(recvMs, recvMs - ServerMsOf(tick));
    }

    /// <summary>
    /// Feeds one <c>TICK</c>'s header in the order a <see cref="FrameApplier"/> does — a restarted server's <c>RESET</c>, then the pause, the period, the
    /// resume and the arrival — for an application that drives its clock from the frames it captured (on its render thread, say) rather than through the
    /// applier's <c>clock</c>.
    /// </summary>
    /// <param name="tick">The frame's tick (<see cref="WorldStore.Tick"/>).</param>
    /// <param name="flags">Its flags (<see cref="WorldStore.Flags"/>).</param>
    /// <param name="periodUs">Its <c>PERIOD</c> in microseconds, or 0 (<see cref="WorldStore.PeriodUs"/>).</param>
    /// <param name="recvMs">Its local receive time, or <see cref="double.NaN"/> to record no arrival.</param>
    /// <param name="keepalive">
    /// Whether it was a keepalive (<see cref="FrameApplier.Apply(ReadOnlySpan{byte}, double)"/> returned <see langword="false"/>): only its <c>PAUSED</c>
    /// counts, and it never resumes.
    /// </param>
    public void OnTick(long tick, TickFlags flags, uint periodUs, double recvMs, bool keepalive = false)
    {
        var paused = (flags & TickFlags.Paused) != 0;
        if (keepalive)
        {
            if (paused)
            {
                OnPause();
            }

            return;
        }

        // A RESET frame going back in time is a restarted server: the timeline and render time belong to the old one, and would otherwise hold render time
        // at the old tick until the new one caught up.
        if ((flags & TickFlags.Reset) != 0 && tick < _newestTick)
        {
            Reset();
        }

        // A PAUSED frame pauses before its PERIOD and its arrival are read: a held or stepped tick's period is a wall length, and its arrival is stale.
        if (paused)
        {
            OnPause();
        }

        if (periodUs != 0)
        {
            // PERIOD in frame N + 1 is the duration of [N, N + 1] (03 § 3); ignored while paused, so the hold's length on the resumed frame too.
            OnPeriodChange(tick - 1, periodUs / 1000.0);
        }

        if (!paused)
        {
            // The first frame after a hold: the offset window is flushed before this frame's arrival re-anchors it.
            OnResume();
        }

        if (!double.IsNaN(recvMs))
        {
            OnFrame(tick, recvMs);
        }
    }

    /// <summary>
    /// The server will not advance on its own after the current frame (<c>PAUSED</c>, on a frame or a keepalive): render time stops at the newest frame,
    /// frames stop being offset samples, and <c>PERIOD</c> stops entering the map. Idempotent.
    /// </summary>
    public void OnPause() => _paused = true;

    /// <summary>
    /// The first frame without <c>PAUSED</c> after <see cref="OnPause"/>: the offset window is flushed, so the next frame re-anchors the server timeline
    /// and the hold is absorbed by the offset. Call it before that frame's <see cref="OnFrame"/>. A no-op when not paused.
    /// </summary>
    public void OnResume()
    {
        if (!_paused)
        {
            return;
        }

        _paused = false;
        _sampleStart = 0;
        _sampleCount = 0;
    }

    /// <summary>The server changed its tick period from <paramref name="tick"/> on (the <c>PERIOD</c> flag).</summary>
    /// <param name="tick">The first tick of the new period.</param>
    /// <param name="periodMs">The new period in milliseconds.</param>
    /// <exception cref="ArgumentOutOfRangeException">The period is not positive.</exception>
    public void OnPeriodChange(long tick, double periodMs)
    {
        if (!(periodMs > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(periodMs), periodMs, "the tick period must be positive");
        }

        if (_paused)
        {
            // The wall length of a held or stepped tick, not a rate: a stepped tick plays at the running period, and the hold lands in the offset.
            return;
        }

        if (_pieceCount == 0)
        {
            _pendingPeriodMs = periodMs;
            return;
        }

        var ms = ServerMsOf(tick);

        // Render time already past the change keeps its tick. Re-read through the new piece, the same instant is another tick, and a renderer shows the
        // difference as a step back (a slow-down) or forward: it happens when render time runs close to the newest frame, as it does after a resume.
        var renderTicks = _started && _renderMs > ms ? TicksAt(_renderMs) : double.NaN;
        if (_pieceCount == PeriodHistory)
        {
            _pieceTick.AsSpan(1).CopyTo(_pieceTick);
            _pieceMs.AsSpan(1).CopyTo(_pieceMs);
            _piecePeriod.AsSpan(1).CopyTo(_piecePeriod);
            _pieceCount--;
        }

        _pieceTick[_pieceCount] = tick;
        _pieceMs[_pieceCount] = ms;
        _piecePeriod[_pieceCount] = periodMs;
        _pieceCount++;
        if (!double.IsNaN(renderTicks))
        {
            _renderMs = ms + ((renderTicks - tick) * periodMs);
        }
    }

    /// <summary>Forgets every frame, sample and period change (a reconnection): the next frame re-anchors and the next update snaps.</summary>
    public void Reset()
    {
        _newestTick = -1;
        _started = false;
        _paused = false;
        _sampleCount = 0;
        _sampleStart = 0;
        _minOffsetMs = 0;
        _delayMs = _initialDelayMs;
        _pendingPeriodMs = _initialPeriodMs;
        _pieceCount = 0;
        _renderMs = 0;
        RenderTick = 0;
        RenderFrac = 0;
    }

    /// <summary>Advances render time to local time <paramref name="nowMs"/>. Call once per rendered frame.</summary>
    /// <param name="nowMs">Local time in milliseconds.</param>
    public void Update(double nowMs)
    {
        if (_pieceCount == 0)
        {
            return;
        }

        if (_paused)
        {
            UpdatePaused(nowMs);
            return;
        }

        if (_sampleCount == 0)
        {
            // Only between OnResume and the frame that follows it: render time stays, and the next update measures from here.
            _lastUpdateMs = nowMs;
            return;
        }

        var target = nowMs - _minOffsetMs - _delayMs;
        if (!_started)
        {
            _renderMs = target;
            _started = true;
        }
        else
        {
            var elapsed = Math.Max(0, nowMs - _lastUpdateMs);
            var predicted = _renderMs + elapsed;
            var error = target - predicted;
            if (error >= _snapMs)
            {
                _renderMs = target;
            }
            else if (error > -_snapMs)
            {
                var correction = Clamp(error / TickPeriodMs * 0.5, -_maxRateAdjust, _maxRateAdjust);
                _renderMs = predicted + (elapsed * correction);
            }

            // Otherwise render time is far ahead of the target: hold.
        }

        _lastUpdateMs = nowMs;
        var limit = ServerMsOf(_newestTick) + _maxExtrapolationMs;
        if (_renderMs > limit)
        {
            _renderMs = limit;
        }

        ToTick(_renderMs);
    }

    // Paused: render time runs at local speed up to the newest frame and holds there — or jumps there from a snap away (a long Step). It never moves back:
    // a pause that finds it past the newest frame (slow motion, a late frame) holds it where it is. The offset is the hold's, so the target is not used.
    private void UpdatePaused(double nowMs)
    {
        var limit = ServerMsOf(_newestTick);
        if (!_started)
        {
            _renderMs = limit;
            _started = true;
        }
        else
        {
            var predicted = _renderMs + Math.Max(0, nowMs - _lastUpdateMs);
            _renderMs = Math.Max(_renderMs, limit - predicted >= _snapMs ? limit : Math.Min(predicted, limit));
        }

        _lastUpdateMs = nowMs;
        ToTick(_renderMs);
    }

    private static double Clamp(double value, double min, double max) => value < min ? min : value > max ? max : value;

    private double ServerMsOf(long tick)
    {
        var p = _pieceCount - 1;
        while (p > 0 && tick < _pieceTick[p])
        {
            p--;
        }

        return _pieceMs[p] + ((tick - _pieceTick[p]) * _piecePeriod[p]);
    }

    /// <summary>
    /// The piece of the tick → server-time map that <paramref name="ms"/> falls in.
    /// </summary>
    /// <param name="ms">A server-timeline instant.</param>
    /// <returns>The piece index.</returns>
    /// <remarks><b>Requires a non-empty map</b> — it returns −1 for an empty one. Both callers test <c>_pieceCount</c> first, and a third has to.</remarks>
    private int PieceAt(double ms)
    {
        var p = _pieceCount - 1;
        while (p > 0 && ms < _pieceMs[p])
        {
            p--;
        }

        return p;
    }

    private double TicksAt(double ms)
    {
        var p = PieceAt(ms);
        return _pieceTick[p] + ((ms - _pieceMs[p]) / _piecePeriod[p]);
    }

    private void ToTick(double ms)
    {
        var p = PieceAt(ms);
        var rel = (ms - _pieceMs[p]) / _piecePeriod[p];
        var whole = Math.Floor(rel);
        RenderTick = (long)(_pieceTick[p] + whole);
        RenderFrac = rel - whole;
    }

    private void PushSample(double recvMs, double offset)
    {
        var index = (_sampleStart + _sampleCount) % SampleCapacity;
        _sampleRecvMs[index] = recvMs;
        _sampleOffset[index] = offset;
        if (_sampleCount < SampleCapacity)
        {
            _sampleCount++;
        }
        else
        {
            _sampleStart = (_sampleStart + 1) % SampleCapacity;
        }

        while (_sampleCount > 1 && recvMs - _sampleRecvMs[_sampleStart] > _windowMs)
        {
            _sampleStart = (_sampleStart + 1) % SampleCapacity;
            _sampleCount--;
        }

        var min = double.PositiveInfinity;
        for (var i = 0; i < _sampleCount; i++)
        {
            var o = _sampleOffset[(_sampleStart + i) % SampleCapacity];
            if (o < min)
            {
                min = o;
            }
        }

        _minOffsetMs = min;
        var n = _sampleCount;
        if (n < MinSamplesForJitter)
        {
            return;
        }

        // Insertion sort of the jitter samples into the scratch buffer: n ≤ 128, no allocation.
        var s = _scratch;
        for (var i = 0; i < n; i++)
        {
            var v = _sampleOffset[(_sampleStart + i) % SampleCapacity] - min;
            var j = i;
            while (j > 0 && s[j - 1] > v)
            {
                s[j] = s[j - 1];
                j--;
            }

            s[j] = v;
        }

        // Nearest-rank 95th percentile.
        var p95 = s[(int)Math.Ceiling(n * 0.95) - 1];
        _delayMs = Clamp(TickPeriodMs + p95, _minDelayMs, _delayCeilingMs);
    }
}
