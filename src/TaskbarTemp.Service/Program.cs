using TaskbarTemp.Service;

namespace TaskbarTemp.Service;

internal static class Program
{
    private static int Main(string[] args)
    {
        var server = new SensorPipeServer();

        if (args.Length > 0 && args[0].Equals("--console", StringComparison.OrdinalIgnoreCase))
        {
            // Консольный режим для отладки: запускать от администратора.
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            server.Run(cts.Token);
            return 0;
        }

        if (!ServiceHost.TryRunAsService(args, token => server.Run(token)))
        {
            // Не запущен как служба (например, двойной клик) — сообщаем и выходим.
            try { Console.Error.WriteLine("TaskbarTempService: service is not installed."); } catch { }
            return 2;
        }

        return 0;
    }
}
