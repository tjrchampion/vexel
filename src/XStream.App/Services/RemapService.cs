using Avalonia.Threading;
using XStream.Core.Config;
using XStream.Core.Input;

namespace XStream.App.Services;

/// <summary>
/// Controller layouts for games on this computer: put on just before Vexel starts a game (so the game finds the virtual
/// controller first), or when one starts by itself, and taken off when it ends.
/// </summary>
public sealed class RemapService : IDisposable
{
    private readonly SettingsStore _settings;
    private readonly Action<string> _say;
    private readonly LocalRemap _remap = new(StreamLauncher.Trace);
    private readonly SemaphoreSlim _one = new(1, 1);
    private DateTime _startedAt;
    private string? _want;

    public RemapService(SettingsStore settings, PowerService power, Action<string> say)
    {
        _settings = settings;
        _say = say;
        if (OperatingSystem.IsWindows()) _ = Task.Run(() => { try { HidHide.Show(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }); // after a crash
        power.Changed += () => Sync(power);
        settings.Changed += s => { if (_want is { } k) _ = ApplyAsync(k, announce: true); }; // edited while it's on
    }

    public static string Key(string gameId) => "local:" + gameId;
    /// <summary>Vexel's menu is over the game.</summary>
    public bool Paused { set => _remap.Paused = value; }
    /// <summary>The controller as it really is while its buttons are being changed (only a ROG Ally's own layout gets in the way).</summary>
    public void Plain(bool on) => _ = Task.Run(() => _remap.Plain(on));
    /// <summary>Why a game's buttons can't be changed here (null: they can).</summary>
    public static string? Problem(string key, ControllerProfile p) => key.StartsWith("local:", StringComparison.Ordinal) ? LocalRemap.Unavailable(LocalRemap.Wanted(p) ? p : p with { ButtonMapping = "A=B", OwnLayout = null }) : null;

    private ControllerProfile? Profile(string key) => _settings.Current.GameProfile(key) is not null && _settings.Current.ControllerFor(key) is var p && LocalRemap.Wanted(p) ? p : null;

    /// <summary>About to start this game from Vexel.</summary>
    public Task BeforePlayAsync(string gameId)
    {
        _startedAt = DateTime.UtcNow;
        return ApplyAsync(Key(gameId), announce: true);
    }

    private void Sync(PowerService power)
    {
        string? now = power.Active?.Local is { } l ? Key(l.Game.Id) : null;
        if (now is not null) { _startedAt = default; if (now != _want) _ = ApplyAsync(now, announce: true); return; }
        // Nothing playing: but one just started takes a while to show up.
        if (_want is not null && DateTime.UtcNow - _startedAt > TimeSpan.FromSeconds(90)) _ = ApplyAsync(null, announce: false);
    }

    private async Task ApplyAsync(string? key, bool announce)
    {
        _want = key;
        var p = key is null ? null : Profile(key);
        await _one.WaitAsync();
        try
        {
            if (p is null) { if (_remap.Current is not null) await Task.Run(_remap.Stop); if (key is not null && Profile(key) is null) _want = key; return; }
            var why = await Task.Run(() => _remap.Start(key!, p));
            if (announce && why is not null) Dispatcher.UIThread.Post(() => _say($"{p.GameName}'s controller layout isn't on: {why}"));
        }
        finally { _one.Release(); }
    }

    public void Dispose() => _remap.Dispose();
}
