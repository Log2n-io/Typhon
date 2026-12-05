using JetBrains.Annotations;
using System;
using System.Threading;

namespace Typhon.Engine;

/// <summary>
/// Background service that periodically updates resource snapshots and raises alerts.
/// </summary>
/// <remarks>
/// <para>
/// This service is timer-based and does not depend on ASP.NET Core's IHostedService.
/// It can be used in any .NET application.
/// </para>
/// <para>
/// <b>Operation:</b>
/// </para>
/// <list type="bullet">
///   <item><description>Periodically calls <see cref="ResourceMetricsExporter.UpdateSnapshot"/></description></item>
///   <item><description>Runs health checks after each snapshot</description></item>
///   <item><description>Raises <see cref="AlertRaised"/> on state transitions</description></item>
/// </list>
/// <example>
/// <code>
/// var service = new ResourceMetricsService(exporter, healthChecker, alertGenerator, options);
/// service.AlertRaised += (sender, alert) =>
/// {
///     Console.WriteLine($"Alert: {alert.Title}");
/// };
/// service.Start();
///
/// // Later...
/// service.Stop();
/// service.Dispose();
/// </code>
/// </example>
/// </remarks>
[PublicAPI]
public sealed class ResourceMetricsService : IDisposable
{
    private readonly ResourceMetricsExporter _exporter;
    private readonly ResourceHealthChecker _healthChecker;
    private readonly ResourceAlertGenerator _alertGenerator;
    private readonly ObservabilityBridgeOptions _options;
    private readonly Timer _snapshotTimer;

    // #1742: guards the run state (_isRunning, _disposed, _timerArmed) and every _snapshotTimer.Change/Dispose, so Start never arms a timer that a handler
    // of its own first sample stopped or disposed, and Stop/Dispose never race an arm.
    private readonly Lock _stateLock = new();

    // Serializes samples: a timer tick, Start's first sample and ForceUpdate each read-modify-write _previousStatus. Handlers run under it; they may call
    // Stop, Dispose or ForceUpdate (Monitor-style re-entrance on the same thread), but must not block on another thread that samples.
    private readonly Lock _sampleLock = new();

    private volatile HealthStatus _previousStatus = HealthStatus.Healthy;
    private volatile bool _isRunning;
    private volatile bool _disposed;
    private bool _timerArmed;

    /// <summary>
    /// Event raised when a resource crosses health thresholds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Alerts are only raised on state transitions to avoid flooding:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>Healthy → Degraded: Warning alert</description></item>
    ///   <item><description>Healthy → Unhealthy: Critical alert</description></item>
    ///   <item><description>Degraded → Unhealthy: Critical alert (escalation)</description></item>
    /// </list>
    /// <para>
    /// No alert is raised when recovering (Unhealthy → Degraded → Healthy).
    /// </para>
    /// </remarks>
    public event EventHandler<ResourceAlert> AlertRaised;

    /// <summary>
    /// Event raised when health status changes (including recovery).
    /// </summary>
    public event EventHandler<HealthStatusChangedEventArgs> HealthStatusChanged;

    /// <summary>
    /// Creates a new ResourceMetricsService.
    /// </summary>
    /// <param name="exporter">The metrics exporter.</param>
    /// <param name="healthChecker">The health checker.</param>
    /// <param name="alertGenerator">The alert generator.</param>
    /// <param name="options">Configuration options.</param>
    public ResourceMetricsService(
        ResourceMetricsExporter exporter,
        ResourceHealthChecker healthChecker,
        ResourceAlertGenerator alertGenerator,
        ObservabilityBridgeOptions options)
    {
        ArgumentNullException.ThrowIfNull(exporter);
        ArgumentNullException.ThrowIfNull(healthChecker);
        ArgumentNullException.ThrowIfNull(alertGenerator);
        ArgumentNullException.ThrowIfNull(options);

        _exporter = exporter;
        _healthChecker = healthChecker;
        _alertGenerator = alertGenerator;
        _options = options;

        _snapshotTimer = new Timer(OnTimerTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Whether the service is currently running.
    /// </summary>
    public bool IsRunning => _isRunning;

    /// <summary>
    /// The current health status from the last check.
    /// </summary>
    public HealthStatus CurrentStatus => _previousStatus;

    /// <summary>Test seam (#1742): whether the periodic timer is armed.</summary>
    internal bool IsTimerArmed
    {
        get
        {
            lock (_stateLock)
            {
                return _timerArmed;
            }
        }
    }

    /// <summary>
    /// Start the background refresh service. The first sample runs synchronously; the periodic timer is armed after it only if the service is still
    /// running — a <see cref="HealthStatusChanged"/> or <see cref="AlertRaised"/> handler that stops or disposes the service from that sample leaves it
    /// stopped.
    /// </summary>
    public void Start()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_isRunning)
            {
                return;
            }
            _isRunning = true;
        }

        // Take initial snapshot immediately — outside the state lock, since its handlers may call Stop or Dispose.
        Sample(fromTimer: false);

        lock (_stateLock)
        {
            if (_isRunning && !_disposed && !_timerArmed)
            {
                _snapshotTimer.Change(_options.SnapshotInterval, _options.SnapshotInterval);
                _timerArmed = true;
            }
        }
    }

    /// <summary>
    /// Stop the background refresh service. A timer tick that starts after this returns takes no sample; one already sampling completes (Stop does not
    /// wait for it, so it can be called from a handler).
    /// </summary>
    public void Stop()
    {
        lock (_stateLock)
        {
            if (!_isRunning)
            {
                return;
            }

            _isRunning = false;
            Disarm();
        }
    }

    // Caller holds _stateLock.
    private void Disarm()
    {
        if (_timerArmed && !_disposed)
        {
            _snapshotTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        _timerArmed = false;
    }

    /// <summary>
    /// Force an immediate snapshot update and health check.
    /// </summary>
    /// <returns>The current health status.</returns>
    public HealthStatus ForceUpdate()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Sample(fromTimer: false);
        return _previousStatus;
    }

    // Internal for the #1742 tests: they hand it a tick the timer queued before Stop.
    internal void OnTimerTick(object state) => Sample(fromTimer: true);

    private void Sample(bool fromTimer)
    {
        lock (_sampleLock)
        {
            // A tick the timer queued before Stop (or Dispose) must not sample after it, nor a ForceUpdate that raced Dispose: Dispose waits for this
            // lock, so once it returns no sample touches the exporter or the registry.
            if (fromTimer && !_isRunning)
            {
                return;
            }

            ObjectDisposedException.ThrowIf(_disposed && !fromTimer, this);
            if (_disposed)
            {
                return;
            }

            SampleCore();
        }
    }

    private void SampleCore()
    {
        try
        {
            // Update snapshot
            var snapshot = _exporter.UpdateSnapshot();

            // Check health
            var newStatus = _healthChecker.CheckHealth();

            // Detect state transitions
            if (newStatus != _previousStatus)
            {
                var oldStatus = _previousStatus;
                _previousStatus = newStatus;

                // Raise status changed event
                HealthStatusChanged?.Invoke(this, new HealthStatusChangedEventArgs(oldStatus, newStatus));

                // Generate alerts on degradation (not on recovery)
                if (newStatus > oldStatus) // HealthStatus enum: Healthy=0, Degraded=1, Unhealthy=2
                {
                    GenerateAndRaiseAlerts(snapshot);
                }
            }
        }
        catch
        {
            // Swallow exceptions to prevent timer death
            // In production, consider logging
        }
    }

    private void GenerateAndRaiseAlerts(ResourceSnapshot snapshot)
    {
        foreach (var alert in _alertGenerator.GenerateAlerts(snapshot))
        {
            AlertRaised?.Invoke(this, alert);
        }
    }

    /// <summary>
    /// Disposes the timer and stops the service. Waits for a sample in flight on another thread, so an owner may dispose the exporter or the registry as
    /// soon as this returns; called from a handler of the sample itself, it cannot wait for it, and that sample completes after it returns.
    /// </summary>
    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _isRunning = false;
            Disarm();
            _disposed = true;
            _snapshotTimer.Dispose();
        }

        // Outside the state lock: a sample holds the sample lock and its handlers may take the state lock (the order is sample, then state).
        if (!_sampleLock.IsHeldByCurrentThread)
        {
            lock (_sampleLock)
            {
            }
        }
    }
}

/// <summary>
/// Event arguments for health status changes.
/// </summary>
[PublicAPI]
public sealed class HealthStatusChangedEventArgs : EventArgs
{
    /// <summary>
    /// The previous health status.
    /// </summary>
    public HealthStatus PreviousStatus { get; }

    /// <summary>
    /// The new health status.
    /// </summary>
    public HealthStatus NewStatus { get; }

    /// <summary>
    /// Whether this is a degradation (status got worse).
    /// </summary>
    public bool IsDegradation => NewStatus > PreviousStatus;

    /// <summary>
    /// Whether this is a recovery (status improved).
    /// </summary>
    public bool IsRecovery => NewStatus < PreviousStatus;

    /// <summary>
    /// Creates new event arguments.
    /// </summary>
    public HealthStatusChangedEventArgs(HealthStatus previousStatus, HealthStatus newStatus)
    {
        PreviousStatus = previousStatus;
        NewStatus = newStatus;
    }
}
