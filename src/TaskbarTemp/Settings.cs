using System.IO;
using System.Text.Json;

namespace TaskbarTemp;

/// <summary>
/// Пользовательские настройки виджета. Хранятся в
/// %LOCALAPPDATA%\TaskbarTemp\settings.json (папка программы в Program Files
/// только для чтения). Значения при загрузке проверяются и ограничиваются.
/// </summary>
internal sealed class AppSettings
{
    public bool ShowCpu { get; set; } = true;
    public bool ShowGpu { get; set; } = true;
    public string CpuSensor { get; set; } = "auto";
    public int CpuWarn { get; set; } = 55;
    public int CpuHot { get; set; } = 72;
    public int CpuCritical { get; set; } = 85;
    public int GpuWarn { get; set; } = 60;
    public int GpuHot { get; set; } = 75;
    public int GpuCritical { get; set; } = 85;
    public int PollMs { get; set; } = 1000;
    public bool Compact { get; set; } = false;
    public bool OverheatAlerts { get; set; } = true;
    public bool ShowPlate { get; set; } = true;
    public bool CheckUpdatesOnStart { get; set; } = true;

    public void Normalize()
    {
        if (!ShowCpu && !ShowGpu)
            ShowCpu = true;

        CpuSensor = CpuSensor?.Trim().ToLowerInvariant() switch
        {
            "tctl" => "tctl",
            "ccd1" => "ccd1",
            _ => "auto"
        };

        CpuWarn = Math.Clamp(CpuWarn, 30, 90);
        CpuHot = Math.Clamp(CpuHot, CpuWarn + 1, 100);
        CpuCritical = Math.Clamp(CpuCritical, CpuHot + 1, 110);

        GpuWarn = Math.Clamp(GpuWarn, 30, 90);
        GpuHot = Math.Clamp(GpuHot, GpuWarn + 1, 100);
        GpuCritical = Math.Clamp(GpuCritical, GpuHot + 1, 110);

        PollMs = Math.Clamp(PollMs, 500, 2000);
    }
}

internal static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskbarTemp");

    public static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
                if (loaded is not null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch
        {
            // Битый или недоступный файл настроек — используем значения по умолчанию.
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            settings.Normalize();
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
        }
        catch
        {
            // Ошибка записи настроек не должна ломать виджет.
        }
    }
}
