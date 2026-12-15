using System.Runtime.InteropServices;
using NUnit.Framework;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests;

// Message shapes for the layout rule. Each is declared to a SubscriptionsRegistry in MessageLayoutParityTests.Declare, so the source generator this
// project runs emits its compile-time answer (GeneratedSchemaRegistry.MessageLayout<T>) next to the runtime walk the tests call directly.
[StructLayout(LayoutKind.Sequential)]
internal struct LayoutGood { public int A; public float B; }

[StructLayout(LayoutKind.Sequential)]
internal struct LayoutPrivateBool
{
    public int A;
#pragma warning disable CS0169 // never read: the field exists for its size
    private bool _flag;
#pragma warning restore CS0169
    public int C;
}

[StructLayout(LayoutKind.Sequential)]
internal struct LayoutInnerChar
{
#pragma warning disable CS0169
    private char _tag;
#pragma warning restore CS0169
}

[StructLayout(LayoutKind.Sequential)]
internal struct LayoutNestedChar { public int A; public LayoutInnerChar Inner; }

[StructLayout(LayoutKind.Auto)]
internal struct LayoutAuto { public int A; }

internal enum LayoutByteEnum : byte { None, Some }

[StructLayout(LayoutKind.Sequential)]
internal struct LayoutEnum { public LayoutByteEnum Kind; public int A; }

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct LayoutFixedChar { public fixed char Tag[4]; public int A; }

// A non-record primary constructor captures `flag` into a compiler-synthesized private field: a bool the runtime walk sees and refuses (#1785), which
// Roslyn's GetMembers does not return.
[StructLayout(LayoutKind.Sequential)]
internal struct LayoutPrimaryBool(bool flag)
{
    public int Value;
    public readonly int Flag => flag ? 1 : 0;
}

#pragma warning disable CS0649 // only its type matters
internal struct LayoutSticky { public int A; }
#pragma warning restore CS0649

internal struct RenamedLevel
{
    [Field(Name = "Level")] public int _level;
    public readonly int Level => _level;
}

/// <summary>
/// The message codec's layout rule (#1785, #1790 review): <see cref="CommandRegistry.IsBlittable"/> is the rule on CoreCLR, and the generator's
/// compile-time answer, used by native builds, must never accept a layout the runtime refuses.
/// </summary>
[TestFixture]
public class MessageLayoutParityTests
{
    // Never called: its Command<T>/Event<T> calls are what make the generator emit RegisterMessageLayout for each shape.
    // ReSharper disable once UnusedMember.Local
    private static void Declare(SubscriptionsRegistry registry)
    {
        registry.Command<LayoutGood>(_ => { });
        registry.Command<LayoutPrivateBool>(_ => { });
        registry.Command<LayoutNestedChar>(_ => { });
        registry.Command<LayoutAuto>(_ => { });
        registry.Command<LayoutEnum>(_ => { });
        registry.Command<LayoutFixedChar>(_ => { });
        registry.Event<LayoutPrimaryBool>(_ => { });
    }

    [Test]
    public void RuntimeWalk_RefusesEveryLayoutThatShiftsAnOffset()
    {
        Assert.Multiple(() =>
        {
            Assert.That(CommandRegistry.IsBlittable(typeof(LayoutGood)), Is.True, "good");
            Assert.That(CommandRegistry.IsBlittable(typeof(LayoutEnum)), Is.True, "byte enum unwraps to byte");
            Assert.That(CommandRegistry.IsBlittable(typeof(LayoutPrivateBool)), Is.False, "private bool");
            Assert.That(CommandRegistry.IsBlittable(typeof(LayoutNestedChar)), Is.False, "nested private char");
            Assert.That(CommandRegistry.IsBlittable(typeof(LayoutAuto)), Is.False, "auto layout");
            Assert.That(CommandRegistry.IsBlittable(typeof(LayoutFixedChar)), Is.False, "fixed char buffer");
            Assert.That(CommandRegistry.IsBlittable(typeof(LayoutPrimaryBool)), Is.False, "captured primary-constructor bool");
        });
    }

    [Test]
    public void GeneratedAnswer_IsEmittedAndNeverAcceptsWhatTheRuntimeRefuses()
    {
        Assert.Multiple(() =>
        {
            // Proves the generator ran for this assembly: without it every answer below would be null and the parity checks vacuous.
            Assert.That(GeneratedSchemaRegistry.MessageLayout<LayoutGood>.IsBlittable, Is.True);
            Assert.That(GeneratedSchemaRegistry.MessageLayout<LayoutPrivateBool>.IsBlittable, Is.False);

            AssertParity<LayoutGood>();
            AssertParity<LayoutPrivateBool>();
            AssertParity<LayoutNestedChar>();
            AssertParity<LayoutAuto>();
            AssertParity<LayoutEnum>();
            AssertParity<LayoutFixedChar>();
            AssertParity<LayoutPrimaryBool>();

            // The generator cannot see a captured parameter, so it must say "unknown" and leave the verdict to the runtime walk.
            Assert.That(GeneratedSchemaRegistry.MessageLayout<LayoutPrimaryBool>.IsBlittable, Is.Null);
        });
    }

    [Test]
    public void RegisterMessageLayout_RefusalIsSticky()
    {
        GeneratedSchemaRegistry.RegisterMessageLayout<LayoutSticky>(false);
        GeneratedSchemaRegistry.RegisterMessageLayout<LayoutSticky>(true);

        Assert.That(GeneratedSchemaRegistry.MessageLayout<LayoutSticky>.IsBlittable, Is.False);
    }

    [Test]
    public void ParsedPredicate_ResolvesAPropertyOnCoreClr()
    {
        // The parser accepts a property; a property can carry a renamed field's schema name ("Level" here), so the pending-spawn predicate must still
        // resolve it on CoreCLR, as it did before #1790.
        FieldPredicate[][] branches = [[new FieldPredicate("Level", CompareOp.GreaterThan, 5)]];

        var predicate = EcsQuery<object>.CompileParsedPredicate<RenamedLevel>(branches);

        Assert.Multiple(() =>
        {
            Assert.That(predicate(new RenamedLevel { _level = 7 }), Is.True);
            Assert.That(predicate(new RenamedLevel { _level = 3 }), Is.False);
        });
    }

    private static void AssertParity<T>() where T : unmanaged
    {
        var generated = GeneratedSchemaRegistry.MessageLayout<T>.IsBlittable;
        var runtime = CommandRegistry.IsBlittable(typeof(T));
        Assert.That(generated == null || generated == runtime, Is.True,
            $"{typeof(T).Name}: generator says {generated?.ToString() ?? "unknown"}, runtime walk says {runtime}");
    }
}
