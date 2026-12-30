using System.Windows;

namespace VoiceInput;

public partial class App : Application
{
    public const string BackgroundArgument = "--background";

    private EventWaitHandle? _openRequest;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--enable-autostart"))
        {
            AutoStart.IsEnabled = true;
            Shutdown();
            return;
        }

        var background = e.Args.Contains(BackgroundArgument);
        _openRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\VoiceInput.Open", out var firstInstance);
        if (!firstInstance)
        {
            if (!background)
            {
                Native.LetOtherProcessesTakeFocus();
                _openRequest.Set();
            }
            Shutdown();
            return;
        }

        var window = new MainWindow();
        var tray = _tray = new TrayIcon(window.Open, Shutdown);
        window.DictationStateChanged += tray.Show;
        window.Alerted += message =>
        {
            if (!window.IsVisible) tray.Notify(message);
        };
        window.SentToTray += () => tray.Notify("程式還在執行，快捷鍵照常可用。要關掉請在這個圖示按右鍵，選「結束」。");
        ThreadPool.RegisterWaitForSingleObject(
            _openRequest, (_, _) => Dispatcher.BeginInvoke(window.Open), null, Timeout.Infinite, executeOnlyOnce: false);

        if (background && window.HasKey) window.StartHidden();
        else window.Open();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        base.OnExit(e);
    }
}
