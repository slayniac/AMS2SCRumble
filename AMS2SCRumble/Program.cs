namespace AMS2SCRumble;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        var settings = Settings.Load();
        using var engine = new HapticEngine(settings);
        engine.Start();

        Application.Run(new MainForm(settings, engine));
        settings.Save();
    }
}
