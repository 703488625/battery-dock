namespace BatteryDock.Services;

internal static class AppPaths
{
    private const string LegacyFolderName = "BatteryDock";

    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Xingmai");

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public static string LastKnownFile => Path.Combine(DataDirectory, "last-known.json");
    public static string LogFile => Path.Combine(DataDirectory, "app.log");

    static AppPaths()
    {
        MigrateLegacyData();
    }

    public static void EnsureDataDirectory()
    {
        Directory.CreateDirectory(DataDirectory);
    }

    /// <summary>
    /// Version 1.1.7 renamed the app from BatteryDock to Xingmai. Carry the
    /// user's settings and last-known battery readings over once; logs stay in
    /// the old folder. Never overwrite files already present in the new folder.
    /// </summary>
    private static void MigrateLegacyData()
    {
        try
        {
            var localAppData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            var legacy = Path.Combine(localAppData, LegacyFolderName);
            if (!Directory.Exists(legacy)) return;

            Directory.CreateDirectory(DataDirectory);
            foreach (var fileName in new[] { "settings.json", "last-known.json" })
            {
                var source = Path.Combine(legacy, fileName);
                var destination = Path.Combine(DataDirectory, fileName);
                if (File.Exists(source) && !File.Exists(destination))
                {
                    File.Copy(source, destination);
                }
            }
        }
        catch
        {
            // A migration failure must not stop the application from starting.
        }
    }
}
