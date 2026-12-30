using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace VoiceInput;

public sealed class TrayIcon : IDisposable
{
    private readonly Icon _idle = DrawMicrophone(Color.FromArgb(0x1F, 0x4F, 0xA3));
    private readonly Icon _recording = DrawMicrophone(Color.FromArgb(0xC6, 0x28, 0x28));
    private readonly Icon _processing = DrawMicrophone(Color.FromArgb(0x6B, 0x7A, 0x94));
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
        DictationState.Recording => (_recording, "語音輸入：錄音中"),
        DictationState.Processing => (_processing, "語音輸入：整理中"),
        _ => (_idle, "語音輸入：按 Ctrl + Shift + Space 開始說話"),
    };

    public void Notify(string message) => _icon.ShowBalloonTip(5000, "語音輸入", message, ToolTipIcon.None);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        _idle.Dispose();
        _recording.Dispose();
        _processing.Dispose();
    }

    private static Icon DrawMicrophone(Color background)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var canvas = Graphics.FromImage(bitmap))
        using (var fill = new SolidBrush(background))
        using (var body = new Pen(Color.White, 8) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        using (var stand = new Pen(Color.White, 2.5f))
        {
            canvas.SmoothingMode = SmoothingMode.AntiAlias;
            canvas.FillEllipse(fill, 0, 0, 31, 31);
            canvas.DrawLine(body, 15.5f, 10, 15.5f, 15);
            canvas.DrawArc(stand, 8.5f, 8, 14, 14, 0, 180);
            canvas.DrawLine(stand, 15.5f, 22, 15.5f, 27);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }
}
