using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TaskbarTemp;

public partial class MainWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080;

    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int MA_ACTIVATE = 1;
    private const int MA_NOACTIVATE = 3;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOOWNERZORDER = 0x0200;

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private static readonly Duration ColorFade = new(TimeSpan.FromMilliseconds(350));
    private static readonly Duration MoveSlide = new(TimeSpan.FromMilliseconds(180));

    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    private readonly DispatcherTimer _dockTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly AppSettings _settings;
    private CancellationTokenSource? _sensorsCts;
    private IntPtr _hwnd;
    private IntPtr _winEventHook;
    private WinEventDelegate? _winEventDelegate;
    private bool _visible;
    private int _lastX = int.MinValue;
    private int _lastY = int.MinValue;
    private Temps _lastTemps;
    private bool _hasTemps;
    private bool _closing;
    private bool _cardOpen;
    private DateTime _cardClosedUtc;
    private bool _overheatActive;
    private string _overheatReason = "";
    private DateTime _overheatSinceUtc;
    private DateTime _lastAlertUtc = DateTime.MinValue;
    private static readonly TimeSpan OverheatHold = TimeSpan.FromSeconds(5);
    private System.Windows.Forms.NotifyIcon? _tray;
    private bool _trayDisposed;
    private bool _usingService;
    private int _serviceFailures;
    private readonly System.Windows.Forms.ToolStripMenuItem _trayShowItem = new("Показать плашку");
    private readonly System.Windows.Forms.ToolStripMenuItem _traySettingsItem = new("Настройки...");
    private readonly List<GraphSample> _history = new();
    private static readonly TimeSpan HistorySpan = TimeSpan.FromMinutes(5);
    private DateTime _lastHistoryUtc;
    private bool _updateBusy;
    private readonly SolidColorBrush _cpuTextBrush = new(TempPalette.Muted);
    private readonly SolidColorBrush _cpuDotBrush = new(TempPalette.Muted);
    private readonly SolidColorBrush _gpuTextBrush = new(TempPalette.Muted);
    private readonly SolidColorBrush _gpuDotBrush = new(TempPalette.Muted);

    private readonly record struct GraphSample(DateTime TimeUtc, double? Cpu, double? Gpu);

    public MainWindow()
    {
        InitializeComponent();
        _settings = SettingsStore.Load();

        // Отмечаем пункты с подменю, чтобы в шаблоне показать стрелку «›».
        foreach (MenuItem top in Menu.Items.OfType<MenuItem>())
        {
            if (top.HasItems)
            {
                top.Tag = "__sub";
                foreach (MenuItem sub in top.Items.OfType<MenuItem>())
                {
                    if (sub.HasItems)
                        sub.Tag = "__sub";
                }
            }
        }

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;

        long exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        exStyle |= WS_EX_TOOLWINDOW;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(exStyle));

        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Левый клик не забирает фокус у активного приложения, правый — открывает меню.
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            int mouseMsg = (int)(wParam.ToInt64() & 0xFFFF);
            return new IntPtr(mouseMsg == WM_RBUTTONDOWN ? MA_ACTIVATE : MA_NOACTIVATE);
        }

        return IntPtr.Zero;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyVisualSettings();
        UpdateMenuChecks();
        InitTray();

        _dockTimer.Tick += (_, _) => UpdatePosition();
        _dockTimer.Start();

        // Панель задач при клике по «^» поднимает себя поверх виджета.
        // Событие смены активного окна возвращает плашку наверх сразу, без мигания.
        _winEventDelegate = OnForegroundChanged;
        _winEventHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _winEventDelegate, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

        UpdatePosition();
        StartSensors();

        // Чистим скачанные архивы прошлых обновлений (установщик уже отработал).
        Updater.CleanupUpdates();

        // Тихая проверка обновлений при старте: если есть новая версия и включено
        // «Автообновление», скачиваем и запускаем установщик без лишних вопросов.
        CheckForUpdates(silent: true);
    }

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject,
        int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (eventType != EVENT_SYSTEM_FOREGROUND || _closing || !_visible)
            return;
        if (!IsTaskbarWindow(hwnd))
            return;

        // Панель задач может поднять себя поверх виджета чуть позже смены фокуса,
        // поэтому поднимаем сразу и перепроверяем через короткие задержки.
        RaiseAboveTaskbar();
        ScheduleEnsureAboveTaskbar(20);
        ScheduleEnsureAboveTaskbar(60);
        ScheduleEnsureAboveTaskbar(150);
        ScheduleEnsureAboveTaskbar(300);
    }

    private void ScheduleEnsureAboveTaskbar(int delayMs)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        timer.Tick += (sender, _) =>
        {
            ((DispatcherTimer)sender!).Stop();
            EnsureAboveTaskbar();
        };
        timer.Start();
    }

    private static bool IsTaskbarWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;

        var sb = new StringBuilder(64);
        GetClassName(hwnd, sb, sb.Capacity);
        string cls = sb.ToString();
        return cls is "Shell_TrayWnd" or "NotifyIconOverflowWindow";
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closing = true;
        _dockTimer.Stop();
        if (_winEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }
        _winEventDelegate = null;
        _sensorsCts?.Cancel();
        _sensorsCts?.Dispose();
        DisposeTray();
    }

    private void UpdatePosition()
    {
        if (_closing || _hwnd == IntPtr.Zero)
            return;

        // Плашка явно скрыта пользователем через трей — окно не показываем.
        if (!_settings.ShowPlate)
        {
            HideFromTaskbar();
            return;
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(this);

        if (!TaskbarDock.TryLocate(out TaskbarSpot spot))
        {
            HideFromTaskbar();
            return;
        }

        // Размер плашки считаем по масштабу монитора, на котором живёт панель задач.
        // Это важно, когда панель на втором мониторе с другим масштабом (125 %/150 %).
        double scale = spot.Scale > 0 ? spot.Scale : dpi.DpiScaleX;
        int w = (int)Math.Ceiling(ActualWidth * scale);
        int h = (int)Math.Ceiling(ActualHeight * scale);
        if (w <= 0 || h <= 0)
        {
            HideFromTaskbar();
            return;
        }

        const int gap = 6;
        int gapPx = (int)Math.Round(gap * scale);
        int targetX = spot.AnchorLeft - w - gapPx;
        int targetY = spot.TaskbarTop + (spot.TaskbarHeight - h) / 2;

        if (targetX < spot.TaskbarLeft + (int)Math.Round(4 * scale))
        {
            HideFromTaskbar();
            return;
        }

        if (!_visible)
        {
            // Появление (или возврат из скрытого состояния) — строго поверх панели задач.
            SetWindowPos(_hwnd, HWND_TOPMOST, targetX, targetY, 0, 0,
                SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
            _visible = true;
            _lastX = targetX;
            _lastY = targetY;
            // Синхронизируем WPF-свойства с реальной позицией окна, иначе следующая
            // плавная анимация поедет от стартовой (-10000).
            BeginAnimation(LeftProperty, null);
            BeginAnimation(TopProperty, null);
            Left = targetX / dpi.DpiScaleX;
            Top = targetY / dpi.DpiScaleY;
            return;
        }

        // Если окно и панель задач на одной шкале DPI — двигаем плавно через WPF
        // (Left/Top в DIP). Если шкалы разные (другой монитор / масштаб) — задаём
        // физические координаты напрямую через SetWindowPos, без пересчёта WPF.
        bool sameScale = Math.Abs(scale - dpi.DpiScaleX) < 0.01;
        if (!sameScale)
        {
            if (targetX != _lastX || targetY != _lastY)
            {
                SetWindowPos(_hwnd, IntPtr.Zero, targetX, targetY, 0, 0,
                    SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOOWNERZORDER);
            }
            _lastX = targetX;
            _lastY = targetY;
            EnsureAboveTaskbar();
            return;
        }

        // Плавный переезд на новое место: подменяем SetWindowPos на анимацию Left/Top.
        double targetLeft = targetX / dpi.DpiScaleX;
        double targetTop = targetY / dpi.DpiScaleY;
        if (Math.Abs(targetLeft - Left) > 0.5)
        {
            BeginAnimation(LeftProperty, new DoubleAnimation(Left, targetLeft, MoveSlide)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        if (Math.Abs(targetTop - Top) > 0.5)
        {
            BeginAnimation(TopProperty, new DoubleAnimation(Top, targetTop, MoveSlide)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        _lastX = targetX;
        _lastY = targetY;

        // Позицию меняем без перестановки в z-порядке: иначе плашка залезала бы
        // поверх собственного меню и подсказки.
        EnsureAboveTaskbar();
    }

    private void RaiseAboveTaskbar()
    {
        if (_closing || _hwnd == IntPtr.Zero || !_visible)
            return;

        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    private void EnsureAboveTaskbar()
    {
        if (_closing || _hwnd == IntPtr.Zero || !_visible)
            return;

        // Проверяем точку у левого края плашки: если её перекрыл чужой процесс
        // (панель задач или другой topmost), поднимаем виджет обратно.
        IntPtr top = WindowFromPoint(new POINT { X = _lastX + 12, Y = _lastY + 13 });
        if (top == IntPtr.Zero || top == _hwnd)
            return;

        GetWindowThreadProcessId(top, out uint pid);
        if (pid == (uint)Environment.ProcessId)
            return; // Своё меню/подсказка — они должны оставаться поверх плашки.

        RaiseAboveTaskbar();
    }

    private void HideFromTaskbar()
    {
        if (_visible && _hwnd != IntPtr.Zero)
            ShowWindow(_hwnd, SW_HIDE);
        _visible = false;
        _lastX = int.MinValue;
        _lastY = int.MinValue;
        if (_cardOpen)
            CardPopup.IsOpen = false;
    }

    private void StartSensors()
    {
        _sensorsCts?.Cancel();
        _sensorsCts?.Dispose();
        _sensorsCts = new CancellationTokenSource();
        CancellationToken ct = _sensorsCts.Token;
        int pollMs = _settings.PollMs;
        string sensorChoice = _settings.CpuSensor;

        _ = Task.Run(async () =>
        {
            // Основной путь: служба датчиков TaskbarTempSensors (именованный канал),
            // виджету права администратора не нужны.
            var service = new SensorServiceClient(sensorChoice, timeoutMs: 700);

            // Резерв: если служба не установлена/не запущена, а виджет запущен от
            // администратора — читаем датчики сами (как раньше).
            TempReader? reader = null;
            bool canReadLocally = IsElevated();
            int serviceFailures = 0;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    Temps temps;
                    bool fromService = false;
                    if (service.TryRead() is Temps viaService)
                    {
                        temps = viaService;
                        fromService = true;
                        serviceFailures = 0;
                    }
                    else
                    {
                        serviceFailures++;
                        if (canReadLocally)
                        {
                            try
                            {
                                reader ??= TryCreateReader(sensorChoice);
                                temps = reader is not null ? reader.Read() : default;
                            }
                            catch
                            {
                                temps = default;
                            }
                        }
                        else
                        {
                            temps = default;
                        }
                    }

                    bool usingServiceNow = fromService;
                    int failures = serviceFailures;
                    _ = Dispatcher.BeginInvoke(() => ApplyTemps(temps, usingServiceNow, failures));

                    try
                    {
                        await Task.Delay(pollMs, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                reader?.Dispose();
            }
        }, ct);

        static TempReader? TryCreateReader(string sensorChoice)
        {
            try { return new TempReader(sensorChoice); }
            catch { return null; }
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private void ApplyTemps(Temps temps, bool fromService, int serviceFailures)
    {
        if (_closing)
            return;
        bool sensorStateChanged = _usingService != fromService
            || (_serviceFailures > 3) != (serviceFailures > 3);
        _usingService = fromService;
        _serviceFailures = serviceFailures;
        if (sensorStateChanged)
            UpdateMenuChecks();
        _lastTemps = temps;
        _hasTemps = true;

        AddHistory(temps);
        UpdatePlate(temps);
        UpdateCard(temps);
        UpdateTrayText(temps);
        UpdateOverheat(temps);
    }

    private void UpdatePlate(Temps temps)
    {
        (string cpuText, Color cpuColor) = FormatColor(temps.Cpu,
            _settings.CpuWarn, _settings.CpuHot, _settings.CpuCritical);
        (string gpuText, Color gpuColor) = FormatColor(temps.Gpu,
            _settings.GpuWarn, _settings.GpuHot, _settings.GpuCritical);

        CpuValue.Text = cpuText;
        GpuValue.Text = gpuText;

        // Плавная смена цвета: анимируем и Foreground текста, и Fill точки.
        CpuValue.Foreground = _cpuTextBrush;
        CpuDot.Fill = _cpuDotBrush;
        CpuIcon.Stroke = _cpuDotBrush;
        GpuValue.Foreground = _gpuTextBrush;
        GpuDot.Fill = _gpuDotBrush;
        GpuIcon.Stroke = _gpuDotBrush;
        AnimateBrush(_cpuTextBrush, cpuColor);
        AnimateBrush(_cpuDotBrush, cpuColor);
        AnimateBrush(_gpuTextBrush, gpuColor);
        AnimateBrush(_gpuDotBrush, gpuColor);

        string cpuHelp = temps.Cpu is double c ? $"{Math.Round(c)} °C" : "нет данных";
        string gpuHelp = temps.Gpu is double g ? $"{Math.Round(g)} °C" : "нет данных";
        Root.ToolTip = $"Процессор (CPU): {cpuHelp}\nВидеокарта (GPU): {gpuHelp}\n\nЛевый клик — подробности, правый — настройки";
    }

    private void UpdateCard(Temps temps)
    {
        if (!_cardOpen)
            return;

        (string cpuText, Color cpuColor) = FormatColor(temps.Cpu,
            _settings.CpuWarn, _settings.CpuHot, _settings.CpuCritical);
        (string gpuText, Color gpuColor) = FormatColor(temps.Gpu,
            _settings.GpuWarn, _settings.GpuHot, _settings.GpuCritical);

        CardCpuTemp.Text = cpuText;
        CardCpuTemp.Foreground = TempPalette.Brush(cpuColor);
        CardCpuDot.Fill = TempPalette.Brush(cpuColor);
        CardGpuTemp.Text = gpuText;
        CardGpuTemp.Foreground = TempPalette.Brush(gpuColor);
        CardGpuDot.Fill = TempPalette.Brush(gpuColor);

        CardCpuName.Text = temps.CpuName ?? "Процессор";
        CardGpuName.Text = temps.GpuName ?? "Видеокарта";

        SetRow(CardCpuLoadRow, CardCpuLoad, TempPalette.FormatPercent(temps.CpuLoad));
        SetRow(CardCpuClockRow, CardCpuClock, TempPalette.FormatClock(temps.CpuClock));
        SetRow(CardCpuPowerRow, CardCpuPower, TempPalette.FormatWatts(temps.CpuPower));
        SetRow(CardCpuCcdRow, CardCpuCcd, temps.CpuCcd is double ccd ? $"{Math.Round(ccd)}°" : "—");

        SetRow(CardGpuLoadRow, CardGpuLoad, TempPalette.FormatPercent(temps.GpuLoad));
        SetRow(CardGpuClockRow, CardGpuClock, TempPalette.FormatClock(temps.GpuClock));
        SetRow(CardGpuHotRow, CardGpuHot, temps.GpuHotSpot is double hot ? $"{Math.Round(hot)}°" : "—");
        SetRow(CardGpuFanRow, CardGpuFan, TempPalette.FormatFan(temps.GpuFan));
        SetRow(CardGpuVramRow, CardGpuVram, FormatMemory(temps.GpuMemUsed, temps.GpuMemTotal));
        SetRow(CardGpuPowerRow, CardGpuPower, TempPalette.FormatWatts(temps.GpuPower));

        string ram = "—";
        if (temps.RamPercent is double pct)
            ram = $"{Math.Round(pct)}%";
        if (temps.RamUsed is double used && temps.RamTotal is double total && total > 0)
        {
            string gb = $"{TempPalette.FormatGb(used)} / {TempPalette.FormatGb(total)} ГБ";
            ram = ram == "—" ? gb : $"{ram} · {gb}";
        }
        CardRam.Text = ram;

        UpdateGraph();
    }

    private const double GraphWidth = 238;
    private const double GraphHeight = 64;

    private void AddHistory(Temps temps)
    {
        DateTime now = DateTime.UtcNow;
        // Пишем не чаще раза в секунду, даже если опрос 0,5 с.
        if (_history.Count > 0 && (now - _lastHistoryUtc).TotalMilliseconds < 900)
        {
            GraphSample last = _history[^1];
            _history[^1] = last with { Cpu = temps.Cpu ?? last.Cpu, Gpu = temps.Gpu ?? last.Gpu };
            return;
        }

        _lastHistoryUtc = now;
        _history.Add(new GraphSample(now, temps.Cpu, temps.Gpu));
        DateTime cutoff = now - HistorySpan;
        while (_history.Count > 0 && _history[0].TimeUtc < cutoff)
            _history.RemoveAt(0);
        if (_history.Count > 600)
            _history.RemoveRange(0, _history.Count - 600);
    }

    /// <summary>
    /// Рисует график температур за последние 5 минут: CPU (мятный) и GPU (голубой).
    /// Ось Y — 0…100 °C, ось X — 5 минут.
    /// </summary>
    private void UpdateGraph()
    {
        if (_history.Count == 0)
            return;

        DateTime now = DateTime.UtcNow;
        DateTime start = now - HistorySpan;
        double maxTemp = 100;
        double minTemp = 0;
        double? cpuMax = null, gpuMax = null, cpuMin = null, gpuMin = null;
        foreach (GraphSample s in _history)
        {
            if (s.Cpu is double c) { cpuMax = Math.Max(cpuMax ?? c, c); cpuMin = Math.Min(cpuMin ?? c, c); }
            if (s.Gpu is double g) { gpuMax = Math.Max(gpuMax ?? g, g); gpuMin = Math.Min(gpuMin ?? g, g); }
        }
        GraphMaxLabel.Text = $"{maxTemp:0}°";
        GraphMinLabel.Text = $"{minTemp:0}°";

        GraphCpuLine.Points.Clear();
        GraphGpuLine.Points.Clear();
        GraphCpuLine.Stroke = TempPalette.Brush(TempPalette.Cool);
        GraphGpuLine.Stroke = TempPalette.Brush(Color.FromRgb(0x60, 0xA5, 0xFA));

        foreach (GraphSample s in _history)
        {
            double x = (s.TimeUtc - start).TotalMilliseconds / HistorySpan.TotalMilliseconds * GraphWidth;
            x = Math.Clamp(x, 0, GraphWidth);
            if (s.Cpu is double c)
                GraphCpuLine.Points.Add(new Point(x, ToGraphY(c)));
            if (s.Gpu is double g)
                GraphGpuLine.Points.Add(new Point(x, ToGraphY(g)));
        }

        // Справа показываем последние значения, а также максимум за 5 минут.
        string stats = "";
        if (_hasTemps)
        {
            string cpuNow = _lastTemps.Cpu is double cn ? $"{Math.Round(cn)}°" : "—";
            string gpuNow = _lastTemps.Gpu is double gn ? $"{Math.Round(gn)}°" : "—";
            stats = $"CPU {cpuNow}" + (cpuMax is double cm ? $" (макс {Math.Round(cm)}°)" : "")
                + $"  GPU {gpuNow}" + (gpuMax is double gm ? $" (макс {Math.Round(gm)}°)" : "");
        }
        CardGraphStats.Text = stats;

    }

    private static double ToGraphY(double temp) =>
        GraphHeight - Math.Clamp(temp, 0, 100) / 100.0 * GraphHeight;

    private static string FormatMemory(double? used, double? total)
    {
        if (used is not double u || total is not double t || t <= 0)
            return "—";
        return $"{TempPalette.FormatGb(u)} / {TempPalette.FormatGb(t)} ГБ";
    }

    private static void SetRow(FrameworkElement row, TextBlock value, string text)
    {
        row.Visibility = string.IsNullOrEmpty(text) || text == "—" ? Visibility.Collapsed : Visibility.Visible;
        value.Text = text;
    }

    private static (string Text, Color Color) FormatColor(double? value, int warn, int hot, int critical)
    {
        if (value is not double t)
            return ("—°", TempPalette.Muted);

        int rounded = (int)Math.Round(t);
        Color color = t >= critical ? TempPalette.Critical
            : t >= hot ? TempPalette.Hot
            : t >= warn ? TempPalette.Warm
            : TempPalette.Cool;

        return ($"{rounded}°", color);
    }

    private static void AnimateBrush(SolidColorBrush brush, Color to)
    {
        if (brush.Color == to)
            return;
        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(brush.Color, to, ColorFade));
    }

    private void UpdateOverheat(Temps temps)
    {
        string reason = "";
        if (_settings.OverheatAlerts)
        {
            if (temps.Cpu is double c && c >= _settings.CpuCritical)
                reason = $"CPU {Math.Round(c)} °C";
            else if (temps.Gpu is double g && g >= _settings.GpuCritical)
                reason = $"GPU {Math.Round(g)} °C";
        }

        if (reason.Length > 0)
        {
            if (!_overheatActive)
            {
                if (_overheatSinceUtc == default)
                    _overheatSinceUtc = DateTime.UtcNow;
                // Ждём несколько секунд, чтобы не мигать на мгновенном скачке.
                if (DateTime.UtcNow - _overheatSinceUtc >= OverheatHold)
                {
                    _overheatActive = true;
                    _overheatReason = reason;
                    BeginAlertPulse();
                    NotifyOverheat(reason);
                }
            }
            else if (_overheatReason != reason)
            {
                _overheatReason = reason;
                NotifyOverheat(reason);
            }
        }
        else
        {
            _overheatSinceUtc = default;
            if (_overheatActive)
            {
                _overheatActive = false;
                _overheatReason = "";
                AlertGlow.BeginAnimation(OpacityProperty, null);
                AlertGlow.Opacity = 0;
            }
        }
    }

    private void BeginAlertPulse()
    {
        var anim = new DoubleAnimation(0.15, 0.95, TimeSpan.FromMilliseconds(650))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        AlertGlow.BeginAnimation(OpacityProperty, anim);
    }

    private void NotifyOverheat(string reason)
    {
        // Не чаще одного уведомления в 2 минуты, чтобы не надоедать.
        if (DateTime.UtcNow - _lastAlertUtc < TimeSpan.FromMinutes(2))
            return;
        _lastAlertUtc = DateTime.UtcNow;

        try
        {
            _tray?.ShowBalloonTip(6000, "Температуры: перегрев",
                $"{reason} — выше критического порога. Проверьте охлаждение.",
                System.Windows.Forms.ToolTipIcon.Warning);
        }
        catch
        {
            // Уведомления могут быть отключены в системе — не ломаем виджет.
        }
    }

    /// <summary>
    /// Постоянная иконка в трее с быстрым меню: показать/скрыть плашку,
    /// настройки (открывает правый клик меню у плашки) и выход.
    /// Нужна, если плашку случайно закрыли или панель задач перестроилась.
    /// </summary>
    private void InitTray()
    {
        if (_tray is not null || _trayDisposed)
            return;

        var menu = new System.Windows.Forms.ContextMenuStrip();
        _trayShowItem.Click += (_, _) => Dispatcher.BeginInvoke(TogglePlateFromTray);
        _traySettingsItem.Click += (_, _) => Dispatcher.BeginInvoke(OpenMenuFromTray);
        menu.Items.Add(_trayShowItem);
        menu.Items.Add(_traySettingsItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        var exitItem = new System.Windows.Forms.ToolStripMenuItem("Выход");
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(() => Application.Current.Shutdown());
        menu.Items.Add(exitItem);
        menu.Opening += (_, _) => UpdateTrayMenuState();

        _tray = new System.Windows.Forms.NotifyIcon
        {
            Text = "Температуры CPU/GPU",
            Visible = true,
            Icon = LoadAppIcon(),
            ContextMenuStrip = menu
        };
        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == System.Windows.Forms.MouseButtons.Left)
                Dispatcher.BeginInvoke(TogglePlateFromTray);
        };
        UpdateTrayMenuState();
    }

    private void UpdateTrayMenuState()
    {
        _trayShowItem.Text = _settings.ShowPlate ? "Скрыть плашку" : "Показать плашку";
    }

    private void TogglePlateFromTray()
    {
        _settings.ShowPlate = !_settings.ShowPlate;
        SettingsStore.Save(_settings);
        UpdateMenuChecks();
        UpdateTrayMenuState();
        if (_settings.ShowPlate)
            UpdatePosition(); // сразу вернуть плашку на панель
        else
            HideFromTaskbar();
    }

    private void OpenMenuFromTray()
    {
        // Настройки — это контекстное меню плашки. Показываем его у курсора,
        // предварительно убедившись, что плашка видима (меню привязано к окну).
        if (!_settings.ShowPlate)
        {
            _settings.ShowPlate = true;
            SettingsStore.Save(_settings);
            UpdateMenuChecks();
            UpdateTrayMenuState();
            UpdatePosition();
        }
        if (_hwnd == IntPtr.Zero)
            return;
        var pt = System.Windows.Forms.Cursor.Position;
        Menu.PlacementTarget = Root;
        Menu.Placement = System.Windows.Controls.Primitives.PlacementMode.AbsolutePoint;
        Menu.HorizontalOffset = pt.X;
        Menu.VerticalOffset = pt.Y;
        Menu.IsOpen = true;
    }

    private void UpdateTrayText(Temps temps)
    {
        if (_tray is null)
            return;
        string cpu = temps.Cpu is double c ? $"{Math.Round(c)}°" : "—";
        string gpu = temps.Gpu is double g ? $"{Math.Round(g)}°" : "—";
        string text = $"CPU {cpu} · GPU {gpu}";
        if (!_usingService && _serviceFailures > 3)
            text += " · служба датчиков недоступна";
        // NotifyIcon.Text ограничен 63 символами.
        try { _tray.Text = text.Length <= 63 ? text : text[..63]; } catch { }
    }

    private static System.Drawing.Icon LoadAppIcon()
    {
        try
        {
            string exe = Environment.ProcessPath ?? "";
            if (exe.Length > 0)
            {
                var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                if (icon is not null)
                    return icon;
            }
        }
        catch { /* используем системную */ }
        return System.Drawing.SystemIcons.Application;
    }

    private void DisposeTray()
    {
        _trayDisposed = true;
        try
        {
            _tray?.Dispose();
        }
        catch { }
        _tray = null;
    }

    private void Root_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Popup со StaysOpen=False закрывается ещё на нажатии кнопки как «клик мимо»,
        // поэтому повторный клик по плашке не должен тут же открывать карточку заново.
        if (DateTime.UtcNow - _cardClosedUtc < TimeSpan.FromMilliseconds(350))
        {
            _cardClosedUtc = default;
            e.Handled = true;
            return;
        }
        CardPopup.IsOpen = !CardPopup.IsOpen;
        if (CardPopup.IsOpen)
        {
            _cardOpen = true;
            if (_hasTemps)
            {
                UpdateCard(_lastTemps);
                UpdateGraph();
            }
        }
        e.Handled = true;
    }

    private void CardPopup_Closed(object? sender, EventArgs e)
    {
        _cardOpen = false;
        _cardClosedUtc = DateTime.UtcNow;
    }

    private void Menu_Opened(object sender, RoutedEventArgs e)
    {
        // Карточка перехватывает клики (StaysOpen=False), поэтому при открытии
        // меню настроек закрываем её, чтобы клики по меню и подменю доходили.
        if (CardPopup.IsOpen)
            CardPopup.IsOpen = false;
    }

    private void ApplyVisualSettings()
    {
        CpuPanel.Visibility = _settings.ShowCpu ? Visibility.Visible : Visibility.Collapsed;
        GpuPanel.Visibility = _settings.ShowGpu ? Visibility.Visible : Visibility.Collapsed;
        Divider.Visibility = _settings.ShowCpu && _settings.ShowGpu ? Visibility.Visible : Visibility.Collapsed;

        if (_settings.Compact)
        {
            CpuLabel.Visibility = Visibility.Collapsed;
            GpuLabel.Visibility = Visibility.Collapsed;
            CpuDot.Visibility = Visibility.Collapsed;
            GpuDot.Visibility = Visibility.Collapsed;
            CpuIcon.Visibility = Visibility.Visible;
            GpuIcon.Visibility = Visibility.Visible;
            CpuValue.Width = 30;
            GpuValue.Width = 30;
            Root.Padding = new Thickness(0);
            PlateContent.Margin = new Thickness(7, 0, 7, 0);
        }
        else
        {
            CpuLabel.Visibility = Visibility.Visible;
            GpuLabel.Visibility = Visibility.Visible;
            CpuDot.Visibility = Visibility.Visible;
            GpuDot.Visibility = Visibility.Visible;
            CpuIcon.Visibility = Visibility.Collapsed;
            GpuIcon.Visibility = Visibility.Collapsed;
            CpuValue.Width = 28;
            GpuValue.Width = 28;
            PlateContent.Margin = new Thickness(8, 0, 8, 0);
        }

        if (_hasTemps)
            UpdatePlate(_lastTemps);
    }

    private void UpdateMenuChecks()
    {
        ShowCpuItem.IsChecked = _settings.ShowCpu;
        ShowGpuItem.IsChecked = _settings.ShowGpu;
        CompactItem.IsChecked = _settings.Compact;
        AlertsItem.IsChecked = _settings.OverheatAlerts;
        AutoUpdateItem.IsChecked = _settings.CheckUpdatesOnStart;
        CpuSensorAutoItem.IsChecked = _settings.CpuSensor == "auto";
        CpuSensorTctlItem.IsChecked = _settings.CpuSensor == "tctl";
        CpuSensorCcd1Item.IsChecked = _settings.CpuSensor == "ccd1";
        foreach (MenuItem item in Menu.Items.OfType<MenuItem>())
            MarkThresholds(item, _settings);
        // Показывает, работает ли служба датчиков (информационный пункт внизу меню).
        ServiceStatusItem.Header = _usingService
            ? "Датчики: служба TaskbarTempSensors"
            : (_serviceFailures > 3 ? "Датчики: служба недоступна" : "Датчики: локально (админ)");
    }

    private static void MarkThresholds(MenuItem parent, AppSettings settings)
    {
        foreach (object obj in parent.Items)
        {
            if (obj is not MenuItem item || !item.HasItems)
                continue;
            string? header = item.Header as string;
            if (header is null)
                continue;

            if (header.StartsWith("Порог CPU", StringComparison.Ordinal))
            {
                string current = $"{settings.CpuWarn},{settings.CpuHot},{settings.CpuCritical}";
                foreach (MenuItem sub in item.Items.OfType<MenuItem>())
                    sub.IsChecked = sub.Tag as string == current;
            }
            else if (header.StartsWith("Порог GPU", StringComparison.Ordinal))
            {
                string current = $"{settings.GpuWarn},{settings.GpuHot},{settings.GpuCritical}";
                foreach (MenuItem sub in item.Items.OfType<MenuItem>())
                    sub.IsChecked = sub.Tag as string == current;
            }
            else if (header.StartsWith("Интервал опроса", StringComparison.Ordinal))
            {
                foreach (MenuItem sub in item.Items.OfType<MenuItem>())
                    sub.IsChecked = sub.Tag as string == settings.PollMs.ToString();
            }
        }
    }

    private void SaveAndRefresh()
    {
        SettingsStore.Save(_settings);
        UpdateMenuChecks();
    }

    private void ShowCpu_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowCpu = !_settings.ShowCpu;
        _settings.Normalize();
        SaveAndRefresh();
        ApplyVisualSettings();
    }

    private void ShowGpu_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowGpu = !_settings.ShowGpu;
        _settings.Normalize();
        SaveAndRefresh();
        ApplyVisualSettings();
    }

    private void Compact_Click(object sender, RoutedEventArgs e)
    {
        _settings.Compact = !_settings.Compact;
        SaveAndRefresh();
        ApplyVisualSettings();
    }

    private void HidePlate_Click(object sender, RoutedEventArgs e)
    {
        // Плашка скрыта, но процесс и иконка в трее остаются — вернуть можно
        // левым кликом по иконке или через «Показать плашку» в её меню.
        _settings.ShowPlate = false;
        SettingsStore.Save(_settings);
        UpdateMenuChecks();
        UpdateTrayMenuState();
        HideFromTaskbar();
    }

    private void AutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        _settings.CheckUpdatesOnStart = !_settings.CheckUpdatesOnStart;
        SaveAndRefresh();
    }

    private void Update_Click(object sender, RoutedEventArgs e)
    {
        CheckForUpdates(silent: false);
    }

    /// <summary>
    /// Проверка обновлений. silent=true — фоновая проверка при запуске: ошибки
    /// сети не показываются, а если есть новая версия и включено
    /// «Проверять обновления при запуске» — архив скачивается и запускается
    /// установщик. silent=false — ручной пункт меню: при доступной версии
    /// спрашивает подтверждение, затем скачивает и устанавливает.
    /// </summary>
    private void CheckForUpdates(bool silent)
    {
        if (_updateBusy)
            return;
        if (silent && !_settings.CheckUpdatesOnStart)
            return;

        _updateBusy = true;
        UpdateItem.Header = "Проверка обновлений…";
        UpdateItem.IsEnabled = false;

        _ = Task.Run(async () =>
        {
            try
            {
                // Не дёргаем GitHub слишком часто: не чаще раза в 6 часов,
                // если это не ручная проверка.
                if (silent && DateTime.UtcNow - _lastUpdateCheckUtc < TimeSpan.FromHours(6))
                    return;
                _lastUpdateCheckUtc = DateTime.UtcNow;

                UpdateInfo? info = await Updater.CheckAsync().ConfigureAwait(false);
                if (info is null)
                {
                    if (!silent)
                        _ = Dispatcher.BeginInvoke(() => ShowUpdateBalloon(
                            "Обновления", $"Установлена последняя версия {Updater.DisplayVersion}."));
                    return;
                }

                if (!silent)
                {
                    bool install = await Dispatcher.InvokeAsync(() =>
                    {
                        string notes = string.IsNullOrWhiteSpace(info.Notes) ? "" : "\n\n" + info.Notes.Trim();
                        return System.Windows.MessageBox.Show(
                            $"Доступна версия {info.Version} (установлена {Updater.DisplayVersion}).{notes}\n\n" +
                            "Скачать и установить сейчас? Установщик запросит права администратора,\n" +
                            "окно виджета на время обновления закроется.",
                            "Обновление TaskbarTemp",
                            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
                    });
                    if (!install)
                        return;
                }

                _ = Dispatcher.BeginInvoke(() => UpdateItem.Header = $"Скачивание {info.Version}…");

                var progress = new Progress<int>(p =>
                {
                    if (!silent)
                        _ = Dispatcher.BeginInvoke(() => UpdateItem.Header = $"Скачивание {info.Version}… {p}%");
                });
                string zip = await Updater.DownloadAsync(info, progress, CancellationToken.None).ConfigureAwait(false);
                if (silent)
                    _ = Dispatcher.BeginInvoke(() => ShowUpdateBalloon(
                        "Обновление TaskbarTemp", $"Версия {info.Version} установлена, виджет перезапускается…"));
                Updater.ExtractAndLaunchInstaller(zip, info.Version);

                if (!silent)
                    _ = Dispatcher.BeginInvoke(() => ShowUpdateBalloon(
                        "Обновление TaskbarTemp",
                        $"Запущен установщик версии {info.Version}. Виджет перезапустится сам."));
            }
            catch (Exception ex)
            {
                if (!silent)
                    _ = Dispatcher.BeginInvoke(() => ShowUpdateBalloon("Обновление TaskbarTemp",
                        "Не удалось проверить обновления: " + ex.Message));
            }
            finally
            {
                _ = Dispatcher.BeginInvoke(FinishUpdateUi);
            }
        });
    }

    private DateTime _lastUpdateCheckUtc = DateTime.MinValue;

    private void FinishUpdateUi()
    {
        _updateBusy = false;
        UpdateItem.Header = "Проверить обновления";
        UpdateItem.IsEnabled = true;
    }

    private void ShowUpdateBalloon(string title, string text)
    {
        try
        {
            _tray?.ShowBalloonTip(6000, title, text, System.Windows.Forms.ToolTipIcon.Info);
        }
        catch { }
    }

    private void Alerts_Click(object sender, RoutedEventArgs e)
    {
        _settings.OverheatAlerts = !_settings.OverheatAlerts;
        SaveAndRefresh();
        if (!_settings.OverheatAlerts && _hasTemps)
            UpdateOverheat(_lastTemps);
    }

    private void CpuSensor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string tag)
        {
            _settings.CpuSensor = tag;
            SaveAndRefresh();
            _hasTemps = false;
            StartSensors();
        }
    }

    private void CpuThreshold_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string tag)
        {
            string[] parts = tag.Split(',');
            if (parts.Length == 3
                && int.TryParse(parts[0], out int a)
                && int.TryParse(parts[1], out int b)
                && int.TryParse(parts[2], out int c))
            {
                _settings.CpuWarn = a;
                _settings.CpuHot = b;
                _settings.CpuCritical = c;
                SaveAndRefresh();
                if (_hasTemps)
                {
                    UpdatePlate(_lastTemps);
                    UpdateOverheat(_lastTemps);
                }
            }
        }
    }

    private void GpuThreshold_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string tag)
        {
            string[] parts = tag.Split(',');
            if (parts.Length == 3
                && int.TryParse(parts[0], out int a)
                && int.TryParse(parts[1], out int b)
                && int.TryParse(parts[2], out int c))
            {
                _settings.GpuWarn = a;
                _settings.GpuHot = b;
                _settings.GpuCritical = c;
                SaveAndRefresh();
                if (_hasTemps)
                {
                    UpdatePlate(_lastTemps);
                    UpdateOverheat(_lastTemps);
                }
            }
        }
    }

    private void Poll_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string tag && int.TryParse(tag, out int ms))
        {
            _settings.PollMs = ms;
            SaveAndRefresh();
            StartSensors();
        }
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        Application.Current.Shutdown();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }
}
