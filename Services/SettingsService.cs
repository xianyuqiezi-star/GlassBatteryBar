using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace GlassBatteryBar.Services;

public enum GlassThemeMode
{
    Auto = 0,
    Light = 1,
    Dark = 2
}

public enum EdgeDockSide
{
    None = 0,
    Left = 1,
    Right = 2
}

public sealed class AppSettings
{
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public EdgeDockSide DockSide { get; set; } = EdgeDockSide.None;
    public bool CompactFloatingMode { get; set; }
    public GlassThemeMode ThemeMode { get; set; } = GlassThemeMode.Auto;
    public bool AlwaysOnTop { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 3;

    // Remember last active keyboard lighting state so turning lights OFF and back ON restores user's exact color/mode
    public byte SavedLedMode { get; set; } = 1;
    public byte SavedLedSpeed { get; set; } = 2;
    public byte SavedLedBrightness { get; set; } = 4;
    public byte SavedLedFlags { get; set; } = 0x08;
    public byte SavedLedR { get; set; } = 0xF5;
    public byte SavedLedG { get; set; } = 0xF8;
    public byte SavedLedB { get; set; } = 0xFA;

    // Short-lived cached percentages for wired USB-C mode (when 2.4G dongle 0xF7 telemetry is inactive on restart)
    public int? LastKeyboardPct { get; set; }
    public int? LastMousePct { get; set; }
    public DateTime? LastBatterySavedAtUtc { get; set; }
}

public static class SettingsService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunName = "GlassBatteryBar";

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "GlassBatteryBar",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch
        {
            // Ignore corrupted settings
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Ignore write errors
        }
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            var val = key?.GetValue(AppRunName) as string;
            if (string.IsNullOrWhiteSpace(val)) return false;

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return true;

            string trimmed = val.Trim().Trim('"');
            return string.Equals(trimmed, exePath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key == null) return;

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppRunName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(AppRunName, false);
            }
        }
        catch
        {
            // Ignore registry errors
        }
    }
}
