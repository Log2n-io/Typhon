using System;
using Microsoft.Extensions.Logging;

namespace Typhon.Engine;

public sealed partial class TyphonRuntime
{
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Replication grid: cell {CellM} m ({SpatialCellM} m spatial), {DimX} x {DimY} x {DimZ} cells, window {Window} x {Window} "
                  + "for R {RadiusM} m, {Shape}")]
    private partial void LogReplicationGrid(double cellM, double spatialCellM, int dimX, int dimY, int dimZ, int window, double radiusM, string shape);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Shutdown: the tick in flight did not finish within {TimeoutS} s; it is abandoned, and its writes may be left unfenced")]
    private partial void LogShutdownDrainTimedOut(double timeoutS);

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "System '{SystemName}' ended twice in one run (tick {Tick}, thread {ThreadId}): the second end found no transaction of its own (RT-02)")]
    private partial void LogDuplicateSystemEnd(string systemName, long tick, int threadId);

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "System '{SystemName}' started while a run of it was still live (tick {Tick}, worker {WorkerId}): the start is refused (RT-02)")]
    private partial void LogSystemStartedOverALiveRun(string systemName, long tick, int workerId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Run state {Previous} -> {Current} at tick {Tick} ({Source})")]
    private partial void LogRunStateChanged(RunState previous, RunState current, long tick, ControlSource source);

    // Warning, not Information: a remote controller stopped renewing its lease — the Workbench died, or lost its link — and the engine released the hold it
    // had created. Worth an operator's attention even though the engine did the right thing.
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A remote controller's lease expired: the hold it created was released ({Previous} -> {Current} at tick {Tick})")]
    private partial void LogLeaseReleased(RunState previous, RunState current, long tick);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Time scale set to {Scale} ({State})")]
    private partial void LogTimeScaleChanged(double scale, RunState state);

    // The application's OnRunStateChanged handler threw. Its transition stands; the handler runs on whichever thread delivers it, so it is logged here.
    [LoggerMessage(Level = LogLevel.Error,
        Message = "An OnRunStateChanged handler threw; the transition stands")]
    private partial void LogRunStateHandlerFailed(Exception exception);

    // Telling replication of a hold or resume failed: an engine fault, not the application's — the PAUSED keepalives may be missing for this transition.
    [LoggerMessage(Level = LogLevel.Error,
        Message = "Telling replication of the run state {State} failed")]
    private partial void LogReplicationNotifyFailed(RunState state, Exception exception);
}
