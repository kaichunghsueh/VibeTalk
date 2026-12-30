using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace VoiceInput;

/// <summary>The OpenAI Responses format, which Azure and Meta also accept.</summary>
internal static class ResponsesApi
{
    /// <param name="effort">Null leaves it out, because models without reasoning reject the setting.</param>
    public static HttpRequestMessage Create(
        Uri endpoint, string apiKey, string model, string instruction, string input, string? effort)
    {
        var body = new Dictionary<string, object>
        {
            ["model"] = model,
            ["store"] = false,
            ["instructions"] = instruction,
            ["input"] = input,
        };
        if (effort is not null) body["reasoning"] = new { effort };
        return new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(body),
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim()) },
        };
    }

    public static string ReadText(JsonElement reply)
    {
        var text = new StringBuilder();
        foreach (var item in reply.GetProperty("output").EnumerateArray())
        {
            if (item.GetProperty("type").GetString() != "message") continue;
            foreach (var block in item.GetProperty("content").EnumerateArray())
                if (block.GetProperty("type").GetString() == "output_text")
                    text.Append(block.GetProperty("text").GetString());
        }
        return text.ToString().Trim();
    }
}
