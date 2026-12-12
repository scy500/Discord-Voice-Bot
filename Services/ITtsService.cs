// Services/ITtsService.cs - common interface for all TTS providers

// Common output format: raw PCM, 16-bit, mono, little-endian
public record TtsAudio(byte[] Pcm, int SampleRate);

public interface ITtsService
{
    Task<TtsAudio> SynthesizeAsync(
        string text,
        CancellationToken ct = default);
}