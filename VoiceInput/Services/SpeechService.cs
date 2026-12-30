using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Channels;

namespace VoiceInput;

/// <param name="Region">Azure only: a region such as eastasia, or the resource endpoint URL.</param>
/// <param name="CleanupModel">Azure only: the deployment that removes fillers, or empty to use local rules.</param>
public sealed record SpeechSettings(string ApiKey, string Region = "", string CleanupModel = "");

/// <summary>What a service needs from the dictation in progress. Reconnecting and time limits stay with the caller.</summary>
public interface ISpeechAttempt
{
    double RecordedSeconds { get; }

    /// <summary>Everything said so far as 16 kHz PCM, then live audio until the user finishes.</summary>
    ChannelReader<byte[]> ReadAudio();

    void Enter(string stage);
    void Connected();

    /// <summary>The service accepted the settings, so audio is flowing.</summary>
    void Ready();

    void Progress();
    void Preview(string text);
    void Trace(string message);
}

/// <summary>A failure that another attempt can fix, such as a dropped connection.</summary>
public sealed class ConnectionLostException(string message, Exception? inner = null) : Exception(message, inner);

public abstract class SpeechService
{
    public static IReadOnlyList<SpeechService> All { get; } =
        [new GeminiService(), new OpenAiService(), new AzureService(), new MuseService()];

    public abstract string Id { get; }
    public abstract string Name { get; }

    public override string ToString() => Name;

    /// <summary>Who receives the recording.</summary>
    public abstract string Company { get; }

    public abstract string CostNote { get; }
    public abstract Uri KeyPage { get; }
    public abstract Uri UsagePage { get; }
    public virtual bool NeedsRegion => false;

    /// <summary>The service already writes Traditional Chinese, so converting again could only change correct text.</summary>
    public virtual bool WritesTraditionalChinese => false;

    public virtual string? FindSettingsProblem(SpeechSettings settings) =>
        settings.ApiKey.Trim().Length == 0 ? $"請先貼上 {Name} 的 API 金鑰。"
        : !settings.ApiKey.Trim().All(c => c is > ' ' and <= '~') ? "API 金鑰格式不正確，請重新貼上。"
        : null;

    public abstract Task<string> TranscribeAsync(
        SpeechSettings settings, ISpeechAttempt attempt, CancellationToken cancellation);

    /// <returns>Null when this service has no model to remove fillers with.</returns>
    public abstract HttpRequestMessage? CreateCleanupRequest(SpeechSettings settings, string instruction, string input);

    public bool HasCleanupModel(SpeechSettings settings)
    {
        using var request = CreateCleanupRequest(settings, "", "");
        return request is not null;
    }

    public virtual string ReadCleanupReply(JsonElement reply) => ResponsesApi.ReadText(reply);

    protected virtual string QuotaMessage => $"{Name} 的額度或使用頻率已達上限，請檢查用量和帳單。";

    protected ConnectionLostException Unreachable(Exception? inner = null) => new($"連不上 {Company}，請檢查網路。", inner);
    protected ConnectionLostException Dropped(Exception? inner = null) => new($"和 {Company} 的連線中斷，請檢查網路。", inner);
    protected ConnectionLostException Unavailable(Exception? inner = null) => new($"{Company} 的服務暫時有問題。", inner);

    protected TranscriptionException Rejected(HttpStatusCode status, Exception? inner = null) => new(status switch
    {
        HttpStatusCode.TooManyRequests => QuotaMessage,
        HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            $"{Name} 拒絕了連線，請檢查 API 金鑰。（HTTP {(int)status}）",
        _ => $"{Name} 拒絕了連線。（HTTP {(int)status}）",
    }, inner);

    protected TranscriptionException Rejected(string reason) => new(
        string.IsNullOrWhiteSpace(reason) ? $"{Name} 提早結束了連線，請重試。"
        : IsQuota(reason) ? $"{QuotaMessage}（{reason}）"
        : IsKey(reason) ? $"{Name} 拒絕了連線，請檢查 API 金鑰。（{reason}）"
        : $"{Name} 結束了連線。（{reason}）");

    protected static bool IsQuota(string reason) =>
        ContainsAny(reason, "quota", "RESOURCE_EXHAUSTED", "rate limit", "billing");

    protected static bool IsKey(string reason) =>
        ContainsAny(reason, "API key", "api_key", "unauthorized", "authenticat", "credential", "access token");

    private static bool ContainsAny(string text, params string[] words) =>
        words.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
}
