using System.Runtime.InteropServices;

namespace TaskbarTemp.Service;

/// <summary>
/// Минимальный хост Windows-службы без пакета ServiceController:
/// StartServiceCtrlDispatcher + SetServiceStatus.
/// </summary>
internal static class ServiceHost
{
    private const int SERVICE_WIN32_OWN_PROCESS = 0x10;
    private const int SERVICE_STOPPED = 1;
    private const int SERVICE_START_PENDING = 2;
    private const int SERVICE_RUNNING = 4;
    private const int SERVICE_STOP_PENDING = 3;
    private const int SERVICE_ACCEPT_STOP = 0x1;
    private const int SERVICE_ACCEPT_SHUTDOWN = 0x4;
    private const int SERVICE_CONTROL_STOP = 1;
    private const int SERVICE_CONTROL_SHUTDOWN = 5;
    private const int NO_ERROR = 0;

    private delegate void ServiceMainProc(int argc, IntPtr argv);
    private delegate void ServiceCtrlHandlerProc(int control);

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_TABLE_ENTRY
    {
        public IntPtr Name;
        public ServiceMainProc? Proc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public int ServiceType;
        public int CurrentState;
        public int ControlsAccepted;
        public int Win32ExitCode;
        public int ServiceSpecificExitCode;
        public int CheckPoint;
        public int WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcher(IntPtr lpServiceTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string lpServiceName, ServiceCtrlHandlerProc lpHandlerProc, IntPtr lpContext);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    private static IntPtr _statusHandle;
    private static ServiceCtrlHandlerProc? _handler;
    private static ServiceMainProc? _main;
    private static CancellationTokenSource? _cts;
    private static string _name = SensorProtocol.ServiceName;

    public static bool TryRunAsService(string[] args, Action<CancellationToken> work)
    {
        if (args.Length > 0 && args[0].Equals("--console", StringComparison.OrdinalIgnoreCase))
            return false;

        _cts = new CancellationTokenSource();
        _main = (argc, argv) => RunMain(work);
        _handler = OnControl;

        IntPtr name = Marshal.StringToHGlobalUni(_name);
        IntPtr table = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_TABLE_ENTRY>() * 2);
        try
        {
            var entries = new SERVICE_TABLE_ENTRY[2];
            entries[0].Name = name;
            entries[0].Proc = _main;
            entries[1].Name = IntPtr.Zero;
            entries[1].Proc = null;
            for (int i = 0; i < 2; i++)
                Marshal.StructureToPtr(entries[i], table + i * Marshal.SizeOf<SERVICE_TABLE_ENTRY>(), false);

            return StartServiceCtrlDispatcher(table);
        }
        finally
        {
            Marshal.FreeHGlobal(table);
            Marshal.FreeHGlobal(name);
        }
    }

    private static void RunMain(Action<CancellationToken> work)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx(_name, _handler!, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
            return;

        SetStatus(SERVICE_START_PENDING, 0, 3000);

        try
        {
            SetStatus(SERVICE_RUNNING, SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN, 0);
            var thread = new Thread(() => work(_cts!.Token)) { IsBackground = true, Name = SensorProtocol.ServiceName };
            thread.Start();
            _cts!.Token.WaitHandle.WaitOne();
            SetStatus(SERVICE_STOP_PENDING, 0, 5000);
            thread.Join(4000);
        }
        catch
        {
            // Ошибка не должна валить диспетчер служб.
        }
        finally
        {
            SetStatus(SERVICE_STOPPED, 0, 0);
        }
    }

    private static void OnControl(int control)
    {
        if (control is SERVICE_CONTROL_STOP or SERVICE_CONTROL_SHUTDOWN)
            _cts?.Cancel();
    }

    private static void SetStatus(int state, int accepted, int waitHint)
    {
        if (_statusHandle == IntPtr.Zero)
            return;
        var status = new SERVICE_STATUS
        {
            ServiceType = SERVICE_WIN32_OWN_PROCESS,
            CurrentState = state,
            ControlsAccepted = accepted,
            Win32ExitCode = NO_ERROR,
            WaitHint = waitHint
        };
        SetServiceStatus(_statusHandle, ref status);
    }
}
