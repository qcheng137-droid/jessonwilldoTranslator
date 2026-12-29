using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using QuickLensTranslator.Models;

namespace QuickLensTranslator.Services;

internal sealed class SettingsService
{
    private const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "QuickLensTranslator";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsFilePath;

    public AppSettings Current { get; private set; }

    public event Action<AppSettings>? SettingsChanged;

    public SettingsService()
    {
        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "QuickLensTranslator");
        Directory.CreateDirectory(appDataDir);
        _settingsFilePath = Path.Combine(appDataDir, "settings.json");

        Current = LoadFromDisk();
        Current.AutoStartWithWindows = IsAutoStartRegistered();
    }

    private AppSettings LoadFromDisk()
    {
        try
        {
            if (File.Exists(_settingsFilePath))
            {
                var json = File.ReadAllText(_settingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Fallback to default settings if corrupted
        }

        return new AppSettings();
    }

    public void Save(AppSettings updated)
    {
        updated.IsFirstRun = false;
        Current = updated.Clone();

        var json = JsonSerializer.Serialize(Current, JsonOptions);
        File.WriteAllText(_settingsFilePath, json);

        ApplyAutoStart(Current.AutoStartWithWindows);
        SettingsChanged?.Invoke(Current);
    }

    public static bool IsAutoStartRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: false);
            var val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void ApplyAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath, writable: true);
            if (key is null) return;

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(RunValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Registry write failure should not crash settings save
        }
    }
}
