using System.Drawing;
using System.Windows.Forms;

namespace VoiceInput;

public sealed class TrayIcon : IDisposable
{
    private readonly Icon _idle = Load("app");
    private readonly Icon _recording = Load("recording");
    private readonly Icon _processing = Load("processing");
    private readonly NotifyIcon _icon = new();

    public TrayIcon(Action open, Action exit)
    {
        var autoStart = new ToolStripMenuItem("開機自動啟動");
        autoStart.Click += (_, _) => AutoStart.IsEnabled = !AutoStart.IsEnabled;
        var menu = new ContextMenuStrip();
        menu.Items.Add("開啟視窗", null, (_, _) => open());
        menu.Items.Add(autoStart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("結束", null, (_, _) => exit());
        menu.Opening += (_, _) => autoStart.Checked = AutoStart.IsEnabled;

        _icon.ContextMenuStrip = menu;
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) open();
        };
        _icon.BalloonTipClicked += (_, _) => open();
        Show(DictationState.Idle);
        _icon.Visible = true;
    }

    public void Show(DictationState state) => (_icon.Icon, _icon.Text) = state switch
    {
        DictationState.Recording => (_recording, "Vibe Talk：錄音中"),
        DictationState.Processing => (_processing, "Vibe Talk：整理中"),
        _ => (_idle, "Vibe Talk：按 Ctrl + Shift + Space 開始說話"),
    };

    public void Notify(string message) => _icon.ShowBalloonTip(5000, "Vibe Talk", message, ToolTipIcon.None);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        _idle.Dispose();
        _recording.Dispose();
        _processing.Dispose();
    }

    private static Icon Load(string name)
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/{name}.ico"));
        using var stream = resource.Stream;
        return new Icon(stream, SystemInformation.SmallIconSize);
    }
}