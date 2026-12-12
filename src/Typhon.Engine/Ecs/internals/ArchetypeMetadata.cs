using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using Typhon.Engine.internals;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Internals;

/// <summary>
/// Metadata for a registered archetype: identity, component slots, parent-child graph, and per-archetype entity storage.
/// Populated during static initialization; its derived graphs are rebuilt by <see cref="ArchetypeRegistry.Freeze"/>, and otherwise it does not change.
/// </summary>
internal class ArchetypeMetadata
{
    /// <summary>
    /// The archetype's <b>catalog id</b>: engine-assigned at registration (#514 D1 — not author-set, and not read from the <c>[Archetype]</c> attribute),
    /// process-global and dense from 1. This is the id every per-archetype engine table is indexed by, and the one <c>Archetype&lt;T&gt;.CatalogId</c> exposes.
    /// </summary>
    /// <remarks>
    /// <b>It is NOT the id embedded in an <see cref="EntityId"/>.</b> Those low 16 bits carry the per-database <i>routing</i> id
    /// (<c>DatabaseEngine.RoutingIdOf</c>, persisted as <c>ArchetypeR1.RoutingId</c>); go from one to the other with
    /// <c>DatabaseEngine.GetMetaByRouting</c>. The two counters start at 1 independently, so they often coincide in a single-database process and diverge
    /// without warning as soon as they do not.
    /// </remarks>
    public ushort ArchetypeId;

    /// <summary>Schema revision from [Archetype(Revision)] attribute.</summary>
    public int Revision;

    /// <summary>Total component count (own + inherited). Max 16.</summary>
    public byte ComponentCount;

    /// <summary>Parent archetype ID. <see cref="NoParent"/> (0xFFFF) for root archetypes.</summary>
    public ushort ParentArchetypeId = NoParent;

    /// <summary>Sentinel value indicating no parent archetype (root). Outside the valid 12-bit ArchetypeId range.</summary>
    public const ushort NoParent = 0xFFFF;

    /// <summary>Direct children (mutable during registration, frozen after).</summary>
    public readonly List<ushort> ChildArchetypeIds = [];

    /// <summary>Self + all descendants (populated during Freeze).</summary>
    public ushort[] SubtreeArchetypeIds;

    /// <summary>CLR type of the archetype class.</summary>
    public Type ArchetypeType;

    /// <summary>The load context <see cref="ArchetypeType"/> lives in: an engine consumes the archetypes of its own (#554).</summary>
    public AssemblyLoadContext LoadContext;

    /// <summary>
    /// Durable schema name — the stable per-DB identity persisted in <c>ArchetypeR1.Name</c> and matched on reopen to restore this archetype's routing id.
    /// From <c>[Archetype(Name = ...)]</c>; defaults to the CLR type's simple name. This — not the CLR type name — is the durability match key (#514 D4).
    /// </summary>
    public string Name;

    /// <summary>Former durable <see cref="Name"/> (from <c>[Archetype(PreviousName = ...)]</c>); matched on reopen after <see cref="Name"/> so a renamed archetype
    /// keeps its routing id. Null when never renamed.</summary>
    public string PreviousName;

    /// <summary>Optional human-readable label from <c>[Archetype(Alias = ...)]</c>; null when unset (callers fall back to the type name).</summary>
    public string Alias;

    /// <summary>
    /// Durability window for this archetype's SingleVersion cluster values, from <c>[Archetype(ClusterDurability = ...)]</c> (#568). Read by the tick fence to
    /// decide whether to emit WAL records for dirty entities; every other fence duty (dormancy, AABB, dirty ring, change-filtered dispatch) runs regardless.
    /// </summary>
    public ClusterDurability ClusterDurability;

    // ═══════════════════════════════════════════════════════════════════════
    // Slot mapping
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>[slotIndex] → ComponentTypeId. Length == ComponentCount.</summary>
    internal int[] _componentTypeIds;

    /// <summary>ComponentTypeId → slotIndex (flat array, 0xFF = not present). Replaces Dictionary for O(1) array-indexed lookup.</summary>
    internal byte[] _typeIdToSlot;

    // ═══════════════════════════════════════════════════════════════════════
    // Schema-level component type mapping (immutable after static registration)
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>[slotIndex] → CLR Type of the component at this slot. Length == ComponentCount.</summary>
    /// <remarks>
    /// <c>ArchetypeRegistry.BuildCascadeGraph</c> reflects over these types' fields to discover <c>EntityLink&lt;T&gt;</c> cascade edges.
    /// <see cref="DynamicallyAccessedMembersAttribute"/> cannot be applied here — it is only valid on fields of type <see cref="Type"/> or
    /// <see cref="string"/>, not <c>Type[]</c> (IL2097) — so the requirement is documented and suppressed at the reflection site instead. #409
    /// </remarks>
    internal Type[] _slotToComponentType;

    /// <summary>Cached entity record size: 14 + ComponentCount * 4 bytes (legacy), or 19 bytes (cluster).</summary>
    internal int _entityRecordSize;

    // ═══════════════════════════════════════════════════════════════════════
    // Cluster storage (set during DatabaseEngine.InitializeArchetypes)
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>True if this archetype uses cluster storage (all SV, no non-Dynamic spatial).</summary>
    internal bool IsClusterEligible;

    /// <summary>True if cluster-eligible AND at least one component has indexed fields.
    /// Gates per-archetype B+Tree creation and shadow capture in the cluster write path.</summary>
    internal bool HasClusterIndexes;

    /// <summary>True if cluster-eligible AND has a dynamic spatial-indexed component.
    /// Gates per-archetype R-Tree creation and cluster spatial maintenance.</summary>
    internal bool HasClusterSpatial;

    /// <summary>Precomputed cluster layout. Non-null only when <see cref="IsClusterEligible"/> is true.</summary>
    internal ArchetypeClusterInfo ClusterLayout;

    /// <summary>Bitmask of component slots that use Versioned storage mode. Bit N set = slot N is Versioned.</summary>
    internal ushort VersionedSlotMask;

    /// <summary>Number of Versioned component slots (PopCount of <see cref="VersionedSlotMask"/>).</summary>
    internal byte VersionedSlotCount;

    /// <summary>Bitmask of component slots that use Transient storage mode. Bit N set = slot N is Transient.</summary>
    internal ushort TransientSlotMask;

    /// <summary>Number of Transient component slots (PopCount of <see cref="TransientSlotMask"/>).</summary>
    internal byte TransientSlotCount;

    /// <summary>
    /// Bitmask of component slots whose component declares an out-of-line field — a <c>ComponentCollection</c> or a <c>String1024</c>. <c>EntityRefMut.Set</c>
    /// tests it to keep the stored handles (#1362, #1094).
    /// </summary>
    internal ushort CollectionSlotMask;

    /// <summary>
    /// The slot of the component carrying the archetype's <c>[RealmKey]</c>, as a bit; 0 for an archetype without one. Set once its spatial state has
    /// resolved the key. <c>EntityRefMut.Set</c> tests it to validate a realm change at the call (RM-05).
    /// </summary>
    internal ushort RealmKeySlotMask;

    /// <summary>
    /// The bit of the cluster <c>[SpatialIndex]</c> component's slot, 0 for a non-spatial archetype. <c>EntityRefMut.Set</c> refuses a non-finite position
    /// there at the call (CA-01, #1652): the fence would have to place it in a cell, and cannot.
    /// </summary>
    internal ushort SpatialSlotMask;

    /// <summary><see cref="RealmKeySlotMask"/> | <see cref="SpatialSlotMask"/>: nonzero sends <c>EntityRefMut.Set</c> to its checked path.</summary>
    internal ushort CheckedSetSlotMask => (ushort)(RealmKeySlotMask | SpatialSlotMask);


    // ═══════════════════════════════════════════════════════════════════════
    // Cascade delete graph (populated during Freeze)
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Children that should be cascade-deleted when an entity of this archetype is destroyed.
    /// Null or empty if no cascade targets. Populated during <see cref="ArchetypeRegistry.Freeze"/>.
    /// </summary>
    internal List<CascadeTarget> _cascadeTargets;

    /// <summary>
    /// This archetype's own cascade foreign keys, as a child: (component slot, field offset) of each <c>EntityLink</c> declared
    /// <c>OnParentDelete = Delete</c>. Null when it has none. A commit pointing one at a parent passes the referential check (CASC-02).
    /// </summary>
    internal (byte Slot, int FieldOffset)[] _cascadeFks;

    private ulong[] _spawnAccessFootprint;
    private ulong[] _destroyAccessFootprint;

    /// <summary>
    /// DV-01 (#1650): the components a spawn of this archetype writes, as a bitset over <see cref="AccessTypeIds"/> — every slot,
    /// since a spawn creates them all. Built on first use, after <see cref="ArchetypeRegistry.Freeze"/>.
    /// </summary>
    internal ulong[] SpawnAccessFootprint => Volatile.Read(ref _spawnAccessFootprint) ?? Publish(ref _spawnAccessFootprint, BuildFootprint(false));

    /// <summary>
    /// DV-01 (#1650): the components a destroy of this archetype writes: its own slots and those of every archetype the delete cascades to (and their
    /// sub-archetypes), transitively.
    /// </summary>
    internal ulong[] DestroyAccessFootprint => Volatile.Read(ref _destroyAccessFootprint) ?? Publish(ref _destroyAccessFootprint, BuildFootprint(true));

    /// <summary>Drops both footprints: <see cref="ArchetypeRegistry.Freeze"/> rebuilt the cascade graph they derive from.</summary>
    internal void ResetAccessFootprints()
    {
        Volatile.Write(ref _spawnAccessFootprint, null);
        Volatile.Write(ref _destroyAccessFootprint, null);
    }

    /// <summary>Release-publishes a footprint filled before the store (arm64: a reader on another thread must not see its words unwritten).</summary>
    private static ulong[] Publish(ref ulong[] field, ulong[] built)
    {
        Volatile.Write(ref field, built);
        return built;
    }

    private ulong[] BuildFootprint(bool cascade)
    {
        ulong[] bits = [];
        var visited = new HashSet<ushort>();
        AddFootprint(this, cascade, ref bits, visited);
        return bits;
    }

    private static void AddFootprint(ArchetypeMetadata meta, bool cascade, ref ulong[] bits, HashSet<ushort> visited)
    {
        if (meta == null || !visited.Add(meta.ArchetypeId))
        {
            return;
        }
        if (meta._slotToComponentType != null)
        {
            foreach (var t in meta._slotToComponentType)
            {
                AccessTypeIds.Set(ref bits, AccessTypeIds.Of(t));
            }
        }
        if (!cascade || meta._cascadeTargets == null)
        {
            return;
        }
        foreach (var target in meta._cascadeTargets)
        {
            var child = ArchetypeRegistry.GetMetadata(target.ChildArchetypeId);
            AddFootprint(child, true, ref bits, visited);
            if (child?.SubtreeArchetypeIds != null)
            {
                foreach (var sub in child.SubtreeArchetypeIds)
                {
                    AddFootprint(ArchetypeRegistry.GetMetadata(sub), true, ref bits, visited);
                }
            }
        }
    }

    /// <summary>Get the slot index for a component type ID. Throws if the component is not part of this archetype.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte GetSlot(int componentTypeId)
    {
        var arr = _typeIdToSlot;
        if ((uint)componentTypeId >= (uint)arr.Length || arr[componentTypeId] == 0xFF)
        {
            ThrowComponentNotInArchetype(componentTypeId);
        }
        return arr[componentTypeId];
    }

    /// <summary>Try to get the slot index for a component type ID. Returns false if not found.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetSlot(int componentTypeId, out byte slot)
    {
        var arr = _typeIdToSlot;
        if ((uint)componentTypeId < (uint)arr.Length)
        {
            slot = arr[componentTypeId];
            return slot != 0xFF;
        }
        slot = 0;
        return false;
    }

    /// <summary>Check whether this archetype has a component with the given type ID.</summary>
    public bool HasComponent(int componentTypeId)
    {
        var arr = _typeIdToSlot;
        return (uint)componentTypeId < (uint)arr.Length && arr[componentTypeId] != 0xFF;
    }

    /// <summary>Enumerate the CLR types of components in this archetype. Used by external tooling (Workbench Schema
    /// Inspector) to present the archetype's component set without reaching into internals.</summary>
    public IEnumerable<Type> GetComponentTypes()
    {
        var arr = _slotToComponentType;
        if (arr == null)
        {
            yield break;
        }

        for (int i = 0; i < arr.Length; i++)
        {
            if (arr[i] != null)
            {
                yield return arr[i];
            }
        }
    }

    /// <summary>True if this archetype uses cluster storage (fixed-size SoA chunks). False for legacy
    /// per-ComponentTable segment storage.</summary>
    public bool UsesClusterStorage => IsClusterEligible;

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private void ThrowComponentNotInArchetype(int componentTypeId) =>
        throw new InvalidOperationException(
            $"Component type ID {componentTypeId} is not part of archetype '{ArchetypeType?.Name}' (Id={ArchetypeId}). " +
            $"Ensure you are using a Comp<T> handle declared on this archetype.");
}

/// <summary>
/// Per-engine archetype runtime state. Each <see cref="DatabaseEngine"/> instance owns its own array of these, indexed
/// by <see cref="ArchetypeMetadata.ArchetypeId"/>. This separates per-engine mutable data (entity storage, key counters, ComponentTable bindings) from the
/// globally-shared immutable schema in <see cref="ArchetypeMetadata"/>.
/// </summary>
internal class ArchetypeEngineState
{
    /// <summary>[slotIndex] → ComponentTable that stores this component type for THIS engine. Length == ComponentCount.</summary>
    public ComponentTable[] SlotToComponentTable;

    /// <summary>Per-archetype HashMap storing EntityRecords keyed by EntityKey (long). Backed by THIS engine's MMF.</summary>
    public RawValuePagedHashMap<long, PersistentStore> EntityMap;

    /// <summary>Monotonic entity key counter. Use Interlocked.Increment for thread-safe generation.</summary>
    public long NextEntityKey;

    /// <summary>
    /// The <see cref="EntityMap"/> was opened from its persisted segment, not allocated by this open: the record of the archetype's entities, authoritative
    /// on a clean reopen even when empty. A map emptied by destroys used to read as one a migration had reallocated, and was rebuilt from chain heads (#1231).
    /// </summary>
    public bool EntityMapLoaded;

    /// <summary>Cluster storage state. Non-null for cluster-eligible archetypes.</summary>
    public ArchetypeClusterState ClusterState;

    /// <summary>
    /// Views subscribed to this archetype's whole-membership channel, plus the structural epoch their refresh gate reads (#790).
    /// </summary>
    /// <remarks>
    /// Lives here rather than on <see cref="ClusterState"/> because <see cref="ClusterState"/> is null for every archetype that is not
    /// cluster-eligible — "all SV, no non-Dynamic spatial" (<see cref="ArchetypeMetadata.IsClusterEligible"/>) — while an unfiltered
    /// <c>ToView()</c> over one of those is perfectly legal and says nothing about storage mode. Hanging the channel off the cluster state
    /// would leave those views on the O(N) re-query forever with nothing in the API explaining why.
    /// </remarks>
    /// <remarks>
    /// Assigned from the engine's per-catalog table, NOT allocated per state object. <c>InitializeArchetypes</c> is public, unguarded against a
    /// repeat call, and reallocates <c>_archetypeStates</c> / <c>_stateByRouting</c> wholesale — so a registry owned by the state object would be
    /// replaced under every view already subscribed to it, leaving them pointed at an orphan whose epoch can never move again. Views cannot be
    /// re-pointed (the engine does not know them), so the registry has to be the thing that survives.
    /// </remarks>
    public ArchetypeMembershipRegistry MembershipViews;
}

/// <summary>
/// Describes a cascade delete edge: when a parent entity is destroyed, find and destroy children in the specified child archetype via the FK index.
/// </summary>
internal struct CascadeTarget
{
    /// <summary>Archetype ID of the child that should be cascade-deleted.</summary>
    public ushort ChildArchetypeId;

    /// <summary>CLR Type of the child archetype (for logging).</summary>
    public Type ChildArchetypeType;

    /// <summary>Slot index of the component containing the FK field on the child archetype.</summary>
    public byte FkSlotIndex;

    /// <summary>Byte offset of the EntityLink&lt;T&gt; field within the component struct (from Marshal.OffsetOf).</summary>
    public int FkFieldOffset;
}
