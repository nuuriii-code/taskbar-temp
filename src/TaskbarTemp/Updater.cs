using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace TaskbarTemp;

/// <summary>Описание доступного обновления из update.json в GitHub Releases.</summary>
internal sealed record UpdateInfo(string Version, string Url, string Sha256, long Size, string? Notes);

/// <summary>
/// Проверка и установка обновлений через GitHub Releases:
/// https://github.com/nuuriii-code/taskbar-temp/releases/latest/download/update.json
/// Архив скачивается по HTTPS, сверяется SHA-256, распаковывается в
/// %LOCALAPPDATA%\TaskbarTemp\updates\&lt;версия&gt;\pkg и запускается install.ps1
/// (он сам запросит права администратора для службы и Program Files).
/// </summary>
internal static class Updater
{
    public const string RepoOwner = "nuuriii-code";
    public const string RepoName = "taskbar-temp";
    public const string ManifestUrl =
        "https://github.com/" + RepoOwner + "/" + RepoName + "/releases/latest/download/update.json";

    private static readonly HttpClient Http = CreateClient();

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    public static string DisplayVersion
    {
        get
        {
            Version v = CurrentVersion;
            return v.Build >= 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : $"{v.Major}.{v.Minor}";
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TaskbarTemp-Updater/" + DisplayVersion);
        client.DefaultRequestHeaders.CacheControl =
            new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        return client;
    }

    /// <summary>
    /// Запрашивает update.json. Возвращает описание, если доступна версия новее
    /// текущей; null — если установлена последняя. Ошибки сети/формата — исключение.
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        string url = ManifestUrl + "?t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using HttpResponseMessage response = await Http.GetAsync(url, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Некорректный update.json");

        string versionText = GetString(root, "version").Trim().TrimStart('v', 'V');
        if (!Version.TryParse(versionText, out Version? version))
            throw new InvalidDataException("В update.json не указана версия");
        // Приводим к четырём компонентам (2.1.0 -> 2.1.0.0), чтобы сравнение
        // с версией сборки (AssemblyVersion = 2.1.0.0) было корректным.
        version = new Version(version.Major, version.Minor,
            version.Build >= 0 ? version.Build : 0,
            version.Revision >= 0 ? version.Revision : 0);

        string downloadUrl = GetString(root, "url");
        string sha256 = GetString(root, "sha256").Trim().ToLowerInvariant();
        long size = root.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.TryGetInt64(out long s) ? s : 0;
        string notes = root.TryGetProperty("notes", out JsonElement notesEl) && notesEl.ValueKind == JsonValueKind.String
            ? notesEl.GetString() ?? ""
            : "";

        if (version <= CurrentVersion)
            return null;

        if (!IsAllowedUrl(downloadUrl))
            throw new InvalidDataException("Ссылка на обновление не с GitHub");
        if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("В update.json нет корректной SHA-256");

        string display = version.Build >= 0 ? $"{version.Major}.{version.Minor}.{version.Build}" : version.ToString();
        return new UpdateInfo(display, downloadUrl, sha256, size, notes);
    }

    private static string GetString(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String)
            return el.GetString() ?? "";
        return "";
    }

    private static bool IsAllowedUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttps)
            return false;
        string host = uri.Host.ToLowerInvariant();
        return host == "github.com" || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    public static string UpdatesRoot => Path.Combine(SettingsStore.Folder, "updates");

    /// <summary>Удаляет скачанные архивы и распакованные пакеты прошлых обновлений.</summary>
    public static void CleanupUpdates()
    {
        try
        {
            if (Directory.Exists(UpdatesRoot))
                Directory.Delete(UpdatesRoot, recursive: true);
        }
        catch
        {
            // Папка ещё занята установщиком — не страшно, попробуем в следующий раз.
        }
    }

    /// <summary>Скачивает архив обновления, проверяет SHA-256 и возвращает путь к zip.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<int>? progress, CancellationToken ct = default)
    {
        string folder = Path.Combine(UpdatesRoot, info.Version);
        Directory.CreateDirectory(folder);
        string zipPath = Path.Combine(folder, $"TaskbarTemp-{info.Version}.zip");
        string partPath = zipPath + ".part";
        if (File.Exists(partPath))
            File.Delete(partPath);

        using (HttpResponseMessage response = await Http
                   .GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? info.Size;
            using Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var target = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            byte[] buffer = new byte[81920];
            long done = 0;
            int lastPercent = -1;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                if (total > 0)
                {
                    int percent = (int)Math.Min(100, done * 100 / total);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report(percent);
                    }
                }
            }
        }

        string actual = await ComputeSha256Async(partPath, ct).ConfigureAwait(false);
        if (!string.Equals(actual, info.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(partPath);
            throw new InvalidDataException("Контрольная сумма SHA-256 не совпала");
        }

        if (File.Exists(zipPath))
            File.Delete(zipPath);
        File.Move(partPath, zipPath);
        return zipPath;
    }

    /// <summary>Распаковывает архив и запускает install.ps1 (он сам поднимет UAC).</summary>
    public static void ExtractAndLaunchInstaller(string zipPath, string version)
    {
        string folder = Path.Combine(UpdatesRoot, version);
        string pkg = Path.Combine(folder, "pkg");
        if (Directory.Exists(pkg))
            Directory.Delete(pkg, recursive: true);
        Directory.CreateDirectory(pkg);
        ZipFile.ExtractToDirectory(zipPath, pkg);

        // В архиве установщик лежит рядом с папкой payload\ (в корне или в
        // подпапке вроде TaskbarTemp-2.1.0\): выбираем именно такой install.ps1.
        string? script = Directory.EnumerateFiles(pkg, "install.ps1", SearchOption.AllDirectories)
            .FirstOrDefault(f => Directory.Exists(Path.Combine(Path.GetDirectoryName(f)!, "payload")));
        if (script is null)
            throw new FileNotFoundException("В архиве обновления нет install.ps1 рядом с payload");
        string workDir = Path.GetDirectoryName(script)!;

        string powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = powershell,
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\" -NoPause",
            WorkingDirectory = workDir,
            UseShellExecute = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
        };
        System.Diagnostics.Process.Start(start);
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        using var sha = SHA256.Create();
        byte[] hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
