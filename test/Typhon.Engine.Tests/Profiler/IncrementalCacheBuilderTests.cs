using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Typhon.Profiler;

namespace Typhon.Engine.Tests.Profiler;

/// <summary>
/// Phase 1 (#289) — verifies <see cref="IncrementalCacheBuilder"/> produces byte-identical sidecar output to the original
/// <see cref="TraceFileCacheBuilder"/> static implementation, including when records are fed in arbitrary span splits. Also
/// covers builder events, force-flush mid-tick, idempotent <c>FlushTrailingTick</c>, and the pre-tick buffer cap.
/// </summary>
[TestFixture]
public class IncrementalCacheBuilderTests
{
    private const int CommonHeaderSize = 12;

    /// <summary>
    /// Build the same source file via the static façade and via an <see cref="IncrementalCacheBuilder"/> driven manually with
    /// arbitrary feed splits. Both must produce byte-identical sidecar caches.
    /// </summary>
    [TestCase(64)]
    [TestCase(256)]
    [TestCase(4096)]
    [TestCase(64 * 1024)]
    public void Parity_ManualSplitFeed_ProducesIdenticalSidecar(int feedSplitBytes)
    {
        var sourcePath = Path.Combine(Path.GetTempPath(), $"icb-parity-src-{Guid.NewGuid():N}.typhon-trace");
        var cachePathA = Path.Combine(Path.GetTempPath(), $"icb-parity-A-{Guid.NewGuid():N}.typhon-trace-cache");
        var cachePathB = Path.Combine(Path.GetTempPath(), $"icb-parity-B-{Guid.NewGuid():N}.typhon-trace-cache");
        try
        {
            // 5 ticks × 200 events each — exercises tick boundaries without hitting the chunk cap.
            WriteSyntheticTrace(sourcePath, ticks: 5, eventsPerTick: 200);

            // A: built via the static façade (which now delegates to IncrementalCacheBuilder.Build).
            var resultA = TraceFileCacheBuilder.Build(sourcePath, cachePathA);
            Assert.That(resultA.TickCount, Is.EqualTo(5));

            // B: build manually by feeding raw record bytes in chunks of feedSplitBytes.
            var fingerprint = new byte[32];
            TraceFileCacheReader.ComputeSourceFingerprint(sourcePath, fingerprint);
            using (var srcStream = File.OpenRead(sourcePath))
            using (var reader = new TraceFileReader(srcStream))
            {
                var fileHeader = reader.ReadHeader();
                reader.ReadSystemDefinitions();
                reader.ReadArchetypes();
                reader.ReadComponentTypes();
                reader.ReadTracks();
                reader.ReadDags();
                reader.ReadStaticStructures();

                var sink = FileCacheSink.Create(cachePathB);
                var profilerHeader = new ProfilerHeader { Version = fileHeader.Version, TimestampFrequency = fileHeader.TimestampFrequency };
                using var builder = new IncrementalCacheBuilder(sink, ownsSink: true, profilerHeader, fingerprint, reader.SpanNames, reader.EventQueues.ToDictionary(q => q.QueueIndex, q => q.Name));
                while (reader.ReadNextBlock(out var recordBytes, out _))
                {
                    var span = recordBytes.Span;
                    var pos = 0;
                    while (pos < span.Length)
                    {
                        // Cut the feed on a record boundary closest to feedSplitBytes (caller contract: complete records only).
                        var endPos = Math.Min(span.Length, pos + feedSplitBytes);
                        // Walk back to nearest record boundary.
                        var feedEnd = pos;
                        while (feedEnd < endPos)
                        {
                            var size = BinaryPrimitives.ReadUInt16LittleEndian(span[feedEnd..]);
                            if (size < CommonHeaderSize || feedEnd + size > span.Length)
                            {
                                feedEnd = span.Length;
                                break;
                            }
                            if (feedEnd + size > endPos)
                            {
                                if (feedEnd == pos)
                                {
                                    // Single record larger than feedSplitBytes — must include it whole or we can't make progress.
                                    feedEnd += size;
                                }
                                break;
                            }
                            feedEnd += size;
                        }
                        builder.FeedRawRecords(span.Slice(pos, feedEnd - pos));
                        pos = feedEnd;
                    }
                }
            }

            // Compare bytes — the only field that legitimately differs is CreatedUtcTicks. Mask that off (offset 88..96 in CacheHeader).
            CompareCachesIgnoringCreationTime(cachePathA, cachePathB);
        }
        finally
        {
            if (File.Exists(sourcePath)) File.Delete(sourcePath);
            if (File.Exists(cachePathA)) File.Delete(cachePathA);
            if (File.Exists(cachePathB)) File.Delete(cachePathB);
        }
    }

    /// <summary>
    /// Driving the builder produces matching event counts on its <c>TickFinalized</c> / <c>ChunkFlushed</c> stream and its
    /// <c>TickSummaries</c> / <c>ChunkManifest</c> lists.
    /// </summary>
    [Test]
    public void Events_TickFinalizedAndChunkFlushed_MatchListCounts()
    {
        var sourcePath = Path.Combine(Path.GetTempPath(), $"icb-events-{Guid.NewGuid():N}.typhon-trace");
        var cachePath = Path.Combine(Path.GetTempPath(), $"icb-events-{Guid.NewGuid():N}.typhon-trace-cache");
        try
        {
            WriteSyntheticTrace(sourcePath, ticks: 3, eventsPerTick: 100);

            var fingerprint = new byte[32];
            TraceFileCacheReader.ComputeSourceFingerprint(sourcePath, fingerprint);
            var tickEvents = 0;
            var chunkEvents = 0;
            using (var srcStream = File.OpenRead(sourcePath))
            using (var reader = new TraceFileReader(srcStream))
            {
                var fileHeader = reader.ReadHeader();
                reader.ReadSystemDefinitions();
                reader.ReadArchetypes();
                reader.ReadComponentTypes();
                reader.ReadTracks();
                reader.ReadDags();
                reader.ReadStaticStructures();

                var sink = FileCacheSink.Create(cachePath);
                var profilerHeader = new ProfilerHeader { Version = fileHeader.Version, TimestampFrequency = fileHeader.TimestampFrequency };
                using var builder = new IncrementalCacheBuilder(sink, ownsSink: true, profilerHeader, fingerprint, reader.SpanNames, reader.EventQueues.ToDictionary(q => q.QueueIndex, q => q.Name));
                builder.TickFinalized += _ => tickEvents++;
                builder.ChunkFlushed += _ => chunkEvents++;

                while (reader.ReadNextBlock(out var recordBytes, out _))
                {
                    builder.FeedRawRecords(recordBytes.Span);
                }
                // Builder.Dispose() emits the final tick + final chunk events.
                builder.Dispose();

                Assert.That(tickEvents, Is.EqualTo(builder.TickSummaries.Count), "TickFinalized event count == TickSummaries.Count");
                Assert.That(chunkEvents, Is.EqualTo(builder.ChunkManifest.Count), "ChunkFlushed event count == ChunkManifest.Count");
            }
        }
        finally
        {
            if (File.Exists(sourcePath)) File.Delete(sourcePath);
            if (File.Exists(cachePath)) File.Delete(cachePath);
        }
    }

    /// <summary>
    /// Feeding half a tick, calling <c>FlushCurrentChunk</c>, feeding the rest: the chunk that contains the second half must
    /// be marked as a continuation of the first.
    /// </summary>
    [Test]
    public void FlushCurrentChunk_MidTick_NextChunkMarkedAsContinuation()
    {
        var sourcePath = Path.Combine(Path.GetTempPath(), $"icb-flushmid-{Guid.NewGuid():N}.typhon-trace");
        var cachePath = Path.Combine(Path.GetTempPath(), $"icb-flushmid-{Guid.NewGuid():N}.typhon-trace-cache");
        try
        {
            // Single tick with 1000 events — well under the chunk caps so it'd normally be a single chunk.
            WriteSyntheticTrace(sourcePath, ticks: 1, eventsPerTick: 1000);

            var fingerprint = new byte[32];
            TraceFileCacheReader.ComputeSourceFingerprint(sourcePath, fingerprint);
            using (var srcStream = File.OpenRead(sourcePath))
            using (var reader = new TraceFileReader(srcStream))
            {
                var fileHeader = reader.ReadHeader();
                reader.ReadSystemDefinitions();
                reader.ReadArchetypes();
                reader.ReadComponentTypes();
                reader.ReadTracks();
                reader.ReadDags();
                reader.ReadStaticStructures();

                var sink = FileCacheSink.Create(cachePath);
                var profilerHeader = new ProfilerHeader { Version = fileHeader.Version, TimestampFrequency = fileHeader.TimestampFrequency };
                using var builder = new IncrementalCacheBuilder(sink, ownsSink: true, profilerHeader, fingerprint, reader.SpanNames, reader.EventQueues.ToDictionary(q => q.QueueIndex, q => q.Name));

                reader.ReadNextBlock(out var recordBytes, out _);
                var span = recordBytes.Span;

                // Feed first half (round to record boundary).
                var halfBytes = span.Length / 2;
                var feedEnd = 0;
                while (feedEnd < halfBytes)
                {
                    var size = BinaryPrimitives.ReadUInt16LittleEndian(span[feedEnd..]);
                    feedEnd += size;
                }
                builder.FeedRawRecords(span[..feedEnd]);

                // Mid-tick force-flush.
                Assert.That(builder.FlushCurrentChunk(), Is.True, "FlushCurrentChunk should report it produced a chunk");
                Assert.That(builder.ChunkManifest.Count, Is.EqualTo(1));
                Assert.That(builder.ChunkManifest[0].Flags & TraceFileCacheConstants.FlagIsContinuation, Is.EqualTo(0u),
                    "first chunk must NOT have continuation flag set");

                // Feed remaining bytes.
                builder.FeedRawRecords(span[feedEnd..]);
                builder.Dispose();

                Assert.That(builder.ChunkManifest.Count, Is.EqualTo(2), "two chunks total — original + continuation");
                Assert.That(builder.ChunkManifest[1].Flags & TraceFileCacheConstants.FlagIsContinuation, Is.EqualTo(TraceFileCacheConstants.FlagIsContinuation),
                    "second chunk must have continuation flag set");
                Assert.That(builder.ChunkManifest[0].FromTick, Is.EqualTo(1u));
                Assert.That(builder.ChunkManifest[1].FromTick, Is.EqualTo(1u));
                Assert.That(builder.ChunkManifest[1].ToTick, Is.EqualTo(2u));
            }
        }
        finally
        {
            if (File.Exists(sourcePath)) File.Delete(sourcePath);
            if (File.Exists(cachePath)) File.Delete(cachePath);
        }
    }

    /// <summary>
    /// Calling <c>FlushTrailingTick</c> twice produces no extra tick summary the second time.
    /// </summary>
    [Test]
    public void FlushTrailingTick_IsIdempotent()
    {
        var sourcePath = Path.Combine(Path.GetTempPath(), $"icb-trail-{Guid.NewGuid():N}.typhon-trace");
        var cachePath = Path.Combine(Path.GetTempPath(), $"icb-trail-{Guid.NewGuid():N}.typhon-trace-cache");
        try
        {
            WriteSyntheticTrace(sourcePath, ticks: 2, eventsPerTick: 50);

            var fingerprint = new byte[32];
            TraceFileCacheReader.ComputeSourceFingerprint(sourcePath, fingerprint);
            using (var srcStream = File.OpenRead(sourcePath))
            using (var reader = new TraceFileReader(srcStream))
            {
                var fileHeader = reader.ReadHeader();
                reader.ReadSystemDefinitions();
                reader.ReadArchetypes();
                reader.ReadComponentTypes();
                reader.ReadTracks();
                reader.ReadDags();
                reader.ReadStaticStructures();

                var sink = FileCacheSink.Create(cachePath);
                var profilerHeader = new ProfilerHeader { Version = fileHeader.Version, TimestampFrequency = fileHeader.TimestampFrequency };
                using var builder = new IncrementalCacheBuilder(sink, ownsSink: true, profilerHeader, fingerprint, reader.SpanNames, reader.EventQueues.ToDictionary(q => q.QueueIndex, q => q.Name));
                while (reader.ReadNextBlock(out var recordBytes, out _))
                {
                    builder.FeedRawRecords(recordBytes.Span);
                }
                var beforeCount = builder.TickSummaries.Count;
                builder.FlushTrailingTick();
                var afterFirst = builder.TickSummaries.Count;
                builder.FlushTrailingTick();
                var afterSecond = builder.TickSummaries.Count;

                Assert.That(afterFirst, Is.EqualTo(beforeCount + 1), "first call finalizes the trailing tick");
                Assert.That(afterSecond, Is.EqualTo(afterFirst), "second call is a no-op");
            }
        }
        finally
        {
            if (File.Exists(sourcePath)) File.Delete(sourcePath);
            if (File.Exists(cachePath)) File.Delete(cachePath);
        }
    }

    /// <summary>
    /// #289 — pre-tick records of ANY kind get buffered (not just the old whitelist) and emitted as a synthetic
    /// tick 0. AntHill spawns 200K entities before the runtime's first TickStart; those EcsSpawn records used to be
    /// silently dropped. The fix: buffer every pre-tick record up to <see cref="IncrementalCacheBuilder.PreTickBufferCap"/>,
    /// flush as chunk 0 [FromTick=0, ToTick=1) with IsContinuation=true, synthesize a TickSummary for tick 0.
    /// </summary>
    [Test]
    public void PreTickRecords_OfArbitraryKind_AreBufferedNotDropped()
    {
        // 100 fake EcsSpawn records pre-tick + 1 TickStart + 5 in-tick records.
        const int recordSize = CommonHeaderSize;
        const int preTickCount = 100;
        const int inTickCount = 5;
        var totalRecords = preTickCount + 1 + inTickCount;
        var buffer = new byte[totalRecords * recordSize];
        long ts = 100;
        var idx = 0;
        for (var i = 0; i < preTickCount; i++, idx++)
        {
            var offset = idx * recordSize;
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), (ushort)recordSize);
            buffer[offset + 2] = (byte)TraceEventKind.EcsSpawn;
            buffer[offset + 3] = 0;
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(offset + 4, 8), ts++);
        }
        // TickStart(1)
        {
            var offset = idx++ * recordSize;
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), (ushort)recordSize);
            buffer[offset + 2] = (byte)TraceEventKind.TickStart;
            buffer[offset + 3] = 0;
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(offset + 4, 8), ts++);
        }
        for (var i = 0; i < inTickCount; i++, idx++)
        {
            var offset = idx * recordSize;
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), (ushort)recordSize);
            buffer[offset + 2] = (byte)TraceEventKind.Instant;
            buffer[offset + 3] = 0;
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(offset + 4, 8), ts++);
        }

        var fingerprint = new byte[32];
        var profilerHeader = new ProfilerHeader { Version = TraceFileHeader.CurrentVersion, TimestampFrequency = 10_000_000 };
        var sink = new MemorySink();
        var builder = new IncrementalCacheBuilder(sink, ownsSink: true, profilerHeader, fingerprint, new Dictionary<int, string>(), new Dictionary<ushort, string>());
        builder.FeedRawRecords(buffer);
        builder.Dispose();   // flushes the trailing tick-1 chunk

        // Two chunks: tick 0 (pre-tick records) + tick 1 (TickStart + in-tick records).
        Assert.That(sink.Chunks.Count, Is.EqualTo(2), "tick 0 (pre-tick) chunk + tick 1 chunk");
        Assert.That(CountRecords(sink.Chunks[0]), Is.EqualTo(preTickCount),
            "tick-0 chunk holds all pre-tick records");
        Assert.That(CountRecords(sink.Chunks[1]), Is.EqualTo(1 + inTickCount),
            "tick-1 chunk holds the TickStart + in-tick records");
        Assert.That(builder.TickSummaries.Count, Is.EqualTo(2), "two summaries: synthetic tick 0 + real tick 1");
        Assert.That(builder.TickSummaries[0].TickNumber, Is.EqualTo(0u), "first summary is tick 0");
        Assert.That(builder.TickSummaries[0].EventCount, Is.EqualTo((uint)preTickCount), "tick 0 holds pre-tick events");
        Assert.That(builder.TickSummaries[1].TickNumber, Is.EqualTo(1u), "second summary is tick 1");
        var preTickEntry = builder.ChunkManifest[0];
        Assert.That(preTickEntry.FromTick, Is.EqualTo(0u));
        Assert.That(preTickEntry.ToTick, Is.EqualTo(1u));
        Assert.That(preTickEntry.Flags & TraceFileCacheConstants.FlagIsContinuation, Is.EqualTo(TraceFileCacheConstants.FlagIsContinuation),
            "tick-0 chunk uses IsContinuation so the client decoder seeds currentTick=0");
        var tickOneEntry = builder.ChunkManifest[1];
        Assert.That(tickOneEntry.FromTick, Is.EqualTo(1u));
        Assert.That(tickOneEntry.Flags & TraceFileCacheConstants.FlagIsContinuation, Is.EqualTo(0u),
            "tick-1 chunk is a normal (non-continuation) chunk");
    }

    /// <summary>
    /// Tick control (#1695, design Runtime/17 §8): the span between the RuntimeControl record that reported Paused and the next TickStart is folded into
    /// that tick's <see cref="TickSummary.HeldBeforeUs"/> — a step out of the hold included, and StartPaused's hold before the first tick too.
    /// </summary>
    [Test]
    public void HeldSpans_AreFoldedIntoTheNextTicksHeldBeforeUs()
    {
        const long f = 10_000_000; // 10 MHz: 10 ticks per µs
        var records = new List<byte[]>
        {
            RuntimeControl(ts: 0, action: 0, newState: 2),            // Start, held (StartPaused)
            Instant(TraceEventKind.TickStart, 5_000),                  // tick 1: 500 µs held before it
            Instant(TraceEventKind.TickEnd, 6_000, 0, 1),
            Instant(TraceEventKind.TickStart, 10_000),                 // tick 2: not after a hold
            Instant(TraceEventKind.TickEnd, 11_000, 0, 1),
            RuntimeControl(ts: 12_000, action: 1, newState: 2),        // Pause reached
            RuntimeControl(ts: 50_000, action: 3, newState: 3),        // Step out of the hold
            Instant(TraceEventKind.TickStart, 52_000),                 // tick 3: 4 000 µs held before it (12 000 → 52 000)
            Instant(TraceEventKind.TickEnd, 53_000, 0, 1),
            RuntimeControl(ts: 53_500, action: 4, newState: 2),        // HoldReached: the step ran out
            RuntimeControl(ts: 70_000, action: 7, newState: 2),        // a scale change while held does not reopen the span
            RuntimeControl(ts: 90_000, action: 2, newState: 1),        // Resume
            Instant(TraceEventKind.TickStart, 90_100),                 // tick 4: 3 660 µs (53 500 → 90 100)
            Instant(TraceEventKind.TickEnd, 91_000, 0, 1),
            Instant(TraceEventKind.TickStart, 95_000),                 // closes tick 4
        };
        var feed = records.SelectMany(r => r).ToArray();

        var summaries = new List<TickSummary>();
        using var stream = new MemoryStream();
        var sink = new AppendOnlyChunkSink(stream, ownsStream: false);
        var header = new ProfilerHeader { Version = TraceFileHeader.CurrentVersion, TimestampFrequency = f };
        using (var builder = new IncrementalCacheBuilder(sink, ownsSink: true, header, new byte[32], null, null))
        {
            builder.TickFinalized += summaries.Add;
            builder.FeedRawRecords(feed);
        }

        var byTick = summaries.ToDictionary(s => s.TickNumber, s => s.HeldBeforeUs);
        Assert.Multiple(() =>
        {
            Assert.That(byTick[1], Is.EqualTo(500u), "StartPaused: held from Start to the first tick");
            Assert.That(byTick[2], Is.Zero, "no hold before tick 2");
            Assert.That(byTick[3], Is.EqualTo(4_000u), "Pause → Step → tick: the whole held span, the step's start included");
            Assert.That(byTick[4], Is.EqualTo(3_660u), "HoldReached → Resume → tick, with a scale change inside the hold");
        });
    }

    /// <summary>
    /// Review 3: the Paused record is emitted on the delivering thread, so stream order is not time order. A held span is placed by timestamp: a record
    /// that reaches the stream after the TickStart that ended its hold still lands on that tick, and one that overtakes a TickStart which began before
    /// the hold waits for the next tick.
    /// </summary>
    [Test]
    public void HeldSpans_ArePlacedByTimestamp_NotByStreamOrder()
    {
        const long f = 10_000_000; // 10 ticks per µs
        var records = new List<byte[]>
        {
            Instant(TraceEventKind.TickStart, 10_000),                 // tick 1
            Instant(TraceEventKind.TickEnd, 11_000, 0, 1),
            Instant(TraceEventKind.TickStart, 20_000),                 // tick 2 — its hold's Paused record arrives after it
            RuntimeControl(ts: 12_000, action: 1, newState: 2),        // late: held 12 000 → 20 000 = 800 µs, on tick 2
            Instant(TraceEventKind.TickEnd, 21_000, 0, 1),
            RuntimeControl(ts: 32_000, action: 1, newState: 2),        // early: overtakes tick 3's TickStart, which began before the hold
            Instant(TraceEventKind.TickStart, 30_000),                 // tick 3 — not after a hold
            Instant(TraceEventKind.TickEnd, 31_000, 0, 1),
            Instant(TraceEventKind.TickStart, 40_000),                 // tick 4 — held 32 000 → 40 000 = 800 µs
            Instant(TraceEventKind.TickEnd, 41_000, 0, 1),
            Instant(TraceEventKind.TickStart, 50_000),                 // tick 5
            RuntimeControl(ts: 35_000, action: 1, newState: 2),        // older than tick 4's start: its row is final, dropped
            Instant(TraceEventKind.TickEnd, 51_000, 0, 1),
            Instant(TraceEventKind.TickStart, 60_000),                 // closes tick 5
        };
        var feed = records.SelectMany(r => r).ToArray();

        var summaries = new List<TickSummary>();
        using var stream = new MemoryStream();
        var sink = new AppendOnlyChunkSink(stream, ownsStream: false);
        var header = new ProfilerHeader { Version = TraceFileHeader.CurrentVersion, TimestampFrequency = f };
        using (var builder = new IncrementalCacheBuilder(sink, ownsSink: true, header, new byte[32], null, null))
        {
            builder.TickFinalized += summaries.Add;
            builder.FeedRawRecords(feed);
        }

        var byTick = summaries.ToDictionary(s => s.TickNumber, s => s.HeldBeforeUs);
        Assert.Multiple(() =>
        {
            Assert.That(byTick[1], Is.Zero);
            Assert.That(byTick[2], Is.EqualTo(800u), "a late Paused record lands on the tick whose start ended its hold");
            Assert.That(byTick[3], Is.Zero, "a TickStart that began before the hold does not take it");
            Assert.That(byTick[4], Is.EqualTo(800u), "the early record's hold ends at the next TickStart after it");
            Assert.That(byTick[5], Is.Zero, "a record older than the previous tick's start never lands on the wrong tick");
        });
    }

    private static byte[] Instant(TraceEventKind kind, long ts, params byte[] payload)
    {
        var r = new byte[CommonHeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(r, (ushort)r.Length);
        r[2] = (byte)kind;
        BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(4), ts);
        payload.CopyTo(r, CommonHeaderSize);
        return r;
    }

    private static byte[] RuntimeControl(long ts, byte action, byte newState)
    {
        var payload = new byte[15];
        payload[0] = action;
        payload[1] = newState;
        BinaryPrimitives.WriteDoubleLittleEndian(payload.AsSpan(7), 1.0);
        return Instant(TraceEventKind.RuntimeControl, ts, payload);
    }

    private static int CountRecords(byte[] chunkBytes)
    {
        var pos = 0;
        var recordCount = 0;
        while (pos + CommonHeaderSize <= chunkBytes.Length)
        {
            var sz = BinaryPrimitives.ReadUInt16LittleEndian(chunkBytes.AsSpan(pos));
            if (sz < CommonHeaderSize) break;
            recordCount++;
            pos += sz;
        }
        return recordCount;
    }

    /// <summary>
    /// Pre-tick records overflow the cap → the excess is counted in <c>PreTickDroppedBytes</c>.
    /// </summary>
    [Test]
    public void PreTickBuffer_CapsAtConfiguredLimit()
    {
        // Synthesize enough pre-tick records (GC starts) to overflow PreTickBufferCap with no TickStart at all. Not ThreadInfo: those are exempt
        // from the cap (ThreadTableCacheTests).
        const int recordSize = CommonHeaderSize;
        var bigRecordCount = (IncrementalCacheBuilder.PreTickBufferCap / recordSize) + 5_000;
        var buffer = new byte[bigRecordCount * recordSize];
        for (var i = 0; i < bigRecordCount; i++)
        {
            var offset = i * recordSize;
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), (ushort)recordSize);
            buffer[offset + 2] = (byte)TraceEventKind.GcStart;
            buffer[offset + 3] = 0; // threadSlot
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(offset + 4, 8), 100 + i);
        }

        var fingerprint = new byte[32];
        var profilerHeader = new ProfilerHeader { Version = TraceFileHeader.CurrentVersion, TimestampFrequency = 10_000_000 };
        var sink = new MemorySink();
        using var builder = new IncrementalCacheBuilder(sink, ownsSink: true, profilerHeader, fingerprint, new Dictionary<int, string>(), new Dictionary<ushort, string>());
        builder.FeedRawRecords(buffer);

        Assert.That(builder.PreTickDroppedBytes, Is.GreaterThan(0L), "expected drops once the buffer hits its cap");
        Assert.That(builder.TickSummaries.Count, Is.EqualTo(0), "no TickStart was emitted, so no tick summary should be finalized");
    }

    /// <summary>
    /// In-memory <see cref="ICacheChunkSink"/> for tests that don't care about file output.
    /// </summary>
    private sealed class MemorySink : ICacheChunkSink
    {
        public bool SupportsTrailer => false;
        public List<byte[]> Chunks { get; } = new();
        private long _offset;

        public (long CacheOffset, uint CompressedLength, uint UncompressedLength) AppendChunk(ReadOnlySpan<byte> uncompressedRecords)
        {
            var copy = uncompressedRecords.ToArray();
            Chunks.Add(copy);
            var off = _offset;
            _offset += copy.Length;
            return (off, (uint)copy.Length, (uint)copy.Length);
        }
        public void WriteTrailer(IReadOnlyList<TickSummary> ts, in GlobalMetricsFixed gm, IReadOnlyList<SystemAggregateDuration> sa,
            IReadOnlyList<ChunkManifestEntry> cm, IReadOnlyDictionary<int, string> sn, ReadOnlySpan<byte> sourceMetadataBytes, in CacheHeader h,
            IReadOnlyList<SystemTickSummary> sts, IReadOnlyList<QueueTickSummary> qts, IReadOnlyList<PostTickSummary> pts,
            IReadOnlyDictionary<ushort, string> qIdToName, IReadOnlyList<SystemArchetypeTouchSummary> sat,
            IReadOnlyList<EntityLifecycleRun> elr, IReadOnlyList<ThreadTableEntry> threads)
            => throw new NotSupportedException("MemorySink does not support trailer.");
        public void Dispose() { }
    }

    private static void CompareCachesIgnoringCreationTime(string pathA, string pathB)
    {
        var a = File.ReadAllBytes(pathA);
        var b = File.ReadAllBytes(pathB);
        Assert.That(a.Length, Is.EqualTo(b.Length), "cache file sizes must match exactly");

        // CacheHeader.CreatedUtcTicks is at offset 64 (Magic 0..4, Version 4..6, Flags 6..8, SourceFingerprint 8..40,
        // SourceVersion 40..42, ChunkerVersion 42..44, SectionTableOffset 44..52, SectionTableLength 52..60, CreatedUtcTicks 60..68).
        // Wait: layout is Pack=1 sequential — let's compute it:
        //   Magic u32 @0, Version u16 @4, Flags u16 @6, SourceFingerprint[32] @8, SourceVersion u16 @40, ChunkerVersion u16 @42,
        //   SectionTableOffset i64 @44, SectionTableLength i64 @52, CreatedUtcTicks i64 @60.
        const int CreatedUtcTicksOffset = 60;
        const int CreatedUtcTicksLength = 8;
        for (var i = 0; i < a.Length; i++)
        {
            if (i >= CreatedUtcTicksOffset && i < CreatedUtcTicksOffset + CreatedUtcTicksLength)
            {
                continue; // skip CreatedUtcTicks — legitimate diff.
            }
            if (a[i] != b[i])
            {
                Assert.Fail($"byte mismatch at offset {i}: A=0x{a[i]:X2} B=0x{b[i]:X2}");
            }
        }
    }

    /// <summary>
    /// Writes a minimal <c>.typhon-trace</c> v3 file with the given tick + event distribution. Each record is 12 bytes
    /// (common header only); first record per tick is <see cref="TraceEventKind.TickStart"/>, the rest are
    /// <see cref="TraceEventKind.Instant"/>.
    /// </summary>
    /// <summary>
    /// End-to-end regression for the queue-name propagation gap that caused the Workbench's aggregate endpoint to
    /// reject queue queries even when topology declared the queues (AntHill demo: "No queue named 'AntDied' in
    /// topology" / fix in IncrementalCacheBuilder ctor `queueNames` arg). Writes a trace with a non-empty
    /// <c>EventQueueCatalog</c>, runs it through <see cref="IncrementalCacheBuilder.Build"/>, then verifies the
    /// resulting cache's <see cref="TraceFileCacheReader.QueueIdToName"/> table contains every entry. Before the fix
    /// this dictionary was empty regardless of catalog contents — the bug shipped because no test exercised the
    /// trace → cache pipeline end-to-end for queue names (V12CacheRoundTripTests tested only the *format* round-trip
    /// with a hand-crafted dict).
    /// </summary>
    [Test]
    public void Build_PropagatesEventQueueCatalogIntoQueueNameTable()
    {
        var sourcePath = Path.Combine(Path.GetTempPath(), $"icb-qnames-{Guid.NewGuid():N}.typhon-trace");
        var cachePath = Path.Combine(Path.GetTempPath(), $"icb-qnames-{Guid.NewGuid():N}.typhon-trace-cache");
        var catalog = new[]
        {
            new EventQueueRecord { QueueIndex = 0, Name = "AntDied",       Capacity = 4096, EventTypeName = "AntHill.Core.AntDiedEvent" },
            new EventQueueRecord { QueueIndex = 1, Name = "FoodPickedUp",  Capacity = 4096, EventTypeName = "AntHill.Core.FoodPickedUpEvent" },
            new EventQueueRecord { QueueIndex = 2, Name = "FoodDelivered", Capacity = 4096, EventTypeName = "AntHill.Core.FoodDeliveredEvent" },
        };
        try
        {
            WriteSyntheticTrace(sourcePath, ticks: 1, eventsPerTick: 10, eventQueueCatalog: catalog);

            TraceFileCacheBuilder.Build(sourcePath, cachePath);

            using var cacheStream = File.OpenRead(cachePath);
            using var cacheReader = new TraceFileCacheReader(cacheStream);
            Assert.That(cacheReader.QueueIdToName, Has.Count.EqualTo(3),
                "All three queues from the EventQueueCatalog must land in the cache's QueueNameTable section");
            Assert.That(cacheReader.QueueIdToName[0], Is.EqualTo("AntDied"));
            Assert.That(cacheReader.QueueIdToName[1], Is.EqualTo("FoodPickedUp"));
            Assert.That(cacheReader.QueueIdToName[2], Is.EqualTo("FoodDelivered"));
        }
        finally
        {
            if (File.Exists(sourcePath)) File.Delete(sourcePath);
            if (File.Exists(cachePath)) File.Delete(cachePath);
        }
    }

    private static void WriteSyntheticTrace(string path, int ticks, int eventsPerTick, EventQueueRecord[] eventQueueCatalog = null)
    {
        using var fs = File.Create(path);
        using var writer = new TraceFileWriter(fs);

        var header = new TraceFileHeader
        {
            Magic = TraceFileHeader.MagicValue,
            Version = TraceFileHeader.CurrentVersion,
            Flags = 0,
            TimestampFrequency = 10_000_000,
            BaseTickRate = 1_000,
            WorkerCount = 1,
            SystemCount = 0,
            ArchetypeCount = 0,
            ComponentTypeCount = 0,
            CreatedUtcTicks = DateTime.UtcNow.Ticks,
            SamplingSessionStartQpc = 0,
        };
        writer.WriteHeader(in header);
        writer.WriteSystemDefinitions(ReadOnlySpan<SystemDefinitionRecord>.Empty);
        writer.WriteArchetypes(ReadOnlySpan<ArchetypeRecord>.Empty);
        writer.WriteComponentTypes(ReadOnlySpan<ComponentTypeRecord>.Empty);
        writer.WriteTracks(ReadOnlySpan<TrackRecord>.Empty);
        writer.WriteDags(ReadOnlySpan<DagRecord>.Empty);
        if (eventQueueCatalog == null)
        {
            writer.WriteEmptyStaticStructures();
        }
        else
        {
            // Mirror WriteEmptyStaticStructures's ordering but inject the caller-supplied EventQueueCatalog so we can
            // exercise the queue-name propagation path end-to-end.
            writer.WriteComponentDefinitions(ReadOnlySpan<ComponentDefinitionRecord>.Empty);
            writer.WriteArchetypeDefinitions(ReadOnlySpan<ArchetypeDefinitionRecord>.Empty);
            writer.WriteIndexCatalog(ReadOnlySpan<IndexCatalogEntry>.Empty);
            writer.WriteRuntimeConfig(null);
            writer.WriteEventQueueCatalog(eventQueueCatalog);
            writer.WriteResourceGraphSnapshot(ReadOnlySpan<ResourceGraphNodeRecord>.Empty);
        }

        const int maxRecordsPerBlock = TraceFileWriter.MaxBlockBytes / CommonHeaderSize;
        var blockBuf = new byte[maxRecordsPerBlock * CommonHeaderSize];

        var totalRecords = ticks * eventsPerTick;
        var written = 0;
        var perTickIdx = 0;
        long ts = 100;
        while (written < totalRecords)
        {
            var recordsThisBlock = Math.Min(maxRecordsPerBlock, totalRecords - written);
            for (var r = 0; r < recordsThisBlock; r++)
            {
                var isTickStart = perTickIdx == 0;
                var kind = isTickStart ? (byte)TraceEventKind.TickStart : (byte)TraceEventKind.Instant;
                var offset = r * CommonHeaderSize;
                BinaryPrimitives.WriteUInt16LittleEndian(blockBuf.AsSpan(offset, 2), CommonHeaderSize);
                blockBuf[offset + 2] = kind;
                blockBuf[offset + 3] = 0;
                BinaryPrimitives.WriteInt64LittleEndian(blockBuf.AsSpan(offset + 4, 8), ts);
                ts++;
                written++;
                perTickIdx++;
                if (perTickIdx >= eventsPerTick)
                {
                    perTickIdx = 0;
                }
            }
            writer.WriteRecords(blockBuf.AsSpan(0, recordsThisBlock * CommonHeaderSize), recordsThisBlock);
        }

        writer.WriteSpanNames(new Dictionary<int, string>());
        writer.Flush();
    }
}
