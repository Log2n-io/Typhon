using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Typhon.Protocol;

namespace Typhon.Engine.Internals;

/// <summary>
/// Recognises the inline text types a message struct may carry a <c>str</c> in, for the event and command binders.
/// </summary>
/// <remarks>
/// <para>
/// Both binders ask the same question of a field's CLR type — "is this an inline UTF-8 text, and how many bytes does it
/// hold?" — and both ask it once per declared field at <c>Start</c>. The answer comes from
/// <see cref="IInlineUtf8Text"/>. Native hosts use typed resolvers for built-in texts and generated registrations for custom texts.
/// </para>
/// <para>Cached because creating a value by reflection is not free and a catalog may declare the same type on
/// several messages; the map is tiny and never invalidated, since a type's capacity cannot change.</para>
/// </remarks>
internal static class MessageText
{
    private static readonly ConcurrentDictionary<Type, int?> Capacities = new();

    // Validate at binding time, just like built-in texts. A bad declaration must not break module initialization.
    private static class Native
    {
        internal static readonly ConcurrentDictionary<Type, Func<int>> Resolvers = new();
    }

    internal static void Register<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>(
        ) where T : unmanaged, IInlineUtf8Text
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            Native.Resolvers.TryAdd(typeof(T), ResolveTyped<T>);
        }
    }

    private static int ResolveTyped<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>(
        ) where T : unmanaged, IInlineUtf8Text
    {
        var capacity = default(T).Capacity;
        RequireBinderLayout(typeof(T), capacity, static field => (int)Marshal.OffsetOf<T>(field));
        return capacity;
    }

    /// <summary>
    /// The longest prefix of <paramref name="utf8"/> that is at most <paramref name="maxBytes"/> long and valid UTF-8, ending on a code point.
    /// </summary>
    /// <remarks>
    /// A string field's bytes are the application's, and its own setter truncates by byte: a multi-byte character cut in two, or bytes that were never
    /// UTF-8, would be refused by every strict decoder. Sending the valid prefix keeps the record — and the frame — decodable; the caller counts the cut.
    /// </remarks>
    /// <param name="utf8">The stored text, up to its terminator.</param>
    /// <param name="maxBytes">The codec's cap.</param>
    /// <returns>The prefix to send.</returns>
    public static ReadOnlySpan<byte> ValidPrefix(ReadOnlySpan<byte> utf8, int maxBytes)
    {
        var limited = utf8.Length > maxBytes ? utf8[..maxBytes] : utf8;
        var at = 0;
        while (at < limited.Length)
        {
            if (limited[at] < 0x80)
            {
                at++;
                continue;
            }

            if (System.Text.Rune.DecodeFromUtf8(limited[at..], out _, out var consumed) != System.Buffers.OperationStatus.Done)
            {
                break;
            }

            at += consumed;
        }

        return limited[..at];
    }

    /// <summary>The capacity of an inline text type, or <see langword="null"/> when the type is not one.</summary>
    /// <param name="type">A message field's CLR type.</param>
    /// <returns>Its capacity in UTF-8 bytes, or <see langword="null"/>.</returns>
    public static int? CapacityOf(Type type) => Capacities.GetOrAdd(type, Resolve);

    // Bindings address managed bytes. Preserve the marshalled-size cross-check where dynamic marshalling is available.
    internal static int FieldSize(Type type)
    {
        if (type.IsEnum)
        {
            type = Enum.GetUnderlyingType(type);
        }

        return RuntimeFeature.IsDynamicCodeSupported
            ? Marshal.SizeOf(type)
            : RuntimeHelpers.SizeOf(type.TypeHandle);
    }

    private static int? Resolve(Type type)
    {
        // No null check: ConcurrentDictionary.GetOrAdd throws on a null key before the factory is ever reached.
        if (!typeof(IInlineUtf8Text).IsAssignableFrom(type))
        {
            return null;
        }

        // The interface's Capacity, read from the type's default value: it is the type's, the same for every value (an instance member rather than a
        // static abstract one, so the netstandard2.1 build declares the same interface, #1034). Message texts are structs; read once per type, cached.
        if (!type.IsValueType)
        {
            return null;
        }

        if (type == typeof(Utf8Text64))
        {
            return ResolveTyped<Utf8Text64>();
        }
        if (type == typeof(Utf8Text256))
        {
            return ResolveTyped<Utf8Text256>();
        }
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            return ResolveDynamic(type);
        }

        return Native.Resolvers.TryGetValue(type, out var resolve) ? resolve()
            : throw new NotSupportedException($"No native layout for '{type}'. Call SubscriptionsRegistry.RegisterInlineText<{type.Name}>() before Start.");
    }

    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Dynamic JIT schemas require untrimmed types. Native hosts use typed resolvers only.")]
    private static int ResolveDynamic(Type type)
    {
        var capacity = ((IInlineUtf8Text)Activator.CreateInstance(type)).Capacity;
        RequireBinderLayout(type, capacity, field => (int)Marshal.OffsetOf(type, field));
        return capacity;
    }

    /// <summary>
    /// Refuses, at <c>Start</c>, an inline text type whose byte layout is not the one both binders read and write.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="CommandRegistry"/>'s <c>StoreText</c> and <see cref="EventHub"/>'s <c>LoadText</c> address a text field
    /// as <c>ushort</c> length at the field's offset followed by its bytes. <see cref="IInlineUtf8Text"/> promises only
    /// <c>Capacity</c> and <c>Length</c> — not that layout — while the type's own remarks invite new capacities "in a
    /// handful of lines". One declared with an <c>int</c> length, or with its buffer before its length, would compile,
    /// bind, and then read and write a neighbouring field: silent corruption, on the ingress path, found by nobody.
    /// </para>
    /// <para>
    /// Checked here rather than made virtual because the alternative — putting store and load on the interface — puts an
    /// indirect call on the hot path to guard against a type that does not exist yet. A refusal at Start costs nothing
    /// and is this engine's usual answer to a load-bearing assumption.
    /// </para>
    /// </remarks>
    private static void RequireBinderLayout(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] Type type,
        int capacity, Func<string, int> offsetOf)
    {
        var size = FieldSize(type);
        var expected = capacity + sizeof(ushort);
        if (size != expected)
        {
            throw new InvalidOperationException(
                $"Inline text type '{type.Name}' has capacity {capacity} and measures {size} bytes; the command and event " +
                $"binders address it as a ushort length followed by {capacity} bytes, which is {expected}. Give it that " +
                "layout, or teach both binders the new one.");
        }

        FieldInfo length = null;
        foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (field.FieldType == typeof(ushort))
            {
                length = field;
                break;
            }
        }

        if (length is null || offsetOf(length.Name) != 0)
        {
            throw new InvalidOperationException(
                $"Inline text type '{type.Name}' must hold its length as a ushort at offset 0: the command and event " +
                "binders read and write it there.");
        }
    }

    /// <summary>The name to put in a refusal, so it says what to use rather than only what is wrong.</summary>
    public static string KnownTypes => nameof(Utf8Text256) + " or " + nameof(Utf8Text64);

}
