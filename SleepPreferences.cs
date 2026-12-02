using System.IO;
using System.Text.Json;

namespace SleepTimer;

internal sealed record SleepPreferences
{
    public int Version { get; init; }
    public bool ScreenOffOnStart { get; init; }
    public int ScreenOffDelaySeconds { get; init; } = 30;
    public bool CloseSpotify { get; init; } = true;
    public bool ShutDown { get; init; } = true;
    public bool StartMinimized { get; init; }
    public bool RememberDuration { get; init; }
    public int LastDurationSeconds { get; init; } = 45 * 60;
    public string Theme { get; init; } = ThemePalette.Classic;
    public bool PlaybackStacked { get; init; }
    public bool TimerHidden { get; init; }
    public bool TimerHiddenBeforeStacking { get; init; }
    public Dictionary<string, int> LyricOffsets { get; init; } = new();

    public static IReadOnlyList<int> DisplayDelays { get; } = [10, 30, 60];
    public const int CurrentVersion = 2;
    public const int MaxDurationSeconds = 99 * 3600 + 59 * 60 + 59;
}

internal sealed class PreferencesStore(string path, string? previousPath = null)
{
    private static readonly string LocalData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static PreferencesStore Local { get; } = new(
        Path.Combine(LocalData, "SleepTimerV2", "settings.json"),
        Path.Combine(LocalData, "SleepTimer", "settings.json"));

    public SleepPreferences Load()
    {
        try
        {
            using var stream = File.OpenRead(previousPath is not null && !File.Exists(path) ? previousPath : path);
            var saved = JsonSerializer.Deserialize<SleepPreferences>(stream) ?? new();
            return saved with
            {
                Version = SleepPreferences.CurrentVersion,
                LyricOffsets = saved.LyricOffsets ?? new(),
                ShutDown = saved.Version < SleepPreferences.CurrentVersion || saved.ShutDown,
                CloseSpotify = saved.Version < SleepPreferences.CurrentVersion || saved.ShutDown || saved.CloseSpotify,
                ScreenOffDelaySeconds = SleepPreferences.DisplayDelays.Contains(saved.ScreenOffDelaySeconds)
                    ? saved.ScreenOffDelaySeconds : 30,
                LastDurationSeconds = Math.Clamp(saved.LastDurationSeconds, 1, SleepPreferences.MaxDurationSeconds)
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new SleepPreferences();
        }
    }

    public void Save(SleepPreferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(preferences with { Version = SleepPreferences.CurrentVersion }));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}
