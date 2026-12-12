using System;
using System.Collections.Generic;
using System.Threading;
using Typhon.Profiler;

namespace Typhon.Engine;

/// <summary>
/// Static lifecycle façade for the Tracy-style profiler. Manages the consumer drain thread, the per-exporter consume threads, and the exporter list.
/// </summary>
/// <remarks>
/// <para>
/// <b>Start/Stop semantics:</b> idempotent. Calling <see cref="Start"/> on an already-running profiler is a no-op (does NOT throw). Calling
/// <see cref="Stop"/> on a stopped profiler is also a no-op. This avoids brittle test setup and accommodates restart-after-crash patterns.
/// </para>
/// <para>
/// <b>Producer gate vs lifecycle:</b> <see cref="Start"/> does NOT enable the producer hot path. The producer gate is
/// <see cref="TelemetryConfig.ProfilerActive"/>, which is set once at <see cref="TelemetryConfig"/> class load from the config file. If
/// <c>ProfilerActive == false</c>, calling <see cref="Start"/> is harmless but no events will ever be emitted. If <c>ProfilerActive == true</c>,
/// events accumulate in slot ring buffers regardless of whether the profiler is started — until <see cref="Start"/> is called there's just no consumer
/// to drain them, so eventually the producers see drops.
/// </para>
/// <para>
/// <b>Exporter mutation:</b> <see cref="AttachExporter"/>/<see cref="DetachExporter"/> are only valid while the profiler is stopped. Attempting to
/// mutate the exporter list while running throws <see cref="InvalidOperationException"/> — concurrent mutation would race the consumer thread reading
/// the list during fan-out.
/// </para>
/// <para>
/// <b>Threading model:</b> Start/Stop are serialized on a static lock. The consumer thread runs on its own (managed by
/// <see cref="ProfilerConsumerThread"/>'s <see cref="HighResolutionTimerServiceBase"/> base). One dedicated OS thread per attached exporter runs
/// <c>foreach (batch in exporter.Queue.GetConsumingEnumerable) { ProcessBatch; Release; }</c> until CompleteAdding signals shutdown.
/// </para>
/// </remarks>
public static class TyphonProfiler
{
    private static readonly Lock LifecycleLock = new();
    private static readonly List<IProfilerExporter> Exporters = new();
    private static ProfilerConsumerThread Consumer;
    private static Thread[] ExporterThreads;
    private static CancellationTokenSource ExporterCts;
    private static GcTracingHost GcTracing;
    private static Typhon.Engine.Profiler.ISchedulingPump EtwSchedulingPumpInstance;
    private static bool Running;

    // Process-exit safety net — fields are non-null while hooks are wired (Running == true). Both invoke Stop()
    // best-effort; Stop is idempotent so a double-fire (host called Stop and ProcessExit also fired) is harmless.
    private static EventHandler SProcessExitHandler;
    private static UnhandledExceptionEventHandler SUnhandledExceptionHandler;

    // Teardown action the safety-net hooks invoke instead of a bare Stop() — set by Start, cleared by Stop. See the
    // processExitTeardown parameter of Start. Null means "just call Stop()".
    private static Action SProcessExitTeardown;

    /// <summary>True while the profiler consumer thread is running.</summary>
    public static bool IsRunning
    {
        get
        {
            lock (LifecycleLock)
            {
                return Running;
            }
        }
    }

    /// <summary>
    /// Managed thread id of whichever thread called <see cref="Start"/>. The host's bootstrap flow is the
    /// canonical "main" thread for the viewer. Zero while the profiler is stopped. Read by
    /// <c>ThreadSlotRegistry.AssignClaim</c> to tag the corresponding slot's <c>ThreadKind</c>.
    /// </summary>
    public static int MainThreadId { get; private set; }

    /// <summary>
    /// Attach an exporter. Must be called before <see cref="Start"/> — attaching while running throws. An exporter belongs to one session: <see
    /// cref="Stop"/> disposes
    /// and detaches it, so a next session attaches a new instance.
    /// </summary>
    public static void AttachExporter(IProfilerExporter exporter)
    {
        ArgumentNullException.ThrowIfNull(exporter);
        lock (LifecycleLock)
        {
            if (Running)
            {
                throw new InvalidOperationException("Cannot attach an exporter while the profiler is running. Call Stop() first, attach, then Start() again.");
            }
            Exporters.Add(exporter);
        }
    }

    /// <summary>
    /// Detach an exporter attached to a session that has not started. Must be called while the profiler is stopped. Returns <c>true</c> if the exporter
    /// was found and
    /// removed; after <see cref="Stop"/> there is nothing to detach.
    /// </summary>
    public static bool DetachExporter(IProfilerExporter exporter)
    {
        ArgumentNullException.ThrowIfNull(exporter);
        lock (LifecycleLock)
        {
            if (Running)
            {
                throw new InvalidOperationException("Cannot detach an exporter while the profiler is running. Call Stop() first, detach, then Start() again.");
            }
            return Exporters.Remove(exporter);
        }
    }

    /// <summary>
    /// Start the profiler consumer thread and all attached exporter threads. Idempotent — calling on an already-running profiler is a no-op.
    /// </summary>
    /// <remarks>
    /// <b>Low-level entry point.</b> Most hosts never call this — the runtime self-wires the profiler from configuration via
    /// <c>ProfilerBootstrap</c> (issue #332). This overload stays <c>internal</c> for metadata-explicit consumers that have no
    /// <see cref="TyphonRuntime"/> to derive a session from (the exporter integration tests, <c>Typhon.IOProfileRunner</c>).
    /// </remarks>
    /// <param name="parent">Resource-tree parent for the consumer thread. Typically <c>registry.Profiler</c>.</param>
    /// <param name="metadata">Static session description passed to each exporter's <see cref="IProfilerExporter.Initialize"/>.</param>
    /// <param name="options">Tunable parameters. <c>null</c> uses defaults (1 ms cadence, 4-deep queues, 8 KB merge buffer).</param>
    /// <param name="processExitTeardown">
    /// Optional teardown action invoked by the process-exit / unhandled-exception safety net <i>instead of</i> a bare <see cref="Stop"/>.
    /// <c>ProfilerBootstrap</c> passes its full teardown here (CPU-sampler stop + <see cref="Stop"/>) so the trace —
    /// including events emitted during host/engine teardown — is finalised correctly without the host stopping the profiler explicitly.
    /// <c>null</c> falls back to <see cref="Stop"/>.
    /// </param>
    internal static void Start(IResource parent, ProfilerSessionMetadata metadata, ProfilerOptions options = null, Action processExitTeardown = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(metadata);

        lock (LifecycleLock)
        {
            if (Running)
            {
                return; // idempotent
            }

            options ??= new ProfilerOptions();
            options.Validate();

            // #614: rebase everything that measures "this capture's window" — the live-engine high-water mark (D-9) and the TSN/tick window (D-5). This belongs
            // here, at the one point every host passes through to begin a capture. Doing it in ProfilerSessionMetadataBuilder instead would silently skip every
            // host that hand-builds its metadata (the exporter integration tests, Typhon.IOProfileRunner), and those captures would inherit an unrelated
            // engine's counters — reporting a multi-engine trace, or a tick count, that has nothing to do with them.
            ArchetypeRegistry.ResetLiveEngineHighWater();
            ProfilerCaptureCounters.BeginCapture(metadata.TsnAtStart, metadata.TickAtStart);

            // Allocate the spillover ring pool if a host helper (ProfilerLauncher.EnableTelemetryGateIfActive)
            // didn't already do so. Idempotent on the IsInitialized check — if the pool is already up (because the
            // host opened it earlier so events emitted during bridge construction could chain into it), keep it.
            // Stop keeps the pool's rings for the next Start of the same size (SpilloverRingPool's remarks). Default config: 8 × 16 MiB = 128 MiB.
            if (!SpilloverRingPool.IsInitialized)
            {
                SpilloverRingPool.Initialize(options.SpilloverBufferCount, options.SpilloverBufferSizeBytes);
            }
            else
            {
                // The module initialiser's pool is lazy; a running session pre-allocates it so no producer allocates on its overflow path.
                SpilloverRingPool.EnsureAllocated();
            }

            // Snapshot the exporter list so the consumer iterates a stable instance even if a future API ever allows live mutation.
            var exporterSnapshot = new List<IProfilerExporter>(Exporters);

            // Initialize each exporter BEFORE the consumer starts producing batches.
            foreach (var exporter in exporterSnapshot)
            {
                exporter.Initialize(metadata);
            }

            // Spawn one OS thread per exporter to drain its queue. They block on GetConsumingEnumerable until CompleteAdding is called.
            ExporterCts = new CancellationTokenSource();
            var exporterToken = ExporterCts.Token;   // captured here: a Stop right after this Start nulls the static before these threads run
            ExporterThreads = new Thread[exporterSnapshot.Count];
            for (var i = 0; i < exporterSnapshot.Count; i++)
            {
                var exporter = exporterSnapshot[i];
                ExporterThreads[i] = new Thread(() => ExporterConsumeLoop(exporter, exporterToken))
                {
                    IsBackground = true,
                    Name = $"TyphonProfilerExporter[{exporter.Name}]"
                };
                ExporterThreads[i].Start();
            }

            // Build and start the consumer drain thread. HighResolutionTimerServiceBase.Start spawns the timer thread.
            Consumer = new ProfilerConsumerThread(parent, options, exporterSnapshot);
            try
            {
                Consumer.Start();
            }
            catch
            {
                // Its constructor attached it; a consumer that never ran must not keep the reaper off for the life of the process.
                Consumer.StopTimer();
                Consumer.Detach();
                Consumer = null;
                throw;
            }

            // Opt-in .NET runtime GC tracing. The host is only constructed when configuration explicitly enabled it — no cost otherwise.
            if (TelemetryConfig.ProfilerGcTracingActive)
            {
                GcTracing = new GcTracingHost();
                GcTracing.Start();
            }

            // Opt-in OS thread scheduling tracing (Windows-only, requires admin). Started after the consumer is up so/ events emitted by the pump (one record
            // per ON-CPU slice for Typhon-registered threads) flow through the normal SPSC ring → consumer → exporter pipeline. The pump short-circuits with
            // a stderr warning on non-Windows or when the NT Kernel Logger can't be opened (insufficient privileges or another tool owns it).
            if (TelemetryConfig.RuntimeThreadSchedulingActive)
            {
                // #409: the ETW pump lives in the optional Typhon.Diagnostics assembly (TraceEvent is AOT-hostile). An unregistered provider is
                // reported and skipped, exactly as the pump itself already did on non-Windows or without the NT Kernel Logger privileges.
                var pumpFactory = Typhon.Engine.Profiler.TyphonDiagnosticsHooks.SchedulingPumpFactory;
                if (pumpFactory == null)
                {
                    Console.Error.WriteLine(
                        "[Typhon] ThreadScheduling: no OS scheduling provider is registered; thread-scheduling tracing skipped. Reference the "
                        + "Typhon.Diagnostics assembly and call TyphonDiagnostics.Enable() at start-up to enable it (not available in Native AOT builds).");
                }
                else
                {
                    EtwSchedulingPumpInstance = pumpFactory();
                    EtwSchedulingPumpInstance.Start();
                }
            }

            // Snapshot the host's bootstrap thread id so AssignClaim can tag its slot with ThreadKind.Main.
            // Set BEFORE Running flips so the first emit-from-this-thread (which can happen synchronously inside
            // the consumer/exporter Init paths above is in theory possible — defensive) sees a populated id.
            MainThreadId = Environment.CurrentManagedThreadId;

            // Reset per-session producer state for Query Definition Export (#342): the source-string interner and
            // the "have we described this query identity yet" tracker. Multi-session hosts (tests, restart-after-crash)
            // must start each session with a clean slate so identity → ID mappings are consistent within one trace.
            QuerySourceStringInterner.Reset();
            QueryDefinitionDescribeTracker.Reset();

            Running = true;

            // Hand the safety-net hooks their teardown action (full bootstrap teardown, or bare Stop when null).
            SProcessExitTeardown = processExitTeardown;

            // Register process-exit safety net under the lock so paired Unregister in Stop sees the same instances.
            // If the host (Godot _ExitTree, console Main exit, ASP.NET host shutdown, …) forgets to call Stop, the
            // CLR's ProcessExit / UnhandledException paths will run it for us so attached exporters get a chance to
            // emit their Shutdown signal before the socket dies.
            RegisterProcessExitHooks();
        }
    }

    /// <summary>
    /// Wire <see cref="AppDomain.ProcessExit"/> + <see cref="AppDomain.UnhandledException"/> handlers that call <see cref="Stop"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What ProcessExit catches:</b> normal Main return, <see cref="Environment.Exit"/>, console window close, Ctrl+C in console apps,
    /// Godot's window close (which fires <c>_ExitTree</c> first; this is just a fallback if the host forgets to call Stop). On Linux/macOS
    /// SIGTERM/SIGINT are surfaced through ProcessExit too.
    /// </para>
    /// <para>
    /// <b>What it does NOT catch:</b> <c>TerminateProcess</c> / <c>taskkill /F</c> / <c>SIGKILL</c>, <c>StackOverflowException</c>, access
    /// violations, FailFast — the OS reaps the process and no managed code runs. The workbench's reconnect-loop policy is the only thing
    /// that helps in those scenarios.
    /// </para>
    /// <para>
    /// <b>Budget:</b> the CLR caps ProcessExit handlers at ~2 s. <see cref="Stop"/> normally completes well within that on a quiet engine,
    /// but if the consumer's final drain or an exporter thread hangs we may get cut short — at which point the kernel's TCP teardown
    /// closes the socket without a Shutdown frame. Best-effort by design.
    /// </para>
    /// </remarks>
    private static void RegisterProcessExitHooks()
    {
        if (SProcessExitHandler != null)
        {
            return; // already registered (lock-protected, but be defensive)
        }

        SProcessExitHandler = (_, _) =>
        {
            try { (SProcessExitTeardown ?? Stop)(); }
            catch
            {
                // Process is exiting — nothing useful to do with the exception.
            }
        };
        SUnhandledExceptionHandler = (_, args) =>
        {
            // Only run on terminating exceptions. Non-terminating UnhandledException (rare on .NET 6+) means the
            // process keeps going and we shouldn't tear down the profiler.
            if (!args.IsTerminating)
            {
                return;
            }

            try
            {
                (SProcessExitTeardown ?? Stop)();
            }
            catch
            {
                // ignored
            }
        };

        AppDomain.CurrentDomain.ProcessExit += SProcessExitHandler;
        AppDomain.CurrentDomain.UnhandledException += SUnhandledExceptionHandler;
    }

    /// <summary>Mirror of <see cref="RegisterProcessExitHooks"/> — call from <see cref="Stop"/> so the CLR doesn't keep references to disposed state.</summary>
    private static void UnregisterProcessExitHooks()
    {
        if (SProcessExitHandler != null)
        {
            AppDomain.CurrentDomain.ProcessExit -= SProcessExitHandler;
            SProcessExitHandler = null;
        }
        if (SUnhandledExceptionHandler != null)
        {
            AppDomain.CurrentDomain.UnhandledException -= SUnhandledExceptionHandler;
            SUnhandledExceptionHandler = null;
        }
    }

    /// <summary>
    /// Stop the profiler. Performs a final drain pass, signals all exporter queues to complete, joins all threads, then calls
    /// <see cref="IProfilerExporter.Flush"/> + <see cref="IDisposable.Dispose"/> on each attached exporter. Idempotent.
    /// </summary>
    public static void Stop()
    {
        ProfilerConsumerThread consumerToTearDown;
        Thread[] exporterThreadsToJoin;
        CancellationTokenSource ctsToCancel;
        List<IProfilerExporter> exportersToFlush;
        GcTracingHost gcTracingToDispose;
        Typhon.Engine.Profiler.ISchedulingPump etwPumpToDispose;

        lock (LifecycleLock)
        {
            if (!Running)
            {
                return;
            }

            consumerToTearDown = Consumer;
            exporterThreadsToJoin = ExporterThreads;
            ctsToCancel = ExporterCts;
            exportersToFlush = consumerToTearDown.Exporters;
            gcTracingToDispose = GcTracing;

            // An exporter belongs to one session: Stop disposes it below, and left here it would be initialized again by the next Start, truncating the
            // trace it wrote.
            Exporters.Clear();
            etwPumpToDispose = EtwSchedulingPumpInstance;

            Consumer = null;
            ExporterThreads = null;
            ExporterCts = null;
            GcTracing = null;
            EtwSchedulingPumpInstance = null;
            Running = false;
            MainThreadId = 0;

            // Detach the safety-net hooks now that we've taken responsibility for the rest of teardown — both
            // for normal Stop callers and for the ProcessExit handler reentering itself (Stop is idempotent so a
            // second call from the handler bails at the !Running check above, but unregistering also keeps the
            // AppDomain from holding stale delegate references after a Start/Stop/Start cycle).
            UnregisterProcessExitHooks();
            SProcessExitTeardown = null;
        }

        // Detach GC tracing first so the CLR stops delivering events before we start tearing down the consumer side.
        // Stop() drains the ingestion thread's final records into the ring so the consumer's FinalDrainAndComplete picks them up.
        gcTracingToDispose?.Dispose();

        // Stop the ETW pump before the consumer drains: disposing the session unblocks Process() so the pump thread exits cleanly, and any in-flight cswitch
        // records already in the pump's ring buffer get picked up by the FinalDrainAndComplete pass below. The Dispose call blocks on the pump thread's Join
        // (capped at 2s).
        etwPumpToDispose?.Dispose();

        // ── Tear-down outside the lock so blocked operations don't deadlock with future Start/Stop callers ──

        // 1. Stop the timer loop WITHOUT disposing the consumer. After this returns, no timer-driven DrainAndFanOut can be running, so the final
        //    drain in step 2 has exclusive access to _mergeScratch / _offsets. Keeping the object alive means the final drain runs against fully
        //    initialized state instead of relying on "Dispose happened to not null these fields" brittleness.
        consumerToTearDown.StopTimer();

        // 2. Final drain + signal exporter queues to complete.
        consumerToTearDown.FinalDrainAndComplete();

        // Snapshot the exporter-queue drop count now, while the exporter list is still accessible.
        long exporterDrops = 0;
        foreach (var exporter in exportersToFlush)
        {
            exporterDrops += exporter.Queue.DroppedBatches;
        }
        STotalDroppedExporterBatches = exporterDrops;
        TotalBatchesFannedOut = consumerToTearDown.BatchesFannedOut;
        TotalRecordsFannedOut = consumerToTearDown.RecordsFannedOut;
        FinalDrainPasses = consumerToTearDown.FinalDrainPasses;
        FinalDrainZeroProgressPasses = consumerToTearDown.FinalDrainZeroProgressPasses;
        FinalDrainPendingBytes = consumerToTearDown.FinalDrainPendingBytes;
        SSlotStateDump = ProfilerConsumerThread.DumpSlotStates();

        // 3. Now dispose the consumer — timer is already stopped, so Dispose just runs the managed-resource cleanup + resource-tree deregistration.
        consumerToTearDown.Dispose();

        // 4. Wait for exporter threads to finish processing the tail.
        foreach (var t in exporterThreadsToJoin)
        {
            if (!t.Join(TimeSpan.FromSeconds(5)))
            {
                // Exporter is stuck — cancel the token to force the foreach loop to exit and try once more.
                ctsToCancel.Cancel();
                t.Join(TimeSpan.FromSeconds(1));
            }
        }

        ctsToCancel.Dispose();

        // Snapshot the first FileExporter's processed counters — captures how many batches/records actually made it to disk.
        // Compare against <see cref="TotalBatchesFannedOut"/> to see if records were lost between fan-out and file-write.
        foreach (var exporter in exportersToFlush)
        {
            if (exporter is FileExporter fe)
            {
                FirstExporterBatchesProcessed = fe.BatchesProcessed;
                FirstExporterRecordsProcessed = fe.RecordsProcessed;
                break;
            }
        }

        // 4. Flush + dispose each exporter on the calling thread.
        foreach (var exporter in exportersToFlush)
        {
            try { exporter.Flush(); } catch { /* swallow flush errors during shutdown */ }
            try { exporter.Dispose(); } catch { /* swallow dispose errors during shutdown */ }
        }

        // 5. Snapshot spillover-pool stats BEFORE Shutdown clears the pool — these counters survive Shutdown but
        // resetting them on the next Initialize would lose post-mortem visibility.
        SpilloverPoolAcquiredCount = SpilloverRingPool.AcquiredCount;
        SpilloverPoolExhaustedCount = SpilloverRingPool.ExhaustedCount;

        // 6. Collapse every slot's spillover chain back to its primary ring, returning all in-flight spillovers to
        // the pool BEFORE we drop the pool. Without this, chains would still reference rings that no longer
        // belong to any pool, and a subsequent Start() would allocate a fresh pool while the orphans linger.
        ThreadSlotRegistry.CollapseAllChainsToPrimary();
        SpilloverRingPool.Shutdown();

        // 7. Only now may a dead thread's slot be freed without a consumer: nothing drains and no chain is being collapsed.
        consumerToTearDown.Detach();
    }

    /// <summary>
    /// Loop body for each exporter's dedicated thread. Drains the queue via the blocking enumerator until <c>CompleteAdding</c> is called or the
    /// cancellation token fires. Each batch is processed and then released so the pool refcount stays balanced.
    /// </summary>
    private static void ExporterConsumeLoop(IProfilerExporter exporter, CancellationToken ct)
    {
        try
        {
            foreach (var batch in exporter.Queue.GetConsumingEnumerable(ct))
            {
                try
                {
                    exporter.ProcessBatch(batch);
                }
                catch
                {
                    // Swallow per-batch exporter errors so one bad batch doesn't kill the whole exporter thread.
                    // Future: log via [LoggerMessage] once profiler logging is in place.
                    //
                    // Unfiltered on purpose, and it is what keeps the outer ObjectDisposedException catch honest: an exporter whose own sink is disposed —
                    // a closed TcpExporter socket, a disposed FileStream — raises ObjectDisposedException from HERE, and that is a per-batch exporter
                    // failure, not an abandoned queue. Netting it here means the outer catch only ever sees the enumerator's, so the counter it publishes
                    // diagnoses the one condition it names.
                }
                finally
                {
                    batch.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown via the cancellation token — exit silently.
        }
        catch (ObjectDisposedException)
        {
            // The exporter's queue was disposed under this thread: a host disposed an exporter between attaching it and starting. Caught rather than left
            // to propagate
            // because this is a background thread with no owner: an unhandled exception here does not fail an operation, it terminates the PROCESS. The
            // count is
            // published so the condition is survivable without being silent.
            Interlocked.Increment(ref SExporterThreadsAbandoned);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Diagnostics
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>Total events dropped across all slots due to ring-buffer overflow.</summary>
    public static long TotalDroppedEvents => TyphonEvent.TotalDroppedEvents;

    /// <summary>
    /// <see cref="TotalDroppedEvents"/> broken down by <see cref="TraceEventKind"/>: which events overflow their ring, and so which buffer to grow. Read it
    /// after <see cref="Stop"/>; the per-ring counters are written lock-free by the producer threads.
    /// </summary>
    /// <remarks>
    /// Spans only. Dropped instants (tick and phase markers, GC, memory, ...) count in <see cref="TotalDroppedEvents"/> but not here, so the values can sum
    /// to less than the total; the gap is the instants dropped.
    /// </remarks>
    public static IReadOnlyDictionary<TraceEventKind, long> DroppedEventsByKind => TyphonEvent.DroppedEventsByKind;

    /// <summary>
    /// Snapshot of total exporter-queue drops captured at <see cref="Stop"/> time (before the exporter list is cleared). Non-zero
    /// means the consumer produced batches faster than the exporter could drain them — events made it past the producer ring but
    /// didn't reach the sink (file / TCP wire). Distinct from <see cref="TotalDroppedEvents"/> which is producer-side ring overflow.
    /// Read AFTER <see cref="Stop"/> for post-mortem diagnostics.
    /// </summary>
    public static long TotalDroppedExporterBatches => STotalDroppedExporterBatches;
    private static long STotalDroppedExporterBatches;

    /// <summary>
    /// Exporter consume threads that exited because their queue had already been disposed. Non-zero means a host attached an exporter, stopped the profiler,
    /// disposed that exporter and started again without detaching it — the thread this session spawned over it had nothing to drain. Process-lifetime total.
    /// </summary>
    public static long ExporterThreadsAbandoned => Volatile.Read(ref SExporterThreadsAbandoned);
    private static long SExporterThreadsAbandoned;

    /// <summary>Diagnostic: batches/records the consumer fanned out (snapshot at Stop).</summary>
    public static long TotalBatchesFannedOut { get; private set; }
    /// <summary>Diagnostic: total records the consumer fanned out to exporters (snapshot at <see cref="Stop"/>).</summary>
    public static long TotalRecordsFannedOut { get; private set; }

    /// <summary>Diagnostic: batches/records the FIRST attached exporter actually processed (snapshot at Stop).</summary>
    public static long FirstExporterBatchesProcessed { get; private set; }
    /// <summary>Diagnostic: records the first attached exporter actually processed (snapshot at <see cref="Stop"/>).</summary>
    public static long FirstExporterRecordsProcessed { get; private set; }

    /// <summary>Diagnostic: how many final-drain passes ran before the consumer's <c>AllSlotsEmpty</c> returned true.</summary>
    public static long FinalDrainPasses { get; private set; }
    /// <summary>Diagnostic: how many final-drain passes drained zero bytes before the loop gave up (snapshot at <see cref="Stop"/>).</summary>
    public static long FinalDrainZeroProgressPasses { get; private set; }

    /// <summary>Diagnostic: bytes still pending across all producer rings when the final drain stopped (snapshot at <see cref="Stop"/>). Non-zero means tail records were lost.</summary>
    public static long FinalDrainPendingBytes { get; private set; }

    /// <summary>Snapshot of total spillover-buffer acquires across the session, captured at <see cref="Stop"/> time. Each acquire corresponds to one chain-extension on a slot's overflow.</summary>
    public static long SpilloverPoolAcquiredCount { get; private set; }

    /// <summary>Snapshot of total spillover-pool exhaustions captured at <see cref="Stop"/> time — overflow events that found the pool empty and fell back to the drop path. Non-zero means the configured <c>SpilloverBufferCount</c> was undersized for the workload.</summary>
    public static long SpilloverPoolExhaustedCount { get; private set; }

    /// <summary>Diagnostic: multi-line per-slot state dump captured at <see cref="Stop"/>, or <c>"(not captured)"</c> when no snapshot was taken.</summary>
    public static string SlotStateDump => SSlotStateDump ?? "(not captured)";
    private static string SSlotStateDump;

    /// <summary>Number of slots currently claimed.</summary>
    public static int ActiveSlotCount => TyphonEvent.ActiveSlotCount;

    /// <summary>
    /// Reset the profiler's static state. Tests only — must not be called while the profiler is running on production traffic.
    /// </summary>
    internal static void ResetForTests()
    {
        lock (LifecycleLock)
        {
            if (Running)
            {
                throw new InvalidOperationException("Stop the profiler before resetting test state.");
            }
            Exporters.Clear();
        }
    }
}
