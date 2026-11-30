using Microsoft.AspNetCore.Mvc;
using Typhon.Profiler;
using Typhon.Workbench.Dtos.Profiler;
using Typhon.Workbench.Middleware;
using Typhon.Workbench.Sessions;

namespace Typhon.Workbench.Controllers;

/// <summary>
/// Runtime control of the live engine a session watches (ADR-078, design Runtime/17 §7.5): pause, resume, step and scale. Valid on any session that
/// has <see cref="SessionCapability.Control"/> — an Attach session, or an Open session watching the application that holds its database.
/// </summary>
/// <remarks>
/// <para>
/// Same gate as <see cref="ProfilerController"/>: bootstrap token plus session token with route match (ADR-048), then
/// <c>session is ILiveProfilerHost { LiveRuntime: {} }</c>.
/// </para>
/// <para>
/// Each command waits briefly for the engine's echo and returns it. The response is a convenience for scripted callers; the UI renders the SSE
/// <c>control</c> event, which every tab receives, so a click in one tab and the state in another can never disagree.
/// </para>
/// </remarks>
[ApiController]
[Route("api/sessions/{sessionId:guid}/runtime")]
[Tags("Runtime")]
[RequireBootstrapToken]
[RequireSession]
public sealed class RuntimeControlController : WorkbenchControllerBase
{
    /// <summary>How long a command waits for the engine's echo before returning unacknowledged. Loopback answers in well under 100 ms (AC 3.4).</summary>
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(2);

    private const string NotWatchingDetail =
        "This session is not watching a live engine. Attach to one, or open a database while its application holds it and start watching.";

    /// <summary>The engine's last echoed control state; 204 when the engine has not advertised one (not connected, or an older engine).</summary>
    [HttpGet]
    public ActionResult<ControlStateDto> GetState(Guid sessionId)
    {
        if (HttpContext.Items["Session"] is not ILiveProfilerHost { LiveRuntime: { } runtime })
        {
            return ConflictKindMismatch(NotWatchingDetail);
        }
        return runtime.ControlState is { } state ? Ok(state) : NoContent();
    }

    /// <summary>Hold the engine at its next fenced tick boundary.</summary>
    [HttpPost("pause")]
    public Task<ActionResult<RuntimeCommandResultDto>> Pause(Guid sessionId, CancellationToken ct)
        => SendAsync(LiveFrameType.Pause, 0, 0, ct);

    /// <summary>Release a hold.</summary>
    [HttpPost("resume")]
    public Task<ActionResult<RuntimeCommandResultDto>> Resume(Guid sessionId, CancellationToken ct)
        => SendAsync(LiveFrameType.Resume, 0, 0, ct);

    /// <summary>Execute exactly <c>count</c> ticks, then hold.</summary>
    [HttpPost("step")]
    public Task<ActionResult<RuntimeCommandResultDto>> Step(Guid sessionId, [FromBody] RuntimeStepRequest request, CancellationToken ct)
    {
        var count = request?.Count ?? 1;
        if (count < 1)
        {
            return Task.FromResult<ActionResult<RuntimeCommandResultDto>>(BadRequest(new ProblemDetails
            {
                Title = "invalid_step_count",
                Detail = "count must be 1 or more.",
                Status = StatusCodes.Status400BadRequest,
            }));
        }
        return SendAsync(LiveFrameType.Step, (uint)count, 0, ct);
    }

    /// <summary>Set the time scale: slow motion below 1, fast forward above, or unpaced.</summary>
    [HttpPost("scale")]
    public Task<ActionResult<RuntimeCommandResultDto>> Scale(Guid sessionId, [FromBody] RuntimeScaleRequest request, CancellationToken ct)
    {
        var scale = request is { Unpaced: true } ? double.PositiveInfinity : request?.Scale ?? 1.0;
        // The range an engine with the default RuntimeOptions.MaxTimeScale accepts (review 2). An engine configured wider or narrower still has the last
        // word: it refuses what it cannot apply, and the refusal comes back as 409 with its reason.
        if (!LiveControlProtocol.IsValidScale(scale) || !LiveControlProtocol.IsInEngineRange(scale))
        {
            return Task.FromResult<ActionResult<RuntimeCommandResultDto>>(BadRequest(new ProblemDetails
            {
                Title = "invalid_scale",
                Detail = $"scale must be in [1/{LiveControlProtocol.DefaultMaxTimeScale}, {LiveControlProtocol.DefaultMaxTimeScale}]; use unpaced for "
                    + "back-to-back ticks. Scale 0 is not a pause: use pause.",
                Status = StatusCodes.Status400BadRequest,
            }));
        }
        return SendAsync(LiveFrameType.SetScale, 0, scale, ct);
    }

    private async Task<ActionResult<RuntimeCommandResultDto>> SendAsync(LiveFrameType type, uint steps, double scale, CancellationToken ct)
    {
        if (HttpContext.Items["Session"] is not ILiveProfilerHost { LiveRuntime: { } runtime })
        {
            return ConflictKindMismatch(NotWatchingDetail);
        }

        if (!runtime.IsControlAvailable)
        {
            return Conflict(new ProblemDetails
            {
                Title = "control_unavailable",
                Detail = runtime.ControlUnavailableReason(),
                Status = StatusCodes.Status409Conflict,
            });
        }

        try
        {
            var result = await runtime.SendControlAsync(type, steps, scale, AckTimeout, ct);
            if (result.State is { Refused: true } state && state.AckSeq == result.Seq)
            {
                // The engine answered, and refused: say so, with its reason, rather than report a success that did not happen (review 2).
                return Conflict(new ProblemDetails { Title = "command_refused", Detail = state.Reason, Status = StatusCodes.Status409Conflict });
            }
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            // Lost between the check and the send: the connection dropped or the engine withdrew control.
            return Conflict(new ProblemDetails { Title = "control_unavailable", Detail = ex.Message, Status = StatusCodes.Status409Conflict });
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            return Conflict(new ProblemDetails
            {
                Title = "control_send_failed",
                Detail = $"The command could not be written to the engine: {ex.Message}",
                Status = StatusCodes.Status409Conflict,
            });
        }
    }
}
