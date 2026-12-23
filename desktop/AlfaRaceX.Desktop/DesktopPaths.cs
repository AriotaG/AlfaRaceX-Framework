namespace AlfaRaceX.Desktop;

internal static class DesktopPaths
{
    internal static string? TestRoot { get; set; }
    public static string Root => TestRoot ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AlfaRaceX",
        "Desktop");

    public static string Database => Path.Combine(Root, "alfaracex.db");
    public static string Backups => Path.Combine(Root, "Backups");
    public static string Logs => Path.Combine(Root, "Logs");
    public static string WebView2 => Path.Combine(Root, "WebView2");
    public static string Temp => Path.Combine(Root, "Temp");
    // Owner-maintained, never distributed: role + SHA-256 of each original firmware dump.
    public static string GoldenReferences => Path.Combine(Root, "golden-references.json");

    public static void Ensure()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Backups);
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(WebView2);
        Directory.CreateDirectory(Temp);
    }
}
