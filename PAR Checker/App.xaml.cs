using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;

namespace ParChecker;

public partial class App : Application
{
    internal const string DisplayName = "PAR Checker";
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DisplayName, "settings.json");
    private static readonly string PreviousSettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ParChecker", "settings.json");

    internal static ParSettings Settings { get; } = LoadSettings();

    protected override void OnStartup(StartupEventArgs e)
    {
        ApplyTheme();
        SmoothScrollService.Initialize();
        base.OnStartup(e);
    }

    internal static void ApplyTheme()
    {
        ThemeService.Apply(Settings.Dark);
        Current.Resources["ProgressTrackBrush"] = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(Settings.Dark ? "#383E46" : "#E5EDF7"));
        foreach (Window window in Current.Windows) ThemeService.ApplyTitleBar(window, Settings.Dark);
    }

    private static ParSettings LoadSettings()
    {
        try
        {
            string path = File.Exists(SettingsPath) ? SettingsPath : PreviousSettingsPath;
            if (File.Exists(path) && JsonSerializer.Deserialize<ParSettings>(File.ReadAllText(path)) is { } settings)
            {
                settings.ThreadPercent = WorkBudget.Percent(settings.ThreadPercent);
                return settings;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new ParSettings();
    }

    internal static void SaveSettings()
    {
        string temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(Settings));
            File.Move(temporary, SettingsPath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally { ArchiveRepairer.RemoveTemporary(temporary); }
    }

    internal static void RestorePlacement(Window window)
    {
        if (string.IsNullOrEmpty(Settings.WindowBounds)) return;
        try
        {
            Rect saved = Rect.Parse(Settings.WindowBounds);
            var desktop = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            double width = Math.Clamp(saved.Width, window.MinWidth, Math.Max(window.MinWidth, desktop.Width));
            double height = Math.Clamp(saved.Height, window.MinHeight, Math.Max(window.MinHeight, desktop.Height));
            var bounds = new Rect(saved.X, saved.Y, width, height);
            Rect visible = Rect.Intersect(bounds, desktop);
            if (visible.IsEmpty || visible.Width < 80 || visible.Height < 80) return;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = bounds.X;
            window.Top = bounds.Y;
            window.Width = width;
            window.Height = height;
            if (Settings.Maximized) window.Loaded += (_, _) => SystemCommands.MaximizeWindow(window);
        }
        catch (Exception error) when (error is FormatException or InvalidOperationException or ArgumentException) { }
    }

    internal static void SavePlacement(Window window)
    {
        Rect bounds = window.WindowState == WindowState.Normal
            ? new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight)
            : window.RestoreBounds;
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) return;
        Settings.WindowBounds = bounds.ToString(CultureInfo.InvariantCulture);
        Settings.Maximized = window.WindowState == WindowState.Maximized;
        SaveSettings();
    }
}

internal sealed class ParSettings
{
    public bool Dark { get; set; } = true;
    public int ThreadPercent { get; set; } = 50;
    public bool AutoVerify { get; set; } = true;
    public bool Monitor { get; set; }
    public bool AutoRepair { get; set; }
    public bool RemoveBackups { get; set; }
    public bool RemoveRecoveryVolumes { get; set; }
    public bool Recycle { get; set; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ExplorerCommands { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DataFolder { get; set; }
    public string? WindowBounds { get; set; }
    public bool Maximized { get; set; }
}
