using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AMS2SCRumble.Hid;

namespace AMS2SCRumble;

/// <summary>Snapshot of engine state for the UI (immutable once published).</summary>
public sealed class EngineStatus
{
    public bool GameFound;
    public bool GameFresh;
    public uint Version;
    public string GameState = "";
    public string CarName = "";
    public float SpeedKmh, Rpm, MaxRpm;
    public int Gear;
    public string Surface = "";
    public bool SlipCalibrated;
    public string[] Devices = Array.Empty<string>();
    public OutputFrame Output;
    public float[] EffectLevels = new float[Effects.All.Length];
}

/// <summary>
/// Runs a ~100 Hz loop: reads telemetry, computes every effect as a left/right intensity pair (plus
/// a trackpad frequency) and renders it on four actuators:
/// <list type="bullet">
/// <item>the two rumble motors, where all effects add up, told apart by rhythm (<see cref="Modulation"/>);</item>
/// <item>the two trackpads, where the strongest effect per side plays as pulses or a tone, scaled
/// by the effect's trackpad scale and the global trackpad scale.</item>
/// </list>
/// In Directional mode left/right comes from the telemetry: per-wheel slip, surface and suspension,
/// the direction of a slide or impact, and so on.
/// </summary>
public sealed class HapticEngine : IDisposable
{
    private const double TickSeconds = 0.010;
    private const int L = 0, R = 1;

    private readonly Settings _s;
    private readonly TelemetryReader _reader = new();
    private readonly HapticDevices _devices = new();
    private readonly Telemetry _t = new();
    private readonly ConcurrentQueue<Action<double>> _requests = new();
    private readonly Random _rng = new();
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _rescanRequested = true;
    private double _nextAutoRescan;

    // Per-tick mix
    private readonly float[] _motors = new float[2];
    private readonly PadCommand[] _pads = new PadCommand[2];
    private readonly float[] _effectLevels = new float[Effects.All.Length];
    private double _now;

    /// <summary>
    /// One-shot effect. Id null = raw side test that bypasses the effect settings. Kicks hold full
    /// strength for the first part (rumble motors need ~50-80 ms to spin up) and then fade out.
    /// </summary>
    private readonly record struct Kick(EffectId? Id, float Freq, float Left, float Right, double Start, double Until, double Hold = 1.0, bool IsTest = false)
    {
        /// <summary>The trackpads stop this long after the start (they need no spin-up like the motors).</summary>
        public double PadSeconds => Id is { } id ? PadDuration(id) : double.PositiveInfinity;


        public float Envelope(double now)
        {
            double p = (now - Start) / Math.Max(Until - Start, 1e-3);
            return p <= Hold ? 1f : (float)Math.Clamp(1 - (p - Hold) / (1 - Hold), 0, 1);
        }
    }
    private readonly List<Kick> _kicks = new();

    /// <summary>
    /// How long a one-shot effect's trackpad part lasts. Shorter than the rumble for the gear shift,
    /// whose 150 ms kick felt like a drawn-out buzz on the pads; ~2 pulses at 35 Hz stays a crisp tick.
    /// </summary>
    private static double PadDuration(EffectId id) => id switch
    {
        EffectId.GearShift => 0.06,
        _ => double.PositiveInfinity,
    };

    /// <summary>Lowest motor level that still spins the motors; weaker non-zero output is lifted to it.</summary>
    private const float MotorFloor = 0.08f;

    /// <summary>Off-road starts above this speed (m/s, ~7 km/h) and reaches full strength at the second.</summary>
    private const float OffRoadMinSpeed = 2f, OffRoadFullSpeed = 20f;

    // Effect state
    private int _lastGear = int.MinValue;
    private readonly float[] _suspEnvelope = new float[2];
    private readonly float[] _accelSmoothed = new float[3];
    private bool _accelInit;
    private double _impactCooldownUntil;
    private double _airTime;
    private readonly float[] _airborneSuspension = new float[2];
    private double _kerbPhase;
    private string _carForCalibration = "";
    private readonly float[] _wheelRadius = new float[2];     // effective radius per axle (self-calibrated)
    private readonly float[] _calibrationTime = new float[2];

    /// <summary>
    /// Evidence for which way the car's local X axis points. In a steady corner the outside wheels
    /// turn faster and the lateral acceleration points to the inside, which reveals the sign.
    /// Positive = +X is the car's right.
    /// </summary>
    private float _lateralEvidence;
    private float LateralSign => _lateralEvidence >= 0 ? 1f : -1f;

    public volatile EngineStatus Status = new();

    public HapticEngine(Settings settings) => _s = settings;

    public void Start()
    {
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "Haptics", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void RequestRescan() => _rescanRequested = true;

    /// <summary>Plays an effect (with its rhythm) on both sides with its current settings.</summary>
    public void Test(EffectId id) =>
        _requests.Enqueue(now => _kicks.Add(new Kick(id, Effects.Get(id).TestFrequency, 1, 1, now, now + 2 * TestPhaseSeconds, IsTest: true)));

    /// <summary>
    /// Effect tests play the trackpad part alone first, then the rumble part alone: played together,
    /// strong rumble easily masks the much subtler trackpad output.
    /// </summary>
    private const double TestPhaseSeconds = 0.6;

    /// <summary>Plays rumble (and trackpad pulses, if on) on one side only, to check left/right.</summary>
    public void TestSide(bool right) =>
        _requests.Enqueue(now => _kicks.Add(new Kick(null, 60, right ? 0 : 1, right ? 1 : 0, now, now + 0.6)));

    private void Run()
    {
        timeBeginPeriod(1);
        try
        {
            var clock = Stopwatch.StartNew();
            double last = 0, next = 0;
            while (_running)
            {
                double now = clock.Elapsed.TotalSeconds;
                if (now < next)
                {
                    Thread.Sleep(1);
                    continue;
                }
                next = Math.Max(next + TickSeconds, now);
                float dt = (float)Math.Clamp(now - last, 0.001, 0.1);
                last = now;

                try
                {
                    Tick(now, dt);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine(ex);
                }
            }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private void Tick(double now, float dt)
    {
        if (_rescanRequested || (_devices.Count == 0 && now >= _nextAutoRescan))
        {
            _rescanRequested = false;
            _nextAutoRescan = now + 5;
            _devices.Scan(_s.ParsedExtraProductIds());
        }

        Array.Clear(_motors);
        Array.Clear(_pads);
        Array.Clear(_effectLevels);
        _now = now;

        while (_requests.TryDequeue(out var request)) request(now);

        bool found = _reader.TryRead(_t);
        bool driving = found && _reader.IsFresh && _t.GameState == GameStates.Playing;
        if (driving)
        {
            ComputeEffects(now, dt);
        }
        else
        {
            ResetDrivingState();
            _kerbPhase += dt * 8; // so the Kerbs test button has a rhythm too
        }

        for (int i = _kicks.Count - 1; i >= 0; i--)
        {
            var k = _kicks[i];
            if (now >= k.Until) { _kicks.RemoveAt(i); continue; }
            float env = k.Envelope(now);
            if (k.Id is { } id)
            {
                double age = now - k.Start;
                bool padPhase = age < TestPhaseSeconds;
                bool padsOn = (!k.IsTest || padPhase) && age < k.PadSeconds;
                Emit(id, k.Freq, k.Left * env, k.Right * env,
                    rumble: !k.IsTest || !padPhase, pads: padsOn);
            }
            else
            {
                _motors[L] += 0.8f * k.Left;
                _motors[R] += 0.8f * k.Right;
                MixPad(L, PadStyle.Pulses, k.Freq, 0.8f * k.Left);
                MixPad(R, PadStyle.Pulses, k.Freq, 0.8f * k.Right);
            }
        }

        float master = _s.HapticsEnabled ? Math.Clamp(_s.MasterGain, 0, 2) : 0;
        float padGain = _s.TrackpadsEnabled ? Math.Clamp(_s.TrackpadGain, 0, 2) : 0;
        var frame = new OutputFrame(
            ScalePad(_pads[L], padGain), ScalePad(_pads[R], padGain),
            MotorLevel(_motors[L] * master), MotorLevel(_motors[R] * master));
        _devices.Output(frame, now, _s.SwapPads, _s.SwapMotors);

        PublishStatus(found, frame);
    }

    private static PadCommand ScalePad(PadCommand c, float gain) =>
        c with { Strength = Math.Clamp(c.Strength * gain, 0, 1) };

    private void MixPad(int side, PadStyle kind, float freq, float strength)
    {
        if (strength > _pads[side].Strength)
            _pads[side] = new PadCommand(kind, freq, strength);
    }

    /// <summary>
    /// Each effect's rhythm (0..1 multiplier at the current time), so effects stay recognisable on
    /// motors that have no pitch. The motors are refreshed at most every 20 ms, so rhythms stay ≤ 16 Hz.
    /// </summary>
    private float Modulation(EffectId id) => id switch
    {
        EffectId.RevLimiter => Square(14, 1f, 0f),                  // ignition cut: hard on/off
        EffectId.Abs        => Square(10, 1f, 0.1f),                // pump, pump, pump
        EffectId.WheelLock  => Square(16, 1f, 0.35f),               // fast judder
        EffectId.Kerbs      => (_kerbPhase % 1.0) < 0.5 ? 1f : 0.25f, // stripes, speed-dependent
        EffectId.OffRoad    => 0.45f + 0.55f * (float)_rng.NextDouble(), // gravelly, irregular
        EffectId.WheelSpin  => 0.75f + 0.25f * (float)_rng.NextDouble(), // fluttering
        _ => 1f,
    };

    private float Square(double hz, float high, float low) => (_now * hz % 1.0) < 0.5 ? high : low;

    /// <summary>Maps the mixed level to motor output: clamped, with tiny-but-nonzero levels lifted so they're felt.</summary>
    private static float MotorLevel(float v) =>
        v <= 0.01f ? 0 : MotorFloor + (1 - MotorFloor) * Math.Clamp(v, 0, 1);

    /// <summary>
    /// Adds an effect with separate left/right intensities (0..1), shaped by its rhythm and routed
    /// by its side setting (Directional keeps the telemetry's left/right). <paramref name="freq"/> is
    /// the trackpad frequency; the motors add up, the trackpads play the strongest effect per side.
    /// </summary>
    /// <param name="padIntensity">If given, the trackpads play at this fixed intensity (on the sides the effect is on)
    /// instead of following left/right.</param>
    private void Emit(EffectId id, float freq, float left, float right, bool rumble = true, bool pads = true,
        float? padIntensity = null)
    {
        var e = _s[id];
        if (!e.Enabled) return;
        float l = Math.Clamp(left, 0, 1), r = Math.Clamp(right, 0, 1);
        if (l <= 0 && r <= 0) return;

        float strongest = Math.Max(l, r);
        switch (e.Side)
        {
            case SideMode.Left: l = strongest; r = 0; break;
            case SideMode.Right: l = 0; r = strongest; break;
            case SideMode.Both: l = r = strongest; break;
        }
        float m = Modulation(id);
        l *= m;
        r *= m;
        float srcL = padIntensity is { } pi ? (l > 0 ? pi * m : 0) : l;
        float srcR = padIntensity is { } pi2 ? (r > 0 ? pi2 * m : 0) : r;

        // Rumble: scaled by the effect's strength.
        float gain = rumble ? Math.Clamp(e.Gain, 0, 1) : 0;
        _motors[L] += l * gain;
        _motors[R] += r * gain;

        // Trackpads: scaled independently by the effect's trackpad slider. The square root is a
        // perceptual curve so subtle signals (e.g. small suspension movements) are still felt on the pads.
        float pad = pads ? Math.Clamp(e.PadScale ?? 0, 0, 1) : 0;
        float padL = MathF.Sqrt(Math.Clamp(srcL, 0, 1)) * pad, padR = MathF.Sqrt(Math.Clamp(srcR, 0, 1)) * pad;
        if (pad > 0)
        {
            var style = Effects.Get(id).Pad;
            MixPad(L, style, freq, padL);
            MixPad(R, style, freq, padR);
        }

        float level = Math.Max(Math.Max(l, r) * gain, Math.Max(padL, padR));
        if (level > _effectLevels[(int)id]) _effectLevels[(int)id] = level;
    }

    private void AddKick(EffectId id, float freq, float left, float right, double now, double duration, double hold)
    {
        if (!_s[id].Enabled) return;
        _kicks.Add(new Kick(id, freq, left, right, now, now + duration, hold));
    }

    private void ResetDrivingState()
    {
        _lastGear = int.MinValue;
        Array.Clear(_suspEnvelope);
        _accelInit = false;
        _airTime = 0;
        // Pending kicks (incl. test buttons) are short and simply run out.
    }

    /// <summary>Splits an intensity between sides: bias -1 = all left, 0 = both, +1 = all right.</summary>
    private static (float left, float right) Pan(float intensity, float bias, float depth = 0.8f)
    {
        bias = Math.Clamp(bias, -1, 1);
        return (intensity * (1 - depth * Math.Max(bias, 0)), intensity * (1 - depth * Math.Max(-bias, 0)));
    }

    private static int SideOf(int wheel) => wheel % 2; // FL=0, FR=1, RL=2, RR=3

    private void ComputeEffects(double now, float dt)
    {
        var t = _t;
        float speed = Math.Abs(t.Speed); // m/s
        float throttle = Math.Clamp(t.Throttle, 0, 1);
        float brake = Math.Clamp(t.Brake, 0, 1);

        // --- Engine & rev limiter (whole car: both sides) --------------------------------------
        if (t.Rpm > 100 && t.MaxRpm > 100)
        {
            float rpmFrac = Math.Clamp(t.Rpm / t.MaxRpm, 0, 1);
            // Constant hum whose intensity rises with RPM only (not throttle): ~30% at idle, 100% at the limiter.
            float s = 0.15f + 0.85f * rpmFrac;
            // Trackpad tone: pitch rises linearly with RPM (PadMaxRpm plays at PadMaxFrequency, higher
            // revs stay there); its intensity stays constant (set by the trackpad slider).
            float maxHz = Math.Clamp(_s.PadMaxFrequency, 30, 1000);
            float pitch = Math.Clamp(t.Rpm / Math.Max(1000, _s.PadMaxRpm), 0, 1) * maxHz;
            Emit(EffectId.Engine, Math.Max(pitch, 15), s, s, padIntensity: 1f);

            if (rpmFrac > 0.975f && throttle > 0.3f)
                Emit(EffectId.RevLimiter, 30, 1, 1);
        }

        // --- Gear shift: upshift = right paddle, downshift = left paddle ------------------------
        if (_lastGear != int.MinValue && t.Gear != _lastGear && t.Gear != 0)
        {
            bool up = t.Gear > _lastGear;
            AddKick(EffectId.GearShift, 35, up ? 0.3f : 1f, up ? 1f : 0.3f, now, duration: 0.15, hold: 0.6);
        }
        _lastGear = t.Gear;

        // --- Per-wheel ground contact & surfaces -----------------------------------------------
        bool flagsValid = t.TyreFlags.Any(f => f != 0);
        Span<bool> onGround = stackalloc bool[4];
        Span<int> kerb = stackalloc int[2];
        Span<int> rough = stackalloc int[2];
        int grounded = 0;
        for (int i = 0; i < 4; i++)
        {
            onGround[i] = !flagsValid || (t.TyreFlags[i] & 4) != 0; // TYRE_IS_ON_GROUND
            if (!onGround[i]) continue;
            grounded++;
            if (Terrain.IsKerb(t.Terrain[i])) kerb[SideOf(i)]++;
            else if (Terrain.IsRough(t.Terrain[i])) rough[SideOf(i)]++;
        }

        UpdateLateralSign(dt, speed, throttle, brake, grounded == 4);

        // --- Suspension: each side follows its own dampers as they compress and rebound ---------
        // Velocity sign: positive = compressing. Compression is weighted fully, rebound a bit softer,
        // so hitting a bump feels harder than the wheel dropping back.
        Span<float> susp = stackalloc float[2];
        float speedFade = Math.Clamp((speed - 0.5f) / 2.5f, 0, 1);
        bool rebounding = false;
        float strongest = 0;
        for (int side = 0; side < 2; side++)
        {
            float comp = 0, reb = 0;
            foreach (int w in stackalloc[] { side, side + 2 })
            {
                if (!onGround[w]) continue;
                float v = t.SuspensionVelocity[w];
                comp = Math.Max(comp, v);
                reb = Math.Max(reb, -v);
            }
            float raw = Math.Max(comp, reb * 0.6f);
            ref float env = ref _suspEnvelope[side];
            env = raw > env ? raw : env + (raw - env) * Math.Min(1, dt * 12);
            // Normal driving stays below ~0.10-0.14 m/s (99th percentile on track). Bumps are felt
            // from 0.07 m/s (the bigger ripples of normal driving lightly), reaching full strength
            // at 0.36 m/s, with a linear response in between.
            susp[side] = Math.Clamp((env - 0.07f) / 0.29f, 0, 1) * speedFade;
            if (raw > strongest) { strongest = raw; rebounding = reb * 0.6f > comp; }
        }
        // Trackpad: low thud while compressing, lighter and higher on rebound.
        Emit(EffectId.Suspension, rebounding ? 85 : 45, susp[L], susp[R]);

        // --- Kerbs: side(s) with wheels on the strip; throbs with the stripes -------------------
        if ((kerb[L] > 0 || kerb[R] > 0) && speed > 2)
        {
            _kerbPhase += dt * Math.Min(speed / 1.0f, 12f); // stripe rhythm, capped so the motors can follow
            float kl = kerb[L] > 0 ? 0.6f + 0.2f * kerb[L] : 0;
            float kr = kerb[R] > 0 ? 0.6f + 0.2f * kerb[R] : 0;
            Emit(EffectId.Kerbs, Math.Clamp(speed * 1.5f, 15, 90), kl, kr);
        }

        // --- Off-road: side(s) with wheels in the dirt ------------------------------------------
        if ((rough[L] > 0 || rough[R] > 0) && speed > OffRoadMinSpeed)
        {
            // Squared ramp: barely there while crawling through the dirt, full from ~72 km/h.
            float x = Math.Clamp((speed - OffRoadMinSpeed) / (OffRoadFullSpeed - OffRoadMinSpeed), 0, 1);
            float baseLevel = x * x;
            float offL = rough[L] > 0 ? baseLevel * (0.5f + 0.25f * rough[L]) : 0;
            float offR = rough[R] > 0 ? baseLevel * (0.5f + 0.25f * rough[R]) : 0;
            Emit(EffectId.OffRoad, 40 + 60 * (float)_rng.NextDouble(), offL, offR);
        }

        // --- Wheel lock / spin per wheel (self-calibrating wheel radius per axle) ----------------
        if (t.CarName != _carForCalibration)
        {
            _carForCalibration = t.CarName;
            Array.Clear(_wheelRadius);
            Array.Clear(_calibrationTime);
            _lateralEvidence = 0;
        }

        bool steady = speed > 8 && brake < 0.03f && throttle < 0.7f
                      && Math.Abs(t.LocalAcceleration[0]) < 2.5f && Math.Abs(t.LocalAcceleration[2]) < 2.5f
                      && grounded == 4;
        Span<float> lockSide = stackalloc float[2];
        Span<float> spinSide = stackalloc float[2];
        for (int axle = 0; axle < 2; axle++)
        {
            float rpsAvg = (Math.Abs(t.TyreRps[axle * 2]) + Math.Abs(t.TyreRps[axle * 2 + 1])) / 2;
            if (steady && rpsAvg > 0.5f)
            {
                float r = speed / rpsAvg;
                _wheelRadius[axle] = _wheelRadius[axle] <= 0 ? r : _wheelRadius[axle] + (r - _wheelRadius[axle]) * Math.Min(1, dt * 0.5f);
                _calibrationTime[axle] += dt;
            }
            if (_calibrationTime[axle] < 1.5f) continue;

            float denom = Math.Max(speed, 5f);
            for (int w = axle * 2; w < axle * 2 + 2; w++)
            {
                if (!onGround[w]) continue; // a wheel in the air spins freely; that's not slip
                float slip = (Math.Abs(t.TyreRps[w]) * _wheelRadius[axle] - speed) / denom;
                int side = SideOf(w);
                lockSide[side] = Math.Max(lockSide[side], -slip);
                spinSide[side] = Math.Max(spinSide[side], slip);
            }
        }
        if (brake > 0.05f && speed > 2)
        {
            float ll = Math.Clamp((lockSide[L] - 0.10f) / 0.30f, 0, 1);
            float lr = Math.Clamp((lockSide[R] - 0.10f) / 0.30f, 0, 1);
            Emit(EffectId.WheelLock, 130 + 50 * Math.Max(ll, lr), ll, lr);
        }
        if (throttle > 0.05f)
        {
            float sl = Math.Clamp((spinSide[L] - 0.12f) / 0.50f, 0, 1);
            float sr = Math.Clamp((spinSide[R] - 0.12f) / 0.50f, 0, 1);
            Emit(EffectId.WheelSpin, 60 + 30 * Math.Max(sl, sr), sl, sr);
        }

        // --- Slide: felt on the outside, i.e. the direction the car is sliding towards ----------
        if (speed > 5)
        {
            float vRight = t.LocalVelocity[0] * LateralSign;
            float vx = Math.Abs(vRight), vz = Math.Abs(t.LocalVelocity[2]);
            float angle = MathF.Atan2(vx, vz) * (180f / MathF.PI);
            float slide = Math.Clamp((angle - 4f) / 14f, 0, 1);
            if (slide > 0)
            {
                var (l, r) = Pan(slide, vRight / 2f, 0.7f);
                Emit(EffectId.Slide, 90 + 40 * slide, l, r);
            }
        }

        // --- ABS: global flag, weighted towards the side that's locking -------------------------
        if (t.AbsActive && brake > 0.05f)
        {
            float diff = lockSide[R] - lockSide[L];
            float sum = Math.Max(lockSide[L], 0) + Math.Max(lockSide[R], 0);
            var (l, r) = sum > 0.02f ? Pan(1f, diff / sum, 0.6f) : (1f, 1f);
            Emit(EffectId.Abs, 28, l, r);
        }

        // --- Impacts: sudden change in acceleration, on the side the hit came from ---------------
        if (!_accelInit)
        {
            Array.Copy(t.LocalAcceleration, _accelSmoothed, 3);
            _accelInit = true;
        }
        Span<float> delta = stackalloc float[3];
        float jerk = 0;
        for (int i = 0; i < 3; i++)
        {
            delta[i] = t.LocalAcceleration[i] - _accelSmoothed[i];
            jerk += delta[i] * delta[i];
            _accelSmoothed[i] += delta[i] * Math.Min(1, dt * 15);
        }
        jerk = MathF.Sqrt(jerk);
        float jerkG = jerk / 9.81f;
        if (jerkG > 2.0f && now >= _impactCooldownUntil)
        {
            float strength = Math.Clamp(0.55f + (jerkG - 2f) / 5f, 0, 1);
            // A hit from the right pushes the car (and its acceleration) to the left.
            float hitFromRight = -delta[0] * LateralSign / Math.Max(jerk, 1e-3f);
            var (l, r) = Pan(strength, hitFromRight);
            // Bigger hits last longer; full power for the first third so the motors spin up.
            AddKick(EffectId.Impact, 22, l, r, now, duration: 0.25 + 0.30 * strength, hold: 0.35);
            _impactCooldownUntil = now + 0.2;
        }

        // --- Landing: weighted to the side whose suspension compresses harder -----------------
        if (flagsValid && grounded == 0)
        {
            _airTime += dt;
            Array.Clear(_airborneSuspension);
        }
        else
        {
            if (_airTime > 0.12)
            {
                for (int side = 0; side < 2; side++)
                    _airborneSuspension[side] = Math.Abs(t.SuspensionVelocity[side]) + Math.Abs(t.SuspensionVelocity[side + 2]);
                float s = (float)Math.Clamp(0.4 + _airTime, 0, 1);
                float sum = _airborneSuspension[L] + _airborneSuspension[R];
                var (l, r) = sum > 0.05f ? Pan(s, (_airborneSuspension[R] - _airborneSuspension[L]) / sum, 0.6f) : (s, s);
                AddKick(EffectId.Landing, 25, l, r, now, duration: 0.22, hold: 0.4);
            }
            _airTime = 0;
        }
    }

    /// <summary>Learns whether local +X is right or left from cornering data (see <see cref="_lateralEvidence"/>).</summary>
    private void UpdateLateralSign(float dt, float speed, float throttle, float brake, bool allGrounded)
    {
        var t = _t;
        float ax = t.LocalAcceleration[0];
        if (!allGrounded || speed < 10 || brake > 0.1f || throttle > 0.6f || Math.Abs(ax) < 3f) return;

        // Front wheels: rarely driven hard, so their speed difference is mostly corner geometry.
        float left = Math.Abs(t.TyreRps[0]), right = Math.Abs(t.TyreRps[1]);
        float diff = (left - right) / Math.Max(left + right, 1e-3f);
        if (Math.Abs(diff) < 0.004f) return;

        // Corner to the right: centre (and acceleration) to the right, left wheels faster.
        _lateralEvidence = Math.Clamp(_lateralEvidence + MathF.Sign(ax) * MathF.Sign(diff) * dt, -10, 10);
    }

    private void PublishStatus(bool found, in OutputFrame frame)
    {
        var t = _t;
        Status = new EngineStatus
        {
            GameFound = found,
            GameFresh = found && _reader.IsFresh,
            Version = t.Version,
            GameState = found ? GameStates.Name(t.GameState) : "",
            CarName = t.CarName,
            SpeedKmh = Math.Abs(t.Speed) * 3.6f,
            Rpm = t.Rpm,
            MaxRpm = t.MaxRpm,
            Gear = t.Gear,
            Surface = found ? string.Join(" / ", t.Terrain.Select(Terrain.Name).Distinct()) : "",
            SlipCalibrated = _calibrationTime[0] >= 1.5f || _calibrationTime[1] >= 1.5f,
            Devices = _devices.Describe(),
            Output = frame,
            EffectLevels = (float[])_effectLevels.Clone(),
        };
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(500);
        _devices.Dispose();
        _reader.Dispose();
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);
}
