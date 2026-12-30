namespace QuickTranslate.Services;

internal static class UpdatePaths
{
    internal static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "QuickTranslate");

    internal static string Launcher => Path.Combine(Root, "QuickTranslate.Launcher.exe");

    // Installing the separate launcher is opt-in. Only normal (non-elevated)
    // registrations use it. Portable copies without a launcher still start directly.
    internal static string? NormalStartupPath(string? executablePath) =>
        File.Exists(Launcher) ? Launcher : executablePath;
}
