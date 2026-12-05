using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Serilog;
using System;
using System.Collections.Generic;
using System.Threading;

namespace Typhon.Engine.Tests;

/// <summary>
/// Tests verifying that exhaustion policies are enforced at real resource boundaries:
/// TransactionPool (FailFast), ChunkBasedSegment (FailFast), and ResourceNode metadata.
/// </summary>
[TestFixture]
class ExhaustionPolicyTests : TestBase<ExhaustionPolicyTests>
{
    private const int TestMaxActiveTransactions = 3;

    #region TransactionPool FailFast Enforcement

    [Test]
    public void TransactionPool_ExceedsLimit_ThrowsResourceExhaustedException()
    {
        using var scope = ServiceProvider.CreateScope();
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);

        var transactions = new List<Transaction>();
        try
        {
            // Create up to the limit — all should succeed
            for (int i = 0; i < TestMaxActiveTransactions; i++)
            {
                transactions.Add(dbe.CreateQuickTransaction());
            }

            // One more should throw
            var ex = Assert.Throws<ResourceExhaustedException>(() =>
            {
#pragma warning disable TYPHON004 // Expected to throw before returning
                dbe.CreateQuickTransaction();
#pragma warning restore TYPHON004
            });

            Assert.That(ex.ResourcePath, Is.EqualTo("Data/TransactionChain/CreateTransaction"));
            Assert.That(ex.ResourceType, Is.EqualTo(ResourceType.Service));
            Assert.That(ex.CurrentUsage, Is.EqualTo(TestMaxActiveTransactions));
            Assert.That(ex.Limit, Is.EqualTo(TestMaxActiveTransactions));
            Assert.That(ex.Utilization, Is.EqualTo(1.0));
            Assert.That(ex.ErrorCode, Is.EqualTo(TyphonErrorCode.ResourceExhausted));
            Assert.That(ex.IsTransient, Is.True);
        }
        finally
        {
            foreach (var t in transactions)
            {
                t.Rollback();
                t.Dispose();
            }
        }
    }

    [Test]
    [Category("Sensitive")] // pool-recovery timing — flaky under parallel CPU load; runs in the gate's serial quiet pass
    public void TransactionPool_RecoveryAfterDispose_AllowsNewTransaction()
    {
        using var scope = ServiceProvider.CreateScope();
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);

        var transactions = new List<Transaction>();
        try
        {
            // Fill to capacity
            for (int i = 0; i < TestMaxActiveTransactions; i++)
            {
                transactions.Add(dbe.CreateQuickTransaction());
            }

            // Dispose one transaction (via rollback + dispose)
            var released = transactions[0];
            released.Rollback();
            released.Dispose();
            transactions.RemoveAt(0);

            // Should now succeed — slot freed
            transactions.Add(dbe.CreateQuickTransaction());

            Assert.That(dbe.TransactionChain.ActiveCount, Is.EqualTo(TestMaxActiveTransactions));
        }
        finally
        {
            foreach (var t in transactions)
            {
                t.Rollback();
                t.Dispose();
            }
        }
    }

    /// <summary>
    /// #1740: the limit holds under concurrent creation. With one slot left, four creators released together by a barrier admit exactly one; the check and
    /// the take used to be separate steps, and all four saw the free slot. Each round holds the winners on their own threads (transactions are
    /// thread-affine) until the round is counted.
    /// </summary>
    [Test]
    public void TransactionPool_ConcurrentCreatorsAtLastSlot_AdmitExactlyOne()
    {
        using var scope = ServiceProvider.CreateScope();
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);

        const int workerCount = 4;
        const int rounds = 30;
        var timeout = TimeSpan.FromSeconds(10);
        var held = new List<Transaction>();
        var barrier = new Barrier(workerCount + 1);
        var admitted = 0;
        Exception unexpected = null;
        var admittedPerRound = new int[rounds];
        var activePerRound = new int[rounds];
        var threads = new Thread[workerCount];
        try
        {
            for (int i = 0; i < TestMaxActiveTransactions - 1; i++)
            {
                held.Add(dbe.CreateReadOnlyTransaction());
            }

            for (int w = 0; w < workerCount; w++)
            {
                threads[w] = new Thread(() =>
                {
                    for (int r = 0; r < rounds; r++)
                    {
                        if (!barrier.SignalAndWait(timeout))
                        {
                            return;
                        }

                        Transaction tx = null;
                        try
                        {
                            tx = dbe.CreateReadOnlyTransaction();
                            Interlocked.Increment(ref admitted);
                        }
                        catch (ResourceExhaustedException)
                        {
                            // The refusal the limit owes the others.
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref unexpected, ex, null);
                        }

                        // Counted, then released: the winner holds its slot until the main thread has read the round.
                        if (!barrier.SignalAndWait(timeout) || !barrier.SignalAndWait(timeout))
                        {
                            tx?.Dispose();
                            return;
                        }

                        tx?.Dispose();
                        if (!barrier.SignalAndWait(timeout))
                        {
                            return;
                        }
                    }
                }) { IsBackground = true, Name = $"Creator{w}" };
                threads[w].Start();
            }

            for (int r = 0; r < rounds; r++)
            {
                Assert.That(barrier.SignalAndWait(timeout), Is.True, "start barrier");
                Assert.That(barrier.SignalAndWait(timeout), Is.True, "result barrier");
                admittedPerRound[r] = Interlocked.Exchange(ref admitted, 0);
                activePerRound[r] = dbe.TransactionChain.ActiveCount;
                Assert.That(barrier.SignalAndWait(timeout), Is.True, "release barrier");
                Assert.That(barrier.SignalAndWait(timeout), Is.True, "disposed barrier");
            }

            foreach (var t in threads)
            {
                t.Join(timeout);
            }

            Assert.That(unexpected, Is.Null);
            Assert.That(admittedPerRound, Is.All.EqualTo(1), "one free slot admits one creator per round");
            Assert.That(activePerRound, Is.All.EqualTo(TestMaxActiveTransactions), "never more live than the limit");
            Assert.That(dbe.TransactionChain.ActiveCount, Is.EqualTo(TestMaxActiveTransactions - 1));
        }
        finally
        {
            foreach (var t in held)
            {
                t.Dispose();
            }
        }
    }

    /// <summary>
    /// #1740, staged: a creator held between its reservation and the building of its transaction already owns the last slot, so a second creator is
    /// refused while the first is not yet in the chain. Taken by a later increment, as before, the slot was still free at that point.
    /// </summary>
    [Test]
    public void TransactionPool_SlotIsTakenAtReservation_BeforeTheTransactionIsBuilt()
    {
        using var scope = ServiceProvider.CreateScope();
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);

        var timeout = TimeSpan.FromSeconds(10);
        var held = new List<Transaction>();
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Thread creator = null;
        Exception creatorFailure = null;
        try
        {
            for (int i = 0; i < TestMaxActiveTransactions - 1; i++)
            {
                held.Add(dbe.CreateReadOnlyTransaction());
            }

            dbe.TransactionChain.ReservedSlotProbe = () =>
            {
                if (Thread.CurrentThread == creator)
                {
                    reached.Set();
                    release.Wait(timeout);
                }
            };

            creator = new Thread(() =>
            {
                try
                {
                    dbe.CreateReadOnlyTransaction().Dispose();
                }
                catch (Exception ex)
                {
                    creatorFailure = ex;
                }
            }) { IsBackground = true, Name = "HeldCreator" };
            creator.Start();
            Assert.That(reached.Wait(timeout), Is.True, "the creator reached its reserved-slot window");

            try
            {
#pragma warning disable TYPHON004 // Expected to throw before returning
                Assert.Throws<ResourceExhaustedException>(() => dbe.CreateReadOnlyTransaction(), "the held creator owns the last slot");
#pragma warning restore TYPHON004
                Assert.That(dbe.TransactionChain.ActiveCount, Is.EqualTo(TestMaxActiveTransactions));
            }
            finally
            {
                release.Set();
                creator.Join(timeout);
            }

            Assert.That(creatorFailure, Is.Null);
            Assert.That(dbe.TransactionChain.ActiveCount, Is.EqualTo(TestMaxActiveTransactions - 1));
        }
        finally
        {
            dbe.TransactionChain.ReservedSlotProbe = null;
            foreach (var t in held)
            {
                t.Dispose();
            }
        }
    }

    /// <summary>
    /// #1744: a <see cref="DatabaseEngine.BeginBulkLoad"/> refused by the transaction limit leaves nothing behind — not the bulk gate (the retry used to
    /// report <see cref="BulkSessionAlreadyActiveException"/> for a session that was never returned), not the UoW registry slot its constructor took.
    /// </summary>
    [Test]
    public void BeginBulkLoad_RefusedAtTransactionLimit_ReleasesGateAndUow_RetrySucceeds()
    {
        using var scope = ServiceProvider.CreateScope();
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);

        var uowBaseline = dbe.UowRegistry.ActiveCount;
        var readers = new List<Transaction>();
        try
        {
            for (int i = 0; i < TestMaxActiveTransactions; i++)
            {
                readers.Add(dbe.CreateReadOnlyTransaction());
            }

#pragma warning disable TYPHON004 // Expected to throw before returning
            Assert.Throws<ResourceExhaustedException>(() => dbe.BeginBulkLoad());
            Assert.Throws<ResourceExhaustedException>(() => dbe.BeginBulkLoad(), "the second refusal is the limit again, not the gate");
#pragma warning restore TYPHON004
            Assert.That(dbe.UowRegistry.ActiveCount, Is.EqualTo(uowBaseline), "the refused session's UoW slot is released");
            Assert.That(dbe.TransactionChain.ActiveCount, Is.EqualTo(TestMaxActiveTransactions));
        }
        finally
        {
            foreach (var t in readers)
            {
                t.Dispose();
            }
        }

        using var session = dbe.BeginBulkLoad();
        Assert.That(session.IsClosed, Is.False);
    }

    #endregion

    #region ChunkBasedSegment Exception Type

    [Test]
    public void ThrowResourceExhausted_AllocateChunkPath_ThrowsCorrectType()
    {
        // The ChunkBasedSegment now calls ThrowHelper.ThrowResourceExhausted instead of
        // throwing InvalidOperationException. Verify the helper produces the correct exception.
        var ex = Assert.Throws<ResourceExhaustedException>(() =>
            ThrowHelper.ThrowResourceExhausted(
                "Storage/ChunkBasedSegment/AllocateChunk",
                ResourceType.Memory,
                100,
                100));

        Assert.That(ex.ResourcePath, Is.EqualTo("Storage/ChunkBasedSegment/AllocateChunk"));
        Assert.That(ex.ResourceType, Is.EqualTo(ResourceType.Memory));
        Assert.That(ex.CurrentUsage, Is.EqualTo(100));
        Assert.That(ex.Limit, Is.EqualTo(100));
        Assert.That(ex.ErrorCode, Is.EqualTo(TyphonErrorCode.ResourceExhausted));
    }

    [Test]
    public void ThrowResourceExhausted_AllocateChunksPath_ThrowsCorrectType()
    {
        // Same verification for the batch allocation path
        var ex = Assert.Throws<ResourceExhaustedException>(() =>
            ThrowHelper.ThrowResourceExhausted(
                "Storage/ChunkBasedSegment/AllocateChunks",
                ResourceType.Memory,
                50,
                50));

        Assert.That(ex.ResourcePath, Is.EqualTo("Storage/ChunkBasedSegment/AllocateChunks"));
        Assert.That(ex.ResourceType, Is.EqualTo(ResourceType.Memory));
        Assert.That(ex.CurrentUsage, Is.EqualTo(50));
        Assert.That(ex.Limit, Is.EqualTo(50));
    }

    #endregion

    #region ResourceNode ExhaustionPolicy Metadata

    [Test]
    public void ResourceNode_ExhaustionPolicy_DefaultIsNone()
    {
        var registry = new ResourceRegistry(new ResourceRegistryOptions { Name = "TestReg" });
        var node = new ResourceNode("TestNode", ResourceType.Node, registry.DataEngine);

        Assert.That(node.ExhaustionPolicy, Is.EqualTo(ExhaustionPolicy.None));

        registry.Dispose();
    }

    [Test]
    public void ResourceNode_ExhaustionPolicy_ExplicitValuePreserved()
    {
        var registry = new ResourceRegistry(new ResourceRegistryOptions { Name = "TestReg" });

        var failFastNode = new ResourceNode("TransactionPool", ResourceType.Service, registry.DataEngine, ExhaustionPolicy.FailFast);
        var waitNode = new ResourceNode("PageCache", ResourceType.Memory, registry.Storage, ExhaustionPolicy.Wait);
        var evictNode = new ResourceNode("ChunkCache", ResourceType.Memory, registry.Storage, ExhaustionPolicy.Evict);
        var degradeNode = new ResourceNode("ObjectPool", ResourceType.Service, registry.DataEngine, ExhaustionPolicy.Degrade);

        Assert.That(failFastNode.ExhaustionPolicy, Is.EqualTo(ExhaustionPolicy.FailFast));
        Assert.That(waitNode.ExhaustionPolicy, Is.EqualTo(ExhaustionPolicy.Wait));
        Assert.That(evictNode.ExhaustionPolicy, Is.EqualTo(ExhaustionPolicy.Evict));
        Assert.That(degradeNode.ExhaustionPolicy, Is.EqualTo(ExhaustionPolicy.Degrade));

        registry.Dispose();
    }

    #endregion

    #region ExhaustionPolicy Enum

    [Test]
    public void ExhaustionPolicy_None_IsDefaultValue()
    {
        Assert.That(default(ExhaustionPolicy), Is.EqualTo(ExhaustionPolicy.None));
    }

    #endregion

    #region Setup Override

    public override void Setup()
    {
        var config = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .Enrich.FromLogContext()
            .Enrich.WithThreadId();

        Log.Logger = config.CreateLogger();

        var serviceCollection = new ServiceCollection();
        ServiceCollection = serviceCollection;
        ServiceCollection
            .AddLogging(builder =>
            {
                builder.AddSerilog();
                builder.AddSimpleConsole(options =>
                {
                    options.SingleLine = true;
                    options.IncludeScopes = true;
                    options.TimestampFormat = "mm:ss.fff ";
                });
                builder.SetMinimumLevel(LogLevel.Information);
            })
            .AddResourceRegistry()
            .AddMemoryAllocator()
            .AddEpochManager()
            .AddHighResolutionSharedTimer()
            .AddDeadlineWatchdog()
            .AddScopedManagedPagedMemoryMappedFile(options =>
            {
                options.DatabaseName = CurrentDatabaseName;
                options.DatabaseCacheSize = (ulong)PagedMMF.MinimumCacheSize;
                options.PagesDebugPattern = false;
            })
            .AddScopedDatabaseEngine(options =>
            {
                options.Resources.MaxActiveTransactions = TestMaxActiveTransactions;
            });

        ServiceProvider = ServiceCollection.BuildServiceProvider();
        ServiceProvider.EnsureFileDeleted<ManagedPagedMMFOptions>();
        Logger = ServiceProvider.GetRequiredService<ILogger<ExhaustionPolicyTests>>();
    }

    #endregion
}
