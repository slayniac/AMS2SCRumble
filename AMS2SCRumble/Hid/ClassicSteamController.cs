using Microsoft.Win32.SafeHandles;

namespace AMS2SCRumble.Hid;

/// <summary>
/// Original (2015) Steam Controller and Steam Deck: trackpad haptic pulses via the 64-byte feature
/// report ID_TRIGGER_HAPTIC_PULSE (0x8F). There are no tones or rumble motors, so tones play as
/// pulses, and rumble plays as low-frequency pulses whenever it's stronger than the pad effect.
/// </summary>
public sealed class ClassicSteamController : IHapticDevice
{
    public static readonly IReadOnlyDictionary<ushort, string> Products = new Dictionary<ushort, string>
    {
        [0x1102] = "Steam Controller 2015 (USB)",
        [0x1142] = "Steam Controller 2015 (wireless dongle)",
        [0x1205] = "Steam Deck",
    };

    private const byte MsgTriggerHapticPulse = 0x8F;
    private const byte HwRight = 0, HwLeft = 1;
    private const float RumbleAsPulseFreq = 35f;

    private readonly SafeFileHandle _handle;
    private readonly byte[] _buffer;
    private readonly PadLimiter _left = new(), _right = new();
    private int _failures;

    private ClassicSteamController(SafeFileHandle handle, string name, int featureLength)
    {
        _handle = handle;
        Name = name;
        _buffer = new byte[featureLength];
    }

    public string Name { get; }
    public bool IsConnected => true;
    public bool IsDead => _failures > 50;

    public static bool Matches(HidInterfaceInfo i, ICollection<ushort> extraPids) =>
        (Products.ContainsKey(i.ProductId) || extraPids.Contains(i.ProductId))
        && i.UsagePage >= 0xFF00 && i.FeatureLength >= 64;

    public static ClassicSteamController? Open(HidInterfaceInfo i)
    {
        var h = HidNative.Open(i.Path, overlapped: false);
        if (h.IsInvalid) { h.Dispose(); return null; }
        string name = Products.TryGetValue(i.ProductId, out var n) ? n : $"Valve device {i.ProductId:X4}";
        return new ClassicSteamController(h, name, i.FeatureLength);
    }

    public void Output(in OutputFrame f, double now, bool swapPads, bool swapMotors)
    {
        float leftMotor = swapMotors ? f.RightMotor : f.LeftMotor;
        float rightMotor = swapMotors ? f.LeftMotor : f.RightMotor;
        Drive(_left, Merge(f.LeftPad, leftMotor), swapPads ? HwRight : HwLeft, now);
        Drive(_right, Merge(f.RightPad, rightMotor), swapPads ? HwLeft : HwRight, now);
    }

    private static PadCommand Merge(PadCommand pad, float motor)
    {
        float padStrength = pad.IsOn ? pad.Strength : 0;
        return motor > padStrength
            ? new PadCommand(PadStyle.Pulses, RumbleAsPulseFreq, motor)
            : pad with { Kind = PadStyle.Pulses };
    }

    private void Drive(PadLimiter limiter, in PadCommand c, byte hwPad, double now)
    {
        switch (limiter.Decide(c, now, out _))
        {
            case PadLimiter.Action.Send:
                var (on, off, count) = PadLimiter.PulseTrain(c.Freq, c.Strength);
                Send(hwPad, on, off, count);
                break;
            case PadLimiter.Action.Stop:
                Send(hwPad, 1, 1, 1); // replaces the running train with a null pulse
                break;
        }
    }

    private void Send(byte pad, ushort on, ushort off, ushort count)
    {
        var b = _buffer;
        Array.Clear(b);
        b[0] = 0; // report ID
        b[1] = MsgTriggerHapticPulse;
        b[2] = 7; // payload length
        b[3] = pad;
        b[4] = (byte)on; b[5] = (byte)(on >> 8);
        b[6] = (byte)off; b[7] = (byte)(off >> 8);
        b[8] = (byte)count; b[9] = (byte)(count >> 8);
        if (HidNative.HidD_SetFeature(_handle, b, b.Length)) _failures = 0;
        else _failures++;
    }

    public void Dispose() => _handle.Dispose();
}
