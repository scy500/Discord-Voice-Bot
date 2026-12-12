// Services/LocalSttService.cs - local Whisper STT via an
// OpenAI-compatible server (Speaches / faster-whisper) in Docker.

using System;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

public sealed class LocalSttService
{
    private readonly HttpClient _http = new();
    private readonly string _url;
    private readonly string _model;

    public LocalSttService(
        string url = "http://localhost:8000/v1/audio/transcriptions")
    {
        _url = Environment.GetEnvironmentVariable("LOCAL_STT_URL") ?? url;
        _model = Environment.GetEnvironmentVariable("LOCAL_STT_MODEL")
            ?? "Systran/faster-whisper-small";
    }

    // wav = 16 kHz, mono, 16-bit PCM including the WAV header.
    // Returns "" on failure so the pipeline just skips the utterance.
    public async Task<string> TranscribeAsync(byte[] wav, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", "speech.wav");
        form.Add(new StringContent(_model), "model");
        form.Add(new StringContent("de"), "language");

        using var res = await _http.PostAsync(_url, form, ct);
        if (!res.IsSuccessStatusCode)
        {
            Console.WriteLine($"[STT] FAILED {(int)res.StatusCode}: "
                + await res.Content.ReadAsStringAsync(ct));
            return "";
        }

        using var doc = JsonDocument.Parse(
            await res.Content.ReadAsStringAsync(ct));
        return (doc.RootElement.GetProperty("text").GetString() ?? "").Trim();
    }
}