using System.Threading;
using System.Windows;

namespace TaskbarTemp;

public partial class App : Application
{
    private Mutex? _singleton;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Local-мьютекс в пределах сессии пользователя: чужой пользователь не сможет
        // заранее создать Global-мьютекс с тем же именем и помешать запуску виджета.
        _singleton = new Mutex(initiallyOwned: true, @"Local\TaskbarTemp_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleton?.ReleaseMutex(); } catch { /* уже освобождён */ }
        _singleton?.Dispose();
        base.OnExit(e);
    }
}
