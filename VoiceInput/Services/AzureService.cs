using System.Net.Http;
using Microsoft.CognitiveServices.Speech;
using Microsoft.CognitiveServices.Speech.Audio;

namespace VoiceInput;

public sealed class AzureService : SpeechService
{
    public override string Id => "azure";
    public override string Name => "Azure";
    public override string Company => "Microsoft";
    public override string CostNote => "免費層每月 5 小時語音，付費層按用量收費。";
    public override Uri KeyPage { get; } = new("https://portal.azure.com/#create/Microsoft.CognitiveServicesSpeechServices");
    public override Uri UsagePage { get; } = new("https://portal.azure.com/#view/Microsoft_Azure_CostManagement/Menu/~/costanalysis");
    public override bool NeedsRegion => true;
    public override bool WritesTraditionalChinese => true;

    public override string? FindSettingsProblem(SpeechSettings settings)
    {
        if (base.FindSettingsProblem(settings) is { } problem) return problem;
        var region = settings.Region.Trim();
        if (region.Length == 0) return "請填 Azure 的區域或端點網址，例如 eastasia。";
        if (region.Contains('/')) return ParseEndpoint(region) is null ? "Azure 端點網址格式不正確，要以 https:// 開頭。" : null;
        return region.All(char.IsAsciiLetterOrDigit) ? null : "Azure 區域格式不正確，例如 eastasia，不要有空格。";
    }

    public override async Task<string> TranscribeAsync(
        SpeechSettings settings, ISpeechAttempt attempt, CancellationToken cancellation)
    {
        try
        {
            return await RecognizeAsync(settings, attempt, cancellation);
        }
        catch (Exception error) when (error is ApplicationException or DllNotFoundException or TypeInitializationException
            or BadImageFormatException)
        {
            attempt.Trace($"Azure 語音元件錯誤：{error.GetBaseException().Message.ReplaceLineEndings(" ")}");
            throw new TranscriptionException("Azure 語音元件沒辦法啟動，原因在紀錄檔。", error);
        }
    }

    private async Task<string> RecognizeAsync(SpeechSettings settings, ISpeechAttempt attempt, CancellationToken cancellation)
    {
        var region = settings.Region.Trim();
        var config = ParseEndpoint(region) is { } endpoint
            ? SpeechConfig.FromEndpoint(endpoint, settings.ApiKey.Trim())
            : SpeechConfig.FromSubscription(settings.ApiKey.Trim(), region);
        config.SpeechRecognitionLanguage = "zh-TW";

        var format = AudioStreamFormat.GetWaveFormatPCM(LiveTranscriber.SampleRate, 16, 1);
        var stream = AudioInputStream.CreatePushStream(format);
        var audio = AudioConfig.FromStreamInput(stream);
        var recognizer = new SpeechRecognizer(config, audio);
        var connection = Connection.FromRecognizer(recognizer);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = stop.Token.Register(() => done.TrySetCanceled(stop.Token));
        var text = "";
        var connected = false;
        var closing = false;

        connection.Connected += (_, _) =>
        {
            connected = true;
            attempt.Connected();
            attempt.Ready();
        };
        recognizer.Recognizing += (_, e) =>
        {
            if (Volatile.Read(ref closing)) return;
            attempt.Progress();
            attempt.Preview(WebSocketSpeechService.Join(text, e.Result.Text));
        };
        recognizer.Recognized += (_, e) =>
        {
            if (Volatile.Read(ref closing)) return;
            attempt.Progress();
            if (e.Result.Reason != ResultReason.RecognizedSpeech) return;
            text = WebSocketSpeechService.Join(text, e.Result.Text);
            attempt.Trace($"收到一段 {e.Result.Text.Length} 字，累計 {text.Length} 字");
            attempt.Preview(text);
        };
        recognizer.Canceled += (_, e) =>
        {
            if (Volatile.Read(ref closing) || e.Reason != CancellationReason.Error) return;
            attempt.Trace($"{Company} 回報錯誤：{e.ErrorCode} {e.ErrorDetails.ReplaceLineEndings(" ")}");
            done.TrySetException(Describe(e.ErrorCode, e.ErrorDetails, connected));
        };
        recognizer.SessionStopped += (_, _) => done.TrySetResult(text);

        attempt.Enter($"連線到 {Company} 並傳送錄音");
        var pump = Task.CompletedTask;
        try
        {
            await recognizer.StartContinuousRecognitionAsync();
            pump = PumpAudioAsync();
            return await done.Task;
        }
        finally
        {
            Volatile.Write(ref closing, true);
            stop.Cancel();
            await pump;
            _ = Task.Run(CloseAsync, CancellationToken.None);
        }

        // The SDK can take ten seconds to shut down, long after the text is ready.
        async Task CloseAsync()
        {
            try
            {
                await recognizer.StopContinuousRecognitionAsync();
                connection.Dispose();
                recognizer.Dispose();
                audio.Dispose();
                stream.Dispose();
                format.Dispose();
            }
            catch (Exception error) when (error is ApplicationException or InvalidOperationException)
            {
                Log.Write($"Azure 語音元件關閉時出錯：{error.Message.ReplaceLineEndings(" ")}");
            }
        }

        async Task PumpAudioAsync()
        {
            try
            {
                await foreach (var pcm in attempt.ReadAudio().ReadAllAsync(stop.Token)) stream.Write(pcm);
                attempt.Progress();
                attempt.Enter($"等 {Company} 回傳文字");
            }
            catch (OperationCanceledException)
            {
            }
            stream.Close();
        }
    }

    /// <summary>Only a Foundry resource, given by its endpoint, can also host the model that removes fillers.</summary>
    public override HttpRequestMessage? CreateCleanupRequest(SpeechSettings settings, string instruction, string input) =>
        settings.CleanupModel.Trim() is { Length: > 0 } model && ParseEndpoint(settings.Region) is { } endpoint
            ? ResponsesApi.Create(new Uri($"https://{endpoint.Host.Split('.')[0]}.openai.azure.com/openai/v1/responses"),
                settings.ApiKey, model, instruction, input, effort: null)
            : null;

    private static Uri? ParseEndpoint(string region) =>
        Uri.TryCreate(region.Trim(), UriKind.Absolute, out var endpoint) && endpoint.Scheme == Uri.UriSchemeHttps ? endpoint : null;

    private Exception Describe(CancellationErrorCode code, string details, bool connected) => code switch
    {
        CancellationErrorCode.TooManyRequests => new TranscriptionException(QuotaMessage),
        CancellationErrorCode.AuthenticationFailure or CancellationErrorCode.Forbidden => new TranscriptionException(
            IsQuota(details) ? QuotaMessage : "Azure 拒絕了連線，請檢查金鑰和區域是不是同一個資源的。"),
        CancellationErrorCode.ConnectionFailure => connected ? Dropped() : Unreachable(),
        CancellationErrorCode.ServiceTimeout or CancellationErrorCode.ServiceError or CancellationErrorCode.ServiceUnavailable =>
            Unavailable(),
        _ => new TranscriptionException($"Azure 沒辦法處理這次錄音。（{code}）"),
    };
}
