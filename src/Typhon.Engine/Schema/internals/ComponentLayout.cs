using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Typhon.Engine.Internals;

// Marshal.OffsetOf(Type, ...) has no analyzer warning, but Native AOT needs the generic call to generate layout data.
internal sealed class ComponentLayout
{
    private static readonly ConditionalWeakTable<Type, ComponentLayout> Layouts = new();
    private const DynamicallyAccessedMemberTypes Fields = DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields;

    [DynamicallyAccessedMembers(Fields)]
    private readonly Type _type;
    private readonly Func<string, int> _offset;

    private ComponentLayout([DynamicallyAccessedMembers(Fields)] Type type, Func<string, int> offset)
    {
        _type = type;
        _offset = offset;
    }

    // Type arrays in the slot table and generic arguments read from Type cannot carry field annotations.
    // In native hosts recover the annotated Type from the same registration that supplies its offsets.
    [return: DynamicallyAccessedMembers(Fields)]
    internal static Type WithFields(Type type) =>
        RuntimeFeature.IsDynamicCodeSupported ? DynamicType(type) : Require(type)._type;

    [return: DynamicallyAccessedMembers(Fields)]
    [UnconditionalSuppressMessage("Trimming", "IL2068",
        Justification = "Only the dynamic loader reaches this path. JIT hosts loading external schema assemblies must preserve their fields.")]
    private static Type DynamicType(Type type) => type;

    internal static void Register<[DynamicallyAccessedMembers(Fields)] T>() where T : unmanaged
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            Layouts.GetValue(typeof(T), static _ => new ComponentLayout(typeof(T), static field => (int)Marshal.OffsetOf<T>(field)));
        }
    }

    internal static int OffsetOf(Type type, string name)
    {
        // Freeze holds the registry lock. In a JIT host a generic delegate over a schema type can wait for its
        // module initializer, which itself needs that lock. Keep the dynamic loader on the Type-based path.
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            return (int)Marshal.OffsetOf(type, name);
        }
        return Require(type)._offset(name);
    }

    private static ComponentLayout Require(Type type)
    {
        return Layouts.TryGetValue(type, out var layout)
            ? layout
            : throw new NotSupportedException($"No static field layout for '{type}'. Register the schema using the Typhon source generator.");
    }
}
