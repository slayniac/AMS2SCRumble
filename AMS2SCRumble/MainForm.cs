namespace AMS2SCRumble;

public sealed class MainForm : Form
{
    private readonly Settings _settings;
    private readonly HapticEngine _engine;

    private readonly Label _gameLabel = new() { AutoSize = true };
    private readonly Label _telemetryLabel = new() { AutoSize = true };
    private readonly Label _deviceLabel = new() { AutoSize = true };
    // Output meters: [0] rumble L, [1] rumble R, [2] trackpad L, [3] trackpad R
    private readonly (ProgressBar bar, Label label)[] _outputMeters = new (ProgressBar, Label)[4];
    private readonly Dictionary<EffectId, ProgressBar> _effectMeters = new();
    private readonly Dictionary<EffectId, (CheckBox enabled, TrackBar gain, ComboBox side, TrackBar pad)> _effectControls = new();
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 66 };

    /// <summary>Reloads the global output controls from the settings after "Reset to defaults".</summary>
    private readonly List<Action> _resetRefresh = new();
    private DateTime _saveDue = DateTime.MaxValue;

    public MainForm(Settings settings, HapticEngine engine)
    {
        _settings = settings;
        _engine = engine;

        Text = "AMS2 Steam Controller Rumble";
        Font = SystemFonts.MessageBoxFont ?? Font;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;

        var root = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(12), Dock = DockStyle.Fill };
        Controls.Add(root);
        root.Controls.Add(BuildStatusGroup());
        root.Controls.Add(BuildGlobalGroup());
        root.Controls.Add(BuildEffectsGroup());

        _uiTimer.Tick += (_, _) => RefreshUi();
        _uiTimer.Start();
        FormClosing += (_, _) => _settings.Save();
    }

    private Label Bold(string text) => new() { Text = text, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 4, 8, 3) };

    private GroupBox BuildStatusGroup()
    {
        var group = new GroupBox { Text = "Status", AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8) };
        var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Dock = DockStyle.Fill };
        group.Controls.Add(t);

        t.Controls.Add(Bold("Game:"), 0, 0);
        t.Controls.Add(_gameLabel, 1, 0);
        t.SetColumnSpan(_gameLabel, 2);

        t.Controls.Add(Bold("Telemetry:"), 0, 1);
        t.Controls.Add(_telemetryLabel, 1, 1);
        t.SetColumnSpan(_telemetryLabel, 2);

        t.Controls.Add(Bold("Controller:"), 0, 2);
        t.Controls.Add(_deviceLabel, 1, 2);
        var rescan = new Button { Text = "Rescan", AutoSize = true };
        rescan.Click += (_, _) => _engine.RequestRescan();
        t.Controls.Add(rescan, 2, 2);

        string[] names = { "Rumble L", "Rumble R", "Trackpad L", "Trackpad R" };
        for (int i = 0; i < 4; i++)
        {
            var bar = new ProgressBar { Maximum = 100, Width = 160, Height = 14, Margin = new Padding(3, 6, 3, 3) };
            var label = new Label { AutoSize = true, MinimumSize = new Size(90, 0), Margin = new Padding(3, 5, 12, 3) };
            _outputMeters[i] = (bar, label);
            var cell = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            cell.Controls.Add(new Label { Text = names[i], AutoSize = true, MinimumSize = new Size(75, 0), Margin = new Padding(3, 5, 3, 3) });
            cell.Controls.Add(bar);
            cell.Controls.Add(label);
            int row = 3 + i / 2;
            if (i % 2 == 0)
            {
                t.Controls.Add(cell, 0, row);
                t.SetColumnSpan(cell, 2);
            }
            else
            {
                t.Controls.Add(cell, 2, row);
            }
        }
        return group;
    }

    private GroupBox BuildGlobalGroup()
    {
        var group = new GroupBox { Text = "Output", AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8) };
        var rows = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        group.Controls.Add(rows);
        var tips = new ToolTip { AutoPopDelay = 15000 };

        // Row 1: rumble motors
        var rumbleRow = Row(rows);
        var enabled = new CheckBox { Text = "Rumble on", AutoSize = true, MinimumSize = new Size(110, 0), Checked = _settings.HapticsEnabled, Margin = new Padding(3, 8, 12, 3) };
        enabled.CheckedChanged += (_, _) => { _settings.HapticsEnabled = enabled.Checked; MarkDirty(); };
        _resetRefresh.Add(() => enabled.Checked = _settings.HapticsEnabled);
        rumbleRow.Controls.Add(enabled);
        AddScaleSlider(rumbleRow, () => _settings.MasterGain, v => _settings.MasterGain = v);

        var testLeft = new Button { Text = "Test left", AutoSize = true, Margin = new Padding(3, 4, 3, 3) };
        testLeft.Click += (_, _) => _engine.TestSide(right: false);
        var testRight = new Button { Text = "Test right", AutoSize = true, Margin = new Padding(3, 4, 12, 3) };
        testRight.Click += (_, _) => _engine.TestSide(right: true);
        tips.SetToolTip(testLeft, "Rumble + trackpad on the left only. Felt on the right? Tick the matching swap box.");
        tips.SetToolTip(testRight, "Rumble + trackpad on the right only. Felt on the left? Tick the matching swap box.");
        rumbleRow.Controls.Add(testLeft);
        rumbleRow.Controls.Add(testRight);

        var swap = new CheckBox { Text = "Swap rumble L/R", AutoSize = true, Checked = _settings.SwapMotors, Margin = new Padding(3, 8, 3, 3) };
        swap.CheckedChanged += (_, _) => { _settings.SwapMotors = swap.Checked; MarkDirty(); };
        _resetRefresh.Add(() => swap.Checked = _settings.SwapMotors);
        rumbleRow.Controls.Add(swap);

        // Row 2: trackpads
        var padRow = Row(rows);
        var pads = new CheckBox { Text = "Trackpads on", AutoSize = true, MinimumSize = new Size(110, 0), Checked = _settings.TrackpadsEnabled, Margin = new Padding(3, 8, 12, 3) };
        pads.CheckedChanged += (_, _) => { _settings.TrackpadsEnabled = pads.Checked; MarkDirty(); };
        _resetRefresh.Add(() => pads.Checked = _settings.TrackpadsEnabled);
        padRow.Controls.Add(pads);
        AddScaleSlider(padRow, () => _settings.TrackpadGain, v => _settings.TrackpadGain = v);

        const string engineTip = "Engine trackpad pitch rises linearly with RPM: Pad max RPM plays at Pad max Hz\n(e.g. half that RPM = half the frequency). Higher revs stay at the max.";
        padRow.Controls.Add(new Label { Text = "Pad max RPM", AutoSize = true, Margin = new Padding(3, 8, 0, 3) });
        var maxRpm = new NumericUpDown
        {
            Minimum = 1000, Maximum = 25000, Increment = 500, Width = 70,
            Value = (decimal)Math.Clamp(_settings.PadMaxRpm, 1000f, 25000f), Margin = new Padding(3, 5, 8, 3),
        };
        maxRpm.ValueChanged += (_, _) => { _settings.PadMaxRpm = (float)maxRpm.Value; MarkDirty(); };
        _resetRefresh.Add(() => maxRpm.Value = (decimal)Math.Clamp(_settings.PadMaxRpm, 1000f, 25000f));
        tips.SetToolTip(maxRpm, engineTip);
        padRow.Controls.Add(maxRpm);

        padRow.Controls.Add(new Label { Text = "Pad max Hz", AutoSize = true, Margin = new Padding(3, 8, 0, 3) });
        var maxFreq = new NumericUpDown
        {
            Minimum = 30, Maximum = 1000, Increment = 10, Width = 60,
            Value = (decimal)Math.Clamp(_settings.PadMaxFrequency, 30f, 1000f), Margin = new Padding(3, 5, 12, 3),
        };
        maxFreq.ValueChanged += (_, _) => { _settings.PadMaxFrequency = (float)maxFreq.Value; MarkDirty(); };
        _resetRefresh.Add(() => maxFreq.Value = (decimal)Math.Clamp(_settings.PadMaxFrequency, 30f, 1000f));
        tips.SetToolTip(maxFreq, engineTip);
        padRow.Controls.Add(maxFreq);

        var swapPads = new CheckBox { Text = "Swap trackpad L/R", AutoSize = true, Checked = _settings.SwapPads, Margin = new Padding(3, 8, 3, 3) };
        swapPads.CheckedChanged += (_, _) => { _settings.SwapPads = swapPads.Checked; MarkDirty(); };
        _resetRefresh.Add(() => swapPads.Checked = _settings.SwapPads);
        padRow.Controls.Add(swapPads);
        return group;
    }

    private static FlowLayoutPanel Row(Control parent)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        parent.Controls.Add(row);
        return row;
    }

    /// <summary>A 0-200% slider with a value label.</summary>
    private void AddScaleSlider(Control parent, Func<float> get, Action<float> set)
    {
        var slider = new TrackBar { Minimum = 0, Maximum = 200, TickFrequency = 25, Width = 160, Value = (int)Math.Round(Math.Clamp(get(), 0, 2) * 100) };
        _resetRefresh.Add(() => slider.Value = (int)Math.Round(Math.Clamp(get(), 0, 2) * 100));
        var value = new Label { AutoSize = true, Text = $"{slider.Value}%", MinimumSize = new Size(40, 0), Margin = new Padding(0, 8, 12, 3) };
        slider.ValueChanged += (_, _) =>
        {
            set(slider.Value / 100f);
            value.Text = $"{slider.Value}%";
            MarkDirty();
        };
        parent.Controls.Add(slider);
        parent.Controls.Add(value);
    }

    private GroupBox BuildEffectsGroup()
    {
        var group = new GroupBox { Text = "Effects", AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8) };
        var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 8, Dock = DockStyle.Fill };
        group.Controls.Add(t);
        var tips = new ToolTip { AutoPopDelay = 15000 };

        string[] headers = { "Effect", "Strength", "", "Side", "Trackpad", "", "Live", "" };
        for (int c = 0; c < headers.Length; c++)
            t.Controls.Add(new Label { Text = headers[c], AutoSize = true, ForeColor = SystemColors.GrayText }, c, 0);

        int row = 1;
        foreach (var info in Effects.All)
        {
            var e = _settings[info.Id];

            var enabled = new CheckBox { Text = info.Name, AutoSize = true, Checked = e.Enabled, Margin = new Padding(3, 8, 12, 3) };
            tips.SetToolTip(enabled, info.Feel + (info.Direction != null ? $"\nDirectional: {info.Direction}" : ""));
            var gain = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 180, Value = (int)Math.Round(Math.Clamp(e.Gain, 0, 1) * 100) };
            tips.SetToolTip(gain, "Rumble strength of this effect.");
            var value = new Label { AutoSize = true, Text = $"{gain.Value}%", Margin = new Padding(0, 8, 8, 3), MinimumSize = new Size(40, 0) };
            var side = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 95, Margin = new Padding(3, 5, 8, 3) };
            foreach (var option in info.SideOptions) side.Items.Add(option);
            side.SelectedItem = e.Side;
            tips.SetToolTip(side, info.Direction != null
                ? $"Directional: {info.Direction}.\nLeft/Right: always that side."
                : "Both: both sides equally.\nLeft/Right: always that side.");
            var pad = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, Width = 140, Value = (int)Math.Round(Math.Clamp(e.PadScale ?? 0, 0, 1) * 100) };
            var padValue = new Label { AutoSize = true, Text = PadText(pad.Value), Margin = new Padding(0, 8, 8, 3), MinimumSize = new Size(40, 0) };
            tips.SetToolTip(pad, $"Trackpad strength of this effect, independent of the rumble strength (0% = off).\nPlays as {info.Pad.ToString().ToLowerInvariant()}.");
            var meter = new ProgressBar { Maximum = 100, Width = 90, Height = 12, Margin = new Padding(3, 9, 8, 3) };
            var test = new Button { Text = "Test", AutoSize = true, Margin = new Padding(3, 4, 3, 3) };
            tips.SetToolTip(test, "Plays the trackpad part alone, then the rumble part alone.");

            enabled.CheckedChanged += (_, _) => { e.Enabled = enabled.Checked; MarkDirty(); };
            gain.ValueChanged += (_, _) => { e.Gain = gain.Value / 100f; value.Text = $"{gain.Value}%"; MarkDirty(); };
            side.SelectedIndexChanged += (_, _) => { if (side.SelectedItem is SideMode m) { e.Side = m; MarkDirty(); } };
            pad.ValueChanged += (_, _) => { e.PadScale = pad.Value / 100f; padValue.Text = PadText(pad.Value); MarkDirty(); };
            var id = info.Id;
            test.Click += (_, _) => _engine.Test(id);

            t.Controls.Add(enabled, 0, row);
            t.Controls.Add(gain, 1, row);
            t.Controls.Add(value, 2, row);
            t.Controls.Add(side, 3, row);
            t.Controls.Add(pad, 4, row);
            t.Controls.Add(padValue, 5, row);
            t.Controls.Add(meter, 6, row);
            t.Controls.Add(test, 7, row);
            _effectMeters[info.Id] = meter;
            _effectControls[info.Id] = (enabled, gain, side, pad);
            row++;
        }

        var reset = new Button { Text = "Reset to defaults", AutoSize = true };
        reset.Click += (_, _) =>
        {
            _settings.ResetToDefaults();
            foreach (var refresh in _resetRefresh) refresh();
            foreach (var (id, c) in _effectControls)
            {
                var e = _settings[id];
                c.enabled.Checked = e.Enabled;
                c.gain.Value = (int)Math.Round(e.Gain * 100);
                c.side.SelectedItem = e.Side;
                c.pad.Value = (int)Math.Round(Math.Clamp(e.PadScale ?? 0, 0, 1) * 100);
            }
            MarkDirty();
        };
        t.Controls.Add(reset, 0, row);
        var hint = new Label
        {
            AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 8, 3, 3),
            Text = "Hover an effect's name for its rhythm and how Directional picks left/right.",
        };
        t.Controls.Add(hint, 1, row);
        t.SetColumnSpan(hint, 7);
        return group;
    }

    private void MarkDirty() => _saveDue = DateTime.UtcNow.AddSeconds(1);

    private void RefreshUi()
    {
        var s = _engine.Status;

        if (!s.GameFound)
            _gameLabel.Text = "Waiting for Automobilista 2 (enable Shared Memory: \"Project CARS 2\" in Options > System)";
        else if (!s.GameFresh)
            _gameLabel.Text = $"Shared memory v{s.Version} found, but not updating (game paused or closed?)";
        else
            _gameLabel.Text = $"Connected (v{s.Version}) - {s.GameState}" + (s.CarName.Length > 0 ? $" - {s.CarName}" : "");

        _telemetryLabel.Text = s.GameFound
            ? $"{s.SpeedKmh,5:0} km/h   {s.Rpm,5:0} / {s.MaxRpm:0} rpm   gear {GearText(s.Gear)}   {s.Surface}" +
              (s.SlipCalibrated ? "" : "   (slip: calibrating, drive steadily)")
            : "-";

        _deviceLabel.Text = s.Devices.Length > 0
            ? string.Join(", ", s.Devices)
            : "No Steam Controller found (plug it in / turn it on, then Rescan)";

        var o = s.Output;
        ShowMeter(0, o.LeftMotor, "");
        ShowMeter(1, o.RightMotor, "");
        ShowMeter(2, o.LeftPad.IsOn ? o.LeftPad.Strength : 0, o.LeftPad.IsOn ? $"{o.LeftPad.Kind} {o.LeftPad.Freq:0} Hz" : "");
        ShowMeter(3, o.RightPad.IsOn ? o.RightPad.Strength : 0, o.RightPad.IsOn ? $"{o.RightPad.Kind} {o.RightPad.Freq:0} Hz" : "");
        foreach (var (id, bar) in _effectMeters)
            bar.Value = Percent(s.EffectLevels[(int)id]);

        if (DateTime.UtcNow >= _saveDue)
        {
            _saveDue = DateTime.MaxValue;
            _settings.Save();
        }
    }

    private void ShowMeter(int i, float level, string text)
    {
        _outputMeters[i].bar.Value = Percent(level);
        _outputMeters[i].label.Text = text;
    }

    private static string PadText(int percent) => percent == 0 ? "off" : $"{percent}%";

    private static int Percent(float v) => (int)Math.Round(Math.Clamp(v, 0, 1) * 100);

    private static string GearText(int g) => g switch { -1 => "R", 0 => "N", _ => g.ToString() };
}
