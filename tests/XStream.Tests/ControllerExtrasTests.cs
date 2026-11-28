using XStream.Core.Config;
using XStream.Core.Input;
using XStream.Core.Xbox;

/// <summary>Stick deadzones and curves, trigger hair and deadzone, macros (parsing, playback, cancel, pause, recording), touch controls, per-game storage.</summary>
static class ControllerExtrasTests
{
    private static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what} expected {expected}, got {actual}");
    }
    private static void Near(double expected, double actual, double tol, string what = "")
    {
        if (Math.Abs(expected - actual) > tol) throw new Exception($"{what} expected {expected}±{tol}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    public static IEnumerable<(string, Action)> All =>
    [
        ("Sticks: radial deadzone rescales from its edge and keeps the direction; outer deadzone reaches full early", () =>
        {
            var s = new StickShape(0.2f, 1, StickCurve.Linear, 1, 0);
            Eq((0f, 0f), s.Apply(0.15f, 0.1f), "inside");
            var (x, y) = s.Apply(0.6f, 0);
            Near(0.5, x, 1e-5, "rescaled"); Eq(0f, y);
            // Diagonal: same angle, distance rescaled.
            var (dx, dy) = s.Apply(0.42426f, 0.42426f); // |0.6|
            Near(dx, dy, 1e-6, "still diagonal"); Near(0.5, Math.Sqrt(dx * dx + dy * dy), 1e-4, "diagonal distance");
            Near(0, s.Response(0.2f), 1e-6, "no jump at the edge"); Near(0.0125, s.Response(0.21f), 1e-4, "smooth start");
            var o = new StickShape(0.1f, 0.8f, StickCurve.Linear, 1, 0);
            Near(1, o.Response(0.8f), 1e-6, "full at outer"); Near(1, o.Response(0.95f), 1e-6, "past outer");
            var (fx, fy) = o.Apply(0.9f, 0.9f);
            Near(1, Math.Sqrt(fx * fx + fy * fy), 1e-5, "never past the circle");
            // The pump's old behaviour is the default.
            var (px, _) = StickTuning.Default.Left.Apply(0.52f, 0);
            Near(InputPump.Radial(0.52f, 0, 0.04f).x, px, 1e-6, "default = old radial");
        }),
        ("Sticks: curves (smooth, aggressive, custom) and anti-deadzone", () =>
        {
            StickShape S(StickCurve c, float e = 1, float anti = 0, float inner = 0) => new(inner, 1, c, e, anti);
            Near(0.5, S(StickCurve.Linear).Response(0.5f), 1e-6);
            Near(0.25, S(StickCurve.Smooth).Response(0.5f), 1e-6, "smooth");
            Near(Math.Sqrt(0.5), S(StickCurve.Aggressive).Response(0.5f), 1e-6, "aggressive");
            Near(0.125, S(StickCurve.Custom, 3).Response(0.5f), 1e-6, "custom 3");
            Near(Math.Pow(0.5, 0.3), S(StickCurve.Custom, 0.1f).Response(0.5f), 1e-6, "custom clamped to 0.3");
            foreach (var c in Enum.GetValues<StickCurve>()) Near(1, S(c, 2).Response(1), 1e-6, "full is full: " + c);
            // Anti-deadzone: past the inner deadzone the console's stick starts at the anti value.
            var a = S(StickCurve.Linear, anti: 0.2f, inner: 0.1f);
            Eq(0f, a.Response(0.09f), "still dead");
            Near(0.2, a.Response(0.1001f), 1e-3, "starts past the game's deadzone");
            Near(0.6, a.Response(0.55f), 1e-5, "half way");
            Near(1, a.Response(1), 1e-6, "full");
        }),
        ("Triggers: deadzone rescales; hair trigger makes any pull full (but not resting noise)", () =>
        {
            var d = new TriggerShape(0.2f, false);
            Eq(0f, d.Apply(0.19f)); Near(0.5, d.Apply(0.6f), 1e-6); Eq(1f, d.Apply(1));
            var h = new TriggerShape(0, true);
            Eq(0f, h.Apply(0.01f), "noise"); Eq(1f, h.Apply(0.05f), "light pull"); Eq(0f, h.Apply(0));
            var hd = new TriggerShape(0.1f, true);
            Eq(0f, hd.Apply(0.08f)); Eq(1f, hd.Apply(0.11f));
            var t = StickTuning.Parse("RT:hair;LT:dz=0.2");
            var s = t.Apply(new GamepadState(0, GamepadButtons.A, 0, 0, 0, 0, 0.6f, 0.1f));
            Near(0.5, s.LeftTrigger, 1e-6); Eq(1f, s.RightTrigger); Eq(GamepadButtons.A, s.Buttons);
        }),
        ("Sticks: text round-trip, only what differs, unknowns skipped, values kept in range", () =>
        {
            Eq("", StickTuning.Default.ToText());
            True(StickTuning.Parse("").IsDefault && StickTuning.Parse(null).IsDefault, "empty");
            var t = StickTuning.Parse("LS:inner=0.08,outer=0.95,curve=smooth,anti=0.1;RS:curve=1.6;RT:dz=0.05,hair;XX:1;LS:inner=0.08,bogus=2", out var problems);
            Eq(2, problems.Count, "problems " + string.Join("|", problems));
            // The second LS replaces the first.
            Eq(0.08f, t.Left.Inner); Eq(1f, t.Left.Outer); Eq(StickCurve.Linear, t.Left.Curve);
            Eq(StickCurve.Custom, t.Right.Curve); Eq(1.6f, t.Right.Exponent);
            True(t.RightTrigger.Hair && t.RightTrigger.Deadzone == 0.05f && !t.LeftTrigger.Hair, "triggers");
            Eq("LS:inner=0.08;RS:curve=1.6;RT:dz=0.05,hair", t.ToText());
            Eq(t, StickTuning.Parse(t.ToText()));
            var full = StickTuning.Parse("LS:inner=0.08,outer=0.95,curve=aggressive,anti=0.1");
            Eq("LS:inner=0.08,outer=0.95,curve=aggressive,anti=0.1", full.ToText());
            var wild = StickTuning.Parse("LS:inner=0.9,outer=0.2,anti=3,curve=9");
            Eq(0.5f, wild.Left.Inner); True(wild.Left.Outer >= 0.6f, "outer clear of inner"); Eq(0.5f, wild.Left.AntiDeadzone); Eq(3f, wild.Left.Exponent);
        }),
        ("Sticks: the pump applies them first (and switches live)", () =>
        {
            var pad = new Pad { Connected = true, State = new GamepadState(0, 0, 0.15f, 0, 0.6f, 0, 0.03f, 0) };
            GamepadState last = default;
            var pump = new InputPump(pad, new InputOptions { Sticks = StickTuning.Parse("LS:inner=0.2;RS:inner=0.2;LT:hair") }, f => last = f[0]);
            pump.Step(0);
            Eq(0f, last.LeftX, "inside the deadzone"); Near(0.5, last.RightX, 1e-5, "rescaled"); Eq(1f, last.LeftTrigger, "hair");
            pump.SetExtras(StickTuning.Default, MacroSet.None);
            pump.Step(1);
            Near(InputPump.Radial(0.15f, 0, 0.04f).x, last.LeftX, 1e-5, "standard now");
            Eq(0.03f, last.LeftTrigger);
        }),
        ("Macros: parse, round-trip, friendly steps, the 10 s limit, two identical presses kept apart", () =>
        {
            var set = MacroSet.Parse("Paddle1=A,wait:50,B; LB+RB = X+Y:120 ,wait 100 ms, RT:300 ;Key:G=Up;Bogus=A;View=Q;Menu=", out var problems);
            Eq(3, set.Items.Count); Eq(3, problems.Count, string.Join("|", problems));
            Eq("Paddle1=A,wait:50,B;LeftShoulder+RightShoulder=X+Y:120,wait:100,RT:300;Key:G=DPadUp", set.ToText());
            Eq(set.ToText(), MacroSet.Parse(set.ToText()).ToText());
            Eq("LB + RB", set.Items[1].Trigger.Describe());
            Eq("X + Y for 120 ms, wait 100 ms, RT for 300 ms", set.Items[1].Describe());
            var friendly = MacroSet.TrySteps(set.Items[1].Describe(), out _)!;
            Eq(string.Join(",", set.Items[1].Steps), string.Join(",", friendly), "launcher text reads back");
            True(MacroSet.TrySteps("A, jump", out string bad) is null && bad == "jump", "bad step named");
            var longOne = MacroSet.Parse("View=A:4000,wait:4000,B:4000").Items[0];
            Eq(Macro.MaxTotalMs, longOne.TotalMs); Eq(2000, longOne.Steps[^1].Ms);
            var twice = MacroSet.Parse("View=A,A").Items[0];
            Eq("A,wait:20,A", string.Join(",", twice.Steps.Select(s => s.ToText())));
            Eq("View=A", MacroSet.Parse("View=A,wait:500").ToText()); // a trailing wait does nothing
            True(set.Items[0].Trigger.IsSingle && !set.Items[1].Trigger.IsSingle && set.Items[2].Trigger.IsSingle, "single vs combo");
        }),
        ("Macros: play exactly on time into the stream; the paddle trigger never reaches the game", () =>
        {
            var pad = new Pad { Connected = true };
            var log = new SortedDictionary<double, GamepadState>();
            double t = 0;
            var pump = new InputPump(pad, new InputOptions { Macros = MacroSet.Parse("Paddle1=A,wait:50,B:100"), Mapping = ControllerMapping.Parse("Paddle1=X"), HeartbeatMs = 1e9 },
                f => log[t] = f[0]);
            for (t = 0; t < 10; t++) pump.Step(t);
            pad.Paddles = 1; // P1 down at 10 ms
            for (; t < 30; t++) pump.Step(t);
            pad.Paddles = 0;
            for (; t < 500; t++) pump.Step(t);
            var changes = log.Where(kv => kv.Key >= 10).Select(kv => (kv.Key, kv.Value.Buttons)).ToList();
            Eq("10:A,90:None,140:B,240:None", string.Join(",", changes.Select(c => $"{c.Key}:{c.Buttons}")));
            True(log.Values.All(s => (s.Buttons & GamepadButtons.X) == 0), "the paddle's own mapping is taken over");
        }),
        ("Macros: pressing the trigger again cancels; a single button trigger is taken out; a combo passes through", () =>
        {
            var pad = new Pad { Connected = true };
            GamepadState last = default;
            var pump = new InputPump(pad, new InputOptions { Macros = MacroSet.Parse("View=A:1000;LB+RB=Y:1000") }, f => last = f[0]);
            pad.State = new GamepadState(0, GamepadButtons.View, 0, 0, 0, 0, 0, 0);
            pump.Step(0);
            Eq(GamepadButtons.A, last.Buttons, "playing, View taken out");
            pad.State = default; pump.Step(10);
            Eq(GamepadButtons.A, last.Buttons, "still playing");
            pad.State = new GamepadState(0, GamepadButtons.View, 0, 0, 0, 0, 0, 0); pump.Step(20);
            Eq(GamepadButtons.None, last.Buttons, "pressed again: stopped");
            pad.State = default; pump.Step(30);
            Eq(GamepadButtons.None, last.Buttons);
            // Combo: LB alone is LB; LB + RB starts the macro and the combo's buttons are held back while it plays.
            pad.State = new GamepadState(0, GamepadButtons.LeftShoulder, 0, 0, 0, 0, 0, 0); pump.Step(40);
            Eq(GamepadButtons.LeftShoulder, last.Buttons);
            pad.State = new GamepadState(0, GamepadButtons.LeftShoulder | GamepadButtons.RightShoulder | GamepadButtons.B, 0, 0, 0, 0, 0, 0); pump.Step(50);
            Eq(GamepadButtons.Y | GamepadButtons.B, last.Buttons, "macro plus the rest of the pad");
            pump.Step(1100);
            Eq(GamepadButtons.LeftShoulder | GamepadButtons.RightShoulder | GamepadButtons.B, last.Buttons, "finished: the combo is just buttons again");
        }),
        ("Macros: wait while the stream menu has the controller, then carry on where they were", () =>
        {
            var pad = new Pad { Connected = true };
            GamepadState last = default;
            bool menu = false;
            var pump = new InputPump(pad, new InputOptions { Macros = MacroSet.Parse("View=A:100,B:100") }, f => last = f[0]) { ModesPaused = () => menu };
            pad.State = new GamepadState(0, GamepadButtons.View, 0, 0, 0, 0, 0, 0); pump.Step(0);
            pad.State = default; pump.Step(50);
            Eq(GamepadButtons.A, last.Buttons);
            menu = true;
            pad.State = new GamepadState(0, GamepadButtons.View, 0, 0, 0, 0, 0, 0); pump.Step(60);
            Eq(GamepadButtons.View, last.Buttons, "menu: real buttons pass, nothing played, no cancel");
            pad.State = default; pump.Step(5000);
            Eq(GamepadButtons.None, last.Buttons);
            menu = false;
            pump.Step(5001);
            Eq(GamepadButtons.A, last.Buttons, "50 ms of A were left");
            pump.Step(5045);
            Eq(GamepadButtons.B, last.Buttons, "then B");
            pump.Step(5200);
            Eq(GamepadButtons.None, last.Buttons, "done");
        }),
        ("Macros: a key starts one (from the stream window's keys)", () =>
        {
            var kbm = new KeyboardMouseInput(KeyboardMouseMode.Off, KeyboardBindings.Default, new MouseStick(1), _ => { });
            var pad = new Pad { Connected = true };
            GamepadState last = default;
            var pump = new InputPump(pad, new InputOptions { KeyboardMouse = kbm, Macros = MacroSet.Parse("Key:G=Y:200") }, f => last = f[0]);
            pump.Step(0);
            Eq(GamepadButtons.None, last.Buttons);
            var ev = new byte[64];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ev, 0x300);
            KeyNames.TryParse("G", out int g);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ev.AsSpan(16), (uint)g);
            kbm.OnEvent(ev);
            pump.Step(10);
            Eq(GamepadButtons.Y, last.Buttons);
        }),
        ("Macros: recording ignores the starting press, rounds times, drops the quiet at both ends", () =>
        {
            uint A = (uint)GamepadButtons.A, B = (uint)GamepadButtons.B;
            var r = new MacroRecorder(A, 0);
            r.Sample(A, 10); r.Sample(0, 40); // the press that started recording, let go
            r.Sample(0, 500);
            True(!r.HasSteps, "nothing yet");
            r.Sample(B, 1000);
            r.Sample(B | A, 1083);
            r.Sample(0, 1147);
            r.Sample(A, 1301);
            Near(1100 - 1000 + 47, r.ElapsedMs(1147), 1e-9);
            Near(0, r.QuietMs(1400), 1e-9, "something held");
            r.Sample(0, 1380);
            Near(620, r.QuietMs(2000), 1e-9);
            var steps = r.Finish(3000);
            Eq("B,A+B:60,wait:150,A", string.Join(",", steps.Select(s => s.ToText())));
            True(MacroRecorder.Bits(new GamepadState(0, 0, 0, 0, 0, 0, 0.6f, 0.2f)) == ButtonModes.LeftTriggerBit, "triggers from half way");
            var full = new MacroRecorder(0, 0);
            full.Sample(A, 0);
            True(!full.IsFull(9999) && full.IsFull(10000), "10 s");
        }),
        ("Touch: hit-testing turns fingers into a pad (sticks Y up, slide between buttons, D-pad diagonals, triggers full)", () =>
        {
            var t = new TouchControls(TouchControlsMode.Always);
            var k = TouchControls.Layout(1);
            var ls = k.First(c => c.Kind == TouchKind.Stick && c.Stick == 0);
            var rs = k.First(c => c.Kind == TouchKind.Stick && c.Stick == 1);
            var a = k.First(c => c.Label == "A"); var b = k.First(c => c.Label == "B");
            var lt = k.First(c => c.Label == "LT"); var dpad = k.First(c => c.Kind == TouchKind.DPad);
            True(!t.OnTouch(TouchPhase.Down, 9, 960, 600), "empty space is left for the stream");
            True(!t.HitsControl(960, 600) && t.HitsControl(a.X, a.Y), "hits");
            True(t.OnTouch(TouchPhase.Down, 1, ls.X, ls.Y), "stick taken");
            t.OnTouch(TouchPhase.Move, 1, ls.X + ls.R * 0.5f, ls.Y - ls.R * 0.5f);
            var s = t.Read();
            Near(0.5, s.LeftX, 1e-5); Near(0.5, s.LeftY, 1e-5, "up is positive");
            t.OnTouch(TouchPhase.Move, 1, ls.X - ls.R * 3, ls.Y); // wandered off: still the stick, clamped
            Near(-1, t.Read().LeftX, 1e-5);
            t.OnTouch(TouchPhase.Down, 2, a.X, a.Y);
            Eq(GamepadButtons.A, t.Read().Buttons);
            t.OnTouch(TouchPhase.Move, 2, b.X, b.Y);
            Eq(GamepadButtons.B, t.Read().Buttons, "slid to B");
            t.OnTouch(TouchPhase.Down, 3, lt.X, lt.Y);
            Eq(1f, t.Read().LeftTrigger);
            t.OnTouch(TouchPhase.Down, 4, rs.X, rs.Y + rs.R);
            Near(-1, t.Read().RightY, 1e-5, "right stick down");
            t.OnTouch(TouchPhase.Up, 2, b.X, b.Y); t.OnTouch(TouchPhase.Up, 3, 0, 0); t.OnTouch(TouchPhase.Up, 1, 0, 0); t.OnTouch(TouchPhase.Up, 4, 0, 0);
            Eq(default(GamepadState), t.Read(), "all let go");
            t.OnTouch(TouchPhase.Down, 5, dpad.X + dpad.R * 0.6f, dpad.Y - dpad.R * 0.6f);
            Eq(GamepadButtons.DPadUp | GamepadButtons.DPadRight, t.Read().Buttons, "up-right");
            Eq((uint)GamepadButtons.DPadLeft, TouchControls.DPad(-50, 2, 100));
            Eq(0u, TouchControls.DPad(5, 5, 100), "centre");
            // Bigger layout grows in from the edges.
            True(TouchControls.Layout(1.4).First(c => c.Label == "A").R > a.R, "size");
        }),
        ("Touch: Auto shows after a touch with no controller, hides for one; blocked by the menu; the pump sends it as pad 0", () =>
        {
            var t = new TouchControls(TouchControlsMode.Auto);
            var a = TouchControls.Layout(1).First(c => c.Label == "A");
            True(!t.Shown, "not before a touch");
            True(t.OnTouch(TouchPhase.Down, 1, a.X, a.Y) && t.Shown, "first touch brings them up");
            Eq(GamepadButtons.None, t.Read().Buttons, "without pressing");
            t.OnTouch(TouchPhase.Up, 1, a.X, a.Y);
            var none = new Pad();
            GamepadState last = default; int frames = 0;
            var pump = new InputPump(none, new InputOptions { Touch = t, Macros = MacroSet.Parse("View=Y:100") }, f => { last = f[0]; frames++; });
            t.OnTouch(TouchPhase.Down, 2, a.X, a.Y);
            pump.Step(0);
            Eq(GamepadButtons.A, last.Buttons, "touch pad is pad 0");
            Eq((byte)0, last.Index);
            bool menu = true;
            t.Blocked = () => menu;
            Eq(default(GamepadState), t.Read(), "menu: neutral");
            menu = false;
            none.Connected = true;
            pump.Step(1);
            True(!t.Shown && t.RealPad, "a controller took over");
            Eq(GamepadButtons.None, last.Buttons);
            var off = new TouchControls(TouchControlsMode.Off);
            True(!off.OnTouch(TouchPhase.Down, 1, a.X, a.Y) && !off.Shown, "off");
        }),
        ("Per game: sticks, macros and touch follow all games unless the game has its own; stream edits don't leak; saved and loaded", () =>
        {
            var s = new AppSettings { StickTuning = "LS:curve=smooth", Macros = "View=A", TouchControls = TouchControlsMode.Auto }
                .WithProfile(new ControllerProfile("123", "Halo") { OwnLayout = false, StickTuning = "RT:hair", TouchControls = TouchControlsMode.Always });
            True(s.GameProfile("123")!.HasOverrides, "settings-only profile counts");
            var e = s.EffectiveFor("123");
            Eq("RT:hair", e.StickTuning); Eq("View=A", e.Macros); Eq(TouchControlsMode.Always, e.TouchControls);
            var other = s.EffectiveFor("999");
            Eq("LS:curve=smooth", other.StickTuning); Eq(TouchControlsMode.Auto, other.TouchControls);
            var c = s.ControllerFor("123");
            True(!c.SameController(s.ControllerFor(null)) && !c.SameSetup(s.ControllerFor(null)), "a change the pump must see");
            True(c.Summary.Contains("hair RT") && c.Summary.Contains("1 macro") && c.Summary.Contains("touch controls always"), c.Summary);
            // A stream-menu edit (volume) while Halo runs must not copy Halo's sticks into all games.
            var after = s.ApplyEdit("123", x => x with { Volume = 40 });
            Eq("LS:curve=smooth", after.StickTuning); Eq(TouchControlsMode.Auto, after.TouchControls); Eq(40, after.Volume);
            Eq("RT:hair", after.GameProfile("123")!.StickTuning);
            string path = Path.Combine(Path.GetTempPath(), $"xstream-extras-{Environment.ProcessId}.json");
            try
            {
                after.Save(path);
                var back = AppSettings.Load(path);
                Eq(after.StickTuning, back.StickTuning); Eq(after.Macros, back.Macros); Eq(TouchControlsMode.Always, back.GameProfile("123")!.TouchControls);
                Eq<string?>(null, back.GameProfile("123")!.Macros);
                Eq(1.0, back.TouchSize); Eq(0.5, back.TouchOpacity);
            }
            finally { File.Delete(path); }
            // Old files (no such fields) load as the defaults.
            var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"SettingsVersion\":6}")!;
            Eq("", old.StickTuning); Eq("", old.Macros); Eq(TouchControlsMode.Auto, old.TouchControls);
        }),
    ];

    private sealed class Pad : IGamepadBackend
    {
        public GamepadState State;
        public bool Connected;
        public byte Paddles;
        public string Name => "test";
        public int MaxPads => 4;
        public void Poll(Span<GamepadState> s, Span<bool> c) { s[0] = State; c[0] = Connected; c[1] = c[2] = c[3] = false; }
        public PadExtras Extras(int pad) => new(Paddles, 0, 0, false);
        public void Rumble(int pad, float low, float high, float lt, float rt, int ms) { }
        public void Dispose() { }
    }
}
