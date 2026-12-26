using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.KernelDriver;

namespace TaskbarTemp;

/// <summary>
/// Полный снимок датчиков: температуры на плашку + подробности для карточки.
/// Все значения, кроме строк с именами, — «сырые» (°C, %, МГц, Вт, байты).
/// </summary>
public readonly record struct Temps(
    double? Cpu,
    double? Gpu,
    double? CpuLoad = null,
    double? CpuClock = null,
    double? CpuPower = null,
    double? CpuCcd = null,
    double? GpuLoad = null,
    double? GpuClock = null,
    double? GpuHotSpot = null,
    double? GpuFan = null,
    double? GpuPower = null,
    double? GpuMemUsed = null,
    double? GpuMemTotal = null,
    double? RamUsed = null,
    double? RamTotal = null,
    double? RamPercent = null,
    string? CpuName = null,
    string? GpuName = null);

/// <summary>
/// Читает датчики процессора, видеокарты и памяти через LibreHardwareMonitor.
/// Для Ryzen используется драйвер PawnIO (он установлен в системе).
/// Все вызовы должны идти из одного потока.
/// </summary>
public sealed class TempReader : IDisposable
{
    private readonly Computer _computer;
    private readonly bool _preferCcd1;
    private ISensor? _cpuSensor;
    private ISensor? _gpuSensor;
    private ISensor? _cpuLoad;
    private ISensor? _cpuClock;
    private ISensor? _cpuPower;
    private ISensor? _cpuCcd;
    private ISensor? _gpuLoad;
    private ISensor? _gpuClock;
    private ISensor? _gpuHotSpot;
    private ISensor? _gpuFan;
    private ISensor? _gpuPower;
    private ISensor? _gpuMemUsed;
    private ISensor? _gpuMemTotal;
    private ISensor? _ramUsed;
    private ISensor? _ramAvailable;
    private ISensor? _ramPercent;
    private ISensor? _ramTotal;
    private string? _cpuName;
    private string? _gpuName;

    public TempReader(string cpuSensor = "auto")
    {
        _preferCcd1 = cpuSensor == "ccd1";
        HardwareDriver.Kind = HardwareDriverKind.PawnIo;
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true
        };
        _computer.Open();
        PickSensors();
    }

    private static bool IsGpu(HardwareType type) =>
        type is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;

    private void PickSensors()
    {
        foreach (IHardware hw in _computer.Hardware)
        {
            try { hw.Update(); }
            catch { /* отдельный датчик может не отвечать */ }

            if (hw.HardwareType == HardwareType.Cpu)
            {
                _cpuName ??= hw.Name;
                _cpuSensor ??= FindCpuSensor(hw);
                _cpuLoad ??= Sensor(hw, SensorType.Load, "CPU Total");
                _cpuClock ??= Sensor(hw, SensorType.Clock, "Cores (Average)")
                    ?? Sensor(hw, SensorType.Clock, "Core #1");
                _cpuPower ??= Sensor(hw, SensorType.Power, "Package");
                _cpuCcd ??= hw.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Temperature
                    && s.Name.Contains("CCD1", StringComparison.OrdinalIgnoreCase));
            }
            else if (IsGpu(hw.HardwareType))
            {
                if (_gpuSensor is not null)
                    continue;
                _gpuName ??= hw.Name;
                _gpuSensor ??= FindGpuSensor(hw);
                _gpuLoad ??= Sensor(hw, SensorType.Load, "GPU Core");
                _gpuClock ??= Sensor(hw, SensorType.Clock, "GPU Core");
                _gpuHotSpot ??= Sensor(hw, SensorType.Temperature, "GPU Hot Spot");
                _gpuFan ??= Sensor(hw, SensorType.Control, "GPU Fan")
                    ?? Sensor(hw, SensorType.Fan, "GPU Fan")
                    ?? Sensor(hw, SensorType.Fan, "GPU");
                // Имена датчиков мощности в LibreHardwareMonitor:
                // NVIDIA — «GPU Package» (NVML) / «GPU Power», «GPU Board Power» (NVAPI);
                // AMD — «GPU Package» (Total/ASIC/Board) и «GPU PPT»;
                // Intel iGPU — «GPU Power» / «GPU Package». Берём первый ненулевой.
                _gpuPower ??= Sensor(hw, SensorType.Power, "GPU Package")
                    ?? Sensor(hw, SensorType.Power, "GPU Power")
                    ?? Sensor(hw, SensorType.Power, "GPU Board Power")
                    ?? Sensor(hw, SensorType.Power, "GPU PPT")
                    ?? FirstPowerSensor(hw);
                _gpuMemUsed ??= Sensor(hw, SensorType.Data, "D3D Dedicated Memory Used")
                    ?? Sensor(hw, SensorType.Data, "GPU Memory Used");
                _gpuMemTotal ??= Sensor(hw, SensorType.Data, "GPU Memory Total");
            }
            else if (hw.HardwareType == HardwareType.Memory)
            {
                bool virtualMem = hw.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
                if (virtualMem)
                    continue;
                ISensor? used = Sensor(hw, SensorType.Data, "Memory Used");
                ISensor? total = Sensor(hw, SensorType.Data, "Memory Total");
                ISensor? avail = Sensor(hw, SensorType.Data, "Memory Available");
                ISensor? load = Sensor(hw, SensorType.Load, "Memory");
                if (used is not null || avail is not null)
                {
                    _ramUsed ??= used;
                    _ramAvailable ??= avail;
                    _ramPercent ??= load;
                    _ramTotal ??= total;
                }
            }
        }
    }

    private static ISensor? Sensor(IHardware hw, SensorType type, string name) =>
        hw.Sensors.FirstOrDefault(s => s.SensorType == type
            && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private ISensor? FindCpuSensor(IHardware hw)
    {
        var temps = hw.Sensors.Where(s => s.SensorType == SensorType.Temperature).ToList();
        ISensor? tctl = temps.FirstOrDefault(s => s.Name.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase));
        ISensor? ccd1 = temps.FirstOrDefault(s => s.Name.Contains("CCD1", StringComparison.OrdinalIgnoreCase));

        if (_preferCcd1)
            return ccd1 ?? tctl ?? FindDefaultCpuSensor(temps);
        return tctl ?? ccd1 ?? FindDefaultCpuSensor(temps);
    }

    private static ISensor? FindDefaultCpuSensor(List<ISensor> temps) =>
        temps.FirstOrDefault(s => s.Name.Contains("Tdie", StringComparison.OrdinalIgnoreCase))
        ?? temps.FirstOrDefault(s => s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
        ?? temps.FirstOrDefault();

    private static ISensor? FindGpuSensor(IHardware hw)
    {
        var temps = hw.Sensors.Where(s => s.SensorType == SensorType.Temperature).ToList();
        return temps.FirstOrDefault(s => s.Name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase))
            ?? temps.FirstOrDefault();
    }

    private static ISensor? FirstPowerSensor(IHardware hw) =>
        hw.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Power
            && !s.Name.Contains("Limit", StringComparison.OrdinalIgnoreCase));

    public Temps Read()
    {
        if (_cpuSensor is null || _gpuSensor is null)
            PickSensors();

        foreach (IHardware hw in _computer.Hardware)
        {
            if (hw.HardwareType is HardwareType.Cpu or HardwareType.GpuNvidia or HardwareType.GpuAmd
                or HardwareType.GpuIntel or HardwareType.Memory)
            {
                try { hw.Update(); }
                catch { /* пропускаем сбойное обновление */ }
            }
        }

        double? ramUsed = ReadData(_ramUsed);
        double? ramAvail = ReadData(_ramAvailable);
        double? ramTotal = ReadData(_ramTotal);
        if (ramTotal is null && ramUsed is not null && ramAvail is not null)
            ramTotal = ramUsed + ramAvail;

        return new Temps(
            Cpu: ReadTemperature(_cpuSensor),
            Gpu: ReadTemperature(_gpuSensor),
            CpuLoad: ReadPercent(_cpuLoad),
            CpuClock: ReadPositive(_cpuClock, 8000),
            CpuPower: ReadPositive(_cpuPower, 500),
            CpuCcd: ReadTemperature(_cpuCcd),
            GpuLoad: ReadPercent(_gpuLoad),
            GpuClock: ReadPositive(_gpuClock, 6000),
            GpuHotSpot: ReadTemperature(_gpuHotSpot),
            GpuFan: ReadPositive(_gpuFan, 20000),
            GpuPower: ReadPositive(_gpuPower, 1000),
            GpuMemUsed: ReadData(_gpuMemUsed),
            GpuMemTotal: ReadData(_gpuMemTotal),
            RamUsed: ramUsed,
            RamTotal: ramTotal,
            RamPercent: ReadPercent(_ramPercent),
            CpuName: _cpuName,
            GpuName: _gpuName);
    }

    private static double? ReadTemperature(ISensor? sensor)
    {
        double? value = sensor?.Value;
        if (value is not double v || !double.IsFinite(v) || v <= 0 || v > 130)
            return null;
        return v;
    }

    private static double? ReadPercent(ISensor? sensor)
    {
        double? value = sensor?.Value;
        if (value is not double v || !double.IsFinite(v) || v < 0 || v > 100.5)
            return null;
        return v;
    }

    private static double? ReadPositive(ISensor? sensor, double max)
    {
        double? value = sensor?.Value;
        if (value is not double v || !double.IsFinite(v) || v <= 0 || v > max)
            return null;
        return v;
    }

    private static double? ReadData(ISensor? sensor)
    {
        double? value = sensor?.Value;
        if (value is not double v || !double.IsFinite(v) || v < 0)
            return null;
        return v;
    }

    public void Dispose()
    {
        try { _computer.Close(); } catch { }
    }
}
