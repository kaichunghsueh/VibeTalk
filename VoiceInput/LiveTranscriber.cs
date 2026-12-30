using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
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

/// <summary>One dictation: audio streams out while the user talks, so only the final cleanup is left when they stop.</summary>
public sealed class LiveTranscriber : IDisposable
{
    public const int SampleRate = 16000;

    private static readonly Uri GeminiEndpoint = new(
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent");
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LastSegmentTimeout = TimeSpan.FromSeconds(1.5);

    private readonly CancellationTokenSource _cancel = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly string _apiKey;
    private readonly IProgress<string>? _preview;
    private readonly IProgress<bool>? _connection;
    private readonly Uri _endpoint;
    private readonly LiveTimings _timings;

    private readonly Lock _gate = new();
    private readonly List<byte[]> _recorded = [];
    private Channel<byte[]> _audio = Channel.CreateUnbounded<byte[]>();
    private long _audioBytes;
    private bool _finished;

    private volatile bool _speechEnded;
    private volatile bool _connected;
    private volatile string _stage = "連線到 Google";
    private volatile string _lostReason = "連不上 Google，請檢查網路。";
    private long _lastProgress;

    /// <param name="connection">Reports false when the connection is lost and true once it works again.</param>
    public LiveTranscriber(string apiKey, IProgress<string>? preview = null, IProgress<bool>? connection = null,
        Uri? endpoint = null, LiveTimings? timings = null)
    {
        apiKey = apiKey.Trim();
        if (apiKey.Length == 0)
            throw new TranscriptionException("請先貼上 Gemini API 金鑰。");
        if (!apiKey.All(c => c is > ' ' and <= '~'))
            throw new TranscriptionException("API 金鑰格式不正確，請重新貼上。");
        _apiKey = apiKey;
        _preview = preview;
        _connection = connection;
        _endpoint = endpoint ?? GeminiEndpoint;
        _timings = timings ?? LiveTimings.Default;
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
                        $"連得上 Google，但等了 {_timings.Reply.TotalSeconds:0} 秒沒有回應，卡在「{_stage}」。");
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
        var delay = _timings.FirstRetry;
        var lost = false;
        while (true)
        {
            try
            {
                return await TranscribeOnceAsync(() =>
                {
                    delay = _timings.FirstRetry;
                    if (lost) _connection?.Report(true);
                    lost = false;
                });
            }
            catch (ConnectionLostException error)
            {
                _connected = false;
                _lostReason = error.Message;
                Trace($"連線中斷，{delay.TotalSeconds:0.0} 秒後重連：{error.Message} {error.InnerException?.GetBaseException().Message}");
                if (!lost) _connection?.Report(false);
                lost = true;
            }
            await Task.Delay(delay, _cancel.Token);
            delay = delay * 2 < _timings.MaxRetry ? delay * 2 : _timings.MaxRetry;
        }
    }

    /// <summary>Every attempt starts from the first recorded byte, so a dropped connection does not lose speech.</summary>
    private ChannelReader<byte[]> ReplayAudio()
    {
        lock (_gate)
        {
            _audio = Channel.CreateUnbounded<byte[]>();
            foreach (var pcm in _recorded) _audio.Writer.TryWrite(pcm);
            if (_finished) _audio.Writer.TryComplete();
            return _audio.Reader;
        }
    }

    private async Task<string> TranscribeOnceAsync(Action onReady)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("x-goog-api-key", _apiKey);
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(5);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        var text = "";
        var interim = "";
        var completed = false;
        var pump = Task.CompletedTask;
        _speechEnded = false;
        try
        {
            Enter("連線到 Google");
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                connect.CancelAfter(ConnectTimeout);
                await socket.ConnectAsync(_endpoint, connect.Token);
            }
            MarkProgress();
            _connected = true;
            Enter("等 Google 接受設定（這一步會檢查金鑰）");
            await SendAsync(socket, stop.Token, new
            {
                setup = new
                {
                    model = "models/gemini-transcribe-live-1",
                    generationConfig = new { responseModalities = new[] { "TEXT" } },
                    realtimeInputConfig = new { automaticActivityDetection = new { disabled = true } },
                    inputAudioTranscription = new { mode = "VERBATIM" },
                },
            });

            while (await ReceiveAsync(socket, stop.Token) is { } message)
            {
                using (message)
                {
                    if (message.RootElement.TryGetProperty("setupComplete", out _))
                    {
                        Enter("傳送錄音");
                        onReady();
                        pump = PumpAudioAsync(socket, ReplayAudio(), stop.Token);
                    }
                    if (!message.RootElement.TryGetProperty("serverContent", out var content))
                        continue;
                    if (ReadText(content, "interimInputTranscription") is { } partial)
                    {
                        interim = partial;
                        _preview?.Report(Join(text, interim));
                    }
                    if (ReadText(content, "inputTranscription") is { } segment)
                    {
                        text = Join(text, segment);
                        interim = "";
                        Trace($"收到一段 {segment.Length} 字，累計 {text.Length} 字");
                        _preview?.Report(text);
                    }
                    // Pauses can complete a segment while the user is still talking; only their second hotkey press ends it.
                    if (!_speechEnded) continue;
                    completed |= IsTrue(content, "generationComplete") || IsTrue(content, "turnComplete");
                    if (!completed) continue;
                    if (interim.Length == 0) return Complete(text);
                    stop.CancelAfter(LastSegmentTimeout);
                }
            }
            Trace($"Google 關閉連線：{socket.CloseStatus} {socket.CloseStatusDescription}");
            var reason = socket.CloseStatusDescription ?? "";
            if (socket.CloseStatus is WebSocketCloseStatus.InternalServerError or WebSocketCloseStatus.EndpointUnavailable
                && !IsQuota(reason) && !IsKey(reason))
                throw new ConnectionLostException("Google 的服務暫時有問題。");
            throw new TranscriptionException(Describe(reason));
        }
        catch (OperationCanceledException) when (completed && !_cancel.IsCancellationRequested)
        {
            Trace("最後一段沒有定稿，改用即時預覽的文字");
            return Complete(Join(text, interim));
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException
            && !_cancel.IsCancellationRequested && IsTemporary(socket.HttpStatusCode))
        {
            throw new ConnectionLostException(
                (int)socket.HttpStatusCode >= 500 ? "Google 的服務暫時有問題。"
                : _connected ? "和 Google 的連線中斷，請檢查網路。"
                : "連不上 Google，請檢查網路。", error);
        }
        catch (WebSocketException error)
        {
            Trace($"連線失敗：HTTP {(int)socket.HttpStatusCode}，{error.WebSocketErrorCode}，{error.GetBaseException().Message}");
            throw new TranscriptionException(Describe(socket.HttpStatusCode), error);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            Trace($"無法解析回應：{error.Message}");
            throw new TranscriptionException("看不懂 Gemini 回傳的資料，請重試。", error);
        }
        finally
        {
            stop.Cancel();
            await pump;
        }
    }

    private string Complete(string text)
    {
        text = text.Trim();
        Trace($"收到最後結果，{text.Length} 字");
        return text.Length > 0 ? text : throw new TranscriptionException("沒有辨識到可用文字，請再說一次。");
    }

    private static string Join(string text, string segment) =>
        text.Length > 0 && segment.Length > 0 && char.IsAsciiLetterOrDigit(text[^1]) && char.IsAsciiLetterOrDigit(segment[0])
            ? $"{text} {segment}"
            : text + segment;

    private void Enter(string stage)
    {
        _stage = stage;
        Trace(stage);
    }

    private void Trace(string message) => Log.Write($"[{_clock.ElapsedMilliseconds,6} ms] {message}");

    private void MarkProgress() => Interlocked.Exchange(ref _lastProgress, _clock.ElapsedMilliseconds);

    private async Task PumpAudioAsync(ClientWebSocket socket, ChannelReader<byte[]> audioChunks, CancellationToken stop)
    {
        try
        {
            await SendAsync(socket, stop, new { realtimeInput = new { activityStart = new { } } });
            await foreach (var pcm in audioChunks.ReadAllAsync(stop))
                await SendAsync(socket, stop, new
                {
                    realtimeInput = new
                    {
                        audio = new { data = Convert.ToBase64String(pcm), mimeType = $"audio/pcm;rate={SampleRate}" },
                    },
                });
            _speechEnded = true;
            await SendAsync(socket, stop, new { realtimeInput = new { activityEnd = new { } } });
            Enter("等 Google 回傳整理好的文字");
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException
            or InvalidOperationException)
        {
            // The receive loop observes the same broken connection and reports why it closed.
        }
    }

    private async Task SendAsync<T>(ClientWebSocket socket, CancellationToken stop, T message)
    {
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, stop);
        MarkProgress();
    }

    private async Task<JsonDocument?> ReceiveAsync(ClientWebSocket socket, CancellationToken stop)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, stop);
            MarkProgress();
            if (part.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) return JsonDocument.Parse(message.ToArray());
        }
    }

    private static bool IsTrue(JsonElement content, string name) =>
        content.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? ReadText(JsonElement content, string name) =>
        !content.TryGetProperty(name, out var transcription) ? null
        : transcription.TryGetProperty("text", out var text) ? text.GetString() ?? ""
        : "";

    private static bool IsTemporary(HttpStatusCode status) =>
        status is 0 or HttpStatusCode.SwitchingProtocols || (int)status >= 500;

    private static bool IsQuota(string reason) =>
        reason.Contains("quota", StringComparison.OrdinalIgnoreCase) || reason.Contains("RESOURCE_EXHAUSTED");

    private static bool IsKey(string reason) => reason.Contains("API key", StringComparison.OrdinalIgnoreCase);

    private static string Describe(HttpStatusCode status) => status switch
    {
        HttpStatusCode.TooManyRequests => "Gemini 免費額度或使用頻率已達上限，請稍後再試。",
        HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            $"Gemini 拒絕了連線，請檢查 API 金鑰。（HTTP {(int)status}）",
        _ => $"Gemini 拒絕了連線。（HTTP {(int)status}）",
    };

    private static string Describe(string closeReason) =>
        string.IsNullOrWhiteSpace(closeReason) ? "Gemini 提早結束了連線，請重試。"
        : IsQuota(closeReason) ? $"Gemini 免費額度或使用頻率已達上限，請稍後再試。（{closeReason}）"
        : IsKey(closeReason) ? $"Gemini 拒絕了連線，請檢查 API 金鑰。（{closeReason}）"
        : $"Gemini 結束了連線。（{closeReason}）";

    private sealed class ConnectionLostException(string message, Exception? inner = null) : Exception(message, inner);
}