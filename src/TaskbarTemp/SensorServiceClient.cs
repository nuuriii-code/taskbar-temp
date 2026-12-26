using System.IO;
using System.IO.Pipes;
using System.Text;

namespace TaskbarTemp;

/// <summary>Клиент службы датчиков (именованный канал). Кратковременно подключается на каждый опрос.</summary>
internal sealed class SensorServiceClient : IDisposable
{
    private readonly string _cpuSensor;
    private readonly int _timeoutMs;

    public SensorServiceClient(string cpuSensor = "auto", int timeoutMs = 700)
    {
        _cpuSensor = cpuSensor;
        _timeoutMs = timeoutMs;
    }

    /// <summary>Запрашивает снимок датчиков. null — служба недоступна/ошибка.</summary>
    public Temps? TryRead()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", SensorProtocol.PipeName, PipeDirection.InOut);
            pipe.Connect(_timeoutMs);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            writer.WriteLine(SensorProtocol.Request(_cpuSensor));
            string? line = reader.ReadLine();
            SensorResponse? response = SensorProtocol.ParseResponse(line);
            if (response is { Ok: true, Temps: not null })
                return response.Temps.ToTemps();
            return null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose() { }
}
