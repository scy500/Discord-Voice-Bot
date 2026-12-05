// Services/ElevenLabsTtsService.cs - cloud TTS via ElevenLabs

using System.Net.Http.Json;

public sealed class ElevenLabsTtsService : ITtsService
{
    private readonly HttpClient _http = new();
    private readonly string _voiceId;
    private readonly string _model;
    private readonly string _outputFormat;

    public ElevenLabsTtsService(string elevenLabsApiKey, string voiceId)
    {
        _voiceId = voiceId;

        // Model + output format are configurable via .env so they can be
        // changed without a rebuild. Defaults: Flash v2.5 (fastest,
        // made for conversations) and raw PCM 16 kHz mono.
        _model = Environment.GetEnvironmentVariable("ELEVENLABS_MODEL")
            ?? "eleven_flash_v2_5";
        _outputFormat =
            Environment.GetEnvironmentVariable("ELEVENLABS_OUTPUT_FORMAT")
            ?? "pcm_16000";

        _http.DefaultRequestHeaders.Add("xi-api-key", elevenLabsApiKey);
    }

    public async Task<TtsAudio> SynthesizeAsync(string text)
    {
        var payload = new
        {
            text,
            model_id = _model,
            voice_settings = new { stability = 0.5, similarity_boost = 0.75 }
        };

        using var res = await _http.PostAsJsonAsync(
            $"https://api.elevenlabs.io/v1/text-to-speech/{_voiceId}" +
            $"?output_format={_outputFormat}",
            payload);

        // Throw WITH the response body - it names the exact reason
        // (402 = plan restriction: model / voice / format not covered).
        // RespondAsync catches and logs it, the pipeline stays alive.
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"[TTS] ElevenLabs FAILED {(int)res.StatusCode}: "
                + await res.Content.ReadAsStringAsync());

        // output_format=pcm_16000 = raw PCM, 16 kHz, mono, s16le
        return new TtsAudio(await res.Content.ReadAsByteArrayAsync(), 16000);
    }
}