// unset

using JetBrains.Annotations;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Typhon.Schema.Definition;

namespace Typhon.Engine;

/// <summary>
/// Header structure for a chunk of the Version table
/// </summary>
/// <remarks>
/// <p>
/// The <see cref="ComponentTable.CompRevTableSegment"/> is a <see cref="ChunkBasedSegment{PersistentStore}"/> with chunks of <see cref="ComponentRevisionManager.CompRevChunkSize"/> bytes.
/// Data is stored as a chain of chunks, the first one contains this header and is followed by <see cref="ComponentRevisionManager.CompRevCountInRoot"/> number
/// of <see cref="CompRevStorageElement"/> elements (currently 3 with 12-byte elements).
/// The following chunks in the chain have just an integer as header (giving the next chunk in the chain) and can
/// store <see cref="ComponentRevisionManager.CompRevCountInNext"/> number of <see cref="CompRevStorageElement"/> elements (currently 5).
/// </p>
/// <p>
/// The chain is a circular buffer, location of the first item is given through <see cref="FirstItemIndex"/>
/// </p>
/// </remarks>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct CompRevStorageHeader
{
    /// ID of the next chunk in the chain. MUST BE THE FIRST FIELD OF THIS STRUCTURE !
    public int NextChunkId;

    /// Access control to be thread-safe
    public AccessControlSmall Control;

    /// The whole chain is a circular buffer because we remove the oldest revisions and add the new ones in chronological order. This is the index
    /// of the first item in the chain (e.g. 18 would be 3rd chunk, 2nd entry for 8 entries per chunk)
    public short FirstItemIndex;

    /// Number of items in the chain
    public short ItemCount;

    /// Total length of the chain
    public short ChainLength;

    /// Unused (was LastCommitRevisionIndex, removed by plan 06 step 3.3: chain position is no version order once revisions carry commit stamps, VIS-05).
    /// Kept as two zero bytes so the header, and the seqlock's quad over it, keep their layout.
    public short Reserved;

    /// Primary key of the entity that owns this revision chain.
    /// Enables reverse lookup from secondary index results back to entity PKs.
    public long EntityPK;

    /// Monotonically increasing counter incremented on every commit to this entity: the entity's revision number. Not a version order, and not used for
    /// conflict detection (stamps are, plan 06 §3.10); the seqlock fast path re-reads it to see a publish.
    public int CommitSequence;

    internal void EnterControlLockForTest() => Control.EnterExclusiveAccess(ref WaitContext.Null);
    internal void ExitControlLockForTest() => Control.ExitExclusiveAccess();

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static (int chunkIndex, int indexInChunk) GetRevisionLocation(int revisionIndex)
    {
        if (revisionIndex < ComponentRevisionManager.CompRevCountInRoot)
        {
            return (0, revisionIndex);
        }
        var chunkIndex = Math.DivRem(revisionIndex-ComponentRevisionManager.CompRevCountInRoot, ComponentRevisionManager.CompRevCountInNext, out var indexInChunk) + 1;
        return (chunkIndex, indexInChunk);
    }
}

/// <summary>
/// Stores the information of a component revision element.
/// </summary>
/// <remarks>
/// 12 bytes (Pack=2, divisible by 4 per ADR-027). Layout:
/// <code>
/// Offset  Size  Field
///   0      4    ComponentChunkId
///   4      4    _packedTickHigh     (upper 32 bits of TSN)
///   8      2    _packedTickLow      (full 16 bits of TSN)
///  10      2    _packedUowId        (bits 0-14: UowId, bit 15: IsolationFlag)
/// </code>
/// Root chunk: 3 elements ((64 − 28) / 12). Overflow chunks: 5 elements (64 / 12).
/// </remarks>
[PublicAPI]
[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct CompRevStorageElement
{
    private const ushort IsolationBit = 1 << 15;        // bit 15 of _packedUowId
    private const ushort UowIdMask = 0x7FFF;            // bits 0-14 of _packedUowId

    public int ComponentChunkId;
    private uint _packedTickHigh;
    private ushort _packedTickLow;
    private ushort _packedUowId;

    public void Void()
    {
        ComponentChunkId = 0;
        _packedTickHigh = 0;
        _packedTickLow = 0;
        _packedUowId = 0;
    }

    public readonly bool IsVoid => ComponentChunkId == 0 && _packedTickHigh == 0 && _packedTickLow == 0 && _packedUowId == 0;

    public bool IsolationFlag
    {
        readonly get => (_packedUowId & IsolationBit) != 0;
        set => _packedUowId = (ushort)(value ? (_packedUowId | IsolationBit) : (_packedUowId & ~IsolationBit));
    }

    /// <summary>
    /// The publication of a staged revision (VIS-04): its TSN, the owner's identity until now, replaced by the commit <paramref name="stamp"/>, and the
    /// isolation flag cleared. The high word first, then the word holding the TSN's low bits and the flag, by a release store (#1149): a reader that loads
    /// that word first (<see cref="ReadTsnAcquire"/>) and sees the flag clear sees the stamp's high word too, on arm64 as on x64. Under the chain's
    /// exclusive lock, which orders it for every locked reader.
    /// </summary>
    public void Publish(long stamp)
    {
        Debug.Assert((ulong)stamp < 1UL << 48, "a stamp outgrew its 48-bit storage");
        _packedTickHigh = (uint)(stamp >> 16);
        var low = (int)((uint)(ushort)(stamp & 0xFFFF) | ((uint)(_packedUowId & UowIdMask) << 16));
        Volatile.Write(ref Unsafe.As<ushort, int>(ref _packedTickLow), low);
    }

    /// <summary>
    /// The TSN and the isolation flag read for a reader that holds no chain lock: the word with the flag first (acquire), then the high word — the order
    /// <see cref="Publish"/>'s release pairs with. A clear flag comes with the stamp's high word.
    /// </summary>
    public readonly long ReadTsnAcquire(out bool isolated)
    {
        var low = Volatile.Read(ref Unsafe.As<ushort, int>(ref Unsafe.AsRef(in _packedTickLow)));
        var high = Volatile.Read(ref Unsafe.AsRef(in _packedTickHigh));
        isolated = ((uint)low & ((uint)IsolationBit << 16)) != 0;
        return (long)((ulong)high << 16 | (ushort)low);
    }

    /// <summary>UoW ID that created this revision (15 bits, max 32,767). 0 until UoW Registry (#51) lands.</summary>
    public ushort UowId
    {
        get => (ushort)(_packedUowId & UowIdMask);
        set => _packedUowId = (ushort)((_packedUowId & IsolationBit) | (value & UowIdMask));
    }

    public long TSN
    {
        readonly get => (long)((ulong)_packedTickHigh << 16 | _packedTickLow);
        set
        {
            // 48 bits: TransactionChain refuses transactions well before a TSN outgrows them (#1208).
            Debug.Assert((ulong)value < 1UL << 48, "a TSN outgrew its 48-bit storage");
            _packedTickHigh = (uint)(value >> 16);
            _packedTickLow = (ushort)(value & 0xFFFF);
        }
    }
}

[DebuggerDisplay("Offset: {OffsetToField} Size: {Size}")]
internal struct IndexedFieldInfo
{
    public int OffsetToField;
    public int Size;

    public int OffsetToIndexElementId;

    /// <summary>
    /// Whether the field's index admits duplicate keys. Read from the field DEFINITION, not from a tree.
    /// </summary>
    /// <remarks>
    /// This struct describes an indexed field; it no longer owns the index. The trees live on the archetype
    /// (<c>ArchetypeClusterState.IndexSlots[s].Fields[f].Index</c>) and the ComponentTable holds none (#629). What survives here is the METADATA the
    /// per-archetype code is built from — offsets, sizes, the element-id slot — most visibly <c>ArchetypeClusterState.BuildIndexSlot</c> and
    /// <c>PipelineExecutor.FindFKIndexOrdinal</c>.
    /// </remarks>
    public bool AllowMultiple;
}

/// <summary>Bit flags describing optional storage features enabled on a <see cref="ComponentTable"/>.</summary>
[PublicAPI]
[Flags]
public enum ComponentTableFlags
{
    /// <summary>No optional features.</summary>
    None                = 0x00,

    /// <summary>The component declares at least one collection-typed field (variable-sized buffer storage).</summary>
    HasCollections      = 0x01,

    /// <summary>The component declares at least one <c>String1024</c> field, whose text lives out of line in the text segment (#1094).</summary>
    HasText             = 0x02
}

/// <summary>
/// Stores all instances of a single component type with MVCC revision tracking.
/// </summary>
/// <remarks>
/// <para>
/// ComponentTable registers as a child of its owning <see cref="DatabaseEngine"/> in the resource tree.
/// Segments (ComponentSegment, CompRevTableSegment, etc.) are NOT registered as children —
/// they follow the "Owner Aggregates" pattern where ComponentTable will aggregate their metrics.
/// </para>
/// </remarks>
[PublicAPI]
public unsafe class ComponentTable : ResourceNode, IMetricSource, IDebugPropertiesProvider
{
    private const int ComponentSegmentStartingSize = 4;
    private const int MainIndexSegmentStartingSize = 4;

    // ── Storage mode (immutable after construction) ──
    /// <summary>
    /// Storage discipline for this component, fixed at construction: <see cref="StorageMode.Versioned"/> (MVCC revision chains),
    /// <see cref="StorageMode.SingleVersion"/> (in-place, tick-boundary maintenance), or <see cref="StorageMode.Transient"/> (heap-backed, not persisted).
    /// </summary>
    public StorageMode StorageMode { get; private set; }

    /// <summary>
    /// Default commit discipline for this component, resolved from <c>[Component(DefaultDiscipline=…)]</c>.
    /// Only consulted for <see cref="StorageMode.SingleVersion"/>; a transaction writing a
    /// <see cref="CommitDiscipline.Commit"/> component is committed-durable for all of its writes (CM-02).
    /// </summary>
    public CommitDiscipline Discipline { get; private set; }

    // ── Persistent segments (Versioned & SingleVersion) ──
    /// <summary>Segment holding the component data chunks (the field payloads). Null in <see cref="StorageMode.Transient"/> mode.</summary>
    public ChunkBasedSegment<PersistentStore> ComponentSegment { get; private set; }

    /// <summary>Segment holding the MVCC revision chains. Non-null only for <see cref="StorageMode.Versioned"/> storage.</summary>
    public ChunkBasedSegment<PersistentStore> CompRevTableSegment { get; private set; }

    /// <summary>Chain locks this table's crash open found held in the data file and freed (PS-20). Diagnostic.</summary>
    internal int ChainLocksResetAtOpen { get; private set; }

    /// <summary>
    /// Surfaces the entity count as <see cref="IResource.Count"/> so the Workbench can render a
    /// live badge on the ComponentTable tree node without a second round-trip.
    /// </summary>
    public override int? Count => EstimatedEntityCount;

    /// <summary>
    /// Estimated total entity count. Sums EntityMap entry counts across archetypes that include this component.
    /// </summary>
    public int EstimatedEntityCount
    {
        get
        {
            int typeId = ArchetypeRegistry.GetComponentTypeId(Definition.POCOType);
            if (typeId < 0)
            {
                return 0;
            }
            int total = 0;
            foreach (var meta in ArchetypeRegistry.GetAllArchetypes())
            {
                if (!meta.TryGetSlot(typeId, out _))
                {
                    continue;
                }
                var dbe = (DatabaseEngine)Parent; // ComponentTable is a child of DatabaseEngine in the resource tree
                var state = dbe._archetypeStates?[meta.ArchetypeId];   // null until InitializeArchetypes
                if (state?.EntityMap != null)
                {
                    total += (int)state.EntityMap.EntryCount;
                }
            }
            return total;
        }
    }

    // ── Transient segments (non-null only when StorageMode == Transient) ──
    internal ChunkBasedSegment<TransientStore> TransientComponentSegment { get; private set; }
    internal ChunkBasedSegment<TransientStore> TransientDefaultIndexSegment { get; private set; }
    internal ChunkBasedSegment<TransientStore> TransientString64IndexSegment { get; private set; }

    /// <summary>A Transient component's text segment (#1094): heap-backed like its data, so a text never outlives the process its component lives in.</summary>
    internal ChunkBasedSegment<TransientStore> TransientTextSegment { get; private set; }

    // ── Transient stores (one per CBS — struct-copy of _pageCount requires independent instances) ──
    private TransientStore? _transientComponentStore;
    private TransientStore? _transientDefaultIndexStore;
    private TransientStore? _transientString64IndexStore;
    private TransientStore? _transientTextStore;

    // ── SingleVersion dirty tracking (non-null only when StorageMode == SingleVersion) ──
    internal DirtyBitmap DirtyBitmap { get; private set; }

    /// <summary>
    /// Raw dirty bitmap snapshot from the previous tick, captured at tick fence time via <see cref="DirtyBitmap.Snapshot()"/>.
    /// Each set bit represents a chunkId with dirty component data. Used by the runtime's change-filtered
    /// system inputs (#197): the runtime iterates set bits, reads entity PK from chunk offset 0, and intersects with the View.
    /// Null before the first tick fence runs.
    /// </summary>
    internal long[] PreviousTickDirtyBitmap { get; set; }

    /// <summary>
    /// Whether any entity was dirty in the previous tick. Reliable regardless of EntityPK overhead.
    /// Used as a fast skip check by ReactiveSkip closures.
    /// Defaults to true so the first tick (before any tick fence) is conservative.
    /// </summary>
    internal bool PreviousTickHadDirtyEntities { get; set; } = true;

    // ── Shadow tracking for SV tick-boundary index/view maintenance ──
    // Non-null only when StorageMode == SingleVersion AND IndexedFieldInfos.Length > 0.
    // ShadowBitmap tracks which chunkIds have been shadowed this tick (TestAndSet guard).
    // FieldShadowBuffers[i] stores old KeyBytes8 values for IndexedFieldInfos[i].
    internal bool HasShadowableIndexes { get; private set; }
    internal DirtyBitmap ShadowBitmap { get; private set; }
    internal FieldShadowBuffer[] FieldShadowBuffers { get; private set; }

    // ── Spatial index state (non-null only when a [SpatialIndex] field exists) ──
    internal SpatialIndexState SpatialIndex { get; set; }

    // ── Destroyed chunk tracking for SV index cleanup ──
    // Accumulates chunkIds of destroyed SV entities during commits this tick.
    // Checked by ProcessShadowEntries/BuildFilteredEntitySet to distinguish Remove vs Move. Cleared at tick boundary.
    // Fully lock-free: ConcurrentHashMap uses OLC for reads (~5ns) and per-stripe CAS locks for writes (no global lock).
    private readonly ConcurrentHashMap<int> _destroyedChunkIds = new(64);

    internal void TrackDestroyedChunkId(int chunkId) => _destroyedChunkIds.TryAdd(chunkId);

    internal bool IsChunkDestroyed(int chunkId) => _destroyedChunkIds.Contains(chunkId);

    internal void ClearDestroyedChunkIds() => _destroyedChunkIds.Clear();

    /// <summary>
    /// Byte stride of one component instance — <c>sizeof(T)</c> of the backing struct, so the field payload plus any padding the compiler adds for alignment
    /// (#816, rule SCHEMA-06). Excludes MVCC and index overhead; see <see cref="ComponentTotalSize"/> for the figure that includes them.
    /// </summary>
    public int ComponentStorageSize => Definition.ComponentStorageSize;

    /// <summary>Schema definition (fields, indexes, layout) of the component type stored in this table.</summary>
    public DBComponentDefinition Definition { get; private set; }

    /// <summary>Optional storage features enabled on this table (see <see cref="ComponentTableFlags"/>).</summary>
    public ComponentTableFlags Flags => _flags;

    /// <summary><c>true</c> when the component declares at least one collection-typed field (<see cref="ComponentTableFlags.HasCollections"/> is set).</summary>
    public bool HasCollections => (_flags & ComponentTableFlags.HasCollections) != 0;

    /// <summary><c>true</c> when the component declares at least one <c>String1024</c> field (<see cref="ComponentTableFlags.HasText"/> is set).</summary>
    public bool HasText => (_flags & ComponentTableFlags.HasText) != 0;

    /// <summary>
    /// <c>true</c> when the component holds a handle to data stored outside its value bytes — a collection or a text. The whole-value paths that log a value
    /// check this one flag: the handle is zeroed out of the log and the referent emitted behind it (LOG-06, DC-01).
    /// </summary>
    internal bool HasOutOfLineData => (_flags & (ComponentTableFlags.HasCollections | ComponentTableFlags.HasText)) != 0;

    internal DatabaseEngine DBE { get; private set; }
    internal int ComponentOverhead => Definition.ComponentStorageOverhead;
    internal int ComponentTotalSize => Definition.ComponentStorageTotalSize;

    /// <summary>
    /// Stable WAL type identifier derived from <see cref="LogicalSegment{PersistentStore}.RootPageIndex"/>. Set during registration.
    /// Used to identify component types in WAL records for crash recovery replay.
    /// </summary>
    internal ushort WalTypeId { get; set; }
    internal IndexedFieldInfo[] IndexedFieldInfos { get; private set; }
    internal ViewRegistry ViewRegistry { get; private set; }

    /// <summary>
    /// One collection-typed field of this component: where its buffer handle sits inside the component's VALUE bytes, the schema field id that identifies it
    /// on the wire, and the segment holding its elements.
    /// </summary>
    /// <remarks>
    /// Replaces the former <c>ComponentCollectionVSBSByOffset</c> dictionary. #389 needs two more facts per field — the <see cref="FieldId"/> that a
    /// CollectionDelta record carries, and the packed byte range the codec zeroes so no bufferId reaches the log (LOG-06) — and carrying those in structures
    /// parallel to the dictionary is exactly how the three drift apart. The array also suits the copy-on-write ref-count path, which runs on every Versioned
    /// write to a collection-bearing component and was paying a hash lookup per field over a set that is almost always one element long.
    /// </remarks>
    internal readonly struct CollectionFieldInfo
    {
        /// <summary>Byte offset of the buffer handle within the component's value bytes — i.e. excluding <see cref="ComponentOverhead"/>.</summary>
        public readonly int OffsetInComponentStorage;

        /// <summary>Byte width of the handle (the <c>_bufferId</c>), from the schema.</summary>
        public readonly int HandleSize;

        /// <summary>Schema field index — the collection's durable identity inside a CollectionDelta record (02 §3.3).</summary>
        public readonly ushort FieldId;

        /// <summary>Segment holding this field's element buffers.</summary>
        public readonly VariableSizedBufferSegmentBase<PersistentStore> Vsbs;

        /// <summary>Creates the descriptor for one collection field.</summary>
        public CollectionFieldInfo(int offsetInComponentStorage, int handleSize, ushort fieldId, VariableSizedBufferSegmentBase<PersistentStore> vsbs)
        {
            OffsetInComponentStorage = offsetInComponentStorage;
            HandleSize = handleSize;
            FieldId = fieldId;
            Vsbs = vsbs;
        }
    }

    /// <summary>The component's collection-typed fields, in schema field order. Empty (never null) when <see cref="HasCollections"/> is <c>false</c>.</summary>
    internal CollectionFieldInfo[] CollectionFields { get; private set; } = [];

    /// <summary>
    /// The out-of-line handles' byte ranges — every collection field's and every text field's — packed as <c>(offset &lt;&lt; 16) | length</c>, ready to hand
    /// to <c>CommitBatchBuilder.AddSlot</c> so the codec zeroes them out of the logged payload (LOG-06). Offsets are relative to the component's VALUE bytes,
    /// which is exactly the span a Slot record carries.
    /// </summary>
    internal uint[] OutOfLineHandleRanges { get; private set; } = [];

    /// <summary>One <c>String1024</c> field of this component: where its chunk handle sits inside the component's value bytes, and its schema field
    /// id.</summary>
    internal readonly struct TextFieldInfo
    {
        /// <summary>Byte offset of the 4-byte chunk handle within the component's value bytes — i.e. excluding <see cref="ComponentOverhead"/>.</summary>
        public readonly int OffsetInComponentStorage;

        /// <summary>Schema field index — the text's durable identity inside a CollectionDelta record, which carries a text as one element (#1094).</summary>
        public readonly ushort FieldId;

        /// <summary>Creates the descriptor for one text field.</summary>
        public TextFieldInfo(int offsetInComponentStorage, ushort fieldId)
        {
            OffsetInComponentStorage = offsetInComponentStorage;
            FieldId = fieldId;
        }
    }

    /// <summary>The component's <c>String1024</c> fields, in offset order. Empty (never null) when <see cref="HasText"/> is <c>false</c>.</summary>
    internal TextFieldInfo[] TextFields { get; private set; } = [];

    /// <summary>The persistent text segment holding this component's texts; null for a Transient component or one without text fields.</summary>
    internal ChunkBasedSegment<PersistentStore> TextSegment { get; private set; }

    /// <summary>
    /// Monotonically increasing counter incremented each time index layout changes (e.g., schema migration adds/removes indexes).
    /// Used by <see cref="IndexRef"/> for O(1) staleness detection without touching page 0.
    /// </summary>
    private int _indexLayoutVersion;
    internal int IndexLayoutVersion => _indexLayoutVersion;

    private ComponentTableFlags _flags;

    #region IMetricSource Implementation

    /// <inheritdoc />
    public void ReadMetrics(IMetricWriter writer)
    {
        // Aggregate capacity from all segments (persistent + transient, null-safe for mode-specific segments)
        long totalAllocatedChunks =
            (ComponentSegment?.AllocatedChunkCount ?? 0) +
            (TransientComponentSegment?.AllocatedChunkCount ?? 0) +
            (CompRevTableSegment?.AllocatedChunkCount ?? 0) +
            (TransientDefaultIndexSegment?.AllocatedChunkCount ?? 0) +
            (TransientString64IndexSegment?.AllocatedChunkCount ?? 0);


        long totalCapacityChunks =
            (ComponentSegment?.ChunkCapacity ?? 0) +
            (TransientComponentSegment?.ChunkCapacity ?? 0) +
            (CompRevTableSegment?.ChunkCapacity ?? 0) +
            (TransientDefaultIndexSegment?.ChunkCapacity ?? 0) +
            (TransientString64IndexSegment?.ChunkCapacity ?? 0);


        writer.WriteCapacity(totalAllocatedChunks, totalCapacityChunks);
    }

    /// <inheritdoc />
    /// <remarks>No high-water-mark fields on this resource — body intentionally empty.</remarks>
    public void ResetPeaks()
    {
    }

    #endregion

    #region IDebugPropertiesProvider Implementation

    /// <inheritdoc />
    public IReadOnlyDictionary<string, object> GetDebugProperties()
    {
        var props = new Dictionary<string, object>
        {
            ["StorageMode"] = StorageMode,
            ["ComponentSegment.ChunkSize"] = ComponentTotalSize,
        };

        // Persistent segments (Versioned / SingleVersion)
        if (ComponentSegment != null)
        {
            props["ComponentSegment.AllocatedChunks"] = ComponentSegment.AllocatedChunkCount;
            props["ComponentSegment.Capacity"] = ComponentSegment.ChunkCapacity;
        }

        if (CompRevTableSegment != null)
        {
            props["CompRevTableSegment.AllocatedChunks"] = CompRevTableSegment.AllocatedChunkCount;
            props["CompRevTableSegment.Capacity"] = CompRevTableSegment.ChunkCapacity;
        }

        // Transient segments
        if (TransientComponentSegment != null)
        {
            props["TransientComponentSegment.AllocatedChunks"] = TransientComponentSegment.AllocatedChunkCount;
            props["TransientComponentSegment.Capacity"] = TransientComponentSegment.ChunkCapacity;
        }

        if (TransientDefaultIndexSegment != null)
        {
            props["TransientDefaultIndexSegment.AllocatedChunks"] = TransientDefaultIndexSegment.AllocatedChunkCount;
            props["TransientDefaultIndexSegment.Capacity"] = TransientDefaultIndexSegment.ChunkCapacity;
        }

        return props;
    }

    #endregion
    
    /// <summary>
    /// Creates a new (empty) component table, allocating its data, revision, and index segments. For <see cref="StorageMode.Transient"/> the segments are
    /// heap-backed and no MVCC revision chain is allocated.
    /// </summary>
    /// <param name="dbe">Owning database engine.</param>
    /// <param name="definition">Schema definition of the component type stored here.</param>
    /// <param name="parent">Resource-tree parent (the owning <see cref="DatabaseEngine"/>).</param>
    /// <param name="storageMode">Storage discipline: <see cref="StorageMode.Versioned"/> (default, MVCC), <see cref="StorageMode.SingleVersion"/>, or <see cref="StorageMode.Transient"/>.</param>
    /// <param name="exhaustionPolicy">Resource-exhaustion policy forwarded to the base <see cref="ResourceNode"/>.</param>
    /// <param name="changeSet">Change set threading segment-growth dirty marks through the allocation; may be <c>null</c>.</param>
    public ComponentTable(DatabaseEngine dbe, DBComponentDefinition definition, IResource parent, StorageMode storageMode = StorageMode.Versioned,
        ExhaustionPolicy exhaustionPolicy = ExhaustionPolicy.None, ChangeSet changeSet = null) :
        base($"ComponentTable_{definition.Name}", ResourceType.ComponentTable, parent, exhaustionPolicy)
    {
        DBE = dbe;
        Definition = definition;
        StorageMode = storageMode;
        Discipline = definition.DefaultDiscipline;

        if (storageMode == StorageMode.Transient)
        {
            CreateTransientSegments(dbe);
            return;
        }

        // Versioned and SingleVersion both use PersistentStore (SV needs MMF checkpoint for clean entity recovery)
        var mmf = DBE.MMF;
        ComponentSegment    = mmf.AllocateChunkBasedSegment(PageBlockType.None, ComponentSegmentStartingSize, ComponentTotalSize, changeSet, 
            StorageSegmentKind.Component);

        // Versioned only: allocate revision chain segment for MVCC
        if (storageMode == StorageMode.Versioned)
        {
            CompRevTableSegment = mmf.AllocateChunkBasedSegment(PageBlockType.None, ComponentSegmentStartingSize, ComponentRevisionManager.CompRevChunkSize, 
                changeSet, StorageSegmentKind.Revision);
            QuarantineChainFrees(mmf);
        }

        BuildIndexedFieldInfo(false, changeSet);
        ViewRegistry = new ViewRegistry(IndexedFieldInfos.Length);
        BuildComponentCollectionInfo(changeSet);
        BuildTextFieldInfo();

        // Derive spatial field metadata if [SpatialIndex] is present. Allocates nothing: the entities themselves are indexed by the per-cell cluster trees
        // the SpatialGrid owns, not by anything hanging off this table (#872 step 13).
        if (definition.SpatialField != null)
        {
            BuildSpatialIndex();
        }

        if (storageMode == StorageMode.SingleVersion)
        {
            DirtyBitmap = new DirtyBitmap(ComponentSegment.ChunkCapacity);
            InitializeShadowTracking();
        }
    }

    /// <summary>
    /// Load constructor: restores a ComponentTable from previously persisted segment root page indices.
    /// Used during database reopen to reconnect to existing on-disk data instead of allocating fresh segments.
    /// </summary>
    /// <param name="dbe">Owning database engine.</param>
    /// <param name="definition">Schema definition of the component type stored here.</param>
    /// <param name="parent">Resource-tree parent (the owning <see cref="DatabaseEngine"/>).</param>
    /// <param name="componentSPI">Persisted root-page index (SPI) of the component data segment to reload.</param>
    /// <param name="versionSPI">Persisted SPI of the MVCC revision-chain segment; used only for <see cref="StorageMode.Versioned"/>.</param>
    /// <param name="storageMode">Storage mode from persisted ComponentR1 metadata.</param>
    /// <param name="exhaustionPolicy">Resource-exhaustion policy forwarded to the base <see cref="ResourceNode"/>.</param>
    /// <param name="newIndexFieldIds">Optional set of FieldIds for newly added indexes that need creating instead of loading.
    /// When non-null, indexes for these fields are created fresh; all other indexes are loaded from disk.</param>
    /// <param name="changeSet">Change set threading segment-load dirty marks through the allocation; may be <c>null</c>.</param>
    /// <param name="restoreCollectionInfo">When <c>true</c>, reconnect the component-collection buffer map to the persisted segments (user tables); when
    /// <c>false</c>, start with an empty map (system tables, which re-derive their collection info from runtime registration).</param>
    internal ComponentTable(DatabaseEngine dbe, DBComponentDefinition definition, IResource parent, int componentSPI, int versionSPI,
        StorageMode storageMode = StorageMode.Versioned, ExhaustionPolicy exhaustionPolicy = ExhaustionPolicy.None,
        HashSet<int> newIndexFieldIds = null, ChangeSet changeSet = null, bool restoreCollectionInfo = false) :
        base($"ComponentTable_{definition.Name}", ResourceType.ComponentTable, parent, exhaustionPolicy)
    {
        DBE = dbe;
        Definition = definition;
        StorageMode = storageMode;
        Discipline = definition.DefaultDiscipline;

        // Transient data doesn't survive restart — create a fresh empty table
        if (storageMode == StorageMode.Transient)
        {
            CreateTransientSegments(dbe);
            return;
        }

        var mmf = DBE.MMF;

        ComponentSegment     = mmf.LoadChunkBasedSegment(componentSPI, ComponentTotalSize);

        // Versioned only: load revision chain segment
        if (storageMode == StorageMode.Versioned)
        {
            CompRevTableSegment = mmf.LoadChunkBasedSegment(versionSPI, ComponentRevisionManager.CompRevChunkSize);

            // PS-20: a crash can leave a chain lock held in the data file, its holder gone. Freed here, before anything of this open takes one.
            if (DBE.CrashRecoveryAtOpen)
            {
                ChainLocksResetAtOpen = ComponentRevisionManager.ResetChainLocksAfterCrash(CompRevTableSegment, DBE);
            }

            QuarantineChainFrees(mmf);
        }

        BuildIndexedFieldInfo(true, changeSet, newIndexFieldIds);
        ViewRegistry = new ViewRegistry(IndexedFieldInfos.Length);

        // On reopen, restore HasCollections + the collection-field table — but ONLY for user tables (restoreCollectionInfo). User-table load sites pass true;
        // they run AFTER the component-collection segment pool has been reloaded, so GetComponentCollectionVSBS reconnects to the existing segment. The system
        // tables (e.g. ComponentR1.Fields) are constructed BEFORE that reload and re-derive their CC from runtime registration, so they pass false — calling
        // BuildComponentCollectionInfo there would fresh-allocate and orphan the persisted segment (losing the field definitions → corrupt migration). See #387.
        if (restoreCollectionInfo)
        {
            BuildComponentCollectionInfo(changeSet);
        }

        // Text fields need no such guard: the text segment loads before any table, and no system table declares a String1024.
        BuildTextFieldInfo();

        if (storageMode == StorageMode.SingleVersion)
        {
            DirtyBitmap = new DirtyBitmap(ComponentSegment.ChunkCapacity);
            InitializeShadowTracking();
        }
    }

    /// <summary>
    /// Migration constructor: uses pre-created component and revision segments from schema migration, while loading index segments from their persisted SPIs.
    /// Only valid for Versioned components.
    /// </summary>
    internal ComponentTable(DatabaseEngine dbe, DBComponentDefinition definition, IResource parent, ChunkBasedSegment<PersistentStore> componentSegment,
        ChunkBasedSegment<PersistentStore> revisionSegment,
        ExhaustionPolicy exhaustionPolicy = ExhaustionPolicy.None, HashSet<int> newIndexFieldIds = null, ChangeSet changeSet = null, bool restoreCollectionInfo = false) :
        base($"ComponentTable_{definition.Name}", ResourceType.ComponentTable, parent, exhaustionPolicy)
    {
        Debug.Assert(definition.StorageMode == StorageMode.Versioned, "Schema migration only applies to Versioned components");
        DBE = dbe;
        Definition = definition;
        StorageMode = StorageMode.Versioned;
        var mmf = DBE.MMF;

        ComponentSegment = componentSegment;
        CompRevTableSegment = revisionSegment;
        QuarantineChainFrees(mmf);

        BuildIndexedFieldInfo(true, changeSet, newIndexFieldIds);
        ViewRegistry = new ViewRegistry(IndexedFieldInfos.Length);

        // See the load ctor: restore CC info only for user tables (restoreCollectionInfo). Migration may shift field offsets, so the table is rebuilt from the
        // NEW definition. Migrated user tables are constructed after the segment-pool reload, so reconnection is safe; system tables never use this ctor.
        if (restoreCollectionInfo)
        {
            BuildComponentCollectionInfo(changeSet);
        }

        BuildTextFieldInfo();
    }

    /// <summary>
    /// Creates heap-backed segments for Transient storage mode. Each CBS gets its own TransientStore
    /// instance to avoid struct-copy divergence of mutable <c>_pageCount</c> field.
    /// </summary>
    private void CreateTransientSegments(DatabaseEngine dbe)
    {
        var opts = dbe.TransientOptions;
        var em = dbe.EpochManager;

        // Component data segment.
        // Order matters: allocate the initial pages BEFORE constructing the segment. TransientStore is a struct and the segment's base LogicalSegment copies it
        // by value in its ctor — allocating after construction would leave the segment's copy at _pageCount=0, so the first Grow re-allocates duplicate page
        // indices and corrupts the forward chain. Allocating first means the ctor captures the correct _pageCount.
        _transientComponentStore = new TransientStore(opts, dbe.MemoryAllocator, em, this);
        var compStore = _transientComponentStore.Value;
        Span<int> compPages = stackalloc int[ComponentSegmentStartingSize];
        compStore.AllocatePages(ref compPages, 0, null);
        TransientComponentSegment = new ChunkBasedSegment<TransientStore>(em, compStore, ComponentTotalSize);
        TransientComponentSegment.Create(PageBlockType.None, StorageSegmentKind.Component, compPages);

        // Default index segment (for PK B+Tree and non-String64 secondary indexes). Allocate-before-construct, see note above.
        _transientDefaultIndexStore = new TransientStore(opts, dbe.MemoryAllocator, em, this);
        var idxStore = _transientDefaultIndexStore.Value;
        Span<int> idxPages = stackalloc int[MainIndexSegmentStartingSize];
        idxStore.AllocatePages(ref idxPages, 0, null);
        TransientDefaultIndexSegment = new ChunkBasedSegment<TransientStore>(em, idxStore, sizeof(Index64Chunk));
        TransientDefaultIndexSegment.Create(PageBlockType.None, StorageSegmentKind.Index, idxPages);

        // String64 index segment. Allocate-before-construct, see note above.
        _transientString64IndexStore = new TransientStore(opts, dbe.MemoryAllocator, em, this);
        var s64Store = _transientString64IndexStore.Value;
        Span<int> s64Pages = stackalloc int[MainIndexSegmentStartingSize];
        s64Store.AllocatePages(ref s64Pages, 0, null);
        TransientString64IndexSegment = new ChunkBasedSegment<TransientStore>(em, s64Store, sizeof(IndexString64Chunk));
        TransientString64IndexSegment.Create(PageBlockType.None, StorageSegmentKind.Index, s64Pages);

        BuildIndexedFieldInfo(false);
        ViewRegistry = new ViewRegistry(IndexedFieldInfos.Length);
        BuildTextFieldInfo();
        if (HasText)
        {
            // Allocate-before-construct, see the component segment above.
            _transientTextStore = new TransientStore(opts, dbe.MemoryAllocator, em, this);
            var textStore = _transientTextStore.Value;
            Span<int> textPages = stackalloc int[ComponentSegmentStartingSize];
            textStore.AllocatePages(ref textPages, 0, null);
            TransientTextSegment = new ChunkBasedSegment<TransientStore>(em, textStore, TextChunks.Stride);
            TransientTextSegment.Create(PageBlockType.None, StorageSegmentKind.Text, textPages);
        }

        if (IndexedFieldInfos.Length > 0)
        {
            HasShadowableIndexes = true;
            DirtyBitmap = new DirtyBitmap(TransientComponentSegment.ChunkCapacity);
            ShadowBitmap = new DirtyBitmap(TransientComponentSegment.ChunkCapacity);
            FieldShadowBuffers = new FieldShadowBuffer[IndexedFieldInfos.Length];
            for (int i = 0; i < IndexedFieldInfos.Length; i++)
            {
                FieldShadowBuffers[i] = new FieldShadowBuffer();
            }
        }
    }

    private void BuildIndexedFieldInfo(bool load, ChangeSet changeSet = null, HashSet<int> newIndexFieldIds = null)
    {
        // Crash recovery (RB-01): persisted secondary indexes are never trusted post-crash. On the crash path (a WAL window exists at open), clear the shared
        // index segments torn-safely — FreeChunk by bitmap, never reading a (possibly torn) node page — and force EVERY indexed field into create-mode so the
        // trees are recreated EMPTY here. Phase-5 (DatabaseEngine.RebuildSecondaryIndexes, after apply+scrub) repopulates them from the final HEAD data.
        if (load && DBE.CrashRecoveryAtOpen)
        {
            newIndexFieldIds = CollectAllIndexedFieldIds(newIndexFieldIds);
        }

        var l = new List<IndexedFieldInfo>();

        var ro = ComponentOverhead;

        // Each secondary index uses Field.FieldId as its stable directory key.
        // This is order-independent and survives schema evolution (FieldIds are immutable once assigned).
        for (int i = 0, j = 0; i < Definition.MaxFieldId; i++)
        {
            var f = Definition[i];
            if (f == null || !f.HasIndex)
            {
                continue;
            }

            // Reject up front rather than corrupt memory later (issue #658). SingleVersion and Transient components are mutated IN PLACE, so their index
            // maintenance is deferred to the tick fence: the pre-mutation key is captured into a FieldShadowBuffer as a KeyBytes8 — an 8-BYTE struct —
            // via KeyBytes8.FromPointer(ptr, ifi.Size). A String64 field is 64 bytes, so that capture memcpy's 56 bytes past the destination and smashes
            // the stack on the entity's first write. Nothing in the shadow or view-delta path can carry a key this wide today.
            // Versioned is unaffected and deliberately still allowed: it copies-on-write and reconciles at commit, passing raw pointers to the B+Tree, and
            // its only KeyBytes8 use sits inside the view-notification loop — which is empty for a String64 field, since the query layer refuses that key
            // type for predicates (QueryResolverHelper.MapFieldTypeToKeyType), so no view can ever register on one.
            if (f.Type == FieldType.String64 && StorageMode != StorageMode.Versioned)
            {
                ThrowHelper.ThrowInvalidOp(
                    $"Component '{Name}' declares [Index] on String64 field '{f.Name}', but the component is {StorageMode}. In-place storage modes capture "
                    + "index keys through an 8-byte shadow buffer that cannot hold a 64-byte key. Use StorageMode.Versioned for this component, or drop the "
                    + "index on that field. Tracked by https://github.com/Log2n-io/Typhon/issues/667");
            }

            // During schema evolution: newly added indexes use create mode; existing indexes use load mode
            var useLoad = load && (newIndexFieldIds == null || !newIndexFieldIds.Contains(f.FieldId));

            var fi = new IndexedFieldInfo
            {
                OffsetToField = ro + f.OffsetInComponentStorage,
                Size          = f.SizeInComponentStorage,
                AllowMultiple = f.IndexAllowMultiple,
            };
            fi.OffsetToIndexElementId = fi.AllowMultiple ? (Definition.EntityPKOverheadSize + j++ * sizeof(int)) : 0;
            l.Add(fi);
        }

        IndexedFieldInfos = l.ToArray();
        _indexLayoutVersion++;
    }


    /// <summary>Returns every indexed FieldId in this table's schema, unioned with <paramref name="seed"/> (any migration-new fields). Used on the crash path to
    /// force all secondary indexes into create-mode so they are rebuilt from data rather than loaded (RB-01).</summary>
    private HashSet<int> CollectAllIndexedFieldIds(HashSet<int> seed)
    {
        var all = seed != null ? new HashSet<int>(seed) : new HashSet<int>();
        for (var i = 0; i < Definition.MaxFieldId; i++)
        {
            var f = Definition[i];
            if (f != null && f.HasIndex)
            {
                all.Add(f.FieldId);
            }
        }

        return all;
    }

    /// <summary>
    /// Derive the spatial field's layout metadata into <see cref="SpatialIndex"/>. Called from the create constructor and, on the load path, by
    /// <c>DatabaseEngine</c> once the table is constructed — the load constructors do not call it themselves, which is the same shape as the
    /// <c>LoadSpatialBootstrap</c> call it replaced.
    /// </summary>
    /// <remarks>
    /// <para><b>Allocation-free since #872 step 13, and identical on both paths for the same reason.</b> This method used to allocate up to three persisted
    /// <c>StorageSegmentKind.Spatial</c> segments per spatial component — an entity R-Tree, its back-pointer segment and a Layer-1 occupancy hashmap — for an
    /// index nothing had written since #666. Everything it produces now is derived from the schema attribute, so there is nothing to persist and nothing to
    /// reload: the load path calls this with no arguments exactly as the create path does, and the <c>spatial.&lt;component&gt;</c> bootstrap entry that used
    /// to carry the segment roots is gone with it.</para>
    /// </remarks>
    internal void BuildSpatialIndex()
    {
        var sf = Definition.SpatialField;
        var fieldInfo = new SpatialFieldInfo(ComponentOverhead + sf.OffsetInComponentStorage, sf.SizeInComponentStorage, sf.SpatialFieldType,
            sf.SpatialCellSize, sf.SpatialMode, sf.SpatialCategory);

        SpatialIndex = new SpatialIndexState(fieldInfo, SpatialNodeDescriptor.ForVariant(fieldInfo.ToVariant()));
    }

    /// <summary>
    /// Initializes shadow tracking infrastructure for SV tick-boundary index/view maintenance.
    /// Called after BuildIndexedFieldInfo when StorageMode == SingleVersion.
    /// </summary>
    private void InitializeShadowTracking()
    {
        if (IndexedFieldInfos.Length == 0)
        {
            return;
        }

        HasShadowableIndexes = true;
        ShadowBitmap = new DirtyBitmap(ComponentSegment.ChunkCapacity);
        FieldShadowBuffers = new FieldShadowBuffer[IndexedFieldInfos.Length];
        for (int i = 0; i < IndexedFieldInfos.Length; i++)
        {
            FieldShadowBuffers[i] = new FieldShadowBuffer();
        }
    }

    /// <summary>
    /// Returns the FieldId associated with an IndexedFieldInfo by reverse lookup.
    /// </summary>
    private int GetFieldIdForIndex(IndexedFieldInfo ifi)
    {
        var ro = ComponentOverhead;
        for (int i = 0; i < Definition.MaxFieldId; i++)
        {
            var f = Definition[i];
            if (f != null && f.HasIndex && ro + f.OffsetInComponentStorage == ifi.OffsetToField)
            {
                return f.FieldId;
            }
        }
        return -1;
    }

    private void BuildComponentCollectionInfo(ChangeSet changeSet = null)
    {
        List<CollectionFieldInfo> fields = null;
        foreach (var field in Definition.FieldsByName.Values)
        {
            if (field.Type != FieldType.Collection)
            {
                continue;
            }

            var vsbs = DBE.GetComponentCollectionVSBS(field.DotNetUnderlyingType, changeSet);
            (fields ??= []).Add(new CollectionFieldInfo(field.OffsetInComponentStorage, field.FieldSize, (ushort)field.FieldId, vsbs));
            _flags |= ComponentTableFlags.HasCollections;
        }

        if (fields == null)
        {
            CollectionFields = [];
            RebuildOutOfLineHandleRanges();
            return;
        }

        // Field order follows FieldsByName enumeration, which is not offset order. Sort by offset so the emitted CollectionDelta records — and therefore the
        // recovery fold's per-field keys — appear in a layout-stable order regardless of how the schema dictionary happens to enumerate.
        fields.Sort(static (a, b) => a.OffsetInComponentStorage.CompareTo(b.OffsetInComponentStorage));

        CollectionFields = [.. fields];
        RebuildOutOfLineHandleRanges();
    }

    /// <summary>
    /// Builds <see cref="TextFields"/> from the definition and binds a persistent table that has one to the database's text segment, created on first use. A
    /// Transient table's own heap-backed text segment is created by its caller.
    /// </summary>
    private void BuildTextFieldInfo()
    {
        List<TextFieldInfo> fields = null;
        foreach (var field in Definition.FieldsByName.Values)
        {
            if (field.Type != FieldType.String1024 || field.IsStatic)
            {
                continue;
            }

            (fields ??= []).Add(new TextFieldInfo(field.OffsetInComponentStorage, (ushort)field.FieldId));
            _flags |= ComponentTableFlags.HasText;
        }

        if (fields == null)
        {
            TextFields = [];
            RebuildOutOfLineHandleRanges();
            return;
        }

        // Offset order, as the collection fields: the records a commit emits, and so the recovery fold's keys, appear in a layout-stable order.
        fields.Sort(static (a, b) => a.OffsetInComponentStorage.CompareTo(b.OffsetInComponentStorage));
        TextFields = [.. fields];
        RebuildOutOfLineHandleRanges();
        if (StorageMode != StorageMode.Transient)
        {
            TextSegment = DBE.GetOrCreateTextSegment();
        }
    }

    /// <summary>Recomputes <see cref="OutOfLineHandleRanges"/> from <see cref="CollectionFields"/> and <see cref="TextFields"/>.</summary>
    private void RebuildOutOfLineHandleRanges()
    {
        var ranges = new uint[CollectionFields.Length + TextFields.Length];
        var i = 0;
        foreach (var f in CollectionFields)
        {
            ranges[i++] = ((uint)f.OffsetInComponentStorage << 16) | (uint)(ushort)f.HandleSize;
        }

        foreach (var f in TextFields)
        {
            ranges[i++] = ((uint)f.OffsetInComponentStorage << 16) | sizeof(int);
        }

        OutOfLineHandleRanges = ranges;
    }

    /// <summary>
    /// Creates one field's B+Tree in <paramref name="s"/>, picking the variant from the field's key type and multiplicity.
    /// </summary>
    /// <remarks>
    /// Generic over the store since #655. The Transient and Persistent factories were identical switches differing only in the instantiation, and the cluster
    /// path now needs both — a Transient component in a cluster-backed archetype indexes into a heap-backed segment, everything else into a persisted one.
    /// </remarks>
    internal static BTreeBase<TStore> CreateIndexForFieldCore<TStore>(DBComponentDefinition.Field field, BTreeStableKey key, bool load,
        ChunkBasedSegment<TStore> s, ChangeSet changeSet = null)
        where TStore : struct, IPageStore
    {
        BTreeBase<TStore> index = field.Type switch
        {
            FieldType.Byte => field.IndexAllowMultiple
                ? new ByteMultipleBTree<TStore>(s, load, key, changeSet)
                : new ByteSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.Short => field.IndexAllowMultiple
                ? new ShortMultipleBTree<TStore>(s, load, key, changeSet)
                : new ShortSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.Int => field.IndexAllowMultiple
                ? new IntMultipleBTree<TStore>(s, load, key, changeSet)
                : new IntSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.Long => field.IndexAllowMultiple
                ? new LongMultipleBTree<TStore>(s, load, key, changeSet)
                : new LongSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.UByte => field.IndexAllowMultiple
                ? new UByteMultipleBTree<TStore>(s, load, key, changeSet)
                : new UByteSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.UShort => field.IndexAllowMultiple
                ? new UShortMultipleBTree<TStore>(s, load, key, changeSet)
                : new UShortSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.UInt => field.IndexAllowMultiple
                ? new UIntMultipleBTree<TStore>(s, load, key, changeSet)
                : new UIntSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.ULong => field.IndexAllowMultiple
                ? new ULongMultipleBTree<TStore>(s, load, key, changeSet)
                : new ULongSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.Float => field.IndexAllowMultiple
                ? new FloatMultipleBTree<TStore>(s, load, key, changeSet)
                : new FloatSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.Double => field.IndexAllowMultiple
                ? new DoubleMultipleBTree<TStore>(s, load, key, changeSet)
                : new DoubleSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.Char => field.IndexAllowMultiple
                ? new CharMultipleBTree<TStore>(s, load, key, changeSet)
                : new CharSingleBTree<TStore>(s, load, key, changeSet),
            FieldType.String64 => field.IndexAllowMultiple
                ? new String64MultipleBTree<TStore>(s, load, key, changeSet)
                : new String64SingleBTree<TStore>(s, load, key, changeSet),
            _                  => null
        };
        if (index != null)
        {
            index.Sparse = field.IndexSparse;
        }

        return index;
    }

    /// <summary>
    /// Creates a B+Tree index for a field on the given segment. Used by schema evolution to pre-create indexes
    /// on existing segments before the ComponentTable is fully loaded.
    /// </summary>
    internal static BTreeBase<PersistentStore> CreateIndexForFieldStatic(DBComponentDefinition.Field field, BTreeStableKey key, bool load,
        ChunkBasedSegment<PersistentStore> segment, ChangeSet changeSet = null)
        => CreateIndexForFieldCore(field, key, load, segment, changeSet);

    /// <summary>
    /// A Versioned table's revision and content chunks are named by the data file's chains: their frees wait for a checkpoint before reuse (#1251).
    /// </summary>
    private void QuarantineChainFrees(PagedMMF mmf)
    {
        CompRevTableSegment.QuarantineFrees(mmf);
        ComponentSegment.QuarantineFrees(mmf);
    }

    /// <summary>Releases the table's owned persistent and transient segments (and the heap-backed transient stores). Idempotent — a second call is a no-op.</summary>
    /// <param name="disposing"><c>true</c> when disposing deterministically; <c>false</c> when running from the finalizer.</param>
    protected override void Dispose(bool disposing)
    {
        if (ComponentSegment == null && TransientComponentSegment == null)
        {
            return;
        }

        if (disposing)
        {
            // Persistent segments
            if (CompRevTableSegment != null)
            {
                DBE?.MMF?.UnregisterFreeQuarantine(CompRevTableSegment);
                DBE?.MMF?.UnregisterFreeQuarantine(ComponentSegment);
            }

            CompRevTableSegment?.Dispose();
            ComponentSegment?.Dispose();

            // Transient segments
            TransientTextSegment?.Dispose();
            TransientString64IndexSegment?.Dispose();
            TransientDefaultIndexSegment?.Dispose();
            TransientComponentSegment?.Dispose();

            // Transient stores (release heap-pinned memory blocks)
            _transientTextStore?.Dispose();
            _transientString64IndexStore?.Dispose();
            _transientDefaultIndexStore?.Dispose();
            _transientComponentStore?.Dispose();

            ComponentSegment = null;
            TransientComponentSegment = null;
        }
        base.Dispose(disposing);
    }
}