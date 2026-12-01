using System;
using System.Net;
using Microsoft.Extensions.Configuration;

namespace Typhon.Engine;

/// <summary>
/// Parsed profiler launch options for a host application (AntHill, IOProfileRunner, MonitoringDemo, …).
/// Resolved from CLI args and/or environment variables, then handed to <see cref="ProfilerLauncher"/> to produce the exporter list and (optionally) flip the
/// telemetry gate before <see cref="TyphonProfiler.Start"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Convention.</b> Two output channels are recognized: a sidecar trace file (post-mortem analysis in the workbench's Trace mode) and a TCP listener for
/// live attach (workbench's Attach mode). Either, both, or neither can be configured. <see cref="LiveWaitMs"/> turns the live exporter's
/// <see cref="TcpExporter.Initialize"/> into a synchronous "wait for first client" gate so the host can pause at startup until a viewer attaches.
/// </para>
/// <para>
/// <b>Sources of truth.</b> The runtime self-resolves this from the merged telemetry configuration via <see cref="FromConfiguration"/> (the
/// <c>typhon.telemetry.json</c> file plus <c>TYPHON__PROFILER__*</c> environment variables — see <see cref="TelemetryConfig"/>). Hosts that still want CLI
/// control layer <see cref="FromArgs"/> on top with <see cref="MergedWith"/> and feed the result through the <c>AddTyphonProfiler</c> override hook.
/// </para>
/// <para>
/// <b>Sentinels.</b> Unset state is encoded in-band: <see cref="TraceFilePath"/> is <c>null</c>, <see cref="LivePort"/>
/// is <c>-1</c>, <see cref="LiveWaitMs"/> is <c>0</c>. <see cref="BindAddress"/> resolves to IPv4 loopback when unset,
/// while retaining whether an address was explicitly supplied so <see cref="MergedWith"/> can preserve a base-layer bind.
/// <see cref="MergedWith"/> uses these sentinels to decide which config "wins" per field, so an unset field in the override doesn't clobber the base.
/// </para>
/// </remarks>
public sealed record ProfilerLaunchConfig
{
    /// <summary>The default port used when <c>--live</c> is given without an explicit number.</summary>
    public const int DefaultLivePort = 9100;

    /// <summary>
    /// Path to the .typhon-trace file the <see cref="FileExporter"/> writes to. <c>null</c> means "not specified", which since #616 resolves to a capture in
    /// the database's own <c>profilings/</c> directory — see <see cref="SuppressCapture"/> for how to ask for no file at all.
    /// </summary>
    public string TraceFilePath { get; init; }

    /// <summary>
    /// Configuration value for <c>Typhon:Profiler:Trace</c> that means "collect, but write no capture file". Recognised case-insensitively.
    /// </summary>
    public const string NoCaptureValue = "none";

    /// <summary>
    /// True when the host explicitly asked for no capture file (<c>Typhon:Profiler:Trace=none</c>).
    /// </summary>
    /// <remarks>
    /// Needed because since #616 an <i>absent</i> path no longer means "no file" — it means "a file, in the database's <c>profilings/</c> directory" (design
    /// D-1). That is the right default for a host that turned profiling on, but it removed the previously-implicit way to run the producer without paying for
    /// export. This flag restores that as an explicit choice, which is what the engine's own test suite uses: it wants the collection path exercised on every
    /// test without writing thousands of capture files.
    /// </remarks>
    public bool SuppressCapture { get; init; }

    /// <summary>TCP port the <see cref="TcpExporter"/> listens on, or <c>-1</c> for no live exporter.</summary>
    public int LivePort { get; init; } = -1;

    private IPAddress _bindAddress;

    /// <summary>
    /// Address the live profiler listener binds to. Defaults to <see cref="IPAddress.Loopback"/> so enabling live
    /// profiling does not expose telemetry off-box unless the host explicitly asks for a routable bind.
    /// </summary>
    /// <remarks>
    /// <see cref="IPAddress.Loopback"/> is the IPv4 loopback address (<c>127.0.0.1</c>). That matches the current
    /// Workbench attach path, which resolves IPv4 only; <c>::1</c> is not part of the current automatic attach contract.
    /// </remarks>
    public IPAddress BindAddress
    {
        get => _bindAddress ?? IPAddress.Loopback;
        init => _bindAddress = value;
    }

    /// <summary>
    /// If &gt; 0, <see cref="TcpExporter.Initialize"/> blocks up to this many milliseconds waiting for the
    /// first live client to connect. Lets the host pause at startup until the workbench is attached. <c>0</c> disables
    /// the wait — Initialize returns immediately and clients connect when they connect.
    /// </summary>
    public int LiveWaitMs { get; init; }

    /// <summary>
    /// The remote-hold lease used when <see cref="ControlLeaseMs"/> is 0: a hold the Workbench created resumes this long after it goes silent.
    /// </summary>
    public const int DefaultControlLeaseMs = 10_000;

    /// <summary>
    /// <c>Typhon:Profiler:AllowControl</c> (ADR-078): the live-attach channel accepts control frames — pause, resume, step, time scale. Off by default; live
    /// attach alone stays read-only. A loopback bind authenticates the Workbench with a per-start token written to the per-user runtime directory.
    /// </summary>
    /// <remarks>
    /// Not <c>Typhon:Profiler:Live:AllowControl</c>: <c>Live</c> is a scalar (the port), and a JSON key cannot be both a value and a section.
    /// </remarks>
    public bool AllowControl { get; init; }

    /// <summary>
    /// <c>Typhon:Profiler:AllowNonLoopbackControl</c>: allows control on a routable bind. Requires <see cref="ControlToken"/>, because a remote Workbench
    /// cannot read the engine's local token file.
    /// </summary>
    public bool AllowNonLoopbackControl { get; init; }

    /// <summary>
    /// <c>Typhon:Profiler:ControlToken</c>: a configured control token, 64 hexadecimal characters (256 bits); the Workbench is given the same value out of
    /// band. Required on a non-loopback bind, where it is the only token. On loopback it is accepted besides the per-start token file — the token a
    /// Workbench reaching the port through a tunnel, or running as another OS user, presents. A malformed value disables control, with the reason in the
    /// state the Workbench shows. The token never crosses the wire: the hello carries an HMAC of it over a per-connection nonce.
    /// </summary>
    public string ControlToken { get; init; }

    /// <summary>
    /// <c>Typhon:Profiler:ControlLeaseMs</c>: the remote-hold lease in milliseconds; 0 means <see cref="DefaultControlLeaseMs"/>. A value below
    /// <see cref="MinControlLeaseMs"/> is raised to it when the exporter is built: the Workbench pings every min(2 s, lease / 3).
    /// </summary>
    public int ControlLeaseMs { get; init; }

    /// <summary>The shortest lease the exporter applies (1.5 s): three of the Workbench's shortest pings (lease / 3, floored at 500 ms).</summary>
    public const int MinControlLeaseMs = 1_500;

    /// <summary>True if any output channel is requested (trace file OR live port).</summary>
    public bool IsActive => TraceFilePath != null || LivePort >= 0;

    /// <summary>
    /// Parse from a process-style argv array. Recognized flags:
    /// <list type="bullet">
    ///   <item><c>--trace &lt;path&gt;</c> — sidecar file path</item>
    ///   <item><c>--live [port]</c> — TCP port (default <see cref="DefaultLivePort"/> if omitted or non-numeric)</item>
    ///   <item><c>--bind-address &lt;address&gt;</c> — explicit listener bind address (default <see cref="IPAddress.Loopback"/>)</item>
    ///   <item><c>--live-wait &lt;ms&gt;</c> — synchronous wait timeout in milliseconds</item>
    /// </list>
    /// Unknown flags are ignored — the host is responsible for its own argument parsing pass; this method only picks
    /// up the profiler-specific subset and never throws on bad input (degenerate inputs leave fields at sentinel).
    /// </summary>
    public static ProfilerLaunchConfig FromArgs(string[] args)
    {
        if (args == null || args.Length == 0)
        {
            return new ProfilerLaunchConfig();
        }

        string traceFile = null;
        int livePort = -1;
        IPAddress bindAddress = null;
        int liveWaitMs = 0;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--trace" when i + 1 < args.Length:
                    traceFile = args[++i];
                    break;
                case "--live":
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out var p))
                    {
                        livePort = p;
                        i++;
                    }
                    else
                    {
                        livePort = DefaultLivePort;
                    }
                    break;
                case "--bind-address" when i + 1 < args.Length:
                    if (IPAddress.TryParse(args[++i], out var address))
                    {
                        bindAddress = address;
                    }
                    break;
                case "--live-wait" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], out var ms) && ms >= 0)
                    {
                        liveWaitMs = ms;
                    }
                    break;
            }
        }

        var result = new ProfilerLaunchConfig
        {
            TraceFilePath = traceFile,
            LivePort = livePort,
            LiveWaitMs = liveWaitMs,
        };
        return bindAddress == null ? result : result with { BindAddress = bindAddress };
    }

    /// <summary>
    /// Parse from a merged <see cref="IConfiguration"/> — the standard source for the zero-host-code startup path.
    /// Recognized keys (under the existing <c>Typhon:Profiler</c> namespace, beside <c>Enabled</c>):
    /// <list type="bullet">
    ///   <item><c>Typhon:Profiler:Trace</c> — sidecar file path</item>
    ///   <item><c>Typhon:Profiler:Live</c> — TCP port (or any non-numeric value to use <see cref="DefaultLivePort"/>)</item>
    ///   <item><c>Typhon:Profiler:BindAddress</c> — explicit listener bind address (default <see cref="IPAddress.Loopback"/>)</item>
    ///   <item><c>Typhon:Profiler:LiveWaitMs</c> — wait timeout in milliseconds</item>
    ///   <item><c>Typhon:Profiler:AllowControl</c>, <c>AllowNonLoopbackControl</c>, <c>ControlToken</c>, <c>ControlLeaseMs</c> — the live-attach control
    ///     channel (ADR-078)</item>
    /// </list>
    /// The configuration is built once by <see cref="TelemetryConfig"/> from <c>typhon.telemetry.json</c> (probed in the current directory then next to the
    /// engine assembly) overlaid with <c>TYPHON__PROFILER__*</c> environment variables.
    /// Unset keys leave the field at its sentinel; a <c>null</c> config yields an all-sentinel (inactive) result.
    /// </summary>
    public static ProfilerLaunchConfig FromConfiguration(IConfiguration config)
    {
        if (config == null)
        {
            return new ProfilerLaunchConfig();
        }

        var traceFile = config["Typhon:Profiler:Trace"];
        var suppressCapture = false;
        if (string.IsNullOrWhiteSpace(traceFile))
        {
            traceFile = null;
        }
        else if (string.Equals(traceFile.Trim(), NoCaptureValue, StringComparison.OrdinalIgnoreCase))
        {
            // Normalised at the parse boundary so nothing downstream ever sees "none" as a path and tries to write a file called that.
            traceFile = null;
            suppressCapture = true;
        }

        var livePort = -1;
        var liveValue = config["Typhon:Profiler:Live"];
        if (!string.IsNullOrWhiteSpace(liveValue))
        {
            livePort = int.TryParse(liveValue, out var p) ? p : DefaultLivePort;
        }

        IPAddress bindAddress = null;
        var bindValue = config["Typhon:Profiler:BindAddress"];
        if (!string.IsNullOrWhiteSpace(bindValue) && IPAddress.TryParse(bindValue, out var parsedBindAddress))
        {
            bindAddress = parsedBindAddress;
        }

        var liveWaitMs = 0;
        var waitValue = config["Typhon:Profiler:LiveWaitMs"];
        if (!string.IsNullOrWhiteSpace(waitValue) && int.TryParse(waitValue, out var ms) && ms >= 0)
        {
            liveWaitMs = ms;
        }

        var leaseMs = 0;
        var leaseValue = config["Typhon:Profiler:ControlLeaseMs"];
        if (!string.IsNullOrWhiteSpace(leaseValue) && int.TryParse(leaseValue, out var lease) && lease > 0)
        {
            leaseMs = lease;
        }

        var controlToken = config["Typhon:Profiler:ControlToken"];
        var result = new ProfilerLaunchConfig
        {
            TraceFilePath = traceFile,
            LivePort = livePort,
            LiveWaitMs = liveWaitMs,
            SuppressCapture = suppressCapture,
            AllowControl = ParseBool(config["Typhon:Profiler:AllowControl"]),
            AllowNonLoopbackControl = ParseBool(config["Typhon:Profiler:AllowNonLoopbackControl"]),
            ControlToken = string.IsNullOrWhiteSpace(controlToken) ? null : controlToken.Trim(),
            ControlLeaseMs = leaseMs,
        };
        return bindAddress == null ? result : result with { BindAddress = bindAddress };
    }

    /// <summary>
    /// Combine two configs — fields explicitly set in <paramref name="overrideWith"/> win over <c>this</c>.
    /// "Set" means "different from the field's sentinel": <see cref="TraceFilePath"/> non-null, <see cref="LivePort"/>
    /// ≥ 0, an explicitly supplied <see cref="BindAddress"/>, or <see cref="LiveWaitMs"/> &gt; 0. Use as
    /// <c>env.MergedWith(args)</c> for the standard "CLI overrides env" precedence.
    /// </summary>
    public ProfilerLaunchConfig MergedWith(ProfilerLaunchConfig overrideWith)
    {
        if (overrideWith == null)
        {
            return this;
        }
        var merged = new ProfilerLaunchConfig
        {
            TraceFilePath = overrideWith.TraceFilePath ?? TraceFilePath,
            LivePort = overrideWith.LivePort >= 0 ? overrideWith.LivePort : LivePort,
            LiveWaitMs = overrideWith.LiveWaitMs > 0 ? overrideWith.LiveWaitMs : LiveWaitMs,
            // Suppression is sticky: `false` is this field's sentinel, so an override that does not mention it cannot silently re-enable capture writing.
            SuppressCapture = overrideWith.SuppressCapture || SuppressCapture,
            // The control opt-ins are sticky the same way: `false` is their sentinel.
            AllowControl = overrideWith.AllowControl || AllowControl,
            AllowNonLoopbackControl = overrideWith.AllowNonLoopbackControl || AllowNonLoopbackControl,
            ControlToken = overrideWith.ControlToken ?? ControlToken,
            ControlLeaseMs = overrideWith.ControlLeaseMs > 0 ? overrideWith.ControlLeaseMs : ControlLeaseMs,
        };
        // Keep the backing null as the "not explicitly supplied" sentinel. The public getter still resolves it to
        // loopback, but an args layer that did not mention --bind-address must not erase a file/env bind address.
        merged._bindAddress = overrideWith._bindAddress ?? _bindAddress;
        return merged;
    }

    private static bool ParseBool(string value) => !string.IsNullOrWhiteSpace(value) && bool.TryParse(value.Trim(), out var b) && b;

    /// <summary>The generated ToString without the control token: a launch config that reaches a log must not carry the secret (review 2).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"TraceFilePath = {TraceFilePath}, SuppressCapture = {SuppressCapture}, LivePort = {LivePort}, BindAddress = {BindAddress}, ");
        builder.Append($"LiveWaitMs = {LiveWaitMs}, AllowControl = {AllowControl}, AllowNonLoopbackControl = {AllowNonLoopbackControl}, ");
        builder.Append($"ControlToken = {(ControlToken == null ? "null" : "<redacted>")}, ControlLeaseMs = {ControlLeaseMs}, IsActive = {IsActive}");
        return true;
    }
}
