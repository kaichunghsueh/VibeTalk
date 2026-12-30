using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace VoiceInput;

public sealed class MuseService : WebSocketSpeechService
{
    private const string Model = "muse-voice-transcribe-1.0";

    // The live connection closes when audio runs more than five seconds ahead of real time.
    private static readonly TimeSpan Lead = TimeSpan.FromSeconds(4);

    private static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    [SetsRequiredMembers]
    public MuseService() => Endpoint = new Uri("wss://api.meta.ai/v1/asr/realtime");

    public Uri FileEndpoint { get; init; } = new("https://api.meta.ai/v1/asr/transcribe");

    public override string Id => "muse";
    public override string Name => "Muse";
    public override string Company => "Meta";
    public override string CostNote => "Muse 按用量收費。";
    public override Uri KeyPage { get; } = new("https://dev.meta.ai/");
    public override Uri UsagePage { get; } = new("https://dev.meta.ai/");
    protected override TimeSpan? MaxLead => Lead;
    protected override bool ClosesAfterError => true;

    protected override object CreateSetup(string apiKey) => new
    {
        authorization = new { accessToken = $"Bearer {apiKey}" },
        audioEncoding = "PCM_16KHZ",
        model = Model,
        mode = "PUSH_TO_TALK",
        partialMode = "CUMULATIVE",
        emitAudioProgress = false,
    };

    protected override object SpeechEnd { get; } = new { type = "endStream" };
    protected override Func<byte[], object> CreateAudioEncoder() => pcm => pcm;

    protected override SpeechEvent Read(JsonElement message)
    {
        switch (ReadString(message, "type"))
        {
            case null:
                return new SpeechEvent(Ready: message.TryGetProperty("sessionId", out _));
            case "transcript":
                var text = ReadString(message, "transcript") ?? "";
                return message.TryGetProperty("final", out var final) && final.ValueKind == JsonValueKind.True
                    ? new SpeechEvent(Segment: text, Completed: true)
                    : new SpeechEvent(Interim: text);
            case "error":
                return new SpeechEvent(Error: ReadString(message, "message") ?? "");
            default:
                return default;
        }
    }

    public override Task<string> TranscribeAsync(SpeechSettings settings, ISpeechAttempt attempt, CancellationToken cancellation) =>
        attempt.RecordedSeconds > Lead.TotalSeconds
            ? TranscribeFileAsync(settings, attempt, cancellation)
            : base.TranscribeAsync(settings, attempt, cancellation);

    public override HttpRequestMessage CreateCleanupRequest(SpeechSettings settings, string instruction, string input) =>
        ResponsesApi.Create(
            new Uri("https://api.meta.ai/v1/responses"), settings.ApiKey, "muse-ember-1.1", instruction, input, effort: "minimal");

    /// <summary>Catches up after an outage: the live connection would take as long as the recording itself.</summary>
    private async Task<string> TranscribeFileAsync(SpeechSettings settings, ISpeechAttempt attempt, CancellationToken cancellation)
    {
        attempt.Enter("等使用者說完，再整段上傳");
        using var pcm = new MemoryStream();
        await foreach (var chunk in attempt.ReadAudio().ReadAllAsync(cancellation)) pcm.Write(chunk);

        attempt.Enter($"上傳錄音給 {Company}");
        var options = JsonContent.Create(new { mode = "PUSH_TO_TALK", model = Model, audioEncoding = "WAV" });
        var audio = new ProgressContent(ToWav(pcm.ToArray()), attempt.Progress);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        using var form = new MultipartFormDataContent { { options, "request" }, { audio, "audio", "speech.wav" } };
        using var request = new HttpRequestMessage(HttpMethod.Post, FileEndpoint)
        {
            Content = form,
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim()) },
        };
        try
        {
            attempt.Connected();
            using var response = await Http.SendAsync(request, cancellation);
            attempt.Progress();
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (!response.IsSuccessStatusCode)
            {
                attempt.Trace($"上傳失敗：HTTP {(int)response.StatusCode} {body.ReplaceLineEndings(" ")}");
                throw (int)response.StatusCode >= 500 ? Unavailable() : Rejected(response.StatusCode);
            }
            attempt.Ready();
            using var json = JsonDocument.Parse(body);
            return ReadString(json.RootElement, "transcript") ?? "";
        }
        catch (Exception error) when (error is HttpRequestException or IOException
            || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            throw Unreachable(error);
        }
        catch (JsonException error)
        {
            throw new TranscriptionException($"看不懂 {Name} 回傳的資料，請重試。", error);
        }
    }

    private static byte[] ToWav(byte[] pcm)
    {
        using var stream = new MemoryStream(44 + pcm.Length);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + pcm.Length);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(LiveTranscriber.SampleRate);
        writer.Write(LiveTranscriber.SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(pcm.Length);
        writer.Write(pcm);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Reports each part it sends, so a slow upload is not mistaken for a service that stopped answering.</summary>
    private sealed class ProgressContent(byte[] bytes, Action onProgress) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (var offset = 0; offset < bytes.Length; offset += 32768)
            {
                await stream.WriteAsync(bytes.AsMemory(offset, Math.Min(32768, bytes.Length - offset)));
                onProgress();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }
}
