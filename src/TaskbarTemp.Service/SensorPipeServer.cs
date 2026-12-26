using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace TaskbarTemp.Service;

/// <summary>
/// Служба датчиков: работает от LocalSystem (Session 0), читает температуры
/// процессора/видеокарты/памяти через LibreHardwareMonitor + PawnIO и отдаёт
/// их виджету по именованному каналу. Виджету права администратора не нужны.
/// </summary>
internal sealed class SensorPipeServer
{
    private TempReader? _reader;
    private string? _readerChoice;
    private readonly object _gate = new();

    public void Run(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                pipe.WaitForConnectionAsync(ct).GetAwaiter().GetResult();
                Serve(pipe, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Клиент отвалился или канал пересоздан — ждём следующий.
                Thread.Sleep(50);
            }
            finally
            {
                try { pipe?.Dispose(); } catch { }
            }
        }

        lock (_gate)
        {
            _reader?.Dispose();
            _reader = null;
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            SensorProtocol.PipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.None, 0, 0, security);
    }

    private void Serve(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
        string? line;
        while (!ct.IsCancellationRequested && (line = reader.ReadLine()) is not null)
        {
            SensorResponse response = Handle(line);
            try
            {
                writer.WriteLine(SensorProtocol.Response(response));
            }
            catch
            {
                break;
            }
        }
    }

    private SensorResponse Handle(string line)
    {
        SensorRequest? request = SensorProtocol.ParseRequest(line);
        if (request is null)
            return new SensorResponse { Ok = false, Error = "bad request" };
        if (request.Version != SensorProtocol.ProtocolVersion)
            return new SensorResponse { Ok = false, Error = "version mismatch" };

        string choice = request.CpuSensor is "tctl" or "ccd1" ? request.CpuSensor : "auto";
        lock (_gate)
        {
            try
            {
                if (_reader is null || _readerChoice != choice)
                {
                    _reader?.Dispose();
                    _reader = new TempReader(choice);
                    _readerChoice = choice;
                }

                Temps temps = _reader.Read();
                return new SensorResponse { Ok = true, Temps = SensorSnapshot.From(temps) };
            }
            catch (Exception e)
            {
                try { _reader?.Dispose(); } catch { }
                _reader = null;
                _readerChoice = null;
                return new SensorResponse { Ok = false, Error = e.Message };
            }
        }
    }
}
