// Services/SttService.cs - Whisper speech-to-text via NanoGPT

using System.Net.Http.Headers;
using System.Text.Json;

public sealed class SttService
{
    private readonly HttpClient _http = new();

    public SttService(string nanoGptApiKey)
    {
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", nanoGptApiKey);
    }

    // wav = 16 kHz, mono, 16-bit PCM including WAV header
    public async Task<string> TranscribeAsync(byte[] wav)
    {
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "speech.wav");
        form.Add(new StringContent("whisper-1"), "model"); // check model name on nano-gpt
        form.Add(new StringContent("de"), "language");

        using var res = await _http.PostAsync(
            "https://nano-gpt.com/api/v1/audio/transcriptions", form);
        res.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(
            await res.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("text").GetString() ?? "").Trim();
    }
}