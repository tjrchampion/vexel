using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using XStream.Core.Xbox;

namespace XStream.App.Services;

/// <summary>
/// Nothing pressed, moved or touched for a while: says so, once, and says when something is again. Keyboard, mouse, touch and
/// controllers; while it's idle the first of any of them only wakes it.
/// </summary>
public sealed class IdleWatch
{
    private readonly Func<TimeSpan?> _after;
    private readonly Func<bool> _may;
    private long _last = Environment.TickCount64;
    private Avalonia.Point? _at;
    private bool _released = true;
    public bool Idle { get; private set; }
    public event Action<bool>? Changed;

    /// <param name="after">How long (null: never).</param>
    /// <param name="may">Is it all right now (Vexel in front, nothing playing)?</param>
    public IdleWatch(Window window, Func<TimeSpan?> after, Func<bool> may)
    {
        (_after, _may) = (after, may);
        void On(RoutedEvent e) => window.AddHandler(e, (object? _, RoutedEventArgs a) => { if (Touch()) a.Handled = true; }, RoutingStrategies.Tunnel, handledEventsToo: true);
        On(InputElement.KeyDownEvent); On(InputElement.PointerPressedEvent); On(InputElement.PointerWheelChangedEvent);
        window.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            // A cursor that twitches on its own, or a window moving under it, isn't somebody.
            var p = e.GetPosition(window);
            if (_at is { } was && Math.Abs(was.X - p.X) + Math.Abs(was.Y - p.Y) < 6) return;
            bool first = _at is null;
            _at = p;
            if (!first) Touch();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        window.Activated += (_, _) => Touch();
        window.Deactivated += (_, _) => Touch();
        new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => Look()).Start();
    }

    /// <summary>Each poll of the controllers. True: they only woke it, so they're not to do anything else until let go.</summary>
    public bool Pad(ReadOnlySpan<GamepadState> states, ReadOnlySpan<bool> connected)
    {
        bool any = false;
        for (int i = 0; i < states.Length; i++)
            if (connected[i]) any |= Active(states[i]);
        if (any && Touch()) { _released = false; return true; }
        if (_released) return false;
        if (!any) _released = true;
        return true;
    }

    /// <summary>A button, or a stick or trigger moved further than drift. Public for tests.</summary>
    public static bool Active(in GamepadState s) => s.Buttons != 0 || s.LeftTrigger > 0.25f || s.RightTrigger > 0.25f
        || Math.Abs(s.LeftX) > 0.35f || Math.Abs(s.LeftY) > 0.35f || Math.Abs(s.RightX) > 0.35f || Math.Abs(s.RightY) > 0.35f;

    /// <summary>Somebody's there. True if that woke it.</summary>
    public bool Touch()
    {
        _last = Environment.TickCount64;
        if (!Idle) return false;
        Idle = false;
        Changed?.Invoke(false);
        return true;
    }

    private void Look()
    {
        if (Idle) { if (!_may()) Touch(); return; }
        if (!_may()) { _last = Environment.TickCount64; return; }
        if (_after() is not { } after || Environment.TickCount64 - _last < after.TotalMilliseconds) return;
        Start();
    }

    public void Start() { if (Idle) return; Idle = true; _at = null; Changed?.Invoke(true); }
}
