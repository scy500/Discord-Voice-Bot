// Services/LocalSttService.cs - local Whisper STT via an
// OpenAI-compatible endpoint (faster-whisper-server, Speaches, LocalAI)

using System;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

public sealed class LocalSttService
{
    private readonly HttpClient _http = new();
    private readonly string _url;

    public LocalSttService(string url = "http://localhost:8000/v1/audio/transcriptions")
        => _url = Environment.GetEnvironmentVariable("LOCAL_STT_URL") ?? url;

    // wav = 16 kHz mono 16-bit PCM incl. WAV header
    public async Task<string> TranscribeAsync(byte[] wav)
    {
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "speech.wav");
        form.Add(new StringContent("whisper-1"), "model");
        form.Add(new StringContent("de"), "language");

        using var res = await _http.PostAsync(_url, form);
        if (!res.IsSuccessStatusCode)
        {
            Console.WriteLine($"[STT] FAILED {(int)res.StatusCode}: " +
                await res.Content.ReadAsStringAsync());
            return "";
        }

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("text").GetString() ?? "").Trim();
    }
}