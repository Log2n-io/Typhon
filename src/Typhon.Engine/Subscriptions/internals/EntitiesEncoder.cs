using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using Typhon.Protocol;

namespace Typhon.Engine.Internals;

/// <summary>
/// One archetype's encoding constants, resolved once at <c>Start</c>: its wire index, the offsets a record is copied from, and the section walk that
/// recovers a stored body's real length.
/// </summary>
/// <remarks>
/// <para>
/// <b>Its reason for existing is the wire index.</b> A plan's position in <c>SubscriptionsRuntime.Plans</c> is declaration order; the index an
/// <c>ENTITIES</c> block carries is the CANONICAL one the catalog assigns (03 § 4). Resolving that per frame would be a lookup by name on the per-session
/// path; resolving it here makes it a field read.
/// </para>
/// <para>
/// <b>The group offsets are S1's, not a second opinion.</b> A stored state body is the concatenation of every group's body, each zero-padded to its
/// section's <c>MaxBodyBytes</c> — so group <c>g</c> begins at the sum of the earlier sections' bounds, which is exactly what
/// <c>ProjectionPass</c> computes when it writes them. The one number that is NOT stored is each body's real length, because a <c>varu</c> spends fewer
/// bytes than it reserves; <see cref="BodyLength"/> recovers it by walking the section's fields, which costs nothing at all for a section whose codecs are
/// all fixed-width (<see cref="SectionWalk.FixedBytes"/> ≥ 0) and a continuation-bit scan otherwise.
/// </para>
/// </remarks>
internal sealed unsafe class ArchetypeEncodePlan
{
    /// <summary>
    /// How one stored section body is measured: a fixed byte count when every field has one, or the per-field widths to walk when a <c>varu</c> is present.
    /// </summary>
    internal readonly struct SectionWalk
    {
        /// <summary>The body's length in bytes when it is the same for every value, or <c>-1</c> when a field is variable-length.</summary>
        public int FixedBytes { get; init; }

        /// <summary>Bytes of the section's leading bit pack (W12).</summary>
        public int PackBytes { get; init; }

        /// <summary>
        /// One entry per byte-aligned field, in wire order: the field's fixed width, or <c>0</c> for a variable-length codec that has to be scanned.
        /// </summary>
        public int[] FieldBytes { get; init; }

        /// <summary>Where the section's body begins inside the stored region it shares with its siblings.</summary>
        public int Offset { get; init; }

        /// <summary>The section's widest body on the wire.</summary>
        public int MaxBytes { get; init; }

        /// <summary>
        /// Whether the section is stored out of line (13 § 6): its region holds a <c>u32</c> arena handle and a <c>u32</c> length rather than the body, and
        /// the body is copied from <see cref="ArchetypeEncodePlan.Arena"/> — its length is stored, so nothing is walked.
        /// </summary>
        public bool Wide { get; init; }
    }

    /// <summary>The archetype's canonical wire index — what an <c>ENTITIES</c> block's first <c>varu</c> carries.</summary>
    public int WireIndex { get; init; }

    /// <summary>The block layout the records are copied out of.</summary>
    /// <remarks>
    /// The offsets a record's copy needs are kept beside it as plain fields: the layout is a twenty-field struct, and reading one of its properties through
    /// this one copied all of it — enough that <see cref="Hot"/> was not inlined, and every record of every frame paid a call and the copy.
    /// </remarks>
    public ReplicationBlockLayout Layout
    {
        get => _layout;
        init
        {
            _layout = value;
            _hotOffset = value.HotOffset;
            _hotStride = value.HotStride;
            _coldOffset = value.ColdOffset;
            _coldStride = value.ColdStride;
            _ownerOffset = value.OwnerOffset;
            _ownerStride = value.OwnerEntrySize;
            PackedStateOffset = value.PackedStateOffsetInHotEntry;
            SegmentOffset = value.SegmentOffsetInHotEntry;
            SegmentBytes = value.SegmentBytes;
            _enterBodyOffset = value.EnterBodyOffsetInColdEntry;
        }
    }

    private readonly ReplicationBlockLayout _layout;
    private readonly int _hotOffset;
    private readonly int _hotStride;
    private readonly int _coldOffset;
    private readonly int _coldStride;
    private readonly int _ownerOffset;
    private readonly int _ownerStride;
    private readonly int _enterBodyOffset;

    /// <summary>The packed state's offset in a hot entry: <see cref="ReplicationBlockLayout.PackedStateOffsetInHotEntry"/>.</summary>
    public int PackedStateOffset { get; private init; }

    /// <summary>The motion segment's offset in a hot entry: <see cref="ReplicationBlockLayout.SegmentOffsetInHotEntry"/>.</summary>
    public int SegmentOffset { get; private init; }

    /// <summary>The motion segment's length: <see cref="ReplicationBlockLayout.SegmentBytes"/>.</summary>
    public int SegmentBytes { get; private init; }

    /// <summary>For a ground-clamped mover (#1616), the axis a grounded segment omits on the wire; -1 for every other archetype.</summary>
    public int GroundUpAxis { get; init; } = -1;

    /// <summary>Bytes of one velocity axis in a segment; 0 without a velocity.</summary>
    public int SegmentVelocityAxisBytes { get; init; }

    /// <summary>
    /// Writes one stored segment as the wire carries it: whole, except a ground mover's grounded segment (#1616), whose up axis of <c>p0</c> and of the
    /// velocity the hot entry keeps and the wire omits — the client derives the height from its terrain.
    /// </summary>
    /// <param name="w">The writer.</param>
    /// <param name="segment">The stored segment: the grounded byte first, for a ground mover.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteSegment(ref WireWriter w, byte* segment)
    {
        if (GroundUpAxis < 0 || segment[0] == 0)
        {
            w.WriteBytes(new ReadOnlySpan<byte>(segment, SegmentBytes));
            return;
        }

        w.WriteU8(1);
        var axis = PositionAxisBytes;
        var at = segment + 1;
        for (var a = 0; a < 3; a++)
        {
            if (a != GroundUpAxis)
            {
                w.WriteBytes(new ReadOnlySpan<byte>(at + (a * axis), axis));
            }
        }

        at += 3 * axis;
        var vel = SegmentVelocityAxisBytes;
        for (var a = 0; a < 3 && vel > 0; a++)
        {
            if (a != GroundUpAxis)
            {
                w.WriteBytes(new ReadOnlySpan<byte>(at + (a * vel), vel));
            }
        }

        // t0 (tickLo) and the epoch, unchanged.
        w.WriteBytes(new ReadOnlySpan<byte>(at + (3 * vel), 3));
    }

    /// <summary>The offset in a hot entry of motion head <paramref name="head"/>'s segment (#1615): the base segment's for 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SegmentOffsetFor(int head) => head == 0 ? SegmentOffset : _layout.SegmentOffsetForHead(head);

    /// <summary>Whether the archetype declares a position at all.</summary>
    public bool HasPosition { get; init; }

    /// <summary>Whether that position travels as motion segments rather than as one value on enter (W16).</summary>
    public bool Moving { get; init; }

    /// <summary>Bytes one axis of the archetype's <c>pos</c> codec occupies, or <c>0</c> when it declares no position.</summary>
    public int PositionAxisBytes { get; init; }

    /// <summary>How many change groups the archetype declares, which bounds a state record's mask.</summary>
    public int GroupCount { get; init; }

    /// <summary>The hot-entry tick slot of each group, parallel to the mask's bits.</summary>
    public int[] GroupTickSlot { get; init; }

    /// <summary>The motion segment's tick slot, or <c>-1</c> when the archetype does not move.</summary>
    public int MotionTickSlot { get; init; }

    /// <summary>The <c>onEnter</c> section, measured out of the cold entry's enter cache.</summary>
    public SectionWalk OnEnter { get; init; }

    /// <summary>Each change group's section, measured out of the hot entry's packed state.</summary>
    public SectionWalk[] Groups { get; init; }

    /// <summary>Each owner group's section, measured out of the slot's owner entry (W17); empty when the archetype declares none.</summary>
    public SectionWalk[] OwnerGroups { get; init; } = [];

    /// <summary>Every owner group's bit: what SUB-11 sends after a <c>Control</c> change or a <c>RESET</c>.</summary>
    public byte OwnerAllMask { get; init; }

    /// <summary>
    /// The meter's constant part of a <c>SELF</c> block, by owner mask (#1764): the header at its widest and the inline owner groups the mask names at
    /// theirs.
    /// </summary>
    public int[] SelfFixedBytes { get; init; } = [];

    /// <summary>Whether an owner group is stored out of line, so <see cref="SelfBytes"/> reads its stored length.</summary>
    public bool OwnerHasWide { get; init; }

    /// <summary>The largest number of bytes one enter record of this archetype can occupy, gap included.</summary>
    public int MaxEnterBytes { get; init; }

    /// <summary>The owner groups' worst case, together (0 without owner fields): what SELF carries on a RESET, its header aside.</summary>
    public int MaxOwnerBodyBytes { get; init; }

    /// <summary>The largest number of bytes one segment record can occupy, gap included.</summary>
    public int MaxSegmentBytes { get; init; }

    /// <summary>The largest number of bytes one state record can occupy, gap and mask included.</summary>
    public int MaxStateBytes { get; init; }

    /// <summary>
    /// The meter's constant part of an enter (15 § 4.1): the gap, the position and every inline section at its widest — the whole bound when no section
    /// is wide.
    /// </summary>
    public int EnterFixedBytes { get; init; }

    /// <summary>The meter's constant part of a state record, by mask: the gap, the mask and the inline groups the mask names at their widest.</summary>
    public int[] StateFixedBytes { get; init; } = [];

    /// <summary>Whether a section is stored out of line, so the meter reads its stored length.</summary>
    public bool HasWide { get; init; }

    /// <summary>
    /// An upper bound of the bytes <see cref="EntitiesEncoder.WriteEntities"/> writes for one enter of the slot — a constant for an archetype with no wide
    /// section, plus one stored length per wide one (15 § 4.1).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int EnterBytes(nint block, int slot)
    {
        if (!HasWide)
        {
            return EnterFixedBytes;
        }

        var bytes = EnterFixedBytes + WideLength(OnEnter, Cold(block, slot) + _enterBodyOffset);
        var state = Hot(block, slot) + PackedStateOffset;
        for (var g = 0; g < Groups.Length; g++)
        {
            bytes += WideLength(Groups[g], state);
        }

        return bytes;
    }

    /// <summary>An upper bound of the bytes one state record of the slot carrying <paramref name="mask"/> occupies (15 § 4.1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int StateBytes(nint block, int slot, byte mask)
    {
        var bytes = StateFixedBytes[mask & (StateFixedBytes.Length - 1)];
        if (!HasWide)
        {
            return bytes;
        }

        var state = Hot(block, slot) + PackedStateOffset;
        for (var g = 0; g < Groups.Length; g++)
        {
            if ((mask & (1 << g)) != 0)
            {
                bytes += WideLength(Groups[g], state);
            }
        }

        return bytes;
    }

    /// <summary>
    /// An upper bound of the <c>SELF</c> block carrying <paramref name="mask"/>'s owner groups of the slot (#1764): the groups it names, a wide one at its
    /// stored length — not every owner group at its widest, which with wide ones reserved more than a small frame whenever SELF was due.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int SelfBytes(nint block, int slot, byte mask)
    {
        var bytes = SelfFixedBytes[mask & (SelfFixedBytes.Length - 1)];
        if (!OwnerHasWide || mask == 0)
        {
            return bytes;
        }

        var owner = Owner(block, slot);
        for (var g = 0; g < OwnerGroups.Length; g++)
        {
            if ((mask & (1 << g)) != 0)
            {
                bytes += WideLength(OwnerGroups[g], owner);
            }
        }

        return bytes;
    }

    // A wide section's stored length, at most its bound; 0 for an inline one, which the fixed part already counts.
    private static int WideLength(in SectionWalk walk, byte* region) =>
        walk.Wide && walk.MaxBytes > 0 ? (int)Math.Min(Unsafe.ReadUnaligned<uint>(region + walk.Offset + sizeof(uint)), (uint)walk.MaxBytes) : 0;

    /// <summary>
    /// The archetype's wide section bodies (13 § 6); <see langword="null"/> when no section is wide. Bound once the replication state exists.
    /// </summary>
    public WideBodyArena Arena { get; set; }

    private long _wideMisses;

    /// <summary>
    /// Records, or a record's groups, left out of a frame because a wide body they name was missing. Zero in a healthy run: the projection stores a body
    /// before any record can name its entry. Non-zero is a defect made visible — the frame stage never throws over it.
    /// </summary>
    public long WideMisses => Volatile.Read(ref _wideMisses);

    internal void NoteWideMiss() => Interlocked.Increment(ref _wideMisses);

    /// <summary>Whether a section's stored body can be copied: always for an inline one; for a wide one, a live handle holding its stored length.</summary>
    internal bool HasBody(in SectionWalk walk, byte* region)
    {
        if (!walk.Wide || walk.MaxBytes == 0)
        {
            return true;
        }

        var reference = region + walk.Offset;
        var handle = Unsafe.ReadUnaligned<uint>(reference);
        var length = Unsafe.ReadUnaligned<uint>(reference + sizeof(uint));
        return handle != 0 && Arena != null && length != 0 && length <= (uint)walk.MaxBytes && Arena.Read(handle, length).Length == (int)length;
    }

    /// <summary><paramref name="mask"/> without the groups whose wide body is missing; the mask itself when the archetype has no wide section.</summary>
    internal byte PresentGroups(SectionWalk[] groups, byte* region, byte mask)
    {
        if (Arena == null)
        {
            return mask;
        }

        for (var g = 0; g < groups.Length; g++)
        {
            if ((mask & (1 << g)) != 0 && !HasBody(groups[g], region))
            {
                mask &= (byte)~(1 << g);
            }
        }

        return mask;
    }

    /// <summary>Whether an enter record can be written whole: the onEnter body and every group's.</summary>
    internal bool EnterComplete(nint block, int slot)
    {
        if (Arena == null)
        {
            return true;
        }

        var all = (byte)((1 << Groups.Length) - 1);
        return HasBody(OnEnter, Cold(block, slot) + Layout.EnterBodyOffsetInColdEntry)
               && PresentGroups(Groups, Hot(block, slot) + PackedStateOffset, all) == all;
    }

    /// <summary>The address of one slot's hot entry inside <paramref name="block"/>.</summary>
    /// <param name="block">The replication block.</param>
    /// <param name="slot">The slot.</param>
    /// <returns>The entry's first byte.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* Hot(nint block, int slot) => (byte*)block + _hotOffset + (slot * _hotStride);

    /// <summary>The address of one slot's cold entry inside <paramref name="block"/>.</summary>
    /// <param name="block">The replication block.</param>
    /// <param name="slot">The slot.</param>
    /// <returns>The entry's first byte.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* Cold(nint block, int slot) => (byte*)block + _coldOffset + (slot * _coldStride);

    /// <summary>The address of one slot's owner entry inside <paramref name="block"/>; meaningful only when the archetype declares owner fields.</summary>
    /// <param name="block">The replication block.</param>
    /// <param name="slot">The slot.</param>
    /// <returns>The entry's first byte.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* Owner(nint block, int slot) => (byte*)block + _ownerOffset + (slot * _ownerStride);

    /// <summary>
    /// The real length of a stored section body, which is at most <see cref="SectionWalk.MaxBytes"/> and is exactly it whenever no field is variable-length.
    /// </summary>
    /// <param name="walk">The section.</param>
    /// <param name="body">The stored body, zero-padded to <see cref="SectionWalk.MaxBytes"/>.</param>
    /// <returns>Bytes to copy onto the wire.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BodyLength(in SectionWalk walk, byte* body) => walk.FixedBytes >= 0 ? walk.FixedBytes : ScanBodyLength(in walk, body);

    private static int ScanBodyLength(in SectionWalk walk, byte* body)
    {
        var at = walk.PackBytes;
        var widths = walk.FieldBytes;
        for (var i = 0; i < widths.Length; i++)
        {
            var width = widths[i];
            if (width > 0)
            {
                at += width;
                continue;
            }

            // A canonical varint is minimal, so the stored zero padding can never be mistaken for one of its bytes: the scan stops at the first byte whose
            // continuation bit is clear, and a padding zero IS such a byte only after the varint it follows has already ended.
            while ((body[at] & 0x80) != 0)
            {
                at++;
            }

            at++;
        }

        return at;
    }
}

/// <summary>
/// Writes one session's frame: the <c>TICK</c> header, then one <c>ENTITIES</c> block per archetype the session has records for (03 § 5, § 3).
/// </summary>
/// <remarks>
/// <para>
/// <b>It frames through <see cref="TickWriter"/> and copies bodies itself.</b> The header, the block type and the block's length prefix are
/// <c>Typhon.Protocol</c>'s — the golden vectors pin those bytes, and a second spelling of them is exactly the drift the vectors exist to catch. What this
/// type adds is the record payload, which <see cref="TickWriter.WriteEntities"/> builds from an object model: a <c>RecordValues</c> dictionary per record,
/// re-encoded per session. The engine's records are already encoded, once, in the entity's replication block, so a record here is a <c>varu</c> gap and a
/// run of <c>memcpy</c>s (02 § 7, SUB-07).
/// </para>
/// <para>
/// <b>The block contents come from the BLOCK.</b> A record names the groups it carries; their bodies are the hot entry's stored copies, which the
/// projection keeps current, so a session caught up after K skipped ticks reads the same bytes as one that missed nothing (SUB-03).
/// </para>
/// <para>
/// <b>Leaves are last in every block, and the record order inside a block is the grammar's.</b> A client applies leaves after everything else whatever order
/// the blocks travel in (03 § 10), but the four sub-lists still travel in the grammar's order — enters, segments, states, leaves — because that is what a
/// decoder reads.
/// </para>
/// </remarks>
internal static unsafe class EntitiesEncoder
{
    /// <summary>Bytes the <c>TICK</c> header can occupy: the type byte, the tick, the flags and an optional period.</summary>
    public const int MaxHeaderBytes = 1 + 4 + 1 + 4;

    /// <summary>
    /// Bytes a <c>SELF</c> block costs before its owner groups, at its widest: type, length prefix, varu wire index, varu netId, u16 lastSeq, u8 mask.
    /// </summary>
    public const int SelfHeaderBytes = 24;

    /// <summary>
    /// A <c>REALM</c> block at its largest: type, the length prefix BeginLengthPrefixed reserves (5), u16 id, u16 generation, flags, varu kind, u32 tag,
    /// u8 bits, f64 cell, six f64 bounds.
    /// </summary>
    public const int RealmBlockBound = 1 + 5 + 2 + 2 + 1 + 5 + 4 + 1 + 8 + (6 * 8);

    /// <summary>
    /// The largest RESET an owner-bearing archetype can make with no events (#1764): the header, the REALM, SELF with every owner group (SUB-11) and the
    /// controlled entity's own enter, which the same frame owes. Start refuses an archetype above its frame; the per-session floor never goes below it.
    /// </summary>
    public static int MaxResetBytes(int maxEnterBytes, int maxOwnerBodyBytes) =>
        MaxHeaderBytes + RealmBlockBound + maxEnterBytes + SelfHeaderBytes + maxOwnerBodyBytes;

    /// <summary>
    /// Bytes one <c>ENTITIES</c> block costs before its records: the type, a five-byte length reservation, the index, and each sub-list's run count and
    /// the record count of its one private run.
    /// </summary>
    public const int MaxBlockOverheadBytes = 1 + 5 + 5 + (8 * 5);

    /// <summary>The largest <c>varu</c> a netId gap can spend.</summary>
    public const int MaxGapBytes = 5;

    /// <summary>
    /// Writes a <c>TICK</c> header, and — on a <c>RESET</c> with <paramref name="realmBlock"/> — the session's <c>REALM</c> as its first block (typhon.3): its
    /// frame, or <c>REALM(NONE)</c> when <paramref name="realm"/> is <see langword="null"/>. A non-zero <paramref name="periodUs"/> is the frame's
    /// <c>PERIOD</c>.
    /// </summary>
    public static void WriteHeader(ref WireWriter w, uint tick, TickFlags flags, bool realmBlock = false, RealmFrame realm = null, uint periodUs = 0)
    {
        TickWriter.WriteHeader(ref w, tick, flags, periodUs);
        if ((flags & TickFlags.Reset) != 0 && realmBlock)
        {
            TickWriter.WriteRealm(ref w, realm);
        }
    }

    /// <summary>
    /// Writes one archetype's <c>ENTITIES</c> block. Each sub-list must already be sorted ascending by netId and hold no netId twice.
    /// </summary>
    /// <param name="w">The writer.</param>
    /// <param name="plan">The archetype's encoding constants.</param>
    /// <param name="enters">Enter records.</param>
    /// <param name="segments">Motion segments; must be empty when the archetype does not move.</param>
    /// <param name="states">State records, each carrying a non-zero group mask.</param>
    /// <param name="leaves">Leaving entities.</param>
    public static void WriteEntities(ref WireWriter w, ArchetypeEncodePlan plan, ReadOnlySpan<FrameRecord> enters, ReadOnlySpan<FrameRecord> segments,
        ReadOnlySpan<FrameRecord> states, ReadOnlySpan<FrameRecord> leaves)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var mark = TickWriter.BeginBlock(ref w, BlockTypes.Entities);
        w.WriteVaru((uint)plan.WireIndex);
        var layout = plan.Layout;

        // ── enters ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
        //
        // A record whose wide body is missing is left out, counted, and never thrown over (the frame stage runs on the tick path): the run's count is
        // the records actually written, so those are counted first. Free for an archetype with no wide section.
        var enterCount = enters.Length;
        if (plan.Arena != null)
        {
            enterCount = 0;
            for (var i = 0; i < enters.Length; i++)
            {
                enterCount += plan.EnterComplete(enters[i].Block, enters[i].Slot) ? 1 : 0;
            }
        }

        WriteRunHeader(ref w, enterCount);
        var prev = -1L;
        for (var i = 0; i < enters.Length; i++)
        {
            ref readonly var record = ref enters[i];
            if (plan.Arena != null && !plan.EnterComplete(record.Block, record.Slot))
            {
                plan.NoteWideMiss();
                continue;
            }

            WriteGap(ref w, ref prev, record.NetId);
            var hot = plan.Hot(record.Block, record.Slot);
            var cold = plan.Cold(record.Block, record.Slot);

            if (plan.HasPosition)
            {
                // enterPos: a moving archetype's is the whole segment the motion rule maintains; a static one's is the quantized p0 the enter cache holds,
                // because a static position reserves no segment at all (03 § 5's `enterPos`).
                if (plan.Moving)
                {
                    plan.WriteSegment(ref w, hot + plan.SegmentOffsetFor(record.SegmentHead));
                }
                else
                {
                    w.WriteBytes(new ReadOnlySpan<byte>(cold + layout.EnterPositionOffsetInColdEntry, layout.EnterPositionBytes));
                }
            }

            WriteSection(ref w, plan.OnEnter, cold + layout.EnterBodyOffsetInColdEntry, plan.Arena);

            // Every group, in canonical order, with no mask: an enter is the whole entity (W16).
            var state = hot + layout.PackedStateOffsetInHotEntry;
            for (var g = 0; g < plan.Groups.Length; g++)
            {
                WriteSection(ref w, plan.Groups[g], state, plan.Arena);
            }
        }

        // ── segments ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
        WriteRunHeader(ref w, segments.Length);
        prev = -1;
        for (var i = 0; i < segments.Length; i++)
        {
            ref readonly var record = ref segments[i];
            WriteSegmentRecord(ref w, plan, ref prev, record.NetId, record.Block, record.Slot, record.SegmentHead);
        }

        // ── state records ───────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
        //
        // A group whose wide body is missing is dropped from its record, and a record left with no group is dropped whole — counted, as for enters.
        var stateCount = states.Length;
        if (plan.Arena != null)
        {
            stateCount = 0;
            for (var i = 0; i < states.Length; i++)
            {
                stateCount += PresentMask(plan, states[i]) != 0 ? 1 : 0;
            }
        }

        WriteRunHeader(ref w, stateCount);
        prev = -1;
        for (var i = 0; i < states.Length; i++)
        {
            ref readonly var record = ref states[i];
            var mask = PresentMask(plan, record);
            if (mask != record.GroupMask)
            {
                plan.NoteWideMiss();
                if (mask == 0)
                {
                    continue;
                }
            }

            WriteStateRecord(ref w, plan, ref prev, record.NetId, record.Block, record.Slot, mask);
        }

        // ── leaves, last ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
        WriteRunHeader(ref w, leaves.Length);
        prev = -1;
        for (var i = 0; i < leaves.Length; i++)
        {
            WriteGap(ref w, ref prev, leaves[i].NetId);
        }

        TickWriter.EndBlock(ref w, mark);
    }

    /// <summary>
    /// Writes one motion segment record: the netId gap, then the segment the projection keeps in the hot entry.
    /// </summary>
    /// <param name="w">The writer.</param>
    /// <param name="plan">The archetype's encoding constants.</param>
    /// <param name="prev">The run's previous netId; <c>-1</c> at the start of a run.</param>
    /// <param name="netId">The entity.</param>
    /// <param name="block">The replication block.</param>
    /// <param name="slot">The slot.</param>
    /// <param name="head">The motion head whose segment is written (#1615): 0 for the base segment.</param>
    /// <remarks>
    /// <b>One writer, two callers, and that is a correctness property rather than tidiness.</b> A per-session frame and a run encoded once per cluster have
    /// to produce the same bytes for the same slot, or a client would see one entity described two ways depending on which path its session happened to
    /// take. Sharing the statement that does the writing makes that true by construction instead of by a comparison test that can only sample.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteSegmentRecord(ref WireWriter w, ArchetypeEncodePlan plan, ref long prev, uint netId, nint block, int slot, int head = 0)
    {
        WriteGap(ref w, ref prev, netId);
        plan.WriteSegment(ref w, plan.Hot(block, slot) + plan.SegmentOffsetFor(head));
    }

    /// <summary>
    /// Writes one state record: the netId gap, the group mask, then the body of each group the mask names.
    /// </summary>
    /// <param name="w">The writer.</param>
    /// <param name="plan">The archetype's encoding constants.</param>
    /// <param name="prev">The run's previous netId; <c>-1</c> at the start of a run.</param>
    /// <param name="netId">The entity.</param>
    /// <param name="block">The replication block.</param>
    /// <param name="slot">The slot.</param>
    /// <param name="mask">The groups this record carries.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteStateRecord(ref WireWriter w, ArchetypeEncodePlan plan, ref long prev, uint netId, nint block, int slot, byte mask)
    {
        var state = plan.Hot(block, slot) + plan.PackedStateOffset;
        WriteGap(ref w, ref prev, netId);
        w.WriteU8(mask);
        for (var g = 0; g < plan.Groups.Length; g++)
        {
            if ((mask & (1 << g)) != 0)
            {
                WriteSection(ref w, plan.Groups[g], state, plan.Arena);
            }
        }
    }

    private static byte PresentMask(ArchetypeEncodePlan plan, in FrameRecord record) =>
        plan.PresentGroups(plan.Groups, plan.Hot(record.Block, record.Slot) + plan.PackedStateOffset, record.GroupMask);

    /// <summary>
    /// Writes a sub-list made of one run this session owns: the run count, then that run's record count.
    /// </summary>
    /// <param name="w">The writer.</param>
    /// <param name="count">The run's record count; zero writes an empty sub-list and no run at all.</param>
    /// <remarks>
    /// <b>The run is what a netId gap is relative to</b> (03 § 5). A record's gap is a delta from the record before it, so a sub-list that was one
    /// ascending sequence could never be assembled from bytes encoded somewhere else — the first record's gap would depend on a predecessor the encoder
    /// of those bytes never saw. A run restarts the delta; a frame this encoder writes has at most one run per sub-list.
    /// </remarks>
    private static void WriteRunHeader(ref WireWriter w, int count)
    {
        if (count == 0)
        {
            w.WriteVaru(0);
            return;
        }

        w.WriteVaru(1);
        w.WriteVaru((uint)count);
    }

    /// <summary>
    /// Writes a <c>SELF</c> block for a controlled entity (03 § 8, W17): its owner groups in <paramref name="mask"/>, copied from its owner entry — the
    /// values the projection last compared, current as of this tick.
    /// </summary>
    /// <param name="w">The writer.</param>
    /// <param name="plan">The entity's archetype.</param>
    /// <param name="netId">The entity.</param>
    /// <param name="lastSeq">The session's highest drained command sequence.</param>
    /// <param name="mask">The owner groups carried.</param>
    /// <param name="owner">The slot's owner entry.</param>
    public static void WriteSelf(ref WireWriter w, ArchetypeEncodePlan plan, uint netId, ushort lastSeq, byte mask, byte* owner)
    {
        // An owner group whose wide body is missing is left out of the mask, counted — never thrown over.
        if (owner != null)
        {
            var present = plan.PresentGroups(plan.OwnerGroups, owner, mask);
            if (present != mask)
            {
                plan.NoteWideMiss();
                mask = present;
            }
        }

        var mark = TickWriter.BeginBlock(ref w, BlockTypes.Self);
        w.WriteVaru((uint)plan.WireIndex);
        w.WriteVaru(netId);
        w.WriteU16(lastSeq);
        w.WriteU8(mask);
        for (var g = 0; g < plan.OwnerGroups.Length; g++)
        {
            if ((mask & (1 << g)) != 0)
            {
                WriteSection(ref w, plan.OwnerGroups[g], owner, plan.Arena);
            }
        }

        TickWriter.EndBlock(ref w, mark);
    }

    /// <summary>Writes an <c>ACKS</c> block (03 § 8): <c>varu n | (u16 seq | u8 reason)*</c>.</summary>
    /// <param name="w">The writer.</param>
    /// <param name="acks">The session's rejections, oldest first.</param>
    public static void WriteAcks(ref WireWriter w, ReadOnlySpan<CommandAck> acks)
    {
        var mark = TickWriter.BeginBlock(ref w, BlockTypes.Acks);
        w.WriteVaru((uint)acks.Length);
        foreach (ref readonly var ack in acks)
        {
            w.WriteU16(ack.Seq);
            w.WriteU8(ack.Reason);
        }

        TickWriter.EndBlock(ref w, mark);
    }

    /// <summary>The largest <c>ACKS</c> block <paramref name="count"/> records need.</summary>
    public static int MaxAcksBytes(int count) => 16 + (count * 3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteSection(ref WireWriter w, in ArchetypeEncodePlan.SectionWalk walk, byte* region, WideBodyArena arena)
    {
        if (walk.MaxBytes == 0)
        {
            return;
        }

        var body = region + walk.Offset;
        if (!walk.Wide)
        {
            w.WriteBytes(new ReadOnlySpan<byte>(body, ArchetypeEncodePlan.BodyLength(in walk, body)));
            return;
        }

        // The callers checked the body is there (ArchetypeEncodePlan.HasBody) before writing anything of its record, and the arena does not change
        // during the frame stage — so this reads exactly what was checked.
        var handle = Unsafe.ReadUnaligned<uint>(body);
        var length = Unsafe.ReadUnaligned<uint>(body + sizeof(uint));
        w.WriteBytes(arena.Read(handle, length));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteGap(ref WireWriter w, ref long prev, uint netId)
    {
        // The frame stage sorts every sub-list and names each entity once per sub-list, so an out-of-order or repeated id here is a defect in this engine
        // rather than bad input — and one that would silently shift every following record, since the gap is relative.
        if (netId <= prev)
        {
            ThrowUnsorted(netId, prev);
        }

        w.WriteVaru((uint)(netId - prev - 1));
        prev = netId;
    }

    // Out of line, so the message's formatting does not keep WriteGap — called once per record — from being inlined.
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowUnsorted(uint netId, long prev) =>
        throw new InvalidOperationException(
            $"ENTITIES records must be ascending and distinct by netId: {netId} follows {prev}. The sub-list reached the encoder unsorted.");
}
