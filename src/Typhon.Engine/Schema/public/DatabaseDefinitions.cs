// unset

using JetBrains.Annotations;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Typhon.Schema.Definition;

namespace Typhon.Engine;

/// <summary>
/// Registry of component definitions for a database. Definitions are keyed by full name (name plus revision) and built either from
/// <c>[Component]</c>-annotated structs via <see cref="CreateFromAccessor{T}()"/> or explicitly via the fluent <see cref="CreateComponentBuilder"/>. Thread-safe.
/// </summary>
[PublicAPI]
public class DatabaseDefinitions
{
    private readonly Dictionary<string, DBComponentDefinition> _components;
    private Dictionary<string, DBObjectDefinition> _objects;
    private readonly Lock _componentLock = new();

    /// <summary>Number of registered component definitions.</summary>
    public int ComponentCount => _components.Count;

    /// <summary>Full names (see <see cref="DBComponentDefinition.FullName"/>) of all registered component definitions.</summary>
    public IEnumerable<string> ComponentNames => _components.Keys;

    /// <summary>Creates an empty definitions registry.</summary>
    public DatabaseDefinitions()
    {
        _components = new Dictionary<string, DBComponentDefinition>();
        _objects = new Dictionary<string, DBObjectDefinition>();
    }

    /// <summary>Starts building a component definition of the given name and revision fluently. Call <see cref="IDBComponentDefinitionBuilder.Build"/> to register it.</summary>
    /// <param name="name">Component name.</param>
    /// <param name="revision">Schema revision.</param>
    /// <returns>A builder for adding fields and a POCO type.</returns>
    public IDBComponentDefinitionBuilder CreateComponentBuilder(string name, int revision) => new DBComponentDefinitionBuilder(this, name, revision);

    /// <summary>Fluent builder for a component definition.</summary>
    public interface IDBComponentDefinitionBuilder
    {
        /// <summary>Adds a field of unmanaged type <typeparamref name="T"/> at the given byte offset.</summary>
        /// <typeparam name="T">The field's unmanaged CLR type.</typeparam>
        /// <param name="fieldId">Unique field identifier within the component.</param>
        /// <param name="name">Field name.</param>
        /// <param name="offset">Byte offset of the field within the component's storage.</param>
        /// <returns>A field-scoped builder for further per-field configuration.</returns>
        IDbComponentFieldDefinitionBuilder WithField<T>(int fieldId, string name, int offset) where T : unmanaged;

        /// <summary>Finalizes the definition and registers it on the owning <see cref="DatabaseDefinitions"/>.</summary>
        void Build();

        /// <summary>Associates a POCO type <typeparamref name="T"/> with the component being built.</summary>
        /// <typeparam name="T">The POCO type.</typeparam>
        /// <returns>This builder.</returns>
        IDBComponentDefinitionBuilder WithPOCO<T>();
    }

    /// <summary>Field-scoped extension of <see cref="IDBComponentDefinitionBuilder"/> for configuring the most recently added field.</summary>
    public interface IDbComponentFieldDefinitionBuilder : IDBComponentDefinitionBuilder
    {
        /// <summary>Marks the current field static (excluded from per-entity storage and the FieldId layout).</summary>
        /// <returns>This builder.</returns>
        IDbComponentFieldDefinitionBuilder IsStatic();

        /// <summary>Marks the current field a fixed-length array of the given element count.</summary>
        /// <param name="length">Number of array elements.</param>
        /// <returns>This builder.</returns>
        IDbComponentFieldDefinitionBuilder IsArray(int length);
    }

    class DBComponentDefinitionBuilder : IDBComponentDefinitionBuilder
    {
        private readonly DatabaseDefinitions _owner;
        protected readonly DBComponentDefinition Component;

        public DBComponentDefinitionBuilder(DatabaseDefinitions owner, string name, int revision)
        {
            _owner = owner;
            Component = new DBComponentDefinition(name, revision);
        }

        protected DBComponentDefinitionBuilder(DatabaseDefinitions owner, DBComponentDefinition component)
        {
            _owner = owner;
            Component = component;
        }

        public IDBComponentDefinitionBuilder WithPOCO<T>()
        {
            Component.POCOType = typeof(T);
            return this;
        }

        public IDbComponentFieldDefinitionBuilder WithField<T>(int fieldId, string name, int offset) where T : unmanaged 
            => new DBComponentFieldDefinitionBuilder(_owner, Component, fieldId, name, typeof(T), offset);

        public void Build()
        {
            Component.Build();
            _owner.AddComponent(Component);
        }
    }

    /// <summary>Registers an already-built component definition under its <see cref="DBComponentDefinition.FullName"/>. Thread-safe.</summary>
    /// <param name="component">The component definition to register.</param>
    /// <exception cref="ArgumentException">A component with the same full name is already registered.</exception>
    public void AddComponent(DBComponentDefinition component)
    {
        lock (_componentLock)
        {
            if (!_components.TryAdd(component.FullName, component))
            {
                throw new ArgumentException($"The component name '{component.Name}' is already taken", nameof(component));
            }
        }
    }

    class DBComponentFieldDefinitionBuilder : DBComponentDefinitionBuilder, IDbComponentFieldDefinitionBuilder
    {
        private readonly DBComponentDefinition.Field _field;

        public IDbComponentFieldDefinitionBuilder IsStatic()
        {
            _field.IsStatic = true;
            return this;
        }

        public IDbComponentFieldDefinitionBuilder IsArray(int length)
        {
            _field.ArrayLength = length;
            return this;
        }

        internal DBComponentFieldDefinitionBuilder(DatabaseDefinitions owner, DBComponentDefinition component, int fieldId, string fieldName,
            Type type, int offset) : base(owner, component)
        {
            var (fieldType, underType) = DatabaseSchemaExtensions.FromType(type);
            DBComponentDefinition.Field.CheckName(fieldName);
            DBComponentDefinition.Field.CheckType(fieldType);
            _field = Component.CreateField(fieldId, fieldName, fieldType, underType, offset, type);
        }

    }

    /// <summary>Returns the registered definition for the given name and revision, or null if none is registered.</summary>
    /// <param name="componentName">Component name.</param>
    /// <param name="revision">Schema revision.</param>
    /// <returns>The matching <see cref="DBComponentDefinition"/>, or null.</returns>
    public DBComponentDefinition GetComponent(string componentName, int revision) => _components.GetValueOrDefault(DBComponentDefinition.FormatFullName(componentName, revision));

    /// <summary>
    /// Builds and registers a component definition by reflecting over the <c>[Component]</c>-annotated unmanaged struct <typeparamref name="T"/>, reading its
    /// fields and any <c>[Field]</c>, <c>[Index]</c>, <c>[SpatialIndex]</c>, and <c>[ForeignKey]</c> attributes.
    /// </summary>
    /// <typeparam name="T">The component struct type.</typeparam>
    /// <returns>The built definition, or null if a definition with the same full name was already registered.</returns>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="T"/> lacks <see cref="ComponentAttribute"/>, or an attribute constraint is violated (e.g. a non-<c>long</c> foreign key, an
    /// invalid spatial field, or more than one spatial index).
    /// </exception>
    public DBComponentDefinition CreateFromAccessor<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>(
        ) where T : unmanaged => CreateFromAccessor<T>(null);

    internal DBComponentDefinition CreateFromAccessor<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>(
        FieldIdResolver resolver) where T : unmanaged
    {
        // Reflection-free fast path: a source-generated component registered its schema (pure data) via its assembly's [ModuleInitializer], into the
        // schema-contract-level GeneratedSchemaRegistry. We look it up by CLR type — the schema no longer lives on the struct as an interface impl, so components
        // need not be `partial` (feature #514 Phase 5). A component absent from the registry (hand-authored / system schema, or a schema-only assembly whose
        // module-init did not run) falls through to the runtime-reflection build below.
        if (GeneratedSchemaRegistry.TryGetComponentSpec(typeof(T), out var spec))
        {
            return BuildFromSpec(spec, typeof(T), resolver);
        }

        Internals.ComponentLayout.Register<T>();
        return CreateFromAccessor(typeof(T), resolver);
    }

    /// <summary>
    /// Non-generic overload for dry-run validation where the component type is known only at runtime. Prefers the type's source-generated spec exactly as the
    /// generic overload does, and reflects its <c>[Component]</c>/<c>[Field]</c>/<c>[Index]</c>/<c>[SpatialIndex]</c>/<c>[ForeignKey]</c> metadata into a
    /// <see cref="ComponentSchemaSpec"/> only when there is no generated one.
    /// </summary>
    /// <remarks>
    /// The registry lookup is not an optimisation here, it is a correctness requirement: a reflected spec carries MARSHALLED offsets, and a definition built
    /// from those is refused for a <c>bool</c>/<c>char</c> component (#819, rule SCHEMA-07). Skipping the registry would make the dry-run and
    /// <c>typhon schema</c> paths reject components that register perfectly well through the generic overload.
    /// </remarks>
    internal DBComponentDefinition CreateFromAccessor(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] Type t,
        FieldIdResolver resolver = null)
    {
        if (GeneratedSchemaRegistry.TryGetComponentSpec(t, out var generated))
        {
            return BuildFromSpec(generated, t, resolver);
        }

        return BuildFromSpec(ReflectComponentSpec(t), t, resolver);
    }

    /// <summary>
    /// Refuses a component field whose CLR type has no schema mapping, naming the component, the field and the type.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This used to be a <c>continue</c>, and the silence was the defect.</b> A field of an unmapped type was dropped from the schema with no
    /// diagnostic: its bytes stayed in the struct and were readable from C#, because component values are copied whole, so nothing looked wrong — but the
    /// field had no field id, which means no Workbench column, no index, no foreign key and no projection. It is the kind of mistake that survives a
    /// review and a test suite.
    /// </para>
    /// <para>
    /// <b>And when the component had no OTHER field, the symptom was worse than silence.</b> <c>DBComponentDefinition.Build</c> takes
    /// <c>fields.Max(f =&gt; f.FieldId)</c>, so a component left with zero fields failed with "sequence contains no elements" from inside LINQ — an error
    /// naming neither the component nor the field nor the type. That is how this was found.
    /// </para>
    /// <para>
    /// The message names <c>EntityLink&lt;T&gt;</c> because reaching for some other entity-shaped type is the likely way to get here now that
    /// <see cref="EntityId"/> itself maps.
    /// </para>
    /// </remarks>
    [DoesNotReturn]
    private static void ThrowUnmappableField(Type componentType, string fieldName, Type fieldType) =>
        throw new InvalidOperationException(
            $"Component '{componentType.Name}' field '{fieldName}' has type '{fieldType.Name}', which has no schema field type. Use one of the supported "
            + "types (the primitives, String64 / String1024 (stored out of line) / Variant, the Point / Quaternion / AABB / BSphere families, a nested "
            + "[Component] "
            + "struct, ComponentCollection<T>, EntityId, or EntityLink<T> for a typed entity reference). A field with no schema type was previously dropped "
            + "silently, which left it invisible to the Workbench, un-indexable and absent from replication.");

    /// <summary>
    /// Reflects a <c>[Component]</c>-annotated struct into a pure-data <see cref="ComponentSchemaSpec"/>. This is the ONLY place the schema-build path touches
    /// <c>GetFields</c>/<c>GetCustomAttribute</c>; source-generated components bypass it entirely by supplying their spec directly.
    /// </summary>
    private static ComponentSchemaSpec ReflectComponentSpec(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] Type t)
    {
        var ca = t.GetCustomAttribute<ComponentAttribute>();
        if (ca == null)
        {
            throw new InvalidOperationException($"Missing the ComponentAttribute on the type {t} declaration");
        }

        var members = t.GetFields();
        var fields = new List<ComponentFieldSpec>(members.Length);

        foreach (var fieldInfo in members)
        {
            if (fieldInfo.IsStatic)
            {
                continue;
            }

            var (fieldType, _) = DatabaseSchemaExtensions.FromType(fieldInfo.FieldType);
            if (fieldType == FieldType.None)
            {
                // A fixed buffer is the one unmappable shape that is deliberate: it is inline bytes with no schema type of its own, the component's later
                // fields are laid out after it, and ReflectedOffsetProvenanceTests asserts exactly that arithmetic. Everything else here is a mistake.
                if (fieldInfo.GetCustomAttribute<FixedBufferAttribute>() != null)
                {
                    continue;
                }

                ThrowUnmappableField(t, fieldInfo.Name, fieldInfo.FieldType);
            }

            var fa = fieldInfo.GetCustomAttribute<FieldAttribute>();
            var ia = fieldInfo.GetCustomAttribute<IndexAttribute>();
            var fka = fieldInfo.GetCustomAttribute<ForeignKeyAttribute>();
            var spa = fieldInfo.GetCustomAttribute<SpatialIndexAttribute>();
            var rka = fieldInfo.GetCustomAttribute<RealmKeyAttribute>();

            fields.Add(new ComponentFieldSpec(
                fa?.Name ?? fieldInfo.Name,
                dotNetType: fieldInfo.FieldType,
                offset: Internals.ComponentLayout.OffsetOf(t, fieldInfo.Name),
                previousName: fa?.PreviousName,
                explicitFieldId: fa?.FieldId,
                isForeignKey: fka != null,
                foreignKeyTargetType: fka?.TargetComponentType,
                hasSpatialIndex: spa != null,
                spatialCellSize: spa?.CellSize ?? 0f,
                spatialMode: spa?.Mode ?? SpatialMode.Dynamic,
                spatialCategory: spa?.Category ?? uint.MaxValue,
                isRealmKey: rka != null,
                hasIndex: ia != null,
                indexAllowMultiple: ia?.AllowMultiple ?? false,
                indexSparse: ia?.Sparse ?? false));
        }

        return new ComponentSchemaSpec(ca.Name ?? t.Name, ca.Revision, fields.ToArray(), ca.StorageMode, ca.DefaultDiscipline);
    }

    /// <summary>
    /// A <see cref="String1024"/> is a handle the engine owns the text of (#1094), so it may only be a top-level, single, unindexed field of a component: the
    /// engine finds its handles by the component's own fields. Nested in a <c>[Component]</c> struct or a collection element, or as an array, its handles would
    /// be bytes nobody frees, logs or recovers. An index would key on the handle, not the text.
    /// </summary>
    private static void RefuseMisplacedText(Type pocoType, string componentName, in ComponentFieldSpec f, FieldType fieldType)
    {
        var where = $"Component '{pocoType?.Name ?? componentName}' field '{f.Name}'";
        if (fieldType == FieldType.String1024)
        {
            if (f.HasIndex)
            {
                throw new InvalidOperationException($"{where} is a String1024 with an [Index]: a String1024 is stored out of line and cannot be "
                    + "indexed. Index a String64 instead.");
            }

            if (f.ArrayLength > 0)
            {
                throw new InvalidOperationException($"{where} is an array of String1024: declare each text as its own field.");
            }

            return;
        }

        if ((fieldType == FieldType.Collection || fieldType == FieldType.Component) && f.DotNetType != null)
        {
            // Reflection is the rule on CoreCLR; the generated answer is only used where the walk may lack trimmed fields (native builds).
            var nested = fieldType == FieldType.Collection ? f.DotNetType.GenericTypeArguments[0] : f.DotNetType;
            if (RuntimeFeature.IsDynamicCodeSupported ? HoldsText(nested) : f.ContainsText ?? HoldsText(nested))
            {
                var what = fieldType == FieldType.Collection ? "collection whose element" : "nested component that";
                throw new InvalidOperationException($"{where} is a {what} holds a String1024. A String1024 can only be a field of the component itself, "
                    + "where the engine owns its text.");
            }
        }
    }

    private static bool HoldsText(Type t)
    {
        if (t == typeof(String1024))
        {
            return true;
        }

        if (!t.IsValueType || t.IsPrimitive || t.IsEnum)
        {
            return false;
        }

        foreach (var fi in LayoutDivergence.InstanceFields(t, nested: true))
        {
            // A fixed buffer can only contain primitives. Its compiler-generated backing type is not nameable.
            if (!fi.IsDefined(typeof(FixedBufferAttribute), inherit: false) && HoldsText(fi.FieldType))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Builds and registers a component definition from a pure-data <see cref="ComponentSchemaSpec"/>. This is the single build core shared by the reflection
    /// path (<see cref="ReflectComponentSpec"/>) and source-generated components, so both produce byte-identical definitions. Applies field-id resolution
    /// (schema migration) via <paramref name="resolver"/> exactly as reflection did. Thread-safe; returns null when a definition with the same full name is
    /// already registered.
    /// </summary>
    /// <param name="spec">The component's schema shape.</param>
    /// <param name="pocoType">The CLR struct backing the component, recorded as <see cref="DBComponentDefinition.POCOType"/>.</param>
    /// <param name="resolver">Optional field-id resolver reconciling runtime fields against a persisted schema; null for a fresh component.</param>
    internal DBComponentDefinition BuildFromSpec(in ComponentSchemaSpec spec, Type pocoType, FieldIdResolver resolver)
    {
        var compDef = new DBComponentDefinition(spec.Name, spec.Revision, spec.StorageMode, spec.DefaultDiscipline)
        {
            POCOType = pocoType,
            OffsetsAreManaged = spec.ManagedOffsets,
        };

        lock (_componentLock)
        {
            if (_components.ContainsKey(compDef.FullName))
            {
                return null;
            }
        }

        var specFields = spec.Fields;

        // Validate PreviousName uniqueness: no two runtime fields may claim the same PreviousName (only meaningful when reconciling against a persisted schema).
        if (resolver != null)
        {
            var previousNames = new HashSet<string>();
            foreach (var f in specFields)
            {
                if (f.IsStatic)
                {
                    continue;
                }

                if (f.PreviousName != null && !previousNames.Add(f.PreviousName))
                {
                    throw new InvalidOperationException($"Duplicate PreviousName '{f.PreviousName}' declared on multiple fields in component '{spec.Name}'.");
                }
            }
        }

        // The guard that replaces "sequence contains no elements". DBComponentDefinition.Build takes Max over the fields, so a component that ends up with
        // none fails inside LINQ, naming neither the component nor a field. Reachable whenever every declared field was exempt or the spec was empty.
        var mappable = 0;
        foreach (var f in specFields)
        {
            if (!f.IsStatic && DatabaseSchemaExtensions.FromType(f.DotNetType).field != FieldType.None)
            {
                mappable++;
            }
        }

        if (mappable == 0)
        {
            throw new InvalidOperationException(
                $"Component '{pocoType?.Name ?? spec.Name}' has no field with a schema type, so there is nothing to store. A component needs at least one "
                + "field of a supported type; check that its fields are not all static, fixed buffers, or types the schema does not map.");
        }

        var fieldId = 0;
        foreach (var f in specFields)
        {
            var (fieldType, fieldUnderlyingType) = DatabaseSchemaExtensions.FromType(f.DotNetType);
            if (fieldType == FieldType.None)
            {
                // Same exemption as the reflection path, identified from the TYPE because a spec carries no FieldInfo: the compiler emits a fixed buffer's
                // backing struct with UnsafeValueTypeAttribute, which nothing hand-written has.
                if (f.DotNetType?.GetCustomAttribute<UnsafeValueTypeAttribute>() != null)
                {
                    continue;
                }

                ThrowUnmappableField(pocoType, f.Name, f.DotNetType);
            }

            if (!f.IsStatic)
            {
                RefuseMisplacedText(pocoType, spec.Name, f, fieldType);
            }

            var resolvedId = resolver?.ResolveFieldId(f.Name, f.PreviousName, f.ExplicitFieldId) ?? (f.ExplicitFieldId ?? fieldId++);
            var field = compDef.CreateField(resolvedId, f.Name, fieldType, fieldUnderlyingType, f.Offset, f.DotNetType);

            if (f.IsStatic)
            {
                field.IsStatic = true;
            }

            if (f.ArrayLength > 0)
            {
                field.ArrayLength = f.ArrayLength;
            }

            // Foreign key processing
            if (f.IsForeignKey)
            {
                if (fieldType != FieldType.Long)
                {
                    throw new InvalidOperationException($"[ForeignKey] on field '{f.Name}' requires type long, but found {fieldType}.");
                }
                field.IsForeignKey = true;
                field.ForeignKeyTargetType = f.ForeignKeyTargetType;
            }

            // Spatial index processing
            if (f.HasSpatialIndex)
            {
                if (!IsSpatialFieldType(field.Type))
                {
                    throw new InvalidOperationException($"[SpatialIndex] on field '{field.Name}' requires a spatial type (AABB/BSphere), but found {field.Type}.");
                }
                field.HasSpatialIndex = true;
                field.SpatialCellSize = f.SpatialCellSize;
                field.SpatialMode = f.SpatialMode;
                field.SpatialCategory = f.SpatialCategory;
                field.SpatialFieldType = MapToSpatialFieldType(field.Type);
            }

            // Realm key (Typhon Realms): a ushort naming the entity's realm, beside the spatial field.
            if (f.IsRealmKey)
            {
                if (fieldType != FieldType.UShort)
                {
                    throw new InvalidOperationException($"[RealmKey] on field '{f.Name}' requires type ushort, but found {fieldType}.");
                }
                if (f.HasIndex)
                {
                    // The fence's revert (D-2) rewrites the key without an index shadow: the B+Tree would keep the invalid value.
                    throw new InvalidOperationException($"[RealmKey] field '{f.Name}' cannot also carry [Index].");
                }
                field.IsRealmKey = true;
            }

            // Index processing
            if (f.HasIndex)
            {
                // A Variant is the String64 text "tt:data", so a B+Tree would order it by those bytes: type tag first, then the value as decimal text. "si:10"
                // sorts before "si:9", and the same number held as an int and as a long is two keys ("si:5", "sl:5"). Every range would be wrong, so it is
                // refused here by name rather than by the ordinal range DoesFieldTypeSupportIndex happens to end at String64 (#1449).
                if (fieldType == FieldType.Variant)
                {
                    throw new InvalidOperationException(
                        $"[Index] on Variant field '{f.Name}' of component '{spec.Name}' is not supported: a Variant is stored as tagged text (\"si:42\"), "
                        + "whose byte order is not the order of the values it holds. Index a field of the value's own type instead.");
                }

                field.HasIndex = true;
                field.IndexAllowMultiple = f.IndexAllowMultiple;
                field.IsIndexAuto = false;
                if (f.IndexSparse)
                {
                    // An allow-list: key 0 is "no data" only for an integer key, where 0 is one value — a float's -0 compares equal to it, a String64 key has
                    // no zero the tree compares by, and any other type has no tree at all to be sparse.
                    if (field.IsArray || fieldType is not (FieldType.Byte or FieldType.Short or FieldType.Int or FieldType.Long or FieldType.UByte
                            or FieldType.UShort or FieldType.UInt or FieldType.ULong or FieldType.Char))
                    {
                        var found = field.IsArray ? $"an array of {fieldType}" : fieldType.ToString();
                        throw new InvalidOperationException($"[Index(Sparse = true)] on field '{f.Name}' requires an integer key type, but found {found}.");
                    }
                    field.IndexSparse = true;
                }
            }
        }

        // Validate spatial index constraints at component level
        {
            int spatialCount = 0;
            foreach (var kvp in compDef.FieldsByName)
            {
                if (kvp.Value.HasSpatialIndex)
                {
                    spatialCount++;
                }
            }
            if (spatialCount > 1)
            {
                throw new InvalidOperationException($"Component '{spec.Name}' has {spatialCount} [SpatialIndex] fields, but at most one is allowed.");
            }
            if (spatialCount > 0 && spec.StorageMode == StorageMode.Transient)
            {
                throw new InvalidOperationException($"[SpatialIndex] is not supported on Transient component '{spec.Name}'.");
            }

            int realmKeyCount = 0;
            foreach (var kvp in compDef.FieldsByName)
            {
                if (kvp.Value.IsRealmKey)
                {
                    realmKeyCount++;
                }
            }
            if (realmKeyCount > 1)
            {
                throw new InvalidOperationException($"Component '{spec.Name}' has {realmKeyCount} [RealmKey] fields, but at most one is allowed.");
            }
            if (realmKeyCount == 1 && spec.StorageMode != StorageMode.SingleVersion)
            {
                // Versioned: a fence or rebuild revert (D-2) rewrites the cluster slot, the HEAD a Versioned component re-derives from its chain on the next
                // open. Transient: the rebuild that files clusters by realm reads persisted data. The archetype-level rule (one key, on a spatial
                // archetype) is checked when the archetype is initialised.
                throw new InvalidOperationException($"[RealmKey] component '{spec.Name}' must be SingleVersion, not {spec.StorageMode}.");
            }
        }

        resolver?.Complete();

        compDef.Build();

        lock (_componentLock)
        {
            if (!_components.TryAdd(compDef.FullName, compDef))
            {
                return null;
            }
        }

        return compDef;
    }

    private static bool IsSpatialFieldType(FieldType type) => type is FieldType.AABB2F or FieldType.AABB3F or FieldType.BSphere2F or FieldType.BSphere3F
        or FieldType.AABB2D or FieldType.AABB3D or FieldType.BSphere2D or FieldType.BSphere3D;

    private static SpatialFieldType MapToSpatialFieldType(FieldType type) => type switch
    {
        FieldType.AABB2F => SpatialFieldType.AABB2F,
        FieldType.AABB3F => SpatialFieldType.AABB3F,
        FieldType.BSphere2F => SpatialFieldType.BSphere2F,
        FieldType.BSphere3F => SpatialFieldType.BSphere3F,
        FieldType.AABB2D => SpatialFieldType.AABB2D,
        FieldType.AABB3D => SpatialFieldType.AABB3D,
        FieldType.BSphere2D => SpatialFieldType.BSphere2D,
        FieldType.BSphere3D => SpatialFieldType.BSphere3D,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Not a spatial field type")
    };
}