using XStream.Core.Input;
using XStream.Core.PlayStation;
using XStream.Core.Xbox;

/// <summary>PlayStation and other controllers: kinds, Windows' XInput + SDL2 slots, and their own buttons on a PlayStation.</summary>
static class PadKindTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }

    /// <summary>A backend whose pads the test sets by hand.</summary>
    private sealed class FakePads(string name) : IGamepadBackend
    {
        public readonly bool[] On = new bool[4];
        public readonly PadExtras[] Ext = new PadExtras[4];
        public readonly List<int> Rumbled = [];
        public string Name => name;
        public int MaxPads => 4;
        public void Poll(Span<GamepadState> states, Span<bool> connected)
        {
            for (int i = 0; i < 4; i++) { connected[i] = On[i]; states[i] = new GamepadState((byte)i, GamepadButtons.A, i, 0, 0, 0, 0, 0); }
        }
        public void Rumble(int pad, float low, float high, float l, float r, int ms) => Rumbled.Add(pad);
        public PadExtras Extras(int pad) => Ext[pad];
        public void Dispose() { }
    }

    public static IEnumerable<(string, Action)> All =>
    [
        ("Controllers: SDL types map to Xbox, PlayStation and Switch", () =>
        {
            Eq(PadKind.PlayStation, Sdl2Backend.KindOf(7)); // DualSense
            Eq(PadKind.PlayStation, Sdl2Backend.KindOf(4)); // DualShock 4
            Eq(PadKind.Switch, Sdl2Backend.KindOf(5));
            Eq(PadKind.Xbox, Sdl2Backend.KindOf(2));
            Eq(PadKind.Xbox, Sdl2Backend.KindOf(0));
        }),
        ("Controllers (Windows): XInput pads keep their slots, a DualSense takes a free one and keeps it", () =>
        {
            var x = new FakePads("XInput"); var o = new FakePads("SDL2");
            using var m = new MixedBackend(x, o);
            var st = new GamepadState[4]; var c = new bool[4];
            x.On[0] = true; o.On[0] = true; o.Ext[0] = new PadExtras(0, 0, 0, false, PadKind.PlayStation);
            m.Poll(st, c);
            Eq(true, c[0]); Eq(true, c[1]); Eq(false, c[2]);
            Eq((byte)1, st[1].Index);
            Eq(PadKind.PlayStation, m.Extras(1).Kind);
            Eq(PadKind.Xbox, m.Extras(0).Kind);
            m.Rumble(1, 1, 1, 0, 0, 100); m.Rumble(0, 1, 1, 0, 0, 100);
            Eq(0, o.Rumbled.Single()); Eq(0, x.Rumbled.Single());
            // A second Xbox pad arrives in slot 2: the DualSense stays in slot 1.
            x.On[2] = true;
            m.Poll(st, c);
            Eq(PadKind.PlayStation, m.Extras(1).Kind);
            Eq(true, c[2]);
            // The XInput pad in slot 1 appears: the DualSense moves to the next free slot.
            x.On[1] = true;
            m.Poll(st, c);
            Eq(PadKind.PlayStation, m.Extras(3).Kind);
            Eq(true, c.All(b => b));
        }),
        ("Controllers: a DualSense on a PlayStation sends its own Create, touchpad click and fingers", () =>
        {
            var s = new GamepadState(0, GamepadButtons.View | GamepadButtons.LeftShoulder | GamepadButtons.A, 0, 0, 0, 0, 0, 0);
            var ext = new PadExtras(0, 0, 0, false, PadKind.PlayStation, CreateButton: false, TouchpadClick: true,
                Finger0: new PadFinger(true, 0.25f, 0.5f));
            var ps = PsInputMap.From(s, ext);
            Eq(true, (ps.Buttons & PsButtons.Touchpad) != 0);
            Eq(false, (ps.Buttons & PsButtons.Create) != 0);   // View from the touchpad click isn't Create here
            Eq(true, (ps.Buttons & PsButtons.L1) != 0);        // LB stays L1
            Eq(true, ps.Touch0.Down);
            Eq((ushort)16384, ps.Touch0.X);  // a quarter across (0..65535; the helper scales to the console's own range)
            Eq(false, ps.Touch1.Down);
            ps = PsInputMap.From(s with { Buttons = GamepadButtons.View }, ext with { CreateButton = true, TouchpadClick = false, Finger0 = default });
            Eq(true, (ps.Buttons & PsButtons.Create) != 0);
            Eq(false, (ps.Buttons & PsButtons.Touchpad) != 0);
            // An Xbox controller: View + LB is Create, as before.
            ps = PsInputMap.From(s with { Buttons = GamepadButtons.View | GamepadButtons.LeftShoulder }, default);
            Eq(true, (ps.Buttons & PsButtons.Create) != 0);
        }),
    ];
}
