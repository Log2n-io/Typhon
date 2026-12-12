using JetBrains.Annotations;
using System.Diagnostics.CodeAnalysis;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using Typhon.Protocol;
using Typhon.Schema.Definition;

namespace Typhon.Engine;

/// <summary>Fills a labelled metric's values, one per label in the declared order (09 § 15, D5).</summary>
/// <param name="values">As many values as the metric has labels, zeroed; a value left unwritten is sent as zero.</param>
[PublicAPI]
public delegate void MetricValuesSource(Span<double> values);

/// <summary>
/// What a metric measures.
/// </summary>
[PublicAPI]
public enum MetricKind
{
    /// <summary>A value that is read as it stands: a queue depth, a latency percentile, a count of live things.</summary>
    Gauge = 0,

    /// <summary>A total that only rises, wrapping at 2³². A client differences two samples; a skipped sample costs nothing.</summary>
    Counter = 1,
}

/// <summary>
/// The declaration surface for engine-owned replication: the projections clients may see, the profiles that decide what each session watches, the commands
/// clients may send, the events they hear and the metrics they are told about.
/// </summary>
/// <remarks>
/// <para>
/// <b>Reached through <see cref="TyphonRuntime.Subscriptions"/>, and configured before <see cref="TyphonRuntime.Start"/>.</b> Replication rides the tick, so
/// it belongs to the runtime rather than to <see cref="DatabaseEngine"/>; and everything here is compiled once at <c>Start</c>, which is why the registry
/// freezes there and refuses a late declaration instead of quietly not applying it.
/// </para>
/// <para>
/// <b>Declaring costs nothing at run time.</b> The registry holds names, codecs and policy; it has no per-tick presence at all. What the tick sees is the
/// compiled plan the projection compiler builds from it, in which every name has already become an offset.
/// </para>
/// <para>
/// <b>Malformed declarations are refused where they are written.</b> A duplicate wire name, a ninth change group, a 256th archetype, a 64-bit source with no
/// explicit narrowing and a metric under the reserved <c>typhon.</c> prefix all throw from the call that declared them. What cannot be judged from one
/// declaration — an observer shape or a source that a later phase builds — is refused at <c>Start</c>, with the phase named.
/// </para>
/// </remarks>
[PublicAPI]
public sealed class SubscriptionsRegistry
{
    /// <summary>
    /// Registers the layout of an inline UTF-8 text field for Native AOT. The generator does this for concrete
    /// <c>Event&lt;T&gt;</c> and <c>Command&lt;T&gt;</c> calls. Call it before starting a host that registers messages indirectly.
    /// </summary>
    /// <typeparam name="T">The inline text struct, with a leading ushort length and a fixed byte buffer.</typeparam>
    public static void RegisterInlineText<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>(
        ) where T : unmanaged, IInlineUtf8Text =>
        MessageText.Register<T>();

    private readonly List<ArchetypeProjection> _archetypes = [];
    private readonly List<ProfileDeclaration> _profiles = [];
    private readonly List<string> _realmKinds = [];
    private readonly List<CommandDeclaration> _commands = [];
    private readonly List<EventDeclaration> _events = [];
    private readonly List<MetricDeclaration> _metrics = [];
    private readonly List<GroupSetDeclaration> _groupSets = [];

    /// <summary>
    /// Creates a registry over the given options.
    /// </summary>
    /// <param name="options">The operator's replication options. <see langword="null"/> takes the defaults.</param>
    /// <remarks>
    /// The runtime builds its own from <see cref="RuntimeOptions.Subscriptions"/> and exposes it as <see cref="TyphonRuntime.Subscriptions"/>; that is the one
    /// the engine reads. Constructing one directly is for a test, or for an application that assembles its declarations somewhere other than beside its host.
    /// </remarks>
    public SubscriptionsRegistry(SubscriptionsOptions options = null) => Options = options ?? new SubscriptionsOptions();

    /// <summary>The operator's replication options.</summary>
    public SubscriptionsOptions Options { get; }

    /// <summary>Session kinds, admission and the tick-visible session lifecycle.</summary>
    public SubscriptionsSessions Sessions { get; } = new();

    /// <summary>Whether <c>Start</c> has compiled these declarations. A frozen registry refuses every further declaration.</summary>
    public bool IsFrozen { get; private set; }

    /// <summary>The archetype projections, in declaration order.</summary>
    public IReadOnlyList<ArchetypeProjection> Archetypes => _archetypes;

    /// <summary>The interest profiles, in declaration order.</summary>
    public IReadOnlyList<ProfileDeclaration> Profiles => _profiles;

    /// <summary>The command types, in declaration order.</summary>
    public IReadOnlyList<CommandDeclaration> Commands => _commands;

    /// <summary>The replicated events, in declaration order.</summary>
    public IReadOnlyList<EventDeclaration> Events => _events;

    /// <summary>The application's metrics, in declaration order. The built-ins are not listed here: the engine owns them.</summary>
    public IReadOnlyList<MetricDeclaration> Metrics => _metrics;

    /// <summary>The group sets declared with <see cref="Groups"/>, in ordinal name order — the catalog's: a set's index is its number on the wire.</summary>
    public IReadOnlyList<GroupSetDeclaration> GroupSets => _groupSets;

    /// <summary>
    /// Declares what clients may see of an archetype.
    /// </summary>
    /// <typeparam name="TArchetype">The archetype.</typeparam>
    /// <param name="configure">Declares its position, fields and owner section.</param>
    /// <returns>This registry.</returns>
    public SubscriptionsRegistry Archetype<TArchetype>(Action<ArchetypeProjectionBuilder> configure) where TArchetype : Archetype<TArchetype>
        => DeclareArchetype<TArchetype>(configure, isStatic: false);

    /// <summary>
    /// Declares an archetype whose replicated state never changes: its record is sent once, on enter, and never updated.
    /// </summary>
    /// <typeparam name="TArchetype">The archetype.</typeparam>
    /// <param name="configure">Declares its position and fields.</param>
    /// <returns>This registry.</returns>
    /// <remarks>
    /// This is not an optimization hint the engine may ignore. A static archetype has no change groups and no per-entity comparison at all, so a world of
    /// scenery costs the projection pass nothing per tick — which is the difference between replicating a landscape and replicating a simulation.
    /// </remarks>
    public SubscriptionsRegistry Static<TArchetype>(Action<ArchetypeProjectionBuilder> configure) where TArchetype : Archetype<TArchetype>
        => DeclareArchetype<TArchetype>(configure, isStatic: true);

    /// <summary>
    /// Declares an archetype from its replication attributes (design/Subscriptions/11 § 5): <c>[Replicated]</c> on the archetype, <c>[Motion]</c> or
    /// <c>[Position]</c> on a <c>Comp&lt;T&gt;</c> field, <c>[Replicate]</c>, <c>[OnEnter]</c>, <c>[Owner]</c>, <c>[Fraction]</c>, <c>[Heading]</c> on its
    /// components' fields. The source generator compiles them into the builder calls <see cref="Archetype{TArchetype}(Action{ArchetypeProjectionBuilder})"/>
    /// would take; calling that overload instead replaces the attributes entirely, which is how a deployment overrides them.
    /// </summary>
    /// <typeparam name="TArchetype">
    /// A <c>[Replicated]</c> archetype: the generator implements <see cref="IReplicatedArchetype"/> on it, so an archetype without the attribute — or an
    /// assembly the generator does not run in — does not compile here.
    /// </typeparam>
    /// <returns>This registry.</returns>
    public SubscriptionsRegistry Archetype<TArchetype>() where TArchetype : Archetype<TArchetype>, IReplicatedArchetype
        => DeclareArchetype<TArchetype>(static a => TArchetype.DeclareReplication(a), TArchetype.ReplicatedStatic);

    /// <summary>The fields a command or event type's attributes declare, or <see langword="null"/> — read once per declaration, without reflection.</summary>
    /// <exception cref="InvalidOperationException">
    /// The type carries <c>[ReplicatedMessage]</c> and the generator never ran on its assembly: its attributes would silently be ignored.
    /// </exception>
    private static MessageFieldDeclaration[] AttributedFieldsOf<T>() where T : unmanaged
    {
        if (default(T) is IReplicatedMessage message)
        {
            return message.ReplicatedFields();
        }

        if (typeof(T).IsDefined(typeof(ReplicatedMessageAttribute), inherit: false))
        {
            throw new InvalidOperationException(
                $"'{typeof(T).Name}' is [ReplicatedMessage] but does not implement IReplicatedMessage: the Typhon source generator did not run on its " +
                "assembly, so its codec attributes would be ignored. Reference the generator (Typhon.Generators.Consumer) from that project.");
        }

        return null;
    }

    /// <summary>The realm kinds declared with <see cref="RealmKinds"/>; the default kind <c>""</c> is implicit.</summary>
    public IReadOnlyList<string> DeclaredRealmKinds => _realmKinds;

    /// <summary>
    /// Declares the kinds a realm may carry (12-realms § 1.4) — <c>planet</c>, <c>interior</c>, <c>space</c> — which a profile's variants are chosen by
    /// (<see cref="ProfileBuilder.In"/>). The default kind <c>""</c> always exists; the catalog lists them in canonical order.
    /// </summary>
    /// <param name="kinds">Distinct, non-empty names.</param>
    /// <returns>This registry.</returns>
    public SubscriptionsRegistry RealmKinds(params string[] kinds)
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(kinds);
        foreach (var kind in kinds)
        {
            if (string.IsNullOrEmpty(kind))
            {
                throw new ArgumentException("A realm kind is a non-empty name; the default kind, \"\", always exists.", nameof(kinds));
            }

            if (_realmKinds.Contains(kind))
            {
                throw new InvalidOperationException($"Realm kind '{kind}' is already declared.");
            }

            if (_realmKinds.Count + 2 > ProtocolConstants.MaxRealmKinds)
            {
                throw new InvalidOperationException($"At most {ProtocolConstants.MaxRealmKinds - 1} realm kinds beside the default one.");
            }

            _realmKinds.Add(kind);
        }

        return this;
    }

    /// <summary>
    /// Declares a named set of observers a session can be bound to.
    /// </summary>
    /// <param name="name">The profile's name.</param>
    /// <param name="configure">Declares its observers.</param>
    /// <returns>This registry.</returns>
    public SubscriptionsRegistry Profile(string name, Action<ProfileBuilder> configure)
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(configure);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A profile needs a name.", nameof(name));
        }

        foreach (var existing in _profiles)
        {
            if (string.Equals(existing.Name, name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Profile '{name}' is already declared.");
            }
        }

        var profile = new ProfileDeclaration(name);
        configure(new ProfileBuilder(profile));
        _profiles.Add(profile);
        return this;
    }

    /// <summary>
    /// Declares a group set (14 § 3): a family of groups, each a key its members carry in an indexed field, held by a session while its selector names the
    /// key — for a region set, while the session's observer meets the region's extent (<see cref="ObserverBuilder.Groups(string, double)"/>).
    /// </summary>
    /// <param name="name">The set's name, as profiles and the catalog name it.</param>
    /// <param name="configure">Declares the selector and the members.</param>
    /// <returns>This registry.</returns>
    public SubscriptionsRegistry Groups(string name, Action<GroupSetBuilder> configure)
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(configure);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A group set needs a name.", nameof(name));
        }

        foreach (var existing in _groupSets)
        {
            if (string.Equals(existing.Name, name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Group set '{name}' is already declared.");
            }
        }

        if (_groupSets.Count == MaxGroupSets)
        {
            throw new NotSupportedException($"Group set '{name}' would be the {MaxGroupSets + 1}th: a runtime declares at most {MaxGroupSets}.");
        }

        var set = new GroupSetDeclaration(name);
        configure(new GroupSetBuilder(set));

        // Ordinal name order, the catalog's: a set's index here is the one its SOURCES records carry.
        var at = 0;
        while (at < _groupSets.Count && string.CompareOrdinal(_groupSets[at].Name, name) < 0)
        {
            at++;
        }

        _groupSets.Insert(at, set);
        return this;
    }

    /// <summary>
    /// Declares an event type clients receive, and how it is routed. Systems send one with <see cref="SubscriptionsCommands.Emit{T}"/>.
    /// </summary>
    /// <typeparam name="T">The event type: an unmanaged, blittable struct.</typeparam>
    /// <param name="configure">Declares routing and fields.</param>
    /// <returns>This registry.</returns>
    /// <remarks>
    /// <b>Emitted, not drained (09 § 11, Q3).</b> An event a client sees is emitted explicitly, as state is pushed (ADR-067): an application that also
    /// applies its events keeps its own <see cref="EventQueue{T}"/> for the simulation and emits what clients should see.
    /// </remarks>
    public SubscriptionsRegistry Event<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>(
        Action<EventBuilder<T>> configure) where T : unmanaged
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(configure);

        SubscriptionsNames.RefuseReservedName(typeof(T).Name, "An event");
        foreach (var existing in _events)
        {
            if (existing.EventType == typeof(T))
            {
                throw new InvalidOperationException($"Event '{typeof(T).Name}' is already declared.");
            }
        }

        var declaration = new EventDeclaration(typeof(T), static () => Marshal.SizeOf<T>(),
            static field => (int)Marshal.OffsetOf<T>(field), _events.Count, System.Runtime.CompilerServices.Unsafe.SizeOf<T>(), AttributedFieldsOf<T>())
        {
            IsBlittable = GeneratedSchemaRegistry.MessageLayout<T>.IsBlittable
        };
        configure(new EventBuilder<T>(declaration));

        // Here, and not at Start: a field defaults to its raw type, and the types that have no default — a 64-bit integer, a double — can only be answered by
        // Field or Ignore, which run inside `configure`. This is the first moment the answer is knowable, and it is still the line the author wrote.
        declaration.CompleteDeclaration();
        _events.Add(declaration);
        return this;
    }

    /// <summary>
    /// Declares a command type clients may send.
    /// </summary>
    /// <typeparam name="T">The command type: an unmanaged struct.</typeparam>
    /// <param name="configure">Declares delivery, rate, roles and pre-check.</param>
    /// <returns>This registry.</returns>
    public SubscriptionsRegistry Command<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>(
        Action<CommandBuilder<T>> configure) where T : unmanaged
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(configure);

        SubscriptionsNames.RefuseBuiltInCommandName(typeof(T).Name);
        foreach (var existing in _commands)
        {
            if (existing.CommandType == typeof(T))
            {
                throw new InvalidOperationException($"Command '{typeof(T).Name}' is already declared.");
            }
        }

        var declaration = new CommandDeclaration(typeof(T), static () => Marshal.SizeOf<T>(),
            static field => (int)Marshal.OffsetOf<T>(field), _commands.Count, AttributedFieldsOf<T>())
        {
            IsBlittable = GeneratedSchemaRegistry.MessageLayout<T>.IsBlittable
        };
        configure(new CommandBuilder<T>(declaration));

        // Here, and not at Start: a field defaults to its raw type, and the types that have no default — a 64-bit integer, a double — can only be answered by
        // Field or Ignore, which run inside `configure`. This is the first moment the answer is knowable, and it is still the line the author wrote.
        declaration.CompleteDeclaration();
        foreach (var existing in _commands)
        {
            if (string.Equals(existing.Name, declaration.Name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Command name '{declaration.Name}' is already taken by '{existing.CommandType.Name}'.");
            }
        }

        _commands.Add(declaration);
        return this;
    }

    /// <summary>
    /// Declares an application metric, carried to sessions that asked for statistics.
    /// </summary>
    /// <param name="name">The metric's name. The <c>typhon.</c> prefix is reserved for the engine's own.</param>
    /// <param name="unit">Its unit, as a client displays it — <c>ms</c>, <c>count</c>, <c>B/s</c>.</param>
    /// <param name="codec">How the value travels. Encoders saturate: no NaN and no infinity reach the wire.</param>
    /// <param name="source">Reads the current value, once per emission — not once per session.</param>
    /// <param name="kind">Gauge or counter.</param>
    /// <param name="labels">The label set, for a metric that contributes one value per label rather than one value.</param>
    /// <returns>This registry.</returns>
    public SubscriptionsRegistry Metric(string name, string unit, Codec codec, Func<double> source, MetricKind kind = MetricKind.Gauge,
        string[] labels = null)
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(source);
        CheckMetric(name, unit, codec);
        _metrics.Add(new MetricDeclaration(name, unit, codec, kind, labels, source, _metrics.Count));
        return this;
    }

    /// <summary>
    /// Declares a labelled application metric (09 § 15, D5): one value per label, all read by one call per emission — not one per label, not one per
    /// session.
    /// </summary>
    /// <param name="name">The metric's name. The <c>typhon.</c> prefix is reserved for the engine's own.</param>
    /// <param name="unit">Its unit.</param>
    /// <param name="codec">How each value travels.</param>
    /// <param name="labels">The labels, at least one, distinct: the order the values are written in.</param>
    /// <param name="source">Fills the values, one per label in <paramref name="labels"/>' order; a value it leaves unwritten is zero.</param>
    /// <param name="kind">Gauge or counter.</param>
    /// <returns>This registry.</returns>
    public SubscriptionsRegistry Metric(string name, string unit, Codec codec, string[] labels, MetricValuesSource source,
        MetricKind kind = MetricKind.Gauge)
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(labels);
        CheckMetric(name, unit, codec);
        if (labels.Length == 0 || labels.Distinct(StringComparer.Ordinal).Count() != labels.Length || labels.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException($"Metric '{name}' needs at least one label, each named and distinct: a value is addressed by its label.",
                nameof(labels));
        }

        _metrics.Add(new MetricDeclaration(name, unit, codec, kind, labels, null, _metrics.Count) { ValuesSource = source });
        return this;
    }

    /// <summary>
    /// Declares a per-session application metric (09 § 15, D5): a value for each session that asked for statistics, read once per such session per
    /// emission — a second, on the tick every block is sent.
    /// </summary>
    /// <param name="name">The metric's name. The <c>typhon.</c> prefix is reserved for the engine's own.</param>
    /// <param name="unit">Its unit.</param>
    /// <param name="codec">How the value travels.</param>
    /// <param name="source">Reads the session's value. It runs on a frame worker, concurrently for different sessions: it must not write shared state.</param>
    /// <param name="kind">Gauge or counter.</param>
    /// <returns>This registry.</returns>
    public SubscriptionsRegistry SessionMetric(string name, string unit, Codec codec, Func<SessionId, double> source, MetricKind kind = MetricKind.Gauge)
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(source);
        CheckMetric(name, unit, codec);
        _metrics.Add(new MetricDeclaration(name, unit, codec, kind, null, null, _metrics.Count) { SessionSource = source });
        return this;
    }

    private void CheckMetric(string name, string unit, Codec codec)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A metric needs a name.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(unit))
        {
            throw new ArgumentException($"Metric '{name}' needs a unit; a number with no unit cannot be displayed or compared.", nameof(unit));
        }

        if (!codec.IsDeclared)
        {
            throw new ArgumentException($"Metric '{name}' needs a codec.", nameof(codec));
        }

        if (name.StartsWith(ProtocolConstants.BuiltInMetricPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Metric '{name}' uses the reserved '{ProtocolConstants.BuiltInMetricPrefix}' prefix, which names the engine's own metrics at reserved " +
                $"indices 0-{ProtocolConstants.FirstAppMetricIdx - 1}. Application metrics take any other name.");
        }

        foreach (var existing in _metrics)
        {
            if (string.Equals(existing.Name, name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Metric '{name}' is already declared.");
            }
        }
    }

    /// <summary>
    /// Compiles nothing yet: it closes the registry to further declaration and refuses what a later phase builds. Called by <see cref="TyphonRuntime.Start"/>.
    /// </summary>
    internal void Freeze()
    {
        if (IsFrozen)
        {
            return;
        }

        RefuseUnbuiltShapes();
        Sessions.Freeze();
        IsFrozen = true;
    }

    private SubscriptionsRegistry DeclareArchetype<TArchetype>(Action<ArchetypeProjectionBuilder> configure, bool isStatic)
        where TArchetype : Archetype<TArchetype>
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(configure);

        foreach (var existing in _archetypes)
        {
            if (existing.ArchetypeType == typeof(TArchetype))
            {
                throw new InvalidOperationException($"Archetype '{typeof(TArchetype).Name}' already has a projection.");
            }
        }

        if (_archetypes.Count == ProtocolConstants.MaxArchetypes)
        {
            throw new InvalidOperationException(
                $"'{typeof(TArchetype).Name}' would be the {_archetypes.Count + 1}th replicated archetype, and " +
                $"{ProtocolConstants.MaxArchetypes} is the limit: a client's entity handle holds the archetype in 8 bits. " +
                "It bounds replicated archetypes, not the archetypes a database may hold.");
        }

        var projection = new ArchetypeProjection(typeof(TArchetype), _archetypes.Count, isStatic);
        configure(new ArchetypeProjectionBuilder(projection));
        _archetypes.Add(projection);
        return this;
    }

    // The anchor's target: the entity a Bind follows or the point an At fixes — a variant must name the same one as its profile.
    private static (EntityId Entity, Vector3D? Point) AnchorOf(ProfileDeclaration profile)
    {
        foreach (var observer in profile.Observers)
        {
            if (observer.Kind != ObserverKind.Aggregate)
            {
                return (observer.BoundEntity, observer.Placement);
            }
        }

        return (EntityId.Null, null);
    }

    // Where a profile takes its realm from (12-realms § 1.3): an anchored observer's entity or fixed point, otherwise the application's placement.
    private static ViewpointSource SourceOf(ProfileDeclaration profile)
    {
        foreach (var observer in profile.Observers)
        {
            if (observer.Kind == ObserverKind.Aggregate)
            {
                continue;
            }

            return observer.FollowsControlled ? ViewpointSource.Controlled
                : observer.BoundEntity != EntityId.Null ? ViewpointSource.Bound
                : observer.Placement.HasValue ? ViewpointSource.Fixed
                : ViewpointSource.Placed;
        }

        return ViewpointSource.Placed;
    }

    // What a shape does not have, per observer (09 § 5–7): checked for a profile and for each of its variants.
    private static void RefuseUnbuiltObservers(string name, ProfileDeclaration profile)
    {
        foreach (var observer in profile.Observers)
        {
            if (observer.Kind == ObserverKind.Sphere
                && (observer.BoundEntity != EntityId.Null ? 1 : 0) + (observer.FollowsControlled ? 1 : 0) + (observer.Placement.HasValue ? 1 : 0) > 1)
            {
                // Bind, AroundControlled and At each name where the sphere is centred; two of them name two places, and serving either would be a
                // silent substitution.
                throw new NotSupportedException(
                    $"Profile '{name}' declares a Sphere centred in more than one way (Bind, AroundControlled, At). Declare one.");
            }

            if (observer.Kind != ObserverKind.Sphere
                && (observer.BoundEntity != EntityId.Null ? 1 : 0) + (observer.FollowsControlled ? 1 : 0) + (observer.Placement.HasValue ? 1 : 0) > 1)
            {
                // On a World or a ClientRegion an anchor names the session's realm only (12-realms § 1.3) — and two anchors name two realms.
                throw new NotSupportedException(
                    $"Profile '{name}' anchors a {observer.Kind} observer in more than one way (Bind, AroundControlled, At). Declare one.");
            }

            if (observer.NearBudget != 0 && observer.Kind != ObserverKind.ClientRegion)
            {
                throw new NotSupportedException(
                    $"Profile '{name}' declares a near budget on a {observer.Kind} observer. A near budget caps a ClientRegion's delivered cells " +
                    "(09 § 7); a Sphere's session takes a byte budget (SetBudget).");
            }

            if (observer.FarTileM != 0)
            {
                throw new NotSupportedException(
                    $"Profile '{name}' declares a far tier with Far(tileM, maxHz). The far tier is an Aggregate beside the entity observer: " +
                    "p.Aggregate(tileM, rateHz).Of<A>().");
            }

        }
    }

    private void RefuseUnbuiltShapes()
    {
        foreach (var profile in _profiles)
        {
            // Variants by realm kind (12-realms § 1.4): of declared kinds only, one per kind, never nested, and sharing the base's realm source — the
            // realm a session is in is resolved before its variant is, so every variant must agree on where it comes from.
            foreach (var (kind, variant) in profile.Variants)
            {
                if (!_realmKinds.Contains(kind) && kind.Length != 0)
                {
                    throw new InvalidOperationException($"Profile '{profile.Name}' has a variant for realm kind '{kind}', which RealmKinds does not declare.");
                }

                if (variant.Variants.Count > 0 || variant.Excluded.Count > 0)
                {
                    throw new NotSupportedException($"Profile '{profile.Name}': a variant ('{kind}') declares variants of its own. Variants do not nest.");
                }

                if (SourceOf(variant) != SourceOf(profile) || AnchorOf(variant) != AnchorOf(profile))
                {
                    throw new NotSupportedException(
                        $"Profile '{profile.Name}': its '{kind}' variant takes its realm from another anchor ({SourceOf(variant)}) than the profile " +
                        $"({SourceOf(profile)}). A session's realm is resolved before its variant, so every variant follows the same one (12-realms § 1.3).");
                }

                if (variant.TickDivisor != profile.TickDivisor || variant.PushDetection != profile.PushDetection)
                {
                    throw new NotSupportedException(
                        $"Profile '{profile.Name}': its '{kind}' variant declares its own Every or Detection. Both are profile-wide (12-realms § 1.4): declare " +
                        "them on the profile, before its variants.");
                }

                RefuseUnbuiltObservers(profile.Name + "[" + kind + "]", variant);
            }

            if (profile.Variants.Count > 0 && profile.Observers.Count == 0)
            {
                throw new NotSupportedException(
                    $"Profile '{profile.Name}' has variants and observes nothing itself: the realms of every other kind would serve it nothing, silently. " +
                    "Give it its own observers, and exclude the kinds it must not serve with NotIn.");
            }

            foreach (var kind in profile.Excluded)
            {
                if (!_realmKinds.Contains(kind) && kind.Length != 0)
                {
                    throw new InvalidOperationException($"Profile '{profile.Name}' excludes realm kind '{kind}', which RealmKinds does not declare.");
                }

                if (profile.Variants.ContainsKey(kind))
                {
                    throw new InvalidOperationException($"Profile '{profile.Name}' both declares a variant for realm kind '{kind}' and excludes it.");
                }
            }

            RefuseUnbuiltObservers(profile.Name, profile);

            // Tiers (09 § 5): one entity observer, and at most one Aggregate beside it.
            var entityObservers = 0;
            var aggregates = 0;
            foreach (var observer in profile.Observers)
            {
                entityObservers += observer.Kind is ObserverKind.World or ObserverKind.Sphere or ObserverKind.ClientRegion ? 1 : 0;
                aggregates += observer.Kind == ObserverKind.Aggregate ? 1 : 0;
            }

            if (entityObservers > 1 || aggregates > 1)
            {
                throw new NotSupportedException(
                    $"Profile '{profile.Name}' declares {entityObservers} entity observers and {aggregates} aggregates. A profile is served through exactly " +
                    "one World, Sphere or ClientRegion observer, with at most one Aggregate beside it.");
            }

            foreach (var observer in profile.Observers)
            {
                if (observer.Kind == ObserverKind.Aggregate && observer.AggregateRadiusM > 0
                    && !profile.Observers.Any(o => o.Kind == ObserverKind.Sphere))
                {
                    // A World's aggregate covers every tile and a ClientRegion's its hull: a radius would be dropped, silently.
                    throw new NotSupportedException(
                        $"Profile '{profile.Name}' declares an Aggregate radius beside a World or ClientRegion. Only a Sphere's aggregate has a radius; a " +
                        "World's covers every tile and a ClientRegion's its hull.");
                }
            }

            if (aggregates > 0 && entityObservers == 0)
            {
                throw new NotSupportedException(
                    $"Profile '{profile.Name}' declares an Aggregate alone. An aggregate is a tier beside the profile's World, Sphere or ClientRegion " +
                    "observer.");
            }
        }

        RefuseUnbuiltGroups();
    }

    /// <summary>The most group sets a runtime declares: a key change is identified by (netId, set) in 40 bits.</summary>
    internal const int MaxGroupSets = 256;

    /// <summary>
    /// The largest bound <see cref="SubscriptionsOptions.MaxGroupsPerSession"/> may name (2^20): a rail against a mistyped value, not a cost — a session's
    /// group state costs the keys it holds (#1407).
    /// </summary>
    internal const int MaxGroupsPerSessionLimit = 1 << 20;

    /// <summary>
    /// The group refusals that need no schema (14 § 3.8): a set with no selector, an explicit or shared one (step 4.3), a set no member joins, an interest
    /// in a set nobody declared, groups on an observer that is not a Sphere, and a declaration without its per-session bound.
    /// </summary>
    private void RefuseUnbuiltGroups()
    {
        foreach (var set in _groupSets)
        {
            if (set.Selector == GroupSelector.None)
            {
                throw new InvalidOperationException(
                    $"Group set '{set.Name}' declares no selector: Region<T>(...) for keys met by geometry, Explicit(...) for keys asked for, or Shared(key).");
            }

            if (set.Members.Count == 0)
            {
                throw new InvalidOperationException($"Group set '{set.Name}' names no member archetype: declare one with .Member<T>(m => m.Key(...)).");
            }
        }

        var interests = 0;
        foreach (var profile in _profiles)
        {
            interests += CountGroupInterests(profile.Name, profile.Observers);
            foreach (var (kind, variant) in profile.Variants)
            {
                interests += CountGroupInterests(profile.Name, variant.Observers);

                // A session's explicit keys outlive a realm switch (14 § 4); the variant it switches into must name the same explicit sets, or a key it
                // holds would stop filling, and its answer stop being owed, on a switch the client never asked for.
                var based = RequestedSetsOf(profile.Observers);
                var varied = RequestedSetsOf(variant.Observers);
                if (!based.SetEquals(varied))
                {
                    throw new InvalidOperationException(
                        $"Profile '{profile.Name}': its '{kind}' variant names the explicit sets [{string.Join(", ", varied)}], the base "
                        + $"[{string.Join(", ", based)}]. A variant names the same ones: the keys a session holds in them outlive a realm switch.");
                }
            }
        }

        if (_groupSets.Count > 0 && Options.MaxGroupsPerSession > MaxGroupsPerSessionLimit)
        {
            throw new InvalidOperationException(
                $"SubscriptionsOptions.MaxGroupsPerSession = {Options.MaxGroupsPerSession}: at most {MaxGroupsPerSessionLimit} — a rail against a "
                + "mistyped value, not a cost: a session's group state costs the keys it holds.");
        }

        if (_groupSets.Count > 0 && Options.MaxGroupsPerSession <= 0)
        {
            throw new InvalidOperationException(
                $"Group set '{_groupSets[0].Name}' is declared and SubscriptionsOptions.MaxGroupsPerSession is not set. It bounds the keys a session may "
                + "hold of a set — the application's worst case — and there is no default that suits every application.");
        }

        if (interests > 0 && _groupSets.Count == 0)
        {
            throw new InvalidOperationException("A profile names a group set, and none is declared: declare it with subs.Groups(name, ...).");
        }
    }

    // The explicit sets the observers name, ordered for the message.
    private SortedSet<string> RequestedSetsOf(IReadOnlyList<ObserverDeclaration> observers)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var observer in observers)
        {
            foreach (var interest in observer.GroupInterests)
            {
                foreach (var set in _groupSets)
                {
                    if (set.Selector == GroupSelector.Explicit && string.Equals(set.Name, interest.Set, StringComparison.Ordinal))
                    {
                        names.Add(set.Name);
                    }
                }
            }
        }

        return names;
    }

    private int CountGroupInterests(string profile, IReadOnlyList<ObserverDeclaration> observers)
    {
        var count = 0;
        foreach (var observer in observers)
        {
            foreach (var interest in observer.GroupInterests)
            {
                if (observer.Kind != ObserverKind.Sphere)
                {
                    throw new NotSupportedException(
                        $"Profile '{profile}' names group set '{interest.Set}' on a {observer.Kind} observer. Groups are built for Sphere observers: the group "
                        + "gather is the Sphere's, and neither the World's nor the ClientRegion's has one yet.");
                }

                GroupSetDeclaration found = null;
                foreach (var set in _groupSets)
                {
                    found = string.Equals(set.Name, interest.Set, StringComparison.Ordinal) ? set : found;
                }

                if (found == null)
                {
                    throw new InvalidOperationException($"Profile '{profile}' names group set '{interest.Set}', which is not declared.");
                }

                if (found.Selector == GroupSelector.Region && !interest.HasReach)
                {
                    throw new InvalidOperationException(
                        $"Profile '{profile}' names region set '{interest.Set}' with no reach: Groups(set, reachM) says how far from its extent a region is met.");
                }

                if (found.Selector != GroupSelector.Region && interest.HasReach)
                {
                    throw new InvalidOperationException(
                        $"Profile '{profile}' names {found.Selector} set '{interest.Set}' with a reach. Its keys are not met by geometry: name it with Groups(set).");
                }

                count++;
            }
        }

        return count;
    }

    private void ThrowIfFrozen()
    {
        if (IsFrozen)
        {
            throw new InvalidOperationException(
                "The subscriptions registry was compiled when the runtime started and cannot be changed. Every projection, profile, command, event and " +
                "metric has to be declared before TyphonRuntime.Start(), because the catalog clients negotiate against is built from them exactly once.");
        }
    }
}

/// <summary>
/// Session kinds, admission and the tick-visible session lifecycle.
/// </summary>
/// <remarks>
/// <b>A kind is a name the engine never interprets.</b> It arrives in <c>HELLO</c>, is checked against this list before anything else runs, and is handed to
/// the application's admission hook. Declaring the set is what lets an unknown kind be refused before a single application delegate is called.
/// </remarks>
[PublicAPI]
public sealed partial class SubscriptionsSessions
{
    private readonly List<string> _kinds = [];

    internal SubscriptionsSessions()
    {
    }

    /// <summary>Whether the runtime has started and this surface is closed to further declaration.</summary>
    public bool IsFrozen { get; private set; }

    /// <summary>The declared session kinds, in declaration order. They are exported in the catalog.</summary>
    public IReadOnlyList<string> DeclaredKinds => _kinds;

    /// <summary>
    /// Declares the session kinds clients may present.
    /// </summary>
    /// <param name="kinds">The kind names.</param>
    /// <returns>This surface.</returns>
    public SubscriptionsSessions Kinds(params string[] kinds)
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(kinds);
        foreach (var kind in kinds)
        {
            if (string.IsNullOrWhiteSpace(kind))
            {
                throw new ArgumentException("A session kind needs a name.", nameof(kinds));
            }

            if (_kinds.Contains(kind))
            {
                throw new InvalidOperationException($"Session kind '{kind}' is already declared.");
            }

            _kinds.Add(kind);
        }

        return this;
    }

    internal void Freeze() => IsFrozen = true;

    internal void ThrowIfFrozen()
    {
        if (IsFrozen)
        {
            throw new InvalidOperationException("Session declarations are compiled when the runtime starts; declare them before TyphonRuntime.Start().");
        }
    }
}

/// <summary>
/// An application metric and where its value comes from.
/// </summary>
[PublicAPI]
public sealed class MetricDeclaration
{
    internal MetricDeclaration(string name, string unit, Codec codec, MetricKind kind, string[] labels, Func<double> source, int index)
    {
        Name = name;
        Unit = unit;
        Codec = codec;
        Kind = kind;
        Labels = labels == null ? [] : (string[])labels.Clone();
        Source = source;
        Index = index;
    }

    /// <summary>The metric's name.</summary>
    public string Name { get; }

    /// <summary>Its unit.</summary>
    public string Unit { get; }

    /// <summary>How the value travels.</summary>
    public Codec Codec { get; }

    /// <summary>Gauge or counter.</summary>
    public MetricKind Kind { get; }

    /// <summary>The labels, empty when the metric contributes one value.</summary>
    public IReadOnlyList<string> Labels { get; }

    /// <summary>The order this metric was declared in. Not the wire index, which starts above the engine's reserved range.</summary>
    public int Index { get; }

    /// <summary>A labelled metric's reader, which fills one value per label; <see langword="null"/> for the other shapes.</summary>
    public MetricValuesSource ValuesSource { get; internal init; }

    /// <summary>A per-session metric's reader; <see langword="null"/> for a server-scope one.</summary>
    public Func<SessionId, double> SessionSource { get; internal init; }

    /// <summary>Whether the metric has a value per session rather than one for the server.</summary>
    public bool PerSession => SessionSource != null;

    /// <summary>Reads the current value.</summary>
    internal Func<double> Source { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{Name} ({Unit}, {Kind})";
}

/// <summary>
/// Turns a selector into a field name and a declaration into a <see cref="ProjectedField"/>, with the refusals that depend on one declaration alone.
/// </summary>
internal static class SubscriptionsNames
{
    internal static string SelectorField<TSource, TField>(Expression<Func<TSource, TField>> selector, string verb)
    {
        ArgumentNullException.ThrowIfNull(selector);
        try
        {
            return ExpressionParser.ExtractFieldName(selector);
        }
        catch (NotSupportedException inner)
        {
            throw new ArgumentException(
                $"{verb} takes one field of '{typeof(TSource).Name}', written as a single member access such as c => c.Mode. " +
                "A computed expression cannot be resolved to a storage offset, which is what makes the projection free per entity.",
                nameof(selector), inner);
        }
    }

    internal static int ComponentTypeId<TComponent>(Comp<TComponent> component) where TComponent : unmanaged => component._componentTypeId;

    internal static ProjectedField BuildField<TComponent, TField>(Comp<TComponent> component, Expression<Func<TComponent, TField>> selector, Codec codec,
        string name, string group, bool onEnter, bool owner, bool ratio = false)
        where TComponent : unmanaged
    {
        var sourceField = SelectorField(selector, onEnter ? "OnEnter" : "Field");
        var wireName = string.IsNullOrWhiteSpace(name) ? sourceField : name;
        RefuseReservedName(wireName, "A field");

        if (!codec.IsDeclared)
        {
            throw new ArgumentException($"Field '{wireName}' needs a codec.", nameof(codec));
        }

        // A Fraction encodes the RATIO of two fields, a double, never the field itself: the table judges what is encoded, so it is not asked here.
        string shape = null;
        if (!ratio)
        {
            var stored = StoredType(selector);
            var where = $"Field '{wireName}' of '{typeof(TComponent).Name}'";
            codec = CodecPairing.Resolve(stored, codec, where, out shape);
            CodecPairing.Classify(stored, codec.Catalog, codec.Saturating, where);
        }
        else if (FieldShape.Of(StoredType(selector)) is { } fractionShape)
        {
            throw new ArgumentException($"Field '{wireName}' is a Fraction over a {fractionShape.Type.Name}, a {fractionShape.Name}: a ratio divides two " +
                                        "scalars, and a shape has no single value to divide.", nameof(selector));
        }

        return new ProjectedField
        {
            Name = wireName,
            ComponentName = typeof(TComponent).Name,
            ComponentTypeId = component._componentTypeId,
            SourceFieldName = sourceField,
            Group = onEnter ? null : ResolveGroup(group, owner),
            OnEnter = onEnter,
            Owner = owner,
            Codec = codec,
            Shape = shape,
        };
    }

    /// <summary>
    /// The type of the field a selector names, as stored — not the selector's own type. <c>ExpressionParser</c> sees through a cast, so
    /// <c>x =&gt; (byte)x.Count</c> names an <c>int</c> field, and judging the <c>byte</c> would let a narrowing past the pairing table.
    /// </summary>
    private static Type StoredType<TSource, TField>(Expression<Func<TSource, TField>> selector) =>
        ExpressionParser.ExtractMember(selector) is FieldInfo field ? field.FieldType : typeof(TField);

    internal static ProjectedField BuildMessageField<TMessage, TField>(Expression<Func<TMessage, TField>> selector, Codec codec, string name, string owner)
    {
        var sourceField = SelectorField(selector, "Field");
        var wireName = string.IsNullOrWhiteSpace(name) ? sourceField : name;
        RefuseReservedName(wireName, "A field");

        if (!codec.IsDeclared)
        {
            throw new ArgumentException($"Field '{wireName}' of '{owner}' needs a codec.", nameof(codec));
        }

        var stored = StoredType(selector);
        codec = CodecPairing.Resolve(stored, codec, $"Field '{wireName}' of '{owner}'", out var shape);
        CodecPairing.Classify(stored, codec.Catalog, codec.Saturating, $"Field '{wireName}' of '{owner}'", message: true);

        return new ProjectedField
        {
            Name = wireName,
            ComponentName = typeof(TMessage).Name,
            SourceFieldName = sourceField,
            Codec = codec,
            Shape = shape,
        };
    }

    internal static void RefuseBuiltInCommandName(string name)
    {
        if (BuiltInCommands.ReservedIdx(name) >= 0)
        {
            throw new InvalidOperationException(
                $"'{name}' is a built-in command the engine interprets itself, at reserved index {BuiltInCommands.ReservedIdx(name)}. " +
                "An application command taking that name would be decoded as the built-in by every client; choose another name.");
        }
    }

    internal static void RefuseReservedName(string name, string what)
    {
        if (name.StartsWith(ProtocolConstants.BuiltInMetricPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{what} named '{name}' uses the reserved '{ProtocolConstants.BuiltInMetricPrefix}' prefix, which belongs to the engine's own declarations.");
        }

        if (BuiltInCommands.ReservedIdx(name) >= 0 || BuiltInEvents.ReservedIdx(name) >= 0)
        {
            throw new InvalidOperationException($"{what} named '{name}' collides with a built-in the engine declares itself.");
        }
    }

    private static string ResolveGroup(string group, bool owner)
    {
        if (!string.IsNullOrWhiteSpace(group))
        {
            return group;
        }

        return owner ? ArchetypeProjection.DefaultOwnerGroup : ArchetypeProjection.DefaultGroup;
    }

}
