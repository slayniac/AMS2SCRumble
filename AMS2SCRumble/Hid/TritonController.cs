using Microsoft.Win32.SafeHandles;

namespace AMS2SCRumble.Hid;

/// <summary>
/// The 2026 Steam Controller ("Triton" in SDL), wired or through its wireless puck. Haptics are HID
/// *output* reports (layouts from SDL's controller_structs.h, all packed little-endian):
/// <code>
/// 0x80 rumble    : type u8, intensity u16, left{speed u16, gain s8}, right{speed u16, gain s8}
/// 0x81 pulse     : side u8, on_us u16, off_us u16, repeat_count u16
/// 0x83 LFO tone  : side u8, gain_db s8, frequency u16, duration_ms u16, lfo_freq u16, lfo_depth u8
/// </code>
/// The rumble motors have a ~50 ms hardware safety timeout, so they're re-sent every 30 ms while on.
/// Each puck slot is its own HID interface (MI_02..MI_05); input reports tell whether a controller is
/// connected to that slot.
/// </summary>
public sealed unsafe class TritonController : IHapticDevice
{
    public static readonly IReadOnlyDictionary<ushort, string> Products = new Dictionary<ushort, string>
    {
        [0x1302] = "Steam Controller (USB)",
        [0x1303] = "Steam Controller (Bluetooth)",
        [0x1304] = "Steam Controller (puck)",
        [0x1305] = "Steam Controller (puck)",
    };

    private const byte ReportRumble = 0x80, ReportPulse = 0x81, ReportLfoTone = 0x83;
    private const byte InWirelessStatusX = 0x46, InWirelessStatus = 0x79;
    private const byte WirelessDisconnect = 1, WirelessConnect = 2;
    /// <summary>Pad numbering of the pulse report (verified on hardware: 1 = left pad).</summary>
    private const byte HwRight = 0, HwLeft = 1;

    private readonly SafeFileHandle _handle;
    private readonly bool _isDongle;
    private readonly int _slot;
    private readonly byte[] _out;
    private readonly int _inLength;
    private readonly ManualResetEvent _writeEvent = new(false);
    private readonly ManualResetEvent _readEvent = new(false);
    private readonly Thread _reader;
    private volatile bool _running = true;
    private volatile bool _wirelessConnected;
    private long _lastInputTicks;

    private readonly PadLimiter _left = new(), _right = new();
    private readonly MotorLimiter _motors = new();
    private int _failures;

    private TritonController(SafeFileHandle handle, HidInterfaceInfo info)
    {
        _handle = handle;
        _isDongle = info.ProductId is 0x1304 or 0x1305;
        _slot = _isDongle ? info.InterfaceNumber - 1 : 0;
        _out = new byte[info.OutputLength];
        _inLength = info.InputLength;
        _wirelessConnected = !_isDongle;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"Triton input {info.InterfaceNumber}" };
        _reader.Start();
    }

    public string Name => _isDongle ? $"Steam Controller (puck slot {_slot})" : Products[0x1302];

    public bool IsConnected =>
        _wirelessConnected || Environment.TickCount64 - Interlocked.Read(ref _lastInputTicks) < 1500;

    public bool IsDead => _failures > 50;

    public static bool Matches(HidInterfaceInfo i) =>
        Products.ContainsKey(i.ProductId)
        && i.UsagePage == 0xFF00 && i.Usage == 0x01 && i.OutputLength >= 10
        && (i.ProductId is not (0x1304 or 0x1305) || i.InterfaceNumber is >= 2 and <= 5);

    public static TritonController? Open(HidInterfaceInfo i)
    {
        var h = HidNative.Open(i.Path, overlapped: true);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return new TritonController(h, i);
    }

    public void Output(in OutputFrame f, double now, bool swapPads, bool swapMotors)
    {
        DrivePad(_left, f.LeftPad, swapPads ? HwRight : HwLeft, now);
        DrivePad(_right, f.RightPad, swapPads ? HwLeft : HwRight, now);

        float l = Math.Clamp(swapMotors ? f.RightMotor : f.LeftMotor, 0, 1);
        float r = Math.Clamp(swapMotors ? f.LeftMotor : f.RightMotor, 0, 1);
        if (_motors.Decide(l, r, now))
        {
            if (_motors.IsOn) SendRumble(l, r);
            else SendRumbleRaw(0, 0, 0, 0);
        }
    }

    /// <summary>
    /// Verified on hardware: the rumble "speed" sets how fast the rumble beats (low = slow pulsing,
    /// max = smooth), while "gain" (dB) sets its strength. Steps were distinct from 0 to -24 dB and
    /// made no difference from -30 dB down. So a motor runs at full speed and its level maps onto
    /// -24..0 dB (even steps feel even; -24 and -28 dB already felt the same), or stops at zero.
    /// </summary>
    private void SendRumble(float left, float right)
    {
        static (ushort speed, sbyte gain) Map(float v) =>
            v <= 0.01f ? ((ushort)0, (sbyte)0) : (ushort.MaxValue, (sbyte)Math.Round((Math.Clamp(v, 0, 1) - 1f) * MotorRangeDb));
        var (ls, lg) = Map(left);
        var (rs, rg) = Map(right);
        SendRumbleRaw(ls, lg, rs, rg);
    }

    private const float MotorRangeDb = 24f;

    private void DrivePad(PadLimiter limiter, in PadCommand c, byte side, double now)
    {
        var action = limiter.Decide(c, now, out var stopKind);
        if (stopKind is { } kind) Silence(side, kind);
        if (action != PadLimiter.Action.Send) return;

        if (c.Kind == PadStyle.Tone)
        {
            // Strength maps linearly onto -20..0 dB, which feels far more even than linear amplitude.
            sbyte gainDb = (sbyte)Math.Round((Math.Clamp(c.Strength, 0, 1) - 1f) * 20f);
            SendTone(side, gainDb, (ushort)Math.Clamp(c.Freq, 10, 2000), PadLimiter.ToneDurationMs);
        }
        else
        {
            var (on, off, count) = PadLimiter.PulseTrain(c.Freq, c.Strength);
            SendPulse(side, on, off, count);
        }
    }

    private void Silence(byte side, PadStyle kind)
    {
        if (kind == PadStyle.Tone) SendTone(side, -128, 100, 0);
        else SendPulse(side, 1, 1, 1);
    }

    private void SendPulse(byte side, ushort on, ushort off, ushort count)
    {
        var b = Begin(ReportPulse);
        b[1] = side;
        b[2] = (byte)on; b[3] = (byte)(on >> 8);
        b[4] = (byte)off; b[5] = (byte)(off >> 8);
        b[6] = (byte)count; b[7] = (byte)(count >> 8);
        Write();
    }

    /// <param name="side">Pad in pulse numbering (<see cref="HwLeft"/>/<see cref="HwRight"/>).</param>
    private void SendTone(byte side, sbyte gainDb, ushort freq, ushort durationMs)
    {
        var b = Begin(ReportLfoTone);
        // Verified on hardware: the tone report numbers the pads the other way round from the
        // pulse report (pulse side 1 = left pad, tone side 1 = right pad).
        b[1] = (byte)(side == HwLeft ? HwRight : HwLeft);
        b[2] = (byte)gainDb;
        b[3] = (byte)freq; b[4] = (byte)(freq >> 8);
        b[5] = (byte)durationMs; b[6] = (byte)(durationMs >> 8);
        b[7] = 0; b[8] = 0;                               // LFO frequency (off)
        b[9] = 0;                                         // LFO depth
        Write();
    }

    private void SendRumbleRaw(ushort leftSpeed, sbyte leftGainDb, ushort rightSpeed, sbyte rightGainDb)
    {
        var b = Begin(ReportRumble);
        b[1] = 0;                                         // type
        b[2] = 0; b[3] = 0;                               // intensity
        b[4] = (byte)leftSpeed; b[5] = (byte)(leftSpeed >> 8);
        b[6] = (byte)leftGainDb;
        b[7] = (byte)rightSpeed; b[8] = (byte)(rightSpeed >> 8);
        b[9] = (byte)rightGainDb;
        Write();
    }

    private byte[] Begin(byte reportId)
    {
        Array.Clear(_out);
        _out[0] = reportId;
        return _out;
    }

    private void Write()
    {
        if (HidNative.WriteWithTimeout(_handle, _out, _writeEvent, 50)) _failures = 0;
        else _failures++;
    }

    /// <summary>Watches input reports to learn whether a controller is connected to this interface.</summary>
    private void ReadLoop()
    {
        var buffer = new byte[Math.Max(_inLength, 64)];
        fixed (byte* p = buffer)
        {
            var ov = new NativeOverlapped { EventHandle = _readEvent.SafeWaitHandle.DangerousGetHandle() };
            while (_running)
            {
                _readEvent.Reset();
                if (!HidNative.BeginRead(_handle, p, _inLength, &ov)) return;

                while (_running && !_readEvent.WaitOne(250)) { }
                if (!_running)
                {
                    HidNative.Cancel(_handle, &ov);
                    return;
                }
                if (!HidNative.EndRead(_handle, &ov, out int read) || read < 1) continue;

                byte id = buffer[0];
                if (id is InWirelessStatus or InWirelessStatusX && read >= 2)
                {
                    if (buffer[1] == WirelessConnect) _wirelessConnected = true;
                    else if (buffer[1] == WirelessDisconnect)
                    {
                        _wirelessConnected = false;
                        Interlocked.Exchange(ref _lastInputTicks, 0);
                        continue;
                    }
                }
                Interlocked.Exchange(ref _lastInputTicks, Environment.TickCount64);
            }
        }
    }

    public void Dispose()
    {
        try
        {
            if (_motors.IsOn) SendRumble(0, 0);
            DrivePad(_left, default, HwLeft, double.MaxValue);   // stops whatever the pads still play
            DrivePad(_right, default, HwRight, double.MaxValue);
        }
        catch { /* best effort */ }
        _running = false;
        _reader.Join(1000);
        _handle.Dispose();
        _writeEvent.Dispose();
        _readEvent.Dispose();
    }
}
