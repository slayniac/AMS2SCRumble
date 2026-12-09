namespace AMS2SCRumble.Hid;

/// <summary>Finds supported Valve controllers and fans the per-pad output out to all of them.</summary>
public sealed class HapticDevices : IDisposable
{
    public const ushort ValveVendorId = 0x28DE;

    private readonly List<IHapticDevice> _devices = new();
    private readonly object _lock = new();

    public int Count { get { lock (_lock) return _devices.Count; } }

    /// <summary>Human-readable list for the UI: connected controllers first, then idle receivers.</summary>
    public string[] Describe()
    {
        lock (_lock)
        {
            var connected = _devices.Where(d => d.IsConnected).Select(d => d.Name).Distinct().ToList();
            if (connected.Count > 0) return connected.ToArray();
            if (_devices.Count > 0) return new[] { "Steam Controller receiver found, but no controller connected - turn it on" };
            return Array.Empty<string>();
        }
    }

    public void Scan(IEnumerable<ushort> extraClassicPids)
    {
        var extra = extraClassicPids.ToHashSet();
        var found = new List<IHapticDevice>();
        foreach (var info in HidNative.Enumerate(ValveVendorId))
        {
            IHapticDevice? d = null;
            if (TritonController.Matches(info)) d = TritonController.Open(info);
            else if (ClassicSteamController.Matches(info, extra)) d = ClassicSteamController.Open(info);
            if (d != null) found.Add(d);
        }

        List<IHapticDevice> old;
        lock (_lock)
        {
            old = new List<IHapticDevice>(_devices);
            _devices.Clear();
            _devices.AddRange(found);
        }
        foreach (var d in old) d.Dispose();
    }

    public void Output(in OutputFrame frame, double now, bool swapPads, bool swapMotors)
    {
        lock (_lock)
        {
            // Write only to slots with a connected controller; if nothing reports a connection
            // (e.g. no input seen yet), write to everything rather than to nothing.
            bool anyConnected = _devices.Any(d => d.IsConnected);
            for (int i = _devices.Count - 1; i >= 0; i--)
            {
                var d = _devices[i];
                if (anyConnected && !d.IsConnected) continue;
                d.Output(frame, now, swapPads, swapMotors);
                if (d.IsDead)
                {
                    d.Dispose();
                    _devices.RemoveAt(i);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var d in _devices) d.Dispose();
            _devices.Clear();
        }
    }
}
