using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace VoiceInput;

public sealed class OpenAiService : WebSocketSpeechService
{
    [SetsRequiredMembers]
    public OpenAiService() => Endpoint = new Uri("wss://api.openai.com/v1/realtime?intent=transcription");

    public override string Id => "openai";
    public override string Name => "OpenAI";
    public override string Company => "OpenAI";
    public override string CostNote => "OpenAI 按用量收費，即時語音沒有免費額度。";
    public override Uri KeyPage { get; } = new("https://platform.openai.com/api-keys");
    public override Uri UsagePage { get; } = new("https://platform.openai.com/usage");

    protected override void Authorize(ClientWebSocketOptions options, string apiKey) =>
        options.SetRequestHeader("Authorization", $"Bearer {apiKey}");

    protected override object CreateSetup(string apiKey) => new
    {
        type = "session.update",
        session = new
        {
            type = "transcription",
            audio = new
            {
                input = new
                {
                    format = new { type = "audio/pcm", rate = 24000 },
                    transcription = new { model = "gpt-live-transcribe", languages = new[] { "zh-tw", "en" }, delay = "low" },
                    turn_detection = (object?)null,
                },
            },
        },
    };

    protected override object SpeechEnd { get; } = new { type = "input_audio_buffer.commit" };

    protected override Func<byte[], object> CreateAudioEncoder()
    {
        var resampler = new Resampler16To24();
        return pcm => new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(resampler.Convert(pcm)) };
    }

    protected override SpeechEvent Read(JsonElement message) => ReadString(message, "type") switch
    {
        "session.updated" => new SpeechEvent(Ready: true),
        "conversation.item.input_audio_transcription.delta" => new SpeechEvent(InterimDelta: ReadString(message, "delta")),
        "conversation.item.input_audio_transcription.completed" =>
            new SpeechEvent(Segment: ReadString(message, "transcript") ?? "", Completed: true),
        "conversation.item.input_audio_transcription.failed" or "error" => new SpeechEvent(Error: ReadError(message)),
        _ => default,
    };

    protected override bool IsTemporaryError(string reason) => reason.StartsWith("server_error", StringComparison.Ordinal);

    public override HttpRequestMessage CreateCleanupRequest(SpeechSettings settings, string instruction, string input) =>
        ResponsesApi.Create(
            new Uri("https://api.openai.com/v1/responses"), settings.ApiKey, "gpt-6-luna", instruction, input, effort: "none");

    private static string ReadError(JsonElement message)
    {
        var error = message.GetProperty("error");
        // The message for a rejected key repeats part of the key, which must not reach the screen or the log.
        if (ReadString(error, "code") == "invalid_api_key") return "invalid_api_key";
        return string.Join(' ', new[] { "type", "code", "message" }.Select(name => ReadString(error, name)).Where(part => part is not null));
    }
}

/// <summary>OpenAI accepts only 24 kHz: three output samples for every two recorded ones, interpolated in between.</summary>
public sealed class Resampler16To24
{
    private readonly List<short> _pending = [];
    private int _thirds;

    public byte[] Convert(byte[] pcm)
    {
        for (var i = 0; i + 1 < pcm.Length; i += 2)
            _pending.Add(BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i)));
        var output = new List<byte>(pcm.Length * 3 / 2 + 4);
        for (; _thirds / 3 + 1 < _pending.Count; _thirds += 2)
        {
            var (index, part) = Math.DivRem(_thirds, 3);
            var sample = (short)((_pending[index] * (3 - part) + _pending[index + 1] * part) / 3);
            output.Add((byte)sample);
            output.Add((byte)(sample >> 8));
        }
        var used = Math.Min(_thirds / 3, _pending.Count);
        _pending.RemoveRange(0, used);
        _thirds -= used * 3;
        return [.. output];
    }
}
