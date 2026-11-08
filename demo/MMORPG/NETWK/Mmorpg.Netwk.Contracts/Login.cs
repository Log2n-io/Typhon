namespace Mmorpg.Netwk;

/// <summary><c>POST /auth/login</c> body.</summary>
public sealed record LoginRequest(string Name);

/// <summary>
/// <c>POST /auth/login</c> reply. <see cref="MotorParams"/> is MOTOR's parameter set as JSON: the client steps with exactly these values, and
/// <see cref="MotorParamsHash"/> checks its decode. A bundle or catalogue mismatch on the client fails the connect, as <c>catalogHash</c> does.
/// </summary>
public sealed record LoginReply(
    string Token,
    string WsUrl,
    int TickRateHz,
    string MotorParams,
    string MotorParamsHash,
    string BundleId,
    string BundleBuild,
    int CatalogueVersion);

/// <summary>Session kinds declared to the engine (HELLO's <c>kind</c>).</summary>
public static class SessionKinds
{
    public const string Player = "player";
    public const string Bot = "bot";
}
