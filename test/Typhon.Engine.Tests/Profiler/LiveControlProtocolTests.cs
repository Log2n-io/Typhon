using System;
using System.Buffers.Binary;
using System.IO;
using NUnit.Framework;
using Typhon.Profiler;

namespace Typhon.Engine.Tests.Profiler;

/// <summary>
/// The live-attach control channel's frames (ADR-078, design Runtime/17 §7.3) round-trip through <see cref="LiveControlProtocol"/>, its decoders
/// reject what the receiver must not act on, and the pinned wire values hold.
/// </summary>
[TestFixture]
public class LiveControlProtocolTests
{
    private static LiveControlToken SampleToken()
    {
        Span<byte> raw = stackalloc byte[LiveControlProtocol.TokenBytes];
        for (var i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)(i * 7 + 3);
        }
        return LiveControlToken.From(raw);
    }

    private static (LiveFrameType Type, byte[] Payload) Split(ReadOnlySpan<byte> frame)
    {
        var (type, length) = LiveStreamProtocol.ReadFrameHeader(frame);
        Assert.That(frame.Length, Is.EqualTo(LiveStreamProtocol.FrameHeaderSize + length), "the header's length covers exactly the payload");
        return (type, frame[LiveStreamProtocol.FrameHeaderSize..].ToArray());
    }

    [Test]
    public void Wire_values_are_pinned()
    {
        Assert.Multiple(() =>
        {
            Assert.That((byte)LiveFrameType.ControlState, Is.EqualTo(6));
            Assert.That((byte)LiveFrameType.ControlHello, Is.EqualTo(0x81));
            Assert.That((byte)LiveFrameType.Pause, Is.EqualTo(0x82));
            Assert.That((byte)LiveFrameType.Resume, Is.EqualTo(0x83));
            Assert.That((byte)LiveFrameType.Step, Is.EqualTo(0x84));
            Assert.That((byte)LiveFrameType.SetScale, Is.EqualTo(0x85));
            Assert.That((byte)LiveFrameType.LeasePing, Is.EqualTo(0x86));

            Assert.That((byte)LiveRunState.NotStarted, Is.EqualTo(0));
            Assert.That((byte)LiveRunState.Running, Is.EqualTo(1));
            Assert.That((byte)LiveRunState.Paused, Is.EqualTo(2));
            Assert.That((byte)LiveRunState.Stepping, Is.EqualTo(3));
            Assert.That((byte)LiveRunState.Stopped, Is.EqualTo(4));
            Assert.That((byte)LiveRunState.Faulted, Is.EqualTo(5));

            Assert.That((byte)LiveControlFlags.Allowed, Is.EqualTo(1));
            Assert.That((byte)LiveControlFlags.Controller, Is.EqualTo(2));
            Assert.That((byte)LiveControlFlags.Terminal, Is.EqualTo(4));
        });
    }

    [Test]
    public void Every_command_frame_fits_the_inbound_cap()
    {
        Assert.Multiple(() =>
        {
            Assert.That(LiveControlProtocol.ControlHelloFrameBytes, Is.LessThanOrEqualTo(LiveControlProtocol.MaxInboundFrameBytes));
            Assert.That(LiveControlProtocol.SeqFrameBytes, Is.LessThanOrEqualTo(LiveControlProtocol.MaxInboundFrameBytes));
            Assert.That(LiveControlProtocol.StepFrameBytes, Is.LessThanOrEqualTo(LiveControlProtocol.MaxInboundFrameBytes));
            Assert.That(LiveControlProtocol.SetScaleFrameBytes, Is.LessThanOrEqualTo(LiveControlProtocol.MaxInboundFrameBytes));
            Assert.That(LiveControlProtocol.LeasePingFrameBytes, Is.LessThanOrEqualTo(LiveControlProtocol.MaxInboundFrameBytes));
            Assert.That(LiveControlProtocol.MaxInboundFrameBytes, Is.EqualTo(64));
        });
    }

    [Test]
    public void ControlHello_round_trips_version_and_mac()
    {
        var token = SampleToken(); // stands in for a MAC: the hello carries 32 opaque bytes
        var frame = new byte[LiveControlProtocol.ControlHelloFrameBytes];
        Assert.That(LiveControlProtocol.WriteControlHello(frame, token), Is.EqualTo(frame.Length));

        var (type, payload) = Split(frame);
        Assert.That(type, Is.EqualTo(LiveFrameType.ControlHello));
        Assert.That(LiveControlProtocol.TryReadCommand(type, payload, out var cmd), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(cmd.Type, Is.EqualTo(LiveFrameType.ControlHello));
            Assert.That(cmd.Version, Is.EqualTo(LiveControlProtocol.Version));
            Assert.That(cmd.Mac.FixedTimeEquals(token), Is.True);
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(payload), Is.EqualTo(LiveControlProtocol.Version), "u16 version, little-endian, first");
        });
    }

    /// <summary>Review 3: the hello proves the token without carrying it — HMAC-SHA256 keyed by the token over the connection's nonce.</summary>
    [Test]
    public void The_hello_mac_is_HMAC_SHA256_of_the_nonce_keyed_by_the_token_and_differs_per_nonce()
    {
        var token = SampleToken();
        var nonce = LiveControlProtocol.NewNonce();
        var mac = LiveControlProtocol.ComputeHelloMac(token, nonce);
        var expected = System.Security.Cryptography.HMACSHA256.HashData(((ReadOnlySpan<byte>)token).ToArray(), ((ReadOnlySpan<byte>)nonce).ToArray());
        Assert.Multiple(() =>
        {
            Assert.That(((ReadOnlySpan<byte>)mac).ToArray(), Is.EqualTo(expected));
            Assert.That(mac.FixedTimeEquals(token), Is.False, "the token itself never travels");
            Assert.That(LiveControlProtocol.ComputeHelloMac(token, LiveControlProtocol.NewNonce()).FixedTimeEquals(mac), Is.False,
                "a hello captured on one connection is worthless on the next");
            Assert.That(LiveControlProtocol.NewNonce().FixedTimeEquals(nonce), Is.False, "nonces are fresh");
        });
    }

    [Test]
    public void A_different_token_does_not_compare_equal()
    {
        var token = SampleToken();
        Span<byte> other = stackalloc byte[LiveControlProtocol.TokenBytes];
        ((ReadOnlySpan<byte>)token).CopyTo(other);
        other[31] ^= 1;
        Assert.That(LiveControlToken.From(other).FixedTimeEquals(token), Is.False);
    }

    [TestCase(LiveFrameType.Pause)]
    [TestCase(LiveFrameType.Resume)]
    public void Pause_and_resume_round_trip_their_sequence(LiveFrameType kind)
    {
        var frame = new byte[LiveControlProtocol.SeqFrameBytes];
        var written = kind == LiveFrameType.Pause ? LiveControlProtocol.WritePause(frame, 0xDEADBEEF) : LiveControlProtocol.WriteResume(frame, 0xDEADBEEF);
        Assert.That(written, Is.EqualTo(frame.Length));

        var (type, payload) = Split(frame);
        Assert.That(LiveControlProtocol.TryReadCommand(type, payload, out var cmd), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(cmd.Type, Is.EqualTo(kind));
            Assert.That(cmd.Seq, Is.EqualTo(0xDEADBEEF));
        });
    }

    [Test]
    public void Step_round_trips_sequence_and_count()
    {
        var frame = new byte[LiveControlProtocol.StepFrameBytes];
        LiveControlProtocol.WriteStep(frame, 42, 7);

        var (type, payload) = Split(frame);
        Assert.That(LiveControlProtocol.TryReadCommand(type, payload, out var cmd), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(cmd.Type, Is.EqualTo(LiveFrameType.Step));
            Assert.That(cmd.Seq, Is.EqualTo(42u));
            Assert.That(cmd.Steps, Is.EqualTo(7u));
        });
    }

    [TestCase(0.25)]
    [TestCase(1.0)]
    [TestCase(64.0)]
    [TestCase(double.PositiveInfinity)]
    public void SetScale_round_trips_including_unpaced(double scale)
    {
        var frame = new byte[LiveControlProtocol.SetScaleFrameBytes];
        LiveControlProtocol.WriteSetScale(frame, 9, scale);

        var (type, payload) = Split(frame);
        Assert.That(LiveControlProtocol.TryReadCommand(type, payload, out var cmd), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(cmd.Type, Is.EqualTo(LiveFrameType.SetScale));
            Assert.That(cmd.Seq, Is.EqualTo(9u));
            Assert.That(cmd.Scale, Is.EqualTo(scale));
        });
    }

    [Test]
    public void LeasePing_is_an_empty_frame()
    {
        var frame = new byte[LiveControlProtocol.LeasePingFrameBytes];
        Assert.That(LiveControlProtocol.WriteLeasePing(frame), Is.EqualTo(LiveStreamProtocol.FrameHeaderSize));

        var (type, payload) = Split(frame);
        Assert.That(payload, Is.Empty);
        Assert.That(LiveControlProtocol.TryReadCommand(type, payload, out var cmd), Is.True);
        Assert.That(cmd.Type, Is.EqualTo(LiveFrameType.LeasePing));
    }

    [Test]
    public void ControlState_round_trips_every_field()
    {
        var state = new LiveControlState(
            LiveRunState.Stepping,
            LiveControlFlags.Allowed | LiveControlFlags.Controller,
            TickNumber: 1_234_567_890_123,
            Scale: double.PositiveInfinity,
            AchievedScale: 12.5,
            StepsPending: 3,
            LeaseMs: 10_000,
            AckSeq: 77,
            Reason: "réduit — ok",
            MaxTimeScale: 16,
            Nonce: LiveControlProtocol.NewNonce());
        var frame = new byte[LiveControlProtocol.ControlStateFrameBytes(state.Reason)];
        Assert.That(LiveControlProtocol.WriteControlState(frame, state), Is.EqualTo(frame.Length));

        var (type, payload) = Split(frame);
        Assert.That(type, Is.EqualTo(LiveFrameType.ControlState));
        Assert.That(LiveControlProtocol.TryReadControlState(payload, out var decoded), Is.True);
        Assert.That(decoded, Is.EqualTo(state));
        Assert.Multiple(() =>
        {
            Assert.That(decoded.MaxTimeScale, Is.EqualTo(16));
            Assert.That(decoded.Nonce.FixedTimeEquals(state.Nonce), Is.True);
            Assert.That(decoded.IsAllowed, Is.True);
            Assert.That(decoded.IsController, Is.True);
            Assert.That(decoded.IsTerminal, Is.False);
        });
    }

    [Test]
    public void ControlState_with_no_reason_decodes_an_empty_string()
    {
        var state = new LiveControlState(LiveRunState.Running, LiveControlFlags.None, 0, 1, 1, 0, 0, 0, null);
        var frame = new byte[LiveControlProtocol.ControlStateFrameBytes(null)];
        LiveControlProtocol.WriteControlState(frame, state);

        var (_, payload) = Split(frame);
        Assert.That(payload.Length, Is.EqualTo(LiveControlProtocol.ControlStateFixedBytes));
        Assert.That(LiveControlProtocol.TryReadControlState(payload, out var decoded), Is.True);
        Assert.That(decoded.Reason, Is.EqualTo(string.Empty));
    }

    [Test]
    public void Malformed_control_states_are_rejected()
    {
        var state = new LiveControlState(LiveRunState.Paused, LiveControlFlags.Allowed, 5, 1, 1, 0, 10_000, 1, "no");
        var frame = new byte[LiveControlProtocol.ControlStateFrameBytes(state.Reason)];
        LiveControlProtocol.WriteControlState(frame, state);
        var (_, payload) = Split(frame);

        var truncated = payload.AsSpan(0, payload.Length - 1).ToArray();
        var unknownState = (byte[])payload.Clone();
        unknownState[0] = 6;
        Assert.Multiple(() =>
        {
            Assert.That(LiveControlProtocol.TryReadControlState(truncated, out _), Is.False, "reason length disagrees with the payload");
            Assert.That(LiveControlProtocol.TryReadControlState(payload.AsSpan(0, 10), out _), Is.False, "shorter than the fixed part");
            Assert.That(LiveControlProtocol.TryReadControlState(unknownState, out _), Is.False, "run state 6 is not a known value");
        });
    }

    [Test]
    public void Command_payloads_of_the_wrong_length_are_rejected()
    {
        Assert.Multiple(() =>
        {
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.Pause, new byte[3], out _), Is.False);
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.Pause, new byte[5], out _), Is.False);
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.Step, new byte[4], out _), Is.False);
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.ControlHello, new byte[33], out _), Is.False);
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.LeasePing, new byte[1], out _), Is.False);
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.Block, new byte[4], out _), Is.False, "not a control command at all");
        });
    }

    [Test]
    public void Out_of_range_step_counts_and_scales_are_rejected_both_ways()
    {
        var step = new byte[LiveControlProtocol.StepPayloadBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(step.AsSpan(4), 0);
        var hugeStep = new byte[LiveControlProtocol.StepPayloadBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(hugeStep.AsSpan(4), (uint)int.MaxValue + 1);

        static byte[] ScalePayload(double scale)
        {
            var p = new byte[LiveControlProtocol.SetScalePayloadBytes];
            BinaryPrimitives.WriteDoubleLittleEndian(p.AsSpan(4), scale);
            return p;
        }

        var frame = new byte[LiveControlProtocol.SetScaleFrameBytes];
        Assert.Multiple(() =>
        {
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.Step, step, out _), Is.False, "Step(0)");
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.Step, hugeStep, out _), Is.False, "Step(> int.MaxValue)");
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.SetScale, ScalePayload(0), out _), Is.False, "scale 0 is not a pause");
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.SetScale, ScalePayload(-1), out _), Is.False);
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.SetScale, ScalePayload(double.NaN), out _), Is.False);
            Assert.That(LiveControlProtocol.TryReadCommand(LiveFrameType.SetScale, ScalePayload(double.NegativeInfinity), out _), Is.False);
            Assert.Throws<ArgumentOutOfRangeException>(() => LiveControlProtocol.WriteStep(new byte[LiveControlProtocol.StepFrameBytes], 1, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => LiveControlProtocol.WriteSetScale(frame, 1, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => LiveControlProtocol.WriteSetScale(frame, 1, double.NaN));
        });
    }

    /// <summary>
    /// Review 2: the token file is readable by the user alone. On POSIX the directory is 0700 and the file 0600 from its creation (a 0644 file in a 0755
    /// directory let any local account read the token and drive the engine); on Windows the per-user profile carries an owner-only ACL, so the mode is
    /// asserted only where it exists — the write path runs on both.
    /// </summary>
    [Test]
    [NonParallelizable] // DirectoryOverride is process-wide
    public void Token_file_is_readable_by_the_user_alone()
    {
        var dir = Path.Combine(Path.GetTempPath(), "typhon-control-token-mode-" + Guid.NewGuid().ToString("N"), "runtime");
        var previous = LiveControlTokenFile.DirectoryOverride;
        LiveControlTokenFile.DirectoryOverride = dir;
        try
        {
            const int port = 54322;
            LiveControlTokenFile.WriteNew(port);
            Assert.That(LiveControlTokenFile.TryRead(port, out _), Is.True);
            Assert.That(File.Exists(LiveControlTokenFile.PathFor(port) + ".tmp"), Is.False, "the temporary file is moved into place, never left");
            if (OperatingSystem.IsWindows())
            {
                return;
            }
            var fileMode = File.GetUnixFileMode(LiveControlTokenFile.PathFor(port));
            var dirMode = File.GetUnixFileMode(dir);
            Assert.That(fileMode, Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite), "0600");
            Assert.That(dirMode, Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "0700");

            // A directory an older build left world-listable is tightened on the next write.
            File.SetUnixFileMode(dir, (UnixFileMode)0b111_101_101);
            LiveControlTokenFile.WriteNew(port);
            Assert.That(File.GetUnixFileMode(dir), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
        }
        finally
        {
            LiveControlTokenFile.DirectoryOverride = previous;
            try { Directory.Delete(Path.GetDirectoryName(dir), recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>On POSIX, $XDG_RUNTIME_DIR (per-user, 0700, cleared at logout) is where the token goes when it is set.</summary>
    [Test]
    [NonParallelizable] // environment variables are process-wide
    public void Token_directory_prefers_the_XDG_runtime_directory_on_POSIX()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.That(LiveControlTokenFile.DefaultDirectory, Does.EndWith(Path.Combine("Typhon", "runtime")), "Windows: under LocalAppData");
            return;
        }
        var previous = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "/run/user/4242");
            Assert.That(LiveControlTokenFile.DefaultDirectory, Is.EqualTo("/run/user/4242/typhon"));
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
            Assert.That(LiveControlTokenFile.DefaultDirectory, Does.EndWith(Path.Combine("Typhon", "runtime")), "falls back as before");
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", previous);
        }
    }

    /// <summary>
    /// On POSIX a reader looks in the runtime directory first, then the data directory: an engine started without $XDG_RUNTIME_DIR (a service manager
    /// that sets none) writes to the data directory, and a Workbench started with it must still find the token.
    /// </summary>
    [Test]
    [NonParallelizable] // environment variables and DirectoryOverride are process-wide
    public void Token_reader_checks_the_runtime_directory_then_the_data_directory_and_a_writer_clears_the_other_on_POSIX()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("POSIX only: Windows has a single token directory.");
        }
        var root = Path.Combine(Path.GetTempPath(), "typhon-control-token-order-" + Guid.NewGuid().ToString("N"));
        var previousOverride = LiveControlTokenFile.DirectoryOverride;
        var previousRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        var previousData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        try
        {
            LiveControlTokenFile.DirectoryOverride = null;
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", Path.Combine(root, "run"));
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(root, "data"));
            var runtimeDir = Path.Combine(root, "run", "typhon");
            var dataDir = Path.Combine(root, "data", "Typhon", "runtime");
            Assert.That(LiveControlTokenFile.ReadDirectories(), Is.EqualTo(new[] { runtimeDir, dataDir }));

            const int port = 54323;
            var dataHex = new string('a', 64);
            var runtimeHex = new string('b', 64);
            Assert.That(LiveControlTokenFile.TryRead(port, out _), Is.False, "neither file yet");

            LiveControlTokenFile.WriteOwnerOnly(Path.Combine(dataDir, $"control-{port}.token"), dataHex);
            Assert.That(LiveControlTokenFile.TryRead(port, out var fromData), Is.True, "found in the data directory alone");
            Assert.That(fromData.FixedTimeEquals(LiveControlToken.From(Convert.FromHexString(dataHex))), Is.True);

            LiveControlTokenFile.WriteOwnerOnly(Path.Combine(runtimeDir, $"control-{port}.token"), runtimeHex);
            Assert.That(LiveControlTokenFile.TryRead(port, out var fromRuntime), Is.True);
            Assert.That(fromRuntime.FixedTimeEquals(LiveControlToken.From(Convert.FromHexString(runtimeHex))), Is.True, "the runtime directory wins");

            Assert.That(LiveControlTokenFile.PathFor(port), Is.EqualTo(Path.Combine(runtimeDir, $"control-{port}.token")), "and is where a writer writes");

            // Review 3: a stale file must not shadow a fresh one. An engine started without $XDG_RUNTIME_DIR writes to the data directory and cannot
            // see the runtime directory's stale file — a reader that can still finds the fresh token, the newest one.
            File.SetLastWriteTimeUtc(Path.Combine(runtimeDir, $"control-{port}.token"), DateTime.UtcNow.AddHours(-1));
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
            var fresh = LiveControlTokenFile.WriteNew(port);
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", Path.Combine(root, "run"));
            Assert.That(LiveControlTokenFile.TryRead(port, out var afterRestart), Is.True);
            Assert.That(afterRestart.FixedTimeEquals(fresh), Is.True, "the newest token wins over the stale one read first");

            // An engine that sees both directories deletes the other one's file for its port.
            var again = LiveControlTokenFile.WriteNew(port);
            Assert.That(File.Exists(Path.Combine(dataDir, $"control-{port}.token")), Is.False, "the data directory's copy is deleted");
            Assert.That(LiveControlTokenFile.TryRead(port, out var afterSecond), Is.True);
            Assert.That(afterSecond.FixedTimeEquals(again), Is.True);
        }
        finally
        {
            LiveControlTokenFile.DirectoryOverride = previousOverride;
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", previousRuntime);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previousData);
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public void Token_file_round_trips_and_is_deleted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "typhon-control-token-" + Guid.NewGuid().ToString("N"));
        var previous = LiveControlTokenFile.DirectoryOverride;
        LiveControlTokenFile.DirectoryOverride = dir;
        try
        {
            const int port = 54321;
            Assert.That(LiveControlTokenFile.TryRead(port, out _), Is.False, "no file yet");

            var written = LiveControlTokenFile.WriteNew(port);
            Assert.That(LiveControlTokenFile.PathFor(port), Is.EqualTo(Path.Combine(dir, "control-54321.token")));
            Assert.That(File.ReadAllText(LiveControlTokenFile.PathFor(port)), Has.Length.EqualTo(64), "64 hex characters");
            Assert.That(LiveControlTokenFile.TryRead(port, out var read), Is.True);
            Assert.That(read.FixedTimeEquals(written), Is.True);

            var second = LiveControlTokenFile.WriteNew(port);
            Assert.That(second.FixedTimeEquals(written), Is.False, "every start draws a fresh token");

            File.WriteAllText(LiveControlTokenFile.PathFor(port), "not-hex");
            Assert.That(LiveControlTokenFile.TryRead(port, out _), Is.False, "a corrupt file is not a token");

            LiveControlTokenFile.Delete(port);
            Assert.That(File.Exists(LiveControlTokenFile.PathFor(port)), Is.False);
            LiveControlTokenFile.Delete(port); // idempotent
        }
        finally
        {
            LiveControlTokenFile.DirectoryOverride = previous;
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
