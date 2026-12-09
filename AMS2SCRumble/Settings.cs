using System.Text.Json;
using System.Text.Json.Serialization;

namespace AMS2SCRumble;

public enum EffectId
{
    Engine, RevLimiter, GearShift, Suspension, Kerbs, OffRoad,
    WheelLock, WheelSpin, Slide, Abs, Impact, Landing
}

/// <summary>Which motor(s) an effect plays on.</summary>
public enum SideMode
{
    /// <summary>Left/right follows the telemetry (only for effects that have a direction).</summary>
    Directional,
    /// <summary>Both motors equally (for effects without a direction).</summary>
    Both,
    Left,
    Right,
}

/// <param name="Feel">The rumble pattern (shown as a tooltip).</param>
/// <param name="Direction">How the effect picks left/right in Directional mode; null = no direction.</param>
/// <param name="Pad">How the effect sounds on the trackpads.</param>
/// <param name="DefaultPadScale">Trackpad strength, independent of the rumble strength (0 = off).</param>
/// <param name="TestFrequency">Trackpad frequency used by the Test button.</param>
/// <param name="InitialSide">Default side; null = Directional for directional effects, otherwise Both.</param>
public sealed record EffectInfo(
    EffectId Id, string Name, string Feel, string? Direction, float DefaultGain,
    Hid.PadStyle Pad, float DefaultPadScale, float TestFrequency, SideMode? InitialSide = null)
{
    public bool IsDirectional => Direction != null;
    public SideMode DefaultSide => InitialSide ?? (IsDirectional ? SideMode.Directional : SideMode.Both);
    public SideMode[] SideOptions => IsDirectional
        ? new[] { SideMode.Directional, SideMode.Left, SideMode.Right }
        : new[] { SideMode.Both, SideMode.Left, SideMode.Right };
}

public static class Effects
{
    public static readonly EffectInfo[] All =
    {
        new(EffectId.Engine,      "Engine",       "Constant hum, stronger with RPM; trackpad tone whose pitch follows RPM (see Pad max RPM / Hz)", null,
            0.00f, Hid.PadStyle.Tone,   0.1f, 90),
        new(EffectId.RevLimiter,  "Rev limiter",  "Hard on/off stutter on the limiter", null,
            0.00f, Hid.PadStyle.Pulses, 0.2f, 30, SideMode.Left),
        new(EffectId.GearShift,   "Gear shift",   "Short thump on every gear change", "Upshift right, downshift left (paddle layout)",
            0.20f, Hid.PadStyle.Pulses, 0.5f, 35, SideMode.Right),
        new(EffectId.Suspension,  "Suspension",   "Follows the suspension as it compresses and rebounds: compression hits harder; trackpad low for compression, higher for rebound", "Each side from its own suspension",
            0.50f, Hid.PadStyle.Pulses, 0.0f, 50),
        new(EffectId.Kerbs,       "Kerbs",        "Throb that follows the stripes, faster with speed", "Side whose wheels are on the kerb",
            0.50f, Hid.PadStyle.Pulses, 0.6f, 40),
        new(EffectId.OffRoad,     "Off-road",     "Random, gravelly flicker", "Side whose wheels are off the road",
            0.00f, Hid.PadStyle.Pulses, 0.6f, 60),
        new(EffectId.WheelLock,   "Wheel lock",   "Fast judder while tyres are locked", "Side of the locking wheels",
            0.00f, Hid.PadStyle.Tone,   0.1f, 140),
        new(EffectId.WheelSpin,   "Wheel spin",   "Fluttering rumble growing with wheelspin", "Side of the spinning wheels",
            0.00f, Hid.PadStyle.Tone,   0.1f, 65),
        new(EffectId.Slide,       "Slide",        "Smooth rumble growing with slip angle", "Outside of the slide",
            0.00f, Hid.PadStyle.Tone,   0.1f, 100),
        new(EffectId.Abs,         "ABS",          "Rhythmic pulsing (if the car reports ABS)", "Weighted to the side that's locking",
            0.00f, Hid.PadStyle.Pulses, 0.3f, 28),
        new(EffectId.Impact,      "Impacts",      "Hard hit that fades out, scaled by the impact", "Side the hit came from",
            0.00f, Hid.PadStyle.Pulses, 1.0f, 22),
        new(EffectId.Landing,     "Landing",      "Thump when landing after being airborne", "Side that lands harder",
            0.00f, Hid.PadStyle.Pulses, 1.0f, 25),
    };

    public static EffectInfo Get(EffectId id) => All[(int)id];
}

public sealed class EffectSettings
{
    public bool Enabled { get; set; } = true;
    public float Gain { get; set; }
    public SideMode Side { get; set; } = SideMode.Directional;

    /// <summary>Trackpad strength, independent of the rumble strength (0 = no trackpad). Null in older settings files.</summary>
    public float? PadScale { get; set; }
}

public sealed class Settings
{
    private const int CurrentVersion = 3;

    public int Version { get; set; }
    public bool HapticsEnabled { get; set; } = true;
    public float MasterGain { get; set; } = 1.0f;

    /// <summary>Swap left/right in case the controller reports its motors the other way round.</summary>
    public bool SwapMotors { get; set; }

    /// <summary>Global trackpad haptics switch.</summary>
    public bool TrackpadsEnabled { get; set; } = true;

    /// <summary>Global trackpad scale (0..2), on top of each effect's trackpad scale.</summary>
    public float TrackpadGain { get; set; } = 0.5f;

    /// <summary>Swap the trackpads in case the controller numbers its sides the other way round.</summary>
    public bool SwapPads { get; set; }

    /// <summary>Engine RPM at which the engine trackpad tone reaches <see cref="PadMaxFrequency"/>.</summary>
    public float PadMaxRpm { get; set; } = 10000f;

    /// <summary>Engine trackpad tone frequency (Hz) at <see cref="PadMaxRpm"/>; scales linearly below it.</summary>
    public float PadMaxFrequency { get; set; } = 300f;

    /// <summary>Extra Valve USB product IDs to drive with the 2015 Steam Controller protocol, e.g. "1234" (hex).</summary>
    public List<string> ExtraProductIds { get; set; } = new();

    public Dictionary<EffectId, EffectSettings> Effects { get; set; } = new();

    public EffectSettings this[EffectId id] => Effects[id];

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AMS2SCRumble");

    public static readonly string FilePath = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public IEnumerable<ushort> ParsedExtraProductIds() =>
        ExtraProductIds.Select(s => ushort.TryParse(s.Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : (ushort)0)
            .Where(v => v != 0);

    public static Settings Load()
    {
        Settings s;
        try
        {
            s = File.Exists(FilePath) ? Parse(File.ReadAllText(FilePath)) : new Settings();
        }
        catch (Exception)
        {
            s = new Settings();
        }

        foreach (var info in AMS2SCRumble.Effects.All)
        {
            if (!s.Effects.TryGetValue(info.Id, out var e))
                s.Effects[info.Id] = e = new EffectSettings { Gain = info.DefaultGain, Side = info.DefaultSide };
            if (!info.SideOptions.Contains(e.Side))
                e.Side = info.DefaultSide; // e.g. missing in older settings files
            e.PadScale ??= info.DefaultPadScale;
        }
        // Older versions also stored trackpad options; they're simply ignored now.
        s.Version = CurrentVersion;
        return s;
    }

    /// <summary>
    /// Deserializes, dropping effects that no longer exist (e.g. the old "RoadTexture"): an unknown
    /// effect name would otherwise fail the whole file and reset every setting.
    /// </summary>
    private static Settings Parse(string json)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(json);
        if (root?["Effects"] is System.Text.Json.Nodes.JsonObject effects)
            foreach (var name in effects.Select(p => p.Key).ToList())
                if (!Enum.TryParse<EffectId>(name, out _))
                    effects.Remove(name);
        return root?.Deserialize<Settings>(JsonOptions) ?? new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception)
        {
            // Not fatal: settings just won't persist.
        }
    }

    /// <summary>Resets the global output options and every effect (keeps <see cref="ExtraProductIds"/>).</summary>
    public void ResetToDefaults()
    {
        var d = new Settings();
        HapticsEnabled = d.HapticsEnabled;
        MasterGain = d.MasterGain;
        SwapMotors = d.SwapMotors;
        TrackpadsEnabled = d.TrackpadsEnabled;
        TrackpadGain = d.TrackpadGain;
        SwapPads = d.SwapPads;
        PadMaxRpm = d.PadMaxRpm;
        PadMaxFrequency = d.PadMaxFrequency;
        ResetEffects();
    }

    public void ResetEffects()
    {
        foreach (var info in AMS2SCRumble.Effects.All)
        {
            var e = Effects[info.Id];
            e.Enabled = true;
            e.Gain = info.DefaultGain;
            e.Side = info.DefaultSide;
            e.PadScale = info.DefaultPadScale;
        }
    }
}
