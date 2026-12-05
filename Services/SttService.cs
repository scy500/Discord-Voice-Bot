// Services/SttService.cs - Whisper speech-to-text via NanoGPT

using System.Net.Http.Headers;
using System.Text.Json;

public sealed class SttService
{
    private readonly HttpClient _http = new();
    private readonly string _model;

    public SttService(string nanoGptApiKey)
    {
        // Model name is configurable: NANO_STT_MODEL in .env.
        // Check nano-gpt.com/models for the exact STT model ID.
        _model = Environment.GetEnvironmentVariable("NANO_STT_MODEL")
            ?? "whisper-1";

        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", nanoGptApiKey);
    }

    // wav = 16 kHz, mono, 16-bit PCM including WAV header.
    // Returns "" on failure so the pipeline just skips the utterance
    // instead of crashing with an exception.
    public async Task<string> TranscribeAsync(byte[] wav)
    {
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "speech.wav");
        form.Add(new StringContent(_model), "model");
        form.Add(new StringContent("de"), "language");

        using var res = await _http.PostAsync(
            "https://nano-gpt.com/api/v1/audio/transcriptions", form);

        if (!res.IsSuccessStatusCode)
        {
            // The body names the exact reason: invalid key,
            // unknown model, missing credits, ...
            string body = await res.Content.ReadAsStringAsync();
            Console.WriteLine(
                $"[STT] FAILED {(int)res.StatusCode} {res.ReasonPhrase}: {body}");
            return "";
        }

        using var doc = JsonDocument.Parse(
            await res.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("text").GetString() ?? "").Trim();
    }
}