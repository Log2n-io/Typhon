using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using Typhon.Generators;

namespace Typhon.Generators.Tests;

/// <summary>
/// Tests for <see cref="ArchetypeAccessorGenerator"/>. Focus: #505 — a <c>[Archetype]</c> declared in the global (unnamed)
/// namespace (idiomatic for a top-level-statement console app) must generate parseable code, not <c>namespace &lt;global namespace&gt;</c>.
/// </summary>
[TestFixture]
class ArchetypeAccessorGeneratorTests
{
    // Minimal stand-ins the generator binds against: it matches [Archetype] by the fully-qualified metadata name
    // "Typhon.Schema.Definition.ArchetypeAttribute" and collects static readonly Comp<T> fields (matched by simple name "Comp").
    private const string Stubs = @"
namespace Typhon.Schema.Definition
{
    public sealed class ArchetypeAttribute : System.Attribute { public ArchetypeAttribute(int id) { } }
    public sealed class ComponentAttribute : System.Attribute { public ComponentAttribute(string name, int version) { } }
}

namespace Typhon.Engine
{
    public struct Comp<T> { }
    public abstract class Archetype<TSelf> { protected static Comp<T> Register<T>() => default; }
}
";

    private static (string[] GeneratedSources, ImmutableArray<Diagnostic> GeneratedParseErrors) Run(string testSource)
    {
        var references = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Attribute).Assembly.Location),
        };

        var compilation = CSharpCompilation.Create(
            "GeneratorTestAssembly",
            new[]
            {
                CSharpSyntaxTree.ParseText(Stubs),
                CSharpSyntaxTree.ParseText(testSource),
            },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new ArchetypeAccessorGenerator().AsSourceGenerator());
        var runResult = driver.RunGenerators(compilation).GetRunResult();

        // The bug emitted `namespace <global namespace>` — a PARSE error. GeneratedTrees carry syntactic diagnostics only
        // (references to engine types like Transaction/EntityId are semantic and irrelevant to parseability), so this is
        // the faithful signal: a well-formed generated file has zero error-severity syntax diagnostics.
        var parseErrors = runResult.GeneratedTrees
            .SelectMany(t => t.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();

        var sources = runResult.GeneratedTrees.Select(t => t.ToString()).ToArray();
        return (sources, parseErrors);
    }

    [Test]
    public void Registrar_PreservesNestedFieldsAndRegistersEachTextOnce()
    {
        const string source = """
            using Typhon.Engine;
            using Typhon.Schema.Definition;

            namespace Typhon.Protocol { public interface IInlineUtf8Text { } }
            namespace Typhon.Engine
            {
                public class DatabaseEngine { }
                public class SubscriptionsRegistry
                {
                    public void Event<T>() { }
                    public void Command<T>() { }
                }
            }
            namespace Typhon.Schema.Definition { public struct ComponentCollection<T> { } }

            public struct Buffer { public int Value; }
            public struct Label : Typhon.Protocol.IInlineUtf8Text { private Buffer _bytes; }
            public struct Chat { public Label Text; }
            public struct Hidden { private bool _flag; }
            public struct Bad { public Hidden Detail; }
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
            public struct Auto { public int Id; }
            public struct External { public System.Guid Id; }
            public struct Mixed { public System.Guid Id; private Hidden _detail; }
            public struct Input { private char _tag; public int Code; }
            public struct Slot { public Buffer Position; }
            public struct Wrapper<T> where T : unmanaged { public T Value; }
            public struct Indirect<T> where T : unmanaged { public Wrapper<T> Field; }
            [Component("Bag", 1)] public struct Bag { public ComponentCollection<Slot> Items; }
            public class Host
            {
                public void IndirectCall<T>(SubscriptionsRegistry registry) where T : unmanaged => registry.Event<Indirect<T>>();
                public void Declare(SubscriptionsRegistry registry)
                {
                    registry.Event<Chat>();
                    registry.Event<Bad>();
                    registry.Event<Auto>();
                    registry.Event<External>();
                    registry.Event<Mixed>();
                    registry.Command<Input>();
                    registry.Command<Chat>();
                }
            }
            """;

        var (sources, errors) = Run(source);
        Assert.That(errors, Is.Empty);
        var registry = sources.Single(s => s.Contains("__TyphonRegistry_"));
        Assert.That(registry, Does.Contain("typeof(global::Buffer)"));
        Assert.That(registry, Does.Not.Contain("Wrapper<T>"));
        Assert.That(registry, Does.Contain("RegisterMessageLayout<global::Chat>(true)"));
        Assert.That(registry, Does.Contain("RegisterMessageLayout<global::Bad>(false)"));
        Assert.That(registry, Does.Contain("RegisterMessageLayout<global::Mixed>(false)"));
        Assert.That(registry, Does.Contain("RegisterMessageLayout<global::Input>(false)"));
        Assert.That(registry, Does.Contain("RegisterMessageLayout<global::Auto>(false)"));
        Assert.That(registry, Does.Not.Contain("RegisterMessageLayout<global::External>"));
        Assert.That(registry, Does.Contain("RegisterComponentCollectionFactory<global::Slot>()"));
        Assert.That(registry.Split("RegisterInlineText<global::Label>()"), Has.Length.EqualTo(2));
    }

    [Test]
    public void Registrar_LeavesPrimaryConstructorCapturesToTheRuntimeAndUnwrapsEnums()
    {
        // A captured primary-constructor parameter becomes a synthesized field GetMembers does not return; a captured bool shifts the next field exactly
        // as #1785 did, so the generator must answer "unknown" (no registration), never "blittable". An enum answers for its underlying type.
        const string source = """
            namespace Typhon.Engine
            {
                public class DatabaseEngine { }
                public class SubscriptionsRegistry
                {
                    public void Event<T>() { }
                    public void Command<T>() { }
                }
            }

            public enum Small : byte { A, B }
            public struct Captured(bool flag) { public int Value; public int Flag => flag ? 1 : 0; }
            public record struct Positional(int Value, float Scale);
            public struct WithEnum { public Small Kind; public int Value; }
            public class Host
            {
                public void Declare(Typhon.Engine.SubscriptionsRegistry registry)
                {
                    registry.Command<Captured>();
                    registry.Command<Positional>();
                    registry.Event<WithEnum>();
                }
            }
            """;

        var (sources, errors) = Run(source);
        Assert.That(errors, Is.Empty);
        var registry = sources.Single(s => s.Contains("__TyphonRegistry_"));
        Assert.That(registry, Does.Not.Contain("RegisterMessageLayout<global::Captured>"));
        Assert.That(registry, Does.Contain("RegisterMessageLayout<global::Positional>(true)"));
        Assert.That(registry, Does.Contain("RegisterMessageLayout<global::WithEnum>(true)"));
    }

    [Test]
    public void GlobalNamespace_Archetype_GeneratesParseableCode()
    {
        // #505 repro: [Archetype] in the global namespace. Pre-fix this emitted `namespace <global namespace>` → unparseable.
        const string source = @"
using Typhon.Engine;
using Typhon.Schema.Definition;

[Component(""Repro.Data"", 1)] public struct Data { public int Value; public int Pad; }
[Archetype] public sealed partial class E : Archetype<E> { public static readonly Comp<Data> D = Register<Data>(); }
";
        var (sources, parseErrors) = Run(source);

        Assert.That(sources, Is.Not.Empty, "Generator must emit a source for the global-namespace archetype.");
        Assert.That(parseErrors, Is.Empty,
            "Generated code for a global-namespace archetype must be syntactically valid (no `namespace <global namespace>`). "
            + "Errors: " + string.Join("; ", parseErrors.Select(d => d.ToString())));
        Assert.That(sources[0], Does.Not.Contain("<global namespace>"),
            "The literal `<global namespace>` must never appear in generated code.");
        Assert.That(sources[0], Does.Not.Contain("namespace "),
            "A global-namespace archetype must emit top-level code with no namespace wrapper.");
        Assert.That(sources[0], Does.Contain("partial class E"), "The archetype accessor partial must be emitted.");
    }

    [Test]
    public void NamedNamespace_Archetype_WrapsInNamespace()
    {
        // Regression the other direction: a named namespace must still emit `namespace Foo`.
        const string source = @"
using Typhon.Engine;
using Typhon.Schema.Definition;

namespace Foo
{
    [Component(""Repro.Data"", 1)] public struct Data { public int Value; public int Pad; }
    [Archetype] public sealed partial class E : Archetype<E> { public static readonly Comp<Data> D = Register<Data>(); }
}
";
        var (sources, parseErrors) = Run(source);

        Assert.That(parseErrors, Is.Empty,
            "Generated code for a named-namespace archetype must be syntactically valid. "
            + "Errors: " + string.Join("; ", parseErrors.Select(d => d.ToString())));
        Assert.That(sources[0], Does.Contain("namespace Foo"), "A named-namespace archetype must wrap generated code in `namespace Foo`.");
        Assert.That(sources[0], Does.Contain("partial class E"), "The archetype accessor partial must be emitted.");
    }
}
