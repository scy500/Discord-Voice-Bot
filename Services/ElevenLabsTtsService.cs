using System.Net.Http.Json;

public sealed class ElevenLabsTtsService : ITtsService
{
    private readonly HttpClient _http = new();
    private readonly string _voiceId;
    private readonly string _model;
    private readonly string _outputFormat;

    public ElevenLabsTtsService(
        string elevenLabsApiKey, string voiceId)
    {
        _voiceId = voiceId;

        _model = Environment.GetEnvironmentVariable(
            "ELEVENLABS_MODEL") ?? "eleven_flash_v2_5";

        _outputFormat = Environment.GetEnvironmentVariable(
            "ELEVENLABS_OUTPUT_FORMAT") ?? "pcm_16000";

        _http.DefaultRequestHeaders.Add(
            "xi-api-key", elevenLabsApiKey);
    }

    public async Task<TtsAudio> SynthesizeAsync(
        string text,
        CancellationToken ct = default)
    {
        var payload = new
        {
            text,
            model_id = _model,
            voice_settings = new
            {
                stability = 0.5,
                similarity_boost = 0.75
            }
        };

        using var res = await _http.PostAsJsonAsync(
            $"https://api.elevenlabs.io/v1/text-to-speech/{_voiceId}" +
            $"?output_format={_outputFormat}",
            payload, ct);

        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"[TTS] ElevenLabs FAILED {(int)res.StatusCode}: "
                + await res.Content.ReadAsStringAsync(ct));

        return new TtsAudio(
            await res.Content.ReadAsByteArrayAsync(ct),
            16000);
    }
}