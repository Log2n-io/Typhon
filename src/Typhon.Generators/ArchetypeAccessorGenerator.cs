using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Typhon.Analyzers;

namespace Typhon.Generators;

/// <summary>
/// Incremental source generator that emits a <c>Values</c> struct and <c>ReadAll</c> / <c>WriteAll</c> static methods for each <c>[Archetype]</c>
/// class: every component copied out, or set from a copy (#1199).
/// </summary>
[Generator(LanguageNames.CSharp)]
public partial class ArchetypeAccessorGenerator : IIncrementalGenerator
{
    private const string ArchetypeAttributeFqn = "Typhon.Schema.Definition.ArchetypeAttribute";
    private const string ComponentAttributeFqn = "Typhon.Schema.Definition.ComponentAttribute";
    private const string SchemaNs = "Typhon.Schema.Definition";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var pipeline = context.SyntaxProvider.ForAttributeWithMetadataName(
            fullyQualifiedMetadataName: ArchetypeAttributeFqn,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, ct) => TransformArchetype(ctx, ct)
        );

        context.RegisterSourceOutput(pipeline, static (spc, model) =>
        {
            if (model == null)
            {
                return;
            }

            var source = Emit(model);
            spc.AddSource($"{model.ClassName}.g.cs", source);
        });

        // Per-assembly reflection-free component registration (feature #514, phase 5). Every [Component] in the compilation is collected and registered from a
        // single generated [ModuleInitializer] that runs once at assembly load — populating the engine's Type→ComponentSchemaSpec registry (and each
        // ComponentCollection<T> AOT-safe factory) BEFORE any DatabaseEngine reads it. This replaces the former IComponentSchemaProvider-on-struct dispatch, so
        // [Component] structs no longer need to be `partial`. A component the generated top-level registrar cannot reference (private/protected nesting) is
        // skipped and falls back to runtime reflection.
        var componentPipeline = context.SyntaxProvider.ForAttributeWithMetadataName(
            fullyQualifiedMetadataName: ComponentAttributeFqn,
            predicate: static (node, _) => node is StructDeclarationSyntax,
            transform: static (ctx, ct) => TransformComponent(ctx, ct)
        ).Where(static m => m != null).Collect();

        // Per-assembly archetype registration (feature #514, phase 5 — the barrier). Every concrete, reachable [Archetype] fqn is collected so the generated
        // [ModuleInitializer] finalizes it at assembly load (via DatabaseEngine.RegisterArchetype → EnsureFinalized), replacing the manual Archetype<T>.Touch()
        // startup calls. [Archetype] classes always reference the engine (they inherit the engine's Archetype<TSelf>), so the engine-typed finalize call is always
        // emittable. Abstract/unreachable (private-nested) archetypes are skipped.
        var archetypePipeline = context.SyntaxProvider.ForAttributeWithMetadataName(
            fullyQualifiedMetadataName: ArchetypeAttributeFqn,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, _) =>
            {
                var symbol = (INamedTypeSymbol)ctx.TargetSymbol;
                if (symbol.IsAbstract || !IsReachableFromModuleInit(symbol))
                {
                    return null;
                }
                return symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            }
        ).Where(static s => s != null).Collect();

        // The linker follows the fields on a registered type, but not those on each field's type. Collect the
        // nested structs inspected by schema validation and by the event / command binders (#409).
        var nestedComponents = context.SyntaxProvider.ForAttributeWithMetadataName(
            ComponentAttributeFqn,
            static (node, _) => node is StructDeclarationSyntax,
            static (ctx, ct) => NestedFields((INamedTypeSymbol)ctx.TargetSymbol, ctx.SemanticModel.Compilation, ct));
        var messages = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is GenericNameSyntax { Identifier.ValueText: "Event" or "Command", Arity: 1 },
            static (ctx, ct) =>
            {
                if (ctx.SemanticModel.GetSymbolInfo(ctx.Node, ct).Symbol is not IMethodSymbol method
                    || method.ContainingType?.ToDisplayString() != "Typhon.Engine.SubscriptionsRegistry"
                    || method.TypeArguments[0] is not INamedTypeSymbol message)
                {
                    return default;
                }
                var compilation = ctx.SemanticModel.Compilation;
                var fields = NestedFields(message, compilation, ct);
                (string Name, bool IsBlittable) layout = default;
                if (message.IsUnmanagedType && CanName(message)
                    && compilation.IsSymbolAccessibleWithin(message, compilation.Assembly)
                    && HasLayoutIssue(message, LayoutCheck.Message, 0) is bool invalid)
                {
                    layout = (message.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), !invalid);
                }
                return (Fields: fields, Message: layout);
            });
        var nested = nestedComponents.Collect().Combine(messages.Where(static m => !m.Fields.IsEmpty || m.Message.Name != null).Collect());

        // (assembly name, whether Typhon.Engine is referenced by this compilation). The engine-typed ComponentCollection<T> factory can only be emitted when the
        // engine is reachable (directly or transitively); a schema-only assembly (references just Typhon.Schema.Definition) registers component specs via the
        // contract-level GeneratedSchemaRegistry and lets collection backing-stores fall back to the runtime reflective path.
        var asmInfo = context.CompilationProvider.Select(static (c, _) =>
            (Name: c.AssemblyName, HasEngine: c.GetTypeByMetadataName("Typhon.Engine.DatabaseEngine") != null));

        context.RegisterSourceOutput(componentPipeline.Combine(archetypePipeline).Combine(asmInfo).Combine(nested), static (spc, pair) =>
        {
            var (((components, archetypes), info), (componentFields, messageFields)) = pair;
            var dependencies = componentFields.Concat(messageFields.Select(static m => m.Fields)).SelectMany(static fields => fields)
                .Distinct().OrderBy(static field => field.Name, StringComparer.Ordinal).ToArray();
            var layouts = messageFields.Select(static m => m.Message).Where(static e => e.Name != null)
                .Distinct().OrderBy(static e => e.Name, StringComparer.Ordinal).ToArray();
            if (components.IsDefaultOrEmpty && archetypes.IsDefaultOrEmpty && dependencies.Length == 0 && layouts.Length == 0)
            {
                return;
            }

            spc.AddSource("__TyphonRegistry.g.cs", EmitRegistrar(components, archetypes, info.Name, info.HasEngine, dependencies, layouts));
        });

        // Cascade-delete graph validation as a BUILD-TIME diagnostic (feature #514, phase 6). Mirrors the runtime ValidateCascadeDfs: a cycle or diamond in the
        // cascade graph visible WITHIN this compilation becomes a compile error (TPH1001/TPH1002) instead of a first-Open runtime throw. The runtime keeps its
        // build-once validation for the open-world/cross-assembly path where the full graph isn't visible to one compilation, so this is an additive early check.
        var cascadePipeline = context.SyntaxProvider.ForAttributeWithMetadataName(
            fullyQualifiedMetadataName: ArchetypeAttributeFqn,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, ct) => TransformCascade(ctx, ct)
        ).Where(static m => m != null).Collect();

        context.RegisterSourceOutput(cascadePipeline, static (spc, models) => ValidateCascades(spc, models));

        // Component-declaration validation as a BUILD-TIME diagnostic (#678 step 1). Two rules, both about WHERE a component is declared:
        //   TPH1003 — a unique [Index] is scoped to the declaring archetype's subtree, so it admits exactly one declaring archetype.
        //   TPH1004 — a component may be declared once per inheritance chain; re-declaring an inherited one silently burns a second slot.
        // Same shape as the cascade diagnostics above and for the same reason: the runtime equivalent throws from Freeze(), which no test can exercise with a
        // real archetype (the generated [ModuleInitializer] registers every archetype in the assembly at load, so a throw there fails ALL of them).
        var declarationPipeline = context.SyntaxProvider.ForAttributeWithMetadataName(
            fullyQualifiedMetadataName: ArchetypeAttributeFqn,
            predicate: static (node, _) => node is ClassDeclarationSyntax,
            transform: static (ctx, ct) => TransformDeclaration(ctx, ct)
        ).Where(static m => m != null).Collect();

        context.RegisterSourceOutput(declarationPipeline, static (spc, models) => ValidateDeclarations(spc, models));
    }

    // ── Cascade-delete build-time diagnostics (#514 phase 6) ──
    private static readonly DiagnosticDescriptor CascadeCycleDescriptor = new(
        id: "TPH1001",
        title: "Cascade-delete cycle",
        messageFormat: "Cascade-delete cycle detected involving archetype '{0}'. Cycles in cascade graphs are forbidden.",
        category: "Typhon.Cascade",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true, helpLinkUri: DiagnosticHelp.For("TPH1001"));

    private static readonly DiagnosticDescriptor CascadeDiamondDescriptor = new(
        id: "TPH1002",
        title: "Cascade-delete diamond",
        messageFormat: "Cascade-delete diamond detected: archetype '{0}' is reachable via multiple cascade paths. Diamond cascade graphs are forbidden.",
        category: "Typhon.Cascade",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true, helpLinkUri: DiagnosticHelp.For("TPH1002"));

    // ═══════════════════════════════════════════════════════════════════════
    // Transform: syntax + semantic model → ArchetypeModel
    // ═══════════════════════════════════════════════════════════════════════

    private static ArchetypeModel TransformArchetype(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        var classDecl = (ClassDeclarationSyntax)ctx.TargetNode;
        var symbol = (INamedTypeSymbol)ctx.TargetSymbol;

        // Must be partial — skip silently if not (user can add partial)
        bool isPartial = false;
        foreach (var modifier in classDecl.Modifiers)
        {
            if (modifier.Text == "partial")
            {
                isPartial = true;
                break;
            }
        }

        if (!isPartial)
        {
            return null;
        }

        // Collect all Comp<T> fields: parent-first, then own
        var allFields = new List<CompFieldModel>();
        int inheritedCount = CollectParentFields(symbol, allFields, ct);
        CollectOwnFields(symbol, allFields, ct);

        if (allFields.Count == 0)
        {
            return null;
        }

        // Determine accessibility
        string accessibility = symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Protected => "protected",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            Accessibility.Private => "private",
            _ => "internal"
        };

        // Build nesting chain (if archetype is nested inside other types)
        var nestingParents = new List<string>();
        var containingType = symbol.ContainingType;
        while (containingType != null)
        {
            ct.ThrowIfCancellationRequested();
            string keyword = containingType.IsRecord ? "record" : "class";
            string containingAccess = containingType.DeclaredAccessibility switch
            {
                Accessibility.Public => "public",
                Accessibility.Internal => "internal",
                _ => "internal"
            };
            nestingParents.Insert(0, $"{containingAccess} partial {keyword} {containingType.Name}");
            containingType = containingType.ContainingType;
        }

        // A global-namespace symbol's ContainingNamespace is non-null and its ToDisplayString() yields the literal
        // "<global namespace>", NOT "". Treat it as empty so Emit takes its top-level path (types are already emitted
        // with global::-qualified references). Otherwise we'd emit `namespace <global namespace>` — unparseable (#505).
        var containingNs = symbol.ContainingNamespace;
        return new ArchetypeModel(
            ns: (containingNs == null || containingNs.IsGlobalNamespace) ? "" : containingNs.ToDisplayString(),
            className: symbol.Name,
            accessibility: accessibility,
            allCompFields: allFields.ToArray(),
            inheritedCount: inheritedCount,
            nestingParents: nestingParents.ToArray()
        );
    }

    /// <summary>Recursively collect parent archetype Comp fields. Returns total inherited field count.</summary>
    private static int CollectParentFields(INamedTypeSymbol archetypeType, List<CompFieldModel> result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var baseType = archetypeType.BaseType;
        if (baseType == null || !baseType.IsGenericType)
        {
            return 0;
        }

        // Archetype<TSelf, TParent> has 2 type args — extract TParent
        // Archetype<TSelf> has 1 type arg — root, no parent
        if (baseType.TypeArguments.Length != 2)
        {
            return 0;
        }

        if (!(baseType.TypeArguments[1] is INamedTypeSymbol parentType))
        {
            return 0;
        }

        // Recurse for grandparent first (parent-first ordering)
        CollectParentFields(parentType, result, ct);
        CollectOwnFields(parentType, result, ct);

        return result.Count;
    }

    /// <summary>Collect Comp&lt;T&gt; static readonly fields declared directly on this type.</summary>
    private static void CollectOwnFields(INamedTypeSymbol type, List<CompFieldModel> result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        foreach (var member in type.GetMembers())
        {
            if (!(member is IFieldSymbol field))
            {
                continue;
            }

            if (!field.IsStatic || !field.IsReadOnly)
            {
                continue;
            }

            if (!(field.Type is INamedTypeSymbol fieldType))
            {
                continue;
            }

            if (!fieldType.IsGenericType || fieldType.Name != "Comp" || fieldType.TypeArguments.Length != 1)
            {
                continue;
            }

            var compType = fieldType.TypeArguments[0];

            result.Add(new CompFieldModel(
                fieldName: field.Name,
                componentTypeFullName: compType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                declaringClassFullName: type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            ));
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Emit: ArchetypeModel → source code
    // ═══════════════════════════════════════════════════════════════════════

    private static string Emit(ArchetypeModel model)
    {
        var sb = new StringBuilder(2048);

        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#pragma warning disable CS8019 // Unnecessary using directive");
        sb.AppendLine();

        bool hasNamespace = !string.IsNullOrEmpty(model.Namespace);
        if (hasNamespace)
        {
            sb.Append("namespace ").AppendLine(model.Namespace);
            sb.AppendLine("{");
        }

        string indent = hasNamespace ? "    " : "";

        // Open nesting parents
        foreach (var parent in model.NestingParents)
        {
            sb.Append(indent).AppendLine(parent);
            sb.Append(indent).AppendLine("{");
            indent += "    ";
        }

        // Open the archetype partial class
        sb.Append(indent).Append(model.Accessibility).Append(" partial class ").AppendLine(model.ClassName);
        sb.Append(indent).AppendLine("{");

        string memberIndent = indent + "    ";
        string fieldIndent = memberIndent + "    ";

        // ── Values: one copy per component (#1199 — the point-access API hands out values, never references into a page) ──
        sb.Append(memberIndent).Append("/// <summary>A copy of every component of ")
          .Append(model.ClassName).Append(" (").Append(model.AllCompFields.Length).AppendLine(" components).</summary>");
        sb.Append(memberIndent).AppendLine("public struct Values");
        sb.Append(memberIndent).AppendLine("{");
        foreach (var field in model.AllCompFields)
        {
            sb.Append(fieldIndent).Append("public ").Append(field.ComponentTypeFullName)
              .Append(" ").Append(field.FieldName).AppendLine(";");
        }
        sb.Append(memberIndent).AppendLine("}");
        sb.AppendLine();

        // ── ReadAll ──
        sb.Append(memberIndent).AppendLine("/// <summary>Open the entity read-only and return a copy of every component.</summary>");
        sb.Append(memberIndent).AppendLine(
            "public static Values ReadAll(global::Typhon.Engine.Transaction tx, global::Typhon.Engine.EntityId id)");
        sb.Append(memberIndent).AppendLine("{");
        sb.Append(fieldIndent).AppendLine("var entity = tx.Open(id);");
        sb.Append(fieldIndent).AppendLine("var v = new Values();");
        foreach (var field in model.AllCompFields)
        {
            sb.Append(fieldIndent).Append("v.").Append(field.FieldName).Append(" = entity.Read(")
              .Append(field.DeclaringClassFullName).Append(".").Append(field.FieldName).AppendLine(");");
        }
        sb.Append(fieldIndent).AppendLine("return v;");
        sb.Append(memberIndent).AppendLine("}");
        sb.AppendLine();

        // ── WriteAll ──
        sb.Append(memberIndent).AppendLine("/// <summary>Open the entity for mutation and set every component from <paramref name=\"values\"/>.</summary>");
        sb.Append(memberIndent).AppendLine(
            "public static void WriteAll(global::Typhon.Engine.Transaction tx, global::Typhon.Engine.EntityId id, in Values values)");
        sb.Append(memberIndent).AppendLine("{");
        sb.Append(fieldIndent).AppendLine("var entity = tx.OpenMut(id);");
        foreach (var field in model.AllCompFields)
        {
            sb.Append(fieldIndent).Append("entity.Set(").Append(field.DeclaringClassFullName).Append(".").Append(field.FieldName)
              .Append(", in values.").Append(field.FieldName).AppendLine(");");
        }
        sb.Append(memberIndent).AppendLine("}");
        sb.AppendLine();

        // ── SpawnBatch (SOA) ──
        sb.Append(memberIndent).AppendLine(
            "/// <summary>Spawn a batch of entities with per-entity component data. Source-generated SOA overload.</summary>");
        sb.Append(memberIndent).Append("public static global::Typhon.Engine.EntityId[] SpawnBatch(");
        sb.AppendLine();
        sb.Append(fieldIndent).Append("global::Typhon.Engine.Transaction tx");
        var paramNames = new string[model.AllCompFields.Length];
        for (int f = 0; f < model.AllCompFields.Length; f++)
        {
            var field = model.AllCompFields[f];
            // Lowercase-first + "s" can manufacture a C# keyword from a field name (e.g. field "A" → "as"); @-escape so the generated parameter stays valid.
            paramNames[f] = EscapeIdentifier(char.ToLowerInvariant(field.FieldName[0]) + field.FieldName.Substring(1) + "s");
            sb.AppendLine(",");
            sb.Append(fieldIndent).Append("global::System.ReadOnlySpan<").Append(field.ComponentTypeFullName)
              .Append("> ").Append(paramNames[f]);
        }
        sb.AppendLine(")");
        sb.Append(memberIndent).AppendLine("{");

        // Count from first parameter
        sb.Append(fieldIndent).Append("int count = ").Append(paramNames[0]).AppendLine(".Length;");

        // Assert all spans same length
        for (int f = 1; f < model.AllCompFields.Length; f++)
        {
            sb.Append(fieldIndent).Append("global::System.Diagnostics.Debug.Assert(").Append(paramNames[f])
              .AppendLine(".Length == count, \"All component spans must have the same length\");");
        }

        // Allocate
        sb.Append(fieldIndent).AppendLine("var ids = new global::Typhon.Engine.EntityId[count];");
        sb.Append(fieldIndent).Append("int baseIndex = tx.SpawnBatchAllocate<")
          .Append(model.ClassName).AppendLine(">(count, ids);");

        // Write components — one call per component type, loop runs inside with zero dict lookups
        for (int f = 0; f < model.AllCompFields.Length; f++)
        {
            var field = model.AllCompFields[f];
            sb.Append(fieldIndent).Append("tx.SpawnBatchWriteAll(baseIndex, count, ")
              .Append(field.DeclaringClassFullName).Append(".").Append(field.FieldName)
              .Append(", ").Append(paramNames[f]).AppendLine(");");
        }

        sb.Append(fieldIndent).AppendLine("return ids;");
        sb.Append(memberIndent).AppendLine("}");

        // Close archetype class
        sb.Append(indent).AppendLine("}");

        // Close nesting parents
        for (int i = model.NestingParents.Length - 1; i >= 0; i--)
        {
            indent = indent.Substring(0, indent.Length - 4);
            sb.Append(indent).AppendLine("}");
        }

        if (hasNamespace)
        {
            sb.AppendLine("}");
        }

        return sb.ToString();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Component schema provider (feature #514, phase 4)
    // ═══════════════════════════════════════════════════════════════════════

    private static ComponentGenModel TransformComponent(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        var symbol = (INamedTypeSymbol)ctx.TargetSymbol;

        // Registration now happens from a per-assembly [ModuleInitializer] (feature #514 phase 5), NOT via an interface on the struct — so `partial` is no
        // longer required. The one constraint: the generated top-level registrar class must be able to *reference* the component type, so a struct nested in a
        // private/protected scope can't be registered from there — skip it (the engine falls back to runtime reflection for it).
        if (!IsReachableFromModuleInit(symbol))
        {
            return null;
        }

        // [Component(name, revision, StorageMode=, DefaultDiscipline=)]
        var componentAttr = ctx.Attributes[0];
        if (componentAttr.ConstructorArguments.Length < 2)
        {
            return null;
        }

        if (!(componentAttr.ConstructorArguments[0].Value is string name))
        {
            return null;
        }

        int revision = componentAttr.ConstructorArguments[1].Value is int rev ? rev : 1;

        string storageModeCast = null;
        string disciplineCast = null;
        foreach (var na in componentAttr.NamedArguments)
        {
            if (na.Key == "StorageMode")
            {
                storageModeCast = EnumCast("StorageMode", na.Value);
            }
            else if (na.Key == "DefaultDiscipline")
            {
                disciplineCast = EnumCast("CommitDiscipline", na.Value);
            }
        }

        string structFqn = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        var fields = new List<ComponentFieldGenModel>();
        var collectionElementFqns = new List<string>();   // element types T of ComponentCollection<T> fields → AOT-safe factory registration
        foreach (var member in symbol.GetMembers())
        {
            ct.ThrowIfCancellationRequested();

            // Mirror reflection's t.GetFields(): public, non-static instance fields only (const fields are static).
            if (!(member is IFieldSymbol field) || field.IsStatic || field.IsConst || field.DeclaredAccessibility != Accessibility.Public)
            {
                continue;
            }

            // A `fixed` buffer's field type is a pointer, and the offset expression measures `Unsafe.As<TField, byte>(…)` — a pointer cannot be a type
            // argument, and the expression would need an unsafe context besides, so emitting one does not compile. The schema drops these fields anyway
            // (`FromType` returns None for a pointer), so skipping them here loses nothing and keeps the registrar buildable (#819).
            if (field.IsFixedSizeBuffer || field.Type.TypeKind == TypeKind.Pointer)
            {
                continue;
            }

            string memberName = field.Name;
            string schemaName = memberName;
            string previousName = null;
            int? explicitFieldId = null;
            bool hasIndex = false;
            bool indexAllowMultiple = false;
            bool indexSparse = false;
            bool isForeignKey = false;
            string fkTargetFqn = null;
            bool hasSpatial = false;
            bool isRealmKey = false;
            string spatialCellSize = null;
            string spatialModeCast = null;
            string spatialCategory = null;

            foreach (var ad in field.GetAttributes())
            {
                if (ad.AttributeClass == null || ad.AttributeClass.ContainingNamespace?.ToDisplayString() != SchemaNs)
                {
                    continue;
                }

                switch (ad.AttributeClass.Name)
                {
                    case "FieldAttribute":
                        foreach (var na in ad.NamedArguments)
                        {
                            if (na.Key == "Name" && na.Value.Value is string fn)
                            {
                                schemaName = fn;
                            }
                            else if (na.Key == "PreviousName" && na.Value.Value is string pn)
                            {
                                previousName = pn;
                            }
                            else if (na.Key == "FieldId" && na.Value.Value is int fid)
                            {
                                explicitFieldId = fid;
                            }
                        }
                        break;

                    case "IndexAttribute":
                        hasIndex = true;
                        foreach (var na in ad.NamedArguments)
                        {
                            if (na.Key == "AllowMultiple" && na.Value.Value is bool am)
                            {
                                indexAllowMultiple = am;
                            }
                            else if (na.Key == "Sparse" && na.Value.Value is bool sp)
                            {
                                indexSparse = sp;
                            }
                        }
                        break;

                    case "ForeignKeyAttribute":
                        isForeignKey = true;
                        if (ad.ConstructorArguments.Length >= 1 && ad.ConstructorArguments[0].Value is INamedTypeSymbol fkt)
                        {
                            fkTargetFqn = fkt.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        }
                        break;

                    case "RealmKeyAttribute":
                        isRealmKey = true;
                        break;

                    case "SpatialIndexAttribute":
                        hasSpatial = true;
                        if (ad.ConstructorArguments.Length >= 1)
                        {
                            spatialCellSize = FloatLit(ad.ConstructorArguments[0].Value);
                        }
                        foreach (var na in ad.NamedArguments)
                        {
                            if (na.Key == "Mode")
                            {
                                spatialModeCast = EnumCast("SpatialMode", na.Value);
                            }
                            else if (na.Key == "Category")
                            {
                                spatialCategory = UIntLit(na.Value.Value);
                            }
                        }
                        break;
                }
            }

            bool? containsText = null;
            // ComponentCollection<T> field → record its element type so the generated provider can register an AOT-safe backing-store factory (B2, #409).
            if (field.Type is INamedTypeSymbol collType
                && collType.Name == "ComponentCollection"
                && collType.TypeArguments.Length == 1
                && collType.ContainingNamespace?.ToDisplayString() == SchemaNs)
            {
                collectionElementFqns.Add(collType.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                containsText = HasLayoutIssue(collType.TypeArguments[0], LayoutCheck.NestedText, 0);
            }
            else if (field.Type.TypeKind == TypeKind.Struct && field.Type.SpecialType == SpecialType.None
                && field.Type.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == ComponentAttributeFqn))
            {
                containsText = HasLayoutIssue(field.Type, LayoutCheck.NestedText, 0);
            }

            fields.Add(new ComponentFieldGenModel(
                memberName: memberName,
                schemaName: schemaName,
                fieldTypeFqn: field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                previousName: previousName,
                explicitFieldId: explicitFieldId,
                hasIndex: hasIndex,
                indexAllowMultiple: indexAllowMultiple,
                isForeignKey: isForeignKey,
                foreignKeyTargetFqn: fkTargetFqn,
                hasSpatialIndex: hasSpatial,
                spatialCellSize: spatialCellSize,
                spatialModeCast: spatialModeCast,
                spatialCategory: spatialCategory,
                isRealmKey: isRealmKey,
                indexSparse: indexSparse,
                containsText: containsText));
        }

        if (fields.Count == 0)
        {
            return null;
        }

        var containingNs = symbol.ContainingNamespace;
        string ns = (containingNs == null || containingNs.IsGlobalNamespace) ? "" : containingNs.ToDisplayString();

        var nestingParents = new List<string>();
        var containingType = symbol.ContainingType;
        while (containingType != null)
        {
            ct.ThrowIfCancellationRequested();
            string keyword = containingType.IsRecord ? "record" : (containingType.TypeKind == TypeKind.Struct ? "struct" : "class");
            nestingParents.Insert(0, $"{AccessibilityKeyword(containingType.DeclaredAccessibility)} partial {keyword} {containingType.Name}");
            containingType = containingType.ContainingType;
        }

        string hintName = structFqn
            .Replace("global::", "")
            .Replace('.', '_')
            .Replace('<', '_')
            .Replace('>', '_')
            .Replace(',', '_')
            .Replace(" ", "");

        return new ComponentGenModel(
            ns: ns,
            structName: symbol.Name,
            structFqn: structFqn,
            accessibility: AccessibilityKeyword(symbol.DeclaredAccessibility),
            schemaName: name,
            revision: revision,
            storageModeCast: storageModeCast,
            disciplineCast: disciplineCast,
            fields: fields.ToArray(),
            nestingParents: nestingParents.ToArray(),
            hintName: hintName,
            collectionElementFqns: collectionElementFqns.ToArray());
    }

    private static string AccessibilityKeyword(Accessibility a) => a switch
    {
        Accessibility.Public => "public",
        Accessibility.Internal => "internal",
        Accessibility.Protected => "protected",
        Accessibility.ProtectedOrInternal => "protected internal",
        Accessibility.ProtectedAndInternal => "private protected",
        Accessibility.Private => "private",
        _ => "internal"
    };

    // Emit an enum value as a cast from its underlying integer — robust, no member-name lookup, deterministic output.
    private static string EnumCast(string enumName, TypedConstant tc)
    {
        long iv = tc.Value == null ? 0 : Convert.ToInt64(tc.Value, System.Globalization.CultureInfo.InvariantCulture);
        return $"(global::{SchemaNs}.{enumName}){iv.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static string FloatLit(object v)
    {
        float f = v == null ? 0f : Convert.ToSingle(v, System.Globalization.CultureInfo.InvariantCulture);
        return f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "f";
    }

    private static string UIntLit(object v)
    {
        uint u = v == null ? 0u : Convert.ToUInt32(v, System.Globalization.CultureInfo.InvariantCulture);
        return u.ToString(System.Globalization.CultureInfo.InvariantCulture) + "u";
    }

    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue", "decimal", "default",
        "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto",
        "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out",
        "override", "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc",
        "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort",
        "using", "virtual", "void", "volatile", "while"
    };

    // @-escape a generated identifier when it collides with a C# reserved keyword (@keyword is valid and denotes the same identifier).
    private static string EscapeIdentifier(string name) => CSharpKeywords.Contains(name) ? "@" + name : name;

    // Whether the generated top-level registrar class (Typhon.Generated.__TyphonRegistry_*) can reference this type: it and every containing type must be
    // public or internal. A struct nested in a private/protected scope is unreachable from a sibling top-level class, so we skip it (reflection fallback).
    private static bool IsReachableFromModuleInit(INamedTypeSymbol symbol)
    {
        for (INamedTypeSymbol t = symbol; t != null; t = t.ContainingType)
        {
            var a = t.DeclaredAccessibility;
            if (a != Accessibility.Public && a != Accessibility.Internal && a != Accessibility.NotApplicable)
            {
                return false;
            }
        }
        return true;
    }

    // Turn an assembly name into a valid C# identifier suffix for the per-assembly registrar class (keeps distinct assemblies' registrars distinctly named).
    private static string SanitizeIdentifier(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return "Assembly";
        }
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (!char.IsLetterOrDigit(c) && c != '_')
            {
                chars[i] = '_';
            }
        }
        var result = new string(chars);
        if (!char.IsLetter(result[0]) && result[0] != '_')
        {
            result = "_" + result;
        }
        return result;
    }

    private enum LayoutCheck { NestedText, Message }

    // Mirror DatabaseDefinitions.HoldsText and CommandRegistry.IsBlittable, including private and unannotated fields.
    // Reference assemblies can omit private fields. Leave incomplete layouts to the runtime.
    private static bool? HasLayoutIssue(ITypeSymbol type, LayoutCheck check, int depth)
    {
        if (check == LayoutCheck.NestedText && type.Name == "String1024" && type.ContainingNamespace?.ToDisplayString() == SchemaNs)
        {
            return true;
        }
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying })
        {
            // The runtime unwraps an enum to its underlying type (Enum.GetUnderlyingType); IL can declare a char or bool one.
            return HasLayoutIssue(underlying, check, depth);
        }
        if (type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_UInt64
            or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_IntPtr or SpecialType.System_UIntPtr)
        {
            return check == LayoutCheck.Message && type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char;
        }
        if (depth > 8 || type is not INamedTypeSymbol { TypeKind: TypeKind.Struct } nested || nested.DeclaringSyntaxReferences.IsEmpty)
        {
            return null;
        }
        // A non-record primary constructor's captured parameters become compiler-synthesized fields that GetMembers does not return, but the runtime's
        // GetFields(NonPublic) does: a captured bool shifts the next field exactly as #1785 did. The layout is unknown here, so leave it to the runtime.
        if (!nested.IsRecord && nested.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is TypeDeclarationSyntax { ParameterList.Parameters.Count: > 0 }))
        {
            return null;
        }
        if (check == LayoutCheck.Message && nested.GetAttributes().Any(static a =>
            a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.StructLayoutAttribute"
            && a.ConstructorArguments.Length == 1
            && Convert.ToInt32(a.ConstructorArguments[0].Value, System.Globalization.CultureInfo.InvariantCulture) == (int)LayoutKind.Auto))
        {
            return true;
        }

        // An external field can leave its own layout unknown. A later field can still prove this layout invalid.
        bool? issue = false;
        foreach (var member in nested.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false } field)
            {
                var result = HasLayoutIssue(field.Type, check, depth + 1);
                if (result == true)
                {
                    return true;
                }
                if (result == null)
                {
                    issue = null;
                }
            }
        }
        return issue;
    }

    // A generic method can declare a message containing Wrapper<T>. T is not in scope in the registrar.
    private static bool CanName(ITypeSymbol type) => type is INamedTypeSymbol named && !named.IsFileLocal
        && (named.ContainingType == null || CanName(named.ContainingType)) && named.TypeArguments.All(CanName);

    // EquatableArray, not ImmutableArray: the incremental pipeline compares step outputs with Equals, and ImmutableArray compares by reference, so every
    // compilation change looked like a modification and re-emitted the registrar.
    private static EquatableArray<(string Name, bool Text)> NestedFields(INamedTypeSymbol root, Compilation compilation, CancellationToken ct)
    {
        var result = new List<(string Name, bool Text)>();
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        Visit(root);
        return new EquatableArray<(string Name, bool Text)>(result.ToArray());

        void Visit(INamedTypeSymbol parent)
        {
            foreach (var member in parent.GetMembers())
            {
                ct.ThrowIfCancellationRequested();
                if (member is not IFieldSymbol { IsStatic: false, IsFixedSizeBuffer: false, Type: INamedTypeSymbol type })
                {
                    continue;
                }

                if (type is { Name: "ComponentCollection", Arity: 1 } && type.ContainingNamespace.ToDisplayString() == SchemaNs
                    && type.TypeArguments[0] is INamedTypeSymbol element)
                {
                    type = element;
                }

                if (type.TypeKind != TypeKind.Struct || type.IsRefLikeType
                    || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_UInt64
                        or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_IntPtr or SpecialType.System_UIntPtr
                    || !type.IsUnmanagedType || !seen.Add(type) || !CanName(type)
                    || !compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
                {
                    continue;
                }

                var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                var text = type.AllInterfaces.Any(static i => i.Name == "IInlineUtf8Text" && i.ContainingNamespace.ToDisplayString() == "Typhon.Protocol");
                result.Add((name, text));
                Visit(type);
            }
        }
    }

    // Per-assembly reflection-free component registrar (feature #514, phase 5). One [ModuleInitializer] registers every [Component] in the assembly: its
    // ComponentSchemaSpec (pure data, offsets measured once off a stack probe) into the schema-contract-level GeneratedSchemaRegistry, plus — when this
    // compilation references the engine — each ComponentCollection<T> AOT-safe factory. Runs once at assembly load, before any DatabaseEngine reads the registry
    // — which dissolves the flaky lazy-init race and lets [Component] structs drop the `partial` requirement (the schema no longer lives on the struct).
    //
    // The spec registration targets Typhon.Schema.Definition (which every schema assembly references) rather than the engine, so schema-only assemblies register
    // too. The collection factory is engine-typed, so it is emitted only when the engine is reachable; otherwise the backing store uses the runtime reflective
    // fallback for that element type.
    private static string EmitRegistrar(ImmutableArray<ComponentGenModel> models, ImmutableArray<string> archetypeFqns,
        string assemblyName, bool hasEngine, (string Name, bool Text)[] dependencies, (string Name, bool IsBlittable)[] layouts)
    {
        // Deterministic output: sort by fully-qualified name so the emitted registrar is byte-stable regardless of the collection order.
        var sorted = models.ToArray();
        Array.Sort(sorted, static (a, b) => string.CompareOrdinal(a.StructFqn, b.StructFqn));
        var sortedArchetypes = archetypeFqns.ToArray();
        Array.Sort(sortedArchetypes, StringComparer.Ordinal);

        var sb = new StringBuilder(4096);

        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable disable");
        sb.AppendLine("#pragma warning disable CA2255 // ModuleInitializer in a schema/app assembly is intended (feature #514)");
        sb.AppendLine("#pragma warning disable CS8019 // Unnecessary using directive");
        sb.AppendLine();
        sb.AppendLine("namespace Typhon.Generated");
        sb.AppendLine("{");
        sb.Append("    internal static class __TyphonRegistry_").AppendLine(SanitizeIdentifier(assemblyName));
        sb.AppendLine("    {");
        sb.AppendLine("        /// <summary>Source-generated reflection-free component + archetype registration (feature #514). Runs once at assembly load.</summary>");
        sb.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("        internal static void Register()");
        sb.AppendLine("        {");

        foreach (var (name, _) in dependencies)
        {
            sb.Append("            global::Typhon.Schema.Definition.GeneratedSchemaRegistry.RegisterNestedFields(typeof(").Append(name).AppendLine("));");
        }

        if (hasEngine)
        {
            foreach (var (name, isBlittable) in layouts)
            {
                sb.Append("            global::Typhon.Schema.Definition.GeneratedSchemaRegistry.RegisterMessageLayout<").Append(name)
                  .AppendLine(isBlittable ? ">(true);" : ">(false);");
            }
            foreach (var (name, text) in dependencies)
            {
                if (text && name != "global::Typhon.Protocol.Utf8Text64" && name != "global::Typhon.Protocol.Utf8Text256")
                {
                    sb.Append("            global::Typhon.Engine.SubscriptionsRegistry.RegisterInlineText<").Append(name).AppendLine(">();");
                }
            }
        }

        foreach (var model in sorted)
        {
            // ComponentCollection<T> AOT-safe factories (B2, #409): T is a compile-time generic argument — no MakeGenericType/Activator. Idempotent. Only
            // emittable where the engine is referenced; a schema-only assembly falls back to the engine's runtime reflective path for these element types.
            if (hasEngine)
            {
                foreach (var elemFqn in model.CollectionElementFqns)
                {
                    sb.Append("            global::Typhon.Engine.DatabaseEngine.RegisterComponentCollectionFactory<").Append(elemFqn).AppendLine(">();");
                }
            }

            // Scoped block per component: `probe` is the stack instance every field offset is measured against. A LOCAL, deliberately — the offsets must
            // describe the MANAGED layout, which is the one every accessor reads through (`*(T*)`, `Span<T>`, `ref T`). Marshal.OffsetOf would describe the
            // marshalled layout instead, and the two disagree for bool (4 bytes marshalled, 1 managed) and char (1 vs 2) — silently, and for char without
            // even a size difference to notice. See TYPHON011.
            sb.AppendLine("            {");
            sb.Append("                var probe = default(").Append(model.StructFqn).AppendLine(");");
            sb.Append("                ref byte origin = ref global::System.Runtime.CompilerServices.Unsafe.As<").Append(model.StructFqn)
              .AppendLine(", byte>(ref probe);");
            sb.Append("                global::Typhon.Schema.Definition.GeneratedSchemaRegistry.RegisterComponent(typeof(").Append(model.StructFqn)
              .AppendLine("),");
            AppendComponentSpec(sb, model, "                    ");
            sb.AppendLine("                );");
            sb.AppendLine("            }");
        }

        // Archetype finalization barrier (replaces Archetype<T>.Touch()). Archetypes always reference the engine (they derive from Archetype<TSelf>), so
        // hasEngine is always true here; the guard is belt-and-suspenders. Registered AFTER component specs so the schema data is available for the engine's
        // later definition build (order is not strictly required — EnsureFinalized assigns component handles independently).
        if (hasEngine)
        {
            foreach (var archFqn in sortedArchetypes)
            {
                // Generic form, not RegisterArchetype(typeof(X)): the archetype is known at compile time here, so emitting it as a type ARGUMENT lets the
                // trimmer and ILC prove the archetype's static constructor survives. The Type-based overload is [RequiresUnreferencedCode] because
                // RunClassConstructor over a runtime Type is unprovable (IL2059) and no DAM annotation can preserve a cctor. #409
                sb.Append("            global::Typhon.Engine.DatabaseEngine.RegisterArchetype<").Append(archFqn).AppendLine(">();");
            }
        }

        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }

    // Appends a `new global::Typhon.Schema.Definition.ComponentSchemaSpec(...)` expression (no trailing separator) at the given indent. Shared shape with the
    // engine's reflection path so a generated and a reflected component produce byte-identical definitions.
    private static void AppendComponentSpec(StringBuilder sb, ComponentGenModel model, string indent)
    {
        string fi = indent + "    ";       // spec-argument indent
        string ei = fi + "    ";           // field-element indent

        sb.Append(indent).Append("new global::").Append(SchemaNs).AppendLine(".ComponentSchemaSpec(");
        sb.Append(fi).Append(Quote(model.SchemaName)).AppendLine(",");
        sb.Append(fi).Append(model.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)).AppendLine(",");
        sb.Append(fi).Append("new global::").Append(SchemaNs).AppendLine(".ComponentFieldSpec[]");
        sb.Append(fi).AppendLine("{");

        foreach (var f in model.Fields)
        {
            sb.Append(ei).Append("new global::").Append(SchemaNs).Append(".ComponentFieldSpec(")
              .Append(Quote(f.SchemaName)).Append(", typeof(").Append(f.FieldTypeFqn).Append("), ")
              // AsRef(in …) rather than a bare `ref probe.Member`: a component may declare a `public readonly` field, and taking a mutable ref to one is
              // CS0192. The reflection path accepts such fields, so emitting the bare form would compile here and fail in the consumer's assembly.
              .Append("(int)global::System.Runtime.CompilerServices.Unsafe.ByteOffset(ref origin, ")
              .Append("ref global::System.Runtime.CompilerServices.Unsafe.As<").Append(f.FieldTypeFqn)
              .Append(", byte>(ref global::System.Runtime.CompilerServices.Unsafe.AsRef(in probe.").Append(f.MemberName).Append(")))");

            if (f.PreviousName != null)
            {
                sb.Append(", previousName: ").Append(Quote(f.PreviousName));
            }
            if (f.ExplicitFieldId.HasValue)
            {
                sb.Append(", explicitFieldId: ").Append(f.ExplicitFieldId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            if (f.HasIndex)
            {
                sb.Append(", hasIndex: true");
                if (f.IndexAllowMultiple)
                {
                    sb.Append(", indexAllowMultiple: true");
                }
                if (f.IndexSparse)
                {
                    sb.Append(", indexSparse: true");
                }
            }
            if (f.IsForeignKey)
            {
                sb.Append(", isForeignKey: true");
                if (f.ForeignKeyTargetFqn != null)
                {
                    sb.Append(", foreignKeyTargetType: typeof(").Append(f.ForeignKeyTargetFqn).Append(")");
                }
            }
            if (f.IsRealmKey)
            {
                sb.Append(", isRealmKey: true");
            }
            if (f.HasSpatialIndex)
            {
                sb.Append(", hasSpatialIndex: true");
                if (f.SpatialCellSize != null)
                {
                    sb.Append(", spatialCellSize: ").Append(f.SpatialCellSize);
                }
                if (f.SpatialModeCast != null)
                {
                    sb.Append(", spatialMode: ").Append(f.SpatialModeCast);
                }
                if (f.SpatialCategory != null)
                {
                    sb.Append(", spatialCategory: ").Append(f.SpatialCategory);
                }
            }

            sb.Append(")");
            if (f.ContainsText.HasValue)
            {
                sb.Append(f.ContainsText.Value ? " { ContainsText = true }" : " { ContainsText = false }");
            }
            sb.AppendLine(",");
        }

        sb.Append(fi).Append("}");
        if (model.StorageModeCast != null)
        {
            sb.AppendLine().Append(fi).Append(", storageMode: ").Append(model.StorageModeCast);
        }
        if (model.DisciplineCast != null)
        {
            sb.AppendLine().Append(fi).Append(", defaultDiscipline: ").Append(model.DisciplineCast);
        }

        // Every offset above came from Unsafe.ByteOffset against the stack probe, so this spec describes the MANAGED layout. Reflection cannot say the same
        // and leaves the flag clear, which is what lets the engine refuse a bool/char component it has no way to measure (#819).
        sb.AppendLine().Append(fi).Append(", managedOffsets: true");
        sb.AppendLine();
        sb.Append(indent).Append(")");
    }
}

// ═══════════════════════════════════════════════════════════════════════
// Cascade-delete build-time validation (#514 phase 6) — mirrors runtime ArchetypeRegistry.ValidateCascadeDfs
// ═══════════════════════════════════════════════════════════════════════

public partial class ArchetypeAccessorGenerator
{
    private static CascadeArchModel TransformCascade(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        var symbol = (INamedTypeSymbol)ctx.TargetSymbol;
        var parents = new List<string>();
        CollectCascadeParents(symbol, parents, ct);
        // Emit every archetype as a node (even with no cascade FK) so ValidateCascades sees the full graph; empty ParentNames = no incoming cascade edges.
        return new CascadeArchModel(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), parents.ToArray());
    }

    // Collect the parent (cascade-source) archetypes for this archetype: for every own/inherited Comp<T> component that has an EntityLink<Parent> field marked
    // [Index(OnParentDelete != None)], the edge is Parent → thisArchetype (deleting Parent cascades to this child). Mirrors runtime BuildCascadeGraph.
    private static void CollectCascadeParents(INamedTypeSymbol archetypeType, List<string> parents, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var baseType = archetypeType.BaseType;
        if (baseType != null && baseType.IsGenericType && baseType.TypeArguments.Length == 2 && baseType.TypeArguments[1] is INamedTypeSymbol parentArch)
        {
            CollectCascadeParents(parentArch, parents, ct);
        }

        foreach (var member in archetypeType.GetMembers())
        {
            if (!(member is IFieldSymbol field) || !field.IsStatic || !field.IsReadOnly)
            {
                continue;
            }
            if (field.Type is INamedTypeSymbol ct2 && ct2.Name == "Comp" && ct2.TypeArguments.Length == 1 && ct2.TypeArguments[0] is INamedTypeSymbol compType)
            {
                ScanComponentForCascadeFk(compType, parents);
            }
        }
    }

    private static void ScanComponentForCascadeFk(INamedTypeSymbol compType, List<string> parents)
    {
        foreach (var member in compType.GetMembers())
        {
            if (!(member is IFieldSymbol field) || field.IsStatic)
            {
                continue;
            }
            if (!(field.Type is INamedTypeSymbol ft) || ft.Name != "EntityLink" || ft.TypeArguments.Length != 1)
            {
                continue;
            }

            bool cascade = false;
            foreach (var ad in field.GetAttributes())
            {
                if (ad.AttributeClass?.Name != "IndexAttribute")
                {
                    continue;
                }
                foreach (var na in ad.NamedArguments)
                {
                    if (na.Key == "OnParentDelete" && na.Value.Value is int action && action != 0)
                    {
                        cascade = true;
                    }
                }
            }

            if (cascade && ft.TypeArguments[0] is INamedTypeSymbol target)
            {
                parents.Add(target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }
        }
    }

    private static void ValidateCascades(SourceProductionContext spc, ImmutableArray<CascadeArchModel> models)
    {
        // Build parent→children adjacency from the collected (child, parents[]) edges; dedup edges so redundant FKs don't read as diamonds (only distinct paths do).
        var adjacency = new Dictionary<string, List<string>>();
        var nodes = new HashSet<string>();
        foreach (var m in models)
        {
            if (m == null)
            {
                continue;
            }
            nodes.Add(m.ChildName);
            foreach (var p in m.ParentNames)
            {
                nodes.Add(p);
                if (!adjacency.TryGetValue(p, out var list))
                {
                    list = new List<string>();
                    adjacency[p] = list;
                }
                if (!list.Contains(m.ChildName))
                {
                    list.Add(m.ChildName);
                }
            }
        }

        if (adjacency.Count == 0)
        {
            return; // no cascade edges to validate
        }

        foreach (var root in nodes)
        {
            var visited = new HashSet<string>();
            var inStack = new HashSet<string>();
            if (CascadeDfs(spc, root, adjacency, visited, inStack))
            {
                return; // report the first issue only, matching the runtime throw-on-first behavior
            }
        }
    }

    private static bool CascadeDfs(SourceProductionContext spc, string node, Dictionary<string, List<string>> adjacency, HashSet<string> visited, HashSet<string> inStack)
    {
        if (inStack.Contains(node))
        {
            spc.ReportDiagnostic(Diagnostic.Create(CascadeCycleDescriptor, Location.None, ShortName(node)));
            return true;
        }
        if (!visited.Add(node))
        {
            spc.ReportDiagnostic(Diagnostic.Create(CascadeDiamondDescriptor, Location.None, ShortName(node)));
            return true;
        }

        if (adjacency.TryGetValue(node, out var children))
        {
            inStack.Add(node);
            foreach (var child in children)
            {
                if (CascadeDfs(spc, child, adjacency, visited, inStack))
                {
                    return true;
                }
            }
            inStack.Remove(node);
        }

        return false;
    }

    private static string ShortName(string fqn)
    {
        int i = fqn.LastIndexOf('.');
        return i >= 0 ? fqn.Substring(i + 1) : fqn;
    }
}

// ═══════════════════════════════════════════════════════════════════════
// Component-declaration validation (#678 step 1) — mirrors runtime ArchetypeRegistry.ValidateComponentDeclarations
// ═══════════════════════════════════════════════════════════════════════

public partial class ArchetypeAccessorGenerator
{
    private static readonly DiagnosticDescriptor AmbiguousUniqueIndexScopeDescriptor = new(
        id: "TPH1003",
        title: "Unique index with an ambiguous scope",
        messageFormat: "Component '{0}' declares a unique [Index] on field '{1}', but {2} archetypes in the same tree (rooted at '{3}') declare it: {4}. "
                       + "The index is stored per archetype, so each of these owns a separate B+Tree and enforcing uniqueness between them would mean probing "
                       + "every sibling tree on each insert. Declare the component on their common ancestor instead, so one tree covers the whole subtree, or "
                       + "use [Index(AllowMultiple = true)]. Archetypes in UNRELATED trees may each declare it — each already has its own tree, so their "
                       + "constraints are independent and cost nothing.",
        category: "Typhon.Schema",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true, helpLinkUri: DiagnosticHelp.For("TPH1003"));

    private static readonly DiagnosticDescriptor DuplicateComponentDeclarationDescriptor = new(
        id: "TPH1004",
        title: "Component declared twice in one inheritance chain",
        messageFormat: "Archetype '{0}' declares component '{1}', which it already inherits from '{2}'. A component may be declared once per inheritance "
                       + "chain — the re-declaration consumes a second of the 16 component slots, and a whole cluster column, that nothing can address. "
                       + "Remove the Register call; the inherited slot is already there.",
        category: "Typhon.Schema",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true, helpLinkUri: DiagnosticHelp.For("TPH1004"));

    private static DeclArchModel TransformDeclaration(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        var symbol = (INamedTypeSymbol)ctx.TargetSymbol;

        var own = new List<DeclComponent>();
        CollectDeclaredComponents(symbol, own, ct);

        var inherited = new List<DeclComponent>();
        var inheritedOwner = new List<string>();
        var baseArch = ParentArchetypeOf(symbol);
        while (baseArch != null)
        {
            var atThisLevel = new List<DeclComponent>();
            CollectDeclaredComponents(baseArch, atThisLevel, ct);
            var ownerName = Display(baseArch);
            foreach (var c in atThisLevel)
            {
                inherited.Add(c);
                inheritedOwner.Add(ownerName);
            }

            baseArch = ParentArchetypeOf(baseArch);
        }

        // The tree this archetype belongs to. Two archetypes share an ancestor iff they share a root, which is what makes a unique index unenforceable
        // between them: a query names an archetype and matches its whole subtree, so only archetypes under one root can ever be searched together.
        var root = symbol;
        for (var next = ParentArchetypeOf(root); next != null; next = ParentArchetypeOf(root))
        {
            root = next;
        }

        return new DeclArchModel(Display(symbol), Display(root), own.ToArray(), inherited.ToArray(), inheritedOwner.ToArray());
    }

    /// <summary>The archetype this one derives from (<c>Archetype&lt;TSelf, TParent&gt;</c>), or <see langword="null"/> for a root archetype.</summary>
    private static INamedTypeSymbol ParentArchetypeOf(INamedTypeSymbol archetypeType)
    {
        var baseType = archetypeType.BaseType;
        if (baseType != null && baseType.IsGenericType && baseType.TypeArguments.Length == 2 && baseType.TypeArguments[1] is INamedTypeSymbol parent)
        {
            return parent;
        }

        return null;
    }

    /// <summary>The components THIS archetype declares itself — its own static readonly <c>Comp&lt;T&gt;</c> fields, not the ones it inherits.</summary>
    private static void CollectDeclaredComponents(INamedTypeSymbol archetypeType, List<DeclComponent> result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        foreach (var member in archetypeType.GetMembers())
        {
            if (!(member is IFieldSymbol field) || !field.IsStatic || !field.IsReadOnly)
            {
                continue;
            }
            if (!(field.Type is INamedTypeSymbol comp) || comp.Name != "Comp" || comp.TypeArguments.Length != 1
                || !(comp.TypeArguments[0] is INamedTypeSymbol compType))
            {
                continue;
            }

            result.Add(new DeclComponent(Display(compType), UniqueIndexFieldOf(compType)));
        }
    }

    /// <summary>
    /// Name of the first field carrying a UNIQUE <c>[Index]</c> (<c>AllowMultiple</c> absent or false), or <see langword="null"/> when the component has none.
    /// <c>[SpatialIndex]</c> is a different attribute and never matches.
    /// </summary>
    private static string UniqueIndexFieldOf(INamedTypeSymbol compType)
    {
        foreach (var member in compType.GetMembers())
        {
            if (!(member is IFieldSymbol field) || field.IsStatic)
            {
                continue;
            }

            foreach (var ad in field.GetAttributes())
            {
                if (ad.AttributeClass?.Name != "IndexAttribute")
                {
                    continue;
                }

                bool allowMultiple = false;
                foreach (var na in ad.NamedArguments)
                {
                    if (na.Key == "AllowMultiple" && na.Value.Value is bool b)
                    {
                        allowMultiple = b;
                    }
                }

                if (!allowMultiple)
                {
                    return field.Name;
                }
            }
        }

        return null;
    }

    private static void ValidateDeclarations(SourceProductionContext spc, ImmutableArray<DeclArchModel> models)
    {
        // TPH1004 first: a re-declaration also shows up as a second "declarer" below, and reporting the duplicate is the more actionable of the two messages.
        foreach (var m in models)
        {
            if (m == null)
            {
                continue;
            }

            for (int i = 0; i < m.Own.Length; i++)
            {
                for (int j = 0; j < m.Inherited.Length; j++)
                {
                    if (m.Own[i].ComponentName == m.Inherited[j].ComponentName)
                    {
                        spc.ReportDiagnostic(Diagnostic.Create(
                            DuplicateComponentDeclarationDescriptor, Location.None, m.ArchetypeName, m.Own[i].ComponentName, m.InheritedOwner[j]));
                        return;   // first issue only, matching the cascade diagnostics and the runtime throw
                    }
                }
            }
        }

        // TPH1003: count DECLARING archetypes per (component, TREE). Inheriting a component does not declare it, so a whole subtree under one declarer is the
        // shape the rule exists to bless. Grouping by TREE is the rule itself, and the reason is storage: there is one B+Tree per (archetype, indexed field),
        // so two declarers under one root own two trees with nothing spanning them — enforcing uniqueness would mean probing every sibling tree on each
        // insert (O(K) descents, and racy). Two declarers in unrelated trees already have their own trees: independent constraints, nothing to coordinate.
        var declarers = new Dictionary<(string Component, string Root), List<string>>();
        var uniqueField = new Dictionary<string, string>();
        foreach (var m in models)
        {
            if (m == null)
            {
                continue;
            }

            foreach (var c in m.Own)
            {
                if (c.UniqueIndexField == null)
                {
                    continue;   // no unique index — any number of declarers is fine, anywhere
                }

                uniqueField[c.ComponentName] = c.UniqueIndexField;
                var key = (c.ComponentName, m.RootName);
                if (!declarers.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    declarers[key] = list;
                }
                if (!list.Contains(m.ArchetypeName))
                {
                    list.Add(m.ArchetypeName);
                }
            }
        }

        foreach (var kvp in declarers)
        {
            if (kvp.Value.Count < 2)
            {
                continue;
            }

            kvp.Value.Sort(StringComparer.Ordinal);   // deterministic message across compilations
            spc.ReportDiagnostic(Diagnostic.Create(
                AmbiguousUniqueIndexScopeDescriptor, Location.None,
                kvp.Key.Component, uniqueField[kvp.Key.Component], kvp.Value.Count, kvp.Key.Root, string.Join(", ", kvp.Value)));
            return;
        }
    }

    private static string Display(INamedTypeSymbol symbol)
    {
        var fqn = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return fqn.StartsWith("global::", StringComparison.Ordinal) ? fqn.Substring("global::".Length) : fqn;
    }
}

/// <summary>One component a given archetype declares, plus the unique-index field that constrains where it may be declared.</summary>
internal readonly struct DeclComponent : IEquatable<DeclComponent>
{
    public string ComponentName { get; }

    /// <summary>Field carrying a unique <c>[Index]</c>, or <see langword="null"/> — which is what makes multiple declarers legal.</summary>
    public string UniqueIndexField { get; }

    public DeclComponent(string componentName, string uniqueIndexField)
    {
        ComponentName = componentName;
        UniqueIndexField = uniqueIndexField;
    }

    public bool Equals(DeclComponent other) => ComponentName == other.ComponentName && UniqueIndexField == other.UniqueIndexField;

    public override bool Equals(object obj) => obj is DeclComponent other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            return ((ComponentName?.GetHashCode() ?? 0) * 31) + (UniqueIndexField?.GetHashCode() ?? 0);
        }
    }
}

/// <summary>One archetype's declaration shape: what it declares itself, and what it inherits (with the ancestor each inherited component came from).</summary>
internal sealed class DeclArchModel : IEquatable<DeclArchModel>
{
    public string ArchetypeName { get; }

    /// <summary>Root of this archetype's tree — itself when it has no parent. Two archetypes share an ancestor iff they share this.</summary>
    public string RootName { get; }

    public DeclComponent[] Own { get; }
    public DeclComponent[] Inherited { get; }

    /// <summary>Parallel to <see cref="Inherited"/>: the ancestor archetype that declares that component, for the TPH1004 message.</summary>
    public string[] InheritedOwner { get; }

    public DeclArchModel(string archetypeName, string rootName, DeclComponent[] own, DeclComponent[] inherited, string[] inheritedOwner)
    {
        ArchetypeName = archetypeName;
        RootName = rootName;
        Own = own;
        Inherited = inherited;
        InheritedOwner = inheritedOwner;
    }

    public bool Equals(DeclArchModel other)
    {
        if (other is null || ArchetypeName != other.ArchetypeName || RootName != other.RootName || Own.Length != other.Own.Length
            || Inherited.Length != other.Inherited.Length)
        {
            return false;
        }

        for (int i = 0; i < Own.Length; i++)
        {
            if (!Own[i].Equals(other.Own[i]))
            {
                return false;
            }
        }

        for (int i = 0; i < Inherited.Length; i++)
        {
            if (!Inherited[i].Equals(other.Inherited[i]) || InheritedOwner[i] != other.InheritedOwner[i])
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object obj) => obj is DeclArchModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = (hash * 31) + (ArchetypeName?.GetHashCode() ?? 0);
            hash = (hash * 31) + Own.Length;
            hash = (hash * 31) + Inherited.Length;
            return hash;
        }
    }
}

internal sealed class CascadeArchModel : IEquatable<CascadeArchModel>
{
    public string ChildName { get; }
    public string[] ParentNames { get; }

    public CascadeArchModel(string childName, string[] parentNames)
    {
        ChildName = childName;
        ParentNames = parentNames;
    }

    public bool Equals(CascadeArchModel other)
    {
        if (other is null || ChildName != other.ChildName || ParentNames.Length != other.ParentNames.Length)
        {
            return false;
        }
        for (int i = 0; i < ParentNames.Length; i++)
        {
            if (ParentNames[i] != other.ParentNames[i])
            {
                return false;
            }
        }
        return true;
    }

    public override bool Equals(object obj) => obj is CascadeArchModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = hash * 31 + (ChildName?.GetHashCode() ?? 0);
            hash = hash * 31 + ParentNames.Length;
            return hash;
        }
    }
}

// ═══════════════════════════════════════════════════════════════════════
// Models — immutable, equatable for incremental caching
// ═══════════════════════════════════════════════════════════════════════

internal sealed class CompFieldModel : IEquatable<CompFieldModel>
{
    public string FieldName { get; }
    public string ComponentTypeFullName { get; }
    public string DeclaringClassFullName { get; }

    public CompFieldModel(string fieldName, string componentTypeFullName, string declaringClassFullName)
    {
        FieldName = fieldName;
        ComponentTypeFullName = componentTypeFullName;
        DeclaringClassFullName = declaringClassFullName;
    }

    public bool Equals(CompFieldModel other)
    {
        if (other is null)
        {
            return false;
        }

        return FieldName == other.FieldName
            && ComponentTypeFullName == other.ComponentTypeFullName
            && DeclaringClassFullName == other.DeclaringClassFullName;
    }

    public override bool Equals(object obj) => obj is CompFieldModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = hash * 31 + (FieldName?.GetHashCode() ?? 0);
            hash = hash * 31 + (ComponentTypeFullName?.GetHashCode() ?? 0);
            hash = hash * 31 + (DeclaringClassFullName?.GetHashCode() ?? 0);
            return hash;
        }
    }
}

internal sealed class ArchetypeModel : IEquatable<ArchetypeModel>
{
    public string Namespace { get; }
    public string ClassName { get; }
    public string Accessibility { get; }
    public CompFieldModel[] AllCompFields { get; }
    public int InheritedCount { get; }
    public string[] NestingParents { get; }

    public ArchetypeModel(
        string ns,
        string className,
        string accessibility,
        CompFieldModel[] allCompFields,
        int inheritedCount,
        string[] nestingParents)
    {
        Namespace = ns;
        ClassName = className;
        Accessibility = accessibility;
        AllCompFields = allCompFields;
        InheritedCount = inheritedCount;
        NestingParents = nestingParents;
    }

    public bool Equals(ArchetypeModel other)
    {
        if (other is null)
        {
            return false;
        }

        if (Namespace != other.Namespace
            || ClassName != other.ClassName
            || Accessibility != other.Accessibility
            || InheritedCount != other.InheritedCount
            || AllCompFields.Length != other.AllCompFields.Length
            || NestingParents.Length != other.NestingParents.Length)
        {
            return false;
        }

        for (int i = 0; i < AllCompFields.Length; i++)
        {
            if (!AllCompFields[i].Equals(other.AllCompFields[i]))
            {
                return false;
            }
        }

        for (int i = 0; i < NestingParents.Length; i++)
        {
            if (NestingParents[i] != other.NestingParents[i])
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object obj) => obj is ArchetypeModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = hash * 31 + (Namespace?.GetHashCode() ?? 0);
            hash = hash * 31 + (ClassName?.GetHashCode() ?? 0);
            hash = hash * 31 + AllCompFields.Length;
            return hash;
        }
    }
}

internal sealed class ComponentFieldGenModel : IEquatable<ComponentFieldGenModel>
{
    public string MemberName { get; }
    public string SchemaName { get; }
    public string FieldTypeFqn { get; }
    public string PreviousName { get; }
    public int? ExplicitFieldId { get; }
    public bool HasIndex { get; }
    public bool IndexAllowMultiple { get; }
    public bool IsForeignKey { get; }
    public string ForeignKeyTargetFqn { get; }
    public bool HasSpatialIndex { get; }
    public string SpatialCellSize { get; }
    public string SpatialModeCast { get; }
    public string SpatialCategory { get; }
    public bool IsRealmKey { get; }
    public bool IndexSparse { get; }
    public bool? ContainsText { get; }

    public ComponentFieldGenModel(string memberName, string schemaName, string fieldTypeFqn, string previousName, int? explicitFieldId,
        bool hasIndex, bool indexAllowMultiple, bool isForeignKey, string foreignKeyTargetFqn, bool hasSpatialIndex,
        string spatialCellSize, string spatialModeCast, string spatialCategory, bool isRealmKey = false, bool indexSparse = false, bool? containsText = null)
    {
        MemberName = memberName;
        SchemaName = schemaName;
        FieldTypeFqn = fieldTypeFqn;
        PreviousName = previousName;
        ExplicitFieldId = explicitFieldId;
        HasIndex = hasIndex;
        IndexAllowMultiple = indexAllowMultiple;
        IsForeignKey = isForeignKey;
        ForeignKeyTargetFqn = foreignKeyTargetFqn;
        HasSpatialIndex = hasSpatialIndex;
        SpatialCellSize = spatialCellSize;
        SpatialModeCast = spatialModeCast;
        SpatialCategory = spatialCategory;
        IsRealmKey = isRealmKey;
        IndexSparse = indexSparse;
        ContainsText = containsText;
    }

    public bool Equals(ComponentFieldGenModel other)
    {
        if (other is null)
        {
            return false;
        }

        return MemberName == other.MemberName
            && SchemaName == other.SchemaName
            && FieldTypeFqn == other.FieldTypeFqn
            && PreviousName == other.PreviousName
            && ExplicitFieldId == other.ExplicitFieldId
            && HasIndex == other.HasIndex
            && IndexAllowMultiple == other.IndexAllowMultiple
            && ContainsText == other.ContainsText
            && IndexSparse == other.IndexSparse
            && IsForeignKey == other.IsForeignKey
            && ForeignKeyTargetFqn == other.ForeignKeyTargetFqn
            && HasSpatialIndex == other.HasSpatialIndex
            && IsRealmKey == other.IsRealmKey
            && SpatialCellSize == other.SpatialCellSize
            && SpatialModeCast == other.SpatialModeCast
            && SpatialCategory == other.SpatialCategory;
    }

    public override bool Equals(object obj) => obj is ComponentFieldGenModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = hash * 31 + (MemberName?.GetHashCode() ?? 0);
            hash = hash * 31 + (SchemaName?.GetHashCode() ?? 0);
            hash = hash * 31 + (FieldTypeFqn?.GetHashCode() ?? 0);
            hash = hash * 31 + (PreviousName?.GetHashCode() ?? 0);
            hash = hash * 31 + (ExplicitFieldId?.GetHashCode() ?? 0);
            return hash;
        }
    }
}

internal sealed class ComponentGenModel : IEquatable<ComponentGenModel>
{
    public string Namespace { get; }
    public string StructName { get; }
    public string StructFqn { get; }
    public string Accessibility { get; }
    public string SchemaName { get; }
    public int Revision { get; }
    public string StorageModeCast { get; }
    public string DisciplineCast { get; }
    public ComponentFieldGenModel[] Fields { get; }
    public string[] NestingParents { get; }
    public string HintName { get; }
    public string[] CollectionElementFqns { get; }

    public ComponentGenModel(string ns, string structName, string structFqn, string accessibility, string schemaName, int revision,
        string storageModeCast, string disciplineCast, ComponentFieldGenModel[] fields, string[] nestingParents, string hintName,
        string[] collectionElementFqns)
    {
        Namespace = ns;
        StructName = structName;
        StructFqn = structFqn;
        Accessibility = accessibility;
        SchemaName = schemaName;
        Revision = revision;
        StorageModeCast = storageModeCast;
        DisciplineCast = disciplineCast;
        Fields = fields;
        NestingParents = nestingParents;
        HintName = hintName;
        CollectionElementFqns = collectionElementFqns;
    }

    public bool Equals(ComponentGenModel other)
    {
        if (other is null)
        {
            return false;
        }

        if (Namespace != other.Namespace
            || StructName != other.StructName
            || StructFqn != other.StructFqn
            || Accessibility != other.Accessibility
            || SchemaName != other.SchemaName
            || Revision != other.Revision
            || StorageModeCast != other.StorageModeCast
            || DisciplineCast != other.DisciplineCast
            || HintName != other.HintName
            || Fields.Length != other.Fields.Length
            || NestingParents.Length != other.NestingParents.Length
            || CollectionElementFqns.Length != other.CollectionElementFqns.Length)
        {
            return false;
        }

        for (int i = 0; i < CollectionElementFqns.Length; i++)
        {
            if (CollectionElementFqns[i] != other.CollectionElementFqns[i])
            {
                return false;
            }
        }

        for (int i = 0; i < Fields.Length; i++)
        {
            if (!Fields[i].Equals(other.Fields[i]))
            {
                return false;
            }
        }

        for (int i = 0; i < NestingParents.Length; i++)
        {
            if (NestingParents[i] != other.NestingParents[i])
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object obj) => obj is ComponentGenModel other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = hash * 31 + (StructFqn?.GetHashCode() ?? 0);
            hash = hash * 31 + (SchemaName?.GetHashCode() ?? 0);
            hash = hash * 31 + Revision;
            hash = hash * 31 + Fields.Length;
            return hash;
        }
    }
}

/// <summary>An immutable array with value equality, for incremental-generator pipeline values (ImmutableArray compares by reference).</summary>
internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T> where T : IEquatable<T>
{
    private readonly T[] _items;

    public EquatableArray(T[] items) => _items = items;

    public bool IsEmpty => _items == null || _items.Length == 0;

    public bool Equals(EquatableArray<T> other) => (_items ?? []).AsSpan().SequenceEqual(other._items ?? []);

    public override bool Equals(object obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        var hash = 17;
        foreach (var item in _items ?? [])
        {
            hash = hash * 31 + item.GetHashCode();
        }
        return hash;
    }

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)(_items ?? [])).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
