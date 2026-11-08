using System.Security.Cryptography;
using Mmorpg.Kernl;

namespace Mmorpg.Gates;

/// <summary>Why a login was refused.</summary>
public enum LoginError : byte
{
    None = 0,
    InvalidName = 1,
    NameTaken = 2,
    RateLimited = 3,
}

/// <summary>An issued login: the opaque token the client presents in HELLO, and the name it stands for.</summary>
public readonly record struct Ticket(string Token, string Name, bool IsBot);

/// <summary>
/// Slice-1 login stub (SHARD README §5): a name buys an opaque 128-bit token, names are unique while their token lives. No accounts, no
/// passwords, nothing persisted. Thread-safe: logins arrive on HTTP threads, lookups on the transport thread's admission hook.
/// </summary>
public sealed class TicketTable
{
    /// <summary>Longest accepted name, in UTF-16 code units (the wire caps the name at 31 bytes; ASCII names only in slice 1).</summary>
    public const int MaxNameLength = 24;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Ticket> _byToken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _tokenByName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Issues a token for <paramref name="name"/>, or says why not.</summary>
    public LoginError TryIssue(string name, bool isBot, out Ticket ticket)
    {
        ticket = default;
        if (!IsValidName(name))
        {
            return LoginError.InvalidName;
        }

        var token = NewToken();
        lock (_lock)
        {
            if (_tokenByName.ContainsKey(name))
            {
                return LoginError.NameTaken;
            }

            ticket = new Ticket(token, name, isBot);
            _byToken.Add(token, ticket);
            _tokenByName.Add(name, token);
        }

        return LoginError.None;
    }

    /// <summary>The ticket a token stands for, if it is live.</summary>
    public bool TryGet(string token, out Ticket ticket)
    {
        ticket = default;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        lock (_lock)
        {
            return _byToken.TryGetValue(token, out ticket);
        }
    }

    /// <summary>
    /// The admission decision (the shard's HELLO hook): the token must be live and its kind must match the one the session declares, so a player
    /// token cannot open a bot session and the reverse.
    /// </summary>
    public bool TryAdmit(string token, bool botKind, out Ticket ticket) => TryGet(token, out ticket) && ticket.IsBot == botKind;

    /// <summary>Frees a token and its name (the session ended for good).</summary>
    public bool Release(string token)
    {
        lock (_lock)
        {
            if (!_byToken.Remove(token, out var ticket))
            {
                return false;
            }

            _tokenByName.Remove(ticket.Name);
            return true;
        }
    }

    /// <summary>Live tickets.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _byToken.Count;
            }
        }
    }

    /// <summary>1–<see cref="MaxNameLength"/> ASCII letters, digits, '_' or '-'.</summary>
    public static bool IsValidName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}

/// <summary>
/// Per-key token bucket counted in ticks (R9): <paramref name="burst"/> attempts, then one more every <paramref name="refillTicks"/>. The clock is
/// injected, so tests advance a <see cref="ManualClock"/> instead of waiting.
/// </summary>
public sealed class TickRateLimiter(ISimClock clock, int burst, long refillTicks)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (double Tokens, long Tick)> _buckets = new(StringComparer.Ordinal);

    /// <summary>Takes one attempt for <paramref name="key"/>; false when its bucket is empty.</summary>
    public bool TryTake(string key)
    {
        var now = clock.Now.Tick;
        lock (_lock)
        {
            var (tokens, tick) = _buckets.TryGetValue(key, out var b) ? b : (burst, now);
            tokens = Math.Min(burst, tokens + (double)(now - tick) / refillTicks);
            if (tokens < 1)
            {
                _buckets[key] = (tokens, now);
                return false;
            }

            _buckets[key] = (tokens - 1, now);
            return true;
        }
    }
}
