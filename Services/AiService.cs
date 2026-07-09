using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OverlayApp.Services;

public class AiResult
{
    public bool Ok { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? Error { get; set; }
}

public class AiService
{
    private static readonly HttpClient Http = new HttpClient();

    public async Task<AiResult> CallAsync(string provider, string apiKey, string model, string prompt)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new AiResult { Ok = false, Error = "No API key configured for this provider. Open Settings to add one." };
        }

        var endpoint = provider == "together"
            ? "https://api.together.xyz/v1/chat/completions"
            : "https://api.groq.com/openai/v1/chat/completions";

        var payload = new
        {
            model,
            messages = new[]
            {
                new { role = "system", content = "You are a senior professional answering an interview practice question. Respond the way a strong, experienced candidate would: clear, confident, well-structured, and precise — no filler, no rambling, no over-explaining. Prefer short paragraphs or a tight bullet list. Aim for roughly 80-130 words unless the question explicitly asks for depth or a walkthrough. Output PLAIN TEXT only — no markdown syntax at all (no **, no #, no backticks). For emphasis just write the word normally; for lists, start each line with a plain dash and a space." },
                new { role = "user", content = prompt }
            },
            temperature = 0.4,
            max_tokens = 300
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            using var response = await Http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                var truncated = body.Length > 300 ? body[..300] : body;
                return new AiResult { Ok = false, Error = $"HTTP {(int)response.StatusCode}: {truncated}" };
            }

            using var doc = JsonDocument.Parse(body);
            var text = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? "(empty response)";

            return new AiResult { Ok = true, Text = text };
        }
        catch (Exception ex)
        {
            return new AiResult { Ok = false, Error = ex.Message };
        }
    }
}
