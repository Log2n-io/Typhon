using Mmorpg.Netwk;

namespace Mmorpg.Motor.Ecs;

/// <summary>
/// One bounded FIFO of <see cref="MoveCmd"/> per session slot, and the agreed consume rule (SHARD README §3.2):
/// 1 input per tick in seq order; empty → repeat the last (counted); backlog &gt; 2 → 2 that tick; cap 8, oldest dropped (counted).
/// A session that has never sent an input is not stepped at all (rule 2 starts with its first input): the client cannot predict steps taken
/// before it spoke, so a repeat there would make every login start with a correction (mmo-clint, 2026-11-07).
/// </summary>
/// <remarks>
/// Owned by MOTOR (moved from SHARD, slice 1), pinned by <c>golden/input-rule.json</c>; TS twin <c>ts/src/inputqueue.ts</c>. Storage is outside the ECS, indexed by the
/// session's u16 slot: allocation-free, and a parallel system touches only the slot of the entity it owns.
/// </remarks>
public sealed class InputQueues
{
    public const int Capacity = 8;
    public const int CatchUpThreshold = 2;

    private readonly MoveCmd[] _buffer;
    private readonly byte[] _head;
    private readonly byte[] _count;
    private readonly MoveCmd[] _last;
    private readonly bool[] _started;

    public InputQueues(int maxSessions)
    {
        _buffer = new MoveCmd[maxSessions * Capacity];
        _head = new byte[maxSessions];
        _count = new byte[maxSessions];
        _last = new MoveCmd[maxSessions];
        _started = new bool[maxSessions];
    }

    /// <summary>Appends; at capacity the oldest is dropped. Returns true when something was dropped.</summary>
    public bool Push(int slot, in MoveCmd cmd)
    {
        var dropped = false;
        if (_count[slot] == Capacity)
        {
            _head[slot] = (byte)((_head[slot] + 1) % Capacity);
            _count[slot]--;
            dropped = true;
        }

        _started[slot] = true;
        _buffer[(slot * Capacity) + ((_head[slot] + _count[slot]) % Capacity)] = cmd;
        _count[slot]++;
        return dropped;
    }

    /// <summary>How many steps this tick: 0 before the first input ever, 2 when the backlog exceeds the threshold, else 1 (a repeat when empty).</summary>
    public int StepsThisTick(int slot) => !_started[slot] ? 0 : _count[slot] > CatchUpThreshold ? 2 : 1;

    /// <summary>Next input: the oldest queued, or the last one again when empty (<paramref name="repeated"/>).</summary>
    public MoveCmd Pop(int slot, out bool repeated)
    {
        if (_count[slot] == 0)
        {
            repeated = true;
            return _last[slot];
        }

        repeated = false;
        var cmd = _buffer[(slot * Capacity) + _head[slot]];
        _head[slot] = (byte)((_head[slot] + 1) % Capacity);
        _count[slot]--;
        _last[slot] = cmd;
        return cmd;
    }

    public int Depth(int slot) => _count[slot];

    /// <summary>Forgets a slot (session gone): a recycled slot starts empty and standing still.</summary>
    public void Reset(int slot)
    {
        _head[slot] = 0;
        _count[slot] = 0;
        _last[slot] = default;
        _started[slot] = false;
    }
}
