using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace VoiceInput;

public sealed class GeminiService : WebSocketSpeechService
{
    [SetsRequiredMembers]
    public GeminiService() => Endpoint = new Uri(
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent");

    public override string Id => "gemini";
    public override string Name => "Gemini";
    public override string Company => "Google";
    public override string CostNote => "免費方案的內容可能被用來改善 Google 的產品。";
    public override Uri KeyPage { get; } = new("https://aistudio.google.com/apikey");
    public override Uri UsagePage { get; } = new("https://aistudio.google.com/rate-limit");
    protected override string QuotaMessage => "Gemini 免費額度或使用頻率已達上限，請稍後再試。";

    protected override void Authorize(ClientWebSocketOptions options, string apiKey) =>
        options.SetRequestHeader("x-goog-api-key", apiKey);

    protected override object CreateSetup(string apiKey) => new
    {
        setup = new
        {
            model = "models/gemini-transcribe-live-1",
            generationConfig = new { responseModalities = new[] { "TEXT" } },
            realtimeInputConfig = new { automaticActivityDetection = new { disabled = true } },
            inputAudioTranscription = new { mode = "VERBATIM" },
        },
    };

    protected override object SpeechStart { get; } = new { realtimeInput = new { activityStart = new { } } };
    protected override object SpeechEnd { get; } = new { realtimeInput = new { activityEnd = new { } } };

    protected override Func<byte[], object> CreateAudioEncoder() => pcm => new
    {
        realtimeInput = new
        {
            audio = new { data = Convert.ToBase64String(pcm), mimeType = $"audio/pcm;rate={LiveTranscriber.SampleRate}" },
        },
    };

    protected override SpeechEvent Read(JsonElement message)
    {
        var ready = message.TryGetProperty("setupComplete", out _);
        if (!message.TryGetProperty("serverContent", out var content)) return new SpeechEvent(ready);
        return new SpeechEvent(ready,
            Interim: ReadText(content, "interimInputTranscription"),
            Segment: ReadText(content, "inputTranscription"),
            Completed: IsTrue(content, "generationComplete") || IsTrue(content, "turnComplete"));
    }

    public override HttpRequestMessage CreateCleanupRequest(SpeechSettings settings, string instruction, string input)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://generativelanguage.googleapis.com/v1beta/interactions")
        {
            Content = JsonContent.Create(new
            {
                model = "gemini-3.5-flash-lite",
                store = false,
                system_instruction = instruction,
                generation_config = new { thinking_level = "minimal" },
                input,
            }),
        };
        request.Headers.Add("x-goog-api-key", settings.ApiKey.Trim());
        request.Headers.Add("Api-Revision", "2026-05-20");
        return request;
    }

    public override string ReadCleanupReply(JsonElement reply)
    {
        var text = new StringBuilder();
        foreach (var step in reply.GetProperty("steps").EnumerateArray())
        {
            if (step.GetProperty("type").GetString() != "model_output" || !step.TryGetProperty("content", out var content))
                continue;
            foreach (var block in content.EnumerateArray())
                if (block.GetProperty("type").GetString() == "text")
                    text.Append(block.GetProperty("text").GetString());
        }
        return text.ToString().Trim();
    }

    private static bool IsTrue(JsonElement content, string name) =>
        content.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? ReadText(JsonElement content, string name) =>
        content.TryGetProperty(name, out var transcription) ? ReadString(transcription, "text") ?? "" : null;
}
