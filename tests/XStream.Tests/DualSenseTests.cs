using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using XStream.Core.Audio;
using XStream.Core.Config;
using XStream.Core.Input;
using XStream.Core.PlayStation;
using XStream.Core.PlayStation.Testing;
using XStream.Core.Xbox;
using XStream.Player;

/// <summary>
/// DualSense features: output reports, trigger effects, motion to a PlayStation, the touchpad as a mouse, haptics
/// routing, the microphone for Remote Play, the protocol additions, and a whole headless PlayStation stream with a
/// pretend DualSense recording what Vexel sent to it. No controller, console or sound card needed.
/// </summary>
static class DualSenseTests
{
    private static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what} expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }
    private static bool Until(Func<bool> cond, int ms = 5000)
    {
        var t = System.Diagnostics.Stopwatch.StartNew();
        while (!cond()) { if (t.ElapsedMilliseconds > ms) return false; Thread.Sleep(10); }
        return true;
    }
    private static string Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(b);

    /// <summary>A pretend controller set: pads and their extras set by hand; records every effect, lightbar and rumble sent.</summary>
    internal sealed class RecordingPads : IGamepadBackend
    {
        public readonly bool[] On = new bool[4];
        public readonly PadExtras[] Ext = new PadExtras[4];
        public readonly GamepadButtons[] Buttons = new GamepadButtons[4];
        public readonly ConcurrentQueue<(int Pad, byte[] Effect)> Effects = new();
        public readonly ConcurrentQueue<(int Pad, byte R, byte G, byte B)> Lightbars = new();
        public readonly ConcurrentQueue<(int Pad, float Low, float High, float L, float R, int Ms)> Rumbles = new();
        public bool Motion, AcceptEffects = true;
        public string Name => "recording";
        public int MaxPads => 4;
        public void Poll(Span<GamepadState> states, Span<bool> connected)
        {
            for (int i = 0; i < 4; i++) { connected[i] = On[i]; states[i] = new GamepadState((byte)i, Buttons[i], 0, 0, 0, 0, 0, 0); }
        }
        public void Rumble(int pad, float low, float high, float l, float r, int ms) => Rumbles.Enqueue((pad, low, high, l, r, ms));
        public PadExtras Extras(int pad) => Ext[pad];
        public void EnableMotion(bool on) => Motion = on;
        public bool SendDualSenseEffect(int pad, ReadOnlySpan<byte> effect)
        {
            if (!AcceptEffects || !Ext[pad].DualSense) return false;
            Effects.Enqueue((pad, effect.ToArray()));
            return true;
        }
        public bool SetLightbar(int pad, byte r, byte g, byte b)
        {
            if (Ext[pad].Kind != PadKind.PlayStation) return false;
            Lightbars.Enqueue((pad, r, g, b));
            return true;
        }
        public void Dispose() { }

        public static PadExtras DualSensePad => new(0, 0, 0, false, PadKind.PlayStation, DualSense: true);
        public IEnumerable<byte[]> Triggers(int pad) => Effects.Where(e => e.Pad == pad && e.Effect[0] != 0).Select(e => e.Effect);
    }

    private sealed class RecordingSink : IHapticsSink
    {
        public readonly ConcurrentQueue<byte[]> Packets = new();
        public float Gain { get; set; } = 1;
        public void Push(ReadOnlySpan<byte> pcm) => Packets.Enqueue(pcm.ToArray());
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    private static byte[] Pcm(params (short L, short R)[] frames)
    {
        var b = new byte[frames.Length * 4];
        for (int i = 0; i < frames.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(i * 4), frames[i].L);
            BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(i * 4 + 2), frames[i].R);
        }
        return b;
    }

    public static IEnumerable<(string, Action)> All =>
    [
        ("DualSense report: triggers, lightbar, player lights and mute light land where the controller reads them", () =>
        {
            var l = TriggerEffect.From(0x21, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
            var r = TriggerEffect.From(0x26, [11, 12, 13, 14, 15, 16, 17, 18, 19, 20]);
            var t = DualSenseReport.Triggers(l, r, reduction: 3, rumbleReduction: 6);
            Eq(DualSenseReport.Size, t.Length); Eq(47, t.Length);
            Eq((byte)0x0C, t[0], "flags 0: both triggers");
            Eq((byte)0x40, t[1], "flags 1: motor power only");
            Eq((byte)0x26, t[10], "right trigger mode at 10"); Eq("0B0C0D0E0F1011121314", Hex(t.AsSpan(11, 10)));
            Eq((byte)0x21, t[21], "left trigger mode at 21"); Eq("0102030405060708090A", Hex(t.AsSpan(22, 10)));
            Eq((byte)0x36, t[36], "trigger reduction high nibble, rumble low");
            True(t.AsSpan(41).ToArray().All(b => b == 0), "no lights touched");
            var off = DualSenseReport.Triggers(TriggerEffect.Off, default);
            Eq((byte)0x05, off[10]); Eq((byte)0x05, off[21], "mode 0 is sent as off (0x05)");

            var lb = DualSenseReport.Lightbar(0x3D, 0xDC, 0x97);
            Eq((byte)0, lb[0]); Eq((byte)0x04, lb[1]); Eq("3DDC97", Hex(lb.AsSpan(44, 3)));
            byte[] patterns = [0x00, 0x04, 0x0A, 0x15, 0x1B, 0x1F];
            for (int p = 0; p <= 5; p++)
            {
                var pl = DualSenseReport.PlayerLeds(p);
                Eq((byte)0x10, pl[1]); Eq(patterns[p], pl[43], $"player {p}");
            }
            Eq((byte)0x1F, DualSenseReport.PlayerPattern(9), "more than five: all lit");
            var mic = DualSenseReport.MicLed(true);
            Eq((byte)0x01, mic[1]); Eq((byte)1, mic[8]); Eq((byte)0, DualSenseReport.MicLed(false)[8]);
            Eq(0, DualSenseReport.Reduction(1)); Eq(3, DualSenseReport.Reduction(2)); Eq(6, DualSenseReport.Reduction(3));
        }),
        ("DualSense triggers: the console's effects pass through; Vexel's resistance and vibration are the standard layout", () =>
        {
            // What the pretend consoles send (computed by hand: zones 3-9 at strength 5; zones 0-9 at amplitude 8, 40 Hz).
            Eq(TriggerEffect.From(PsFakeHelper.DemoLeftMode, PsFakeHelper.DemoLeft), DualSenseTriggers.Feedback(3, 5));
            Eq(TriggerEffect.From(PsFakeHelper.DemoRightMode, PsFakeHelper.DemoRight), DualSenseTriggers.Vibration(0, 8, 40));
            var console = DualSenseTriggers.FromConsole(0x25, [9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 99]);
            Span<byte> p = stackalloc byte[10]; console.Params(p);
            Eq((byte)0x25, console.Mode); Eq("09080706050403020100", Hex(p), "ten bytes, the eleventh ignored");
            True(DualSenseTriggers.FromConsole(0, [1, 2]).IsOff, "mode 0: off");
            True(DualSenseTriggers.Feedback(10, 3).IsOff && DualSenseTriggers.Feedback(2, 0).IsOff, "out of range: off");

            True(DualSenseTriggers.FromImpulse(0, false).IsOff, "still: off");
            Eq(DualSenseTriggers.Resistance, DualSenseTriggers.FromImpulse(0, true), "still with the resistance feel");
            var half = DualSenseTriggers.FromImpulse(0.5f, false);
            Eq(TriggerEffect.ModeVibration, half.Mode);
            half.Params(p);
            Eq((ushort)0x3FF, BinaryPrimitives.ReadUInt16LittleEndian(p), "all ten zones");
            Eq(3u, BinaryPrimitives.ReadUInt32LittleEndian(p[2..]) & 7, "amplitude 4 (stored as 3)");
            Eq((byte)DualSenseTriggers.ImpulseHz, p[8]);
            var full = DualSenseTriggers.FromImpulse(1.4f, true);
            full.Params(p);
            Eq((ushort)0x3F8, BinaryPrimitives.ReadUInt16LittleEndian(p), "with resistance it starts a third of the way down");
            Eq(7u, (BinaryPrimitives.ReadUInt32LittleEndian(p[2..]) >> 9) & 7, "amplitude 8 at the most");
        }),
        ("DualSense effects: a PlayStation game's triggers, colour and player go to the pad; the menu and the end slacken them", () =>
        {
            var pads = new RecordingPads();
            pads.Ext[0] = RecordingPads.DualSensePad;
            var settings = new DualSenseSettings();
            var fx = new DualSenseFx(pads, () => settings);
            fx.ConsoleTriggers(DualSenseTriggers.Feedback(3, 5), DualSenseTriggers.Vibration(0, 8, 40));
            Eq(0, pads.Effects.Count, "nothing before the stream starts");
            fx.BeginConsole();
            var last = pads.Triggers(0).Last();
            Eq((byte)0x21, last[21]); Eq((byte)0x26, last[10]);
            Eq((0, (byte)0x3D, (byte)0xDC, (byte)0x97), pads.Lightbars.Last(), "Vexel green until the game says");
            fx.ConsoleLed(255, 0, 64);
            Eq((0, (byte)255, (byte)0, (byte)64), pads.Lightbars.Last());
            fx.ConsolePlayerIndex(1);
            Eq((byte)0x0A, pads.Effects.Last(e => e.Effect[1] == DualSenseReport.Flag1PlayerLeds).Effect[43], "player 2");
            int n = pads.Effects.Count;
            fx.ConsoleTriggers(DualSenseTriggers.Feedback(3, 5), DualSenseTriggers.Vibration(0, 8, 40));
            Eq(n, pads.Effects.Count, "the same again isn't resent");
            fx.Pause(true);
            Eq((byte)0x05, pads.Triggers(0).Last()[21], "menu open: slack");
            fx.Pause(false);
            Eq((byte)0x21, pads.Triggers(0).Last()[21], "menu closed: back");
            fx.ConsoleIntensity(null, 3);
            Eq((byte)0x60, pads.Triggers(0).Last()[36], "the console's weak trigger setting");
            fx.ConsoleIntensity(null, 0);
            Eq((byte)0x05, pads.Triggers(0).Last()[21], "triggers turned off on the console");
            fx.ConsoleIntensity(null, 1);
            settings = settings with { AdaptiveTriggers = false, Lightbar = DualSenseLightbar.Off };
            fx.Refresh();
            Eq((byte)0x05, pads.Triggers(0).Last()[21], "setting off");
            Eq((0, (byte)0, (byte)0, (byte)0), pads.Lightbars.Last(), "lightbar off");
            settings = new DualSenseSettings { Lightbar = DualSenseLightbar.VexelGreen };
            fx.Refresh();
            Eq((0, (byte)0x3D, (byte)0xDC, (byte)0x97), pads.Lightbars.Last(), "Vexel green chosen over the game's colour");
            // The controller moves to another slot: the old one is let go, the new one gets the effects.
            pads.Ext[2] = RecordingPads.DualSensePad;
            fx.Pad = 2;
            Eq((byte)0x05, pads.Triggers(0).Last()[21]); Eq((byte)0x21, pads.Triggers(2).Last()[21]);
            fx.MicLed(true);
            Eq(2, pads.Effects.Count(e => e.Effect[1] == DualSenseReport.Flag1MicLed && e.Effect[8] == 1), "both DualSenses' mute lights");
            fx.Reset();
            Eq((byte)0x05, pads.Triggers(2).Last()[21], "ended: slack");
            Eq((2, (byte)0x3D, (byte)0xDC, (byte)0x97), pads.Lightbars.Last(), "ended: Vexel green");
            Eq((byte)0, pads.Effects.Last(e => e.Pad == 2 && e.Effect[1] == DualSenseReport.Flag1MicLed).Effect[8], "ended: mute light off");
            n = pads.Effects.Count;
            fx.ConsoleTriggers(DualSenseTriggers.Feedback(1, 8), TriggerEffect.Off);
            fx.MicLed(true);
            Eq(n, pads.Effects.Count, "nothing after the end");
        }),
        ("DualSense effects: Xbox impulse rumble vibrates a DualSense's triggers, times out, and leaves other pads to their motors", () =>
        {
            var pads = new RecordingPads();
            pads.Ext[0] = RecordingPads.DualSensePad;
            pads.Ext[1] = new PadExtras(0, 0, 0, false, PadKind.Xbox);
            True(!new DualSenseSettings().TriggerRumble, "off by default, like Xbox trigger rumble");
            var settings = new DualSenseSettings { TriggerRumble = true };
            var fx = new DualSenseFx(pads, () => settings);
            True(!fx.ImpulseTriggers(1, 1, 1), "an Xbox pad: its own trigger motors");
            True(fx.ImpulseTriggers(0, 0, 0), "a DualSense, still: handled");
            Eq(0, pads.Effects.Count, "nothing to send yet: the triggers are left alone");
            True(fx.ImpulseTriggers(0, 0.9f, 0, durationMs: 80), "a DualSense: handled");
            var v = pads.Triggers(0).Last();
            Eq((byte)0x26, v[21], "left vibrates"); Eq((byte)0x05, v[10], "right still");
            True(Until(() => pads.Triggers(0).Last()[21] == 0x05, 2000), "the rumble's length runs out: off again");
            fx.PlayerNumber(0);
            Eq((byte)0x04, pads.Effects.Last(e => e.Effect[1] == DualSenseReport.Flag1PlayerLeds).Effect[43], "pad 0 is player 1");
            Eq((0, (byte)0x3D, (byte)0xDC, (byte)0x97), pads.Lightbars.Last());
            settings = settings with { TriggerRumble = false };
            True(!fx.ImpulseTriggers(0, 1, 1), "trigger rumble off: not handled");
            settings = settings with { TriggerResistance = true };
            True(fx.ImpulseTriggers(0, 1, 1), "resistance alone still handles it");
            Eq((byte)0x21, pads.Triggers(0).Last()[21], "resistance, no vibration (trigger rumble is off)");
        }),
        ("DualSense motion: gyro and accelerometer with their timestamp go to the PlayStation in the controller frame", () =>
        {
            var motion = new PadMotion(true, 0.5f, -1.25f, 2f, 0.1f, -0.98f, 0.05f, 123_456_789_012);
            var e = new PadExtras(0, 0.5f, -1.25f, true, PadKind.PlayStation, Motion: motion, DualSense: true);
            var s = PsInputMap.From(new GamepadState(0, GamepadButtons.A, 0, 0, 0, 0, 0, 0), e);
            Eq(new PsMotion(true, 0.5f, -1.25f, 2f, 0.1f, -0.98f, 0.05f, 123_456_789_012), s.Motion);
            var b = PsHelperProtocol.Pad(s);
            Eq(PsHelperProtocol.PadWithTimestampSize, b.Length); Eq(62, b.Length);
            Eq((byte)3, b[26], "motion and its timestamp");
            Eq(-1.25f, BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(34)), "gyro y");
            Eq(-0.98f, BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(46)), "accel y");
            Eq(123_456_789_012ul, BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(54)));
            Eq(s, PsHelperProtocol.ParsePad(b), "round trip");
            var noTs = PsHelperProtocol.Pad(s with { Motion = s.Motion with { TimestampUs = 0 } });
            Eq(PsHelperProtocol.PadWithMotionSize, noTs.Length); Eq((byte)1, noTs[26]);
            Eq(PsHelperProtocol.PadSize, PsHelperProtocol.Pad(PsInputMap.From(new GamepadState(0, 0, 0, 0, 0, 0, 0, 0), default)).Length, "no motion: 30 bytes");
            // Motion from any controller that has it (a Switch Pro on a PlayStation).
            var sw = PsInputMap.From(new GamepadState(0, 0, 0, 0, 0, 0, 0, 0), new PadExtras(0, 0, 0, true, PadKind.Switch, Motion: motion));
            True(sw.Motion.Has, "other controllers' motion too");
            Eq(1f, new PadMotion(true, 0, 0, 0, 0, 0, PadMotion.StandardGravity / PadMotion.StandardGravity).AccelZ);
        }),
        ("DualSense touchpad as a mouse: a finger moves, click is left, two-finger click is right, two fingers scroll", () =>
        {
            var tm = new TouchpadMouse { Speed = 1000, ScrollSpeed = 1200 };
            static PadExtras E(PadFinger a = default, PadFinger b = default, bool click = false) =>
                new(0, 0, 0, false, PadKind.PlayStation, TouchpadClick: click, Finger0: a, Finger1: b);
            Eq(new TouchpadMouse.Output(0, 0, 0, false, false), tm.Update(E(new(true, 0.5f, 0.5f))), "a finger landing doesn't move");
            var o = tm.Update(E(new(true, 0.6f, 0.4f)));
            Eq(100, o.Dx); Eq((int)Math.Truncate(-0.1 * 1000 * TouchpadMouse.Aspect), o.Dy);
            True(o.Dy < 0, "up is up");
            for (int i = 0; i < 10; i++) o = tm.Update(E(new(true, 0.6f + (i + 1) * 0.0001f, 0.4f)));
            Eq(new TouchpadMouse.Output(0, 0, 0, false, false), o with { Dx = 0 });
            True(tm.Update(E(new(true, 0.6015f, 0.4f))).Dx >= 0, "small moves add up, not lost");
            o = tm.Update(E(new(true, 0.6f, 0.4f), click: true));
            True(o.Left && !o.Right, "one-finger click: left");
            True(tm.Update(E(new(true, 0.6f, 0.4f), click: true)).Left, "held");
            True(!tm.Update(E(new(true, 0.6f, 0.4f))).Left, "released");
            Eq(0, tm.Update(E(new(true, 0.6f, 0.4f), new(true, 0.2f, 0.9f))).Dx, "a second finger: no jump");
            o = tm.Update(E(new(true, 0.6f, 0.5f), new(true, 0.2f, 1.0f)));
            Eq(0, o.Dx); Eq(120, o.Wheel, "two fingers down a tenth: one notch (the page follows the fingers)");
            o = tm.Update(E(new(true, 0.6f, 0.5f), new(true, 0.2f, 1.0f), click: true));
            True(o.Right && !o.Left, "two-finger click: right");
            Eq(0, tm.Update(E(new(true, 0.6f, 0.2f), new(true, 0.2f, 0.7f), click: true)).Wheel, "no scrolling mid-click");
            o = tm.Update(E(new(true, 0.6f, 0.2f)));
            True(!o.Right && o.Dx == 0 && o.Dy == 0, "click up, one finger left: no jump");
            Eq(new TouchpadMouse.Output(0, 0, 0, false, false), tm.Update(E()));
            True(tm.Update(E(click: true)).Left, "a click with no finger reported: left");
            Eq(GamepadButtons.A, TouchpadMouse.WithoutClick(GamepadButtons.A | GamepadButtons.View, E(click: true)), "the click isn't View");
            Eq(GamepadButtons.View, TouchpadMouse.WithoutClick(GamepadButtons.View, new PadExtras(0, 0, 0, false, PadKind.PlayStation, CreateButton: true, TouchpadClick: true)), "Create still is");
        }),
        ("DualSense haptics: USB plays them on the controller's sound card, Bluetooth (or no DualSense) makes rumble", () =>
        {
            const string usb = "DualSense Wireless Controller";
            Eq(usb, DualSenseHaptics.FindDevice(["MacBook Pro Speakers", usb]));
            Eq("Speakers (Wireless Controller)", DualSenseHaptics.FindDevice(["Speakers (Realtek)", "Speakers (Wireless Controller)"]), "Windows' name");
            Eq(null, DualSenseHaptics.FindDevice(["MacBook Pro Speakers"]));
            Eq(HapticsRoute.Actuators, DualSenseHaptics.Route(true, true, usb), "USB");
            Eq(HapticsRoute.Rumble, DualSenseHaptics.Route(true, true, null), "Bluetooth: no sound card");
            Eq(HapticsRoute.Rumble, DualSenseHaptics.Route(false, true, usb), "HD haptics off");
            Eq(HapticsRoute.Rumble, DualSenseHaptics.Route(true, false, usb), "another controller");
            Eq(HapticsRoute.Rumble, DualSenseHaptics.Route(true, true, usb, PadLink.Bluetooth), "on Bluetooth, next to another DualSense on a cable");
            Eq(HapticsRoute.Actuators, DualSenseHaptics.Route(true, true, usb, PadLink.Usb), "known to be on USB");

            var buzz = PsFakeHelper.DemoHaptics(0);
            var (l, r) = DualSenseHaptics.Strength(buzz);
            True(l > 0.4f && l < 0.6f && Math.Abs(l - r) < 0.01f, $"strength {l} {r}");
            Eq((0f, 0f), DualSenseHaptics.Strength(new byte[120]), "silence is still");
            Eq((0f, 0.0f), DualSenseHaptics.Strength(Pcm((40, 0), (-40, 0))), "a whisper is still");
            var prev = ((short)0, (short)0);
            var up = DualSenseHaptics.Upsample(Pcm((1600, -1600), (1600, -1600)), ref prev);
            Eq(2 * 16 * 4, up.Length, "x16, four channels");
            True(Enumerable.Range(0, 32).All(f => up[f * 4] == 0 && up[f * 4 + 1] == 0), "channels 1-2 silent");
            Eq((short)100, up[2], "ramps from the last packet"); Eq((short)1600, up[15 * 4 + 2]); Eq((short)-1600, up[31 * 4 + 3]);
            Eq(((short)1600, (short)-1600), prev);

            var pads = new RecordingPads();
            pads.Ext[0] = RecordingPads.DualSensePad;
            var sink = new RecordingSink();
            string[] outputs = [usb];
            var hs = new DualSenseSettings();
            var h = new HapticsOutput(pads, () => hs, () => 0, () => 1, () => outputs, _ => sink);
            h.Push(buzz);
            Eq(HapticsRoute.Actuators, h.Route); Eq(1, sink.Packets.Count); Eq(0, pads.Rumbles.Count);
            // Over Bluetooth: rumble, worked out from the haptics, and it stops when they do.
            var bt = new HapticsOutput(pads, () => hs, () => 0, () => 0.5f, () => [], _ => throw new Exception("no sound card to open"));
            bt.Push(buzz);
            Eq(HapticsRoute.Rumble, bt.Route);
            var rr = pads.Rumbles.Last();
            True(rr.Pad == 0 && Math.Abs(rr.Low - l * 0.5f) < 0.01f && rr.Ms == HapticsOutput.RumbleMs, $"rumble {rr}");
            int before = pads.Rumbles.Count;
            bt.Push(PsFakeHelper.DemoHaptics(1));
            Eq(before, pads.Rumbles.Count, "about the same: not resent");
            bt.Push(new byte[120]);
            Eq(0f, pads.Rumbles.Last().Low, "silence stops it");
            bt.ConsoleIntensity = 0;
            bt.Push(buzz);
            Eq(0f, pads.Rumbles.Last().Low, "vibration off on the console: nothing");
            // A Bluetooth DualSense with a second one on a cable: rumble, and the other pad's sound card isn't touched.
            var twoPads = new RecordingPads();
            twoPads.Ext[0] = RecordingPads.DualSensePad with { Link = PadLink.Bluetooth };
            var other = new HapticsOutput(twoPads, () => hs, () => 0, () => 1, () => outputs, _ => throw new Exception("opened the other pad's sound card"));
            other.Push(buzz);
            Eq(HapticsRoute.Rumble, other.Route); Eq(1, twoPads.Rumbles.Count);
            h.Dispose();
            True(sink.Disposed, "the sound card is closed");
        }),
        ("Controller connection: USB or Bluetooth from the HID path, on Windows, Linux and macOS", () =>
        {
            Eq(PadLink.Bluetooth, PadLinkDetect.FromWindowsPath(@"\\?\HID#{00001124-0000-1000-8000-00805f9b34fb}_VID&0002054c_PID&0ce6#9&2a6b2b7a&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"), "Windows Bluetooth");
            Eq(PadLink.Bluetooth, PadLinkDetect.FromWindowsPath(@"\\?\HID#{00001812-0000-1000-8000-00805f9b34fb}&Dev&VID_054c&PID_0ce6#a&1#{4d1e55b2-f16f-11cf-88cb-001111000030}"), "Windows Bluetooth LE");
            Eq(PadLink.Usb, PadLinkDetect.FromWindowsPath(@"\\?\HID#VID_054C&PID_0CE6&MI_03#8&1c6f3e9&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"), "Windows USB");
            Eq(PadLink.Unknown, PadLinkDetect.FromWindowsPath("/dev/hidraw3"));
            Eq(PadLink.Bluetooth, PadLinkDetect.FromLinuxUevent("DRIVER=playstation\nHID_ID=0005:0000054C:00000CE6\nHID_NAME=DualSense Wireless Controller\n"), "Linux Bluetooth");
            Eq(PadLink.Usb, PadLinkDetect.FromLinuxUevent("HID_ID=0003:0000054C:00000CE6\n"), "Linux USB");
            Eq(PadLink.Unknown, PadLinkDetect.FromLinuxUevent("HID_NAME=x\n"));
            Eq((ulong?)4294970384, PadLinkDetect.MacRegistryId("DevSrvsID:4294970384"));
            Eq((ulong?)null, PadLinkDetect.MacRegistryId("IOService:/AppleARMPE/x"));
            Eq(PadLink.Usb, PadLinkDetect.FromTransport("USB")); Eq(PadLink.Bluetooth, PadLinkDetect.FromTransport("Bluetooth"));
            Eq(PadLink.Bluetooth, PadLinkDetect.FromTransport("Bluetooth Low Energy")); Eq(PadLink.Unknown, PadLinkDetect.FromTransport(null));
            Eq(PadLink.Unknown, PadLinkDetect.FromPath(null)); Eq(PadLink.Unknown, PadLinkDetect.FromPath("DevSrvsID:1"), "no such entry: unknown, no crash");
            Eq(PadLink.Unknown, PadLinkDetect.FromPath("/dev/hidraw999"));
        }),
        ("DualSense microphone: Remote Play's 40-byte Opus packets, and a DualSense's own mic picked when none is chosen", () =>
        {
            var enc = new PsMicEncoder();
            var pcm = new short[960];
            long n = 0;
            VoiceEncoder.Tone(pcm, ref n, 440, 0.4);
            var packets = enc.Encode(pcm);
            Eq(2, packets.Count, "20 ms: two 10 ms packets");
            True(packets.All(p => p.Length == PsMicEncoder.PacketBytes), "always exactly 40 bytes: " + string.Join(",", packets.Select(p => p.Length)));
            Eq(0, enc.Encode(new short[300]).Count, "not a whole packet yet");
            Eq(1, enc.Encode(new short[300]).Count, "the rest makes one");
            Eq(1, enc.Encode(new short[480]).Count, "silence is still 40 bytes");
            Eq(40, enc.Encode(new short[480])[0].Length);
            string[] devices = ["MacBook Pro Microphone", "DualSense Wireless Controller"];
            Eq("DualSense Wireless Controller", Microphone.Pick("", true, devices));
            Eq("MacBook Pro Microphone", Microphone.Pick("MacBook Pro Microphone", true, devices), "the chosen one wins");
            Eq("", Microphone.Pick("", false, devices), "not asked to prefer it: the default");
            Eq("DualSense Wireless Controller", Microphone.Pick("Gone Mic", true, devices), "the chosen one is gone");
        }),
        ("PlayStation protocol 2: haptics and microphone frames, trigger effects and intensity messages", () =>
        {
            Eq(2, PsHelperProtocol.Version);
            var h = new PsHapticsPacket(12345, 7, PsFakeHelper.DemoHaptics(2));
            var hb = PsHelperProtocol.HapticsPayload(h);
            Eq(12 + 120, hb.Length);
            var back = PsHelperProtocol.ParseHaptics(hb)!;
            Eq(12345ul, back.TimeUs); Eq(7u, back.Seq); True(back.Pcm.SequenceEqual(h.Pcm), "PCM unchanged");
            Eq(null, PsHelperProtocol.ParseHaptics(new byte[11]));
            var frame = PsHelperProtocol.Frame(PsHelperProtocol.Haptics, hb);
            Eq((byte)0x04, frame[4]);
            var mic = PsHelperProtocol.MicPayload(9, new byte[40]);
            Eq(44, mic.Length); Eq(9u, BinaryPrimitives.ReadUInt32LittleEndian(mic));
            Eq(9u, PsHelperProtocol.ParseMic(mic)!.Value.Seq); Eq(40, PsHelperProtocol.ParseMic(mic)!.Value.Opus.Length);
            Eq((byte)0x11, PsHelperProtocol.Mic);
            var te = JsonNode.Parse("""{"type":"trigger_effects","type_left":33,"type_right":38,"left":[248,3,0,72,146,36,0,0,0,0],"right":[255,3,255,255,255,63,0,0,40,0]}""")!.AsObject();
            Eq(DualSenseTriggers.Feedback(3, 5), PsStream.Trigger(te, "type_left", "left"));
            Eq(DualSenseTriggers.Vibration(0, 8, 40), PsStream.Trigger(te, "type_right", "right"));
            True(PsStream.Trigger(JsonNode.Parse("""{"type_left":0}""")!.AsObject(), "type_left", "left").IsOff, "missing: off");
        }),
        ("PlayStation: a stream asks for haptics; trigger effects, colour, player, haptics and intensity arrive; the mic goes only to a helper that knows it", () =>
        {
            var reg = PsRegistration.RegisterAsync(new PsFoundConsole(IPAddress.Loopback, PsConsoleKind.PS5, PsPower.On, "FAKE", "Fake PS5", 997, "", "", null, null),
                "AQIDBAUGBwg=", PsFakeHelper.Pin, helper: PsFakeHelper.Connect).GetAwaiter().GetResult();
            PsFakeHelper? fake = null;
            using var s = new PsStream();
            TriggerEffect? left = null; (byte, byte, byte)? led = null; int player = -1, haptics = 0;
            s.TriggerEffects += (l, _) => left = l;
            s.Led += (r, g, b) => led = (r, g, b);
            s.PlayerIndex += i => player = i;
            s.Haptics += pcm => { if (pcm.Length == 120) Interlocked.Increment(ref haptics); };
            s.ConnectAsync(IPAddress.Loopback, reg, new PsStreamOptions { Haptics = true }, () => PsFakeHelper.Connect(out fake)).GetAwaiter().GetResult();
            Eq(2, s.Protocol);
            s.SendInput(PsInputMap.From(new GamepadState(0, GamepadButtons.Y, 0, 0, 0, 0, 0, 0)));
            True(Until(() => haptics == PsFakeHelper.DemoHapticsPackets && left is not null && led is not null && player == 1), $"events: haptics {haptics}, player {player}");
            Eq(DualSenseTriggers.Feedback(3, 5), left!.Value); Eq(((byte)255, (byte)0, (byte)64), led!.Value);
            s.SendMic(new byte[40]);
            Thread.Sleep(100);
            Eq(0, fake!.MicPackets, "muted: the helper drops them");
            s.SetMic(true);
            True(Until(() => fake.MicOn), "mic on");
            var enc = new PsMicEncoder();
            foreach (var p in enc.Encode(new short[960])) s.SendMic(p);
            True(Until(() => fake.MicPackets == 2), $"two packets, got {fake.MicPackets}");
            s.SetMic(false);
            True(Until(() => !fake.MicOn), "mic off");
        }),
        ("PlayStation: a headless stream with a pretend DualSense: motion, triggers, lightbar, player lights, haptics, mute button and mic light", () =>
        {
            var reg = PsRegistration.RegisterAsync(new PsFoundConsole(IPAddress.Loopback, PsConsoleKind.PS5, PsPower.On, "FAKE", "Fake PS5", 997, "", "", null, null),
                "AQIDBAUGBwg=", PsFakeHelper.Pin, helper: PsFakeHelper.Connect).GetAwaiter().GetResult();
            var pads = new RecordingPads();
            pads.On[0] = true;
            var motion = new PadMotion(true, 0.1f, 0.2f, 0.3f, 0, -1, 0, 1000);
            pads.Ext[0] = RecordingPads.DualSensePad with { Motion = motion };
            var sink = new RecordingSink();
            PsFakeHelper? fake = null;
            var session = new PlayStationSession();
            var log = new ConcurrentQueue<string>();
            session.Log += log.Enqueue;
            int code = -1;
            var t = new Thread(() => code = session.Run(new PlayStationOptions
            {
                Console = reg, Address = IPAddress.Loopback, Headless = true, Wake = false,
                Helper = () => PsFakeHelper.Connect(out fake), Backend = () => pads,
                SoundOutputs = () => ["DualSense Wireless Controller"], HapticsSink = _ => sink,
            })) { IsBackground = true };
            t.Start();
            True(Until(() => session.Stage == PlayerStage.Streaming), "streaming: " + session.Stage);
            True(pads.Motion, "motion enabled on the controller");
            True(Until(() => fake!.MotionPads > 0), "motion reached the console");
            True(fake!.Pads.Any(p => p.Motion == new PsMotion(true, 0.1f, 0.2f, 0.3f, 0, -1, 0, 1000)), "as the sensors read it");
            True(Until(() => pads.Lightbars.Any(l => l == (0, 0x3D, 0xDC, 0x97))), "Vexel green until the game says");
            True(Until(() => pads.Effects.Any(e => e.Effect[1] == DualSenseReport.Flag1MicLed && e.Effect[8] == 1)), "mute light: the mic starts muted");
            // A PS5 game's effects (the pretend console sends them when Triangle goes down).
            pads.Buttons[0] = GamepadButtons.Y;
            True(Until(() => pads.Triggers(0).Any(e => e[21] == 0x21 && e[10] == 0x26)), "adaptive triggers on the DualSense");
            var trig = pads.Triggers(0).Last(e => e[21] == 0x21);
            Eq(Hex(PsFakeHelper.DemoLeft), Hex(trig.AsSpan(22, 10))); Eq(Hex(PsFakeHelper.DemoRight), Hex(trig.AsSpan(11, 10)));
            True(Until(() => pads.Lightbars.Any(l => l == (0, 255, 0, 64))), "the game's lightbar colour");
            True(Until(() => pads.Effects.Any(e => e.Effect[1] == DualSenseReport.Flag1PlayerLeds && e.Effect[43] == 0x0A)), "player 2's lights");
            True(Until(() => sink.Packets.Count == PsFakeHelper.DemoHapticsPackets), $"haptics to the actuators: {sink.Packets.Count}");
            True(log.Any(l => l.Contains("actuators")), "logged the haptics route");
            // The mute button: the mic goes on, its light goes out.
            pads.Buttons[0] = 0;
            pads.Ext[0] = pads.Ext[0] with { MuteButton = true };
            True(Until(() => fake.MicOn), "mute button: the console's microphone on");
            True(Until(() => pads.Effects.Last(e => e.Effect[1] == DualSenseReport.Flag1MicLed).Effect[8] == 0), "mute light off");
            pads.Ext[0] = pads.Ext[0] with { MuteButton = false };
            Thread.Sleep(50);
            pads.Ext[0] = pads.Ext[0] with { MuteButton = true };
            True(Until(() => !fake.MicOn), "pressed again: off");
            session.Stop();
            True(t.Join(10_000), "the session ends");
            Eq(0, code);
            Eq((byte)0x05, pads.Triggers(0).Last()[21], "triggers slack after the stream");
            Eq((0, (byte)0x3D, (byte)0xDC, (byte)0x97), pads.Lightbars.Last(), "lightbar back to Vexel green");
            True(sink.Disposed, "haptics sound card closed");
        }),
        ("PlayStation: vexel-ps --fake does the DualSense part of protocol 2 (motion, effects, haptics, microphone)", () =>
        {
            var exe = PsHelperLocator.Find();
            if (exe is null) { Console.WriteLine("    (vexel-ps isn't built here: run scripts/build-ps-helper.sh to test it too)"); return; }
            Func<PsHelperClient> helper = () => PsHelperClient.Start(fake: true, path: exe);
            var reg = PsRegistration.RegisterAsync(new PsFoundConsole(IPAddress.Loopback, PsConsoleKind.PS5, PsPower.On, "FAKE", "Fake PS5", 997, "", "", null, null),
                "AQIDBAUGBwg=", PsFakeHelper.Pin, helper: helper).GetAwaiter().GetResult();
            JsonObject? report = null;
            var s = new PsStream();
            TriggerEffect? left = null, right = null; int player = -1, haptics = 0; (byte, byte, byte)? led = null;
            s.TriggerEffects += (l, r) => { left = l; right = r; };
            s.Led += (r, g, b) => led = (r, g, b);
            s.PlayerIndex += i => player = i;
            s.Haptics += pcm => { if (pcm.SequenceEqual(PsFakeHelper.DemoHaptics(haptics))) Interlocked.Increment(ref haptics); };
            s.ConnectAsync(IPAddress.Loopback, reg, new PsStreamOptions { Haptics = true }, () =>
            {
                var c = helper();
                c.Message += m => { if (PsHelperClient.TypeOf(m) == "fake_report") report = m; };
                return c;
            }).GetAwaiter().GetResult();
            Eq(2, s.Protocol);
            var motion = new PadExtras(0, 0, 0, true, PadKind.PlayStation, Motion: new PadMotion(true, 1, 2, 3, 0, 0, 1, 5000), DualSense: true);
            s.SendInput(PsInputMap.From(new GamepadState(0, GamepadButtons.Y, 0, 0, 0, 0, 0, 0), motion));
            True(Until(() => haptics == PsFakeHelper.DemoHapticsPackets && left is not null && led is not null && player == 1), $"haptics {haptics} (the same samples as Vexel's pretend helper), player {player}");
            Eq(DualSenseTriggers.Feedback(3, 5), left!.Value); Eq(DualSenseTriggers.Vibration(0, 8, 40), right!.Value);
            Eq(((byte)255, (byte)0, (byte)64), led!.Value);
            s.SetMic(true);
            Thread.Sleep(50);
            foreach (var p in new PsMicEncoder().Encode(new short[960 * 3])) s.SendMic(p);
            s.SendMic(new byte[3]); // not a Remote Play packet: dropped
            Thread.Sleep(100);
            s.Dispose();
            True(Until(() => report is not null), "fake_report");
            Eq(1, (int?)report!["motion_pads"]); Eq(6, (int?)report["mic_packets"]); Eq(true, (bool?)report["mic_on"]);
        }),
        ("Controllers (Windows): DualSense effects and lightbars go to the backend that has the pad; motion reaches both", () =>
        {
            var x = new RecordingPads(); var o = new RecordingPads();
            using var m = new MixedBackend(x, o);
            var st = new GamepadState[4]; var c = new bool[4];
            x.On[0] = true; x.Ext[0] = new PadExtras(0, 0, 0, false, PadKind.Xbox);
            o.On[0] = true; o.Ext[0] = RecordingPads.DualSensePad;
            m.Poll(st, c);
            True(m.Extras(1).DualSense, "the DualSense is slot 1");
            True(m.SendDualSenseEffect(1, DualSenseReport.MicLed(true)), "slot 1: sent");
            Eq(0, o.Effects.Single().Pad, "as the SDL backend's pad 0");
            True(!m.SendDualSenseEffect(0, DualSenseReport.MicLed(true)), "slot 0 is an Xbox pad");
            Eq(0, x.Effects.Count);
            True(m.SetLightbar(1, 1, 2, 3) && o.Lightbars.Single() == (0, 1, 2, 3), "lightbar routed");
            True(!m.SetLightbar(0, 1, 2, 3) && x.Lightbars.Count == 0, "no lightbar on an Xbox pad");
            True(!m.SendDualSenseEffect(7, DualSenseReport.MicLed(true)), "out of range");
            m.EnableMotion(true);
            True(x.Motion && o.Motion, "motion on both");
            // A DualSense effects coordinator over the mixed set reaches the right one.
            var fx = new DualSenseFx(m, () => new DualSenseSettings { TriggerRumble = true });
            True(fx.ImpulseTriggers(1, 1, 0) && o.Triggers(0).Any(), "Xbox trigger rumble on the DualSense's triggers");
            True(!fx.ImpulseTriggers(0, 1, 0), "the Xbox pad keeps its motors");
        }),
        ("Controllers: the DualSense mute button is reported by the pump, not sent to the game", () =>
        {
            var pads = new RecordingPads();
            pads.On[0] = true; pads.Ext[0] = RecordingPads.DualSensePad;
            var sent = new List<GamepadState[]>();
            var mute = new List<bool>();
            var pump = new InputPump(pads, new InputOptions(), f => sent.Add(f)) { MuteButtonChanged = mute.Add };
            pump.Step(0);
            pads.Ext[0] = pads.Ext[0] with { MuteButton = true };
            pump.Step(1); pump.Step(2);
            pads.Ext[0] = pads.Ext[0] with { MuteButton = false };
            pump.Step(3);
            Eq("True,False", string.Join(",", mute));
            True(sent.All(f => f.All(s => s.Buttons == GamepadButtons.None)), "nothing pressed for the game");
        }),
        ("Stream menu: button hints use PlayStation names on a PlayStation controller", () =>
        {
            Eq("✕", StreamOverlay.ButtonName("A", PadKind.PlayStation));
            Eq("○", StreamOverlay.ButtonName("B", PadKind.PlayStation));
            Eq("□", StreamOverlay.ButtonName("X", PadKind.PlayStation));
            Eq("△", StreamOverlay.ButtonName("Y", PadKind.PlayStation));
            Eq("L1", StreamOverlay.ButtonName("LB", PadKind.PlayStation)); Eq("R1", StreamOverlay.ButtonName("RB", PadKind.PlayStation));
            Eq("Options", StreamOverlay.ButtonName("Menu", PadKind.PlayStation)); Eq("Create", StreamOverlay.ButtonName("View", PadKind.PlayStation));
            Eq("A", StreamOverlay.ButtonName("A", PadKind.Xbox)); Eq("L", StreamOverlay.ButtonName("LB", PadKind.Switch), "a Switch's own names");
            Eq("ZR", StreamOverlay.ButtonName("RT", PadKind.Switch)); Eq("+", StreamOverlay.ButtonName("Menu", PadKind.Switch));
            Eq("A", StreamOverlay.ButtonName("A", PadKind.Switch), "SDL reports a Switch's A by its label");
            var pads = new RecordingPads();
            pads.Ext[1] = RecordingPads.DualSensePad;
            var ov = new StreamOverlay("Test", new AppSettings(), false);
            ov.OnPad([new GamepadState(1, 0, 0, 0, 0, 0, 0, 0)], pads);
            Eq(PadKind.PlayStation, ov.ControllerKind);
        }),
        ("Settings: DualSense choices save and load; files without them get the defaults", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "xstream-ds-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var f = Path.Combine(dir, "settings.json");
                new AppSettings { DualSense = new DualSenseSettings { AdaptiveTriggers = false, TriggerResistance = true, Lightbar = DualSenseLightbar.Off, TouchpadMouse = false } }.Save(f);
                var back = AppSettings.Load(f).DualSense;
                True(!back.AdaptiveTriggers && back.TriggerResistance && back.Lightbar == DualSenseLightbar.Off && !back.TouchpadMouse && back.Haptics && back.Microphone, back.ToString());
                True(File.ReadAllText(f).Contains("\"Lightbar\": \"Off\""), "the lightbar by name");
                File.WriteAllText(f, "{ \"Volume\": 50 }");
                Eq(new DualSenseSettings(), AppSettings.Load(f).DualSense);
            }
            finally { Directory.Delete(dir, true); }
        }),
    ];
}
