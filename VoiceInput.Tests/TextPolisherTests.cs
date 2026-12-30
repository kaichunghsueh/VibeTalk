using System.Net;
using System.Text.Json;
using VoiceInput;

namespace VoiceInput.Tests;

[TestClass]
public sealed class TextPolisherTests
{
    private const string Raw = "我想說那個，那個，明天的會議。可以改到下午嗎？";
    private static readonly PolishedText Fallback = new("我想說明天的會議。可以改到下午嗎？", false);

    [TestMethod]
    public async Task ReturnsCleanedTextAndSendsTheTranscriptAsData()
    {
        string? sent = null;
        var result = await Polish(async (request, _) =>
        {
            sent = await request.Content!.ReadAsStringAsync();
            return Reply("我想說明天的會議可以改到下午嗎？");
        });

        Assert.AreEqual(new PolishedText("我想說明天的會議可以改到下午嗎？", true), result);
        using var body = JsonDocument.Parse(sent!);
        Assert.IsFalse(body.RootElement.GetProperty("store").GetBoolean());
        using var input = JsonDocument.Parse(body.RootElement.GetProperty("input").GetString()!);
        Assert.AreEqual(Raw, input.RootElement.GetProperty("transcript").GetString());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("好")]
    [DataRow("當然可以！以下是幾個把會議改到下午的建議：第一，先確認所有人的行事曆；第二，寄出更新後的會議邀請。")]
    public async Task FallsBackToLocalCleaningWhenTheModelDropsOrAnswersIt(string reply) =>
        Assert.AreEqual(Fallback, await Polish((_, _) => Task.FromResult(Reply(reply))));

    [TestMethod]
    public async Task FallsBackToLocalCleaningWhenTheRequestFails()
    {
        var expected = Fallback;
        Assert.AreEqual(expected, await Polish((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("quota") })));
        Assert.AreEqual(expected, await Polish((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") })));
        Assert.AreEqual(expected, await Polish((_, _) => throw new HttpRequestException("offline")));
        Assert.AreEqual(expected, await Polish(async (_, cancellation) =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return Reply("來不及");
        }));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UsesASecondRequestWhenTheFirstStallsOrBreaks(bool breaks)
    {
        var requests = 0;
        var result = await Polish(async (_, cancellation) =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                if (breaks) throw new HttpRequestException("reset");
                await Task.Delay(Timeout.Infinite, cancellation);
            }
            return Reply("我想說明天的會議可以改到下午嗎？");
        });
        Assert.AreEqual(new PolishedText("我想說明天的會議可以改到下午嗎？", true), result);
        Assert.AreEqual(2, requests);
    }

    [TestMethod]
    [DataRow("呃，我想，那個，明天再說", "我想，明天再說")]
    [DataRow("然後然後我們就走了", "然後我們就走了")]
    [DataRow("um, send it to Jamie", "send it to Jamie")]
    [DataRow("把那個檔案傳給我，然後通知他", "把那個檔案傳給我，然後通知他")]
    [DataRow("umbrella 和 uh-huh", "umbrella 和 uh-huh")]
    [DataRow("嗯。", "嗯。")]
    public void LocalCleaningOnlyRemovesObviousFillers(string text, string expected) =>
        Assert.AreEqual(expected, FillerCleaner.Clean(text));

    private static Task<PolishedText> Polish(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) =>
        new TextPolisher(new HttpClient(new StubHandler(respond))).PolishAsync(
            new GeminiService(), new SpeechSettings("test-key"), Raw, limit: TimeSpan.FromMilliseconds(500), secondRequestAfter: TimeSpan.FromMilliseconds(50));

    private static HttpResponseMessage Reply(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            steps = new object[]
            {
                new { type = "thought" },
                new { type = "model_output", content = new[] { new { type = "text", text } } },
            },
        })),
    };

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) =>
            respond(request, cancellation);
    }
}
