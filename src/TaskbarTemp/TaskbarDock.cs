using System.Runtime.InteropServices;
using System.Text;

namespace TaskbarTemp;

internal readonly record struct TaskbarSpot(int AnchorLeft, int TaskbarLeft, int TaskbarTop, int TaskbarHeight, double Scale);

/// <summary>
/// Находит свободное место на панели задач слева от кнопки «^» (скрытые значки).
/// </summary>
internal static class TaskbarDock
{
    private const int QUNS_NOT_PRESENT = 1;
    private const int QUNS_BUSY = 2;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const int QUNS_PRESENTATION_MODE = 4;
    private const int QUNS_ACCEPTS_NOTIFICATIONS = 5;
    private const int QUNS_QUIET_TIME = 6;
    private const int QUNS_APP = 7;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    public static bool TryLocate(out TaskbarSpot spot)
    {
        spot = default;

        // В полноэкранных играх/презентациях виджет прячется, чтобы не мешать.
        // QUNS_BUSY (2) Windows также отдаёт при «Показать рабочий стол» (Win+D)
        // и при пустом рабочем столе после входа в систему — тогда прятаться
        // нельзя, иначе виджет пропадает, пока не откроешь какое-нибудь окно.
        if (SHQueryUserNotificationState(out int state) != 0)
            state = QUNS_ACCEPTS_NOTIFICATIONS;
        if (state is QUNS_NOT_PRESENT or QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE)
            return false;
        if (state == QUNS_BUSY && IsForegroundFullscreenApp())
            return false;

        IntPtr shell = FindWindow("Shell_TrayWnd", null);
        if (shell == IntPtr.Zero || !IsWindowVisible(shell))
            return false;

        if (!GetWindowRect(shell, out RECT tb) || tb.Height <= 0)
            return false;

        // Автоскрытие панели задач: когда она убрана, Windows сдвигает окно
        // Shell_TrayWnd почти целиком за край экрана (IsWindowVisible остаётся true).
        // Прячем виджет вместе с панелью, а при наведении/выезде панели он вернётся.
        IntPtr tbMonitor = MonitorFromWindow(shell, MONITOR_DEFAULTTONEAREST);
        if (tbMonitor != IntPtr.Zero)
        {
            var tmi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(tbMonitor, ref tmi))
            {
                RECT m = tmi.rcMonitor;
                int edge = Math.Max(4, tb.Height / 8);
                bool offBottom = tb.Top >= m.Bottom - edge;
                bool offTop = tb.Bottom <= m.Top + edge;
                bool offRight = tb.Left >= m.Right - edge;
                bool offLeft = tb.Right <= m.Left + edge;
                if (offBottom || offTop || offRight || offLeft)
                    return false;
            }
        }

        // Вертикальная панель задач (слева/справа) — не наш случай.
        if (tb.Width <= tb.Height)
            return false;

        int anchorLeft = tb.Right - tb.Height;

        IntPtr trayNotify = FindWindowEx(shell, IntPtr.Zero, "TrayNotifyWnd", null);
        if (trayNotify != IntPtr.Zero)
        {
            if (GetWindowRect(trayNotify, out RECT tn) && tn.Width > 0)
                anchorLeft = tn.Left;

            // В Windows 10 кнопка «^» — первая видимая кнопка Button в TrayNotifyWnd.
            IntPtr button = FindOverflowButton(trayNotify, tb.Height);
            if (button != IntPtr.Zero && GetWindowRect(button, out RECT br) && br.Width > 0)
                anchorLeft = br.Left;
        }

        int minLeft = Math.Max(40, tb.Height * 2);
        if (anchorLeft < tb.Left + minLeft)
            return false;

        // Масштаб монитора с панелью задач (для сопоставления с DPI окна WPF).
        double scale = 1.0;
        try
        {
            uint dpi = GetDpiForWindow(shell);
            if (dpi >= 72)
                scale = dpi / 96.0;
        }
        catch
        {
            scale = 1.0;
        }

        spot = new TaskbarSpot(anchorLeft, tb.Left, tb.Top, tb.Height, scale);
        return true;
    }

    /// <summary>
    /// Настоящее полноэкранное окно приложения (игра, видео), а не рабочий стол
    /// и не панель задач. Нужно, чтобы не прятать виджет при Win+D/QUNS_BUSY.
    /// </summary>
    private static bool IsForegroundFullscreenApp()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero)
            return false;

        var sb = new StringBuilder(64);
        GetClassName(fg, sb, sb.Capacity);
        string cls = sb.ToString();
        if (cls is "Shell_TrayWnd" or "Progman" or "WorkerW" or "NotifyIconOverflowWindow"
            or "MultitaskingViewFrame" or "ForegroundStaging" or "XamlExplorerHostIslandWindow")
            return false;

        if (!GetWindowRect(fg, out RECT wr))
            return false;
        IntPtr monitor = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
            return false;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref mi))
            return false;

        return wr.Left <= mi.rcMonitor.Left && wr.Top <= mi.rcMonitor.Top
            && wr.Right >= mi.rcMonitor.Right && wr.Bottom >= mi.rcMonitor.Bottom;
    }

    private static IntPtr FindOverflowButton(IntPtr trayNotify, int taskbarHeight)
    {
        IntPtr best = IntPtr.Zero;
        int bestLeft = int.MaxValue;

        EnumChildWindows(trayNotify, (hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd))
                return true;

            var sb = new StringBuilder(64);
            GetClassName(hWnd, sb, sb.Capacity);
            if (!sb.ToString().Equals("Button", StringComparison.Ordinal))
                return true;

            if (!GetWindowRect(hWnd, out RECT r))
                return true;

            int w = r.Width;
            int hgt = r.Height;
            // Кнопка «^» — небольшая, почти во всю высоту панели задач, у левого края трея.
            // Пороги пропорциональны высоте панели, чтобы работать при 125–200 % масштаба.
            int minW = Math.Max(14, taskbarHeight * 3 / 10);
            int maxW = Math.Max(64, taskbarHeight * 3 / 2);
            int minH = taskbarHeight / 2;
            int maxH = taskbarHeight + Math.Max(8, taskbarHeight / 5);
            if (w < minW || w > maxW || hgt < minH || hgt > maxH)
                return true;

            if (r.Left < bestLeft)
            {
                bestLeft = r.Left;
                best = hWnd;
            }

            return true;
        }, IntPtr.Zero);

        return best;
    }
}
