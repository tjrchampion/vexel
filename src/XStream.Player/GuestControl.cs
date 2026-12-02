using XStream.Core.Xbox;

namespace XStream.Player;

/// <summary>
/// Which friends' controllers play. Without it a friend watches and talks: nothing they press goes anywhere, and the
/// console isn't told a controller connected. Thread-safe: presses arrive on the network thread while the host changes
/// who plays, and a late press never brings back a controller that was just taken away.
/// </summary>
public sealed class GuestControl(Action<int, GamepadState?> setPad)
{
    private readonly object _lock = new();
    private readonly bool[] _in = new bool[4], _plays = new bool[4];

    public bool Plays(int slot) { lock (_lock) return slot is >= 0 and < 4 && _plays[slot]; }

    public void Joined(int slot, bool plays)
    {
        lock (_lock) { _in[slot] = true; _plays[slot] = plays; if (plays) setPad(slot, Neutral(slot)); }
    }

    public void Left(int slot)
    {
        lock (_lock) { bool had = _plays[slot]; _in[slot] = _plays[slot] = false; if (had) setPad(slot, null); }
    }

    /// <summary>Give a friend a controller, or take it back (anything held is let go).</summary>
    public void Set(int slot, bool plays)
    {
        lock (_lock)
        {
            if (slot is < 0 or > 3 || !_in[slot] || _plays[slot] == plays) return;
            _plays[slot] = plays;
            setPad(slot, plays ? Neutral(slot) : null);
        }
    }

    /// <summary>A friend's controller state. True when it went to the game.</summary>
    public bool Input(int slot, GamepadState s)
    {
        lock (_lock) { if (slot is < 0 or > 3 || !_plays[slot]) return false; setPad(slot, s); return true; }
    }

    private static GamepadState Neutral(int slot) => new((byte)slot, GamepadButtons.None, 0, 0, 0, 0, 0, 0);
}
