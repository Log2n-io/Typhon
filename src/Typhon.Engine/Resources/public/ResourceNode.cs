using JetBrains.Annotations;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;

namespace Typhon.Engine;

/// <summary>
/// Default <see cref="IResource"/> implementation: a concrete tree node backed by a thread-safe child collection. Subclass to override
/// <see cref="Count"/> or <see cref="DisposeWithParent"/>, or to add metrics via <see cref="IMetricSource"/>.
/// </summary>
[DebuggerDisplay("{Id}, Children: {_children.Count})")]
[PublicAPI]
public class ResourceNode : IResource
{
    /// <inheritdoc />
    public string Id { get; private set; }

    /// <inheritdoc />
    public string Name { get; private set; }

    /// <summary>
    /// Default: no count. Subclasses that wrap a countable resource (ComponentTable, Segments folder, Index, …) override this to surface a live count to the
    /// Workbench tree.
    /// </summary>
    public virtual int? Count => null;

    /// <inheritdoc />
    public ResourceType Type { get; }

    /// <inheritdoc />
    public IResource Parent { get; }

    /// <inheritdoc />
    public IEnumerable<IResource> Children => _children.Values;

    /// <inheritdoc />
    public DateTime CreatedAt { get; }

    /// <inheritdoc />
    public IResourceRegistry Owner { get; }

    /// <summary>
    /// Diagnostic metadata indicating how this resource responds when its capacity limit is reached.
    /// </summary>
    /// <remarks>
    /// <see cref="ExhaustionPolicy.None"/> for intermediate/structural nodes that don't own a bounded resource.
    /// </remarks>
    public ExhaustionPolicy ExhaustionPolicy { get; }

    /// <summary>
    /// Whether this node is disposed by its parent's <see cref="Dispose(bool)"/> cascade. Default <c>true</c>. A node whose lifecycle is owned by something
    /// other than the resource tree — e.g. a profiler exporter owned by <c>TyphonProfiler</c> — overrides this to <c>false</c>: it stays registered in the
    /// tree for display, but is disposed only by its real owner, never by an ancestor's teardown.
    /// </summary>
    public virtual bool DisposeWithParent => true;

    /// <inheritdoc />
    public bool RegisterChild(IResource child)
    {
        if (!_children.TryAdd(child.Id, child))
        {
            return false;
        }
        (Owner as ResourceRegistry)?.RaiseMutation(new ResourceMutationEventArgs
        {
            Kind = ResourceMutationKind.Added,
            NodeId = child.Id,
            ParentId = Id,
            Type = child.Type,
            Timestamp = DateTime.UtcNow
        });
        return true;
    }

    /// <inheritdoc />
    public bool RemoveChild(IResource resource)
    {
        // Remove this exact instance only: a disposing node must never evict a newer sibling registered under the same id (#1746).
        if (!_children.TryRemove(new KeyValuePair<string, IResource>(resource.Id, resource)))
        {
            return false;
        }
        (Owner as ResourceRegistry)?.RaiseMutation(new ResourceMutationEventArgs
        {
            Kind = ResourceMutationKind.Removed,
            NodeId = resource.Id,
            ParentId = Id,
            Type = resource.Type,
            Timestamp = DateTime.UtcNow
        });
        return true;
    }

    private readonly ConcurrentDictionary<string, IResource> _children = new();

    /// <summary>
    /// Creates a node and registers it under <paramref name="parent"/>, inheriting the parent's <see cref="Owner"/>.
    /// </summary>
    /// <param name="id">
    /// Stable identifier among <paramref name="parent"/>'s children. Defaults to the runtime type name when <c>null</c>. When a live sibling already holds
    /// it under a <see cref="ResourceNode"/> parent, the node takes the first free <c>id_n</c> (n ≥ 2), which <see cref="Id"/> reports.
    /// </param>
    /// <param name="type">Resource classification.</param>
    /// <param name="parent">Parent node; must be non-null (the root is created internally). This node is added to its children.</param>
    /// <param name="exhaustionPolicy">
    /// Diagnostic metadata describing how this node reacts when its capacity is exhausted. <see cref="ExhaustionPolicy.None"/> for structural nodes.
    /// </param>
    /// <param name="name">Human-readable display label. Defaults to <paramref name="id"/> when <c>null</c>.</param>
    public ResourceNode(string id, ResourceType type, IResource parent, ExhaustionPolicy exhaustionPolicy = ExhaustionPolicy.None, string name = null)
    {
        Id = id ?? $"{GetType().Name}";
        Name = name ?? Id;
        Type = type;
        Parent = parent;
        Owner = parent.Owner;
        ExhaustionPolicy = exhaustionPolicy;
        CreatedAt = DateTime.UtcNow;
        // _children is already initialized (field initializer) so subscribers to NodeMutated
        // can safely walk our (empty) child set during the Added event.
        // An id a LIVE sibling holds is legitimate — two runtimes alive on one engine both build a "DagScheduler", two live exporters both a "TcpExporter" —
        // so the later node takes the first free numbered id ("DagScheduler_2" — a separator a URL path segment and an OTel instrument name both accept)
        // instead of staying out of the tree. A DISPOSED node no longer holds its id, since Dispose detaches it, so a node recreated after its
        // predecessor's disposal gets the plain id back (#1746). Only a ResourceNode parent refuses for a taken id alone: other IResource implementations
        // (memory blocks, bitmaps) hold no children and refuse every registration, so retrying under them would never end.
        if (Parent.RegisterChild(this) || Parent is not ResourceNode)
        {
            return;
        }

        var baseId = Id;
        for (var n = 2; ; n++)
        {
            Id = $"{baseId}_{n}";
            Name = name ?? Id;
            if (Parent.RegisterChild(this))
            {
                break;
            }
        }
    }

    /// <summary>
    /// For a subclass's base-call argument: runs <paramref name="validate"/>, then returns <paramref name="parent"/> — so a constructor's argument checks run
    /// BEFORE this node registers with its parent.
    /// </summary>
    /// <remarks>
    /// <b>The base constructor registers the node (#1774).</b> A check in the subclass body runs after that, and a throw there left a half-built node in the
    /// tree for good: nothing holds it, so nothing disposes it, and its id stays taken — the corrected retry registered as <c>id_2</c>. A check in the
    /// base-call arguments runs first, and a throw there registers nothing.
    /// </remarks>
    /// <param name="parent">The parent the node registers with; must be non-null.</param>
    /// <param name="validate">The constructor's argument checks.</param>
    /// <returns><paramref name="parent"/>.</returns>
    protected static IResource ValidatedParent(IResource parent, Action validate)
    {
        ArgumentNullException.ThrowIfNull(parent);
        validate();
        return parent;
    }

    internal static ResourceNode CreateRoot(ResourceRegistry registry) => new(registry);

    private ResourceNode(ResourceRegistry registry)
    {
        Id = "Root";
        Name = "Root";
        Type = ResourceType.Node;
        Parent = null;
        Owner = registry;
        ExhaustionPolicy = ExhaustionPolicy.None;
        CreatedAt = DateTime.UtcNow;
    }

    /// <summary>Disposes this node and, recursively, every child whose <see cref="DisposeWithParent"/> is <c>true</c>.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases child resources. When <paramref name="disposing"/> is <c>true</c>, cascades disposal to each child except those whose
    /// <see cref="DisposeWithParent"/> is <c>false</c> (their lifecycle is owned elsewhere), clears the child set, then detaches this node from its
    /// <see cref="Parent"/> — last, so the subtree stays walkable while the children dispose, and so a node recreated under the same id can register.
    /// </summary>
    /// <param name="disposing"><c>true</c> when called from <see cref="Dispose()"/>; <c>false</c> from a finalizer, in which case this is a no-op.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }
        foreach (var resource in _children.Values)
        {
            // Skip children whose lifecycle is owned elsewhere (e.g. profiler exporters owned by TyphonProfiler) — they are in the tree for display only.
            if (resource is ResourceNode node && !node.DisposeWithParent)
            {
                continue;
            }
            resource.Dispose();
        }
        _children.Clear();
        Parent?.RemoveChild(this);
    }
}