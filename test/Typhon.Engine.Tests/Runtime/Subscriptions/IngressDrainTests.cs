using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Typhon.Engine.Internals;
using Typhon.Engine.Tests.Runtime;
using Typhon.Protocol;

namespace Typhon.Engine.Tests;

/// <summary>A coalesced command: where the client wants to go. Only the newest of these can matter.</summary>
/// <remarks>
/// The fields are written by the DECODER, through offsets it measured at <c>Start</c>, so nothing in this assembly ever assigns them — which is what CS0649
/// is for, and why it is suppressed here rather than worked around with a constructor the wire would never use.
/// </remarks>
#pragma warning disable CS0649
struct MoveIntent
{
    public float X;
    public float Z;
    public ushort Speed;
}

// Code lives at byte 2 in memory and byte 4 when marshalled. Both layouts are eight bytes, so a size check alone misses the shift (#1785).
[StructLayout(LayoutKind.Sequential, Size = 8)]
struct ShiftedCommand
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Flag
    {
        public bool Value;
    }

    private Flag _flag;
    public ushort Code;
}

[StructLayout(LayoutKind.Sequential)]
struct PrivateCharCommand
{
    private char _letter;
    public byte Code;
}

/// <summary>A queued command: what the client wants to hit. Every one of these matters, in the order it was sent.</summary>
struct FireAt
{
    public uint Target;
    public uint Shot;
}

/// <summary>A command carrying text beside a number: what a client says, and to which channel.</summary>
struct SayText
{
    public Utf8Text256 Text;
    public byte Channel;
}

/// <summary>
/// A command of the exact wire's types (W32, W33), declared with no field at all: each defaults to its exact codec — u64, i64, f64, f32 × 3.
/// </summary>
struct Transfer64
{
    public ulong Amount;
    public long Delta;
    public double Ratio;
    public Typhon.Schema.Definition.Point3F Where;
}

/// <summary>A command that declares a str on a field that cannot hold one. Only ever passed to a binder that must refuse it.</summary>
struct SayWrongType
{
    public uint Text;
}

/// <summary>A command naming someone beside what it says to them: a /tell. Two 256-byte texts would be past the command ceiling; the name is 64.</summary>
struct TellText
{
    public Utf8Text64 To;
    public Utf8Text256 Text;
}

/// <summary>A command whose str cap and whose field's capacity disagree. Only ever passed to a binder that must refuse it.</summary>
struct SayWrongCapacity
{
    public Utf8Text256 Text;
}

/// <summary>A queued command declared stale while the engine is held: refused with a PAUSED ACK then, delivered otherwise.</summary>
struct HeldOrder
{
    public uint Order;
}

/// <summary>A control command handled off-tick: what a client sends to resume a held engine.</summary>
struct ResumeWorld
{
    public uint Reason;
}
#pragma warning restore CS0649

/// <summary>
/// P1-05 — the Engine-Pre drain: a transport thread's <c>COMMANDS</c> message reaches an application system inside one tick, once, in per-session order.
/// </summary>
/// <remarks>
/// <para>
/// <b>The harness drives the real ingress path single-threaded, without a scheduler</b>, and that is deliberate rather than a shortcut. The properties under
/// test — exactly one tick, per-session order, coalescing, overflow, allocation — are all statements about what the drain does with what it was given, and
/// running them against the tick loop would replace a decision the test makes with one the scheduler makes. The wiring itself (that Engine-Pre really carries
/// this system and really dispatches it) is asserted separately, against a live runtime, by <see cref="TheEnginePreDrainRunsInALiveRuntime"/> — because
/// "a system that silently never runs" is exactly the failure a harness cannot see.
/// </para>
/// <para>
/// <b>Messages are encoded with <c>Typhon.Protocol</c>'s own writer</b>, never spelled out as bytes here. A test that writes its own wire format is green in
/// the same build as a red encoder.
/// </para>
/// </remarks>
[TestFixture]
[NonParallelizable]
class IngressDrainTests : TestBase<IngressDrainTests>
{
    // ── the harness ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The ingress path, assembled exactly as <c>SubscriptionsRuntime</c> assembles it, with the tick under the test's control.</summary>
    private sealed class Harness : IDisposable
    {
        private long _tick;

        public Harness(int maxSessions = 256, int ringBytes = 4096, Action<SubscriptionsRegistry> declare = null)
        {
            Registry = new ResourceRegistry(new ResourceRegistryOptions { Name = "IngressDrainTests" });
            Allocator = new MemoryAllocator(Registry, new MemoryAllocatorOptions { Name = "IngressDrainAllocator" });

            var options = new SubscriptionsOptions
            {
                IngressBytesPerSecond = TestIngress.Budget,
                MaxSessions = maxSessions,
                IngressRingBytes = ringBytes,
                IngressPoolBudgetBytes = 8L * 1024 * 1024,
            };

            Subs = new SubscriptionsRegistry(options);
            Subs.Sessions.Kinds("player");
            Subs.Sessions.Admit = static (in AdmissionRequest _) => Admission.Accept(SessionRole.Player);
            Subs.Command<MoveIntent>(c => c
                .Coalesce(CommandCoalesce.LatestPerSession)
                .Rate(10_000, 20_000)
                .Field(m => m.X, Codec.Quant(-8192, 8192, 24))
                .Field(m => m.Z, Codec.Quant(-8192, 8192, 24))
                .Field(m => m.Speed, Codec.U16));
            Subs.Command<FireAt>(c => c
                .Rate(10_000, 20_000)
                .Field(f => f.Target, Codec.EntityRef)
                .Field(f => f.Shot, Codec.VarUInt));
            Subs.Command<SayText>(c => c
                .Rate(10_000, 20_000)
                .Field(t => t.Text, Codec.Str(Utf8Text256.Capacity))
                .Field(t => t.Channel, Codec.U8));
            Subs.Command<TellText>(c => c
                .Rate(10_000, 20_000)
                .Field(t => t.To, Codec.Str(32))
                .Field(t => t.Text, Codec.Str(Utf8Text256.Capacity)));
            Subs.Command<Transfer64>(c => c.Rate(10_000, 20_000));
            Subs.Command<HeldOrder>(c => c.Rate(10_000, 20_000).WhileHeld(CommandWhileHeld.Reject));
            declare?.Invoke(Subs);
            Subs.Freeze();

            var export = CatalogBuilder.Build(Subs, [], CatalogBuilder.DefaultAppName, appRevision: 0, tickPeriodUs: 10_000, systemNames: []);
            Plan = CatalogPlan.Compile(export.Canonical);

            SessionTable = new SessionTable("Sessions", Registry.Runtime, Allocator, options, Subs.Sessions.SessionEvents);
            CommandTypes = CommandRegistry.Build(Subs, Plan);
            Pool = new IngressRingPool("IngressRings", Registry.Runtime, Allocator, options);
            Ingress = new SubscriptionsIngress(SessionTable, Subs, CommandTypes, new CommandTypeBuffers(CommandTypes, maxSessions), Pool, maxSessions);
            Api = new SubscriptionsCommands(Ingress);
        }

        public ResourceRegistry Registry { get; }

        public MemoryAllocator Allocator { get; }

        public SubscriptionsRegistry Subs { get; }

        public CatalogPlan Plan { get; }

        public SessionTable SessionTable { get; }

        public CommandRegistry CommandTypes { get; }

        public IngressRingPool Pool { get; }

        public SubscriptionsIngress Ingress { get; }

        public SubscriptionsCommands Api { get; }

        public SubscriptionsContext Context { get; } = new();

        /// <summary>Runs after the tick's prologue and before its drain chunks: where a test stages the shared ACK log's state.</summary>
        public Action BeforeDrain { get; set; }

        /// <summary>Admits a session, as a completed handshake would.</summary>
        public SessionId Admit()
        {
            var request = new AdmissionRequest("player", null, 0, ReadOnlySpan<byte>.Empty, null, null, null, "harness");
            Assert.That(SessionTable.TryAdmit(Subs.Sessions, request, out var session, out _, out _), Is.True, "the harness could not admit a session");
            return session;
        }

        /// <summary>Runs one tick's ingress: the prologue, then every drain chunk, exactly as the Engine-Pre system dispatches them.</summary>
        /// <param name="workers">The worker pool's width, which bounds the chunk count.</param>
        /// <returns>How many chunks the drain dispatched.</returns>
        public int Tick(int workers = 1)
        {
            Context.Reset(++_tick, workers);
            var chunks = Ingress.BeginTick(Context);
            BeforeDrain?.Invoke();
            for (var chunk = 0; chunk < chunks; chunk++)
            {
                Ingress.DrainChunk(chunk, chunks);
            }

            // An `if` rather than `Assert.That`: a constraint object and an interpolated message are built on every call, and the allocation test measures
            // this method. The guard is the same guard; it just stops charging the measurement for it.
            if (Ingress.DrainFaults != 0)
            {
                Assert.Fail($"the drain threw: {Ingress.LastDrainFault}");
            }

            return chunks;
        }

        public void Dispose()
        {
            Ingress.Dispose();
            Pool.Dispose();
            SessionTable.Dispose();
            Allocator.Dispose();
            Registry.Dispose();
        }
    }

    /// <summary>Encodes a <c>COMMANDS</c> message through the protocol's own writer.</summary>
    private static byte[] Encode(CatalogPlan plan, uint clientTick, params (string Name, ushort Seq, RecordValues Values)[] commands)
    {
        var list = new List<(MessagePlan, ushort, RecordValues)>(commands.Length);
        foreach (var (name, seq, values) in commands)
        {
            list.Add((plan.CommandByName(name), seq, values));
        }

        var buffer = new byte[8192];
        var writer = new WireWriter(buffer);
        CommandsMessage.Write(ref writer, clientTick, list);
        return writer.Written.ToArray();
    }

    private static RecordValues Fire(uint target, uint shot) => new()
    {
        ["Target"] = FieldValue.Of(target),
        ["Shot"] = FieldValue.Of(shot),
    };

    private static RecordValues Say(string text, int channel) => new()
    {
        ["Text"] = FieldValue.Of(text),
        ["Channel"] = FieldValue.Of(channel),
    };

    private static RecordValues Move(double x, double z, int speed) => new()
    {
        ["X"] = FieldValue.Of(x),
        ["Z"] = FieldValue.Of(z),
        ["Speed"] = FieldValue.Of(speed),
    };

    // ── SUB-38 ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// #1508 — a transport thread inside <see cref="SubscriptionsIngress.OnCommands"/> is framing into its session's ring, and the teardown that frees the
    /// ring pool's slabs waits for it to leave.
    /// </summary>
    /// <remarks>
    /// The teardown is <c>SubscriptionsRuntime.Dispose</c>'s order: the ingress, then the pool. Without the ingress's transport-call gate the pool freed the
    /// slab while the thread below still held the ring, and its write landed in freed memory. The parked thread is a background thread that is released
    /// only on the passing path, so a regression fails here as an assertion and never writes into the freed slab.
    /// </remarks>
    [Test]
    [VerifiesRule("SUB-38")]
    public void ATransportThreadInsideOnCommands_KeepsItsRingAllocatedThroughTheTeardown()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        var message = Encode(harness.Plan, 1, ("FireAt", 1, Fire(target: 7, shot: 1)));
        harness.Ingress.OnCommands(session, message);
        var slabs = PinnedBlocks(harness.Pool);
        Assert.That(slabs, Is.Not.Empty, "the session's first COMMANDS took no ring, so there is no slab to free under it");

        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        harness.Ingress.InsideCommandsForTest = () =>
        {
            inside.Set();
            release.Wait();
        };

        var transport = new Thread(() => harness.Ingress.OnCommands(session, message)) { IsBackground = true, Name = "test transport" };
        transport.Start();
        Assert.That(inside.Wait(TimeSpan.FromSeconds(5)), Is.True, "the transport thread never reached the ring");

        var teardown = new Thread(() =>
        {
            harness.Ingress.Dispose();
            harness.Pool.Dispose();
        }) { IsBackground = true, Name = "test teardown" };
        teardown.Start();

        Assert.Multiple(() =>
        {
            Assert.That(teardown.Join(200), Is.False, "the ingress's disposal did not wait for the transport thread still framing into a ring");
            Assert.That(slabs.Where(b => b.IsDisposed).Select(b => b.Id), Is.Empty, "the ring's slab was freed under the transport thread writing it");
        });

        harness.Ingress.InsideCommandsForTest = null;
        release.Set();
        Assert.That(transport.Join(TimeSpan.FromSeconds(5)), Is.True, "the transport thread never left");
        Assert.That(teardown.Join(TimeSpan.FromSeconds(5)), Is.True, "the teardown never finished once the transport thread left");
        Assert.That(slabs.Where(b => !b.IsDisposed).Select(b => b.Id), Is.Empty, "the teardown must still free the slabs once nobody holds them");
    }

    /// <summary>A system steers sessions through its own slot's view, so no two workers share a segment: the view is all there is to name one
    /// (SUB-39).</summary>
    [Test]
    [VerifiesRule("SUB-39")]
    public void AWorkersViewRecordsIntoItsOwnSegment()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Ingress.Requests.EnsureWorkers(5);

        new SubscriptionsCommands(harness.Ingress, null, 4).Session(session).SetBudget(1);

        Assert.Multiple(() =>
        {
            Assert.That(harness.Ingress.Requests.Segment(4).Count, Is.EqualTo(1), "the dispatcher's slot: past the worker count, and it has a segment");
            Assert.That(harness.Ingress.Requests.Segment(0).Count, Is.Zero, "the off-worker slot");
        });
        harness.Ingress.Requests.Reset();
    }

    private static List<PinnedMemoryBlock> PinnedBlocks(IResource root)
    {
        var blocks = new List<PinnedMemoryBlock>();
        foreach (var child in root.Children)
        {
            if (child is PinnedMemoryBlock block)
            {
                blocks.Add(block);
            }

            blocks.AddRange(PinnedBlocks(child));
        }

        return blocks;
    }

    // ── SUB-08 ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A randomized multi-session load: every command is visible in exactly one tick, and each session's commands keep the order it sent them.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-08")]
    public void EachCommandIsVisibleInExactlyOneTickInSessionOrder()
    {
        using var harness = new Harness();
        const int Sessions = 12;

        var sessions = new SessionId[Sessions];
        for (var i = 0; i < Sessions; i++)
        {
            sessions[i] = harness.Admit();
        }

        harness.Tick();

        var random = new Random(20260917);
        var expected = new Dictionary<uint, List<uint>>();
        var observed = new List<(uint Session, uint Shot)>();
        var nextShot = new uint[Sessions];
        ushort seq = 0;

        for (var round = 0; round < 6; round++)
        {
            // A shuffled send order, so the drain cannot be right by accident of the order sessions were admitted in.
            var order = new int[Sessions];
            for (var i = 0; i < Sessions; i++)
            {
                order[i] = i;
            }

            for (var i = Sessions - 1; i > 0; i--)
            {
                var j = random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }

            foreach (var index in order)
            {
                var count = 1 + random.Next(4);
                var batch = new (string, ushort, RecordValues)[count];
                if (!expected.TryGetValue(sessions[index].Value, out var list))
                {
                    expected[sessions[index].Value] = list = [];
                }

                for (var c = 0; c < count; c++)
                {
                    var shot = nextShot[index]++;
                    list.Add(shot);
                    batch[c] = ("FireAt", seq++, Fire(target: 1000 + shot, shot));
                }

                harness.Ingress.OnCommands(sessions[index], Encode(harness.Plan, (uint)round, batch));
            }

            harness.Tick(workers: 4);
            Collect(harness, observed);
        }

        // Three more empty ticks: a command delivered twice would show up here, and one delivered zero times would leave the expectation short.
        for (var i = 0; i < 3; i++)
        {
            harness.Tick(workers: 4);
            Collect(harness, observed);
        }

        AssertExactlyOncePerSessionInOrder(observed, expected);
    }

    /// <summary>
    /// The genuineness proof for <see cref="EachCommandIsVisibleInExactlyOneTickInSessionOrder"/>: its own assertion must reject a duplicate and a swap.
    /// </summary>
    [Test]
    [RuleMutant("SUB-08")]
    public void ADuplicatedOrReorderedDeliveryIsDetected()
    {
        var expected = new Dictionary<uint, List<uint>> { [7] = [0, 1, 2], [9] = [0, 1] };

        Assert.DoesNotThrow(
            () => AssertExactlyOncePerSessionInOrder([(7, 0), (9, 0), (7, 1), (9, 1), (7, 2)], expected),
            "a correct observation log must pass the verifier's own assertion, or the mutants below prove nothing");

        Assert.Throws<AssertionException>(
            () => AssertExactlyOncePerSessionInOrder([(7, 0), (9, 0), (7, 1), (7, 1), (9, 1), (7, 2)], expected),
            "a command delivered twice was not detected");

        Assert.Throws<AssertionException>(
            () => AssertExactlyOncePerSessionInOrder([(7, 1), (9, 0), (7, 0), (9, 1), (7, 2)], expected),
            "a session's commands delivered out of order were not detected");

        Assert.Throws<AssertionException>(
            () => AssertExactlyOncePerSessionInOrder([(7, 0), (9, 0), (9, 1), (7, 2)], expected),
            "a command delivered zero times was not detected");
    }

    /// <summary>Appends this tick's <c>FireAt</c> commands to the observation log, in batch order.</summary>
    private static void Collect(Harness harness, List<(uint Session, uint Shot)> observed)
    {
        foreach (ref readonly var command in harness.Api.Commands<FireAt>())
        {
            observed.Add((command.Session.Value, command.Value.Shot));
        }
    }

    /// <summary>Requires every expected command to appear exactly once, and each session's to appear in the order it sent them.</summary>
    private static void AssertExactlyOncePerSessionInOrder(List<(uint Session, uint Shot)> observed, Dictionary<uint, List<uint>> expected)
    {
        var bySession = new Dictionary<uint, List<uint>>();
        foreach (var (session, shot) in observed)
        {
            if (!bySession.TryGetValue(session, out var list))
            {
                bySession[session] = list = [];
            }

            list.Add(shot);
        }

        Assert.That(bySession.Count, Is.EqualTo(expected.Count), "a session's commands went missing entirely, or arrived under another identity");
        foreach (var (session, wanted) in expected)
        {
            Assert.That(bySession.TryGetValue(session, out var got), Is.True, $"session {session} received none of its {wanted.Count} commands");
            Assert.That(got, Is.EqualTo(wanted),
                $"session {session}: expected exactly [{string.Join(", ", wanted)}] in that order, got [{string.Join(", ", got)}]");
        }
    }

    /// <summary>A coalesced type delivers one record per session per tick, and it is the newest that session sent.</summary>
    [Test]
    public void ACoalescedTypeDeliversOnlyTheNewestPerSession()
    {
        using var harness = new Harness();
        var a = harness.Admit();
        var b = harness.Admit();
        harness.Tick();

        harness.Ingress.OnCommands(a, Encode(harness.Plan, 1,
            ("MoveIntent", 1, Move(-10, -10, 1)),
            ("MoveIntent", 2, Move(20, 20, 2)),
            ("MoveIntent", 3, Move(33, 44, 3))));
        harness.Ingress.OnCommands(b, Encode(harness.Plan, 1, ("MoveIntent", 4, Move(-1, -2, 9))));

        harness.Tick();

        var batch = harness.Api.Commands<MoveIntent>();
        Assert.That(batch.Count, Is.EqualTo(2), "a coalesced type carries one record per session, not one per arrival");

        Assert.Multiple(() =>
        {
            Assert.That(batch.TryGetLatest(a, out var latestA), Is.True);
            Assert.That(latestA.Seq, Is.EqualTo(3), "the newest arrival is the one that survives");
            Assert.That(latestA.Value.Speed, Is.EqualTo(3));
            Assert.That(latestA.Value.X, Is.EqualTo(33f).Within(0.01f));

            Assert.That(batch.TryGetLatest(b, out var latestB), Is.True);
            Assert.That(latestB.Seq, Is.EqualTo(4));
            Assert.That(latestB.Value.Speed, Is.EqualTo(9));

            Assert.That(harness.Api.TryGetLastSeq(a, out var lastSeqA), Is.True);
            Assert.That(lastSeqA, Is.EqualTo(3), "lastSeq is the highest drained, coalesced-away arrivals included");
        });

        // And it is gone the next tick: a command is visible for exactly its own.
        harness.Tick();
        Assert.That(harness.Api.Commands<MoveIntent>().Count, Is.Zero, "a coalesced record must not survive into the following tick");
        Assert.That(harness.Api.Commands<MoveIntent>().TryGetLatest(a, out _), Is.False);
    }

    /// <summary>A queued type keeps every arrival, and <c>ForSession</c> hands back exactly that session's run.</summary>
    [Test]
    public void ForSessionNarrowsToOneSessionsCommandsInOrder()
    {
        using var harness = new Harness();
        var a = harness.Admit();
        var b = harness.Admit();
        harness.Tick();

        harness.Ingress.OnCommands(a, Encode(harness.Plan, 1, ("FireAt", 1, Fire(10, 0)), ("FireAt", 2, Fire(11, 1))));
        harness.Ingress.OnCommands(b, Encode(harness.Plan, 1, ("FireAt", 3, Fire(20, 100))));
        harness.Ingress.OnCommands(a, Encode(harness.Plan, 2, ("FireAt", 4, Fire(12, 2))));
        harness.Tick();

        var shotsOfA = new List<uint>();
        foreach (ref readonly var command in harness.Api.Commands<FireAt>().ForSession(a))
        {
            Assert.That(command.Session, Is.EqualTo(a), "ForSession must not hand back another session's commands");
            shotsOfA.Add(command.Value.Shot);
        }

        var shotsOfB = new List<uint>();
        foreach (ref readonly var command in harness.Api.Commands<FireAt>().ForSession(b))
        {
            shotsOfB.Add(command.Value.Shot);
        }

        Assert.Multiple(() =>
        {
            Assert.That(shotsOfA, Is.EqualTo(new List<uint> { 0, 1, 2 }), "a session's commands keep the order it sent them, across messages");
            Assert.That(shotsOfB, Is.EqualTo(new List<uint> { 100 }));
            Assert.That(harness.Api.Commands<FireAt>().Count, Is.EqualTo(4));
        });
    }

    /// <summary>
    /// <c>TryGetLatest</c> does not read the batch: its cost is the same for a session in a hundred-command tick and in a ten-thousand-command one.
    /// </summary>
    /// <remarks>
    /// The structure is what makes it O(1) — an index by session slot, stamped with the tick — and the measurement is the falsifiable part of that claim. The
    /// bound is deliberately loose: a linear lookup over a batch a hundred times larger would be a hundred times slower, so anything under an order of
    /// magnitude cannot be a scan.
    /// </remarks>
    [Test]
    public void TryGetLatestDoesNotScaleWithTheBatchSize()
    {
        const int Iterations = 20_000;

        var smallNs = MeasureTryGetLatest(sessions: 4, perSession: 25, Iterations);
        var largeNs = MeasureTryGetLatest(sessions: 100, perSession: 100, Iterations);

        Assert.That(largeNs, Is.LessThan(Math.Max(smallNs, 1) * 10),
            $"TryGetLatest cost {smallNs} ns over a 100-command tick and {largeNs} ns over a 10 000-command one; that is a scan, not an index");
    }

    private static double MeasureTryGetLatest(int sessions, int perSession, int iterations)
    {
        using var harness = new Harness(maxSessions: 512, ringBytes: 64 * 1024);
        var ids = new SessionId[sessions];
        for (var i = 0; i < sessions; i++)
        {
            ids[i] = harness.Admit();
        }

        harness.Tick();

        for (var i = 0; i < sessions; i++)
        {
            for (var c = 0; c < perSession; c++)
            {
                harness.Ingress.OnCommands(ids[i], Encode(harness.Plan, 1, ("MoveIntent", (ushort)c, Move(c, c, c))));
            }
        }

        harness.Tick();

        var batch = harness.Api.Commands<MoveIntent>();
        var last = ids[sessions - 1];

        // Warm up, so the measurement is of the lookup rather than of the tier-0 code that runs once.
        for (var i = 0; i < 1000; i++)
        {
            batch.TryGetLatest(last, out _);
        }

        var watch = Stopwatch.StartNew();
        var hits = 0;
        for (var i = 0; i < iterations; i++)
        {
            if (batch.TryGetLatest(last, out _))
            {
                hits++;
            }
        }

        watch.Stop();
        Assert.That(hits, Is.EqualTo(iterations), "the lookup has to succeed, or the measurement is of a miss");
        return watch.Elapsed.TotalNanoseconds / iterations;
    }

    /// <summary>A ring with no room drops, counts, and neither blocks the producer nor throws; the tick after, the path is working again.</summary>
    [Test]
    public void AFullRingDropsAndCountsWithoutBlockingOrThrowing()
    {
        using var harness = new Harness(ringBytes: 256);
        var session = harness.Admit();
        harness.Tick();

        // Far more than a 256-byte ring can hold, with no tick in between to drain it.
        var watch = Stopwatch.StartNew();
        Assert.DoesNotThrow(() =>
        {
            for (var i = 0; i < 400; i++)
            {
                harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", (ushort)i, Fire(1, (uint)i))));
            }
        }, "a full ring must never throw at the producer — it is a network thread");
        watch.Stop();

        var row = harness.Ingress.RowOf(session);
        Assert.That(row, Is.Not.Null);

        Assert.Multiple(() =>
        {
            Assert.That(row.DroppedCommands, Is.GreaterThan(0), "a ring far past its capacity has to have dropped something");
            Assert.That(row.Ring.DroppedRecords, Is.EqualTo(1), "the ring refused one; every later command joined the RATE_LIMITED run unwritten (sticky)");
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)), "the producer waited on the tick, which is the one thing it must never do");
        });

        harness.Tick();
        var delivered = harness.Api.Commands<FireAt>().Count;
        Assert.That(delivered, Is.GreaterThan(0), "what fitted still has to arrive");
        Assert.That(delivered + row.DroppedCommands, Is.EqualTo(400), "every command either arrived or was counted as dropped — none vanished silently");

        // And the session is still usable: a drop is backpressure, not a broken connection.
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 2, ("FireAt", 999, Fire(7, 7))));
        harness.Tick();
        Assert.That(harness.Api.Commands<FireAt>().Count, Is.EqualTo(1));
    }

    // ── D7: ingress while the engine is held (design/Runtime/17 § 6.4) ─────────────────────────────────────────────────────────────────────────────────

    private static RecordValues Order(uint order) => new() { ["Order"] = FieldValue.Of(order) };

    /// <summary>This tick's acknowledgements for one session, in log order.</summary>
    private static List<(ushort Seq, byte Reason)> AcksOf(Harness harness, SessionId session)
    {
        var acks = new List<(ushort, byte)>();
        foreach (var ack in harness.Ingress.Buffers.Acks.AsSpan())
        {
            if (ack.Session == session.Value)
            {
                acks.Add((ack.Seq, ack.Reason));
            }
        }

        return acks;
    }

    /// <summary>
    /// AC 2.5, latest-wins half: 1 000 commands of a latest-wins type arrive with no tick to drain them — a held engine — and the first tick after applies
    /// exactly the newest, settles every seq, and drops nothing. Red before D7: the ring kept the OLDEST two hundred and the resume applied the 200th.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-08")]
    public void AHeldEngineAppliesOnlyTheNewestLatestWinsCommandOnResume()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        for (var i = 0; i < 1000; i++)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("MoveIntent", (ushort)i, Move(i, -i, i % 1000))));
        }

        var row = harness.Ingress.RowOf(session);
        Assert.That(row.Ring.IsEmpty, Is.True, "a latest-wins command must never take room in the ring");

        harness.Tick();

        var batch = harness.Api.Commands<MoveIntent>();
        Assert.Multiple(() =>
        {
            Assert.That(batch.Count, Is.EqualTo(1), "one record per session, whatever the hold's length");
            Assert.That(batch.TryGetLatest(session, out var latest), Is.True);
            Assert.That(latest.Seq, Is.EqualTo(999), "the newest arrival is the one applied, not the oldest the ring could hold");
            Assert.That(latest.Value.X, Is.EqualTo(999f).Within(0.01f));
            Assert.That(latest.Value.Z, Is.EqualTo(-999f).Within(0.01f));
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq), Is.True);
            Assert.That(lastSeq, Is.EqualTo(999), "every replaced seq is settled with the newest");
            Assert.That(row.DroppedCommands, Is.Zero, "nothing overflowed: 999 were coalesced away at write, none dropped");
            Assert.That(AcksOf(harness, session), Is.Empty, "a coalesced command is not a refusal");
        });

        harness.Tick();
        Assert.That(harness.Api.Commands<MoveIntent>().Count, Is.Zero, "the slot is taken once: it must not deliver the same command again");
    }

    /// <summary>
    /// AC 2.5, queued half: 1 000 queued commands overflow a held session's ring; the first drain answers the overflow as one RATE_LIMITED run —
    /// (first dropped, RATE_LIMITED) + (last, RATE_LIMITED_THROUGH), outside the share — and nothing settles silently. Red before D7: the overflow went
    /// unanswered; red before item 3: past the 8-entry side store it settled through lastSeq alone.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AnOverflowingRingIsAcknowledgedAsOneRateLimitedRun()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        const int Sent = 1000;
        for (var i = 0; i < Sent; i++)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", (ushort)i, Fire(1, (uint)i))));
        }

        var row = harness.Ingress.RowOf(session);
        harness.Tick();

        var delivered = harness.Api.Commands<FireAt>().Count;
        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session),
                Is.EqualTo(new[] { ((ushort)delivered, AckReasons.RateLimited), ((ushort)(Sent - 1), AckReasons.RateLimitedThrough) }),
                "one run from the first command the ring refused to the last");
            Assert.That(delivered + row.DroppedCommands, Is.EqualTo(Sent), "every command was delivered or joined the run");
            Assert.That((row.UnstoredAcks, row.RefusalAcksCapped), Is.EqualTo((0L, 0L)), "nothing settled silently");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(Sent - 1));
        });

        harness.Tick();
        Assert.That(AcksOf(harness, session), Is.Empty, "an overflow is answered once");
    }

    /// <summary>
    /// An ACK is a ring record, so a refusal decided while the ring is full would have nowhere to go: it travels in the side store, its reason is kept, and
    /// it is counted as an overflowed refusal — never as a dropped command, which it is not.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void ARefusalTheFullRingCannotCarryIsStillAcknowledged()
    {
        using var harness = new Harness(ringBytes: 256, declare: subs => subs.Command<ResumeWorld>(c => c.Roles(SessionRole.Spectator)));
        var session = harness.Admit();
        harness.Tick();

        ushort seq = 0;
        while (harness.Ingress.RowOf(session) is not { DroppedCommands: > 0 } && seq < 1000)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", seq, Fire(1, seq))));
            seq++;
        }

        var overflowed = (ushort)(seq - 1);
        var row = harness.Ingress.RowOf(session);

        // A player sending a spectators-only command: refused FORBIDDEN on the transport, its ACK framed into the full ring.
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("ResumeWorld", seq, new RecordValues { ["Reason"] = FieldValue.Of(1) })));

        Assert.Multiple(() =>
        {
            Assert.That(row.DroppedCommands, Is.EqualTo(1), "only the command the ring refused is a drop");
            Assert.That(row.OverflowedRefusals, Is.EqualTo(1), "the refusal whose ACK the ring refused is counted apart");
        });

        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session), Is.EquivalentTo(new[] { (overflowed, AckReasons.RateLimited), (seq, AckReasons.Forbidden) }),
                "the overflowed command and the refusal decided while the ring was full are both answered, each with its own reason");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(seq));
        });
    }

    // ── PAUSED runs: one hold's refusals acknowledged as (first, PAUSED) + (last, PAUSED_THROUGH) (design/Runtime/17 § 6.4, policy C) ─────────────────

    private static void SendOrders(Harness harness, SessionId session, int fromSeq, int count)
    {
        for (var i = 0; i < count; i++)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("HeldOrder", (ushort)(fromSeq + i), Order((uint)(fromSeq + i)))));
        }
    }

    /// <summary>
    /// (1) 1 000 commands declared <see cref="CommandWhileHeld.Reject"/> through one hold: the ring does not move, the side store and the share are not
    /// touched, and the first drain acknowledges them as exactly one (first, PAUSED) + (last, PAUSED_THROUGH) pair, with <c>lastSeq</c> covering the last.
    /// The queued commands sent after them are delivered. Red without the run (per-command ACKs: capped and unstored) or with PAUSED framed into the ring.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AThousandRejectsThroughOneHoldAreAcknowledgedAsOneRun()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();
        // A first command leases the session's ring, so its position can be watched through the hold.
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 0, Fire(1, 0))));
        harness.Tick();

        const int Rejects = 1000;
        var row = harness.Ingress.RowOf(session);
        var ringBefore = row.Ring.ProducerPosition;
        harness.Ingress.Held = true;
        SendOrders(harness, session, 1, Rejects);
        var ringAfter = row.Ring.ProducerPosition;

        for (var i = 1; i <= 50; i++)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", (ushort)(Rejects + i), Fire(1, (uint)i))));
        }

        harness.Ingress.Held = false;
        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(ringAfter, Is.EqualTo(ringBefore), "a PAUSED refusal never takes room in the ring");
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { ((ushort)1, AckReasons.Paused), ((ushort)Rejects, AckReasons.PausedThrough) }),
                "one hold, one run");
            Assert.That(harness.Api.Commands<FireAt>().Count, Is.EqualTo(50), "the queued commands sent after the refusals are all delivered");
            Assert.That(harness.Api.Commands<HeldOrder>().Count, Is.Zero);
            Assert.That((row.RefusalAcksCapped, row.UnstoredAcks, row.DroppedCommands), Is.EqualTo((0L, 0L, 0L)), "neither the share nor the store is used");
            Assert.That(row.RefusedCommands, Is.EqualTo(Rejects));
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(Rejects + 50), "lastSeq covers the run");
        });

        harness.Tick();
        Assert.That(AcksOf(harness, session), Is.Empty, "a run is acknowledged once");
    }

    /// <summary>
    /// (2) Queued and Reject commands interleaved through a hold: the queued ones are applied on resume, and only the run's ends are acknowledged.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void QueuedCommandsInsideARunAreAppliedAndNotAcknowledged()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        harness.Ingress.Held = true;
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1,
            ("HeldOrder", 1, Order(1)), ("FireAt", 2, Fire(1, 2)), ("HeldOrder", 3, Order(3)), ("FireAt", 4, Fire(1, 4)), ("HeldOrder", 5, Order(5))));
        harness.Ingress.Held = false;
        harness.Tick();

        var shots = new List<uint>();
        foreach (ref readonly var c in harness.Api.Commands<FireAt>())
        {
            shots.Add(c.Value.Shot);
        }

        Assert.Multiple(() =>
        {
            Assert.That(shots, Is.EqualTo(new List<uint> { 2, 4 }), "the queued commands inside the run are applied");
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { ((ushort)1, AckReasons.Paused), ((ushort)5, AckReasons.PausedThrough) }),
                "seqs 2 and 4 lie inside the range and are not acknowledged: PAUSED_THROUGH speaks only of WhileHeld(Reject) commands");
        });
    }

    /// <summary>(4) Reject commands framed before the hold are applied, and the run starts after them.</summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void RejectCommandsFramedBeforeTheHoldAreAppliedAndTheRunStartsAfterThem()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        SendOrders(harness, session, 1, 2);
        harness.Ingress.Held = true;
        SendOrders(harness, session, 3, 2);
        harness.Ingress.Held = false;
        harness.Tick();

        var applied = new List<ushort>();
        foreach (ref readonly var c in harness.Api.Commands<HeldOrder>())
        {
            applied.Add(c.Seq);
        }

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(new List<ushort> { 1, 2 }));
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { ((ushort)3, AckReasons.Paused), ((ushort)4, AckReasons.PausedThrough) }));
        });
    }

    /// <summary>
    /// (5) Hold, resume, hold with no drain between: the Reject command applied during the resume closes the first run, so no run spans it; the closed
    /// run moves to the ready queue (review 2), and the second hold starts a run of its own — both acknowledged by the first drain.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void ARunNeverSpansARejectCommandAppliedBetweenTwoHolds()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        harness.Ingress.Held = true;
        SendOrders(harness, session, 1, 2);
        harness.Ingress.Held = false;
        SendOrders(harness, session, 3, 1);
        harness.Ingress.Held = true;
        SendOrders(harness, session, 4, 2);
        harness.Ingress.Held = false;
        harness.Tick();

        var applied = new List<ushort>();
        foreach (ref readonly var c in harness.Api.Commands<HeldOrder>())
        {
            applied.Add(c.Seq);
        }

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(new List<ushort> { 3 }));
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[]
            {
                ((ushort)1, AckReasons.Paused), ((ushort)2, AckReasons.PausedThrough), ((ushort)4, AckReasons.Paused), ((ushort)5, AckReasons.PausedThrough),
            }), "the first run ends before 3, the second hold is a run of its own, oldest first");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(5));
        });
    }

    /// <summary>
    /// (6) A run is outside the share: one drain carries a session's run AND its 8 RATE_LIMITED overflow ACKs, and the session beside it keeps its own full
    /// share.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void ARunAndAFullShareFitOneDrainWithoutTakingANeighboursShare()
    {
        using var harness = new Harness(ringBytes: 256);
        var a = harness.Admit();
        var b = harness.Admit();
        harness.Tick();

        harness.Ingress.Held = true;
        SendOrders(harness, a, 0, 20);
        for (var i = 0; i < 100; i++)
        {
            harness.Ingress.OnCommands(a, Encode(harness.Plan, 1, ("FireAt", (ushort)(100 + i), Fire(1, (uint)i))));
            harness.Ingress.OnCommands(b, Encode(harness.Plan, 1, ("FireAt", (ushort)(100 + i), Fire(1, (uint)i))));
        }

        harness.Ingress.Held = false;
        harness.Tick();

        var acksA = AcksOf(harness, a);
        var acksB = AcksOf(harness, b);
        Assert.Multiple(() =>
        {
            Assert.That(acksA.Where(x => x.Reason is AckReasons.Paused or AckReasons.PausedThrough),
                Is.EqualTo(new[] { ((ushort)0, AckReasons.Paused), ((ushort)19, AckReasons.PausedThrough) }));
            Assert.That(acksA.Where(x => x.Reason is AckReasons.RateLimited or AckReasons.RateLimitedThrough).Select(x => x.Reason),
                Is.EqualTo(new[] { AckReasons.RateLimited, AckReasons.RateLimitedThrough }), "A's overflow is its own run beside the PAUSED one");
            Assert.That(acksB.Select(x => x.Reason), Is.EqualTo(new[] { AckReasons.RateLimited, AckReasons.RateLimitedThrough }), "B's run, untouched");
        });
    }

    /// <summary>
    /// (7) A run waits for the frame whose <c>lastSeq</c> covers it: stamped with the ring position as its last refusal was added, it is taken only once the
    /// ring is drained that far.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void ARunWaitsUntilTheRingIsDrainedPastItsLastRefusal()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 1, Fire(1, 1))));
        var row = harness.Ingress.RowOf(session);
        var position = row.Ring.ProducerPosition;
        harness.Ingress.Held = true;
        SendOrders(harness, session, 2, 3);
        harness.Ingress.Held = false;

        Assert.Multiple(() =>
        {
            Assert.That(row.PausedRun.TryTake(position - 1, out _, out _), Is.False, "the ring record ahead of the run is not drained yet");
            Assert.That(row.PausedRun.TryTake(position, out var first, out var last), Is.True);
            Assert.That((first, last), Is.EqualTo(((ushort)2, (ushort)4)));
        });
    }

    /// <summary>
    /// A run is closed at <see cref="SessionIngress.MaxPausedRunSpan"/> seqs, so its range stays inside RFC 1982's half-space: the closed run moves to the
    /// ready queue and the refusal starts the next run (review 2). Only when the queue is full does a refusal fall back to its own ACK.
    /// </summary>
    [Test]
    public void ARunClosedAtItsMaximumSpanIsQueuedAndTheNextRunStarts()
    {
        var row = new SessionIngress(SessionId.FromValue(1), default, commandTypeCount: 1);
        var end = unchecked((ushort)(65_000 + SessionIngress.MaxPausedRunSpan - 1));
        Assert.Multiple(() =>
        {
            Assert.That(row.ExtendPausedRun(65_000), Is.True);
            Assert.That(row.ExtendPausedRun(end), Is.True, "across the wrap, within the span");
            Assert.That(row.ExtendPausedRun(unchecked((ushort)(end + 1))), Is.True, "the span closes the run, and this refusal starts the next one");
            Assert.That(row.PausedRun.TryPeekReady(long.MaxValue, out var first, out var last), Is.True, "the closed run waits in the ready queue");
            Assert.That((first, last), Is.EqualTo(((ushort)65_000, end)));
        });

        row.PausedRun.TakeReady();
        Assert.That(row.PausedRun.TryTake(long.MaxValue, out var openFirst, out var openLast), Is.True);
        Assert.That((openFirst, openLast), Is.EqualTo((unchecked((ushort)(end + 1)), unchecked((ushort)(end + 1)))));

        // Fill the queue with runs no drain takes: each closed by a framed Reject command.
        for (var i = 0; i < SessionIngress.ReadyRunCapacity; i++)
        {
            Assert.That(row.ExtendPausedRun((ushort)(10 * i)), Is.True);
            row.ClosePausedRun();
        }

        Assert.Multiple(() =>
        {
            Assert.That(row.ExtendPausedRun(100), Is.True, "a new run starts while the queue is full");
            row.ClosePausedRun();
            Assert.That(row.ExtendPausedRun(101), Is.False, "a closed run the full queue cannot take: this refusal is answered on its own");
        });
    }

    /// <summary>
    /// Review 2 (a): a hold long enough to close a run at <see cref="SessionIngress.MaxPausedRunSpan"/> does not degrade the rest of the hold — the
    /// closed run is queued, the refusals after it form a second run, and the first drain acknowledges both, oldest first, none per command.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AHoldLongEnoughToCloseARunIsAcknowledgedAsTwoRuns()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        const int Refused = SessionIngress.MaxPausedRunSpan + 5;
        harness.Ingress.Held = true;
        for (var start = 1; start <= Refused; start += 500)
        {
            var count = Math.Min(500, Refused - start + 1);
            var batch = new (string, ushort, RecordValues)[count];
            for (var i = 0; i < count; i++)
            {
                batch[i] = ("HeldOrder", (ushort)(start + i), Order(1));
            }

            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, batch));
        }

        harness.Ingress.Held = false;
        harness.Tick();

        var row = harness.Ingress.RowOf(session);
        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[]
            {
                ((ushort)1, AckReasons.Paused), ((ushort)SessionIngress.MaxPausedRunSpan, AckReasons.PausedThrough),
                ((ushort)(SessionIngress.MaxPausedRunSpan + 1), AckReasons.Paused), ((ushort)Refused, AckReasons.PausedThrough),
            }));
            Assert.That((row.UnstoredAcks, row.RefusalAcksCapped), Is.EqualTo((0L, 0L)), "nothing fell back to the per-command path");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(Refused));
        });
    }

    /// <summary>
    /// Review 2 (2): a run's ACK pair is placed whole or not at all. With one free slot in the shared log the pair does not fit, so nothing of the run is
    /// placed and its `last` is not settled; the next drain delivers it whole.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void ARunThatDoesNotFitTheLogIsDeliveredWholeByTheNextDrain()
    {
        using var harness = new Harness(maxSessions: 4);
        var session = harness.Admit();
        var other = harness.Admit();
        harness.Tick();

        harness.Ingress.Held = true;
        SendOrders(harness, session, 1, 3);
        harness.Ingress.Held = false;

        var acks = harness.Ingress.Buffers.Acks;
        harness.BeforeDrain = () =>
        {
            while (acks.Free > 1)
            {
                acks.Add(other, 0, AckReasons.Rejected);
            }
        };
        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session), Is.Empty, "half a pair is worse than none");
            Assert.That(acks.DroppedCount, Is.Zero, "a run that does not fit is not a drop");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) && lastSeq == 3, Is.False, "the run's last is not settled without its ACKs");
        });

        harness.BeforeDrain = null;
        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { ((ushort)1, AckReasons.Paused), ((ushort)3, AckReasons.PausedThrough) }));
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(3));
        });
    }

    /// <summary>
    /// <see cref="CommandWhileHeld.Reject"/>: refused with a <c>PAUSED</c> ACK while the engine is held, delivered when it is not; a queued type beside it is
    /// delivered either way.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void ACommandDeclaredRejectWhileHeldIsRefusedOnlyWhileHeld()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        harness.Ingress.Held = true;
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("HeldOrder", 1, Order(1)), ("FireAt", 2, Fire(5, 5))));
        harness.Ingress.Held = false;
        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { ((ushort)1, AckReasons.Paused) }));
            Assert.That(harness.Api.Commands<HeldOrder>().Count, Is.Zero, "a command refused while held is not delivered on resume");
            Assert.That(harness.Api.Commands<FireAt>().Count, Is.EqualTo(1), "a queued type waits for the tick, held or not");
            Assert.That(harness.Ingress.RowOf(session).PolicyRefusals, Is.Zero, "a PAUSED refusal is not a client ignoring its limits");
        });

        harness.Ingress.OnCommands(session, Encode(harness.Plan, 2, ("HeldOrder", 3, Order(3))));
        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session), Is.Empty);
            Assert.That(harness.Api.Commands<HeldOrder>().Count, Is.EqualTo(1), "not held: delivered");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(3));
        });
    }

    /// <summary>
    /// The cut that keeps <c>lastSeq</c> exact: a refusal, a settled seq or a latest-wins command handed to the tick outside the ring carries the ring
    /// position the transport had reached, and the drain takes it only once the ring is drained that far — so a frame's <c>lastSeq</c> never covers a seq
    /// still waiting in the ring, and an ACK never arrives in a frame after the one whose <c>lastSeq</c> settled it.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AnOutOfRingRecordWaitsUntilTheRingIsDrainedPastIt()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 1, Fire(1, 1))));
        var row = harness.Ingress.RowOf(session);
        var position = row.Ring.ProducerPosition;
        Assert.That(position, Is.GreaterThan(row.Ring.ConsumerPosition), "the ring holds the first command, undrained");

        // Handed to the tick after the ring record, as the transport would: a refusal, then a seq settled with no record.
        row.StoreAck(2, AckReasons.Rejected);
        row.NoteSettledSeq(3);
        var slot = new LatestCommandSlot(payloadBytes: 4);
        slot.Write(0, 4, 1, [1, 2, 3, 4], position, out _);

        Assert.Multiple(() =>
        {
            Assert.That(row.TryTakeStoredAck(position - 1, out _, out _), Is.False, "a refusal stored after a ring record waits for that record's drain");
            Assert.That(row.TryTakeSettledSeq(position - 1, out _), Is.False, "so does a settled seq");
            Assert.That(slot.TryTake(position - 1, out _), Is.False, "and a latest-wins command");
            Assert.That(slot.TryTake(position, out var record), Is.True, "once the ring is drained that far, it is taken");
            Assert.That(record.Length, Is.EqualTo(SubscriptionsIngress.RecordHeaderBytes + 4));
        });

        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Api.Commands<FireAt>().Count, Is.EqualTo(1));
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { ((ushort)2, AckReasons.Rejected) }), "the drain takes it after the ring");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(3), "and the settled seq with it");
        });
    }

    /// <summary>
    /// Review 3 (1): the shared log holds every PAUSED run a drain can deliver beside the refusal share. Four sessions at the table's width, each with four
    /// ready runs, an open run and eight RATE_LIMITED overflow ACKs — 18 records each, 72 in all — are all delivered by one drain; sized for the share plus
    /// one run (10 a session, 64 at this width) the last sessions' runs were deferred.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void TheAckLogHoldsEveryRunADrainCanDeliverForEverySession()
    {
        Assert.That(CommandTypeBuffers.AckCapacity(100),
            Is.EqualTo(100 * (SubscriptionsIngress.RefusalAcksPerTick + (CommandTypeBuffers.RunKinds * 2 * (SessionIngress.ReadyRunCapacity + 2)))));

        const int Sessions = 4;
        using var harness = new Harness(maxSessions: Sessions, ringBytes: 256);
        var ids = new SessionId[Sessions];
        for (var i = 0; i < Sessions; i++)
        {
            ids[i] = harness.Admit();
        }

        harness.Tick();
        foreach (var session in ids)
        {
            ushort seq = 1;
            for (var run = 0; run < SessionIngress.ReadyRunCapacity; run++)
            {
                harness.Ingress.Held = true;
                SendOrders(harness, session, seq, 2);
                seq += 2;
                harness.Ingress.Held = false;
                SendOrders(harness, session, seq++, 1);     // framed: closes the run, which moves to the ready queue
            }

            harness.Ingress.Held = true;
            SendOrders(harness, session, seq, 2);           // the open run
            seq += 2;
            for (var i = 0; i < 40; i++)
            {
                harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", seq++, Fire(1, (uint)i))));
            }

            harness.Ingress.Held = false;
        }

        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Ingress.Buffers.Acks.DroppedCount, Is.Zero);
            foreach (var session in ids)
            {
                var acks = AcksOf(harness, session);
                Assert.That(acks.Count(a => a.Reason == AckReasons.PausedThrough), Is.EqualTo(SessionIngress.ReadyRunCapacity + 1), "every run delivered");
                Assert.That(acks.Count(a => a.Reason == AckReasons.RateLimitedThrough), Is.EqualTo(1), "and the overflow's run");
            }
        });
    }

    /// <summary>
    /// Review 3 (1): a run deferred by a full log is never settled before its ACK. A queued command drained in the same tick would have pushed
    /// <c>lastSeq</c> past the run; it is capped below the run's first, and the next drain delivers the run and settles everything.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void LastSeqNeverOvertakesARunThatWasNotDelivered()
    {
        using var harness = new Harness(maxSessions: 4);
        var session = harness.Admit();
        var other = harness.Admit();
        harness.Tick();
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 0, Fire(1, 0))));
        harness.Tick();

        harness.Ingress.Held = true;
        SendOrders(harness, session, 1, 3);
        harness.Ingress.Held = false;
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 2, ("FireAt", 4, Fire(1, 4))));

        var acks = harness.Ingress.Buffers.Acks;
        harness.BeforeDrain = () =>
        {
            while (acks.Free > 1)
            {
                acks.Add(other, 0, AckReasons.Rejected);
            }
        };
        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Api.Commands<FireAt>().Count, Is.EqualTo(1), "the queued command is delivered");
            Assert.That(AcksOf(harness, session), Is.Empty, "the run did not fit");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(0), "lastSeq stays below the undelivered run's first");
        });

        harness.BeforeDrain = null;
        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { ((ushort)1, AckReasons.Paused), ((ushort)3, AckReasons.PausedThrough) }));
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(4), "with its ACK, lastSeq settles everything");
        });
    }

    /// <summary>
    /// Review 3 (2): a frame's acknowledgement cut never splits a PAUSED run. With 255 refusals ahead of a run, a 256-record frame keeps the 255 and moves
    /// the cut before the run's (first, PAUSED), so both of its records overflow rather than the PAUSED_THROUGH alone.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AFramesAcknowledgementCutNeverSplitsARun()
    {
        var session = SessionId.FromValue(7);
        var records = new List<CommandAck>();
        for (var i = 0; i < FrameAssembler.MaxAcksPerFrame - 1; i++)
        {
            records.Add(new CommandAck { Session = session.Value, Seq = (ushort)i, Reason = AckReasons.RateLimited });
        }

        records.Add(new CommandAck { Session = session.Value, Seq = 300, Reason = AckReasons.Paused });
        records.Add(new CommandAck { Session = session.Value, Seq = 310, Reason = AckReasons.PausedThrough });

        var history = new AckHistory(records.Count);
        history.Record(1, records.ToArray());
        var into = new CommandAck[FrameAssembler.MaxAcksPerFrame];

        history.Collect(session, 0, 1, into, out var count, out var overflowed, out _);
        Assert.Multiple(() =>
        {
            Assert.That(count, Is.EqualTo(FrameAssembler.MaxAcksPerFrame - 1), "the cut moves before the run's first");
            Assert.That(overflowed, Is.EqualTo(2), "both of the run's records overflow");
            Assert.That(into[count - 1].Reason, Is.EqualTo(AckReasons.RateLimited));
        });

        // A pair that fits is kept whole, and an ordinary record at the cut is cut as before.
        var roomy = new CommandAck[FrameAssembler.MaxAcksPerFrame + 1];
        history.Collect(session, 0, 1, roomy, out count, out overflowed, out _);
        Assert.That((count, overflowed), Is.EqualTo((FrameAssembler.MaxAcksPerFrame + 1, 0)));
        var tight = new CommandAck[FrameAssembler.MaxAcksPerFrame - 10];
        history.Collect(session, 0, 1, tight, out count, out overflowed, out _);
        Assert.That((count, overflowed), Is.EqualTo((FrameAssembler.MaxAcksPerFrame - 10, 11)));

        // The same for a RATE_LIMITED run: a lone (first, RATE_LIMITED) is never kept without its RATE_LIMITED_THROUGH.
        records[^2] = new CommandAck { Session = session.Value, Seq = 300, Reason = AckReasons.RateLimited };
        records[^1] = new CommandAck { Session = session.Value, Seq = 310, Reason = AckReasons.RateLimitedThrough };
        var limited = new AckHistory(records.Count);
        limited.Record(1, records.ToArray());
        limited.Collect(session, 0, 1, into, out count, out overflowed, out _);
        Assert.That((count, overflowed), Is.EqualTo((FrameAssembler.MaxAcksPerFrame - 1, 2)));
    }

    // ── item 3: the RATE_LIMITED run (sticky overflow) and refusals deferred past the share ─────────────────────────────────────────────────────────────

    private static List<ushort> SeqsOf<T>(Harness harness) where T : unmanaged
    {
        var seqs = new List<ushort>();
        foreach (ref readonly var c in harness.Api.Commands<T>())
        {
            seqs.Add(c.Seq);
        }

        return seqs;
    }

    /// <summary>
    /// (1) Sticky overflow makes the drop a suffix: 2 000 queued commands of mixed sizes, largest first, into a held session's 4 KiB ring. On resume exactly
    /// a prefix is applied and one (first, RATE_LIMITED) + (last, RATE_LIMITED_THROUGH) pair covers the rest. Red without sticky: after a large command
    /// is refused a small one still fits and is applied inside the run's range.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void StickyOverflowAppliesExactlyAPrefixAndAcknowledgesTheRestAsOneRun()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        const int Sent = 2000;
        var text = new string('x', 200);
        harness.Ingress.Held = true;
        for (var i = 0; i < Sent; i++)
        {
            harness.Ingress.OnCommands(session, i % 2 == 0
                ? Encode(harness.Plan, 1, ("SayText", (ushort)i, Say(text, 1)))
                : Encode(harness.Plan, 1, ("FireAt", (ushort)i, Fire(1, (uint)i))));
        }

        harness.Ingress.Held = false;
        harness.Tick();

        var applied = SeqsOf<SayText>(harness);
        applied.AddRange(SeqsOf<FireAt>(harness));
        applied.Sort();
        var row = harness.Ingress.RowOf(session);
        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(Enumerable.Range(0, applied.Count).Select(i => (ushort)i).ToList()), "exactly a prefix is applied");
            Assert.That(AcksOf(harness, session),
                Is.EqualTo(new[] { ((ushort)applied.Count, AckReasons.RateLimited), ((ushort)(Sent - 1), AckReasons.RateLimitedThrough) }));
            Assert.That(row.UnstoredAcks, Is.Zero);
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(Sent - 1));
        });
    }

    /// <summary>
    /// (2) A hold mixing Reject, latest-wins and overflowing queued commands: both runs arrive, and every seq resolves to exactly one outcome — applied, or
    /// covered by the PAUSED run (Reject commands), or by the RATE_LIMITED run (ring-bound commands), with precedence PAUSED over RATE_LIMITED.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AMixedHoldResolvesEverySeqToExactlyOneOutcome()
    {
        using var harness = new Harness(ringBytes: 256);
        var session = harness.Admit();
        harness.Tick();

        var orders = new List<ushort>();
        var moves = new List<ushort>();
        var shots = new List<ushort>();
        harness.Ingress.Held = true;
        for (ushort seq = 0; seq < 300; seq++)
        {
            switch (seq % 3)
            {
                case 0:
                    harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("HeldOrder", seq, Order(seq))));
                    orders.Add(seq);
                    break;
                case 1:
                    harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("MoveIntent", seq, Move(seq, 0, 1))));
                    moves.Add(seq);
                    break;
                default:
                    harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", seq, Fire(1, seq))));
                    shots.Add(seq);
                    break;
            }
        }

        harness.Ingress.Held = false;
        harness.Tick();

        var acks = AcksOf(harness, session);
        var paused = (First: acks.Single(a => a.Reason == AckReasons.Paused).Seq, Last: acks.Single(a => a.Reason == AckReasons.PausedThrough).Seq);
        var limited = (First: acks.Single(a => a.Reason == AckReasons.RateLimited).Seq, Last: acks.Single(a => a.Reason == AckReasons.RateLimitedThrough).Seq);
        var appliedShots = SeqsOf<FireAt>(harness);
        harness.Api.Commands<MoveIntent>().TryGetLatest(session, out var latestMove);

        static bool In(ushort seq, (ushort First, ushort Last) run) => (short)(seq - run.First) >= 0 && (short)(run.Last - seq) >= 0;
        Assert.Multiple(() =>
        {
            Assert.That(acks, Has.Count.EqualTo(4), "two runs, no per-command ACK");
            Assert.That(orders.All(o => In(o, paused)), Is.True, "every Reject command is covered by the PAUSED run");
            Assert.That(SeqsOf<HeldOrder>(harness), Is.Empty);
            Assert.That(latestMove.Seq, Is.EqualTo(moves[^1]), "the newest latest-wins command is applied");
            foreach (var shot in shots)
            {
                Assert.That(appliedShots.Contains(shot) ^ In(shot, limited), Is.True, $"shot {shot}: exactly one of applied or rate-limited");
            }

            Assert.That(appliedShots, Is.EqualTo(shots.Take(appliedShots.Count).ToList()), "the applied shots are a prefix");
        });
    }

    /// <summary>(3) Not held: a one-tick burst overflows into a run, and the next tick's commands use the ring again and are applied in order.</summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void ABurstOutsideAHoldIsARunAndTheNextTickUsesTheRingAgain()
    {
        using var harness = new Harness(ringBytes: 256);
        var session = harness.Admit();
        harness.Tick();

        for (ushort seq = 0; seq < 100; seq++)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", seq, Fire(1, seq))));
        }

        harness.Tick();
        var delivered = harness.Api.Commands<FireAt>().Count;
        Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { ((ushort)delivered, AckReasons.RateLimited), ((ushort)99, AckReasons.RateLimitedThrough) }));

        for (ushort seq = 100; seq < 105; seq++)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 2, ("FireAt", seq, Fire(1, seq))));
        }

        harness.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(SeqsOf<FireAt>(harness), Is.EqualTo(new List<ushort> { 100, 101, 102, 103, 104 }),
                "the run was taken: the ring is used again, in order");
            Assert.That(AcksOf(harness, session), Is.Empty);
        });
    }

    /// <summary>
    /// (4) A RATE_LIMITED run that reaches 2¹⁴ seqs is queued and the next run starts; with room for one pair only, the first goes out whole and the
    /// second waits whole for the next drain, lastSeq kept below it. Never a torn pair.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void ARateLimitedRunAcrossItsSpanAndAFullLogIsNeverTorn()
    {
        using var harness = new Harness(maxSessions: 4, ringBytes: 256);
        var session = harness.Admit();
        var other = harness.Admit();
        harness.Tick();

        const int Sent = SessionIngress.MaxPausedRunSpan + 100;
        for (var start = 0; start < Sent; start += 500)
        {
            var count = Math.Min(500, Sent - start);
            var batch = new (string, ushort, RecordValues)[count];
            for (var i = 0; i < count; i++)
            {
                batch[i] = ("FireAt", (ushort)(start + i), Fire(1, 1));
            }

            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, batch));
        }

        var acks = harness.Ingress.Buffers.Acks;
        harness.BeforeDrain = () =>
        {
            while (acks.Free > 3)
            {
                acks.Add(other, 0, AckReasons.Rejected);
            }
        };
        harness.Tick();
        var k = (ushort)harness.Api.Commands<FireAt>().Count;
        var firstEnd = (ushort)(k + SessionIngress.MaxPausedRunSpan - 1);

        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { (k, AckReasons.RateLimited), (firstEnd, AckReasons.RateLimitedThrough) }),
                "the first run, whole; the second does not fit and is not placed at all");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(firstEnd), "lastSeq stays below the second run");
        });

        harness.BeforeDrain = null;
        harness.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(AcksOf(harness, session),
                Is.EqualTo(new[] { ((ushort)(firstEnd + 1), AckReasons.RateLimited), ((ushort)(Sent - 1), AckReasons.RateLimitedThrough) }));
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(Sent - 1));
        });
    }

    /// <summary>
    /// (5) A refusal neither the ring nor the side store can hold joins the RATE_LIMITED run instead of settling silently — and the run, once open, is sticky
    /// for the queued command after it. Every seq ends acknowledged: its own FORBIDDEN (some a few drains later, past the share) or the run.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void ARefusalPastTheSideStoreJoinsTheRateLimitedRun()
    {
        using var harness = new Harness(ringBytes: 256, declare: subs => subs.Command<ResumeWorld>(c => c.Rate(10_000, 20_000).Roles(SessionRole.Spectator)));
        var session = harness.Admit();
        harness.Tick();

        for (ushort seq = 0; seq < 40; seq++)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("ResumeWorld", seq, new RecordValues { ["Reason"] = FieldValue.Of(1) })));
        }

        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 40, Fire(1, 40))));
        var row = harness.Ingress.RowOf(session);
        var forbidden = new HashSet<ushort>();
        (ushort First, ushort Last)? run = null;
        for (var t = 0; t < 8; t++)
        {
            harness.Tick();
            foreach (var (seq, reason) in AcksOf(harness, session))
            {
                if (reason == AckReasons.Forbidden)
                {
                    Assert.That(forbidden.Add(seq), Is.True, $"seq {seq} acknowledged twice");
                }
                else if (reason == AckReasons.RateLimited)
                {
                    run = (seq, run?.Last ?? seq);
                }
                else if (reason == AckReasons.RateLimitedThrough)
                {
                    run = (run?.First ?? seq, seq);
                }
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(run, Is.Not.Null, "the refusals past the store opened the RATE_LIMITED run");
            Assert.That(run?.Last, Is.EqualTo(40), "the queued command after them joined it (sticky)");
            Assert.That(SeqsOf<FireAt>(harness), Is.Empty);
            for (ushort seq = 0; seq <= 40; seq++)
            {
                Assert.That(forbidden.Contains(seq) ^ (run is { } r && seq >= r.First && seq <= r.Last), Is.True, $"seq {seq}: exactly one acknowledgement");
            }

            Assert.That((row.UnstoredAcks, row.RefusalAcksCapped), Is.EqualTo((0L, 0L)));
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(40));
        });
    }

    /// <summary>
    /// (6) More than <see cref="SubscriptionsIngress.RefusalAcksPerTick"/> FORBIDDEN refusals in one drain: the share goes out, the rest are deferred and
    /// acknowledged by the next drains, and lastSeq stays below the first one not yet acknowledged — none is ever read as applied.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void RefusalsPastTheShareAreAcknowledgedByLaterDrainsNeverSettledSilently()
    {
        using var harness = new Harness(declare: subs => subs.Command<ResumeWorld>(c => c.Rate(10_000, 20_000).Roles(SessionRole.Spectator)));
        var session = harness.Admit();
        harness.Tick();

        for (ushort seq = 0; seq < 20; seq++)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("ResumeWorld", seq, new RecordValues { ["Reason"] = FieldValue.Of(1) })));
        }

        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 20, Fire(1, 20))));

        var perDrain = new List<List<ushort>>();
        var lastSeqs = new List<int>();
        for (var t = 0; t < 3; t++)
        {
            harness.Tick();
            perDrain.Add(AcksOf(harness, session).Where(a => a.Reason == AckReasons.Forbidden).Select(a => a.Seq).ToList());
            lastSeqs.Add(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1);
        }

        Assert.Multiple(() =>
        {
            Assert.That(perDrain[0], Is.EqualTo(Enumerable.Range(0, 8).Select(i => (ushort)i).ToList()), "the share, oldest first");
            Assert.That(perDrain[1], Is.EqualTo(Enumerable.Range(8, 8).Select(i => (ushort)i).ToList()));
            Assert.That(perDrain[2], Is.EqualTo(Enumerable.Range(16, 4).Select(i => (ushort)i).ToList()));
            Assert.That(lastSeqs, Is.EqualTo(new[] { 7, 15, 20 }), "lastSeq waits below the first refusal not yet acknowledged");
            Assert.That(harness.Ingress.RowOf(session).RefusalAcksCapped, Is.Zero);
        });
    }

    /// <summary>
    /// Review 4 (1): deferred refusals are not deferred in seq order — ring ACK records are drained before side-store entries, and a side-store entry
    /// exists because the ring was full BEFORE the ring records after it were written. lastSeq must stay below the oldest deferred seq, not the FIFO's
    /// head: staged with a side-store refusal (5), then ring refusals above it (6..15) using up the share, then a queued command (16).
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void LastSeqStaysBelowTheOldestDeferredRefusalNotTheFifoHead()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();
        for (ushort seq = 0; seq < 5; seq++)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", seq, Fire(1, seq))));
        }

        harness.Tick();
        var row = harness.Ingress.RowOf(session);
        row.StoreAck(5, AckReasons.Forbidden);
        for (ushort seq = 6; seq < 16; seq++)
        {
            SubscriptionsIngress.Publish(row, SubscriptionsIngress.AckRecordMarker, seq, 1, [AckReasons.Forbidden]);
        }

        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 16, Fire(1, 16))));

        var acked = new HashSet<ushort>();
        var lastSeqs = new List<int>();
        for (var t = 0; t < 4; t++)
        {
            harness.Tick();
            foreach (var (seq, _) in AcksOf(harness, session))
            {
                acked.Add(seq);
            }

            var lastSeq = harness.Api.TryGetLastSeq(session, out var l) ? l : -1;
            lastSeqs.Add(lastSeq);
            for (ushort seq = 5; seq < 16; seq++)
            {
                Assert.That(lastSeq < seq || acked.Contains(seq), Is.True, $"tick {t}: lastSeq {lastSeq} settled refusal {seq} before its ACK");
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(acked, Is.EquivalentTo(Enumerable.Range(5, 11).Select(i => (ushort)i)), "every refusal acknowledged");
            Assert.That(lastSeqs[^1], Is.EqualTo(16));
        });
    }

    /// <summary>
    /// Review 4 (2): a drain that cannot take a run yet (its last refusal was added after the ring drain) freezes it, so the next refusal starts a new run
    /// instead of extending one the drain would keep failing to take.
    /// </summary>
    [Test]
    public void ARunTheDrainCannotTakeYetIsFrozenAndTheNextRefusalStartsANewRun()
    {
        var runs = new AckRunRegister();
        Assert.That(runs.Extend(1, stamp: 10), Is.True);
        Assert.That(runs.TryTake(runs.Read(), drainedPosition: 5, out _, out _), Is.False, "added after the drain: not taken this tick");

        Assert.That(runs.Extend(2, stamp: 11), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(runs.TryPeekReady(long.MaxValue, out var first, out var last), Is.True, "the frozen run was queued");
            Assert.That((first, last), Is.EqualTo(((ushort)1, (ushort)1)), "and not extended");
            Assert.That(runs.TryTake(long.MaxValue, out first, out last), Is.True);
            Assert.That((first, last), Is.EqualTo(((ushort)2, (ushort)2)), "the next refusal started its own run");
        });
    }

    /// <summary>
    /// The triple buffer under a concurrent writer: every record the drain takes is whole (its payload matches its seq) and newer than the one before — no
    /// torn read, no stale one handed back. Staged as a writer thread racing a reading loop; repeated in one process for the race.
    /// </summary>
    [Test]
    [Repeat(8)]
    public void ALatestSlotHandsTheReaderWholeNewerRecordsUnderAConcurrentWriter()
    {
        const int Writes = 100_000;
        var slot = new LatestCommandSlot(payloadBytes: 64);
        using var start = new ManualResetEventSlim();
        var done = 0;

        var writer = new Thread(() =>
        {
            Span<byte> payload = stackalloc byte[64];
            start.Wait();
            for (var i = 1; i <= Writes; i++)
            {
                payload.Fill((byte)i);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(payload, i);
                slot.Write(3, (ushort)i, (uint)i, payload, ringPosition: 0, out _);
            }

            Volatile.Write(ref done, 1);
        }) { IsBackground = true, Name = "latest slot writer" };
        writer.Start();
        start.Set();

        var last = 0;
        var taken = 0;
        var torn = 0;
        var stale = 0;
        while (true)
        {
            var finished = Volatile.Read(ref done) == 1;
            if (slot.TryTake(long.MaxValue, out var record))
            {
                taken++;
                var body = record[SubscriptionsIngress.RecordHeaderBytes..];
                var value = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(body);
                var seq = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(record[2..]);
                var whole = record.Length == SubscriptionsIngress.RecordHeaderBytes + 64 && seq == (ushort)value
                            && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(record[4..]) == (uint)value;
                for (var b = 4; whole && b < 64; b++)
                {
                    whole = body[b] == (byte)value;
                }

                torn += whole ? 0 : 1;
                stale += value > last ? 0 : 1;
                last = value;
            }
            else if (finished)
            {
                break;
            }
        }

        Assert.That(writer.Join(TimeSpan.FromSeconds(10)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(torn, Is.Zero, "a record was read while the writer was filling it");
            Assert.That(stale, Is.Zero, "a record no newer than the last one taken was handed back");
            Assert.That(last, Is.EqualTo(Writes), "the newest write is always the one left for the reader");
            Assert.That(taken, Is.GreaterThan(0));
        });
    }

    // ── off-tick commands (#1703, design/Runtime/17 § 6.4) ─────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// AC 2.7: an off-tick command reaches its handler on the receive thread, inside <c>OnCommands</c>, with no tick running — while the engine is held and
    /// the session's ring is full — and is never delivered to a tick; its seq settles <c>lastSeq</c> at the next drain, unacknowledged.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AnOffTickCommandReachesItsHandlerOnTheReceiveThreadWithoutATick()
    {
        var calls = new List<(int Thread, SessionId Session, uint Reason)>();
        using var harness = new Harness(ringBytes: 256, declare: subs => subs.Command<ResumeWorld>(c => c
            .Roles(SessionRole.Player)
            .OffTick((SessionId session, in ResumeWorld command) =>
            {
                lock (calls)
                {
                    calls.Add((Environment.CurrentManagedThreadId, session, command.Reason));
                }
            })));
        var session = harness.Admit();
        harness.Tick();

        // A held engine: no tick drains, and the session's ring fills until it overflows.
        harness.Ingress.Held = true;
        ushort seq = 0;
        while (harness.Ingress.RowOf(session) is not { DroppedCommands: > 0 } && seq < 1000)
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", seq, Fire(1, seq))));
            seq++;
        }

        var resume = Encode(harness.Plan, 1, ("ResumeWorld", seq, new RecordValues { ["Reason"] = FieldValue.Of(42) }));
        var receiveThread = 0;
        var seenInside = -1;
        var receive = new Thread(() =>
        {
            receiveThread = Environment.CurrentManagedThreadId;
            harness.Ingress.OnCommands(session, resume);
            lock (calls)
            {
                seenInside = calls.Count;
            }
        }) { IsBackground = true, Name = "test receive" };
        receive.Start();
        Assert.That(receive.Join(TimeSpan.FromSeconds(5)), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(seenInside, Is.EqualTo(1), "the handler ran inside OnCommands, before it returned — no tick in between");
            Assert.That(calls, Is.EqualTo(new[] { (receiveThread, session, 42u) }), "once, on the receive thread, with its session and value");
            Assert.That(harness.Ingress.OffTickFaults, Is.Zero);
        });

        harness.Ingress.Held = false;
        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Api.Commands<ResumeWorld>().Count, Is.Zero, "an off-tick command is never delivered to a tick");
            Assert.That(AcksOf(harness, session).Select(a => a.Seq), Has.No.Member(seq), "it was handled, not refused");
            Assert.That(harness.Api.TryGetLastSeq(session, out var lastSeq) ? lastSeq : -1, Is.EqualTo(seq), "its seq settles lastSeq");
            Assert.That(calls, Has.Count.EqualTo(1), "the drain does not run it again");
        });
    }

    /// <summary>
    /// An off-tick handler runs only for what passed the transport's checks: a role the declaration does not name is refused <c>FORBIDDEN</c>, a failed
    /// pre-check <c>REJECTED</c>, and neither reaches the handler.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AnOffTickCommandIsCheckedAgainstItsRolesAndPrecheckFirst()
    {
        var called = 0;
        using (var spectatorsOnly = new Harness(declare: subs => subs.Command<ResumeWorld>(c => c
                   .Roles(SessionRole.Spectator)
                   .OffTick((SessionId _, in ResumeWorld _) => Interlocked.Increment(ref called)))))
        {
            var player = spectatorsOnly.Admit();
            spectatorsOnly.Tick();
            spectatorsOnly.Ingress.OnCommands(player, Encode(spectatorsOnly.Plan, 1, ("ResumeWorld", 5, new RecordValues { ["Reason"] = FieldValue.Of(1) })));
            spectatorsOnly.Tick();
            Assert.That(AcksOf(spectatorsOnly, player), Is.EqualTo(new[] { ((ushort)5, AckReasons.Forbidden) }));
        }

        using (var prechecked = new Harness(declare: subs => subs.Command<ResumeWorld>(c => c
                   .Roles(SessionRole.Player)
                   .Precheck(static (in ResumeWorld r) => r.Reason != 0)
                   .OffTick((SessionId _, in ResumeWorld _) => Interlocked.Increment(ref called)))))
        {
            var player = prechecked.Admit();
            prechecked.Tick();
            prechecked.Ingress.OnCommands(player, Encode(prechecked.Plan, 1, ("ResumeWorld", 6, new RecordValues { ["Reason"] = FieldValue.Of(0) })));
            prechecked.Tick();
            Assert.That(AcksOf(prechecked, player), Is.EqualTo(new[] { ((ushort)6, AckReasons.Rejected) }));

            prechecked.Ingress.OnCommands(player, Encode(prechecked.Plan, 2, ("ResumeWorld", 7, new RecordValues { ["Reason"] = FieldValue.Of(3) })));
            Assert.That(called, Is.EqualTo(1), "past its checks, the handler runs");
        }

        Assert.That(called, Is.EqualTo(1), "a refused command never reaches the handler");
    }

    /// <summary>
    /// An off-tick command declared for <see cref="SessionRole.Operator"/> runs for an operator only: a spectator and a player are refused <c>FORBIDDEN</c>,
    /// because a role is one value, never a set that includes the roles below it.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AnOperatorOffTickCommandRefusesSpectatorsAndPlayers()
    {
        var called = 0;
        var nextRole = SessionRole.Spectator;
        using var harness = new Harness(declare: subs =>
        {
            subs.Sessions.Admit = (in AdmissionRequest _) => Admission.Accept(nextRole);
            subs.Command<ResumeWorld>(c => c
                .Roles(SessionRole.Operator)
                .OffTick((SessionId _, in ResumeWorld _) => Interlocked.Increment(ref called)));
        });

        var spectator = harness.Admit();
        nextRole = SessionRole.Player;
        var player = harness.Admit();
        nextRole = SessionRole.Operator;
        var op = harness.Admit();
        harness.Tick();

        harness.Ingress.OnCommands(spectator, Encode(harness.Plan, 1, ("ResumeWorld", 1, new RecordValues { ["Reason"] = FieldValue.Of(1) })));
        harness.Ingress.OnCommands(player, Encode(harness.Plan, 1, ("ResumeWorld", 1, new RecordValues { ["Reason"] = FieldValue.Of(1) })));
        Assert.That(called, Is.Zero, "a spectator and a player never reach an operator's handler");

        harness.Ingress.OnCommands(op, Encode(harness.Plan, 1, ("ResumeWorld", 1, new RecordValues { ["Reason"] = FieldValue.Of(1) })));
        Assert.That(called, Is.EqualTo(1), "an operator's command runs on the receive thread");

        harness.Tick();
        Assert.That(AcksOf(harness, spectator), Is.EqualTo(new[] { ((ushort)1, AckReasons.Forbidden) }));
        Assert.That(AcksOf(harness, player), Is.EqualTo(new[] { ((ushort)1, AckReasons.Forbidden) }));
        Assert.That(AcksOf(harness, op), Is.Empty, "an applied off-tick command settles through lastSeq, with no ACK");
    }

    /// <summary>
    /// The handler runs inside <see cref="OffTickHandlerScope"/>, which the engine's hold reads to answer a <c>Pause</c> from it without blocking (TC-05);
    /// the scope ends with the handler, whether it returns or throws.
    /// </summary>
    [Test]
    public void AnOffTickHandlerRunsInsideTheOffTickScope()
    {
        var inside = new List<bool>();
        using var harness = new Harness(declare: subs => subs.Command<ResumeWorld>(c => c
            .Roles(SessionRole.Player)
            .OffTick((SessionId _, in ResumeWorld command) =>
            {
                inside.Add(OffTickHandlerScope.Active);
                if (command.Reason == 0)
                {
                    throw new InvalidOperationException("handler bug");
                }
            })));
        var session = harness.Admit();
        harness.Tick();

        Assert.That(OffTickHandlerScope.Active, Is.False);
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("ResumeWorld", 1, new RecordValues { ["Reason"] = FieldValue.Of(1) })));
        var afterReturn = OffTickHandlerScope.Active;
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("ResumeWorld", 2, new RecordValues { ["Reason"] = FieldValue.Of(0) })));
        var afterThrow = OffTickHandlerScope.Active;

        Assert.Multiple(() =>
        {
            Assert.That(inside, Is.EqualTo(new[] { true, true }), "the handler ran inside the scope");
            Assert.That(afterReturn, Is.False, "the scope ends when the handler returns");
            Assert.That(afterThrow, Is.False, "and when it throws");
        });
    }

    /// <summary>A handler that throws costs the client its command — answered <c>REJECTED</c> — and is counted; nothing escapes into the transport.</summary>
    [Test]
    [VerifiesRule("SUB-27")]
    public void AnOffTickHandlerThatThrowsIsAnsweredRejectedAndCounted()
    {
        using var harness = new Harness(declare: subs => subs.Command<ResumeWorld>(c => c
            .Roles(SessionRole.Player)
            .OffTick(static (SessionId _, in ResumeWorld _) => throw new InvalidOperationException("handler bug"))));
        var session = harness.Admit();
        harness.Tick();

        Assert.DoesNotThrow(() => harness.Ingress.OnCommands(session,
            Encode(harness.Plan, 1, ("ResumeWorld", 9, new RecordValues { ["Reason"] = FieldValue.Of(1) }), ("FireAt", 10, Fire(1, 1)))));
        harness.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(harness.Ingress.OffTickFaults, Is.EqualTo(1));
            Assert.That(harness.Ingress.LastOffTickFault?.Message, Is.EqualTo("handler bug"));
            Assert.That(AcksOf(harness, session), Is.EqualTo(new[] { ((ushort)9, AckReasons.Rejected) }));
            Assert.That(harness.Api.Commands<FireAt>().Count, Is.EqualTo(1), "the rest of the message is still delivered");
        });
    }

    /// <summary>
    /// An off-tick declaration must name its roles — a handler that can resume a world is never open to every role by default — and cannot be declared
    /// rejected while held; both are refused at the declaring call.
    /// </summary>
    [Test]
    public void AnOffTickDeclarationWithoutRolesIsRefusedWhereItIsWritten()
    {
        static void Handler(SessionId session, in ResumeWorld command)
        {
        }

        var noRoles = Assert.Throws<InvalidOperationException>(() => new SubscriptionsRegistry().Command<ResumeWorld>(c => c.OffTick(Handler)));
        Assert.That(noRoles.Message, Does.Contain("Roles"));

        Assert.Throws<InvalidOperationException>(() => new SubscriptionsRegistry().Command<ResumeWorld>(c => c.Roles().OffTick(Handler)),
            "an empty role list accepts every role, so it is no gate either");

        var rejected = Assert.Throws<InvalidOperationException>(() => new SubscriptionsRegistry().Command<ResumeWorld>(c => c
            .Roles(SessionRole.Player).OffTick(Handler).WhileHeld(CommandWhileHeld.Reject)));
        Assert.That(rejected.Message, Does.Contain("held"));

        var latest = Assert.Throws<InvalidOperationException>(() => new SubscriptionsRegistry().Command<ResumeWorld>(c => c
            .Roles(SessionRole.Player).Coalesce(CommandCoalesce.LatestPerSession).OffTick(Handler)));
        Assert.That(latest.Message, Does.Contain("LatestPerSession"), "an off-tick command never reaches a tick, so it has nothing to coalesce");

        var registry = new SubscriptionsRegistry();
        Assert.DoesNotThrow(() => registry.Command<ResumeWorld>(c => c.Roles(SessionRole.Player).OffTick(Handler)));
        Assert.That(registry.Commands.Single().HasOffTick, Is.True);
    }

    /// <summary>
    /// The held-engine paths allocate nothing in steady state: latest-wins commands through their slots, queued ones overflowing the ring into the side store
    /// and past it — SUB-07's bar for the ingress, and #1623's for the receive thread.
    /// </summary>
    [Test]
    public void LatestWinsAndOverflowPathsAllocateNothingAfterWarmup()
    {
        const int Sessions = 50;
        const int PerSession = 100;

        using var harness = new Harness(maxSessions: 128, ringBytes: 256);
        var ids = new SessionId[Sessions];
        for (var i = 0; i < Sessions; i++)
        {
            ids[i] = harness.Admit();
        }

        harness.Tick();

        var messages = new byte[Sessions][][];
        for (var s = 0; s < Sessions; s++)
        {
            messages[s] = new byte[PerSession * 2][];
            for (var c = 0; c < PerSession; c++)
            {
                messages[s][2 * c] = Encode(harness.Plan, (uint)c, ("MoveIntent", (ushort)(2 * c), Move(c, c, c)));
                messages[s][(2 * c) + 1] = Encode(harness.Plan, (uint)c, ("FireAt", (ushort)((2 * c) + 1), Fire(1, (uint)c)));
            }
        }

        for (var round = 0; round < 3; round++)
        {
            Feed(harness, ids, messages);
            harness.Tick();
        }

        Assert.That(harness.Ingress.RowOf(ids[0]).DroppedCommands, Is.GreaterThan(0),
            "the load must overflow into the RATE_LIMITED run, or that path is not measured");

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();

        var before = GC.GetAllocatedBytesForCurrentThread();
        Feed(harness, ids, messages);
        harness.Tick();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(harness.Api.Commands<MoveIntent>().Count, Is.EqualTo(Sessions), "one latest-wins record per session");
        Assert.That(allocated, Is.Zero, $"the steady state allocated {allocated} managed bytes");
    }

    /// <summary>
    /// A session's ring lives in native memory, so a full compacting collection cannot disturb it.
    /// </summary>
    /// <remarks>
    /// The property whose absence was the SWG x64 <c>0x80131506</c> crash: the pinned object heap stops the GC MOVING an array, not freeing it, and a pointer
    /// into one outlived the array. A record written before a gen-2 compacting collection and drained after it is the observable form of "this is not a GC
    /// object".
    /// </remarks>
    [Test]
    public void TheSessionRingsBufferIsNativeMemory()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 1, Fire(4242, 77))));
        Assert.That(harness.Pool.CommittedBytes, Is.GreaterThanOrEqualTo(harness.Pool.RingBytes), "a leased ring means a committed native slab");

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true, true);

        harness.Tick();

        var batch = harness.Api.Commands<FireAt>();
        Assert.That(batch.Count, Is.EqualTo(1), "the framed record did not survive a compacting collection — the buffer is GC memory");
        foreach (ref readonly var command in batch)
        {
            Assert.That(command.Value.Target, Is.EqualTo(4242u));
            Assert.That(command.Value.Shot, Is.EqualTo(77u));
        }
    }

    /// <summary>
    /// The acceptance criterion: 10 000 commands from 100 sessions in one tick, with no managed allocation once the buffers have grown.
    /// </summary>
    /// <remarks>
    /// <c>GetAllocatedBytesForCurrentThread</c> rather than <c>GetTotalAllocatedBytes</c>: the latter counts every thread in the process, and a test runner has
    /// plenty. That is only meaningful because the harness runs the transport side AND the drain on this thread, which is the reason it exists.
    /// </remarks>
    [Test]
    public void TenThousandCommandsFromOneHundredSessionsAllocateNothingAfterWarmup()
    {
        const int Sessions = 100;
        const int PerSession = 100;

        using var harness = new Harness(maxSessions: 256, ringBytes: 16 * 1024);
        var ids = new SessionId[Sessions];
        for (var i = 0; i < Sessions; i++)
        {
            ids[i] = harness.Admit();
        }

        harness.Tick();

        // Pre-encoded, so the measurement below covers ingress and not the test's own encoder.
        var messages = new byte[Sessions][][];
        for (var s = 0; s < Sessions; s++)
        {
            messages[s] = new byte[PerSession][];
            for (var c = 0; c < PerSession; c++)
            {
                messages[s][c] = Encode(harness.Plan, (uint)c, ("FireAt", (ushort)c, Fire((uint)(s * 1000), (uint)c)));
            }
        }

        // Three full rounds of warm-up: the per-worker segments and the ring leases grow here, and growth is the exemption SUB-07 names.
        for (var round = 0; round < 3; round++)
        {
            Feed(harness, ids, messages);
            harness.Tick();
            Assert.That(harness.Api.Commands<FireAt>().Count, Is.EqualTo(Sessions * PerSession), "the warm-up round did not deliver the whole load");
        }

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        GC.WaitForPendingFinalizers();

        var before = GC.GetAllocatedBytesForCurrentThread();
        Feed(harness, ids, messages);
        harness.Tick();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(harness.Api.Commands<FireAt>().Count, Is.EqualTo(Sessions * PerSession), "the measured round did not deliver the whole load");
        Assert.That(allocated, Is.Zero, $"the steady state allocated {allocated} managed bytes for 10 000 commands");
    }

    private static void Feed(Harness harness, SessionId[] ids, byte[][][] messages)
    {
        for (var s = 0; s < ids.Length; s++)
        {
            var perSession = messages[s];
            for (var c = 0; c < perSession.Length; c++)
            {
                harness.Ingress.OnCommands(ids[s], perSession[c]);
            }
        }
    }

    /// <summary>Only a field the declaration deliberately ignored is left unbound, and the binder still says which ones those are.</summary>
    /// <remarks>
    /// <para>
    /// <b>What changed, and why this test moved with it.</b> <c>CommandBuilder.Field</c> was once the thing that made a field travel, so a declaration that
    /// mentioned one field of two produced a catalog carrying one — and the other arrived zeroed with nothing but this diagnostic array to say so. Fields now
    /// default to their raw type (01-model § 7), so <c>Field</c> is purely an override and the only way to be unbound is to have said <c>Ignore</c>.
    /// </para>
    /// <para>
    /// <b>The array stays, and stays meaningful.</b> It is what an operator reads to see which struct members the wire does not fill, and after
    /// <c>Ignore</c> that answer is a decision rather than an accident.
    /// </para>
    /// </remarks>
    [Test]
    public void OnlyAnIgnoredStructFieldIsLeftUnbound()
    {
        using var harness = new Harness();
        var info = harness.CommandTypes.ByStruct(typeof(FireAt));

        Assert.That(info, Is.Not.Null);
        Assert.That(info.UnboundStructFields, Is.Empty, "this fixture declares every field of FireAt, so nothing is unbound");

        var defaulted = new SubscriptionsRegistry();
        defaulted.Command<FireAt>(c => c.Field(f => f.Target, Codec.EntityRef));
        defaulted.Freeze();

        Assert.That(Bind(defaulted).UnboundStructFields, Is.Empty,
            "'Shot' was not declared, so it takes its raw type's codec and the binder fills it — nothing is left at its default");

        var ignored = new SubscriptionsRegistry();
        ignored.Command<FireAt>(c => c.Field(f => f.Target, Codec.EntityRef).Ignore(f => f.Shot));
        ignored.Freeze();

        Assert.That(Bind(ignored).UnboundStructFields, Is.EqualTo(new[] { nameof(FireAt.Shot) }),
            "a struct field the declaration kept off the wire has to be named, so an operator can see it is never filled");
    }

    [Test]
    public void APrivateNestedFlagCannotShiftACommandWrite()
    {
        var registry = new SubscriptionsRegistry();
        registry.Command<ShiftedCommand>(c => c.Field(m => m.Code, Codec.U16));
        registry.Freeze();

        var error = Assert.Throws<InvalidOperationException>(() => Bind(registry));
        Assert.That(error.Message, Does.Contain(nameof(ShiftedCommand)).And.Contain("blittable"));
    }

    [Test]
    public void APrivateCharCannotShiftACommandWrite()
    {
        var registry = new SubscriptionsRegistry();
        registry.Command<PrivateCharCommand>(c => c.Field(m => m.Code, Codec.U8));
        registry.Freeze();

        var error = Assert.Throws<InvalidOperationException>(() => Bind(registry));
        Assert.That(error.Message, Does.Contain(nameof(PrivateCharCommand)).And.Contain("blittable"));
    }

    private static CommandTypeInfo Bind(SubscriptionsRegistry registry)
    {
        var export = CatalogBuilder.Build(registry, [], CatalogBuilder.DefaultAppName, appRevision: 0, tickPeriodUs: 10_000, systemNames: []);
        return CommandRegistry.Build(registry, CatalogPlan.Compile(export.Canonical)).ByStruct(typeof(FireAt));
    }

    // ── the wiring ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The Engine-Pre system really is declared, really is dispatched, and really reaches an application system in the same tick.
    /// </summary>
    /// <remarks>
    /// The one test the harness cannot replace. A system can be silently dead in several ways — never declared, declared on a track nothing dispatches, gated
    /// off for ever, preparing zero chunks — and every one of them leaves the harness above perfectly green.
    /// </remarks>
    [Test]
    [CancelAfter(30_000)]
    public void TheEnginePreDrainRunsInALiveRuntime()
    {
        using var dbe = ProjectionTestSchema.SetupEngine(ServiceProvider);
        SubscriptionsCommands api = null;
        var seen = new List<uint>();
        var gate = new object();

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
            schedule.PublicTrack.DeclareDag("Game").CallbackSystem("Input", _ =>
            {
                var commands = Volatile.Read(ref api);
                if (commands == null)
                {
                    return;
                }

                foreach (ref readonly var command in commands.Commands<FireAt>())
                {
                    lock (gate)
                    {
                        seen.Add(command.Value.Shot);
                    }
                }
            }), new RuntimeOptions
            {
                WorkerCount = 2,
                BaseTickRate = 200,
                Subscriptions = new SubscriptionsOptions { IngressBytesPerSecond = Runtime.TestIngress.Budget },
            });

        runtime.Subscriptions.Sessions.Kinds("player");
        runtime.Subscriptions.Sessions.Admit = static (in AdmissionRequest _) => Admission.Accept(SessionRole.Player);
        runtime.Subscriptions.Command<FireAt>(c => c
            .Rate(1000, 2000)
            .Field(f => f.Target, Codec.EntityRef)
            .Field(f => f.Shot, Codec.VarUInt));

        runtime.Start();
        try
        {
            var subscriptions = runtime.SubscriptionsContextForTest.Subscriptions;
            var session = AdmitInto(subscriptions);
            Volatile.Write(ref api, subscriptions.Commands);

            subscriptions.Ingress.OnCommands(session, Encode(subscriptions.CommandTypes.Plan, 1, ("FireAt", 1, Fire(5, 4242))));

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (gate)
                {
                    if (seen.Count > 0)
                    {
                        break;
                    }
                }

                Thread.Sleep(1);
            }

            lock (gate)
            {
                Assert.That(seen, Is.EqualTo(new List<uint> { 4242 }),
                    "the Engine-Pre drain never delivered a command to a system on the Public track — the system is declared but dead");
            }

            Assert.That(subscriptions.Ingress.DrainFaults, Is.Zero, $"the live drain threw: {subscriptions.Ingress.LastDrainFault}");
        }
        finally
        {
            runtime.Shutdown();
        }
    }

    private static SessionId AdmitInto(SubscriptionsRuntime subscriptions)
    {
        var request = new AdmissionRequest("player", null, 0, ReadOnlySpan<byte>.Empty, null, null, null, "harness");
        Assert.That(subscriptions.Sessions.TryAdmit(subscriptions.Registry.Sessions, request, out var session, out _, out _), Is.True);
        return session;
    }

    /// <summary>
    /// E-11: a command's 64-bit integers, double and point reach the engine's struct exactly — 2⁶⁴ − 1, 2⁵³ + 1 and the extremes of a long, none of
    /// which a double carries — through the exact codecs a field with no declaration defaults to.
    /// </summary>
    [Test]
    public void ACommandCarries64BitValuesExactlyIntoItsStruct()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        var transfer = harness.Plan.CommandByName(nameof(Transfer64));
        Assert.That(transfer.Body.Fields.Select(f => (f.Name, f.Codec.Type, f.Codec.Count)),
            Is.EquivalentTo(new[] { ("Amount", "u64", 0), ("Delta", "i64", 0), ("Ratio", "f64", 0), ("Where", "f32", 3) }));

        static RecordValues Values(ulong amount, long delta, double ratio) => new()
        {
            ["Amount"] = FieldValue.OfUInt64(amount),
            ["Delta"] = FieldValue.OfInt64(delta),
            ["Ratio"] = FieldValue.Of(ratio),
            ["Where"] = FieldValue.Of(1.5, -2.25, 0.1),
        };

        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1u,
            (nameof(Transfer64), 1, Values(ulong.MaxValue, long.MinValue, double.Epsilon)),
            (nameof(Transfer64), 2, Values((1UL << 53) + 1, long.MaxValue, -0d))));
        harness.Tick();

        var seen = new List<Transfer64>();
        foreach (ref readonly var c in harness.Api.Commands<Transfer64>())
        {
            seen.Add(c.Value);
        }

        Assert.That(seen, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That((seen[0].Amount, seen[0].Delta, seen[0].Ratio), Is.EqualTo((ulong.MaxValue, long.MinValue, double.Epsilon)));
            Assert.That((seen[1].Amount, seen[1].Delta), Is.EqualTo(((1UL << 53) + 1, long.MaxValue)), "2⁵³ + 1: a double would have rounded it");
            Assert.That(BitConverter.DoubleToInt64Bits(seen[1].Ratio), Is.EqualTo(BitConverter.DoubleToInt64Bits(-0d)), "f64 keeps −0");
            Assert.That((seen[0].Where.X, seen[0].Where.Y, seen[0].Where.Z), Is.EqualTo((1.5f, -2.25f, 0.1f)), "a point's components, in order");
        });
    }

    /// <summary>
    /// A command's text decodes into its struct byte for byte, and the field after it decodes too.
    /// </summary>
    /// <remarks>
    /// <b>The bytes are compared, not the string.</b> A length prefix or an offset wrong by a little yields text that
    /// still decodes — just not what was sent — and a string comparison of "ça va" against "ça v" is the assertion that
    /// notices, where a round-trip through two encodings might not. The multi-byte characters are there for the same
    /// reason: a length counted in characters passes every ASCII test.
    /// </remarks>
    [Test]
    public void ACommandCarriesTextIntoItsStruct()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        const string Spoken = "Utinni! ça va, señor? \u3053\u3093\u306b\u3061\u306f";
        var expected = System.Text.Encoding.UTF8.GetBytes(Spoken);
        var full = new string('x', Utf8Text256.Capacity);

        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1u,
            ("SayText", 1, Say(Spoken, channel: 3)),
            ("SayText", 2, Say(string.Empty, channel: 4)),
            ("SayText", 3, Say(full, channel: 5))));
        harness.Tick();

        var seen = new List<(byte[] Utf8, byte Channel)>();
        foreach (ref readonly var c in harness.Api.Commands<SayText>())
        {
            seen.Add((c.Value.Text.Utf8.ToArray(), c.Value.Channel));
        }

        Assert.That(seen, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(seen[0].Utf8, Is.EqualTo(expected), "the text decoded byte for byte");
            Assert.That(seen[0].Channel, Is.EqualTo(3), "the field AFTER the text decoded, so the length prefix was right");

            // Empty is a value: it arrives as zero bytes, and what follows it still lands.
            Assert.That(seen[1].Utf8, Is.Empty);
            Assert.That(seen[1].Channel, Is.EqualTo(4));

            Assert.That(seen[2].Utf8, Has.Length.EqualTo(Utf8Text256.Capacity), "text at the declared cap arrives whole");
            Assert.That(seen[2].Channel, Is.EqualTo(5));
        });
    }

    /// <summary>
    /// The 64-byte inline type binds as the 256-byte one does — its capacity read from the type, its layout checked — so a command carries a name and a
    /// text side by side under the command ceiling, each decoded byte for byte.
    /// </summary>
    [Test]
    public void ACommandCarriesANameBesideItsText()
    {
        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        const string Name = "señor_ñandú";
        var text = new string('x', Utf8Text256.Capacity);
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1u,
            ("TellText", 1, new RecordValues { ["To"] = FieldValue.Of(Name), ["Text"] = FieldValue.Of(text) })));
        harness.Tick();

        var seen = new List<(byte[] To, byte[] Text)>();
        foreach (ref readonly var c in harness.Api.Commands<TellText>())
        {
            seen.Add((c.Value.To.Utf8.ToArray(), c.Value.Text.Utf8.ToArray()));
        }

        Assert.That(seen, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(seen[0].To, Is.EqualTo(System.Text.Encoding.UTF8.GetBytes(Name)), "the name decoded byte for byte, multi-byte characters included");
            Assert.That(seen[0].Text, Has.Length.EqualTo(Utf8Text256.Capacity), "the text after it arrived whole, at its cap");
        });
    }

    /// <summary>
    /// A str on a field that cannot hold one is refused at declaration, and the refusal names the type to use.
    /// </summary>
    /// <remarks>
    /// <b>At Start, not at the first message.</b> A binder that shrugged here would leave a command whose text silently
    /// never arrives — the field zeroed for ever, discovered by whoever is reading the chat. The message has to name a
    /// type the caller can reach for, because "not supported" leaves them to guess what is.
    /// </remarks>
    [Test]
    public void AStrOnAFieldThatCannotHoldOneIsRefusedWithTheTypeToUse()
    {
        var registry = new SubscriptionsRegistry();
        registry.Command<SayWrongType>(c => c.Field(t => t.Text, Codec.Str(Utf8Text256.Capacity)));
        registry.Freeze();

        var error = Assert.Throws<InvalidOperationException>(() => Bind(registry));
        Assert.Multiple(() =>
        {
            Assert.That(error.Message, Does.Contain("SayWrongType.Text"));
            Assert.That(error.Message, Does.Contain(nameof(Utf8Text256)), "the refusal says what to use, not only what is wrong");
        });
    }

    /// <summary>
    /// A str whose declared cap EXCEEDS its field's capacity is refused: the wire must never admit more than the struct can hold.
    /// </summary>
    /// <remarks>
    /// Only this direction is unsafe. The wire would accept up to its own cap and the store keep up to its own, so a message
    /// between the two is truncated on arrival — the silent corruption the text type refuses everywhere else. A cap SMALLER
    /// than the capacity is the opposite case and is allowed; see the test below.
    /// </remarks>
    [Test]
    public void AStrWhoseCapExceedsItsFieldIsRefused()
    {
        var registry = new SubscriptionsRegistry();
        registry.Command<SayWrongCapacity>(c => c.Field(t => t.Text, Codec.Str(Utf8Text256.Capacity + 8)));
        registry.Freeze();

        var error = Assert.Throws<InvalidOperationException>(() => Bind(registry));
        Assert.Multiple(() =>
        {
            Assert.That(error.Message, Does.Contain((Utf8Text256.Capacity + 8).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.That(error.Message, Does.Contain(Utf8Text256.Capacity.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        });
    }

    /// <summary>
    /// A str whose cap is SMALLER than its field's capacity binds: the wire cap is then the tighter bound and nothing truncates.
    /// </summary>
    /// <remarks>
    /// This used to be refused, which made one storage size the engine's ingress policy: with a single inline text type, a
    /// 24-byte name field had to admit 256 bytes from every client on every message. Per-field caps are the knob the wire
    /// design names for ingress policy, and requiring equality took it away for no safety.
    /// </remarks>
    [Test]
    public void AStrCappedBelowItsFieldBinds()
    {
        var registry = new SubscriptionsRegistry();
        registry.Command<SayWrongCapacity>(c => c.Field(t => t.Text, Codec.Str(64)));
        registry.Freeze();

        Assert.DoesNotThrow(() => Bind(registry));
    }

    // ── request correlation (#1517) ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Runs <paramref name="body"/> with the profiler started and a ring observer attached, and returns the correlation instants it saw.</summary>
    private List<Typhon.Profiler.CorrelationInstantData> CaptureCorrelation(Action body)
    {
        using var observer = new Typhon.Engine.Tests.Profiler.TraceRingObserver(ResourceRegistry.Profiler, captureRawBytes: true);
        TyphonProfiler.AttachExporter(observer);
        TyphonProfiler.Start(ResourceRegistry.Profiler, new ProfilerSessionMetadata(systems: [], archetypes: [], componentTypes: [], workerCount: 0,
            baseTickRate: 60.0f, startTimestamp: Stopwatch.GetTimestamp(), stopwatchFrequency: Stopwatch.Frequency, startedUtc: DateTime.UtcNow));
        // Rings outlive a profiler session, so records an earlier test emitted can drain into this one: only what the body emitted counts.
        var from = Stopwatch.GetTimestamp();
        try
        {
            body();
        }
        finally
        {
            TyphonProfiler.Stop();
            TyphonProfiler.ResetForTests();
        }

        return observer.GetRecords()
            .Where(r => Typhon.Profiler.CorrelationInstantCodec.Covers(r.Kind))
            .Select(r => Typhon.Profiler.CorrelationInstantCodec.Decode(r.Bytes))
            .Where(r => r.Timestamp >= from)
            .ToList();
    }

    /// <summary>
    /// Spans a system opens while handling a command carry that command's causal id, derived from (session, drain tick, seq); a <c>break</c> leaves the
    /// last id in scope until the system body ends, where the scheduler's leave clears it.
    /// </summary>
    [Test]
    [Category("TelemetryGated")] // Correlation is off suite-wide; shard.py's T pass turns it on
    public void ASpanOpenedWhileHandlingACommandCarriesThatCommandsId()
    {
        Assume.That(TelemetryConfig.ProfilerCorrelationActive, Is.True, "needs TYPHON__CORRELATION__ENABLED=true (shard.py T pass)");

        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 10, Fire(1, 1)), ("FireAt", 11, Fire(1, 2)), ("FireAt", 12, Fire(1, 3))));
        harness.Tick();
        var tick = (uint)harness.Ingress.Buffers.Tick;

        var seen = new List<(ulong Hi, ulong Lo)>();
        CorrelationContext.EnterSystem(5);
        try
        {
            foreach (ref readonly var command in harness.Api.Commands<FireAt>())
            {
                using var span = TyphonEvent.BeginBTreeInsert();
                seen.Add((span.Header.TraceIdHi, span.Header.TraceIdLo));
                if (command.Seq == 11)
                {
                    break;
                }
            }

            using var afterBreak = TyphonEvent.BeginBTreeInsert();
            Assert.That(afterBreak.Header.TraceIdLo, Is.EqualTo(Typhon.Profiler.CorrelationInstantCodec.CommandCausalId(session.Value, tick, 11).Lo),
                "a loop left by break keeps its last command in scope until the body ends");
        }
        finally
        {
            // A failed assert must not leave this NUnit worker with a system and a cause in scope for the next test.
            CorrelationContext.LeaveSystem();
        }

        using (var nextSystem = TyphonEvent.BeginBTreeInsert())
        {
            Assert.That((nextSystem.Header.TraceIdHi, nextSystem.Header.TraceIdLo), Is.EqualTo((0UL, 0UL)), "the next system inherits nothing");
        }

        Assert.That(seen, Is.EqualTo(new[]
        {
            Typhon.Profiler.CorrelationInstantCodec.CommandCausalId(session.Value, tick, 10),
            Typhon.Profiler.CorrelationInstantCodec.CommandCausalId(session.Value, tick, 11),
        }));
    }

    /// <summary>
    /// With the profiler off and only the correlation switch on (#1729), a command loop still puts each command's causal id in scope for the
    /// application to read, a <c>break</c> keeps the last one until the system body ends, and the scheduler's leave clears it.
    /// </summary>
    [Test]
    [Category("CorrelationScopeGated")] // shard.py's X pass: correlation on, profiler off
    public void WithOnlyTheCorrelationSwitchOnACommandLoopScopesEachCommandsId()
    {
        Assume.That(CausalScope.IsActive, Is.True, "needs TYPHON__CORRELATION__ENABLED=true (shard.py X pass)");
        Assume.That(TelemetryConfig.ProfilerActive, Is.False, "needs TYPHON__PROFILER__ENABLED=false (shard.py X pass)");

        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 40, Fire(1, 1)), ("FireAt", 41, Fire(1, 2)), ("FireAt", 42, Fire(1, 3))));
        harness.Tick();
        var tick = (uint)harness.Ingress.Buffers.Tick;
        CausalId Of(ushort seq)
        {
            var (hi, lo) = Typhon.Profiler.CorrelationInstantCodec.CommandCausalId(session.Value, tick, seq);
            return new CausalId(hi, lo);
        }

        var seen = new List<CausalId>();
        CorrelationContext.EnterSystem(5);
        try
        {
            foreach (ref readonly var command in harness.Api.Commands<FireAt>())
            {
                seen.Add(CausalScope.Current);
                if (command.Seq == 41)
                {
                    break;
                }
            }

            Assert.That(CausalScope.Current, Is.EqualTo(Of(41)), "a loop left by break keeps its last command in scope until the body ends");
        }
        finally
        {
            CorrelationContext.LeaveSystem();
        }

        Assert.That(CausalScope.Current.IsNone, Is.True, "the next system inherits nothing");
        Assert.That(seen, Is.EqualTo(new[] { Of(40), Of(41) }));
    }

    /// <summary>
    /// A command loop run inside an enclosing scope (a staged write's restored cause, say) gives that scope back at the batch's end, instead of
    /// leaving the spans after the loop with no cause.
    /// </summary>
    [Test]
    [Category("TelemetryGated")]
    public void ACommandLoopInsideAScopeRestoresItAtTheBatchEnd()
    {
        Assume.That(TelemetryConfig.ProfilerCorrelationActive, Is.True);

        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();
        harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 30, Fire(1, 1)), ("FireAt", 31, Fire(1, 2))));
        harness.Tick();

        var outer = new CausalId(0x1234, 0x5678);
        CorrelationContext.EnterSystem(2);
        try
        {
            using (CausalScope.Enter(outer))
            {
                var count = 0;
                foreach (ref readonly var _ in harness.Api.Commands<FireAt>())
                {
                    Assert.That(CausalScope.Current, Is.Not.EqualTo(outer), "each command is in scope while it is handled");
                    count++;
                }

                Assert.That(count, Is.EqualTo(2));
                Assert.That(CausalScope.Current, Is.EqualTo(outer), "the enclosing scope is back after the loop");
            }
        }
        finally
        {
            CorrelationContext.LeaveSystem();
        }

        Assert.That(CausalScope.Current.IsNone, Is.True);
    }

    /// <summary>A command walks Received (transport) → Admitted (drain, with its tick) → Consumed (the reading system), in order.</summary>
    [Test]
    [Category("TelemetryGated")]
    public void ACommandRecordsItsReceptionAdmissionAndConsumption()
    {
        Assume.That(TelemetryConfig.ProfilerCorrelationActive, Is.True);

        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();
        uint tick = 0;

        var records = CaptureCorrelation(() =>
        {
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", 21, Fire(1, 1))));
            harness.Tick();
            tick = (uint)harness.Ingress.Buffers.Tick;
            CorrelationContext.EnterSystem(9);
            try
            {
                foreach (ref readonly var _ in harness.Api.Commands<FireAt>())
                {
                }
            }
            finally
            {
                CorrelationContext.LeaveSystem();
            }
        }).Where(r => r.Session == session.Value).ToList();

        Assert.That(records.Select(r => r.Kind), Is.EqualTo(new[]
        {
            Typhon.Profiler.TraceEventKind.IngressReceived, Typhon.Profiler.TraceEventKind.IngressAdmitted, Typhon.Profiler.TraceEventKind.CommandConsumed,
        }));
        Assert.Multiple(() =>
        {
            Assert.That(records.Select(r => r.Seq), Is.All.EqualTo((ushort)21));
            Assert.That(records[0].Timestamp, Is.LessThanOrEqualTo(records[1].Timestamp));
            Assert.That(records[1].Timestamp, Is.LessThanOrEqualTo(records[2].Timestamp));
            Assert.That(records[1].Tick, Is.EqualTo(tick), "admission carries the tick the command's id is derived from");
            Assert.That(records[0].WireIdx, Is.EqualTo(records[1].WireIdx));
            Assert.That(records[2].SysIdx, Is.EqualTo(9), "consumption names the system that read it");
        });
    }

    /// <summary>
    /// A command that ends before any system reads it is recorded as dropped with its reason, and never as received: a transport refusal, an unknown
    /// wire index, and an older command of a coalesced type that a newer one replaced in the tick's batch.
    /// </summary>
    [Test]
    [Category("TelemetryGated")]
    public void ACommandThatEndsBeforeASystemIsRecordedAsDroppedWithItsReason()
    {
        Assume.That(TelemetryConfig.ProfilerCorrelationActive, Is.True);

        using var harness = new Harness();
        var session = harness.Admit();
        harness.Tick();

        var records = CaptureCorrelation(() =>
        {
            // The commands first: the session's ring is leased by its first message, and the two raw records below go into it.
            harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("MoveIntent", 42, Move(1, 1, 1)), ("MoveIntent", 43, Move(2, 2, 2))));
            var row = harness.Ingress.RowOf(session);
            SubscriptionsIngress.Publish(row, SubscriptionsIngress.AckRecordMarker, 40, 1, [AckReasons.Forbidden]);
            SubscriptionsIngress.Publish(row, 0x7FF0, 41, 1, [0]);
            harness.Tick();
        }).Where(r => r.Session == session.Value).ToList();

        var dropped = records.Where(r => r.Kind == Typhon.Profiler.TraceEventKind.IngressDropped).ToDictionary(r => r.Seq, r => r.Reason);
        Assert.Multiple(() =>
        {
            Assert.That(dropped, Is.EqualTo(new Dictionary<ushort, Typhon.Profiler.IngressDropReason>
            {
                [40] = Typhon.Profiler.IngressDropReason.Rejected,
                [41] = Typhon.Profiler.IngressDropReason.Malformed,
                [42] = Typhon.Profiler.IngressDropReason.Coalesced,
            }));
            Assert.That(records.Any(r => r.Kind == Typhon.Profiler.TraceEventKind.IngressReceived && r.Seq == 40), Is.False,
                "a refusal is a drop, not a reception");
            Assert.That(records.Single(r => r.Kind == Typhon.Profiler.TraceEventKind.IngressAdmitted && r.Seq == 43), Is.Not.Null,
                "the newer command is the one admitted for the systems");
        });
    }

    /// <summary>A command the ring has no room for is recorded as dropped, with the ring-full reason.</summary>
    [Test]
    [Category("TelemetryGated")]
    public void ACommandAFullRingRefusesIsRecordedAsDropped()
    {
        Assume.That(TelemetryConfig.ProfilerCorrelationActive, Is.True);

        using var harness = new Harness(ringBytes: 256);
        var session = harness.Admit();
        harness.Tick();

        var records = CaptureCorrelation(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                harness.Ingress.OnCommands(session, Encode(harness.Plan, 1, ("FireAt", (ushort)i, Fire(1, (uint)i))));
            }
        }).Where(r => r.Session == session.Value).ToList();

        var dropped = records.Where(r => r.Kind == Typhon.Profiler.TraceEventKind.IngressDropped).ToList();
        Assert.That(dropped, Has.Count.EqualTo(harness.Ingress.RowOf(session).DroppedCommands));
        Assert.That(dropped.Select(r => r.Reason), Is.All.EqualTo(Typhon.Profiler.IngressDropReason.RingFull));
        Assert.That(records.Count(r => r.Kind == Typhon.Profiler.TraceEventKind.IngressReceived) + dropped.Count, Is.EqualTo(100));
    }
}
