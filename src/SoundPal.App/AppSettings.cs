using System.Text.Json;

namespace SoundPal.App;

/// <summary>One named list of tracks plus its playback mode.</summary>
public sealed class PlaylistCategory
{
    public string Name { get; set; } = "默认分类";
    public List<string> Tracks { get; set; } = new();

    /// <summary>sequential | repeatAll | repeatOne | shuffle</summary>
    public string Mode { get; set; } = "sequential";
}

/// <summary>Everything the window remembers between runs.</summary>
public sealed class AppSettings
{
    public string? MicDeviceId { get; set; }
    public string? OutDeviceId { get; set; }
    public string? RecDeviceId { get; set; }
    public string? MonitorDeviceId { get; set; }

    public bool SourceProcess { get; set; } = true;
    public bool SourceFile { get; set; }
    public string? ProcessName { get; set; }

    public double GainA { get; set; } = 0.8;
    public double GainB { get; set; } = 1.0;
    public double DuckDepth { get; set; } = 10;
    public bool MonitorMixEnabled { get; set; }
    public double MonitorMixGain { get; set; } = 1.0;
    public bool MonitorSourceEnabled { get; set; }
    public double MonitorSourceGain { get; set; } = 1.0;
    public bool DuckEnabled { get; set; } = true;

    public bool AMuffle { get; set; }
    public bool ARadio { get; set; }
    public bool AWind { get; set; }
    public bool MMuffle { get; set; }
    public bool MRadio { get; set; }
    public bool MWind { get; set; }

    public double ACutoff { get; set; } = 1200;
    public double ARadioDrive { get; set; } = 0.5;
    public double AWindAmount { get; set; } = 0.35;
    public double BCutoff { get; set; } = 1200;
    public double BRadioDrive { get; set; } = 0.5;
    public double BWindAmount { get; set; } = 0.35;

    public List<PlaylistCategory> Categories { get; set; } = new();
    public int ActiveCategory { get; set; }

    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; } = true;

    private static string FilePathOnDisk => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SoundPal",
        "settings.json");

    public static bool Exists => File.Exists(FilePathOnDisk);

    /// <summary>Move settings from the old "AudioMixer" folder on first run after the rename.</summary>
    public static void MigrateLegacy()
    {
        try
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var target = System.IO.Path.Combine(roaming, "SoundPal");
            var legacy = System.IO.Path.Combine(roaming, "AudioMixer");
            if (!Directory.Exists(target) && Directory.Exists(legacy)) Directory.Move(legacy, target);
        }
        catch
        {
            // migration is best effort
        }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePathOnDisk))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePathOnDisk));
                if (settings is not null)
                {
                    if (settings.Categories.Count == 0)
                        settings.Categories.Add(new PlaylistCategory());
                    return settings;
                }
            }
        }
        catch
        {
            // corrupted settings: fall back to defaults
        }

        return new AppSettings { Categories = { new PlaylistCategory() } };
    }

    public void Save()
    {
        try
        {
            var path = FilePathOnDisk;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // never let saving break the app
        }
    }
}
