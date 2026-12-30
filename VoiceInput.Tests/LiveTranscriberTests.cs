using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VoiceInput;

namespace VoiceInput.Tests;

[TestClass]
public sealed class LiveTranscriberTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly LiveTimings Fast = new(
        TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(50), Timeout, Timeout);

    [AssemblyInitialize]
    public static void KeepTestsOutOfTheUserLog(TestContext _) =>
        Log.FilePath = Path.Combine(Path.GetTempPath(), "VoiceInput.Tests.log");

    [TestMethod]
    public async Task KeepsEverySegmentAcrossPausesUntilTheUserFinishes()
    {
        using var server = new FakeGemini(async socket =>
        {
            var setup = await FakeGemini.ReadAsync(socket);
            await Task.Delay(200);
            await FakeGemini.SendAsync(socket, """{"setupComplete":{}}""");

            var audio = new List<byte>();
            Assert.IsTrue((await Input(socket)).TryGetProperty("activityStart", out _));
            var input = await Input(socket);
            for (; input.TryGetProperty("audio", out var chunk); input = await Input(socket))
            {
                audio.AddRange(chunk.GetProperty("data").GetBytesFromBase64());
                if (audio.Count != 16000) continue;
                await FakeGemini.SendAsync(socket, """{"serverContent":{"turnComplete":true}}""");
                await FakeGemini.SendAsync(socket, """{"serverContent":{"inputTranscription":{"text":"明天三點，"}}}""");
            }
            Assert.IsTrue(input.TryGetProperty("activityEnd", out _));

            await FakeGemini.SendAsync(socket, """{"serverContent":{"interimInputTranscription":{"text":"開 meet"}}}""");
            await FakeGemini.SendAsync(socket, """{"serverContent":{"generationComplete":true}}""");
            await FakeGemini.SendAsync(socket, """{"serverContent":{"inputTranscription":{"text":"開 meeting。"}}}""");
            return (setup, audio.ToArray());
        });
        var firstSegment = new TaskCompletionSource();
        using var transcriber = new LiveTranscriber(" test-key ", new Preview(firstSegment), endpoint: server.Endpoint, timings: Fast);
        var first = Enumerable.Repeat((byte)1, 16000).ToArray();
        var second = Enumerable.Repeat((byte)2, 16000).ToArray();
        transcriber.AddAudio(first);
        await firstSegment.Task.WaitAsync(Timeout);
        transcriber.AddAudio(second);

        Assert.AreEqual("明天三點，開 meeting。", await transcriber.FinishAsync());

        var (sent, received) = await server.Session;
        Assert.AreEqual("test-key", server.ApiKey);
        CollectionAssert.AreEqual(first.Concat(second).ToArray(), received);
        Assert.AreEqual("VERBATIM",
            sent.GetProperty("setup").GetProperty("inputAudioTranscription").GetProperty("mode").GetString());
    }

    [TestMethod]
    [DataRow("API key not valid.", "請檢查 API 金鑰")]
    [DataRow("You exceeded your current quota", "免費額度")]
    [DataRow("", "提早結束")]
    public async Task ExplainsWhyGeminiClosedTheConnection(string reason, string expected)
    {
        using var server = new FakeGemini(async socket =>
        {
            await FakeGemini.ReadAsync(socket);
            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, default);
            return default;
        });
        using var transcriber = new LiveTranscriber("test-key", endpoint: server.Endpoint, timings: Fast);
        var error = await Assert.ThrowsExactlyAsync<TranscriptionException>(() => transcriber.Result.WaitAsync(Timeout));
        StringAssert.Contains(error.Message, expected);
    }

    [TestMethod]
    [DataRow("""{"serverContent":{"turnComplete":true}}""", "沒有辨識到")]
    [DataRow("not json", "看不懂")]
    public async Task DoesNotTreatUnusableRepliesAsText(string reply, string expected)
    {
        using var server = new FakeGemini(async socket =>
        {
            await ListenUntilTheUserFinishes(socket);
            await FakeGemini.SendAsync(socket, reply);
            return default;
        });
        using var transcriber = new LiveTranscriber("test-key", endpoint: server.Endpoint, timings: Fast);
        transcriber.AddAudio(new byte[32000]);
        var error = await Assert.ThrowsExactlyAsync<TranscriptionException>(() => transcriber.FinishAsync());
        StringAssert.Contains(error.Message, expected);
    }

    [TestMethod]
    public async Task KeepsRecordingThroughRepeatedOutagesAndResendsEverything()
    {
        using var server = new FakeGemini(async socket =>
        {
            var setup = await FakeGemini.ReadAsync(socket);
            await FakeGemini.SendAsync(socket, """{"setupComplete":{}}""");
            var audio = new List<byte>();
            await Input(socket);
            for (var input = await Input(socket); input.TryGetProperty("audio", out var chunk); input = await Input(socket))
                audio.AddRange(chunk.GetProperty("data").GetBytesFromBase64());
            await FakeGemini.SendAsync(socket,
                """{"serverContent":{"inputTranscription":{"text":"沒有漏掉"},"turnComplete":true}}""");
            return (setup, audio.ToArray());
        }, drops: 5);
        var connection = new ConnectionLog();
        using var transcriber = new LiveTranscriber("test-key", connection: connection, endpoint: server.Endpoint, timings: Fast);
        var first = Enumerable.Repeat((byte)1, 16000).ToArray();
        var second = Enumerable.Repeat((byte)2, 16000).ToArray();
        transcriber.AddAudio(first);
        await server.Dropped.WaitAsync(Timeout);
        transcriber.AddAudio(second);

        Assert.AreEqual("沒有漏掉", await transcriber.FinishAsync());
        CollectionAssert.AreEqual(first.Concat(second).ToArray(), (await server.Session).Audio);
        Assert.IsFalse(connection.Reports[0]);
        Assert.IsTrue(connection.Reports[^1]);
    }

    [TestMethod]
    public async Task ARecordingThatFailedOfflineCanBeSentAgain()
    {
        var offline = new Uri($"ws://localhost:{FakeGemini.FreePort()}/");
        using var failed = new LiveTranscriber("test-key", endpoint: offline,
            timings: Fast with { Offline = TimeSpan.FromMilliseconds(300) });
        failed.AddAudio(new byte[16000]);
        failed.AddAudio(new byte[16000]);
        var error = await Assert.ThrowsExactlyAsync<TranscriptionException>(() => failed.FinishAsync());
        StringAssert.Contains(error.Message, "請檢查網路");

        using var server = new FakeGemini(async socket =>
        {
            await ListenUntilTheUserFinishes(socket);
            await FakeGemini.SendAsync(socket,
                """{"serverContent":{"inputTranscription":{"text":"重試成功"},"turnComplete":true}}""");
            return default;
        });
        using var retry = new LiveTranscriber("test-key", endpoint: server.Endpoint, timings: Fast);
        foreach (var pcm in failed.Recording) retry.AddAudio(pcm);
        Assert.AreEqual(1.0, retry.RecordedSeconds);
        Assert.AreEqual("重試成功", await retry.FinishAsync());
    }

    [TestMethod]
    public async Task RejectsTextInventedFromAnAlmostEmptyRecording()
    {
        using var server = new FakeGemini(async socket =>
        {
            await ListenUntilTheUserFinishes(socket);
            await FakeGemini.SendAsync(socket,
                """{"serverContent":{"inputTranscription":{"text":"感謝您的收看，如果喜歡這部影片，請記得按讚、訂閱並分享給朋友。"},"turnComplete":true}}""");
            return default;
        });
        using var transcriber = new LiveTranscriber("test-key", endpoint: server.Endpoint, timings: Fast);
        transcriber.AddAudio(new byte[25600]);
        var error = await Assert.ThrowsExactlyAsync<TranscriptionException>(() => transcriber.FinishAsync());
        StringAssert.Contains(error.Message, "錄音太短");
    }

    [TestMethod]
    public async Task GivesUpWhenGeminiNeverReplies()
    {
        using var server = new FakeGemini(async socket =>
        {
            await FakeGemini.ReadAsync(socket);
            await Task.Delay(Timeout);
            return default;
        });
        using var transcriber = new LiveTranscriber("test-key", endpoint: server.Endpoint,
            timings: Fast with { Reply = TimeSpan.FromMilliseconds(300) });
        transcriber.AddAudio([1, 2]);
        var error = await Assert.ThrowsExactlyAsync<TranscriptionException>(
            () => transcriber.FinishAsync());
        StringAssert.Contains(error.Message, "卡在「等 Google 接受設定");
    }

    [TestMethod]
    public void ConvertsSimplifiedChineseUsingTaiwanWording() =>
        Assert.AreEqual("後天發郵件，頭髮和軟體 meeting 之後再說", TaiwanText.Convert("后天发邮件，头发和软件 meeting 之后再说"));

    private static async Task ListenUntilTheUserFinishes(WebSocket socket)
    {
        await FakeGemini.ReadAsync(socket);
        await FakeGemini.SendAsync(socket, """{"setupComplete":{}}""");
        while (!(await Input(socket)).TryGetProperty("activityEnd", out _))
        {
        }
    }

    private static async Task<JsonElement> Input(WebSocket socket) =>
        (await FakeGemini.ReadAsync(socket)).GetProperty("realtimeInput");

    private sealed class Preview(TaskCompletionSource received) : IProgress<string>
    {
        public void Report(string value) => received.TrySetResult();
    }

    private sealed class ConnectionLog : IProgress<bool>
    {
        public List<bool> Reports { get; } = [];
        public void Report(bool value) => Reports.Add(value);
    }

    private sealed class FakeGemini : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly TaskCompletionSource _dropped = new();

        public FakeGemini(
            Func<WebSocket, Task<(JsonElement Setup, byte[] Audio)>> script, int drops = 0)
        {
            var port = FreePort();
            _listener.Prefixes.Add($"http://localhost:{port}/");
            Endpoint = new Uri($"ws://localhost:{port}/");
            _listener.Start();
            Session = Task.Run(async () =>
            {
                for (var drop = 0; drop < drops; drop++)
                {
                    var doomed = (await (await _listener.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket;
                    await ReadAsync(doomed);
                    await SendAsync(doomed, """{"setupComplete":{}}""");
                    await ReadAsync(doomed);
                    await ReadAsync(doomed);
                    if (drop % 2 == 0) doomed.Abort();
                    else await doomed.CloseOutputAsync(WebSocketCloseStatus.InternalServerError, "Internal error", default);
                    _dropped.TrySetResult();
                }
                var context = await _listener.GetContextAsync();
                ApiKey = context.Request.Headers["x-goog-api-key"];
                return await script((await context.AcceptWebSocketAsync(null)).WebSocket);
            });
        }

        public Uri Endpoint { get; }
        public string? ApiKey { get; private set; }
        public Task Dropped => _dropped.Task;
        public Task<(JsonElement Setup, byte[] Audio)> Session { get; }

        public static int FreePort()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        public static Task SendAsync(WebSocket socket, string json) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Binary, true, default);

        public static async Task<JsonElement> ReadAsync(WebSocket socket)
        {
            var buffer = new byte[65536];
            var length = 0;
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer.AsMemory(length), default);
                length += part.Count;
            } while (!part.EndOfMessage);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
            return json.RootElement.Clone();
        }

        public void Dispose() => _listener.Close();
    }
}
