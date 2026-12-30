using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio;

namespace VoiceInput;

public enum DictationState { Idle, Recording, Processing }

public partial class MainWindow : Window
{
    private const int HotkeyId = 1;
    private static readonly Brush IdleBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xEA, 0xF8));
    private static readonly Brush RecordingBrush = new SolidColorBrush(Color.FromRgb(0xFB, 0xDD, 0xD9));

    private static readonly TimeSpan SecondRequestAfter = TimeSpan.FromSeconds(0.7);
    private const string RecordingStatus = "錄音中。說完再按一次 Ctrl + Shift + Space。";
    private const string ProcessingStatus = "正在整理文字，等一下會貼到游標所在的位置。";

    private readonly HttpClient _http = new(new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5) });
    private readonly TextPolisher _polisher;
    private readonly DispatcherTimer _limit = new() { Interval = TimeSpan.FromMinutes(9) };
    private Recorder? _recorder;
    private LiveTranscriber? _transcriber;
    private IReadOnlyList<byte[]>? _failedRecording;
    private bool _processing;
    private nint _handle;
    private bool _explainedTray;

    public event Action<DictationState>? DictationStateChanged;
    public event Action<string>? Alerted;
    public event Action? SentToTray;

    public MainWindow()
    {
        InitializeComponent();
        _polisher = new TextPolisher(_http);
        if (KeyStore.Load() is { } savedKey)
        {
            ApiKey.Password = savedKey;
            RememberKey.IsChecked = true;
            Status.Text = "準備好了。切換到要輸入的視窗，按 Ctrl + Shift + Space 開始說話。";
        }
        _ = Task.Run(() => TaiwanText.Convert("预热"));
        _limit.Tick += async (_, _) => await StopAndTranscribeAsync();
    }

    public bool HasKey => ApiKey.Password.Length > 0;

    /// <summary>Creates the window handle, and with it the hotkey, without showing anything.</summary>
    public void StartHidden() => new WindowInteropHelper(this).EnsureHandle();

    public void Open()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // Application.Shutdown ignores the cancellation, so exiting and signing out still close the window.
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        e.Cancel = true;
        Hide();
        if (_explainedTray) return;
        _explainedTray = true;
        SentToTray?.Invoke();
    }

    private void Alert(string message)
    {
        Status.Text = message;
        Alerted?.Invoke(message);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(_handle)!.AddHook(OnWindowMessage);
        if (!Native.RegisterRecordHotkey(_handle, HotkeyId))
            Alert("Ctrl + Shift + Space 已被其他程式使用。請關閉那個程式後重開，或先用下方按鈕錄音。");
    }

    protected override void OnClosed(EventArgs e)
    {
        Native.UnregisterHotKey(_handle, HotkeyId);
        _limit.Stop();
        _recorder?.Dispose();
        _transcriber?.Dispose();
        _http.Dispose();
        base.OnClosed(e);
    }

    private nint OnWindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == Native.WmHotkey && wParam == HotkeyId)
        {
            handled = true;
            _ = ToggleAsync();
        }
        return 0;
    }

    private async void OnRecordClick(object sender, RoutedEventArgs e) => await ToggleAsync();

    private void OnCopyClick(object sender, RoutedEventArgs e) =>
        Status.Text = TryCopy(Result.Text) ? "已複製。" : "剪貼簿正被其他程式使用，請再試一次。";

    private void OnRememberKeyChanged(object sender, RoutedEventArgs e)
    {
        if (RememberKey.IsChecked == true) SaveKey();
        else Status.Text = KeyStore.Delete() ? "已刪除這台電腦上儲存的金鑰。" : "刪除金鑰失敗，原因在紀錄檔。";
    }

    private void SaveKey()
    {
        if (ApiKey.Password.Trim().Length > 0 && !KeyStore.Save(ApiKey.Password))
            Status.Text = "沒辦法記住金鑰，原因在紀錄檔。";
    }

    private void OnOpenUsageClick(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://aistudio.google.com/rate-limit") { UseShellExecute = true });

    private void OnOpenLogClick(object sender, RoutedEventArgs e)
    {
        Log.Write("開啟紀錄檔");
        Process.Start("notepad.exe", Log.FilePath);
    }

    private Task ToggleAsync()
    {
        if (_recorder is not null) return StopAndTranscribeAsync();
        if (!_processing) StartRecording();
        return Task.CompletedTask;
    }

    private void StartRecording()
    {
        LiveTranscriber transcriber;
        try
        {
            transcriber = CreateTranscriber();
        }
        catch (TranscriptionException error)
        {
            Alert(error.Message);
            return;
        }
        var recorder = new Recorder(transcriber.AddAudio);
        try
        {
            recorder.Start();
        }
        catch (Exception error) when (error is MmException or InvalidOperationException)
        {
            recorder.Dispose();
            transcriber.Dispose();
            Alert($"無法使用麥克風，請確認已接上，並在 Windows 設定允許桌面應用程式使用。（{error.Message}）");
            return;
        }
        _recorder = recorder;
        _transcriber = transcriber;
        _ = StopOnFailureAsync(transcriber);
        _ = _polisher.WarmUpAsync();
        _limit.Start();
        Title = "● 錄音中 - 語音輸入";
        DictationStateChanged?.Invoke(DictationState.Recording);
        StatusPanel.Background = RecordingBrush;
        Log.Write("開始錄音");
        Status.Text = RecordingStatus;
        RecordButton.Content = "停止錄音";
        RetryButton.IsEnabled = false;
        if (RememberKey.IsChecked == true) SaveKey();
    }

    private LiveTranscriber CreateTranscriber()
    {
        LiveTranscriber? created = null;
        created = new LiveTranscriber(ApiKey.Password,
            new Progress<string>(text =>
            {
                if (_transcriber == created) Result.Text = TaiwanText.Convert(text);
            }),
            new Progress<bool>(connected =>
            {
                if (_transcriber == created) ShowConnection(connected);
            }));
        return created;
    }

    private void ShowConnection(bool connected) => Status.Text = (connected, _recorder is not null) switch
    {
        (false, true) => "連線斷了，錄音還在繼續，恢復後會自動補傳。說完一樣按 Ctrl + Shift + Space。",
        (false, false) => $"連線斷了，正在重試，最多等 {LiveTimings.Default.Offline.TotalSeconds:0} 秒。",
        (true, true) => RecordingStatus,
        (true, false) => ProcessingStatus,
    };

    private async Task StopOnFailureAsync(LiveTranscriber transcriber)
    {
        try
        {
            await transcriber.Result;
        }
        catch (Exception error) when (error is TranscriptionException or OperationCanceledException or ObjectDisposedException)
        {
            if (_recorder is not null && _transcriber == transcriber) await StopAndTranscribeAsync();
        }
    }

    private async Task StopAndTranscribeAsync()
    {
        if (_recorder is not { } recorder || _transcriber is not { } transcriber) return;
        _recorder = null;
        _limit.Stop();
        await ProcessAsync(transcriber, recorder);
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null || _processing || _failedRecording is not { } recording) return;
        LiveTranscriber transcriber;
        try
        {
            transcriber = CreateTranscriber();
        }
        catch (TranscriptionException error)
        {
            Alert(error.Message);
            return;
        }
        _transcriber = transcriber;
        foreach (var pcm in recording) transcriber.AddAudio(pcm);
        Log.Write("重試上一段錄音");
        await ProcessAsync(transcriber, recorder: null);
    }

    /// <param name="recorder">The microphone to stop first, or null when an earlier recording is sent again.</param>
    private async Task ProcessAsync(LiveTranscriber transcriber, Recorder? recorder)
    {
        var waited = Stopwatch.StartNew();
        _processing = true;
        Title = "整理中 - 語音輸入";
        DictationStateChanged?.Invoke(DictationState.Processing);
        StatusPanel.Background = IdleBrush;
        Status.Text = recorder is null ? "正在重試上一段錄音。" : ProcessingStatus;
        RecordButton.Content = "整理中…";
        RecordButton.IsEnabled = false;
        RetryButton.IsEnabled = false;
        try
        {
            if (recorder is not null)
                using (recorder) await recorder.StopAsync();
            var apiKey = ApiKey.Password;
            var draft = TaiwanText.Convert(await transcriber.FinishAsync());
            SetFailedRecording(null);
            Result.Text = draft;
            var result = await _polisher.PolishAsync(apiKey, draft, TextPolisher.LimitFor(draft), SecondRequestAfter);
            await DeliverAsync(TaiwanText.Convert(result.Text), waited.Elapsed, paste: recorder is not null);
            if (!result.Polished) Status.Text += "（第二道整理沒趕上，這次只去掉明顯的贅字。）";
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (TranscriptionException error)
        {
            Log.Write($"失敗：{error.Message}");
            Alert(error.Message + KeepForRetry(transcriber));
        }
        catch (MmException error)
        {
            Log.Write($"麥克風錯誤：{error.Message}");
            Alert($"錄音中斷，請檢查麥克風。（{error.Message}）{KeepForRetry(transcriber)}");
        }
        finally
        {
            transcriber.Dispose();
            _transcriber = null;
            _processing = false;
            Title = "語音輸入";
            DictationStateChanged?.Invoke(DictationState.Idle);
            RecordButton.Content = "開始錄音";
            RecordButton.IsEnabled = true;
            RetryButton.IsEnabled = true;
        }
    }

    private string KeepForRetry(LiveTranscriber transcriber)
    {
        // An accidental double press must not replace a longer recording that is still waiting to be sent.
        if (transcriber.RecordedSeconds < 1) return "";
        SetFailedRecording(transcriber.Recording);
        return "錄音還留著，可以到語音輸入的視窗按「重試上一段」。";
    }

    private void SetFailedRecording(IReadOnlyList<byte[]>? recording)
    {
        _failedRecording = recording;
        RetryButton.Visibility = recording is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task DeliverAsync(string text, TimeSpan waited, bool paste)
    {
        Log.Write($"完成，從說完到出字 {waited.TotalMilliseconds:0} ms");
        Result.Text = text;
        CopyButton.IsEnabled = true;
        if (!TryCopy(text))
        {
            Log.Write("沒有貼上：剪貼簿被占用");
            Alert("剪貼簿正被其他程式使用，沒有自動貼上。可以到語音輸入的視窗按「複製」再試一次。");
            return;
        }
        if (!paste)
        {
            Status.Text = "重試成功，文字已複製。請點一下要輸入的位置，再按 Ctrl + V。";
            return;
        }
        await Native.WaitForModifiersReleasedAsync();
        var target = Native.GetForegroundWindow();
        if (target == 0 || target == _handle)
        {
            Log.Write("沒有貼上：游標不在其他視窗");
            Alert("文字已複製。請點一下要輸入的位置，再按 Ctrl + V。");
        }
        else if (!Native.SendPaste())
        {
            Log.Write($"沒有貼上：Windows 拒絕送出按鍵到 {Native.DescribeWindow(target)}");
            Alert("Windows 沒有接受自動貼上，請在要輸入的位置按 Ctrl + V。");
        }
        else
        {
            Log.Write($"已送出貼上到 {Native.DescribeWindow(target)}");
            Status.Text = $"已送出貼上，整理花了 {waited.TotalSeconds:0.0} 秒。如果沒看到文字，請按 Ctrl + V。";
        }
    }

    private static bool TryCopy(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }
}
