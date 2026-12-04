// Services/LocalTtsService.cs
using System;
using System.Net.Http.Json;
using System.Threading.Tasks;

public sealed class LocalTtsService : ITtsService
{
    private readonly HttpClient _http = new();
    private readonly string _url;

    public LocalTtsService(string url = "http://localhost:8765/tts")
        => _url = url;

    public async Task<TtsAudio> SynthesizeAsync(string text)
    {
        using var res = await _http.PostAsJsonAsync(_url, new { text });
        res.EnsureSuccessStatusCode();

        var (pcm, rate, channels) = AudioHelper.ParseWav(
            await res.Content.ReadAsByteArrayAsync());

        if (channels != 1)
            throw new Exception("Lokaler TTS-Server soll Mono liefern.");

        // Rate wird mitgegeben: XTTS 24 kHz, Piper 22,05 kHz, egal
        return new TtsAudio(pcm, rate);
    }
}