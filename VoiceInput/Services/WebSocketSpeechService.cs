using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace VoiceInput;

/// <param name="Interim">Replaces the text of the segment being spoken.</param>
/// <param name="InterimDelta">Extends the text of the segment being spoken.</param>
/// <param name="Segment">Final text that follows the segments before it.</param>
/// <param name="Completed">Nothing more is coming for the audio sent so far.</param>
public readonly record struct SpeechEvent(
    bool Ready = false, string? Interim = null, string? InterimDelta = null, string? Segment = null,
    bool Completed = false, string? Error = null);

/// <summary>Streams audio while the user talks, so only the end of the last sentence is left to wait for.</summary>
public abstract class WebSocketSpeechService : SpeechService
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LastSegmentTimeout = TimeSpan.FromSeconds(1.5);

    public required Uri Endpoint { get; init; }

    protected virtual void Authorize(ClientWebSocketOptions options, string apiKey)
    {
    }

    protected abstract object CreateSetup(string apiKey);
    protected virtual object? SpeechStart => null;
    protected abstract object SpeechEnd { get; }

    /// <summary>Returns a converter from recorded PCM to a JSON message, or to bytes for a binary message.</summary>
    protected abstract Func<byte[], object> CreateAudioEncoder();

    protected abstract SpeechEvent Read(JsonElement message);

    /// <summary>How far audio may run ahead of real time while catching up.</summary>
    protected virtual TimeSpan? MaxLead => null;

    /// <summary>The close code that follows an error says whether trying again can help.</summary>
    protected virtual bool ClosesAfterError => false;

    protected virtual bool IsTemporaryError(string reason) => false;

    public override async Task<string> TranscribeAsync(
        SpeechSettings settings, ISpeechAttempt attempt, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var socket = new ClientWebSocket();
        Authorize(socket.Options, settings.ApiKey.Trim());
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(5);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        var text = "";
        var interim = "";
        var lastError = "";
        var connected = false;
        var completed = false;
        var speech = new SpeechState();
        var pump = Task.CompletedTask;
        try
        {
            attempt.Enter($"連線到 {Company}");
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                connect.CancelAfter(ConnectTimeout);
                await socket.ConnectAsync(Endpoint, connect.Token);
            }
            connected = true;
            attempt.Connected();
            attempt.Enter($"等 {Company} 接受設定（這一步會檢查金鑰）");
            await SendAsync(CreateSetup(settings.ApiKey.Trim()));

            var started = false;
            while (await ReceiveAsync() is { } message)
            {
                SpeechEvent update;
                using (message) update = Read(message.RootElement);
                if (update.Error is { } reason)
                {
                    attempt.Trace($"{Company} 回報錯誤：{reason}");
                    if (IsTemporaryError(reason)) throw Unavailable();
                    if (!ClosesAfterError) throw Rejected(reason);
                    lastError = reason;
                }
                if (update.Ready && !started)
                {
                    started = true;
                    attempt.Enter("傳送錄音");
                    attempt.Ready();
                    pump = PumpAudioAsync(attempt.ReadAudio());
                }
                if (update.Interim is not null || update.InterimDelta is not null)
                {
                    interim = update.Interim ?? interim + update.InterimDelta;
                    attempt.Preview(Join(text, interim));
                }
                if (update.Segment is { } segment)
                {
                    text = Join(text, segment);
                    interim = "";
                    attempt.Trace($"收到一段 {segment.Length} 字，累計 {text.Length} 字");
                    attempt.Preview(text);
                }
                // Pauses can complete a segment while the user is still talking; only their second hotkey press ends it.
                if (!speech.Ended) continue;
                completed |= update.Completed;
                if (!completed) continue;
                if (interim.Length == 0) return text;
                stop.CancelAfter(LastSegmentTimeout);
            }

            attempt.Trace($"{Company} 關閉連線：{socket.CloseStatus} {socket.CloseStatusDescription}");
            if (speech.Ended && lastError.Length == 0 && socket.CloseStatus == WebSocketCloseStatus.NormalClosure)
                return Join(text, interim);
            var closeReason = string.IsNullOrWhiteSpace(socket.CloseStatusDescription) ? lastError : socket.CloseStatusDescription;
            if (IsTemporaryClose((int?)socket.CloseStatus) && !IsQuota(closeReason) && !IsKey(closeReason))
                throw Unavailable();
            throw Rejected(closeReason);
        }
        catch (OperationCanceledException) when (completed && !cancellation.IsCancellationRequested)
        {
            attempt.Trace("最後一段沒有定稿，改用即時預覽的文字");
            return Join(text, interim);
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException
            && !cancellation.IsCancellationRequested && IsTemporaryStatus(socket.HttpStatusCode))
        {
            throw (int)socket.HttpStatusCode >= 500 ? Unavailable(error) : connected ? Dropped(error) : Unreachable(error);
        }
        catch (WebSocketException error)
        {
            attempt.Trace($"連線失敗：HTTP {(int)socket.HttpStatusCode}，{error.WebSocketErrorCode}，{error.GetBaseException().Message}");
            throw Rejected(socket.HttpStatusCode, error);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            attempt.Trace($"無法解析回應：{error.Message}");
            throw new TranscriptionException($"看不懂 {Name} 回傳的資料，請重試。", error);
        }
        finally
        {
            stop.Cancel();
            await pump;
        }

        async Task PumpAudioAsync(ChannelReader<byte[]> audio)
        {
            try
            {
                var encode = CreateAudioEncoder();
                var clock = Stopwatch.StartNew();
                var sent = TimeSpan.Zero;
                if (SpeechStart is { } start) await SendAsync(start);
                await foreach (var pcm in audio.ReadAllAsync(stop.Token))
                {
                    if (MaxLead is { } lead && sent - clock.Elapsed > lead)
                        await Task.Delay(sent - clock.Elapsed - lead + TimeSpan.FromMilliseconds(20), stop.Token);
                    await SendAsync(encode(pcm));
                    sent += TimeSpan.FromSeconds(pcm.Length / (LiveTranscriber.SampleRate * 2.0));
                }
                speech.Ended = true;
                await SendAsync(SpeechEnd);
                attempt.Enter($"等 {Company} 回傳文字");
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException
                or InvalidOperationException)
            {
                // The receive loop observes the same broken connection and reports why it closed.
            }
        }

        async Task SendAsync(object message)
        {
            if (message is byte[] bytes)
                await socket.SendAsync(bytes, WebSocketMessageType.Binary, true, stop.Token);
            else
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, stop.Token);
            attempt.Progress();
        }

        async Task<JsonDocument?> ReceiveAsync()
        {
            using var message = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer, stop.Token);
                attempt.Progress();
                if (part.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, part.Count);
                if (part.EndOfMessage) return JsonDocument.Parse(message.ToArray());
            }
        }
    }

    internal static string Join(string text, string segment) =>
        text.Length > 0 && segment.Length > 0 && char.IsAsciiLetterOrDigit(text[^1]) && char.IsAsciiLetterOrDigit(segment[0])
            ? $"{text} {segment}"
            : text + segment;

    protected static string? ReadString(JsonElement message, string name) =>
        message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsTemporaryStatus(HttpStatusCode status) =>
        status is 0 or HttpStatusCode.SwitchingProtocols || (int)status >= 500;

    private static bool IsTemporaryClose(int? code) => code is 1001 or 1011 or 1012 or 1013;

    private sealed class SpeechState
    {
        private volatile bool _ended;

        public bool Ended
        {
            get => _ended;
            set => _ended = value;
        }
    }
}
