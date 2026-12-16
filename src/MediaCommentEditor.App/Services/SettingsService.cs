using System.IO;
using System.Text.Json;
using MediaCommentEditor.Core.Models;

namespace MediaCommentEditor.App.Services;

public sealed class AppSettings
{
    public SaveMode SaveMode { get; set; } = SaveMode.AutoSaveOnSwitch;
    public AppThemePreference Theme { get; set; } = AppThemePreference.System;
    public string? LastFolder { get; set; }
    public List<string> RecentFolders { get; set; } = [];
    public bool IncludeSubfolders { get; set; }
    public SortField SortField { get; set; } = SortField.Name;
    public bool SortDescending { get; set; }
    public bool IsGridView { get; set; }
    public double EditorFontSize { get; set; } = 14.0;
    public double WindowWidth { get; set; } = 1360.0;
    public double WindowHeight { get; set; } = 840.0;
    public bool IsWindowMaximized { get; set; }
    public double LeftPaneWidth { get; set; } = 310.0;
    public double RightPaneWidth { get; set; } = 360.0;
    public PreviewPlacement PreviewPlacement { get; set; } = PreviewPlacement.Center;
    public bool IsSpellCheckEnabled { get; set; } = true;
    public int GridFileNameMaxLines { get; set; } = 2;
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _settingsPath;

    public SettingsService()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _settingsPath = Path.Combine(appData, "MediaCommentEditor", "settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
        }
        catch
        {
        }
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
        catch
        {
        }
    }

    public static void AddRecentFolder(AppSettings settings, string folderPath)
    {
        settings.LastFolder = folderPath;
        settings.RecentFolders.RemoveAll(f => string.Equals(f, folderPath, StringComparison.OrdinalIgnoreCase));
        settings.RecentFolders.Insert(0, folderPath);
        if (settings.RecentFolders.Count > 10)
        {
            settings.RecentFolders.RemoveRange(10, settings.RecentFolders.Count - 10);
        }
    }
}
