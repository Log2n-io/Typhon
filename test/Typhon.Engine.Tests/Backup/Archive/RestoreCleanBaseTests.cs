using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;

namespace Typhon.Engine.Tests;

/// <summary>
/// WA-12 (BKP-11): an offline point of a cleanly closed database has its clean flag set; restored past its own WAL, its open must replay the archived WAL,
/// which the clean path never reads. The marker's <c>ForceCrashRecovery</c> sends it down the crash path; without it the restored state is the base's.
/// </summary>
[NonParallelizable]
class RestoreCleanBaseTests : ArchiveTestBase<RestoreCleanBaseTests>
{
    private const string Marker = "BKP-11: a clean base restored past its WAL";

    [Test]
    [CancelAfter(60_000)]
    [VerifiesRule("BKP-11")]
    public void ACleanOfflineBase_RestoredPastItsWal_OpensOnTheCrashPath_ToTheTargetsState()
    {
        var (run, dir, cut) = RestorePastTheCleanBase(dropForce: false);
        AssertTargetState(run, dir, cut);
    }

    /// <summary>The same restore with the marker's flag dropped: the open takes the clean path and the restored state is the base's. Must be caught.</summary>
    [Test]
    [CancelAfter(60_000)]
    [RuleMutant("BKP-11")]
    public void Mutant_AMarkerWithoutForceCrashRecovery_IsReported()
    {
        var (run, dir, cut) = RestorePastTheCleanBase(dropForce: true);
        RuleMutants.AssertDetects("BKP-11", Marker, () => AssertTargetState(run, dir, cut));
    }

    /// <summary>
    /// #1739: an archived segment the plan named and a concurrent prune removed before the staging read it fails the restore as an unreachable target
    /// (a gap) — not a bare FileNotFoundException — and publishes nothing. Staged: the segments are deleted from inside the materializer's first
    /// progress report, which runs before the WAL is written — the segment files, or their whole timeline directory as a prune that keeps nothing in it
    /// does.
    /// </summary>
    [Test]
    [CancelAfter(60_000)]
    public void AnArchivedSegmentPrunedMidRestore_FailsAsAGap_PublishingNothing([Values] bool wholeTimelineDirectory)
    {
        var run = RunArchivedWorkload(TestSeed.For("bkp-archive-clean-base"), stepsPerPhase: 4);
        var clean = StoreView.Open(StorePath, trustCatalog: false).Find(run.Points[1]).Original;
        var target = run.Frames.Select(f => f.LastLsn).Where(l => l > clean.PointLsn && run.Expected(l) != run.Expected(clean.PointLsn)).Max();
        var dir = Path.Combine(TestStorage.Root, nameof(RestoreCleanBaseTests), CurrentDatabaseName + ".pruned" + (wholeTimelineDirectory ? "-dir" : ""));
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, true);
        }

        var pruned = 0;
        var options = new RestoreOptions
        {
            Progress = (_, _) =>
            {
                if (System.Threading.Interlocked.Exchange(ref pruned, 1) == 0)
                {
                    var segments = Directory.EnumerateFiles(StorePath, "*" + ArchiveFormat.Extension, SearchOption.AllDirectories).ToList();
                    foreach (var twal in segments)
                    {
                        File.Delete(twal);
                    }

                    if (wholeTimelineDirectory)
                    {
                        foreach (var timelineDir in segments.Select(Path.GetDirectoryName).Distinct())
                        {
                            Directory.Delete(timelineDir, true);
                        }
                    }
                }
            },
        };

        var ex = Assert.Throws<RestoreTargetUnreachableException>(() => RestoreStager.Run(StorePath, PointSelector.AtLsn(target), dir, options));
        Assert.That(pruned, Is.EqualTo(1), "precondition: the segments were pruned mid-restore");
        Assert.That(ex.Reason, Is.EqualTo(RestoreUnreachableReason.Gap));
        // Neither the bundle nor its staging. The restore's lock file is not a leftover to flag: Unix keeps it, unheld, by design (StoreFileSystem's
        // TryLockTransient — unlinking it would let two claimants lock different inodes under one name); Windows removes it on release.
        var leftovers = Directory.Exists(dir)
            ? Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).Where(n => !n.EndsWith(RestoreStager.LockSuffix, StringComparison.Ordinal))
                .ToList()
            : [];
        Assert.That(leftovers, Is.Empty, "a failed restore published a bundle or left its staging");
    }

    private (ArchivedWorkloadResult Run, string Dir, long Cut) RestorePastTheCleanBase(bool dropForce)
    {
        var run = RunArchivedWorkload(TestSeed.For("bkp-archive-clean-base"), stepsPerPhase: 4);
        var view = StoreView.Open(StorePath, trustCatalog: false);
        var clean = view.Find(run.Points[1]).Original;
        Assert.That(clean.Offline, Is.True, "premise: the second point is an offline point of a clean close");
        var target = run.Frames.Select(f => f.LastLsn).Where(l => l > clean.PointLsn && run.Expected(l) != run.Expected(clean.PointLsn)).Max();
        var dir = Path.Combine(TestStorage.Root, nameof(RestoreCleanBaseTests), CurrentDatabaseName + ".r");
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, true);
        }

        var outcome = RestoreStager.Run(StorePath, PointSelector.AtLsn(target), dir);
        Assert.That((outcome.PointId, outcome.ForcedCrashRecovery), Is.EqualTo((clean.BackupId, true)), "premise: the clean point is the base");
        var markerPath = Path.Combine(outcome.Target, RestoreMarker.FileName);
        var marker = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllBytes(markerPath), RestoreJsonContext.Default.RestoreMarkerFile);
        Assert.That((marker.FormatVersion, marker.ForceCrashRecovery, marker.TargetLsn, marker.EffectiveLsn), Is.EqualTo((2, true, target, outcome.EffectiveLsn)));
        if (dropForce)
        {
            marker.ForceCrashRecovery = false;
            File.WriteAllBytes(markerPath, RestoreMarker.Serialize(marker));
        }

        return (run, dir, outcome.EffectiveLsn);
    }

    private void AssertTargetState(ArchivedWorkloadResult run, string dir, long cut)
    {
        SuppressArchiving = true;
        try
        {
            using var provider = ProviderFor(dir);
            using var scope = provider.CreateScope();
            var dbe = Open(scope);
            using var t = dbe.CreateQuickTransaction();
            var versioned = t.Query<CompAArch>().Execute().ToDictionary(id => id, id => t.Open(id).Read(CompAArch.A).A);
            var singleVersion = t.Query<SvTestArchetype>().Execute().ToDictionary(id => id, id => t.Open(id).Read(SvTestArchetype.SvComp).Value);
            Assert.That(Diff(run.Expected(cut), versioned, singleVersion), Is.Null, $"{Marker}: the restored state is not the target's");
        }
        finally
        {
            SuppressArchiving = false;
            Directory.Delete(dir, true);
        }
    }
}
