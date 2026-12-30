using System.Diagnostics;
using System.Threading.Channels;

namespace VoiceInput;

public sealed class TranscriptionException(string message, Exception? inner = null) : Exception(message, inner);

/// <param name="Reply">How long a working connection may stay silent once the user has finished.</param>
/// <param name="Offline">How long to keep reconnecting once the user has finished.</param>
public sealed record LiveTimings(TimeSpan FirstRetry, TimeSpan MaxRetry, TimeSpan Reply, TimeSpan Offline)
{
    public static LiveTimings Default { get; } = new(
        TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
}

/// <summary>One dictation: keeps everything said, and reconnects to the chosen service until the text is complete.</summary>
public sealed class LiveTranscriber : ISpeechAttempt, IDisposable
{
    public const int SampleRate = 16000;

    private readonly CancellationTokenSource _cancel = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly SpeechService _service;
    private readonly SpeechSettings _settings;
    private readonly IProgress<string>? _preview;
    private readonly IProgress<bool>? _connection;
    private readonly LiveTimings _timings;

    private readonly Lock _gate = new();
    private readonly List<byte[]> _recorded = [];
    private Channel<byte[]> _audio = Channel.CreateUnbounded<byte[]>();
    private long _audioBytes;
    private bool _finished;

    private volatile bool _connected;
    private volatile string _stage = "";
    private volatile string _lostReason;
    private long _lastProgress;
    private TimeSpan _retryDelay;
    private bool _lost;

    /// <param name="connection">Reports false when the connection is lost and true once it works again.</param>
    public LiveTranscriber(SpeechService service, SpeechSettings settings, IProgress<string>? preview = null,
        IProgress<bool>? connection = null, LiveTimings? timings = null)
    {
        if (service.FindSettingsProblem(settings) is { } problem) throw new TranscriptionException(problem);
        _service = service;
        _settings = settings;
        _preview = preview;
        _connection = connection;
        _timings = timings ?? LiveTimings.Default;
        _retryDelay = _timings.FirstRetry;
        _lostReason = $"連不上 {service.Company}，請檢查網路。";
        Result = Task.Run(RunAsync);
    }

    public Task<string> Result { get; }

    public double RecordedSeconds => Interlocked.Read(ref _audioBytes) / (SampleRate * 2.0);

    /// <summary>Everything said so far, so a failed dictation can be sent again.</summary>
    public IReadOnlyList<byte[]> Recording
    {
        get
        {
            lock (_gate) return [.. _recorded];
        }
    }

    public void AddAudio(byte[] pcm)
    {
        Interlocked.Add(ref _audioBytes, pcm.Length);
        lock (_gate)
        {
            _recorded.Add(pcm);
            _audio.Writer.TryWrite(pcm);
        }
    }

    public async Task<string> FinishAsync()
    {
        lock (_gate)
        {
            _finished = true;
            _audio.Writer.TryComplete();
        }
        var finishedAt = _clock.ElapsedMilliseconds;
        var seconds = RecordedSeconds;
        Trace($"使用者說完，錄音 {seconds:0.0} 秒，目前步驟：{_stage}");
        if (seconds == 0)
            throw new TranscriptionException("沒有錄到聲音，請檢查麥克風。");

        while (await Task.WhenAny(Result, Task.Delay(100)) != Result)
        {
            var now = _clock.ElapsedMilliseconds;
            if (_connected)
            {
                // Uploading a long recording again can be slow, so only silence counts, not the total time.
                if (now - Math.Max(finishedAt, Interlocked.Read(ref _lastProgress)) > _timings.Reply.TotalMilliseconds)
                    throw new TranscriptionException(
                        $"連得上 {_service.Company}，但等了 {_timings.Reply.TotalSeconds:0} 秒沒有回應，卡在「{_stage}」。");
            }
            else if (now - finishedAt > _timings.Offline.TotalMilliseconds)
            {
                throw new TranscriptionException($"{_lostReason}已經重試 {_timings.Offline.TotalSeconds:0} 秒。");
            }
        }

        var text = await Result;
        // Nobody speaks this fast: the model invents text when a recording is almost empty.
        if (text.Length > 5 + 25 * seconds)
        {
            Trace($"捨棄結果：{seconds:0.0} 秒的錄音不可能有 {text.Length} 字");
            throw new TranscriptionException("錄音太短，沒有聽清楚，請再說一次。");
        }
        return text;
    }

    public void Dispose() => _cancel.Cancel();

    private async Task<string> RunAsync()
    {
        Trace($"使用 {_service.Name}");
        while (true)
        {
            try
            {
                var text = (await _service.TranscribeAsync(_settings, this, _cancel.Token)).Trim();
                Trace($"收到最後結果，{text.Length} 字");
                return text.Length > 0 ? text : throw new TranscriptionException("沒有辨識到可用文字，請再說一次。");
            }
            catch (ConnectionLostException error)
            {
                _connected = false;
                _lostReason = error.Message;
                Trace($"連線中斷，{_retryDelay.TotalSeconds:0.0} 秒後重連：{error.Message} {error.InnerException?.GetBaseException().Message}");
                if (!_lost) _connection?.Report(false);
                _lost = true;
            }
            await Task.Delay(_retryDelay, _cancel.Token);
            _retryDelay = _retryDelay * 2 < _timings.MaxRetry ? _retryDelay * 2 : _timings.MaxRetry;
        }
    }

    /// <summary>Every attempt starts from the first recorded byte, so a dropped connection does not lose speech.</summary>
    ChannelReader<byte[]> ISpeechAttempt.ReadAudio()
    {
        lock (_gate)
        {
            _audio = Channel.CreateUnbounded<byte[]>();
            foreach (var pcm in _recorded) _audio.Writer.TryWrite(pcm);
            if (_finished) _audio.Writer.TryComplete();
            return _audio.Reader;
        }
    }

    void ISpeechAttempt.Enter(string stage)
    {
        _stage = stage;
        Trace(stage);
    }

    void ISpeechAttempt.Connected()
    {
        MarkProgress();
        _connected = true;
    }

    void ISpeechAttempt.Ready()
    {
        _retryDelay = _timings.FirstRetry;
        if (_lost) _connection?.Report(true);
        _lost = false;
    }

    void ISpeechAttempt.Progress() => MarkProgress();
    void ISpeechAttempt.Preview(string text) => _preview?.Report(text);
    void ISpeechAttempt.Trace(string message) => Trace(message);

    private void MarkProgress() => Interlocked.Exchange(ref _lastProgress, _clock.ElapsedMilliseconds);
    private void Trace(string message) => Log.Write($"[{_clock.ElapsedMilliseconds,6} ms] {message}");
}
