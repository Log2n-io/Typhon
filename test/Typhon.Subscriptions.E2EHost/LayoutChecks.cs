using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Typhon.Engine;
using Typhon.Protocol;
using Typhon.Schema.Definition;

namespace Typhon.Subscriptions.E2EHost;

// The binder reads both structs as a ushort length followed by twelve bytes. Their total size is identical,
// so rejecting the second requires the actual field offset to survive native publishing.
internal static class LayoutChecks
{
    [InlineArray(12)]
    internal struct Bytes
    {
        private byte _element;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Text : IInlineUtf8Text
    {
        private ushort _length;
        public Bytes Buffer;
        public readonly int Capacity => 12;
        public readonly int Length => _length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Reversed : IInlineUtf8Text
    {
        public Bytes Buffer;
        private ushort _length;
        public readonly int Capacity => 12;
        public readonly int Length => _length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Say
    {
        public Text Body;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Said
    {
        public Text Body;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BadText
    {
        public Reversed Body;
    }

    // Code is at byte 2 in memory and byte 4 when marshalled. Both versions still occupy eight bytes.
    [StructLayout(LayoutKind.Sequential, Size = 8)]
    internal struct BadEvent
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Flag
        {
            public bool Value;
        }

        private Flag _flag;
        public ushort Code;
    }

    // An opaque field must not hide a later field whose layout the generator can disprove.
    [StructLayout(LayoutKind.Sequential, Size = 24)]
    internal struct MixedEvent
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Flag
        {
            public bool Value;
        }

        private Guid _id;
        private Flag _flag;
        public ushort Code;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Item
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Note
        {
            public String1024 Text;
        }

        private Guid _id;
        private Note _note;
    }

    [Component("LayoutChecks.Bag", 1)]
    [StructLayout(LayoutKind.Sequential)]
    internal struct Bag
    {
        [Field] public ComponentCollection<Item> Items;
    }

    internal static void InvalidCommand(SubscriptionsRegistry subs) =>
        subs.Command<BadEvent>(c => c.Field(m => m.Code, Codec.U16));

    internal static void InvalidMixedEvent(SubscriptionsRegistry subs) =>
        subs.Event<MixedEvent>(e => e.Broadcast().Field(m => m.Code, Codec.U16));

    internal static void CheckNestedText()
    {
        try
        {
            new DatabaseDefinitions().CreateFromAccessor<Bag>();
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("String1024", StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException("The schema accepted a collection element containing a String1024.");
    }

    internal static void Valid(SubscriptionsRegistry subs)
    {
        subs.Command<Say>(c => c.Field(m => m.Body, Codec.Str(12)));
        subs.Event<Said>(e => e.Broadcast().Field(m => m.Body, Codec.Str(12)));
    }

    internal static void InvalidEvent(SubscriptionsRegistry subs) =>
        subs.Event<BadEvent>(e => e.Broadcast().Field(m => m.Code, Codec.U16));

    internal static void InvalidText(SubscriptionsRegistry subs) =>
        subs.Command<BadText>(c => c.Field(m => m.Body, Codec.Str(12)));
}
