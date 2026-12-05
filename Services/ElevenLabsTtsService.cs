// Services/ElevenLabsTtsService.cs - cloud TTS via ElevenLabs

using System.Net.Http.Json;

public sealed class ElevenLabsTtsService : ITtsService
{
    private readonly HttpClient _http = new();
    private readonly string _voiceId;

    public ElevenLabsTtsService(string elevenLabsApiKey, string voiceId)
    {
        _voiceId = voiceId;
        _http.DefaultRequestHeaders.Add("xi-api-key", elevenLabsApiKey);
    }

    public async Task<TtsAudio> SynthesizeAsync(string text)
    {
        var payload = new
        {
            text,
            model_id = "eleven_flash_v2_5",  // fastest variant, good for conversations
            voice_settings = new { stability = 0.5, similarity_boost = 0.75 }
        };

        using var res = await _http.PostAsJsonAsync(
            $"https://api.elevenlabs.io/v1/text-to-speech/{_voiceId}" +
            "?output_format=pcm_16000",
            payload);
        res.EnsureSuccessStatusCode();

        // output_format=pcm_16000 = raw PCM, 16 kHz, mono
        return new TtsAudio(await res.Content.ReadAsByteArrayAsync(), 16000);
    }
}