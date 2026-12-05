using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Runtime.CompilerServices;

namespace Typhon.Engine.Tests;

class SelectivityEstimatorTests : TestBase<SelectivityEstimatorTests>
{
    [OneTimeSetUp]
    public void OneTimeSetup()
    {
    }

    private static long FloatThreshold(float v)
    {
        var bits = Unsafe.As<float, int>(ref v);
        return (long)bits;
    }

    /// <summary>
    /// The per-archetype statistics for this fixture's component. Was <c>ct.IndexStats</c>, which after #666 wraps a tree with no entries — every assertion
    /// against it silently described an empty index rather than the data the test had just spawned.
    /// </summary>
    private static IndexStatistics[] Stats(DatabaseEngine dbe, ComponentTable ct)
        => ct.Definition.Name.Contains("CompF")
            ? IndexTestHelpers.ArchetypeIndexStats<CompFArch>(dbe, ct)
            : IndexTestHelpers.ArchetypeIndexStats<CompDArch>(dbe, ct);

    /// <summary>
    /// Rebuilds the statistics the planner actually reads. Was <c>StatisticsRebuilder.RebuildStatistics(ct, …)</c>, which walks the ComponentTable's segment
    /// — a cluster-backed archetype has no entities there, so the scan sampled nothing and published statistics built from an empty population (#665).
    /// </summary>
    private static void RebuildStats(DatabaseEngine dbe, ComponentTable ct)
    {
        var archetypeId = ct.Definition.Name.Contains("CompF")
            ? ArchetypeRegistry.GetMetadata<CompFArch>().ArchetypeId
            : ArchetypeRegistry.GetMetadata<CompDArch>().ArchetypeId;
        StatisticsRebuilder.RebuildClusterAll(dbe._archetypeStates[archetypeId].ClusterState, dbe.EpochManager);
    }

    private static long DoubleThreshold(double v) => Unsafe.As<double, long>(ref v);

    private static void CreateAndCommit(DatabaseEngine dbe, float a, int b, double c)
    {
        using var t = dbe.CreateQuickTransaction();
        var d = new CompD(a, b, c);
        t.Spawn<CompDArch>(CompDArch.D.Set(in d));
        t.Commit();
    }

    private static void CreateAndCommitCompF(DatabaseEngine dbe, int gold, int rank)
    {
        using var t = dbe.CreateQuickTransaction();
        var f = new CompF(gold, rank);
        t.Spawn<CompFArch>(CompFArch.F.Set(in f));
        t.Commit();
    }

    #region IndexStatistics Tests

    [Test]
    public void IndexStats_EmptyIndex_ZeroCounts()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        // CompD has 3 indexed fields: A(float), B(int), C(double)
        Assert.That(Stats(dbe, ct).Length, Is.EqualTo(3));

        for (var i = 0; i < Stats(dbe, ct).Length; i++)
        {
            Assert.That(Stats(dbe, ct)[i].EntryCount, Is.EqualTo(0));
            Assert.That(Stats(dbe, ct)[i].MinValue, Is.EqualTo(0));
            Assert.That(Stats(dbe, ct)[i].MaxValue, Is.EqualTo(0));
        }
    }

    [Test]
    public void IndexStats_SingleEntry_MinEqualsMax()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        CreateAndCommit(dbe, 1.5f, 42, 3.14);

        // Field B (int, index 1): min and max should both be 42
        var stats = Stats(dbe, ct)[1];
        Assert.That(stats.EntryCount, Is.EqualTo(1));
        Assert.That(stats.MinValue, Is.EqualTo(42));
        Assert.That(stats.MaxValue, Is.EqualTo(42));
    }

    [Test]
    public void IndexStats_MultipleEntries_CorrectMinMax()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        CreateAndCommit(dbe, 1.0f, 10, 1.0);
        CreateAndCommit(dbe, 2.0f, 50, 5.0);
        CreateAndCommit(dbe, 3.0f, 30, 3.0);

        // Field B (int, index 1): min=10, max=50
        var stats = Stats(dbe, ct)[1];
        Assert.That(stats.EntryCount, Is.EqualTo(3));
        Assert.That(stats.MinValue, Is.EqualTo(10));
        Assert.That(stats.MaxValue, Is.EqualTo(50));
    }

    [Test]
    public void IndexStats_DistinctValues_LiveFromBTree()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        Assert.That(Stats(dbe, ct)[0].DistinctValues, Is.Zero, "empty index: zero, not a sentinel");

        CreateAndCommit(dbe, 1.0f, 1, 1.0);
        CreateAndCommit(dbe, 1.0f, 2, 1.0);
        CreateAndCommit(dbe, 2.0f, 3, 1.0);

        // No statistics rebuild: the count is read live, one leaf entry per distinct key
        Assert.That(Stats(dbe, ct)[0].DistinctValues, Is.EqualTo(2), "multi-value float field");
        Assert.That(Stats(dbe, ct)[1].DistinctValues, Is.EqualTo(3), "unique int field");
    }

    [Test]
    public void IndexStats_HistogramInitiallyNull()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        Assert.That(Stats(dbe, ct)[0].Histogram, Is.Null);
        Assert.That(Stats(dbe, ct)[1].Histogram, Is.Null);
        Assert.That(Stats(dbe, ct)[2].Histogram, Is.Null);
    }

    #endregion

    #region No-statistics estimates (B+Tree seek / uniform — formerly BasicSelectivityEstimator)

    [Test]
    public void Basic_EmptyIndex_ReturnsZero()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.Equal, 42), Is.EqualTo(0));
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.GreaterThan, 42), Is.EqualTo(0));
    }

    [Test]
    public void Basic_Equality_UniqueIndex_ExactCount()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        CreateAndCommit(dbe, 1.0f, 10, 1.0);
        CreateAndCommit(dbe, 2.0f, 20, 2.0);
        CreateAndCommit(dbe, 3.0f, 30, 3.0);

        // B is unique index: exactly 1 match for B==20
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.Equal, 20), Is.EqualTo(1));

        // No match for B==99
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.Equal, 99), Is.EqualTo(0));
    }

    [Test]
    public void Basic_Equality_MultiValueIndex_ExactCount()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompF>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        // Gold is AllowMultiple: insert 3 entities with same Gold=100
        CreateAndCommitCompF(dbe, 100, 1);
        CreateAndCommitCompF(dbe, 100, 2);
        CreateAndCommitCompF(dbe, 100, 3);
        CreateAndCommitCompF(dbe, 200, 4);

        // Gold index is field 0
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.Equal, 100), Is.EqualTo(3));
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.Equal, 200), Is.EqualTo(1));
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.Equal, 999), Is.EqualTo(0));
    }

    [Test]
    public void Basic_NotEqual_ReturnsTotal_MinusExact()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        CreateAndCommit(dbe, 1.0f, 10, 1.0);
        CreateAndCommit(dbe, 2.0f, 20, 2.0);
        CreateAndCommit(dbe, 3.0f, 30, 3.0);

        // NotEqual to B==20: 3 total - 1 = 2
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.NotEqual, 20), Is.EqualTo(2));
    }

    [Test]
    public void Basic_Range_UniformEstimate()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        // Insert 100 entities with B from 0 to 99
        for (var i = 0; i < 100; i++)
        {
            CreateAndCommit(dbe, 1.0f, i, 1.0);
        }

        // B > 49 should estimate ~50 (uniform distribution: 50 out of 99 range)
        var gt = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.GreaterThan, 49);
        Assert.That(gt, Is.InRange(40, 60));

        // B < 50 should estimate ~50
        var lt = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.LessThan, 50);
        Assert.That(lt, Is.InRange(40, 60));

        // B >= 0 should estimate ~total
        var gte = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.GreaterThanOrEqual, 0);
        Assert.That(gte, Is.InRange(90, 100));

        // B <= 99 should estimate ~total
        var lte = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.LessThanOrEqual, 99);
        Assert.That(lte, Is.InRange(90, 100));
    }

    [Test]
    public void Basic_SingleEntry_AllOrNothing()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        CreateAndCommit(dbe, 1.0f, 42, 1.0);

        // min == max == 42: degenerate case
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.Equal, 42), Is.EqualTo(1));
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.Equal, 99), Is.EqualTo(0));
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.GreaterThanOrEqual, 42), Is.EqualTo(1));
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.GreaterThan, 42), Is.EqualTo(0));
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.LessThanOrEqual, 42), Is.EqualTo(1));
        Assert.That(estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.LessThan, 42), Is.EqualTo(0));
    }

    #endregion

    #region Histogram Tests

    [Test]
    public void Histogram_UniformData_RoughlyEqualBuckets()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        // Insert 200 entities with B from 0 to 199
        for (var i = 0; i < 200; i++)
        {
            CreateAndCommit(dbe, 1.0f, i, 1.0);
        }

        Stats(dbe, ct)[1].RebuildHistogram();
        var histogram = Stats(dbe, ct)[1].Histogram;

        Assert.That(histogram, Is.Not.Null);
        Assert.That(histogram.TotalCount, Is.EqualTo(200));
        Assert.That(histogram.MinValue, Is.EqualTo(0));
        Assert.That(histogram.MaxValue, Is.EqualTo(199));

        // Verify bucket counts sum to total scanned entries
        var sumCounts = 0;
        for (var i = 0; i < Histogram.BucketCount; i++)
        {
            sumCounts += histogram.BucketCounts[i];
        }
        Assert.That(sumCounts, Is.EqualTo(200));

        // Interior buckets should have roughly 2 entries each (200/100 buckets)
        // The last bucket absorbs the integer-division remainder, so skip it
        for (var i = 0; i < Histogram.BucketCount - 1; i++)
        {
            Assert.That(histogram.BucketCounts[i], Is.InRange(0, 6),
                $"Bucket {i} has {histogram.BucketCounts[i]} entries — expected ~2 for uniform data");
        }
    }

    [Test]
    public void Histogram_SkewedData_NonUniformBuckets()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        // Skewed: 80 values in [0..79], 20 values in [9980..9999]
        for (var i = 0; i < 80; i++)
        {
            CreateAndCommit(dbe, 1.0f, i, 1.0);
        }
        for (var i = 0; i < 20; i++)
        {
            CreateAndCommit(dbe, 1.0f, 9980 + i, 1.0);
        }

        Stats(dbe, ct)[1].RebuildHistogram();
        var histogram = Stats(dbe, ct)[1].Histogram;

        Assert.That(histogram, Is.Not.Null);
        Assert.That(histogram.TotalCount, Is.EqualTo(100));

        Assert.That(histogram.BucketCounts[0], Is.GreaterThanOrEqualTo(50),
            "Low cluster should dominate bucket 0");

        var interiorSum = 0;
        for (var i = 1; i < Histogram.BucketCount - 1; i++)
        {
            interiorSum += histogram.BucketCounts[i];
        }
        Assert.That(interiorSum, Is.LessThan(30), "Interior buckets should be mostly empty for skewed data");
    }

    [Test]
    public void Histogram_RangeEstimation_UniformData_LowError()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        for (var i = 0; i < 200; i++)
        {
            CreateAndCommit(dbe, 1.0f, i, 1.0);
        }

        Stats(dbe, ct)[1].RebuildHistogram();
        var histogram = Stats(dbe, ct)[1].Histogram;

        long estimate = histogram.EstimateRange(50, 150);
        long expected = 100;
        double errorPct = Math.Abs(estimate - expected) / (double)expected;
        Assert.That(errorPct, Is.LessThan(0.55), $"Range estimate {estimate} too far from expected {expected}");
    }

    [Test]
    public void Histogram_BucketWidthZero_NoCrash()
    {
        var bucketCounts = new int[Histogram.BucketCount];
        bucketCounts[0] = 50;
        var histogram = new Histogram(42, 42, bucketCounts, 50);

        Assert.That(histogram.BucketWidth, Is.EqualTo(0));
        Assert.That(histogram.GetBucket(42), Is.EqualTo(0));
        Assert.That(histogram.EstimateRange(40, 50), Is.EqualTo(50));
        Assert.That(histogram.EstimateRange(43, 50), Is.EqualTo(0));
    }

    [Test]
    public void Histogram_EmptyIndex_NullHistogram()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        Stats(dbe, ct)[1].RebuildHistogram();
        Assert.That(Stats(dbe, ct)[1].Histogram, Is.Null);
    }

    [Test]
    public void Histogram_AllSameValue_Degenerate_ViaIndex()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        CreateAndCommit(dbe, 1.0f, 42, 1.0);

        Stats(dbe, ct)[1].RebuildHistogram();
        var histogram = Stats(dbe, ct)[1].Histogram;

        Assert.That(histogram, Is.Not.Null);
        Assert.That(histogram.TotalCount, Is.EqualTo(1));
        Assert.That(histogram.BucketWidth, Is.EqualTo(0));
    }

    [Test]
    public void Histogram_AllowMultiple_CountsEntities_NotKeys()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompF>();

        for (var i = 0; i < 50; i++)
        {
            CreateAndCommitCompF(dbe, 10, i);
        }
        for (var i = 0; i < 30; i++)
        {
            CreateAndCommitCompF(dbe, 50, 50 + i);
        }
        for (var i = 0; i < 20; i++)
        {
            CreateAndCommitCompF(dbe, 90, 80 + i);
        }

        Stats(dbe, ct)[0].RebuildHistogram();
        var histogram = Stats(dbe, ct)[0].Histogram;

        Assert.That(histogram, Is.Not.Null);
        Assert.That(histogram.TotalCount, Is.EqualTo(100));

        int bucket10 = histogram.GetBucket(10);
        Assert.That(histogram.BucketCounts[bucket10], Is.EqualTo(50));

        int bucket50 = histogram.GetBucket(50);
        Assert.That(histogram.BucketCounts[bucket50], Is.EqualTo(30));

        int bucket90 = histogram.GetBucket(90);
        Assert.That(histogram.BucketCounts[bucket90], Is.EqualTo(20));
    }

    [Test]
    public void Basic_Range_AllowMultiple_UsesHistogramTotal()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompF>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        for (var i = 0; i < 50; i++)
        {
            CreateAndCommitCompF(dbe, 10, i);
        }
        for (var i = 0; i < 50; i++)
        {
            CreateAndCommitCompF(dbe, 90, 50 + i);
        }

        var beforeHistogram = estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.GreaterThan, 10);
        Assert.That(beforeHistogram, Is.LessThanOrEqualTo(2));

        Stats(dbe, ct)[0].RebuildHistogram();
        var afterHistogram = estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.GreaterThan, 10);
        Assert.That(afterHistogram, Is.GreaterThan(40));
    }

    #endregion

    #region AdvancedSelectivityEstimator Tests (Histogram fallback)

    [Test]
    public void HistoEstimator_UsesHistogram_WhenAvailable()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        for (var i = 0; i < 100; i++)
        {
            CreateAndCommit(dbe, 1.0f, i, 1.0);
        }

        Stats(dbe, ct)[1].RebuildHistogram();

        var result = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.GreaterThan, 49);
        Assert.That(result, Is.InRange(30, 70));

        var lte = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.LessThanOrEqual, 49);
        Assert.That(lte, Is.InRange(30, 70));
    }

    #endregion

    #region Float/Double Histogram + Estimator Tests

    [Test]
    public void Histogram_FloatField_OrderPreserving_CorrectBuckets()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        for (var i = 0; i < 200; i++)
        {
            CreateAndCommit(dbe, i + 1.0f, i, 1.0);
        }

        RebuildStats(dbe, ct);
        var histogram = Stats(dbe, ct)[0].Histogram;

        Assert.That(histogram, Is.Not.Null);
        Assert.That(histogram.TotalCount, Is.EqualTo(200));

        var estimate = histogram.EstimateKeyRange(FloatThreshold(100.0f), FloatThreshold(200.0f));
        Assert.That(estimate, Is.InRange(50, 150));
    }

    [Test]
    public void Advanced_FloatField_RangeEstimate_WithHistogram()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        for (var i = 0; i < 200; i++)
        {
            CreateAndCommit(dbe, i + 1.0f, i, 1.0);
        }

        RebuildStats(dbe, ct);

        var result = estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.GreaterThan, FloatThreshold(100.0f));
        Assert.That(result, Is.InRange(50, 150));
    }

    [Test]
    public void Advanced_FloatField_NegativeRange_WithHistogram()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        for (var i = 0; i < 200; i++)
        {
            CreateAndCommit(dbe, i + 1.0f, i, 1.0);
        }

        RebuildStats(dbe, ct);

        var result = estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.LessThan, FloatThreshold(101.0f));
        Assert.That(result, Is.InRange(50, 150));
    }

    [Test]
    public void Advanced_FloatField_Equality_UsesMCV_NotHistogram()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        for (var i = 0; i < 80; i++)
        {
            CreateAndCommit(dbe, 42.0f, i, 1.0);
        }
        for (var i = 0; i < 120; i++)
        {
            CreateAndCommit(dbe, 99.0f, 80 + i, 1.0);
        }

        RebuildStats(dbe, ct);

        var result = estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.Equal, FloatThreshold(42.0f));
        Assert.That(result, Is.EqualTo(80));
    }

    [Test]
    public void Advanced_BoundaryOverflow_GreaterThanMaxLong_ReturnsZero()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        CreateAndCommit(dbe, 1.0f, 10, 1.0);
        CreateAndCommit(dbe, 2.0f, 20, 2.0);

        RebuildStats(dbe, ct);

        var result = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.GreaterThan, long.MaxValue);
        Assert.That(result, Is.EqualTo(0));
    }

    [Test]
    public void Advanced_BoundaryOverflow_LessThanMinLong_ReturnsZero()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        CreateAndCommit(dbe, 1.0f, 10, 1.0);
        CreateAndCommit(dbe, 2.0f, 20, 2.0);

        RebuildStats(dbe, ct);

        var result = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.LessThan, long.MinValue);
        Assert.That(result, Is.EqualTo(0));
    }

    [Test]
    public void Histogram_FloatField_AllNegative_CorrectBuckets()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        for (var i = 0; i < 100; i++)
        {
            CreateAndCommit(dbe, i - 100.0f, i, 1.0);
        }

        RebuildStats(dbe, ct);
        var histogram = Stats(dbe, ct)[0].Histogram;

        Assert.That(histogram, Is.Not.Null);
        Assert.That(histogram.TotalCount, Is.EqualTo(100));

        var sumCounts = 0;
        for (var i = 0; i < Histogram.BucketCount; i++)
        {
            sumCounts += histogram.BucketCounts[i];
        }
        Assert.That(sumCounts, Is.EqualTo(100));
    }

    [Test]
    public void Histogram_FloatField_SingleValue_DegenerateCase()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        for (var i = 0; i < 50; i++)
        {
            CreateAndCommit(dbe, 3.14f, i, 1.0);
        }

        RebuildStats(dbe, ct);
        var histogram = Stats(dbe, ct)[0].Histogram;

        Assert.That(histogram, Is.Not.Null);
        Assert.That(histogram.TotalCount, Is.EqualTo(50));
        Assert.That(histogram.BucketWidth, Is.EqualTo(0));
    }

    [Test]
    public void Histogram_FloatField_CrossZero_CorrectOrdering()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        for (var i = 0; i < 200; i++)
        {
            CreateAndCommit(dbe, i - 100.0f, i, 1.0);
        }

        RebuildStats(dbe, ct);
        var histogram = Stats(dbe, ct)[0].Histogram;

        Assert.That(histogram, Is.Not.Null);
        Assert.That(histogram.TotalCount, Is.EqualTo(200));
        Assert.That(histogram.MinValue, Is.LessThan(histogram.MaxValue),
            "OP-encoded min (-100.0f) must be < OP-encoded max (99.0f) in signed long comparison");

        var sumCounts = 0;
        for (var i = 0; i < Histogram.BucketCount; i++)
        {
            sumCounts += histogram.BucketCounts[i];
        }
        Assert.That(sumCounts, Is.EqualTo(200));

        var estimate = histogram.EstimateKeyRange(FloatThreshold(0.0f), FloatThreshold(99.0f));
        Assert.That(estimate, Is.InRange(50, 150));
    }

    [Test]
    public void Histogram_DoubleField_CrossZero_CorrectOrdering()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        for (var i = 0; i < 200; i++)
        {
            CreateAndCommit(dbe, 1.0f, i, i * 0.5 - 50.0);
        }

        RebuildStats(dbe, ct);
        var histogram = Stats(dbe, ct)[2].Histogram;

        Assert.That(histogram, Is.Not.Null);
        Assert.That(histogram.TotalCount, Is.EqualTo(200));
        Assert.That(histogram.MinValue, Is.LessThan(histogram.MaxValue),
            "OP-encoded min (-50.0) must be < OP-encoded max (49.5) in signed long comparison");

        var estimate = histogram.EstimateKeyRange(DoubleThreshold(0.0), DoubleThreshold(49.5));
        Assert.That(estimate, Is.InRange(50, 150));
    }

    [Test]
    public void Advanced_FloatField_CrossZero_RangeEstimate()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        for (var i = 0; i < 200; i++)
        {
            CreateAndCommit(dbe, i - 100.0f, i, 1.0);
        }

        RebuildStats(dbe, ct);

        var result = estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.GreaterThan, FloatThreshold(0.0f));
        Assert.That(result, Is.InRange(50, 150));

        var resultNeg = estimator.EstimateCardinality(Stats(dbe, ct), 0, CompareOp.LessThan, FloatThreshold(0.0f));
        Assert.That(resultNeg, Is.InRange(50, 150));
    }

    #endregion

    #region Multi-predicate ordering

    [Test]
    public void MultiPredicate_LowestCardinalityFirstIdentified()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();
        var estimator = AdvancedSelectivityEstimator.Instance;

        for (var i = 1; i <= 5; i++)
        {
            CreateAndCommit(dbe, (float)i, i * 10, (double)i);
        }

        var cardGt10 = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.GreaterThan, 10);
        var cardEq30 = estimator.EstimateCardinality(Stats(dbe, ct), 1, CompareOp.Equal, 30);

        Assert.That(cardEq30, Is.LessThan(cardGt10));
    }

    #endregion
    #region Bound reads (#1748) and histogram producer parity (#1750)

    /// <summary>An index that reports a fixed key range and counts how often its B+Tree edges are read.</summary>
    private sealed unsafe class BoundCountingIndex : IBTreeIndex
    {
        public int BoundReads;
        public int EntryCount => 4096;
        public bool AllowMultiple => false;
        public bool Sparse => false;
        public bool SkipsKey(void* key) => false;
        public long GetMinKeyAsLong()
        {
            BoundReads++;
            return 0;
        }
        public long GetMaxKeyAsLong()
        {
            BoundReads++;
            return 4095;
        }
        public bool KeysEqual(void* left, void* right) => *(long*)left == *(long*)right;
        public int KeyHash(void* key) => 0;
    }

    private static (BoundCountingIndex Index, IndexStatistics[] Stats) McvStats()
    {
        var index = new BoundCountingIndex();
        var stats = new IndexStatistics(index);
        stats.MostCommonValues = MostCommonValues.Build(new() { [7] = 1024, [8] = 3072 }, 4096);
        return (index, [stats]);
    }

    [TestCase(CompareOp.Equal, 1024)]
    [TestCase(CompareOp.NotEqual, 3072)]
    public void Advanced_Equality_McvHit_ReadsNoBounds(CompareOp op, long expected)
    {
        var (index, stats) = McvStats();

        var estimate = AdvancedSelectivityEstimator.Instance.EstimateCardinality(stats, 0, op, 7);

        Assert.That(estimate, Is.EqualTo(expected));
        Assert.That(index.BoundReads, Is.Zero, "equality never uses the key range, so neither B+Tree edge may be read");
    }

    [Test]
    public void Advanced_Range_ReadsBothBounds()
    {
        var (index, stats) = McvStats();

        var estimate = AdvancedSelectivityEstimator.Instance.EstimateCardinality(stats, 0, CompareOp.GreaterThanOrEqual, 2048);

        Assert.That(estimate, Is.EqualTo(4096L * (4095 - 2048) / 4095), "no histogram: uniform over the live [min, max]");
        Assert.That(index.BoundReads, Is.EqualTo(2));
    }

    private static void SpawnMany(DatabaseEngine dbe, float[] a, double[] c)
    {
        using var t = dbe.CreateQuickTransaction();
        for (var i = 0; i < a.Length; i++)
        {
            var d = new CompD(a[i], i, c[i]);
            t.Spawn<CompDArch>(CompDArch.D.Set(in d));
        }
        t.Commit();
    }

    /// <summary>
    /// The tsh rebuild (<see cref="IndexStatistics.RebuildHistogram"/>, a weighted B+Tree leaf walk) and the background rebuild (a per-entity cluster scan)
    /// must publish the same histogram on the same full-scan input: same bounds, same buckets, same total — and so the same range estimates. Before
    /// #1750 the tsh path bucketed raw float bits, and <c>A &gt;= 2f</c> over 1/4 ones, 1/4 twos, 1/2 fours estimated 1 row instead of ~3/4 of them.
    /// </summary>
    /// <remarks>
    /// The cross-zero case also pins the linear float axis: over the order-preserving bit pattern, -2 and +1..4 fell into opposite edge buckets of a
    /// ~2^63-wide range, and both producers agreed on 18 of 192 rows for <c>C &gt;= 1.0</c>.
    /// </remarks>
    [TestCase(1f, 2f, 4f, TestName = "Histogram_TshAndBackground_Agree_PositiveDuplicates")]
    [TestCase(-4f, -2f, -1f, TestName = "Histogram_TshAndBackground_Agree_NegativeDuplicates")]
    [TestCase(-2f, 1f, 4f, TestName = "Histogram_TshAndBackground_Agree_CrossZero")]
    public void Histogram_TshAndBackground_Agree(float v0, float v1, float v2)
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<CompD>();

        // 64 × v0, 64 × v1, 128 × v2 on both multi-value fields (A float, C double); B (unique int) is the row index.
        const int n = 256;
        var a = new float[n];
        var c = new double[n];
        for (var i = 0; i < n; i++)
        {
            a[i] = i < 64 ? v0 : i < 128 ? v1 : v2;
            c[i] = a[i];
        }
        SpawnMany(dbe, a, c);

        var stats = Stats(dbe, ct);
        var estimator = AdvancedSelectivityEstimator.Instance;
        var thresholds = new (int Field, long Threshold, long Actual)[]
        {
            (0, FloatThreshold(v1), 192),
            (2, DoubleThreshold(v1), 192),
            (1, 100, 156),
        };

        RebuildStats(dbe, ct);
        var background = new Histogram[3];
        var backgroundEstimates = new long[thresholds.Length];
        for (var f = 0; f < 3; f++)
        {
            background[f] = stats[f].Histogram;
        }
        for (var i = 0; i < thresholds.Length; i++)
        {
            backgroundEstimates[i] = estimator.EstimateCardinality(stats, thresholds[i].Field, CompareOp.GreaterThanOrEqual, thresholds[i].Threshold);
        }

        for (var f = 0; f < 3; f++)
        {
            stats[f].RebuildHistogram();
        }

        Assert.Multiple(() =>
        {
            for (var f = 0; f < 3; f++)
            {
                var tsh = stats[f].Histogram;
                Assert.That(tsh, Is.Not.SameAs(background[f]), $"field {f}: premise — the tsh rebuild published its own histogram");
                Assert.That(tsh.MinValue, Is.EqualTo(background[f].MinValue), $"field {f} min");
                Assert.That(tsh.MaxValue, Is.EqualTo(background[f].MaxValue), $"field {f} max");
                Assert.That(tsh.TotalCount, Is.EqualTo(n), $"field {f} total");
                Assert.That(tsh.BucketCounts, Is.EqualTo(background[f].BucketCounts), $"field {f} buckets");
            }

            for (var i = 0; i < thresholds.Length; i++)
            {
                var (field, threshold, actual) = thresholds[i];
                var tshEstimate = estimator.EstimateCardinality(stats, field, CompareOp.GreaterThanOrEqual, threshold);
                Assert.That(tshEstimate, Is.EqualTo(backgroundEstimates[i]), $"field {field}: tsh and background estimates differ");
                Assert.That(tshEstimate, Is.InRange(actual * 3 / 4, actual * 5 / 4),
                    $"field {field}: estimate {tshEstimate} far from the {actual} matching rows");
            }
        });
    }

    /// <summary>
    /// A float axis spans 2^52 coordinates, so a bucket is ~4.5e13 wide: interpolating <c>count * overlap</c> in long wraps at ~205,000 entities per
    /// bucket, and the estimate came out negative (clamped to 0). Pinned without a database by weighting one key.
    /// </summary>
    [Test]
    public void Histogram_HeavyBucket_InterpolationDoesNotOverflow()
    {
        var builder = new HistogramBuilder(FloatThreshold(0f), FloatThreshold(100f), KeyType.Float);
        builder.Add(FloatThreshold(50f), 10_000_000);
        builder.Add(FloatThreshold(0f));
        builder.Add(FloatThreshold(100f));
        var histogram = builder.Build();

        Assert.That(histogram.EstimateKeyRange(FloatThreshold(49.9f), FloatThreshold(50.6f)), Is.InRange(1_000_000, 10_000_002),
            "a range covering the heavy key's bucket counts part of its weight, not a wrapped negative");
        Assert.That(histogram.EstimateKeyRange(FloatThreshold(0f), FloatThreshold(100f)), Is.InRange(9_000_000, 10_000_002));
    }

    /// <summary>
    /// Range bounds are inclusive. Interpolation used to treat the upper one as exclusive, so a key sitting at the start of its bucket vanished: over 50 rows
    /// at 10 and 50 at 90, <c>[11, 90]</c> estimated 0.
    /// </summary>
    [Test]
    public void Histogram_UpperBound_IsInclusive()
    {
        var builder = new HistogramBuilder(10, 90, KeyType.Int);
        builder.Add(10, 50);
        builder.Add(90, 50);
        var histogram = builder.Build();

        Assert.That(histogram.EstimateKeyRange(11, 90), Is.EqualTo(50));
        Assert.That(histogram.EstimateKeyRange(90, 90), Is.EqualTo(50));
        Assert.That(histogram.EstimateKeyRange(10, 90), Is.EqualTo(100));
    }

    /// <summary>
    /// The bucket width rounds down, so [0, 150] gets width 1 and keys 99..150 all land in the last bucket. Its span must run to the max: measured as one
    /// width, a range starting inside it produced a negative overlap.
    /// </summary>
    [Test]
    public void Histogram_LastBucket_SpansToTheMax()
    {
        var builder = new HistogramBuilder(0, 150, KeyType.Int);
        for (var k = 0; k <= 150; k++)
        {
            builder.Add(k);
        }
        var histogram = builder.Build();

        Assert.That(histogram.EstimateKeyRange(120, 150), Is.EqualTo(31));
        Assert.That(histogram.EstimateKeyRange(0, 150), Is.EqualTo(151));
        Assert.That(histogram.EstimateKeyRange(50, 200), Is.EqualTo(101));
    }

    /// <summary>
    /// A sparse index stores no entry for its skipped key (zero), so the tsh leaf walk never sees those entities. The background scan reads every entity
    /// and used to count them too — clamped into the first bucket, since the bounds come from the tree. Both producers must agree.
    /// </summary>
    [Test]
    public void Histogram_SparseIndex_BackgroundSkipsWhatTheIndexSkips()
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<SpMember>();
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<SpMember>();

        using (var t = dbe.CreateQuickTransaction())
        {
            for (var i = 0; i < 128; i++)
            {
                var m = new SpMember(i < 32 ? 0 : i < 64 ? 5 : 10, i + 1);
                t.Spawn<SpUnit>(SpUnit.Member.Set(in m));
            }
            t.Commit();
        }

        var archetypeId = ArchetypeRegistry.GetMetadata<SpUnit>().ArchetypeId;
        StatisticsRebuilder.RebuildClusterAll(dbe._archetypeStates[archetypeId].ClusterState, dbe.EpochManager);
        var stats = IndexTestHelpers.ArchetypeIndexStats<SpUnit>(dbe, ct);
        var background = stats[0].Histogram;
        stats[0].RebuildHistogram();
        var tsh = stats[0].Histogram;

        Assert.That(background.TotalCount, Is.EqualTo(96), "the 32 skipped zeros are not in the index, so not in its histogram");
        Assert.That(background.BucketCounts, Is.EqualTo(tsh.BucketCounts));
        Assert.That(tsh.TotalCount, Is.EqualTo(96));
    }

    /// <summary>
    /// A float/double histogram cuts the numeric range evenly: its axis is linear in value between the live min and max, so a key's coordinate is its
    /// fraction of the range. Over the order-preserving bit pattern, -2 and +1 sat ~2^63 apart while +1 and +4 sat ~2^24 apart.
    /// </summary>
    [Test]
    public void HistogramAxis_Float_IsLinearInValue()
    {
        var axis = HistogramAxis.For(FloatThreshold(-2f), FloatThreshold(4f), KeyType.Float);
        const long span = 1L << 52;

        Assert.That(axis.ToCoordinate(FloatThreshold(-2f)), Is.EqualTo(0));
        Assert.That(axis.ToCoordinate(FloatThreshold(4f)), Is.EqualTo(span));
        Assert.That(axis.ToCoordinate(FloatThreshold(1f)), Is.EqualTo(span / 2));
        Assert.That(axis.ToCoordinate(FloatThreshold(-1000f)), Is.LessThan(0), "a bound below the range maps below the first bucket");
        Assert.That(axis.ToCoordinate(FloatThreshold(float.PositiveInfinity)), Is.GreaterThan(span), "an infinite bound clamps, it does not overflow");
    }

    /// <summary>An infinite min or max leaves no finite range to scale, so the axis falls back to the bit order — still monotonic, NaN included.</summary>
    [Test]
    public void HistogramAxis_Double_InfiniteRange_FallsBackToOrderedBits()
    {
        var axis = HistogramAxis.For(DoubleThreshold(double.NegativeInfinity), DoubleThreshold(double.PositiveInfinity), KeyType.Double);

        // NaN first: the B+Tree sorts it below every number, and a positive-payload NaN's bit pattern would otherwise place it above +Inf
        var values = new[] { double.NaN, double.NegativeInfinity, -1e300, -1.0, 0.0, 1.0, 1e300, double.PositiveInfinity };
        for (var i = 1; i < values.Length; i++)
        {
            Assert.That(axis.ToCoordinate(DoubleThreshold(values[i - 1])), Is.LessThan(axis.ToCoordinate(DoubleThreshold(values[i]))),
                $"{values[i - 1]} < {values[i]}");
        }
    }

    /// <summary>
    /// A ulong is stored reinterpreted as a long, so every value at or above 2^63 reads negative. Range estimates must compare in the unsigned order: with
    /// 64 handles spread evenly over [0, 2^64), half of them lie at or above 2^63. Before the fix the uniform fallback read the range [0, 2^64 - 2^58] as
    /// [0, negative] and estimated 0, and <c>Handle &gt; 2^63 - 1</c> hit the <c>long.MaxValue</c> "nothing is larger" shortcut and estimated 0 too.
    /// </summary>
    [TestCase(0, TestName = "Advanced_ULongField_RangeEstimates_Uniform")]
    [TestCase(1, TestName = "Advanced_ULongField_RangeEstimates_BackgroundHistogram")]
    [TestCase(2, TestName = "Advanced_ULongField_RangeEstimates_TshHistogram")]
    public void Advanced_ULongField_RangeEstimates(int histogramSource)
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<UlongIdxAccount>();
        dbe.InitializeArchetypes();
        var ct = dbe.GetComponentTable<UlongIdxAccount>();

        using (var t = dbe.CreateQuickTransaction())
        {
            for (var i = 0; i < 64; i++)
            {
                var a = new UlongIdxAccount { Handle = (ulong)i << 58, Tag = i };
                t.Spawn<UlongIdxArch>(UlongIdxArch.Account.Set(in a));
            }
            t.Commit();
        }

        var stats = IndexTestHelpers.ArchetypeIndexStats<UlongIdxArch>(dbe, ct);
        if (histogramSource == 1)
        {
            var archetypeId = ArchetypeRegistry.GetMetadata<UlongIdxArch>().ArchetypeId;
            StatisticsRebuilder.RebuildClusterAll(dbe._archetypeStates[archetypeId].ClusterState, dbe.EpochManager);
        }
        else if (histogramSource == 2)
        {
            stats[0].RebuildHistogram();
        }

        Assert.That(stats[0].KeyType, Is.EqualTo(KeyType.ULong), "premise: a ulong-keyed index");
        Assert.That(stats[0].Histogram, histogramSource != 0 ? Is.Not.Null : Is.Null, "premise: the estimator path under test");

        var estimator = AdvancedSelectivityEstimator.Instance;
        const long half = long.MinValue;  // 2^63 reinterpreted
        Assert.Multiple(() =>
        {
            Assert.That(estimator.EstimateCardinality(stats, 0, CompareOp.GreaterThanOrEqual, half), Is.InRange(24, 40), ">= 2^63");
            Assert.That(estimator.EstimateCardinality(stats, 0, CompareOp.GreaterThan, long.MaxValue), Is.InRange(24, 40), "> 2^63 - 1");
            Assert.That(estimator.EstimateCardinality(stats, 0, CompareOp.LessThan, half), Is.InRange(24, 40), "< 2^63");
            Assert.That(estimator.EstimateCardinality(stats, 0, CompareOp.LessThanOrEqual, -1L), Is.EqualTo(64), "<= ulong.MaxValue");
            Assert.That(estimator.EstimateCardinality(stats, 0, CompareOp.GreaterThan, -1L), Is.Zero, "> ulong.MaxValue");
            Assert.That(estimator.EstimateCardinality(stats, 0, CompareOp.LessThan, 0L), Is.Zero, "< 0");
        });
    }

    #endregion
}
