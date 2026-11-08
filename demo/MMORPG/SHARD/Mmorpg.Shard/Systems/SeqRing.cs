using Mmorpg.Motor.Ecs;

namespace Mmorpg.Shard.Systems;

/// <summary>
/// The command seqs queued in MOTOR's <see cref="InputQueues"/>, mirrored per session slot in the same FIFO order (push, drop-oldest at capacity, pop
/// on a non-repeated consume), so the shard knows the seq of the input each step consumed.
/// </summary>
/// <remarks>
/// Why it exists: the engine's SELF <c>lastSeq</c> is the highest seq <i>drained into a tick</i>, but the input rule queues inputs (rules 1–5), so
/// with a queue depth of 1 the state sent is one step behind <c>lastSeq</c> and prediction corrects at every change of motion (mmo-clint, 2026-11-08).
/// The owner field <c>AckSeq</c> carries the seq of the last STEPPED input instead. Same threading as InputQueues: a slot is touched only by the worker
/// that owns its entity.
/// </remarks>
public sealed class SeqRing(int maxSessions)
{
    private const int Capacity = InputQueues.Capacity;
    private readonly ushort[] _seqs = new ushort[maxSessions * Capacity];
    private readonly byte[] _head = new byte[maxSessions];
    private readonly byte[] _count = new byte[maxSessions];
    private readonly ushort[] _stepped = new ushort[maxSessions];

    /// <summary>Mirrors <see cref="InputQueues.Push"/>: appends, dropping the oldest at capacity.</summary>
    public void Push(int slot, ushort seq)
    {
        if (_count[slot] == Capacity)
        {
            _head[slot] = (byte)((_head[slot] + 1) % Capacity);
            _count[slot]--;
        }

        _seqs[(slot * Capacity) + ((_head[slot] + _count[slot]) % Capacity)] = seq;
        _count[slot]++;
    }

    /// <summary>Mirrors <see cref="InputQueues.Pop"/>: a non-repeated consume takes the oldest seq, which becomes the last stepped one.</summary>
    public void Consumed(int slot, bool repeated)
    {
        if (repeated || _count[slot] == 0)
        {
            return;
        }

        _stepped[slot] = _seqs[(slot * Capacity) + _head[slot]];
        _head[slot] = (byte)((_head[slot] + 1) % Capacity);
        _count[slot]--;
    }

    /// <summary>The seq of the last input actually stepped (0 = none yet).</summary>
    public ushort Stepped(int slot) => _stepped[slot];

    public void Reset(int slot)
    {
        _head[slot] = 0;
        _count[slot] = 0;
        _stepped[slot] = 0;
    }
}
