using System.Collections.Concurrent;
using System.Globalization;

namespace Mmorpg.Shard.Systems;

/// <summary>
/// Diagnostics (<c>--trace-names a,b,…</c>): one CSV line per tick for each named player, on the server's tick time base, so a client can diff what
/// it displays against the authority (<c>tick,name,x,y,z,vx,vy,vz,fx,fz,mode,onGround</c>; positions in metres, velocity in m/s). Off by default.
/// </summary>
public sealed class PositionTrace : IDisposable
{
    private readonly HashSet<string> _names;
    private readonly ConcurrentDictionary<uint, string> _traced = new();
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly StreamWriter _out;
    private readonly Timer _flush;

    public PositionTrace(IEnumerable<string> names, string path)
    {
        _names = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        _out = new StreamWriter(path) { AutoFlush = false };
        _out.WriteLine("tick,name,x,y,z,vx,vy,vz,fx,fz,mode,onGround");
        _flush = new Timer(_ => Flush(), null, 1000, 1000);
    }

    /// <summary>Called by the session system when a body opens (or is rebound) for <paramref name="session"/>.</summary>
    public void Bind(uint session, string name)
    {
        if (name != null && _names.Contains(name))
        {
            _traced[session] = name;
        }
    }

    public void Unbind(uint session) => _traced.TryRemove(session, out _);

    public bool IsTraced(uint session, out string name) => _traced.TryGetValue(session, out name);

    public void Record(long tick, string name, in Motor.Ecs.Mover m, byte onGround) => _lines.Enqueue(string.Create(CultureInfo.InvariantCulture,
        $"{tick},{name},{m.X:R},{m.Y:R},{m.Z:R},{m.Vx:R},{m.Vy:R},{m.Vz:R},{m.Fx:R},{m.Fz:R},{m.Mode},{onGround}"));

    private void Flush()
    {
        lock (_out)
        {
            while (_lines.TryDequeue(out var line))
            {
                _out.WriteLine(line);
            }

            _out.Flush();
        }
    }

    public void Dispose()
    {
        _flush.Dispose();
        Flush();
        _out.Dispose();
    }
}
