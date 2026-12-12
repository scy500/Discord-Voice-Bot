using System.Net.Http.Json;

public sealed class LocalTtsService : ITtsService
{
    private readonly HttpClient _http = new();
    private readonly string _url;

    public LocalTtsService(
        string url = "http://localhost:8765/tts")
        => _url = url;

    public async Task<TtsAudio> SynthesizeAsync(
        string text,
        CancellationToken ct = default)
    {
        using var res = await _http.PostAsJsonAsync(
            _url, new { text }, ct);

        res.EnsureSuccessStatusCode();

        var (pcm, rate, channels) = AudioHelper.ParseWav(
            await res.Content.ReadAsByteArrayAsync(ct));

        if (channels != 1)
            throw new Exception(
                "Local TTS server must deliver mono audio.");

        return new TtsAudio(pcm, rate);
    }
}