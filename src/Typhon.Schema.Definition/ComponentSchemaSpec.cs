using JetBrains.Annotations;
using System;

namespace Typhon.Schema.Definition;

/// <summary>
/// Pure-data description of one component revision's schema: its identity, storage/durability defaults, and ordered fields.
/// Consumed by the engine's single build core (shared by reflection and the source generator) to produce the compiled component definition.
/// </summary>
[PublicAPI]
public readonly struct ComponentSchemaSpec
{
    /// <summary>Component name — the stable schema identity (from <see cref="ComponentAttribute.Name"/>).</summary>
    public string Name { get; }

    /// <summary>Component schema revision (from <see cref="ComponentAttribute.Revision"/>).</summary>
    public int Revision { get; }

    /// <summary>Storage mode for this component (from <see cref="ComponentAttribute.StorageMode"/>).</summary>
    public StorageMode StorageMode { get; }

    /// <summary>Default commit discipline (from <see cref="ComponentAttribute.DefaultDiscipline"/>); only meaningful for <see cref="StorageMode.SingleVersion"/>.</summary>
    public CommitDiscipline DefaultDiscipline { get; }

    /// <summary>The component's fields in declaration order (parent-first for inherited layouts). Never null.</summary>
    public ComponentFieldSpec[] Fields { get; }

    /// <summary>
    /// Whether <see cref="ComponentFieldSpec.Offset"/> was measured against the MANAGED layout — the one the engine reads components through.
    /// </summary>
    /// <remarks>
    /// The source generator measures each field with <c>Unsafe.ByteOffset</c> against a stack probe and sets this. Runtime reflection has only a
    /// <see cref="Type"/> to work from, so it reads <c>Marshal.OffsetOf</c> — the MARSHALLED layout — and leaves it clear. The two layouts agree for ordinary
    /// blittable primitives and diverge for <c>bool</c> (1 byte managed, 4 marshalled) and <c>char</c> (2 vs 1), which is why the distinction is recorded
    /// rather than assumed: a definition built from unmeasured offsets must not silently carry them into storage (#819).
    /// </remarks>
    public bool ManagedOffsets { get; }

    /// <summary>Creates a component schema spec.</summary>
    /// <param name="name">Component name (see <see cref="Name"/>).</param>
    /// <param name="revision">Schema revision (see <see cref="Revision"/>).</param>
    /// <param name="fields">Ordered field specs (see <see cref="Fields"/>).</param>
    /// <param name="storageMode">Storage mode (see <see cref="StorageMode"/>); default <see cref="StorageMode.Versioned"/>.</param>
    /// <param name="defaultDiscipline">Default commit discipline (see <see cref="DefaultDiscipline"/>); default <see cref="CommitDiscipline.TickFence"/>.</param>
    /// <param name="managedOffsets">Whether the field offsets describe the managed layout (see <see cref="ManagedOffsets"/>). Defaults to <c>false</c>
    /// deliberately: a caller that has not measured them must not be taken to have done so.</param>
    public ComponentSchemaSpec(
        string name,
        int revision,
        ComponentFieldSpec[] fields,
        StorageMode storageMode = StorageMode.Versioned,
        CommitDiscipline defaultDiscipline = CommitDiscipline.TickFence,
        bool managedOffsets = false)
    {
        Name = name;
        Revision = revision;
        Fields = fields;
        StorageMode = storageMode;
        DefaultDiscipline = defaultDiscipline;
        ManagedOffsets = managedOffsets;
    }
}

/// <summary>
/// Pure-data description of a single component field: its identity, CLR type, byte offset, and any array / index / foreign-key / spatial metadata.
/// The engine maps <see cref="DotNetType"/> to its stored field type and applies field-id resolution (schema migration) when building the definition,
/// so this spec carries the same inputs reflection would read from the struct — never a pre-resolved field id.
/// </summary>
[PublicAPI]
public readonly struct ComponentFieldSpec
{
    /// <summary>Field name — the schema-match key (from <see cref="FieldAttribute.Name"/> or the C# field name).</summary>
    public string Name { get; }

    /// <summary>Former field name, set when the field was renamed so the persisted field can be carried forward (from <see cref="FieldAttribute.PreviousName"/>); null when never renamed.</summary>
    public string PreviousName { get; }

    /// <summary>Explicit stable field id (from <see cref="FieldAttribute.FieldId"/>), or null to let the engine assign / resolve it.</summary>
    public int? ExplicitFieldId { get; }

    /// <summary>The backing CLR type of the field (e.g. <c>typeof(float)</c>). The engine maps this to its stored field type.</summary>
    public Type DotNetType { get; }

    /// <summary>Whether a nested component or collection element holds a String1024. Null when the generator cannot see the complete layout.</summary>
    public bool? ContainsText { get; init; }

    /// <summary>Byte offset of the field within the component's storage, computed once via <see cref="System.Runtime.InteropServices.Marshal.OffsetOf(System.Type,string)"/>.</summary>
    public int Offset { get; }

    /// <summary>True for a schema-static field — carried on the definition but excluded from per-entity storage and the field-id layout.</summary>
    public bool IsStatic { get; }

    /// <summary>Fixed element count when the field is an array; <c>0</c> for a scalar field.</summary>
    public int ArrayLength { get; }

    /// <summary>True when the field carries a scalar index (<see cref="IndexAttribute"/>).</summary>
    public bool HasIndex { get; }

    /// <summary>True when the index permits multiple entities per key (non-unique). Only meaningful when <see cref="HasIndex"/> is true.</summary>
    public bool IndexAllowMultiple { get; }

    /// <summary>True when the index skips key 0 (<see cref="IndexAttribute.Sparse"/>). Only meaningful when <see cref="HasIndex"/> is true.</summary>
    public bool IndexSparse { get; }

    /// <summary>True when the field is a foreign key (<see cref="ForeignKeyAttribute"/>) referencing another component's entities.</summary>
    public bool IsForeignKey { get; }

    /// <summary>The target component type the foreign key points at (from <see cref="ForeignKeyAttribute.TargetComponentType"/>); null unless <see cref="IsForeignKey"/> is true.</summary>
    public Type ForeignKeyTargetType { get; }

    /// <summary>True when the field carries a spatial index (<see cref="SpatialIndexAttribute"/>). At most one spatial field is allowed per component.</summary>
    public bool HasSpatialIndex { get; }

    /// <summary>Broadphase cell size (from <see cref="SpatialIndexAttribute.CellSize"/>); <c>0</c> selects the engine default. Meaningful when <see cref="HasSpatialIndex"/>.</summary>
    public float SpatialCellSize { get; }

    /// <summary>Whether the spatial index is static or dynamic (from <see cref="SpatialIndexAttribute.Mode"/>). Meaningful when <see cref="HasSpatialIndex"/>.</summary>
    public SpatialMode SpatialMode { get; }

    /// <summary>Archetype-level category bitmask for spatial broadphase filtering (from <see cref="SpatialIndexAttribute.Category"/>). Meaningful when <see cref="HasSpatialIndex"/>.</summary>
    public uint SpatialCategory { get; }

    /// <summary>True when the field is the component's realm key (<see cref="RealmKeyAttribute"/>): a <see cref="ushort"/> naming the entity's realm.</summary>
    public bool IsRealmKey { get; }

    /// <summary>Creates a component field spec. Only <paramref name="name"/>, <paramref name="dotNetType"/>, and <paramref name="offset"/> are required; the remaining metadata defaults to "absent".</summary>
    /// <param name="name">Field name (see <see cref="Name"/>).</param>
    /// <param name="dotNetType">Backing CLR type (see <see cref="DotNetType"/>).</param>
    /// <param name="offset">Byte offset within component storage (see <see cref="Offset"/>).</param>
    /// <param name="previousName">Former field name (see <see cref="PreviousName"/>).</param>
    /// <param name="explicitFieldId">Explicit field id (see <see cref="ExplicitFieldId"/>).</param>
    /// <param name="isStatic">Schema-static flag (see <see cref="IsStatic"/>).</param>
    /// <param name="arrayLength">Fixed array length (see <see cref="ArrayLength"/>).</param>
    /// <param name="hasIndex">Scalar-index flag (see <see cref="HasIndex"/>).</param>
    /// <param name="indexAllowMultiple">Non-unique index flag (see <see cref="IndexAllowMultiple"/>).</param>
    /// <param name="isForeignKey">Foreign-key flag (see <see cref="IsForeignKey"/>).</param>
    /// <param name="foreignKeyTargetType">Foreign-key target type (see <see cref="ForeignKeyTargetType"/>).</param>
    /// <param name="hasSpatialIndex">Spatial-index flag (see <see cref="HasSpatialIndex"/>).</param>
    /// <param name="spatialCellSize">Spatial cell size (see <see cref="SpatialCellSize"/>).</param>
    /// <param name="spatialMode">Spatial mode (see <see cref="SpatialMode"/>).</param>
    /// <param name="spatialCategory">Spatial category bitmask (see <see cref="SpatialCategory"/>).</param>
    /// <param name="isRealmKey">Realm-key flag (see <see cref="IsRealmKey"/>).</param>
    /// <param name="indexSparse">Sparse-index flag (see <see cref="IndexSparse"/>).</param>
    public ComponentFieldSpec(
        string name,
        Type dotNetType,
        int offset,
        string previousName = null,
        int? explicitFieldId = null,
        bool isStatic = false,
        int arrayLength = 0,
        bool hasIndex = false,
        bool indexAllowMultiple = false,
        bool isForeignKey = false,
        Type foreignKeyTargetType = null,
        bool hasSpatialIndex = false,
        float spatialCellSize = 0f,
        SpatialMode spatialMode = SpatialMode.Dynamic,
        uint spatialCategory = uint.MaxValue,
        bool isRealmKey = false,
        bool indexSparse = false)
    {
        Name = name;
        DotNetType = dotNetType;
        Offset = offset;
        PreviousName = previousName;
        ExplicitFieldId = explicitFieldId;
        IsStatic = isStatic;
        ArrayLength = arrayLength;
        HasIndex = hasIndex;
        IndexAllowMultiple = indexAllowMultiple;
        IsForeignKey = isForeignKey;
        ForeignKeyTargetType = foreignKeyTargetType;
        HasSpatialIndex = hasSpatialIndex;
        SpatialCellSize = spatialCellSize;
        SpatialMode = spatialMode;
        SpatialCategory = spatialCategory;
        IsRealmKey = isRealmKey;
        IndexSparse = indexSparse;
    }
}
