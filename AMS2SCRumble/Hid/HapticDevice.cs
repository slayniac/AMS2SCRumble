namespace AMS2SCRumble.Hid;

/// <summary>How an effect is rendered on a trackpad actuator.</summary>
public enum PadStyle
{
    /// <summary>Pulse train: frequency = pulse rate, strength = pulse width. Clicky, mechanical.</summary>
    Pulses,
    /// <summary>Continuous tone with gain in dB (2026 controller; pulses elsewhere). Smooth.</summary>
    Tone,
}

/// <summary>What one trackpad should play right now (Strength 0 = nothing).</summary>
public readonly record struct PadCommand(PadStyle Kind, float Freq, float Strength)
{
    public bool IsOn => Strength >= 0.01f && Freq > 0;
}

/// <summary>Everything the controller should play this tick: both trackpads and both rumble motors.</summary>
public readonly record struct OutputFrame(PadCommand LeftPad, PadCommand RightPad, float LeftMotor, float RightMotor);

public interface IHapticDevice : IDisposable
{
    string Name { get; }

    /// <summary>True when a controller is known to be connected (wireless slots report this).</summary>
    bool IsConnected { get; }

    /// <summary>True once the device stopped responding and should be dropped.</summary>
    bool IsDead { get; }

    void Output(in OutputFrame frame, double now, bool swapPads, bool swapMotors);
}

/// <summary>
/// Decides when a continuously changing pad target must be (re)sent: immediately on a noticeable
/// change, otherwise periodically so the short command never runs out while the effect is on.
/// </summary>
internal sealed class PadLimiter
{
    public const double ResendInterval = 0.030;
    public const double MinInterval = 0.020;

    /// <summary>
    /// Tones restart on every command, which is felt as a tick; resending them as often as pulse
    /// trains turns a steady tone into ~30 Hz pulsing. So tones are sent with a long duration and
    /// only refreshed on a real change or well before they'd run out.
    /// </summary>
    public const double ToneResendInterval = 0.200;
    public const ushort ToneDurationMs = 400;

    public enum Action { None, Send, Stop }

    private bool _active;
    private PadStyle _kind;
    private float _freq, _strength;
    private double _lastSend = double.NegativeInfinity;

    /// <param name="stopKind">A previously playing style that must be silenced first (null if none).</param>
    public Action Decide(in PadCommand c, double now, out PadStyle? stopKind)
    {
        stopKind = null;
        if (!c.IsOn)
        {
            if (!_active) return Action.None;
            _active = false;
            stopKind = _kind;
            return Action.Stop;
        }

        double since = now - _lastSend;
        bool changed = !_active
                       || c.Kind != _kind
                       || Math.Abs(c.Strength - _strength) > 0.08f
                       || Math.Abs(c.Freq - _freq) > _freq * 0.12f;
        double resend = c.Kind == PadStyle.Tone ? ToneResendInterval : ResendInterval;
        if (since < MinInterval || (!changed && since < resend)) return Action.None;

        if (_active && _kind != c.Kind) stopKind = _kind;
        _active = true;
        _kind = c.Kind;
        _freq = c.Freq;
        _strength = c.Strength;
        _lastSend = now;
        return Action.Send;
    }

    /// <summary>
    /// Converts (frequency, strength) into a pulse train: one pulse per period, the "on" part being
    /// up to half the period at full strength. The train lasts a bit longer than the resend interval.
    /// </summary>
    public static (ushort on, ushort off, ushort count) PulseTrain(float freq, float strength, double trainSeconds = 0.060)
    {
        freq = Math.Clamp(freq, 10, 1000);
        double period = 1e6 / freq;
        double on = Math.Max(20, Math.Clamp(strength, 0, 1) * period * 0.5);
        double off = Math.Max(10, period - on);
        int count = Math.Max(1, (int)Math.Ceiling(trainSeconds * freq));
        return ((ushort)Math.Min(on, 65535), (ushort)Math.Min(off, 65535), (ushort)Math.Min(count, 65535));
    }
}

/// <summary>
/// Decides when the (left, right) rumble pair must be (re)sent: immediately on a noticeable change,
/// otherwise every 30 ms while on (the 2026 controller stops its motors after ~50 ms without a
/// command), and once more with zeros when it turns off.
/// </summary>
internal sealed class MotorLimiter
{
    private bool _on;
    private float _left, _right;
    private double _lastSend = double.NegativeInfinity;

    public bool IsOn => _on;

    /// <returns>True if (left, right) should be sent now; when <see cref="IsOn"/> is false that means "stop".</returns>
    public bool Decide(float left, float right, double now)
    {
        bool on = left > 0.01f || right > 0.01f;
        if (!on)
        {
            if (!_on) return false;
            _on = false;
            return true;
        }

        double since = now - _lastSend;
        bool changed = !_on || Math.Abs(left - _left) > 0.04f || Math.Abs(right - _right) > 0.04f;
        if (since < PadLimiter.MinInterval || (!changed && since < PadLimiter.ResendInterval)) return false;

        _on = true;
        _left = left;
        _right = right;
        _lastSend = now;
        return true;
    }
}
