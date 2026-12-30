using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VoiceInput;

namespace VoiceInput.Tests;

[TestClass]
public sealed class OtherServicesTests
{
    private static readonly LiveTimings Fast = new(
        TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));

    [TestMethod]
    public async Task OpenAiStreamsAt24KHzAndReturnsTheCommittedTranscript()
    {
        string? key = null;
        using var server = new FakeServer(async context =>
        {
            key = context.Request.Headers["Authorization"];
            var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            var setup = await ReadJson(socket);
            Assert.AreEqual("gpt-live-transcribe", setup.GetProperty("session").GetProperty("audio").GetProperty("input")
                .GetProperty("transcription").GetProperty("model").GetString());
            await Send(socket, """{"type":"session.created"}""");
            await Send(socket, """{"type":"session.updated"}""");
            var bytes = 0;
            var message = await ReadJson(socket);
            for (; message.GetProperty("type").GetString() == "input_audio_buffer.append"; message = await ReadJson(socket))
                bytes += message.GetProperty("audio").GetBytesFromBase64().Length;
            Assert.AreEqual("input_audio_buffer.commit", message.GetProperty("type").GetString());
            Assert.AreEqual(48000.0, bytes, delta: 4);
            await Send(socket, """{"type":"conversation.item.input_audio_transcription.delta","delta":"明天"}""");
            await Send(socket, """{"type":"conversation.item.input_audio_transcription.delta","delta":"開會"}""");
            await Send(socket, """{"type":"conversation.item.input_audio_transcription.completed","transcript":"明天開會。"}""");
        });
        var preview = new Collector<string>();
        using var transcriber = new LiveTranscriber(
            new OpenAiService { Endpoint = server.WebSocketUri }, new SpeechSettings("test-key"), preview, timings: Fast);
        for (var i = 0; i < 10; i++) transcriber.AddAudio(new byte[3200]);

        Assert.AreEqual("明天開會。", await transcriber.FinishAsync());
        await server.Session;
        Assert.AreEqual("Bearer test-key", key);
        CollectionAssert.AreEqual(new[] { "明天", "明天開會", "明天開會。" }, preview.Items);
    }

    [TestMethod]
    [DataRow("""{"type":"invalid_request_error","code":"invalid_api_key","message":"Incorrect API key provided: sk-ab***wxyz"}""", "請檢查 API 金鑰")]
    [DataRow("""{"type":"insufficient_quota","code":"insufficient_quota","message":"You exceeded your current quota"}""", "檢查用量和帳單")]
    public async Task OpenAiErrorsStopAtOnceAndSayWhatToCheck(string error, string expected)
    {
        using var server = new FakeServer(async context =>
        {
            var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            await ReadJson(socket);
            await Send(socket, $$"""{"type":"error","error":{{error}}}""");
        });
        using var transcriber = new LiveTranscriber(
            new OpenAiService { Endpoint = server.WebSocketUri }, new SpeechSettings("test-key"), timings: Fast);
        var failure = await Assert.ThrowsExactlyAsync<TranscriptionException>(
            () => transcriber.Result.WaitAsync(TimeSpan.FromSeconds(5)));
        StringAssert.Contains(failure.Message, expected);
        Assert.DoesNotContain("sk-ab", failure.Message);
    }

    [TestMethod]
    public void ResamplingKeepsTheWaveformAcrossChunkBoundaries()
    {
        var ramp = Enumerable.Range(0, 1600).SelectMany(i => BitConverter.GetBytes((short)(i * 3))).ToArray();
        var whole = new Resampler16To24().Convert(ramp);
        var resampler = new Resampler16To24();
        var pieces = ramp.Chunk(2 * 7).SelectMany(resampler.Convert).ToArray();

        CollectionAssert.AreEqual(whole, pieces);
        for (var i = 0; i < whole.Length / 2; i++)
            Assert.AreEqual(i * 2, BitConverter.ToInt16(whole, i * 2));
    }

    [TestMethod]
    public async Task MuseAuthenticatesInTheHandshakeAndStreamsRawAudio()
    {
        var received = new List<byte>();
        using var server = new FakeServer(async context =>
        {
            Assert.IsNull(context.Request.Headers["Authorization"]);
            var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            var handshake = await ReadJson(socket);
            Assert.AreEqual("Bearer test-key", handshake.GetProperty("authorization").GetProperty("accessToken").GetString());
            Assert.AreEqual("PCM_16KHZ", handshake.GetProperty("audioEncoding").GetString());
            await Send(socket, """{"sessionId":"s"}""");
            while (true)
            {
                var (type, bytes) = await Read(socket);
                if (type == WebSocketMessageType.Text) break;
                received.AddRange(bytes);
            }
            await Send(socket, """{"type":"transcript","transcript":"明天开","final":false}""");
            await Send(socket, """{"type":"transcript","transcript":"明天開會。","final":true}""");
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", default);
        });
        using var transcriber = new LiveTranscriber(
            new MuseService { Endpoint = server.WebSocketUri }, new SpeechSettings("test-key"), timings: Fast);
        var audio = Enumerable.Range(0, 32000).Select(i => (byte)i).ToArray();
        foreach (var chunk in audio.Chunk(3200)) transcriber.AddAudio(chunk);

        Assert.AreEqual("明天開會。", await transcriber.FinishAsync());
        await server.Session;
        CollectionAssert.AreEqual(audio, received);
    }

    [TestMethod]
    public async Task MuseUploadsTheWholeRecordingWhenLiveStreamingWouldFallBehind()
    {
        var uploaded = 0L;
        using var server = new FakeServer(async context =>
        {
            Assert.AreEqual("Bearer test-key", context.Request.Headers["Authorization"]);
            using var body = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(body);
            uploaded = body.Length;
            context.Response.ContentType = "application/json";
            context.Response.OutputStream.Write("""{"sessionId":"s","transcript":"整段都在。","turns":[]}"""u8);
            context.Response.Close();
        });
        // The live endpoint is unreachable, so the first attempt fails and the next one has six seconds to catch up on.
        var service = new MuseService { Endpoint = new Uri($"ws://localhost:{FakeServer.FreePort()}/"), FileEndpoint = server.HttpUri };
        using var transcriber = new LiveTranscriber(service, new SpeechSettings("test-key"),
            timings: Fast with { Offline = TimeSpan.FromSeconds(20) });
        for (var i = 0; i < 6; i++) transcriber.AddAudio(new byte[32000]);

        Assert.AreEqual("整段都在。", await transcriber.FinishAsync());
        Assert.IsGreaterThan(6 * 32000, uploaded);
    }

    [TestMethod]
    public async Task MuseRejectedKeyIsNotRetried()
    {
        using var server = new FakeServer(async context =>
        {
            var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            await ReadJson(socket);
            await Send(socket, """{"type":"error","message":"Authentication failed","sessionId":"s"}""");
            await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "", default);
        });
        using var transcriber = new LiveTranscriber(
            new MuseService { Endpoint = server.WebSocketUri }, new SpeechSettings("test-key"), timings: Fast);
        var failure = await Assert.ThrowsExactlyAsync<TranscriptionException>(
            () => transcriber.Result.WaitAsync(TimeSpan.FromSeconds(5)));
        StringAssert.Contains(failure.Message, "Muse 拒絕了連線，請檢查 API 金鑰");
    }

    [TestMethod]
    [DataRow("", "請填 Azure 的區域")]
    [DataRow("East Asia", "不要有空格")]
    [DataRow("http://name.cognitiveservices.azure.com/", "https://")]
    [DataRow("eastasia", null)]
    [DataRow("https://name.cognitiveservices.azure.com/", null)]
    public void AzureNeedsAUsableRegionOrEndpoint(string region, string? expected)
    {
        var problem = new AzureService().FindSettingsProblem(new SpeechSettings("test-key", region));
        if (expected is null) Assert.IsNull(problem);
        else StringAssert.Contains(problem, expected);
    }

    [TestMethod]
    public void AzureRemovesFillersOnlyWithADeploymentOnTheSameResource()
    {
        var azure = new AzureService();
        Assert.IsNull(azure.CreateCleanupRequest(new SpeechSettings("k", "eastasia", "cleaner"), "", ""));
        Assert.IsNull(azure.CreateCleanupRequest(new SpeechSettings("k", "https://name.cognitiveservices.azure.com/"), "", ""));
        using var request = azure.CreateCleanupRequest(
            new SpeechSettings("k", "https://name.cognitiveservices.azure.com/", "cleaner"), "", "");
        Assert.AreEqual("https://name.openai.azure.com/openai/v1/responses", request!.RequestUri!.AbsoluteUri);
    }

    [TestMethod]
    public void ReadsOnlyTheAnswerFromAResponsesReply()
    {
        using var reply = JsonDocument.Parse(
            """{"output":[{"type":"reasoning","summary":[]},{"type":"message","content":[{"type":"output_text","text":" 好的 "}]}]}""");
        Assert.AreEqual("好的", new OpenAiService().ReadCleanupReply(reply.RootElement));
    }

    private static Task Send(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, default);

    private static async Task<JsonElement> ReadJson(WebSocket socket)
    {
        using var json = JsonDocument.Parse((await Read(socket)).Bytes);
        return json.RootElement.Clone();
    }

    private static async Task<(WebSocketMessageType Type, byte[] Bytes)> Read(WebSocket socket)
    {
        var buffer = new byte[65536];
        var length = 0;
        ValueWebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(buffer.AsMemory(length), default);
            length += part.Count;
        } while (!part.EndOfMessage);
        return (part.MessageType, buffer[..length]);
    }

    private sealed class Collector<T> : IProgress<T>
    {
        public List<T> Items { get; } = [];
        public void Report(T value) => Items.Add(value);
    }

    private sealed class FakeServer : IDisposable
    {
        private readonly HttpListener _listener = new();

        public FakeServer(Func<HttpListenerContext, Task> script)
        {
            var port = FreePort();
            HttpUri = new Uri($"http://localhost:{port}/");
            WebSocketUri = new Uri($"ws://localhost:{port}/");
            _listener.Prefixes.Add(HttpUri.AbsoluteUri);
            _listener.Start();
            Session = Task.Run(async () => await script(await _listener.GetContextAsync()));
        }

        public Uri HttpUri { get; }
        public Uri WebSocketUri { get; }
        public Task Session { get; }

        public static int FreePort()
        {
            using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        public void Dispose() => _listener.Close();
    }
}
