using System.Net.Http;
using System.Net.Http.Headers;

namespace OverlayApp.Services;

public class TranscriptionResult
{
    public bool Ok { get; set; }
    public string Text { get; set; } = string.Empty;
    public string? Error { get; set; }
}

/// <summary>Sends recorded audio to Groq's Whisper transcription endpoint.</summary>
public class TranscriptionService
{
    private static readonly HttpClient Http = new HttpClient();
    private const string Endpoint = "https://api.groq.com/openai/v1/audio/transcriptions";

    public async Task<TranscriptionResult> TranscribeAsync(byte[] wavBytes, string apiKey, string model = "whisper-large-v3")
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new TranscriptionResult { Ok = false, Error = "No Groq API key configured. Open Settings to add one." };

        using var content = new MultipartFormDataContent();
        var audioContent = new ByteArrayContent(wavBytes);
        audioContent.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/wav");
        content.Add(audioContent, "file", "speech.wav");
        content.Add(new StringContent(model), "model");

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await Http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                var truncated = body.Length > 300 ? body[..300] : body;
                return new TranscriptionResult { Ok = false, Error = $"HTTP {(int)response.StatusCode}: {truncated}" };
            }

            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var text = doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            return new TranscriptionResult { Ok = true, Text = text.Trim() };
        }
        catch (Exception ex)
        {
            return new TranscriptionResult { Ok = false, Error = ex.Message };
        }
    }
}
