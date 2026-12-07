using System.Threading;
using System.Windows;

namespace AudioMixer.App;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance = new Mutex(true, "AudioMixer.SingleInstance", out var created);
        if (!created)
        {
            // 开机自启时静默退出，手动重复打开时才提示
            if (!e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase))
            {
                MessageBox.Show("音频混音台已经在运行了（在托盘里，双击图标可以打开）。",
                    "已在运行", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleInstance?.ReleaseMutex(); } catch { /* ignore */ }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
