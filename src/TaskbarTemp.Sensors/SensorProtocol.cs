using System.Text.Json;

namespace TaskbarTemp;

/// <summary>
/// Протокол между службой датчиков (TaskbarTempService) и виджетом.
/// Один запрос — одна строка JSON, один ответ — одна строка JSON,
/// разделитель строк — «\n». Именованный канал: \\.\pipe\TaskbarTempSensors.
/// </summary>
public static class SensorProtocol
{
    public const string PipeName = "TaskbarTempSensors";
    public const string ServiceName = "TaskbarTempSensors";
    public const string ServiceDisplayName = "TaskbarTemp: датчики температур";

    public const int ProtocolVersion = 1;

    public static string Request(string sensorChoice = "auto") =>
        JsonSerializer.Serialize(new SensorRequest(ProtocolVersion, sensorChoice));

    public static SensorRequest? ParseRequest(string? line)
    {
        try
        {
            return string.IsNullOrWhiteSpace(line) ? null : JsonSerializer.Deserialize<SensorRequest>(line);
        }
        catch
        {
            return null;
        }
    }

    public static string Response(SensorResponse response) => JsonSerializer.Serialize(response);

    public static SensorResponse? ParseResponse(string? line)
    {
        try
        {
            return string.IsNullOrWhiteSpace(line) ? null : JsonSerializer.Deserialize<SensorResponse>(line);
        }
        catch
        {
            return null;
        }
    }
}

public sealed record SensorRequest(int Version, string CpuSensor);

public sealed class SensorResponse
{
    public int Version { get; set; } = SensorProtocol.ProtocolVersion;
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public SensorSnapshot? Temps { get; set; }
}

/// <summary>Сериализуемый снимок датчиков (плоский, чтобы жить в отдельной сборке).</summary>
public sealed class SensorSnapshot
{
    public double? Cpu { get; set; }
    public double? Gpu { get; set; }
    public double? CpuLoad { get; set; }
    public double? CpuClock { get; set; }
    public double? CpuPower { get; set; }
    public double? CpuCcd { get; set; }
    public double? GpuLoad { get; set; }
    public double? GpuClock { get; set; }
    public double? GpuHotSpot { get; set; }
    public double? GpuFan { get; set; }
    public double? GpuPower { get; set; }
    public double? GpuMemUsed { get; set; }
    public double? GpuMemTotal { get; set; }
    public double? RamUsed { get; set; }
    public double? RamTotal { get; set; }
    public double? RamPercent { get; set; }
    public string? CpuName { get; set; }
    public string? GpuName { get; set; }

    public static SensorSnapshot From(Temps t) => new()
    {
        Cpu = t.Cpu, Gpu = t.Gpu,
        CpuLoad = t.CpuLoad, CpuClock = t.CpuClock, CpuPower = t.CpuPower, CpuCcd = t.CpuCcd,
        GpuLoad = t.GpuLoad, GpuClock = t.GpuClock, GpuHotSpot = t.GpuHotSpot,
        GpuFan = t.GpuFan, GpuPower = t.GpuPower, GpuMemUsed = t.GpuMemUsed, GpuMemTotal = t.GpuMemTotal,
        RamUsed = t.RamUsed, RamTotal = t.RamTotal, RamPercent = t.RamPercent,
        CpuName = t.CpuName, GpuName = t.GpuName
    };

    public Temps ToTemps() => new(
        Cpu, Gpu, CpuLoad, CpuClock, CpuPower, CpuCcd, GpuLoad, GpuClock, GpuHotSpot,
        GpuFan, GpuPower, GpuMemUsed, GpuMemTotal, RamUsed, RamTotal, RamPercent, CpuName, GpuName);
}
