using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Primitives;

namespace Typhon.Workbench.Security;

/// <summary>
/// Startup-generated shared secret required on every authoritative API endpoint. The token defeats
/// browser-origin attacks (a malicious page can issue fetches to <c>http://localhost:5200</c>, but
/// the browser sandbox prevents it from reading the token file); legitimate clients — the bundled
/// SPA served by Kestrel and the Vite dev proxy — read the token from
/// <c>%LOCALAPPDATA%\Typhon\Workbench\bootstrap.token</c> (or the XDG equivalent on Linux/macOS)
/// and attach it as the <see cref="HeaderName"/> header on every request.
///
/// The token is regenerated each time the Workbench process starts, so a leaked token from a past
/// session does not compromise the current one.
///
/// SSE endpoints are intentionally NOT gated by this token (EventSource cannot attach custom
/// headers). They rely on the <c>X-Session-Token</c> / URL sessionId being a 128-bit random value
/// obtained via an already-gated <c>POST /api/sessions/*</c> call — an attacker without the
/// bootstrap token cannot create a session and therefore cannot produce a usable SSE URL.
/// </summary>
public sealed class BootstrapTokenGate
{
    public const string HeaderName = "X-Workbench-Token";

    /// <summary>Hex-encoded 256-bit random secret. Stable for the lifetime of this process.</summary>
    public string Token { get; }

    /// <summary>Absolute path of the file where the token was persisted.</summary>
    public string TokenFilePath { get; }

    private readonly byte[] _tokenBytes;

    public BootstrapTokenGate() : this(DefaultTokenDirectory())
    {
        // A token left in the other candidate directory would shadow this one for a reader that looks there first (the Vite proxy reads the runtime
        // directory before the data directory): a Workbench that crashed under a session with $XDG_RUNTIME_DIR, restarted without it (review 3).
        foreach (var directory in CandidateTokenDirectories())
        {
            var other = Path.Combine(directory, "bootstrap.token");
            if (!string.Equals(Path.GetFullPath(other), Path.GetFullPath(TokenFilePath), StringComparison.Ordinal))
            {
                try
                {
                    File.Delete(other);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best effort: a reader then still finds a token, only a stale one, and says so with a 401.
                }
            }
        }
    }

    /// <summary>Every directory a reader looks in, in its order: the POSIX runtime directory when set, then the data directory.</summary>
    public static string[] CandidateTokenDirectories()
    {
        var data = DataTokenDirectory();
        var preferred = DefaultTokenDirectory();
        return string.Equals(preferred, data, StringComparison.Ordinal) ? [data] : [preferred, data];
    }

    /// <summary>
    /// Alternate constructor used by integration tests to pin the token file to an isolated
    /// directory — otherwise parallel test hosts and a running dev server would race each other
    /// on the single <c>%LOCALAPPDATA%\Typhon\Workbench\bootstrap.token</c> file, with the
    /// last-writer-wins token silently diverging from any other host's in-memory value.
    /// </summary>
    public BootstrapTokenGate(string tokenDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenDirectory);

        var raw = RandomNumberGenerator.GetBytes(32);
        Token = Convert.ToHexString(raw);
        _tokenBytes = Encoding.UTF8.GetBytes(Token);

        TokenFilePath = Path.Combine(tokenDirectory, "bootstrap.token");

        // Atomic write (temporary file, then a move) readable by the user alone: on POSIX the directory is 0700 and the file 0600 from its creation.
        // File.WriteAllText would create it 0644 under the default umask — any local account could read the token and drive the Workbench.
        Typhon.Profiler.LiveControlTokenFile.WriteOwnerOnly(TokenFilePath, Token);
    }

    /// <summary>
    /// Where the per-start token is written: on POSIX <c>$XDG_RUNTIME_DIR/typhon/workbench</c> when the variable is set (per-user, 0700, tmpfs, cleared at
    /// logout), otherwise <see cref="DataTokenDirectory"/>. The Vite dev proxy reads the same two places in the same order (<c>vite.config.ts</c>).
    /// </summary>
    public static string DefaultTokenDirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (!string.IsNullOrWhiteSpace(runtimeDir))
            {
                return Path.Combine(runtimeDir, "typhon", "workbench");
            }
        }
        return DataTokenDirectory();
    }

    /// <summary>
    /// <c>&lt;LocalApplicationData&gt;/Typhon/Workbench</c> — <c>%LOCALAPPDATA%</c> on Windows, <c>$XDG_DATA_HOME</c> or <c>~/.local/share</c> on POSIX.
    /// Persistent: the personal access tokens live here, never in the runtime directory a logout clears.
    /// </summary>
    public static string DataTokenDirectory() => Path.Combine(
        // DoNotVerify: the default option returns "" when the folder does not exist yet (a fresh POSIX account without ~/.local/share), which would put
        // the token in a path relative to the working directory.
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "Typhon",
        "Workbench");

    public bool Validate(StringValues header)
    {
        if (header.Count != 1)
        {
            return false;
        }
        var provided = header.ToString();
        if (provided.Length != Token.Length)
        {
            return false;
        }
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(providedBytes, _tokenBytes);
    }
}
