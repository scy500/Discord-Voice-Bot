// Services/ITtsService.cs
// Gemeinsames Format: rohes PCM, 16-bit, mono, little-endian
using System.Threading.Tasks;

public record TtsAudio(byte[] Pcm, int SampleRate);

public interface ITtsService
{
    Task<TtsAudio> SynthesizeAsync(string text);
}