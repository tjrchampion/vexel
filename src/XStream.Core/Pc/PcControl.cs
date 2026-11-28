using System.Buffers.Binary;
using System.Security.Cryptography;
using XStream.Core.Xbox;

namespace XStream.Core.Pc;

/// <summary>
/// Control-stream messages (over ENet): u16 type | u16 payload length | payload, little-endian. With encryption
/// (current Sunshine, negotiated in RTSP), each message travels inside an envelope:
/// u16 0x0001 | u16 length (seq + tag + ciphertext) | u32 sequence | 16-byte GCM tag | AES-128-GCM ciphertext of
/// the plain message, keyed with the launch key (rikey). The 12-byte nonce is the sequence number (little-endian) in
/// bytes 0-3, zeros, and two direction bytes at 10-11 ('C','C' from the client, 'H','C' from the host), so the two
/// directions never share a nonce.
/// </summary>
public static class PcControl
{
    public const ushort Encrypted = 0x0001, Termination = 0x0100, TerminationExtended = 0x0109, PeriodicPing = 0x0200,
        LossStats = 0x0201, FrameStats = 0x0204, InputData = 0x0206, Rumble = 0x010B, HdrMode = 0x010E,
        InvalidateRefFrames = 0x0301, IdrRequest = 0x0302, StartA = 0x0305, StartB = 0x0307,
        RumbleTriggers = 0x5500, MotionEvent = 0x5501, RgbLed = 0x5502;

    /// <summary>ENet channels the client uses (Sunshine reads every channel; one channel keeps everything in order).</summary>
    public const byte ChannelGeneric = 0;
    public const int ChannelCount = 0x20;

    public static byte[] Plain(ushort type, ReadOnlySpan<byte> payload)
    {
        var m = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(m, type);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(2), (ushort)payload.Length);
        payload.CopyTo(m.AsSpan(4));
        return m;
    }

    public static (ushort Type, byte[] Payload)? ParsePlain(ReadOnlySpan<byte> m)
    {
        if (m.Length < 4) return null;
        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(m);
        int len = BinaryPrimitives.ReadUInt16LittleEndian(m[2..]);
        if (4 + len > m.Length) len = m.Length - 4; // some hosts' length covers less: take what's there
        return (type, m.Slice(4, len).ToArray());
    }

    public static byte[] Nonce(uint seq, bool fromClient)
    {
        var iv = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(iv, seq);
        iv[10] = fromClient ? (byte)'C' : (byte)'H';
        iv[11] = (byte)'C';
        return iv;
    }

    public static byte[] Seal(AesGcm aes, uint seq, bool fromClient, ReadOnlySpan<byte> plain)
    {
        var m = new byte[8 + 16 + plain.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(m, Encrypted);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(2), (ushort)(4 + 16 + plain.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(4), seq);
        aes.Encrypt(Nonce(seq, fromClient), plain, m.AsSpan(24), m.AsSpan(8, 16));
        return m;
    }

    /// <summary>The plain message inside an envelope, or null if it doesn't authenticate.</summary>
    public static byte[]? Open(AesGcm aes, ReadOnlySpan<byte> m, bool fromClient)
    {
        if (m.Length < 24 || BinaryPrimitives.ReadUInt16LittleEndian(m) != Encrypted) return null;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(m[4..]);
        var plain = new byte[m.Length - 24];
        try { aes.Decrypt(Nonce(seq, fromClient), m[24..], m.Slice(8, 16), plain); }
        catch (CryptographicException) { return null; }
        return plain;
    }

    /// <summary>Rumble (0x010B): 4 unused bytes, then controller, low-frequency and high-frequency motor (u16 LE each).</summary>
    public static (int Pad, ushort Low, ushort High)? ParseRumble(ReadOnlySpan<byte> p) =>
        p.Length < 10 ? null : (BinaryPrimitives.ReadUInt16LittleEndian(p[4..]), BinaryPrimitives.ReadUInt16LittleEndian(p[6..]), BinaryPrimitives.ReadUInt16LittleEndian(p[8..]));

    public static byte[] RumblePayload(int pad, ushort low, ushort high)
    {
        var p = new byte[10];
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), (ushort)pad);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(6), low);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(8), high);
        return p;
    }

    /// <summary>Trigger rumble (0x5500): controller, left, right (u16 LE).</summary>
    public static (int Pad, ushort Left, ushort Right)? ParseTriggerRumble(ReadOnlySpan<byte> p) =>
        p.Length < 6 ? null : (BinaryPrimitives.ReadUInt16LittleEndian(p), BinaryPrimitives.ReadUInt16LittleEndian(p[2..]), BinaryPrimitives.ReadUInt16LittleEndian(p[4..]));

    /// <summary>Why the host ended the stream (termination payload: u32 code, big-endian on current hosts).</summary>
    public static string TerminationReason(ReadOnlySpan<byte> p)
    {
        if (p.Length < 4) return "The PC ended the stream";
        uint code = BinaryPrimitives.ReadUInt32BigEndian(p);
        return code switch
        {
            0x80030023 or 0 => "The app on the PC was closed",
            0x800E9302 => "The PC stopped sending video (its encoder failed)",
            0x800E9403 => "The PC couldn't keep the stream going (network trouble)",
            _ => $"The PC ended the stream (code 0x{code:X8})",
        };
    }
}

/// <summary>
/// Input packets carried in INPUT_DATA control messages: u32 length of the rest (big-endian) | u32 type
/// (little-endian) | fields. Keyboard keys are Windows virtual-key codes (0x8000 | vk); mouse deltas and the wheel are
/// big-endian; controller fields are little-endian.
/// </summary>
public static class PcInput
{
    public const uint KeyDown = 0x03, KeyUp = 0x04, MouseMoveAbs = 0x05, MouseMoveRel = 0x07, MouseButtonDown = 0x08,
        MouseButtonUp = 0x09, Scroll = 0x0A, MultiController = 0x0C, Haptics = 0x0D, Utf8Text = 0x17,
        HScroll = 0x55000001, ControllerArrival = 0x55000004;

    public const byte ButtonLeft = 1, ButtonMiddle = 2, ButtonRight = 3, ButtonX1 = 4, ButtonX2 = 5;
    public const byte ModShift = 0x01, ModCtrl = 0x02, ModAlt = 0x04, ModMeta = 0x08;

    // GameStream controller button bits.
    public const int Up = 0x0001, Down = 0x0002, Left = 0x0004, Right = 0x0008, Start = 0x0010, Back = 0x0020,
        LeftStick = 0x0040, RightStick = 0x0080, LeftBumper = 0x0100, RightBumper = 0x0200, Home = 0x0400,
        A = 0x1000, B = 0x2000, X = 0x4000, Y = 0x8000, Paddle1 = 0x010000, Paddle2 = 0x020000, Paddle3 = 0x040000,
        Paddle4 = 0x080000, Touchpad = 0x100000, Misc = 0x200000;

    private static byte[] Packet(uint type, int bodySize)
    {
        var p = new byte[8 + bodySize];
        BinaryPrimitives.WriteUInt32BigEndian(p, (uint)(p.Length - 4));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), type);
        return p;
    }

    public static (uint Type, byte[] Body)? Parse(ReadOnlySpan<byte> p)
    {
        if (p.Length < 8) return null;
        int len = (int)BinaryPrimitives.ReadUInt32BigEndian(p);
        if (len + 4 > p.Length || len < 4) return null;
        return (BinaryPrimitives.ReadUInt32LittleEndian(p[4..]), p[8..(4 + len)].ToArray());
    }

    public static int Buttons(GamepadButtons b)
    {
        int f = 0;
        if (b.HasFlag(GamepadButtons.DPadUp)) f |= Up;
        if (b.HasFlag(GamepadButtons.DPadDown)) f |= Down;
        if (b.HasFlag(GamepadButtons.DPadLeft)) f |= Left;
        if (b.HasFlag(GamepadButtons.DPadRight)) f |= Right;
        if (b.HasFlag(GamepadButtons.Menu)) f |= Start;
        if (b.HasFlag(GamepadButtons.View)) f |= Back;
        if (b.HasFlag(GamepadButtons.LeftThumb)) f |= LeftStick;
        if (b.HasFlag(GamepadButtons.RightThumb)) f |= RightStick;
        if (b.HasFlag(GamepadButtons.LeftShoulder)) f |= LeftBumper;
        if (b.HasFlag(GamepadButtons.RightShoulder)) f |= RightBumper;
        if (b.HasFlag(GamepadButtons.Nexus)) f |= Home;
        if (b.HasFlag(GamepadButtons.A)) f |= A;
        if (b.HasFlag(GamepadButtons.B)) f |= B;
        if (b.HasFlag(GamepadButtons.X)) f |= X;
        if (b.HasFlag(GamepadButtons.Y)) f |= Y;
        return f;
    }

    private static short Axis(float v) => (short)Math.Clamp(MathF.Round(v * 32767f), -32768, 32767);

    /// <summary>
    /// One controller's full state: u16 0x1A | controller | active mask | u16 0x14 | buttons (low 16) | left trigger |
    /// right trigger | left stick X, Y | right stick X, Y | u16 0x9C | buttons (high 16) | u16 0x55. Sticks are
    /// -32768..32767 with Y up positive; triggers 0..255.
    /// </summary>
    public static byte[] Controller(in GamepadState s, int activeMask)
    {
        var p = Packet(MultiController, 26);
        var b = p.AsSpan(8);
        int flags = Buttons(s.Buttons);
        BinaryPrimitives.WriteInt16LittleEndian(b, 0x1A);
        BinaryPrimitives.WriteInt16LittleEndian(b[2..], s.Index);
        BinaryPrimitives.WriteInt16LittleEndian(b[4..], (short)activeMask);
        BinaryPrimitives.WriteInt16LittleEndian(b[6..], 0x14);
        BinaryPrimitives.WriteUInt16LittleEndian(b[8..], (ushort)(flags & 0xFFFF));
        b[10] = (byte)Math.Clamp(MathF.Round(s.LeftTrigger * 255f), 0, 255);
        b[11] = (byte)Math.Clamp(MathF.Round(s.RightTrigger * 255f), 0, 255);
        BinaryPrimitives.WriteInt16LittleEndian(b[12..], Axis(s.LeftX));
        BinaryPrimitives.WriteInt16LittleEndian(b[14..], Axis(s.LeftY));
        BinaryPrimitives.WriteInt16LittleEndian(b[16..], Axis(s.RightX));
        BinaryPrimitives.WriteInt16LittleEndian(b[18..], Axis(s.RightY));
        BinaryPrimitives.WriteInt16LittleEndian(b[20..], 0x9C);
        BinaryPrimitives.WriteUInt16LittleEndian(b[22..], (ushort)(flags >> 16));
        BinaryPrimitives.WriteInt16LittleEndian(b[24..], 0x55);
        return p;
    }

    /// <summary>The controller fields of a controller packet (the fake host and tests read them back).</summary>
    public static (int Index, int Mask, int Buttons, byte LT, byte RT, short LX, short LY, short RX, short RY)? ParseController(byte[] body)
    {
        if (body.Length < 26) return null;
        var b = body.AsSpan();
        int flags = BinaryPrimitives.ReadUInt16LittleEndian(b[8..]) | (BinaryPrimitives.ReadUInt16LittleEndian(b[22..]) << 16);
        return (BinaryPrimitives.ReadInt16LittleEndian(b[2..]), BinaryPrimitives.ReadInt16LittleEndian(b[4..]), flags, b[10], b[11],
            BinaryPrimitives.ReadInt16LittleEndian(b[12..]), BinaryPrimitives.ReadInt16LittleEndian(b[14..]),
            BinaryPrimitives.ReadInt16LittleEndian(b[16..]), BinaryPrimitives.ReadInt16LittleEndian(b[18..]));
    }

    /// <summary>
    /// A controller plugged in: controller number | type (1: Xbox) | capabilities (u16: 0x01 analogue triggers,
    /// 0x02 rumble, 0x04 trigger rumble) | supported buttons (u32).
    /// </summary>
    public static byte[] Arrival(int index, bool triggerRumble)
    {
        var p = Packet(ControllerArrival, 8);
        p[8] = (byte)index;
        p[9] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(10), (ushort)(0x01 | 0x02 | (triggerRumble ? 0x04 : 0)));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(12), 0xF7FF); // every Xbox button (0x0800 isn't one)
        return p;
    }

    /// <summary>A key: flags | key code (u16 LE, 0x8000 | Windows virtual key) | modifiers | u16 zero.</summary>
    public static byte[] Key(byte vk, bool down, byte modifiers)
    {
        var p = Packet(down ? KeyDown : KeyUp, 6);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(9), (ushort)(0x8000 | vk));
        p[11] = modifiers;
        return p;
    }

    public static byte[] MouseMove(int dx, int dy)
    {
        var p = Packet(MouseMoveRel, 4);
        BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(8), (short)Math.Clamp(dx, short.MinValue, short.MaxValue));
        BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(10), (short)Math.Clamp(dy, short.MinValue, short.MaxValue));
        return p;
    }

    public static byte[] MouseButton(byte button, bool down)
    {
        var p = Packet(down ? MouseButtonDown : MouseButtonUp, 1);
        p[8] = button;
        return p;
    }

    /// <summary>Vertical wheel, 120 per notch (positive: away from the user).</summary>
    public static byte[] Wheel(int amount)
    {
        var p = Packet(Scroll, 6);
        short a = (short)Math.Clamp(amount, short.MinValue, short.MaxValue);
        BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(8), a);
        BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(10), a);
        return p;
    }

    public static byte[] HorizontalWheel(int amount)
    {
        var p = Packet(HScroll, 2);
        BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(8), (short)Math.Clamp(amount, short.MinValue, short.MaxValue));
        return p;
    }
}
